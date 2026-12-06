using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Reactive
{
    /// <summary>A structured diagnostic event (SPEC §3 Observability).</summary>
    public sealed class DiagnosticEvent
    {
        internal DiagnosticEvent(DateTimeOffset at, string category, string message, string subject)
        {
            At = at;
            Category = category;
            Message = message;
            Subject = subject;
        }

        public DateTimeOffset At { get; }

        /// <summary><c>query</c>, <c>view</c>, <c>commit</c>, …</summary>
        public string Category { get; }
        public string Message { get; }

        /// <summary>What it is about (view name, dataset, …).</summary>
        public string Subject { get; }

        public override string ToString() => $"{At:HH:mm:ss.fff} [{Category}] {Subject}: {Message}";
    }

    /// <summary>A point-in-time summary of a view, for monitors and agents.</summary>
    public sealed class ViewStatus
    {
        public string Name { get; internal set; }
        public ViewState State { get; internal set; }
        public long OutputVersion { get; internal set; }
        public int Rows { get; internal set; }
        public int Subscribers { get; internal set; }
        public long ComputeCount { get; internal set; }
        public TimeSpan LastDuration { get; internal set; }
        public long EstimatedBytes { get; internal set; }
        public bool IsStale { get; internal set; }
        public IReadOnlyCollection<string> Dependencies { get; internal set; }
    }

    /// <summary>
    /// Runtime observability of a context (SPEC §3 Observability, §16 Runtime Monitor, §15.1
    /// Monitoring): counters, view states, cache size and a bounded log of structured events.
    /// </summary>
    public sealed class DataDiagnostics
    {
        private readonly DataContext _context;
        private readonly object _sync = new object();
        private readonly Queue<DiagnosticEvent> _events = new Queue<DiagnosticEvent>();
        private long _queries;
        private long _queryTicks;
        private long _rowsScanned;

        internal DataDiagnostics(DataContext context) { _context = context; }

        /// <summary>How many events are kept. Default 500.</summary>
        public int Capacity { get; set; } = 500;

        /// <summary>Raised for every event (for live monitors).</summary>
        public event Action<DiagnosticEvent> EventRecorded;

        public long QueriesExecuted => Interlocked.Read(ref _queries);
        public TimeSpan QueryTime => TimeSpan.FromTicks(Interlocked.Read(ref _queryTicks));
        public long RowsScanned => Interlocked.Read(ref _rowsScanned);

        public IReadOnlyList<DiagnosticEvent> Events { get { lock (_sync) return _events.ToList(); } }

        public void Record(string category, string message, string subject = null)
        {
            var e = new DiagnosticEvent(DateTimeOffset.UtcNow, category, message, subject);
            lock (_sync)
            {
                _events.Enqueue(e);
                while (_events.Count > Math.Max(1, Capacity)) _events.Dequeue();
            }
            EventRecorded?.Invoke(e);
        }

        private readonly Queue<(TimeSpan Elapsed, string Summary, DateTimeOffset At)> _recentQueries = new Queue<(TimeSpan, string, DateTimeOffset)>();
        private readonly Dictionary<string, Queue<DateTimeOffset>> _commits = new Dictionary<string, Queue<DateTimeOffset>>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _changedRecords = new Dictionary<string, long>(StringComparer.Ordinal);

        internal void QueryExecuted(TimeSpan elapsed, long scanned, int rows, string summary)
        {
            Interlocked.Increment(ref _queries);
            Interlocked.Add(ref _queryTicks, elapsed.Ticks);
            Interlocked.Add(ref _rowsScanned, scanned);
            lock (_sync)
            {
                _recentQueries.Enqueue((elapsed, summary, DateTimeOffset.UtcNow));
                while (_recentQueries.Count > 256) _recentQueries.Dequeue();
            }
            Record("query", $"{rows} rows, {scanned} scanned, {elapsed.TotalMilliseconds:0.#} ms", summary);
        }

        /// <summary>Called for every commit: feeds the update rates (SPEC §3 数据更新频率).</summary>
        internal void Committed(IEnumerable<DataChangeSet> sets)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_sync)
                foreach (var cs in sets)
                {
                    if (!_commits.TryGetValue(cs.DatasetName, out var q)) _commits[cs.DatasetName] = q = new Queue<DateTimeOffset>();
                    q.Enqueue(now);
                    while (q.Count > 0 && now - q.Peek() > TimeSpan.FromMinutes(1)) q.Dequeue();
                    _changedRecords[cs.DatasetName] = (_changedRecords.TryGetValue(cs.DatasetName, out var n) ? n : 0) + cs.Changes.Count;
                }
        }

        /// <summary>Commits per minute per dataset over the last minute.</summary>
        public IReadOnlyDictionary<string, int> UpdatesPerMinute()
        {
            var now = DateTimeOffset.UtcNow;
            lock (_sync)
                return _commits.ToDictionary(kv => kv.Key, kv => kv.Value.Count(t => now - t <= TimeSpan.FromMinutes(1)), StringComparer.Ordinal);
        }

        /// <summary>Durations of recent queries: count, p50, p95, max — and the slowest ones.</summary>
        public QueryTimings Timings()
        {
            List<(TimeSpan Elapsed, string Summary, DateTimeOffset At)> q;
            lock (_sync) q = _recentQueries.ToList();
            var ms = q.Select(x => x.Elapsed.TotalMilliseconds).OrderBy(x => x).ToList();
            double P(double p) => ms.Count == 0 ? 0 : ms[Math.Min(ms.Count - 1, (int)Math.Ceiling(p * ms.Count) - 1 < 0 ? 0 : (int)Math.Ceiling(p * ms.Count) - 1)];
            return new QueryTimings(ms.Count, P(0.5), P(0.95), ms.Count == 0 ? 0 : ms[ms.Count - 1],
                q.OrderByDescending(x => x.Elapsed).Take(10).Select(x => $"{x.Elapsed.TotalMilliseconds:0.#} ms {x.Summary}").ToList());
        }

        /// <summary>
        /// Everything a runtime monitor shows (SPEC §3 可观测性, §16 Runtime Monitor): subscriptions, views,
        /// jobs, sources and streams, update rates, cache and memory estimates, query timings, recent events.
        /// </summary>
        public RuntimeSnapshot Snapshot()
        {
            var datasets = _context.Datasets.All.ToList();
            long dataBytes = datasets.Sum(d => d is DataTable t ? (long)t.Count * Math.Max(1, t.Schema.Fields.Count) * 24
                : d is DataGraph g ? ((long)g.NodeCount * Math.Max(1, g.NodeSchema.Fields.Count) + (long)g.EdgeCount * 4) * 24 : 0);
            var jobs = _context.Jobs.All;
            return new RuntimeSnapshot
            {
                At = DateTimeOffset.UtcNow,
                Context = _context.Name,
                Datasets = datasets.Count,
                ChangeSubscribers = ChangeSubscribers,
                Views = Views(),
                ActiveJobs = jobs.Count(j => j.Status == Compute.JobStatus.Queued || j.Status == Compute.JobStatus.Running),
                Jobs = jobs.Take(20).Select(j => $"{j.Id} {j.Operator} {j.Status} {j.Progress:P0}").ToList(),
                Sources = _context.Sources.All.Select(x => $"{x.Name} {x.Mode} {x.Status.State}").ToList(),
                Streams = _context.Streams.All.Select(x => x.Name).ToList(),
                UpdatesPerMinute = UpdatesPerMinute(),
                CachedResultBytes = CachedResultBytes,
                EstimatedDataBytes = dataBytes,
                QueriesExecuted = QueriesExecuted,
                Timings = Timings(),
                PendingFrameWork = PendingFrameWork,
                LastFrameMs = LastFrameTime.TotalMilliseconds,
                RecentEvents = Events.Skip(Math.Max(0, Events.Count - 50)).ToList()
            };
        }

        /// <summary>Current state of every view.</summary>
        public IReadOnlyList<ViewStatus> Views()
            => _context.Views.All.Select(v => new ViewStatus
            {
                Name = v.Name,
                State = v.State,
                OutputVersion = v.OutputVersion,
                Rows = v.Computation.Result?.Count ?? 0,
                Subscribers = v.SubscriberCount,
                ComputeCount = v.Computation.ComputeCount,
                LastDuration = v.Computation.LastDuration,
                EstimatedBytes = v.Computation.EstimatedBytes,
                IsStale = v.IsStale,
                Dependencies = v.Dependencies
            }).ToList();

        public int ChangeSubscribers => _context.Changes.SubscriberCount;
        public long CachedResultBytes => _context.Views.CachedBytes;
        public int PendingFrameWork => DataCoreFrameLoop.Pending;
        public TimeSpan LastFrameTime => DataCoreFrameLoop.LastFrameTime;
    }

    public sealed class QueryTimings
    {
        internal QueryTimings(int count, double p50, double p95, double max, IReadOnlyList<string> slowest) { Count = count; P50Ms = p50; P95Ms = p95; MaxMs = max; Slowest = slowest; }
        public int Count { get; }
        public double P50Ms { get; }
        public double P95Ms { get; }
        public double MaxMs { get; }
        public IReadOnlyList<string> Slowest { get; }
    }

    /// <summary>A point-in-time view of a context's activity and resources.</summary>
    public sealed class RuntimeSnapshot
    {
        public DateTimeOffset At { get; internal set; }
        public string Context { get; internal set; }
        public int Datasets { get; internal set; }
        public int ChangeSubscribers { get; internal set; }
        public IReadOnlyList<ViewStatus> Views { get; internal set; }
        public int ActiveJobs { get; internal set; }
        public IReadOnlyList<string> Jobs { get; internal set; }
        public IReadOnlyList<string> Sources { get; internal set; }
        public IReadOnlyList<string> Streams { get; internal set; }
        public IReadOnlyDictionary<string, int> UpdatesPerMinute { get; internal set; }
        public long CachedResultBytes { get; internal set; }
        public long EstimatedDataBytes { get; internal set; }
        public long QueriesExecuted { get; internal set; }
        public QueryTimings Timings { get; internal set; }
        public int PendingFrameWork { get; internal set; }
        public double LastFrameMs { get; internal set; }
        public IReadOnlyList<DiagnosticEvent> RecentEvents { get; internal set; }

        /// <summary>Structured form for logs, tools and agents.</summary>
        public AroAro.DataCore.Serialization.JsonNode ToJson()
        {
            var J = (Func<object, AroAro.DataCore.Serialization.JsonNode>)AroAro.DataCore.Provenance.LineageStore.ValueJson;
            var upd = AroAro.DataCore.Serialization.JsonNode.Object();
            foreach (var kv in UpdatesPerMinute) upd.Set(kv.Key, kv.Value);
            return AroAro.DataCore.Serialization.JsonNode.Object().Set("at", At.ToString("o")).Set("context", Context).Set("datasets", Datasets)
                .Set("change_subscribers", ChangeSubscribers).Set("active_jobs", ActiveJobs)
                .Set("views", AroAro.DataCore.Serialization.JsonNode.Array(Views.Select(v => AroAro.DataCore.Serialization.JsonNode.Object().Set("name", v.Name).Set("state", v.State.ToString())
                    .Set("rows", v.Rows).Set("subscribers", v.Subscribers).Set("computes", v.ComputeCount).Set("last_ms", AroAro.DataCore.Serialization.JsonNode.From(v.LastDuration.TotalMilliseconds)).Set("bytes", v.EstimatedBytes))))
                .Set("jobs", J(Jobs)).Set("sources", J(Sources)).Set("streams", J(Streams)).Set("updates_per_minute", upd)
                .Set("cached_result_bytes", CachedResultBytes).Set("estimated_data_bytes", EstimatedDataBytes)
                .Set("queries", AroAro.DataCore.Serialization.JsonNode.Object().Set("count", QueriesExecuted).Set("p50_ms", AroAro.DataCore.Serialization.JsonNode.From(Timings.P50Ms)).Set("p95_ms", AroAro.DataCore.Serialization.JsonNode.From(Timings.P95Ms)).Set("max_ms", AroAro.DataCore.Serialization.JsonNode.From(Timings.MaxMs)).Set("slowest", J(Timings.Slowest)))
                .Set("frame", AroAro.DataCore.Serialization.JsonNode.Object().Set("pending", PendingFrameWork).Set("last_ms", AroAro.DataCore.Serialization.JsonNode.From(LastFrameMs)))
                .Set("events", AroAro.DataCore.Serialization.JsonNode.Array(RecentEvents.Select(e => AroAro.DataCore.Serialization.JsonNode.Object().Set("at", e.At.ToString("o")).Set("category", e.Category).Set("subject", e.Subject).Set("message", e.Message))));
        }
    }
}
