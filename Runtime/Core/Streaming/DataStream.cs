using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore.Streaming
{
    /// <summary>What happens when events arrive faster than they are processed (SPEC §10 背压控制).</summary>
    public enum OverflowPolicy
    {
        /// <summary>Keep every event (the buffer grows). The default: business events are never dropped without saying so.</summary>
        KeepAll,
        /// <summary>Keep only the latest pending event per key (state updates, e.g. positions).</summary>
        CoalesceByKey,
        /// <summary>Drop the oldest pending events (intermediate display values that are stale anyway). Counted in <see cref="StreamStats.Dropped"/>.</summary>
        DropOldest,
        /// <summary>Refuse new events while the buffer is full: <see cref="DataStream.TryAppend"/> returns false, <see cref="DataStream.AppendAsync"/> waits.</summary>
        Backpressure
    }

    public sealed class StreamOptions
    {
        /// <summary>Field holding the event time (gets the event_time role). Without it, events are stamped with their arrival time.</summary>
        public string EventTimeField { get; set; }

        /// <summary>Key field: rows are upserted by it (state per entity) instead of appended.</summary>
        public string KeyField { get; set; }

        /// <summary>Field identifying an event for de-duplication (SPEC §10 去重).</summary>
        public string EventIdField { get; set; }

        /// <summary>How long event ids are remembered for de-duplication.</summary>
        public TimeSpan DedupWindow { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>Events older than the watermark (latest event time minus this) are late and are not applied (SPEC §10 乱序事件处理).</summary>
        public TimeSpan? AllowedLateness { get; set; }

        /// <summary>Rows older than this (by event time, relative to the latest) are removed (SPEC §10 数据保留期限).</summary>
        public TimeSpan? Retention { get; set; }
        public long? MaxRows { get; set; }

        public int Capacity { get; set; } = 10_000;
        public OverflowPolicy Overflow { get; set; } = OverflowPolicy.KeepAll;

        /// <summary>Processing cadence: pending events are applied together at most this often (0: as soon as possible).</summary>
        public TimeSpan ComputeInterval { get; set; }

        /// <summary>Presentation cadence: <see cref="DataStream.Published"/> fires at most this often, with a consistent state (SPEC §10 三种节奏相互独立).</summary>
        public TimeSpan PublishInterval { get; set; }
    }

    public sealed class StreamStats
    {
        public long Received;
        public long Applied;
        public long Duplicates;
        public long Late;
        public long Coalesced;
        public long Dropped;
        public long Rejected;

        /// <summary>Events that could not be stored (wrong types, constraint violations); the rest of their batch is kept.</summary>
        public long Invalid;

        /// <summary>Keyed events older (by event time) than the state already stored; not applied.</summary>
        public long Superseded;
        public long Expired;
        public int Pending;
        public DateTimeOffset? Watermark;
        public DateTimeOffset? LatestEventTime;
        public DateTimeOffset? LastProcessed;
    }

    /// <summary>A consistent state published at the presentation cadence.</summary>
    public sealed class StreamSnapshot
    {
        internal StreamSnapshot(long version, DateTimeOffset presentedAt, DateTimeOffset? watermark, DateTimeOffset? latestEventTime, long applied)
        {
            Version = version; PresentedAt = presentedAt; Watermark = watermark; LatestEventTime = latestEventTime; Applied = applied;
        }

        /// <summary>Version of the stream's table this snapshot reflects.</summary>
        public long Version { get; }

        /// <summary>Presentation time: when the app was told.</summary>
        public DateTimeOffset PresentedAt { get; }
        public DateTimeOffset? Watermark { get; }
        public DateTimeOffset? LatestEventTime { get; }
        public long Applied { get; }
    }

    /// <summary>
    /// A live data stream materialized as a table (SPEC §10): events are received (any thread,
    /// any rate), processed in batches at the compute cadence — de-duplicated, late events set
    /// aside, upserted by key or appended, old rows expired — and announced at the presentation
    /// cadence. Queries, views and bindings read the table, so static, refreshed and live data
    /// use the same application code. Event time, processing time (<c>_received_at</c>) and
    /// presentation time (<see cref="StreamSnapshot.PresentedAt"/>) are kept apart.
    /// </summary>
    public sealed class DataStream : IDisposable
    {
        public const string ReceivedAtField = "_received_at";

        private readonly DataContext _context;
        private readonly object _sync = new object();
        private readonly LinkedList<(Dictionary<string, object> Row, DateTimeOffset EventTime, DateTimeOffset ReceivedAt)> _pending = new LinkedList<(Dictionary<string, object>, DateTimeOffset, DateTimeOffset)>();
        private readonly Dictionary<object, LinkedListNode<(Dictionary<string, object> Row, DateTimeOffset EventTime, DateTimeOffset ReceivedAt)>> _pendingByKey = new Dictionary<object, LinkedListNode<(Dictionary<string, object>, DateTimeOffset, DateTimeOffset)>>(ValueEqualityComparer.Instance);
        private readonly Dictionary<object, DateTimeOffset> _seenIds = new Dictionary<object, DateTimeOffset>(ValueEqualityComparer.Instance);
        private readonly StreamStats _stats = new StreamStats();
        private readonly List<TaskCompletionSource<bool>> _waiting = new List<TaskCompletionSource<bool>>();
        private IDataTimer _computeTimer, _publishTimer;
        private bool _computeScheduled, _publishScheduled, _disposed;
        private DateTimeOffset _lastPublish = DateTimeOffset.MinValue;
        private long _publishedVersion = -1;

        internal DataStream(DataContext context, string name, Schema schema, StreamOptions options)
        {
            _context = context;
            Name = name;
            Options = options ?? new StreamOptions();
            var b = Schema.Builder();
            foreach (var f in schema.Fields)
            {
                var field = f;
                if (f.Name == Options.EventTimeField) field = field.WithRole(FieldRoles.EventTime);
                if (f.Name == Options.KeyField) field = new Field(f.Name, f.Type, false).WithSemanticType(f.SemanticType);
                b.Add(field);
            }
            if (!schema.Contains(ReceivedAtField)) b.Add(new Field(ReceivedAtField, DataType.Timestamp).WithDescription("Processing time: when DataCore received the event"));
            if (Options.EventTimeField == null) { b.Add(new Field("_event_time", DataType.Timestamp).WithRole(FieldRoles.EventTime)); Options.EventTimeField = "_event_time"; }
            if (Options.KeyField != null) b.PrimaryKey(Options.KeyField);
            Table = context.Datasets.TryGet(name, out var existing) ? (DataTable)existing : context.Datasets.CreateTable(name, b.Build(), "Live stream " + name);
        }

        public string Name { get; }
        public StreamOptions Options { get; }

        /// <summary>The materialized state (read it with queries, views and bindings).</summary>
        public DataTable Table { get; }

        public StreamStats Stats { get { lock (_sync) { _stats.Pending = _pending.Count; return Copy(_stats); } } }

        /// <summary>Raised at the presentation cadence with the state to show (any thread; Unity components post to the main thread).</summary>
        public event Action<StreamSnapshot> Published;

        private IDataScheduler Scheduler => _context.Platform.Scheduler;

        /// <summary>Receives an event; false when refused (only with <see cref="OverflowPolicy.Backpressure"/> and a full buffer).</summary>
        public bool TryAppend(IDictionary<string, object> record, DateTimeOffset? eventTime = null) => Append(record, eventTime, countRejection: true);

        private bool Append(IDictionary<string, object> record, DateTimeOffset? eventTime, bool countRejection)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            var now = DateTimeOffset.UtcNow;
            var row = new Dictionary<string, object>(record, StringComparer.Ordinal);
            DateTimeOffset t = now;
            if (eventTime.HasValue) t = eventTime.Value;
            else if (row.TryGetValue(Options.EventTimeField, out var v) && v != null)
            {
                // The event's own time, in whatever form it came (text from JSON included); never replaced by "now".
                try
                {
                    t = v is string text ? (DateTimeOffset)DataValues.Cast(text, DataType.Timestamp)
                        : (DateTimeOffset)DataValues.Normalize(v is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : v, DataType.Timestamp);
                }
                catch (Exception ex) when (ex is DataTypeMismatchException || ex is FormatException || ex is InvalidCastException) { lock (_sync) { _stats.Received++; _stats.Invalid++; } return false; }
            }
            row[Options.EventTimeField] = t;
            row[ReceivedAtField] = now;
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException("stream " + Name);
                _stats.Received++;
                if (Options.Overflow == OverflowPolicy.CoalesceByKey && Options.KeyField != null && row.TryGetValue(Options.KeyField, out var key) && key != null
                    && _pendingByKey.TryGetValue(key, out var node))
                {
                    node.Value = (row, t, now);   // the newer state replaces the pending one
                    _stats.Coalesced++;
                    ScheduleCompute();
                    return true;
                }
                if (_pending.Count >= Options.Capacity)
                {
                    switch (Options.Overflow)
                    {
                        case OverflowPolicy.Backpressure: if (countRejection) _stats.Rejected++; else _stats.Received--; return false;
                        case OverflowPolicy.DropOldest:
                            var first = _pending.First;
                            RemovePending(first);
                            _stats.Dropped++;
                            break;
                    }
                }
                var added = _pending.AddLast((row, t, now));
                if (Options.KeyField != null && row.TryGetValue(Options.KeyField, out var k) && k != null) _pendingByKey[k] = added;
                ScheduleCompute();
                return true;
            }
        }

        /// <summary>Receives an event, waiting for buffer space under backpressure.</summary>
        public async Task AppendAsync(IDictionary<string, object> record, DateTimeOffset? eventTime = null, CancellationToken ct = default)
        {
            bool first = true;
            while (!Append(record, eventTime, countRejection: first))
            {
                first = false;
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_sync) { if (_pending.Count < Options.Capacity) continue; _waiting.Add(tcs); }
                using (ct.Register(() => tcs.TrySetCanceled())) await tcs.Task.ConfigureAwait(false);
            }
        }

        private void RemovePending(LinkedListNode<(Dictionary<string, object> Row, DateTimeOffset EventTime, DateTimeOffset ReceivedAt)> node)
        {
            _pending.Remove(node);
            if (Options.KeyField != null && node.Value.Row.TryGetValue(Options.KeyField, out var k) && k != null
                && _pendingByKey.TryGetValue(k, out var n) && n == node) _pendingByKey.Remove(k);
        }

        private void ScheduleCompute()
        {
            if (_computeScheduled) return;
            _computeScheduled = true;
            if (Options.ComputeInterval > TimeSpan.Zero)
            {
                _computeTimer ??= Scheduler.CreateTimer(Process);
                _computeTimer.Schedule((int)Options.ComputeInterval.TotalMilliseconds);
            }
            else Scheduler.Run(() => { Process(); return true; }, CancellationToken.None);
        }

        /// <summary>Applies pending events now (the compute step; also runs on its own cadence).</summary>
        private readonly object _processLock = new object();

        public void Process()
        {
            // One batch at a time, in order: an earlier batch can never land after a later one.
            lock (_processLock) ProcessBatch();
        }

        private void ProcessBatch()
        {
            List<(Dictionary<string, object> Row, DateTimeOffset EventTime, DateTimeOffset ReceivedAt)> batch;
            List<TaskCompletionSource<bool>> release;
            lock (_sync)
            {
                _computeScheduled = false;
                if (_disposed) return;
                batch = _pending.ToList();
                _pending.Clear();
                _pendingByKey.Clear();
                release = _waiting.ToList();
                _waiting.Clear();
            }
            foreach (var w in release) w.TrySetResult(true);
            if (batch.Count == 0) return;
            var keep = new List<Dictionary<string, object>>();
            DateTimeOffset? latest;
            lock (_sync)
            {
                latest = _stats.LatestEventTime;
                foreach (var e in batch.OrderBy(e => e.ReceivedAt))   // arrival order drives the watermark (late = older than it)
                {
                    if (Options.EventIdField != null && e.Row.TryGetValue(Options.EventIdField, out var id) && id != null)
                    {
                        if (_seenIds.ContainsKey(id)) { _stats.Duplicates++; continue; }
                        _seenIds[id] = e.EventTime;
                    }
                    var watermark = latest.HasValue && Options.AllowedLateness.HasValue ? latest.Value - Options.AllowedLateness.Value : (DateTimeOffset?)null;
                    if (watermark.HasValue && e.EventTime < watermark.Value) { _stats.Late++; continue; }
                    if (!latest.HasValue || e.EventTime > latest.Value) latest = e.EventTime;
                    keep.Add(e.Row);
                }
                _stats.LatestEventTime = latest;
                if (latest.HasValue && Options.AllowedLateness.HasValue) _stats.Watermark = latest.Value - Options.AllowedLateness.Value;
                // Forget ids older than the de-duplication window.
                if (latest.HasValue && _seenIds.Count > 0)
                    foreach (var old in _seenIds.Where(kv => kv.Value < latest.Value - Options.DedupWindow).Select(kv => kv.Key).ToList()) _seenIds.Remove(old);
            }
            var options = new WriteOptions { Source = "stream:" + Name, EventTime = latest };
            long invalid = 0, superseded = 0;
            if (keep.Count > 0)
            {
                List<Dictionary<string, object>> write;
                if (Options.KeyField != null)
                {
                    // Per key, the latest event time wins — within the batch and against the stored state (late events never roll state back).
                    write = new List<Dictionary<string, object>>();
                    foreach (var g in keep.GroupBy(r => r.TryGetValue(Options.KeyField, out var k) ? k : null, ValueEqualityComparer.Instance))
                    {
                        var newest = g.OrderBy(r => (DateTimeOffset)r[Options.EventTimeField]).Last();
                        superseded += g.Count() - 1;
                        var stored = g.Key == null ? null : Table.Find(g.Key);
                        if (stored != null && stored[Options.EventTimeField] is DateTimeOffset st && st > (DateTimeOffset)newest[Options.EventTimeField]) { superseded++; continue; }
                        write.Add(newest);
                    }
                }
                else write = keep;
                try
                {
                    if (Options.KeyField != null) Table.UpsertMany(write.Select(r => (IDictionary<string, object>)r), options);
                    else Table.InsertMany(write.Select(r => (IDictionary<string, object>)r), options);
                }
                catch (DataCoreException)
                {
                    // One bad event must not lose the valid ones (SPEC §10): write one by one, count the bad.
                    foreach (var r in write)
                    {
                        try
                        {
                            if (Options.KeyField != null) Table.Upsert(r, options); else Table.Insert(r, options);
                        }
                        catch (DataCoreException ex) { invalid++; _context.Diagnostics.Record("stream", "event rejected: " + ex.Message, Name); }
                    }
                }
            }
            long expired = 0;
            if (Options.Retention.HasValue && latest.HasValue)
            {
                var cutoff = latest.Value - Options.Retention.Value;
                expired += Table.DeleteWhere(r => r[Options.EventTimeField] is DateTimeOffset t && t < cutoff, options);
            }
            if (Options.MaxRows.HasValue && Table.Count > Options.MaxRows.Value)
            {
                var drop = new HashSet<RowKey>(Table.Records.OrderBy(r => (DateTimeOffset?)r[Options.EventTimeField]).Take((int)(Table.Count - Options.MaxRows.Value)).Select(r => r.Key));
                expired += Table.DeleteWhere(r => drop.Contains(r.Key), options);
            }
            lock (_sync)
            {
                _stats.Applied += keep.Count - invalid - superseded;
                _stats.Invalid += invalid;
                _stats.Superseded += superseded;
                _stats.Expired += expired;
                _stats.LastProcessed = DateTimeOffset.UtcNow;
            }
            SchedulePublish();
        }

        private void SchedulePublish()
        {
            lock (_sync)
            {
                if (_publishScheduled || _disposed) return;
                var wait = _lastPublish + Options.PublishInterval - DateTimeOffset.UtcNow;
                if (Options.PublishInterval <= TimeSpan.Zero || wait <= TimeSpan.Zero) { _publishScheduled = true; }
                else
                {
                    _publishScheduled = true;
                    _publishTimer ??= Scheduler.CreateTimer(Publish);
                    _publishTimer.Schedule((int)Math.Max(1, wait.TotalMilliseconds));
                    return;
                }
            }
            Publish();
        }

        private void Publish()
        {
            StreamSnapshot snap;
            lock (_sync)
            {
                _publishScheduled = false;
                if (_disposed) return;
                long v = Table.Version;
                if (v == _publishedVersion) return;
                _publishedVersion = v;
                _lastPublish = DateTimeOffset.UtcNow;
                snap = new StreamSnapshot(v, _lastPublish, _stats.Watermark, _stats.LatestEventTime, _stats.Applied);
            }
            Published?.Invoke(snap);
        }

        private static StreamStats Copy(StreamStats s) => new StreamStats
        {
            Received = s.Received, Applied = s.Applied, Duplicates = s.Duplicates, Late = s.Late, Coalesced = s.Coalesced, Dropped = s.Dropped,
            Rejected = s.Rejected, Invalid = s.Invalid, Superseded = s.Superseded, Expired = s.Expired, Pending = s.Pending, Watermark = s.Watermark, LatestEventTime = s.LatestEventTime, LastProcessed = s.LastProcessed
        };

        // ── Live sources ───────────────────────────────────────────

        private readonly List<StreamFeed> _feeds = new List<StreamFeed>();

        /// <summary>The live sources feeding this stream.</summary>
        public IReadOnlyList<StreamFeed> Feeds { get { lock (_feeds) return _feeds.ToList(); } }

        /// <summary>
        /// Feeds the stream from a topic (SPEC §6 IoT, §10): JSON messages become events with this
        /// stream's fields, event-time field and key; everything then goes through the stream's
        /// de-duplication, lateness and <see cref="StreamOptions.Overflow"/> rules. The endpoint picks
        /// the transport (<c>mqtt://</c>, <c>mqtts://</c>, <c>mqtt+wss://</c>, <c>wss://</c>, <c>memory://</c> …).
        /// </summary>
        public async Task<StreamFeed> ConnectAsync(StreamFeedOptions options, CancellationToken ct = default)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrEmpty(options.Topic)) throw new ArgumentException("A stream feed needs a topic.", nameof(options));
            // The source sees the stream's own fields (not the processing-time columns DataCore adds).
            var b = Schema.Builder();
            foreach (var f in Table.Schema.Fields)
                if (f.Name != ReceivedAtField && !(f.Name == "_event_time" && Options.EventTimeField == "_event_time")) b.Add(new Field(f.Name, f.Type));
            var schema = b.Build();
            var conn = new Connectivity.ConnectionOptions { CredentialKey = options.Connection?.CredentialKey, Timeout = options.Connection?.Timeout, Retry = options.Connection?.Retry ?? Connectivity.RetryPolicy.Default };
            if (options.Connection != null) foreach (var kv in options.Connection.Properties) conn[kv.Key] = kv.Value;
            if (conn["schema"] == null) conn["schema"] = schema.ToJson().ToJson();
            var connector = options.Connector ?? new Connectivity.MessageConnector(_context.Transports);
            if (connector is Connectivity.DataConnectorBase cb) cb.Attach(_context.Platform);
            var feed = new StreamFeed(_context, this, connector, new StreamFeedOptions
            {
                Connection = conn, Topic = options.Topic, PublishTopic = options.PublishTopic, AllowPublish = options.AllowPublish, Connector = connector
            }, schema);
            lock (_sync) if (_disposed) throw new ObjectDisposedException("stream " + Name);
            lock (_feeds) _feeds.Add(feed);
            try { await feed.StartAsync(ct).ConfigureAwait(false); }
            catch { feed.Dispose(); throw; }
            return feed;
        }

        internal void Detach(StreamFeed feed) { lock (_feeds) _feeds.Remove(feed); }

        public void Dispose()
        {
            foreach (var f in Feeds) f.Dispose();
            List<TaskCompletionSource<bool>> release;
            lock (_sync) { _disposed = true; release = _waiting.ToList(); _waiting.Clear(); }
            foreach (var w in release) w.TrySetCanceled();
            _computeTimer?.Dispose();
            _publishTimer?.Dispose();
        }
    }

    /// <summary>The live streams of a context (SPEC §10; also app/game/simulation events as a data source, SPEC §6).</summary>
    public sealed class StreamCollection : IDisposable
    {
        private readonly DataContext _context;
        private readonly Dictionary<string, DataStream> _items = new Dictionary<string, DataStream>(StringComparer.Ordinal);

        internal StreamCollection(DataContext context) { _context = context; }

        public DataStream Create(string name, Schema schema, StreamOptions options = null)
        {
            lock (_items)
            {
                if (_items.ContainsKey(name)) throw new InvalidOperationException($"A stream named '{name}' already exists.");
                var s = new DataStream(_context, name, schema, options);
                _items[name] = s;
                return s;
            }
        }

        public bool TryGet(string name, out DataStream s) { lock (_items) return _items.TryGetValue(name ?? "", out s); }
        public DataStream this[string name] => TryGet(name, out var s) ? s : throw new ResourceNotFoundException("stream", name);
        public IReadOnlyList<DataStream> All { get { lock (_items) return _items.Values.ToList(); } }

        public void Dispose()
        {
            foreach (var s in All) s.Dispose();
        }
    }

    /// <summary>Replays recorded events into a stream, keeping their spacing in event time (SPEC §10 回放).</summary>
    public static class StreamReplay
    {
        /// <param name="speed">1 = real time, 10 = ten times faster, 0 = as fast as possible.</param>
        public static async Task<int> ReplayAsync(DataContext context, string dataset, string timeField, DataStream target, double speed = 1, CancellationToken ct = default)
        {
            var rows = context.Queries.Execute(Plan.Query.From(dataset).OrderBy(timeField).Plan);
            DateTimeOffset? previous = null;
            int n = 0;
            int ti = rows.Schema.IndexOf(timeField);
            foreach (var r in rows.ToDictionaries())
            {
                ct.ThrowIfCancellationRequested();
                var t = (DateTimeOffset)rows.Rows[n][ti];
                if (previous.HasValue && speed > 0)
                    await Connectivity.Async.Delay(context.Platform, TimeSpan.FromTicks((long)((t - previous.Value).Ticks / speed)), ct).ConfigureAwait(false);
                previous = t;
                await target.AppendAsync(r, t, ct).ConfigureAwait(false);
                n++;
            }
            target.Process();
            return n;
        }
    }
}
