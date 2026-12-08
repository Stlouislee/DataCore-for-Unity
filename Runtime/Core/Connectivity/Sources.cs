using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>How a source's data is used (SPEC §6 数据接入模式).</summary>
    public enum SourceMode
    {
        /// <summary>Copied once into a local dataset, managed independently afterwards.</summary>
        Import,
        /// <summary>Read on demand; queries see it by name; filters and limits go to the source when it can.</summary>
        Reference,
        /// <summary>Like Reference, with a local cache (TTL) that also serves when the source is unreachable.</summary>
        CachedReference,
        /// <summary>Imported, then re-imported at an interval.</summary>
        ScheduledRefresh,
        /// <summary>Imported, then kept current from the source's live changes.</summary>
        LiveSubscription,
        /// <summary>
        /// Imported; local edits are tracked and written back to the source only by an explicit
        /// <see cref="DataSource.PushChangesAsync"/>, with write permission (SPEC §6 Synchronization: 受控写回).
        /// </summary>
        Synchronization
    }

    /// <summary>What an import does when the local dataset already exists (default: refuse, never silently overwrite).</summary>
    public enum ImportConflict { Fail, Replace, Append, Upsert }

    public sealed class SourceOptions
    {
        public SourceMode Mode { get; set; } = SourceMode.Reference;

        /// <summary>The dataset at the source (default: the source name).</summary>
        public string Dataset { get; set; }

        /// <summary>Local dataset for Import / ScheduledRefresh / LiveSubscription (default: the source name).</summary>
        public string Target { get; set; }

        /// <summary>Key fields of the local dataset (needed for upserts from refreshes and live changes).</summary>
        public IReadOnlyList<string> Key { get; set; }

        public ImportConflict IfExists { get; set; } = ImportConflict.Fail;
        public TimeSpan CacheTtl { get; set; } = TimeSpan.FromMinutes(5);
        public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>External sources are read-only unless this is set (SPEC §19 外部数据源默认只读).</summary>
        public bool AllowWrite { get; set; }

        /// <summary>Let whole query plans over this source run at the source (connectors with QueryExecution). They are remote execution and need <c>QueryOptions.AllowRemoteExecution</c>.</summary>
        public bool RemoteExecution { get; set; } = true;

        public ConnectionOptions Connection { get; set; } = new ConnectionOptions();

        /// <summary>
        /// A snapshot file (<see cref="SourceSnapshot"/>) served when the source is unreachable and there is
        /// no newer data, e.g. <c>shipped:/snapshots/traffic.parquet</c>. Read through the platform file system.
        /// </summary>
        public string Fallback { get; set; }

        /// <summary>
        /// Where the last data read successfully from the source is kept between runs, e.g.
        /// <c>persistent:/cache/traffic.parquet</c>; served (before <see cref="Fallback"/>) when the source is unreachable.
        /// Written by CachedReference fills and by refreshes; Reference mode only reads it.
        /// </summary>
        public string PersistentCache { get; set; }

        public static SourceOptions Import(string target = null, ImportConflict ifExists = ImportConflict.Fail) => new SourceOptions { Mode = SourceMode.Import, Target = target, IfExists = ifExists };
        public static SourceOptions Live(IReadOnlyList<string> key = null) => new SourceOptions { Mode = SourceMode.LiveSubscription, Key = key, IfExists = ImportConflict.Replace };
    }

    /// <summary>A registered external source (SPEC §4 DataSource): connector, settings, mode, status.</summary>
    public sealed partial class DataSource : IDisposable
    {
        private readonly SourceCollection _owner;
        private IDataSubscription _subscription;
        private IDataTimer _timer;
        private ConnectorQuerySource _querySource;
        internal GatewayExecutionProvider Provider;

        internal DataSource(SourceCollection owner, string name, IDataConnector connector, SourceOptions options)
        {
            _owner = owner; Name = name; Connector = connector; Options = options; Descriptor = connector.Describe();
            Ref = new DatasetRef(options.Dataset ?? name);
        }

        public string Name { get; }
        public IDataConnector Connector { get; }
        public ConnectorDescriptor Descriptor { get; }
        public SourceOptions Options { get; }
        public SourceMode Mode => Options.Mode;
        public DatasetRef Ref { get; }
        public ConnectionStatus Status { get; private set; } = new ConnectionStatus(ConnectionState.Disconnected);

        /// <summary>When the data this source serves was fetched (from the source, a persistent cache or a fallback snapshot).</summary>
        public DateTimeOffset? DataTime => Status.DataTime;
        public DateTimeOffset? LastRefresh { get; private set; }
        public Exception LastError { get; private set; }

        /// <summary>Local dataset holding the data (Import, ScheduledRefresh, LiveSubscription).</summary>
        public string Target => Options.Target ?? Name;

        /// <summary>Raised after every refresh or applied live change (any thread).</summary>
        public event Action<DataSource> Updated;
        public event Action<ConnectionStatus> StatusChanged;

        private DataContext Context => _owner.Context;

        /// <summary>The message of a source registered without connecting (restored from a project or definitions).</summary>
        public const string NotConnectedMessage = "not connected: restored without connecting; connect with context.Sources.ConnectAllAsync() or source.StartAsync()";

        /// <summary>False for a source registered without connecting (restored from a project): it has its settings but has not connected, read or used a credential.</summary>
        public bool IsStarted { get; private set; }

        private NotConnectedQuerySource _placeholder;

        /// <summary>Registered detached: status says not connected; queries over a Reference source report <see cref="SourceNotConnectedException"/>.</summary>
        internal void Detach(DateTimeOffset? dataTime)
        {
            LastRefresh = dataTime;
            Status = new ConnectionStatus(ConnectionState.Disconnected, NotConnectedMessage + (dataTime.HasValue ? $"; local data from {dataTime.Value:o}" : ""), dataTime);
            if (Mode == SourceMode.Reference || Mode == SourceMode.CachedReference)
                Context.Queries.RegisterSource(_placeholder = new NotConnectedQuerySource(Name), listInCatalog: false);
        }

        /// <summary>
        /// Connects a source registered without connecting (restored from a project): an explicit step, because
        /// connecting sends the source's credential to the source's address. Data already in its target is kept.
        /// Nothing happens if it is already started.
        /// </summary>
        public async Task StartAsync(CancellationToken ct = default)
        {
            if (IsStarted) return;
            await StartCoreAsync(ct, restore: true).ConfigureAwait(false);
            AroAro.DataCore.Workspaces.DataProject.DefineDeferred(Context);
        }

        /// <param name="restore">Restoring a saved source (a project): data already in the target dataset is kept, not read again.</param>
        internal async Task StartCoreAsync(CancellationToken ct, bool restore = false)
        {
            if (_placeholder != null) { Context.Queries.UnregisterSource(Name); _placeholder = null; }
            try { Status = await Connector.ConnectAsync(Options.Connection, ct).ConfigureAwait(false); }
            catch (Exception ex) when (HasFallback && !(ex is OperationCanceledException))
            {
                LastError = ex;   // offline at start: the fallback serves until the source answers
                Status = new ConnectionStatus(ConnectionState.Failed, ex.Message);
            }
            bool read = !(restore && Context.Datasets.Contains(Target));
            IsStarted = true;
            switch (Mode)
            {
                case SourceMode.Reference:
                case SourceMode.CachedReference:
                    _querySource = new ConnectorQuerySource(this);
                    Context.Queries.RegisterSource(_querySource, listInCatalog: false);
                    if (Descriptor.Can(ConnectorCapabilities.QueryExecution) && Options.RemoteExecution)
                        Context.Queries.RegisterProvider(Provider = new GatewayExecutionProvider(this));
                    break;
                case SourceMode.Import:
                    if (read) await RefreshAsync(Options.IfExists, ct).ConfigureAwait(false);
                    break;
                case SourceMode.ScheduledRefresh:
                    if (read) await RefreshAsync(Options.IfExists, ct).ConfigureAwait(false);
                    _timer = Context.Platform.Scheduler.CreateTimer(OnTimer);
                    _timer.Schedule((int)Options.RefreshInterval.TotalMilliseconds);
                    break;
                case SourceMode.Synchronization:
                    if (read) await RefreshAsync(Options.IfExists, ct).ConfigureAwait(false);
                    _local = Context.Changes.SubscribeRaw(Track, Target);
                    break;
                case SourceMode.LiveSubscription:
                    if (read) await RefreshAsync(Options.IfExists, ct).ConfigureAwait(false);
                    _subscription = Connector.Subscribe(new SubscriptionRequest(Ref) { Since = _cursor });
                    _subscription.Changed += Apply;
                    _subscription.StatusChanged += s => { Status = s; StatusChanged?.Invoke(s); };
                    _subscription.Start();
                    break;
            }
        }

        private string _cursor;
        private IDisposable _local;
        private readonly Dictionary<string, Pending> _pending = new Dictionary<string, Pending>(StringComparer.Ordinal);

        /// <summary>A tracked local change; <see cref="OldVersion"/> is the source version the row had when it was first changed.</summary>
        private struct Pending
        {
            public RowKey Key; public bool Inserted; public bool Deleted; public long Seq; public object OldVersion;
        }

        /// <summary>The source's optimistic-concurrency column (connection property <c>version_field</c>), if any.</summary>
        private string VersionField => Options.Connection?["version_field"];
        private long _seq;

        /// <summary>Local changes not yet written back (Synchronization mode).</summary>
        public int PendingChanges { get { lock (_pending) return _pending.Count; } }

        private void Track(DataChangeSet cs)
        {
            if (cs.Source == "source:" + Name) return;                  // our own refreshes
            lock (_pending)
                foreach (var c in cs.Changes)
                {
                    var k = c.Key.ToStorageString();
                    bool known = _pending.TryGetValue(k, out var prev);
                    bool wasNew = known ? prev.Inserted : c.IsInsert;
                    if (c.IsDelete && wasNew) { _pending.Remove(k); continue; }   // created and removed locally: nothing to send
                    // The version the source had: taken before the first local edit, so later edits (and deletes) are checked against it.
                    var vf = VersionField;
                    object oldVersion = known ? prev.OldVersion : vf != null && c.Before != null && c.Before.Schema.Contains(vf) ? c.Before[vf] : null;
                    _pending[k] = new Pending { Key = c.Key, Inserted = wasNew, Deleted = c.IsDelete, Seq = ++_seq, OldVersion = oldVersion };
                }
        }

        /// <summary>
        /// Writes the local changes back to the source (Synchronization mode): an explicit command that
        /// needs <see cref="SourceOptions.AllowWrite"/> and write-back permission (SPEC §19). New records
        /// go as appends, changed ones as upserts, removed ones as deletes; a connector that writes whole
        /// files gets the whole table. What the connector refuses stays pending, with the reason thrown.
        /// </summary>
        public async Task<WriteResult> PushChangesAsync(CancellationToken ct = default)
        {
            if (Mode != SourceMode.Synchronization) throw new InvalidOperationException($"'{Name}' is not in Synchronization mode.");
            var table = (DataTable)Context.Datasets[Target];
            List<(string K, Pending V)> items;
            lock (_pending) items = _pending.Select(kv => (kv.Key, kv.Value)).ToList();
            if (items.Count == 0) return new WriteResult(0);
            var schema = table.Schema;
            foreach (var f in schema.Fields.Where(f => f.HasRole(FieldRoles.Sensitive)))
                Context.Security.Demand(Security.DataAction.ReadSensitive, "dataset", table.Name, f.Name);   // writing them out needs the right to read them
            // Only what was sent is cleared: an edit made while the write was on its way stays pending.
            void Done(IEnumerable<(string K, Pending V)> sentItems)
            {
                lock (_pending) foreach (var it in sentItems) if (_pending.TryGetValue(it.K, out var now) && now.Seq == it.V.Seq) _pending.Remove(it.K);
            }
            object[] Row(DataRecord r) => schema.Fields.Select(f => r[f.Name]).ToArray();
            int written = 0;
            if (Descriptor.Name == "file")
            {
                var all = table.Records.Select(Row).ToList();
                written = (await WriteAsync(schema, all, ChangeOperation.Replace, ct).ConfigureAwait(false)).Written;
                Done(items);
                return new WriteResult(written);
            }
            var groups = new[]
            {
                (Op: ChangeOperation.Append, Items: items.Where(x => x.V.Inserted && !x.V.Deleted).ToList()),
                (Op: ChangeOperation.Upsert, Items: items.Where(x => !x.V.Inserted && !x.V.Deleted).ToList()),
                (Op: ChangeOperation.Delete, Items: items.Where(x => x.V.Deleted).ToList())
            }.Where(g => g.Items.Count > 0).ToList();
            var versionField = VersionField;
            int vIndex = versionField != null ? schema.IndexOf(versionField) : -1;
            List<object[]> Rows((ChangeOperation Op, List<(string K, Pending V)> Items) group)
            {
                var rows = new List<object[]>();
                foreach (var x in group.Items)
                {
                    object[] row;
                    if (group.Op == ChangeOperation.Delete)
                        row = schema.Fields.Select(f => schema.PrimaryKey.Contains(f.Name) ? x.V.Key.Parts[schema.PrimaryKey.ToList().IndexOf(f.Name)] : null).ToArray();
                    else if (table.Find(x.V.Key) is DataRecord r) row = Row(r);
                    else continue;
                    // Updates and deletes carry the version that was read, for the source's concurrency check.
                    if (vIndex >= 0 && group.Op != ChangeOperation.Append && x.V.OldVersion != null) row[vIndex] = x.V.OldVersion;
                    rows.Add(row);
                }
                return rows;
            }
            if (Connector is ITransactionalWriteConnector tw)
            {
                // All or nothing: one database transaction for the whole push; on failure everything stays pending.
                CheckWrite();
                var result = await tw.WriteAllAsync(groups.Select(g => new WriteRequest(Ref, g.Op, schema, Rows(g))).ToList(), ct).ConfigureAwait(false);
                Done(items);
                FollowVersions(table, result);
                return result;
            }
            foreach (var group in groups)
            {
                var result = await WriteAsync(schema, Rows(group), group.Op, ct).ConfigureAwait(false);
                written += result.Written;
                Done(group.Items);
                FollowVersions(table, result);
            }
            return new WriteResult(written);
        }

        /// <summary>Takes the source's new row versions into the local copy (as a source write: not tracked), so the next edit is not a false conflict.</summary>
        private void FollowVersions(DataTable table, WriteResult result)
        {
            var vf = VersionField;
            if (vf == null || result.Versions.Count == 0 || !table.Schema.Contains(vf)) return;
            var patches = result.Versions.Where(v => table.Find(v.Key.ToArray()) != null)
                .Select(v => ((object)v.Key.ToArray(), (IDictionary<string, object>)new Dictionary<string, object> { [vf] = v.Version })).ToList();
            if (patches.Count > 0) table.PatchMany(patches, new WriteOptions { Source = "source:" + Name });
        }

        private void OnTimer()
        {
            if (_disposed) return;
            _ = RefreshAsync(Options.Key != null ? ImportConflict.Upsert : ImportConflict.Replace, CancellationToken.None).ContinueWith(t =>
            {
                if (!_disposed) _timer?.Schedule((int)Options.RefreshInterval.TotalMilliseconds);
            }, TaskScheduler.Default);
        }

        /// <summary>Reads the whole dataset from the source into the local target.</summary>
        public async Task RefreshAsync(ImportConflict ifExists = ImportConflict.Replace, CancellationToken ct = default)
        {
            if (Mode == SourceMode.Reference || Mode == SourceMode.CachedReference) { _querySource.Expire(); Updated?.Invoke(this); return; }
            bool read = false;   // only a failed read (source unreachable) falls back; local write errors surface
            try
            {
                if (Connector is FileConnector fc && fc.ReadFile(Ref) is FormatResult fr && fr.IsGraph)
                {
                    _owner.WriteGraph(this, fr, ifExists);
                    LastRefresh = DateTimeOffset.UtcNow;
                    Updated?.Invoke(this);
                    return;
                }
                var rows = new List<object[]>();
                Schema schema = null;
                string token = null;
                bool paging = Descriptor.Can(ConnectorCapabilities.Paging);
                do
                {
                    var r = await Connector.ReadAsync(new ReadRequest(Ref) { PageToken = token }, ct).ConfigureAwait(false);
                    schema ??= r.Schema;
                    rows.AddRange(r.Rows);
                    _cursor = r.Cursor ?? _cursor;
                    token = paging ? r.NextPageToken : null;
                } while (token != null);
                read = true;
                _owner.Write(this, schema, rows, ifExists, ChangeOperation.Replace, null);
                LastRefresh = DateTimeOffset.UtcNow;
                LastError = null;
                Fetched(schema, rows, LastRefresh.Value);
                Updated?.Invoke(this);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                LastError = ex;
                Context.Diagnostics.Record("source", "refresh failed: " + ex.Message, Name);
                if (!read && ImportFallback(ifExists, ex)) { Updated?.Invoke(this); return; }
                throw;
            }
        }

        private void Apply(ChangeBatch batch)
        {
            if (_disposed) return;
            if (batch.Operation == ChangeOperation.Delete && Options.Key == null)
            {
                Context.Diagnostics.Record("source", "deletes need key fields (SourceOptions.Key); batch ignored", Name);
                return;
            }
            try
            {
                _owner.Write(this, batch.Schema, batch.Rows, Options.Key != null ? ImportConflict.Upsert : ImportConflict.Append, batch.Operation,
                    batch.EventTimes?.FirstOrDefault(t => t.HasValue));
                LastRefresh = DateTimeOffset.UtcNow;
                Updated?.Invoke(this);
            }
            catch (Exception ex)
            {
                LastError = ex;
                Context.Diagnostics.Record("source", "live change failed: " + ex.Message, Name);
            }
        }

        /// <summary>
        /// Writes rows to the external source — only if <see cref="SourceOptions.AllowWrite"/> (SPEC §19).
        /// Not allowed inside a DataCore transaction: the remote side has its own consistency
        /// boundary (<see cref="ConnectorDescriptor.Consistency"/>), not a shared ACID transaction (SPEC §12.2).
        /// </summary>
        public Task<WriteResult> WriteAsync(Schema schema, IReadOnlyList<object[]> rows, ChangeOperation operation = ChangeOperation.Append, CancellationToken ct = default)
        {
            CheckWrite();
            return Connector.WriteAsync(new WriteRequest(Ref, operation, schema, rows), ct);
        }

        private void CheckWrite()
        {
            if (!Options.AllowWrite) throw new CapabilityNotSupportedException("source-write:" + Name, "external sources are read-only unless AllowWrite is set.");
            Context.Security.Demand(Security.DataAction.WriteBack, "source", Name, audit: true);
            if (!Descriptor.Can(ConnectorCapabilities.Write)) throw new CapabilityNotSupportedException("connector-write:" + Descriptor.Name, "this connector cannot write.");
            if (Context.CurrentTransaction != null)
                throw new InvalidOperationException($"Writes to the external source '{Name}' cannot join a DataCore transaction; its consistency boundary is {Descriptor.Consistency}.");
        }

        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _subscription?.Dispose();
            _local?.Dispose();
            _timer?.Dispose();
            if (_querySource != null) Context.Queries.UnregisterSource(Name);
            if (Provider != null) Context.Queries.UnregisterProvider(Provider);
        }

        /// <summary>Reads a remote dataset for queries: pages lazily (data larger than memory is never copied whole), pushes filters and limits down.</summary>
        internal sealed class ConnectorQuerySource : IPushdownSource, IColumnarQuerySource
        {
            /// <summary>Pages as column batches: columnar connectors' batches as they are, row pages cut into batches.</summary>
            public IEnumerable<ColumnBatch> ScanColumns(CancellationToken ct)
            {
                if (Cached)
                {
                    var c = Fill();
                    var cs = Target(c.Schema, c.Offline);
                    foreach (var b in ColumnBatch.Slices(cs, Conform(cs, c.Schema, c.Rows).ToList())) yield return b;
                    yield break;
                }
                DataResult page;
                FormatResult offline = null;
                try { page = Async.Wait(_src.Connector.ReadAsync(new ReadRequest(_src.Ref), ct)); _src.Reached(); }
                catch (Exception ex) when (_src.TryFallback(ex, out offline)) { page = null; }
                if (offline != null)
                {
                    var os = Target(offline.Schema, true);
                    foreach (var b in ColumnBatch.Slices(os, Conform(os, offline.Schema, offline.Rows).ToList())) yield return b;
                    yield break;
                }
                var target = Target(page.Schema, false);
                while (true)
                {
                    if (page.Batches != null && Same(target, page.Schema)) foreach (var b in page.Batches) yield return b;
                    else foreach (var b in ColumnBatch.Slices(target, Conform(target, page.Schema, page.Rows).ToList())) yield return b;
                    if (!Paging || page.NextPageToken == null) yield break;
                    ct.ThrowIfCancellationRequested();
                    page = Async.Wait(_src.Connector.ReadAsync(new ReadRequest(_src.Ref) { PageToken = page.NextPageToken }, ct));
                }
            }

            private readonly DataSource _src;
            private Schema _schema;
            private (DateTimeOffset At, List<object[]> Rows, Schema Schema, bool Offline) _cache;

            /// <summary>The schema queries see came from a fallback; it is replaced by the live one once the source answers.</summary>
            private bool _schemaFromFallback, _schemaStale;

            /// <summary>
            /// The schema rows are delivered in: the one queries already planned against (fixed until the source
            /// recovers from a fallback-derived schema). Fixes it from <paramref name="from"/> when there is none.
            /// </summary>
            private Schema Target(Schema from, bool offline)
            {
                lock (this)
                {
                    if (_schema == null) { _schema = from; _schemaFromFallback = offline; }
                    else if (!offline && _schemaFromFallback) _schemaStale = true;   // next query plans against the live schema
                    return _schema;
                }
            }

            private static bool Same(Schema a, Schema b)
            {
                if (ReferenceEquals(a, b)) return true;
                if (a.Fields.Count != b.Fields.Count) return false;
                for (int i = 0; i < a.Fields.Count; i++)
                    if (a.Fields[i].Name != b.Fields[i].Name || !a.Fields[i].Type.Equals(b.Fields[i].Type)) return false;
                return true;
            }

            /// <summary>
            /// Rows of <paramref name="from"/> as rows of <paramref name="target"/>, by field name: a field the
            /// rows lack is null, a field the target lacks is dropped, a different type converts only without loss
            /// (otherwise <see cref="DataTypeMismatchException"/> naming the field). Live and snapshot data never
            /// land under the wrong columns, whatever their column order.
            /// </summary>
            private IEnumerable<object[]> Conform(Schema target, Schema from, IEnumerable<object[]> rows)
            {
                if (Same(target, from)) return rows;
                var map = target.Fields.Select(f => from.IndexOf(f.Name)).ToArray();
                var convert = target.Fields.Select((f, i) => map[i] >= 0 && !from.Fields[map[i]].Type.Equals(f.Type)).ToArray();
                return rows.Select(r =>
                {
                    var o = new object[map.Length];
                    for (int i = 0; i < map.Length; i++)
                    {
                        if (map[i] < 0) continue;
                        var v = r[map[i]];
                        if (convert[i] && v != null)
                        {
                            if (!DataValues.TryNormalize(v, target.Fields[i].Type, out v, out var error))
                                throw new DataTypeMismatchException($"Source '{_src.Name}': field '{target.Fields[i].Name}' is {from.Fields[map[i]].Type} in the data served and {target.Fields[i].Type} in the schema queries use: {error}");
                        }
                        o[i] = v;
                    }
                    return o;
                });
            }

            public ConnectorQuerySource(DataSource src) { _src = src; }
            public string Name => _src.Name;
            public string EngineName => "connector:" + _src.Descriptor.Name;

            /// <summary>Reading brings data in; it does not send local data out (whole-plan execution is the remote part).</summary>
            public bool IsRemote => false;
            private bool Cached => _src.Mode == SourceMode.CachedReference;

            public Schema Schema
            {
                get
                {
                    lock (this)
                    {
                        if (_schemaStale) { _schema = null; _schemaStale = false; }
                        if (_schema != null) return _schema;
                    }
                    if (Cached) { var c = Fill(); return Target(c.Schema, c.Offline); }
                    return RemoteSchema();
                }
            }

            private Schema RemoteSchema()
            {
                try { var s = Async.Wait(_src.Connector.GetSchemaAsync(_src.Ref, CancellationToken.None)); return Target(s, false); }
                catch (Exception ex) when (_src.TryFallback(ex, out var offline)) { return Target(offline.Schema, true); }
            }

            public void Invalidate() { lock (this) { _cache = default; _schema = null; _schemaFromFallback = _schemaStale = false; _fetchedAt = null; } }

            /// <summary>When the in-memory cache was read from the source (or the fallback's capture time).</summary>
            private DateTimeOffset? _fetchedAt;

            /// <summary>Reads the source again on next use, keeping the old cache for offline fallback.</summary>
            public void Expire() { if (_cache.Rows != null) _cache = (DateTimeOffset.MinValue, _cache.Rows, _cache.Schema, _cache.Offline); }

            private (DateTimeOffset At, List<object[]> Rows, Schema Schema, bool Offline) Fill()
            {
                var c = _cache;
                if (c.Rows != null && DateTimeOffset.UtcNow - c.At < _src.Options.CacheTtl) return c;
                try
                {
                    var rows = Pages(null, null, CancellationToken.None, out var schema).ToList();
                    _cache = (DateTimeOffset.UtcNow, rows, schema, false);
                    _fetchedAt = _cache.At;
                    _src.LastRefresh = _cache.At;
                    _src.Fetched(schema, rows, _cache.At);
                    return _cache;
                }
                catch (Exception ex) when (c.Rows != null && !(ex is OperationCanceledException) && !(ex is Security.AccessDeniedException))
                {
                    // Offline: serve the last cache (SPEC §12.3 Offline Access).
                    _src.LastError = ex;
                    _src.Context.Diagnostics.Record("source", "unreachable, serving cache: " + ex.Message, _src.Name);
                    _src.ServingOffline(ex, _fetchedAt);
                    return c;
                }
                catch (Exception ex) when (_src.TryFallback(ex, out var offline))
                {
                    // Nothing in memory: the persistent cache or the fallback snapshot. The source is tried again on next use.
                    _cache = (DateTimeOffset.MinValue, offline.Rows, offline.Schema, true);
                    _fetchedAt = _src.DataTime;
                    return _cache;
                }
            }

            private IEnumerable<object[]> Pages(ScalarExpr filter, long? limit, CancellationToken ct, out Schema schema)
            {
                var first = Async.Wait(_src.Connector.ReadAsync(new ReadRequest(_src.Ref) { Filter = filter, Limit = limit }, ct));
                if (!Cached) _src.Reached();
                schema = first.Schema;
                return Rest(first, filter, limit, ct);
            }

            private bool Paging => _src.Descriptor.Can(ConnectorCapabilities.Paging);

            private IEnumerable<object[]> Rest(DataResult page, ScalarExpr filter, long? limit, CancellationToken ct)
            {
                long n = 0;
                while (true)
                {
                    foreach (var r in page.Rows) { if (limit.HasValue && n >= limit) yield break; n++; yield return r; }
                    if (!Paging || page.NextPageToken == null || (limit.HasValue && n >= limit)) yield break;
                    ct.ThrowIfCancellationRequested();
                    page = Async.Wait(_src.Connector.ReadAsync(new ReadRequest(_src.Ref) { Filter = filter, Limit = limit.HasValue ? limit - n : null, PageToken = page.NextPageToken }, ct));
                }
            }

            public IEnumerable<object[]> Scan(CancellationToken ct)
            {
                if (Cached) { var c = Fill(); return Conform(Target(c.Schema, c.Offline), c.Schema, c.Rows); }
                try { var rows = Pages(null, null, ct, out var schema); return Conform(Target(schema, false), schema, rows); }
                catch (Exception ex) when (_src.TryFallback(ex, out var offline)) { return Conform(Target(offline.Schema, true), offline.Schema, offline.Rows); }
            }

            public bool CanFilter(ScalarExpr predicate)
                => !Cached && _src.Descriptor.Can(ConnectorCapabilities.Pushdown) && _src.Connector is IPushdownConnector p && p.CanFilter(predicate);

            public IEnumerable<object[]> ScanWhere(ScalarExpr predicate, long? limit, CancellationToken ct)
            {
                if (Cached) return null;
                DataResult first;
                try { first = Async.Wait(_src.Connector.ReadAsync(new ReadRequest(_src.Ref) { Filter = predicate, Limit = limit }, ct)); _src.Reached(); }
                catch (Exception ex) when (_src.TryFallback(ex, out _)) { return null; }   // offline: the engine filters the fallback rows from Scan
                if (predicate != null && !first.FilterApplied) return null;   // declined at run time: the engine filters
                return Conform(Target(first.Schema, false), first.Schema, Rest(first, predicate, limit, ct));
            }
        }
    }

    /// <summary>Runs whole plans over a source at the source (SPEC §7.2 远程引擎).</summary>
    internal sealed class GatewayExecutionProvider : IExecutionProvider
    {
        private readonly DataSource _src;
        public GatewayExecutionProvider(DataSource src) { _src = src; }
        public string Name => "remote:" + _src.Name;
        public bool IsRemote => true;

        public bool CanExecute(PlanNode plan)
        {
            bool any = false;
            bool Ok(PlanNode p)
            {
                if (p is ScanNode s) { if (s.Dataset != _src.Name) return false; any = true; return true; }
                if (p is ComputeNode || p is ExtensionOperatorNode || false) return false;
                return p.Expressions.All(LocalFree) && p.Inputs.All(Ok);
            }
            return Ok(plan) && any && !(plan is ScanNode);
        }

        /// <summary>
        /// Expressions that do not depend on local state: parameters, list parameters, selections and
        /// subqueries (which may read local data) stay local — the plan then runs here (SPEC §17.2: no
        /// silent change of where data goes, and remote results must mean the same thing).
        /// </summary>
        private static bool LocalFree(ScalarExpr e)
            => !(e is ParameterExpr || e is SelectionExpr || e is InSubqueryExpr || e is ExistsExpr || (e is InExpr i && i.ListParameter != null)) && e.Children.All(LocalFree);

        public IEnumerable<object[]> Execute(PlanNode plan, IReadOnlyList<QueryField> fields, ParameterValues parameters, CancellationToken ct)
        {
            var remote = Rename(plan);
            var r = Async.Wait(_src.Connector.ReadAsync(new ReadRequest(_src.Ref) { Plan = remote }, ct));
            var order = fields.Select(f => r.Schema.IndexOf(f.BaseName)).ToArray();
            return r.Rows.Select(row => order.Select(i => i >= 0 ? row[i] : null).ToArray());
        }

        private PlanNode Rename(PlanNode p)
            => p is ScanNode s ? new ScanNode(_src.Ref.Path, s.Alias) : p.WithInputs(p.Inputs.Select(Rename).ToList());
    }

    /// <summary>A query reached a source that is registered but not connected (restored from a project).</summary>
    public sealed class SourceNotConnectedException : DataCoreException
    {
        public SourceNotConnectedException(string source)
            : base($"Source '{source}' is not connected (restored without connecting). Connect it with context.Sources.ConnectAllAsync() or source.StartAsync().") { Source = source; }
        public string Source { get; }
        public override string Code => "source_not_connected";
    }

    /// <summary>Stands in for a Reference source until it connects: queries fail with a clear message instead of reaching the network.</summary>
    internal sealed class NotConnectedQuerySource : IQuerySource
    {
        public NotConnectedQuerySource(string name) { Name = name; }
        public string Name { get; }
        public Schema Schema => throw new SourceNotConnectedException(Name);
        public bool IsRemote => false;   // sends nothing anywhere: it only refuses
        public IEnumerable<object[]> Scan(CancellationToken ct) => throw new SourceNotConnectedException(Name);
    }

    /// <summary>The external sources of a context (SPEC §22 <c>dc.Sources.Register</c>).</summary>
    public sealed class SourceCollection : IDisposable
    {
        private readonly Dictionary<string, DataSource> _items = new Dictionary<string, DataSource>(StringComparer.Ordinal);

        internal SourceCollection(DataContext context) { Context = context; }

        internal DataContext Context { get; }

        public IReadOnlyList<DataSource> All { get { lock (_items) return _items.Values.OrderBy(s => s.Name, StringComparer.Ordinal).ToList(); } }
        public bool TryGet(string name, out DataSource s) { lock (_items) return _items.TryGetValue(name ?? "", out s); }
        public DataSource this[string name] => TryGet(name, out var s) ? s : throw new ResourceNotFoundException("source", name);

        /// <summary>Registers a source and connects it (blocking). Prefer <see cref="RegisterAsync"/> on platforms without threads.</summary>
        public DataSource Register(string name, IDataConnector connector, SourceOptions options = null)
            => RegisterAsync(name, connector, options).GetAwaiter().GetResult();

        public Task<DataSource> RegisterAsync(string name, IDataConnector connector, SourceOptions options = null, CancellationToken ct = default)
            => RegisterAsync(name, connector, options, restore: false, ct);

        /// <summary>Registers a source; with <paramref name="restore"/> (opening a project) data already in its target is not read again.</summary>
        internal async Task<DataSource> RegisterAsync(string name, IDataConnector connector, SourceOptions options, bool restore, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A source needs a name.", nameof(name));
            if (connector == null) throw new ArgumentNullException(nameof(connector));
            options ??= new SourceOptions();
            if (connector is DataConnectorBase b) b.Attach(Context.Platform);
            if (connector is FileConnector f) f.Formats = Context.Formats;
            var src = new DataSource(this, name, connector, options);
            lock (_items)
            {
                if (_items.ContainsKey(name)) throw new InvalidOperationException($"A source named '{name}' already exists.");
                _items[name] = src;
            }
            try { await src.StartCoreAsync(ct, restore).ConfigureAwait(false); }
            catch
            {
                lock (_items) _items.Remove(name);
                src.Dispose();
                throw;
            }
            RegisterInCatalog(src);
            return src;
        }

        /// <summary>
        /// Registers a source with its settings but does not connect it: no network or file access, no credential
        /// used (projects and definitions restore their sources this way). Connect it with
        /// <see cref="DataSource.StartAsync"/> or <see cref="ConnectAllAsync"/>.
        /// </summary>
        internal DataSource RegisterDetached(string name, IDataConnector connector, SourceOptions options, DateTimeOffset? dataTime = null)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A source needs a name.", nameof(name));
            if (connector == null) throw new ArgumentNullException(nameof(connector));
            options ??= new SourceOptions();
            if (connector is DataConnectorBase b) b.Attach(Context.Platform);
            if (connector is FileConnector f) f.Formats = Context.Formats;
            var src = new DataSource(this, name, connector, options);
            lock (_items)
            {
                if (_items.ContainsKey(name)) throw new InvalidOperationException($"A source named '{name}' already exists.");
                _items[name] = src;
            }
            src.Detach(dataTime);
            RegisterInCatalog(src);
            return src;
        }

        /// <summary>
        /// Connects every source that is not started yet (e.g. after opening a project), then defines the saved views
        /// and queries that were waiting for them. A source that fails stays registered and not connected; the
        /// failures are returned, one line each.
        /// </summary>
        public async Task<IReadOnlyList<string>> ConnectAllAsync(CancellationToken ct = default)
        {
            var problems = new List<string>();
            foreach (var s in All.Where(x => !x.IsStarted))
            {
                try { await s.StartCoreAsync(ct, restore: true).ConfigureAwait(false); }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    problems.Add($"source '{s.Name}': {ex.Message}");
                    if (!s.IsStarted) s.Detach(s.LastRefresh);
                }
            }
            problems.AddRange(AroAro.DataCore.Workspaces.DataProject.DefineDeferred(Context));
            return problems;
        }

        private void RegisterInCatalog(DataSource src)
        {
            var name = src.Name;
            Context.Catalog.Register(new CatalogEntry(ResourceKinds.Connector, "source:" + name, name, src, src.Descriptor.Description,
                new[] { src.Descriptor.Name, src.Mode.ToString().ToLowerInvariant() },
                new Dictionary<string, string> { ["connector"] = src.Descriptor.Name, ["mode"] = src.Mode.ToString(), ["remote"] = src.Descriptor.IsRemote ? "true" : "false" }));
        }

        /// <summary>Registers a connector type from the registry by name (e.g. <c>file</c>, <c>http</c>, <c>gateway</c>).</summary>
        public DataSource Register(string name, string connectorType, SourceOptions options) => Register(name, Context.Connectors.Create(connectorType), options);

        /// <summary>Connects a connector with these options on this context's platform without registering it (SPEC §16 Connection Manager: 测试连接).</summary>
        public Task<ConnectionStatus> TestAsync(IDataConnector connector, ConnectionOptions options, CancellationToken ct = default)
        {
            if (connector is DataConnectorBase b) b.Attach(Context.Platform);
            if (connector is FileConnector f && f.Formats == null) f.Formats = Context.Formats;   // so Discover can recognise files
            return connector.ConnectAsync(options ?? new ConnectionOptions(), ct);
        }

        /// <summary>The datasets a connected connector offers, and the schema of one (预览远程 Schema).</summary>
        public Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(IDataConnector connector, CancellationToken ct = default) => connector.DiscoverAsync(ct);
        public Task<Schema> PreviewSchemaAsync(IDataConnector connector, string dataset, CancellationToken ct = default) => connector.GetSchemaAsync(new DatasetRef(dataset), ct);

        public bool Remove(string name)
        {
            DataSource s;
            lock (_items) { if (!_items.TryGetValue(name ?? "", out s)) return false; _items.Remove(name); }
            s.Dispose();
            Context.Catalog.Unregister(ResourceKinds.Connector, "source:" + name);
            return true;
        }

        /// <summary>Writes source rows into the local target according to the import policy.</summary>
        internal void Write(DataSource src, Schema schema, IReadOnlyList<object[]> rows, ImportConflict policy, ChangeOperation op, DateTimeOffset? eventTime)
        {
            var ctx = Context;
            string target = src.Target;
            var options = new WriteOptions { Source = "source:" + src.Name, EventTime = eventTime };
            IEnumerable<IDictionary<string, object>> Records(Schema s) => rows.Select(r => (IDictionary<string, object>)schema.Fields.Select((f, i) => (f.Name, r[i])).Where(x => s.Contains(x.Name)).ToDictionary(x => x.Name, x => x.Item2));
            if (!ctx.Datasets.TryGet(target, out var existing))
            {
                // Live sources may not know their schema until data arrives: create the table with the first rows.
                if (schema.Fields.Count == 0 || (rows.Count == 0 && src.Options.Key != null && src.Options.Key.Any(k => !schema.Contains(k)))) return;
                var b = Schema.Builder();
                foreach (var f in schema.Fields) b.Add(src.Options.Key != null && src.Options.Key.Contains(f.Name) ? new Field(f.Name, f.Type, false) : new Field(f.Name, f.Type));
                if (src.Options.Key != null) b.PrimaryKey(src.Options.Key.ToArray());
                var t = ctx.Datasets.CreateTable(target, b.Build(), $"From source '{src.Name}' ({src.Descriptor.Name})");
                t.InsertMany(Records(t.Schema), options);
                return;
            }
            if (!(existing is DataTable table)) throw new InvalidOperationException($"'{target}' is not a table.");
            switch (policy)
            {
                case ImportConflict.Fail: throw new InvalidOperationException($"Dataset '{target}' already exists; choose Replace, Append or Upsert (imports never overwrite silently).");
                case ImportConflict.Replace: table.Replace(Records(table.Schema), options); break;
                case ImportConflict.Append: table.InsertMany(Records(table.Schema), options); break;
                case ImportConflict.Upsert:
                    if (op == ChangeOperation.Delete) { var keys = Records(table.Schema).Select(r => table.Schema.PrimaryKey.Select(k => r[k]).ToArray()).ToList(); ctx.Transact(() => { foreach (var k in keys) table.Delete(k); }); }
                    else table.UpsertMany(Records(table.Schema), options);
                    break;
            }
        }

        /// <summary>Graph files (GraphML) become graphs: nodes with their attributes, edges with theirs.</summary>
        internal void WriteGraph(DataSource src, FormatResult r, ImportConflict policy)
        {
            var ctx = Context;
            if (ctx.Datasets.TryGet(src.Target, out _))
            {
                if (policy != ImportConflict.Replace) throw new InvalidOperationException($"Dataset '{src.Target}' already exists; graphs are re-imported with Replace.");
                ctx.Datasets.Drop(src.Target);
            }
            var eb = Schema.Builder();
            foreach (var f in r.EdgeSchema.Fields.Skip(2)) eb.Add(f);
            var g = ctx.Datasets.CreateGraph(src.Target, r.Schema, eb.Build(), $"From source '{src.Name}'");
            var nodeFields = r.Schema.Fields.Skip(1).ToList();
            g.AddNodes(r.Rows.Select(n => ((object)n[0], (IDictionary<string, object>)nodeFields.Select((f, i) => (f.Name, n[i + 1])).Where(x => x.Item2 != null).ToDictionary(x => x.Name, x => x.Item2))));
            var edgeFields = r.EdgeSchema.Fields.Skip(2).ToList();
            g.AddEdges(r.Edges.Select(e => ((object)e[0], (object)e[1], (string)null, (IDictionary<string, object>)edgeFields.Select((f, i) => (f.Name, e[i + 2])).Where(x => x.Item2 != null).ToDictionary(x => x.Name, x => x.Item2))));
        }

        public void Dispose()
        {
            foreach (var s in All) s.Dispose();
        }
    }
}
