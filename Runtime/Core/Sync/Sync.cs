using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Sync
{
    // ── The remote contract (SPEC §12.3, §20 ISyncProvider) ─────────────

    /// <summary>A record as the sync service holds it: key and values as JSON; <see cref="Values"/> null = deleted.</summary>
    public sealed class SyncRecord
    {
        public SyncRecord(string key, JsonNode values, long version) { Key = key; Values = values; Version = version; }
        /// <summary>The key parts as a JSON array (canonical).</summary>
        public string Key { get; }
        public JsonNode Values { get; }
        /// <summary>The service's version at which this record last changed.</summary>
        public long Version { get; }
        public bool IsDeleted => Values == null || Values.IsNull;
    }

    /// <summary>A change a device sends: the record's new values (null = delete) and the service version it was based on.</summary>
    public sealed class SyncPush
    {
        public SyncPush(string key, JsonNode values, long baseVersion) { Key = key; Values = values; BaseVersion = baseVersion; }
        public string Key { get; }
        public JsonNode Values { get; }
        /// <summary>0 for a record the device has never seen on the service.</summary>
        public long BaseVersion { get; }
    }

    public sealed class SyncPage
    {
        public SyncPage(IReadOnlyList<SyncRecord> records, string nextCursor, long version)
        { Records = records; NextCursor = nextCursor; Version = version; }
        public IReadOnlyList<SyncRecord> Records { get; }
        /// <summary>Where the next page starts; null on the last page.</summary>
        public string NextCursor { get; }
        /// <summary>The dataset's service version this pull is consistent with (pull again from here next time).</summary>
        public long Version { get; }
    }

    public sealed class SyncPushResult
    {
        public SyncPushResult(IReadOnlyDictionary<string, long> accepted, IReadOnlyList<string> conflicts) { Accepted = accepted; Conflicts = conflicts; }
        /// <summary>Accepted keys and the version they now have.</summary>
        public IReadOnlyDictionary<string, long> Accepted { get; }
        /// <summary>Keys refused because the service holds a newer version than the device's base.</summary>
        public IReadOnlyList<string> Conflicts { get; }
    }

    public sealed class SyncDatasetInfo
    {
        public SyncDatasetInfo(string name, long version, JsonNode schema) { Name = name; Version = version; Schema = schema; }
        public string Name { get; }
        public long Version { get; }
        public JsonNode Schema { get; }
    }

    /// <summary>
    /// A sync service (SPEC §12.3: 通过同步服务接口连接远端，不强制使用 DataCore Cloud). Record-level,
    /// versioned, optimistic: a push is refused per record when the service changed that record after the
    /// version the device based its change on. Any backend can implement it; <see cref="SyncServer"/> is a
    /// reference implementation and <see cref="HttpSyncProvider"/> talks to one over HTTP.
    /// </summary>
    public interface ISyncProvider
    {
        string Name { get; }
        Task<IReadOnlyList<SyncDatasetInfo>> ListAsync(CancellationToken ct);
        /// <summary>Records changed after <paramref name="sinceVersion"/>, in version order, one page at a time.</summary>
        Task<SyncPage> PullAsync(string dataset, long sinceVersion, string cursor, int pageSize, CancellationToken ct);
        /// <summary>Applies the changes that are not in conflict, atomically per call; creates the dataset with <paramref name="schema"/> if needed.</summary>
        Task<SyncPushResult> PushAsync(string dataset, JsonNode schema, IReadOnlyList<SyncPush> changes, CancellationToken ct);
    }

    public sealed class SyncArtifactInfo
    {
        public SyncArtifactInfo(string name, string hash, string mediaType, string kind) { Name = name; Hash = hash; MediaType = mediaType; Kind = kind; }
        public string Name { get; }
        public string Hash { get; }
        public string MediaType { get; }
        public string Kind { get; }
    }

    /// <summary>Optional: a service that also stores artifacts (SPEC §12.3 Partial Sync of Artifacts).</summary>
    public interface IArtifactSyncProvider
    {
        Task<IReadOnlyList<SyncArtifactInfo>> ListArtifactsAsync(CancellationToken ct);
        Task<byte[]> GetArtifactAsync(string name, CancellationToken ct);
        /// <summary>Stores the content if the service's current hash is <paramref name="baseHash"/> (null: must not exist); false on conflict.</summary>
        Task<bool> PutArtifactAsync(SyncArtifactInfo info, byte[] content, string baseHash, CancellationToken ct);
    }

    // ── Local side ─────────────────────────────────────────────

    public enum SyncDirection { Both, PullOnly, PushOnly }

    /// <summary>What to do when this device and the service both changed a record since the last sync (SPEC §12.3 拒绝、合并、自定义规则).</summary>
    public enum ConflictPolicy
    {
        /// <summary>Change nothing; report the conflict and hold the record until it is resolved.</summary>
        Reject,
        /// <summary>Field-level three-way merge against the last synced values; a field changed differently on both sides is held as with Reject.</summary>
        Merge,
        RemoteWins,
        LocalWins,
        /// <summary>Ask <see cref="SyncOptions.Resolver"/>.</summary>
        Custom
    }

    public sealed class SyncConflict
    {
        internal SyncConflict(string dataset, string key, IReadOnlyDictionary<string, object> local, IReadOnlyDictionary<string, object> remote, IReadOnlyDictionary<string, object> @base, long remoteVersion)
        { Dataset = dataset; Key = key; Local = local; Remote = remote; Base = @base; RemoteVersion = remoteVersion; }
        public string Dataset { get; }
        public string Key { get; }
        /// <summary>This device's values; null when deleted here.</summary>
        public IReadOnlyDictionary<string, object> Local { get; }
        /// <summary>The service's values; null when deleted there.</summary>
        public IReadOnlyDictionary<string, object> Remote { get; }
        /// <summary>The values both started from; null when the record is new on this device.</summary>
        public IReadOnlyDictionary<string, object> Base { get; }
        public long RemoteVersion { get; }
    }

    /// <summary>How a conflict ends.</summary>
    public sealed class SyncResolution
    {
        private SyncResolution(int kind, IDictionary<string, object> values) { Kind = kind; Values = values; }
        internal int Kind { get; }
        internal IDictionary<string, object> Values { get; }
        public static readonly SyncResolution KeepLocal = new SyncResolution(0, null);
        public static readonly SyncResolution TakeRemote = new SyncResolution(1, null);
        /// <summary>Hold the record; report it (as <see cref="ConflictPolicy.Reject"/>).</summary>
        public static readonly SyncResolution Defer = new SyncResolution(2, null);
        /// <summary>These values on both sides (null = delete).</summary>
        public static SyncResolution Use(IDictionary<string, object> values) => new SyncResolution(3, values);
    }

    public sealed class SyncOptions
    {
        /// <summary>The dataset's name on the service (default: the local name). Prefix it to keep workspaces apart.</summary>
        public string RemoteName { get; set; }
        public SyncDirection Direction { get; set; } = SyncDirection.Both;
        public ConflictPolicy Conflicts { get; set; } = ConflictPolicy.Reject;
        public Func<SyncConflict, SyncResolution> Resolver { get; set; }
        public int PageSize { get; set; } = 500;
        /// <summary>When the dataset already has rows the service has never seen, send them on the first sync.</summary>
        public bool PushExisting { get; set; } = true;
    }

    public sealed class SyncResult
    {
        internal SyncResult(string dataset) { Dataset = dataset; }
        public string Dataset { get; }
        /// <summary><c>ok</c>; <c>offline</c> (the service could not be reached; progress so far is kept and the next sync resumes).</summary>
        public string Status { get; internal set; } = "ok";
        public string Error { get; internal set; }
        public int Pulled { get; internal set; }
        public int Pushed { get; internal set; }
        public List<SyncConflict> Conflicts { get; } = new List<SyncConflict>();
        public int Resolved { get; internal set; }
        public override string ToString() => $"{Dataset}: {Status} (pulled {Pulled}, pushed {Pushed}, conflicts {Conflicts.Count}, resolved {Resolved})";
    }

    /// <summary>
    /// Cross-device synchronization of a context (SPEC §12.3): offline use with an outbox of local
    /// changes, delta pulls and pushes, resumable paging (progress is committed page by page),
    /// record-level conflict detection, and resolution by policy or rule. State is kept in the context
    /// (tables <c>_sync_datasets</c>, <c>_sync_keys</c>, <c>_sync_artifacts</c>), so with a persistent
    /// storage provider it survives restarts. Tables with a primary key only.
    /// </summary>
    public sealed class DataSync : IDisposable
    {
        internal const string SourceTag = "sync";
        private const string DatasetsTable = "_sync_datasets", KeysTable = "_sync_keys", ArtifactsTable = "_sync_artifacts";
        private readonly DataContext _context;
        private readonly Dictionary<string, Tracked> _tracked = new Dictionary<string, Tracked>(StringComparer.Ordinal);
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        private sealed class Tracked
        {
            public ISyncProvider Provider;
            public SyncOptions Options;
            public IDisposable Subscription;
        }

        internal DataSync(DataContext context) { _context = context; }

        public IReadOnlyList<string> TrackedDatasets { get { lock (_tracked) return _tracked.Keys.ToList(); } }

        /// <summary>Synchronizes <paramref name="dataset"/> with a service from now on (it may not exist yet locally: the first pull creates it).</summary>
        public void Track(string dataset, ISyncProvider provider, SyncOptions options = null)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            options ??= new SyncOptions();
            EnsureStateTables();
            lock (_tracked)
            {
                if (_tracked.ContainsKey(dataset)) throw new InvalidOperationException($"'{dataset}' is already tracked.");
                var t = new Tracked { Provider = provider, Options = options };
                t.Subscription = _context.Changes.SubscribeRaw(cs => Record(dataset, cs), dataset);
                _tracked[dataset] = t;
            }
            var state = Datasets.Find(dataset);
            string remoteName = options.RemoteName ?? dataset;
            if (state != null && (string)state["remote"] != remoteName)
            {
                // Another remote than before (e.g. a workspace forked with its parent's sync state): start over against it.
                Keys.DeleteWhere(r => (string)r["dataset"] == dataset);
                Datasets.Delete(dataset);
                state = null;
            }
            if (state == null)
            {
                Datasets.Upsert(Row(("dataset", dataset), ("remote", remoteName), ("since", 0L), ("cursor", null), ("provider", provider.Name)));
                // Rows already here and never synced go out on the first sync.
                if (options.PushExisting && options.Direction != SyncDirection.PullOnly && _context.Datasets.TryGet(dataset, out var ds) && ds is DataTable table)
                    foreach (var r in table.Records) MarkPending(dataset, KeyJson(table, r.Key), null);
            }
        }

        public void Untrack(string dataset)
        {
            lock (_tracked)
                if (_tracked.TryGetValue(dataset, out var t)) { t.Subscription.Dispose(); _tracked.Remove(dataset); }
        }

        /// <summary>Local changes waiting to be sent (offline edits included).</summary>
        public int Pending(string dataset) => Keys.Records.Count(r => (string)r["dataset"] == dataset && r["pending"] != null && r["conflict"] == null);

        /// <summary>Conflicts held for resolution (policy Reject, or unresolved merges).</summary>
        public IReadOnlyList<SyncConflict> Conflicts(string dataset)
        {
            var table = TableOf(dataset);
            return Keys.Records.Where(r => (string)r["dataset"] == dataset && r["conflict"] != null)
                .Select(r => MakeConflict(dataset, table, (string)r["key"], JsonNode.Parse((string)r["conflict"]), (long)r["conflict_version"], r)).ToList();
        }

        /// <summary>Ends a held conflict; the outcome is sent with the next sync.</summary>
        public void Resolve(string dataset, string key, SyncResolution resolution)
        {
            var row = Keys.Find(dataset, key) ?? throw new ResourceNotFoundException("sync conflict", dataset + " " + key);
            if (row["conflict"] == null) throw new InvalidOperationException($"{dataset} {key} has no conflict.");
            var table = TableOf(dataset);
            var remote = JsonNode.Parse((string)row["conflict"]);
            Apply(dataset, table, key, remote.IsNull ? null : remote, (long)row["conflict_version"], resolution, null);
        }

        // ── Recording local changes (the outbox) ────────────────────

        private void Record(string dataset, DataChangeSet cs)
        {
            if (cs.Source == SourceTag) return;
            if (!_context.Datasets.TryGet(dataset, out var ds) || !(ds is DataTable table)) return;
            Tracked t;
            lock (_tracked) if (!_tracked.TryGetValue(dataset, out t)) return;
            if (t.Options.Direction == SyncDirection.PullOnly) return;
            foreach (var c in cs.Changes.Where(c => c.Collection == null || c.Collection == DataTable.RowsCollection))
            {
                var key = KeyJson(table, c.Key);
                // Created and removed again before ever reaching the service: nothing to send.
                if (c.IsDelete && Keys.Find(dataset, key) is DataRecord row && row["pending"] != null && row["base"] == null && (long)row["version"] == 0 && row["conflict"] == null)
                {
                    Keys.Delete(dataset, key);
                    continue;
                }
                MarkPending(dataset, key, c.Before == null ? null : ValuesJson(table.Schema, c.Before));
            }
        }

        private void MarkPending(string dataset, string key, JsonNode before)
        {
            var row = Keys.Find(dataset, key);
            if (row != null && row["pending"] != null)
            {
                // Already waiting: the base stays the first value seen since the last sync; count the edit so an
                // acknowledgement for an earlier state does not clear it.
                Keys.Patch(new object[] { dataset, key }, Row(("seq", (row["seq"] as long? ?? 0L) + 1)));
                return;
            }
            Keys.Upsert(Row(("dataset", dataset), ("key", key), ("version", row?["version"] ?? 0L), ("pending", "yes"),
                ("base", before?.ToJson()), ("conflict", row?["conflict"]), ("conflict_version", row?["conflict_version"])));
        }

        // ── Sync ───────────────────────────────────────────────────

        /// <summary>Synchronizes every tracked dataset.</summary>
        public async Task<IReadOnlyList<SyncResult>> SyncAllAsync(CancellationToken ct = default)
        {
            var results = new List<SyncResult>();
            foreach (var d in TrackedDatasets) results.Add(await SyncAsync(d, ct).ConfigureAwait(false));
            return results;
        }

        /// <summary>
        /// Pulls what changed on the service, then pushes what changed here; conflicts found while pushing
        /// are pulled and handled in a second round. If the service cannot be reached the result says
        /// <c>offline</c>: local data stays usable and the next call continues where this one stopped.
        /// </summary>
        public async Task<SyncResult> SyncAsync(string dataset, CancellationToken ct = default)
        {
            Tracked t;
            lock (_tracked) if (!_tracked.TryGetValue(dataset, out t)) throw new InvalidOperationException($"'{dataset}' is not tracked; call Track first.");
            var result = new SyncResult(dataset);
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                for (int round = 0; round < 3; round++)
                {
                    if (t.Options.Direction != SyncDirection.PushOnly) await PullAsync(dataset, t, result, ct).ConfigureAwait(false);
                    if (t.Options.Direction == SyncDirection.PullOnly) break;
                    if (!await PushAsync(dataset, t, result, ct).ConfigureAwait(false)) break;   // true: the service refused some records — pull them and go again
                }
            }
            catch (Exception ex) when (IsUnreachable(ex))
            {
                result.Status = "offline";
                result.Error = ex.Message;
            }
            finally { _gate.Release(); }
            return result;
        }

        /// <summary>Failures that mean "try again later" (network, service down) rather than a mistake or a refusal.</summary>
        private static bool IsUnreachable(Exception ex)
            => ex is Connectivity.ConnectorException || ex is System.IO.IOException || ex is TimeoutException
               || ex.GetType().FullName == "System.Net.Http.HttpRequestException" || ex.GetType().FullName == "System.Net.Sockets.SocketException"
               || (ex is AggregateException ag && ag.InnerExceptions.All(IsUnreachable));   // mistakes and refusals are thrown, not reported as "offline"

        private async Task PullAsync(string dataset, Tracked t, SyncResult result, CancellationToken ct)
        {
            var st = Datasets.Find(dataset);
            string remote = (string)st["remote"];
            long since = (long)st["since"];
            string cursor = (string)st["cursor"];
            while (true)
            {
                var page = await t.Provider.PullAsync(remote, since, cursor, t.Options.PageSize, ct).ConfigureAwait(false);
                if (page.Records.Count > 0 && !_context.Datasets.Contains(dataset))
                {
                    // Not here yet: create it from the service's schema (awaited, never blocking the caller's thread).
                    var info = (await t.Provider.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(d => d.Name == remote)
                        ?? throw new ResourceNotFoundException("remote dataset", remote);
                    _context.Datasets.CreateTable(dataset, Schema.FromJson(info.Schema, _context.Types));
                }
                var table = _context.Datasets.Contains(dataset) ? TableOf(dataset) : null;
                // One transaction per page: the data and the progress marker commit together (resumable).
                using (var tx = _context.BeginTransaction())
                {
                    foreach (var rec in page.Records)
                    {
                        var row = Keys.Find(dataset, rec.Key);
                        long known = row == null ? 0 : (long)row["version"];
                        if (rec.Version <= known) continue;                                     // already have it (e.g. our own push coming back)
                        if (row != null && row["pending"] != null)
                        {
                            Conflict(dataset, table, t.Options, rec, row, result);
                            continue;
                        }
                        Write(table, rec.Key, rec.IsDeleted ? null : FromJson(table.Schema, rec.Values));
                        Keys.Upsert(Row(("dataset", dataset), ("key", rec.Key), ("version", rec.Version), ("pending", null), ("base", null), ("conflict", null), ("conflict_version", null)));
                        result.Pulled++;
                    }
                    cursor = page.NextCursor;
                    if (cursor == null) since = page.Version;
                    Datasets.Patch(dataset, Row(("since", since), ("cursor", cursor)));
                    tx.Commit();
                }
                if (cursor == null) return;
            }
        }

        private void Conflict(string dataset, DataTable table, SyncOptions o, SyncRecord rec, DataRecord row, SyncResult result)
        {
            var remote = rec.IsDeleted ? null : rec.Values;
            var conflict = MakeConflict(dataset, table, rec.Key, remote ?? JsonNode.Null, rec.Version, row);
            // Both sides made the same change: nothing to resolve.
            if (SameValues(conflict.Local, conflict.Remote))
            {
                Keys.Upsert(Row(("dataset", dataset), ("key", rec.Key), ("version", rec.Version), ("pending", null), ("base", null), ("conflict", null), ("conflict_version", null)));
                return;
            }
            SyncResolution how;
            switch (o.Conflicts)
            {
                case ConflictPolicy.RemoteWins: how = SyncResolution.TakeRemote; break;
                case ConflictPolicy.LocalWins: how = SyncResolution.KeepLocal; break;
                case ConflictPolicy.Merge: how = Merge(conflict); break;
                case ConflictPolicy.Custom: how = (o.Resolver ?? throw new InvalidOperationException("ConflictPolicy.Custom needs a Resolver."))(conflict) ?? SyncResolution.Defer; break;
                default: how = SyncResolution.Defer; break;
            }
            if (how.Kind == SyncResolution.Defer.Kind) result.Conflicts.Add(conflict);
            else result.Resolved++;
            Apply(dataset, table, rec.Key, remote, rec.Version, how, row);
        }

        private void Apply(string dataset, DataTable table, string key, JsonNode remote, long remoteVersion, SyncResolution how, DataRecord row)
        {
            row ??= Keys.Find(dataset, key);
            switch (how.Kind)
            {
                case 1: // take remote
                    Write(table, key, remote == null ? null : FromJson(table.Schema, remote));
                    Keys.Upsert(Row(("dataset", dataset), ("key", key), ("version", remoteVersion), ("pending", null), ("base", null), ("conflict", null), ("conflict_version", null)));
                    break;
                case 0: // keep local: send it, based on the version just seen
                    Keys.Upsert(Row(("dataset", dataset), ("key", key), ("version", remoteVersion), ("pending", "yes"), ("base", remote?.ToJson()), ("conflict", null), ("conflict_version", null)));
                    break;
                case 3: // agreed values
                    Write(table, key, how.Values);
                    Keys.Upsert(Row(("dataset", dataset), ("key", key), ("version", remoteVersion), ("pending", "yes"), ("base", remote?.ToJson()), ("conflict", null), ("conflict_version", null)));
                    break;
                default: // hold
                    Keys.Upsert(Row(("dataset", dataset), ("key", key), ("version", (long)row["version"]), ("pending", "yes"), ("base", row["base"]),
                        ("conflict", (remote ?? JsonNode.Null).ToJson()), ("conflict_version", remoteVersion)));
                    break;
            }
        }

        private static SyncResolution Merge(SyncConflict c)
        {
            if (c.Local == null || c.Remote == null || c.Base == null) return SyncResolution.Defer;    // delete vs edit, or both created it
            var merged = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var f in c.Local.Keys)
            {
                c.Base.TryGetValue(f, out var b); c.Remote.TryGetValue(f, out var r); var l = c.Local[f];
                bool lc = !ValueEqualityComparer.Instance.Equals(l, b), rc = !ValueEqualityComparer.Instance.Equals(r, b);
                if (lc && rc && !ValueEqualityComparer.Instance.Equals(l, r)) return SyncResolution.Defer;
                merged[f] = lc ? l : r;
            }
            return SyncResolution.Use(merged);
        }

        /// <returns>True when the service refused some records (they changed there).</returns>
        private async Task<bool> PushAsync(string dataset, Tracked t, SyncResult result, CancellationToken ct)
        {
            var st = Datasets.Find(dataset);
            string remote = (string)st["remote"];
            if (!_context.Datasets.TryGet(dataset, out var ds)) return false;
            var table = (DataTable)ds;
            var pending = Keys.Records.Where(r => (string)r["dataset"] == dataset && r["pending"] != null && r["conflict"] == null).ToList();
            if (pending.Count == 0) return false;
            // Sending data off the device is an export (SPEC §19 受控导出).
            _context.Security.Demand(DataAction.Export, "dataset", dataset, audit: true);
            foreach (var f in table.Schema.Fields.Where(f => f.HasRole(FieldRoles.Sensitive)))
                _context.Security.Demand(DataAction.ReadSensitive, "dataset", dataset, f.Name);   // sending them off the device needs the right to read them
            bool refused = false;
            foreach (var batch in pending.Select((r, i) => (r, i)).GroupBy(x => x.i / Math.Max(1, t.Options.PageSize), x => x.r))
            {
                var sentSeq = batch.ToDictionary(r => (string)r["key"], r => r["seq"] as long? ?? 0L, StringComparer.Ordinal);
                var changes = batch.Select(r =>
                {
                    var current = table.Find(KeyParts(table, (string)r["key"]));
                    return new SyncPush((string)r["key"], current == null ? null : ValuesJson(table.Schema, current), (long)r["version"]);
                }).ToList();
                var sent = changes.ToDictionary(c => c.Key, c => c.Values, StringComparer.Ordinal);
                var outcome = await t.Provider.PushAsync(remote, table.Schema.ToJson(_context.Types), changes, ct).ConfigureAwait(false);
                // Acknowledged batch by batch: an interrupted push resends only what was not acknowledged.
                using (var tx = _context.BeginTransaction())
                {
                    foreach (var kv in outcome.Accepted)
                    {
                        // Edited again while the push was on its way: keep it pending, now based on what the service has.
                        bool editedSince = sentSeq.TryGetValue(kv.Key, out var seq) && (Keys.Find(dataset, kv.Key)?["seq"] as long? ?? 0L) != seq;
                        Keys.Upsert(editedSince
                            ? Row(("dataset", dataset), ("key", kv.Key), ("version", kv.Value), ("pending", "yes"), ("base", sent[kv.Key]?.ToJson()), ("conflict", null), ("conflict_version", null))
                            : Row(("dataset", dataset), ("key", kv.Key), ("version", kv.Value), ("pending", null), ("base", null), ("conflict", null), ("conflict_version", null)));
                    }
                    tx.Commit();
                }
                result.Pushed += outcome.Accepted.Count;
                if (outcome.Conflicts.Count > 0) refused = true;
            }
            return refused;
        }

        // ── Artifacts (Partial Sync) ────────────────────────────────

        /// <summary>
        /// Synchronizes the named artifacts (all when null) with a service that stores artifacts. Content is
        /// compared by hash against the last synced state; an artifact changed on both sides is a conflict
        /// resolved by <paramref name="policy"/> (Merge and Custom act as Reject).
        /// </summary>
        public async Task<SyncResult> SyncArtifactsAsync(IArtifactSyncProvider provider, IEnumerable<string> names = null, ConflictPolicy policy = ConflictPolicy.Reject, CancellationToken ct = default)
        {
            EnsureStateTables();
            var result = new SyncResult("artifacts");
            var only = names == null ? null : new HashSet<string>(names, StringComparer.Ordinal);
            try
            {
                var remote = (await provider.ListArtifactsAsync(ct).ConfigureAwait(false)).Where(a => only == null || only.Contains(a.Name)).ToDictionary(a => a.Name, StringComparer.Ordinal);
                var local = _context.Artifacts.All.Where(a => only == null || only.Contains(a.Name)).ToDictionary(a => a.Name, StringComparer.Ordinal);
                foreach (var name in remote.Keys.Union(local.Keys).OrderBy(n => n, StringComparer.Ordinal).ToList())
                {
                    string baseHash = (string)ArtifactState.Find(name)?["hash"];
                    string lh = local.TryGetValue(name, out var la) ? Hash(la.Content) : null;
                    string rh = remote.TryGetValue(name, out var ra) ? ra.Hash : null;
                    if (lh == rh) { if (lh != null) Remember(name, lh); continue; }
                    bool localChanged = lh != baseHash, remoteChanged = rh != baseHash;
                    if (localChanged && remoteChanged)
                    {
                        if (policy == ConflictPolicy.RemoteWins) localChanged = false;
                        else if (policy == ConflictPolicy.LocalWins) remoteChanged = false;
                        else
                        {
                            result.Conflicts.Add(new SyncConflict("artifacts", name, lh == null ? null : new Dictionary<string, object> { ["hash"] = lh },
                                rh == null ? null : new Dictionary<string, object> { ["hash"] = rh }, baseHash == null ? null : new Dictionary<string, object> { ["hash"] = baseHash }, 0));
                            continue;
                        }
                    }
                    if (remoteChanged && rh != null)
                    {
                        var bytes = await provider.GetArtifactAsync(name, ct).ConfigureAwait(false);
                        _context.Artifacts.SaveBytes(name, bytes, ra.MediaType, Enum.TryParse<Provenance.ArtifactKind>(ra.Kind, out var k) ? k : Provenance.ArtifactKind.File);
                        Remember(name, rh); result.Pulled++;
                    }
                    else if (localChanged && lh != null)
                    {
                        _context.Security.Demand(DataAction.Export, "artifact", name, audit: true);
                        if (!await provider.PutArtifactAsync(new SyncArtifactInfo(name, lh, la.MediaType, la.Kind.ToString()), la.Content, rh, ct).ConfigureAwait(false))
                            result.Conflicts.Add(new SyncConflict("artifacts", name, new Dictionary<string, object> { ["hash"] = lh }, null, null, 0));
                        else { Remember(name, lh); result.Pushed++; }
                    }
                    // A deletion on one side is not propagated: artifacts are results, removing them is an explicit act on each device.
                }
            }
            catch (Exception ex) when (IsUnreachable(ex))
            {
                result.Status = "offline"; result.Error = ex.Message;
            }
            return result;

            void Remember(string name, string hash) => ArtifactState.Upsert(Row(("name", name), ("hash", hash)));
        }

        internal static string Hash(byte[] content)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(content ?? Array.Empty<byte>())).Replace("-", "").ToLowerInvariant();
        }

        // ── Helpers ────────────────────────────────────────────────

        private DataTable Datasets => (DataTable)_context.Datasets[DatasetsTable];
        private DataTable Keys => (DataTable)_context.Datasets[KeysTable];
        private DataTable ArtifactState => (DataTable)_context.Datasets[ArtifactsTable];

        private void EnsureStateTables()
        {
            if (!_context.Datasets.Contains(DatasetsTable))
                _context.Datasets.CreateTable(DatasetsTable, Schema.Builder().Key("dataset", DataType.String).Add("remote", DataType.String).Add("since", DataType.Int64)
                    .Add("cursor", DataType.String).Add("provider", DataType.String).Build(), "Sync progress per dataset");
            if (!_context.Datasets.Contains(KeysTable))
                _context.Datasets.CreateTable(KeysTable, Schema.Builder().Key("dataset", DataType.String).Key("key", DataType.String).Add("version", DataType.Int64)
                    .Add("pending", DataType.String).Add("base", DataType.String).Add("conflict", DataType.String).Add("conflict_version", DataType.Int64).Add("seq", DataType.Int64).Build(), "Sync state per record (outbox, versions, conflicts)");
            if (!_context.Datasets.Contains(ArtifactsTable))
                _context.Datasets.CreateTable(ArtifactsTable, Schema.Builder().Key("name", DataType.String).Add("hash", DataType.String).Build(), "Sync state per artifact");
        }

        private DataTable TableOf(string dataset)
        {
            if (_context.Datasets.TryGet(dataset, out var ds))
                return ds as DataTable ?? throw new CapabilityNotSupportedException("sync-graph", $"'{dataset}' is a graph; sync works on tables (convert with graph_to_table).");
            throw new ResourceNotFoundException("dataset", dataset);
        }

        private void Write(DataTable table, string key, IDictionary<string, object> values)
        {
            var o = new WriteOptions { Source = SourceTag };
            if (values == null) table.DeleteWith(KeyParts(table, key), o);
            else table.Upsert(values, o);
        }

        private SyncConflict MakeConflict(string dataset, DataTable table, string key, JsonNode remote, long remoteVersion, DataRecord row)
        {
            var current = table.Find(KeyParts(table, key));
            var local = current == null ? null : (IReadOnlyDictionary<string, object>)table.Schema.Fields.ToDictionary(f => f.Name, f => current[f.Name], StringComparer.Ordinal);
            var b = row?["base"] is string bs ? FromJson(table.Schema, JsonNode.Parse(bs)) : null;
            return new SyncConflict(dataset, key, local, remote == null || remote.IsNull ? null : (IReadOnlyDictionary<string, object>)FromJson(table.Schema, remote), (IReadOnlyDictionary<string, object>)b, remoteVersion);
        }

        private static bool SameValues(IReadOnlyDictionary<string, object> a, IReadOnlyDictionary<string, object> b)
            => a == null ? b == null : b != null && a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && ValueEqualityComparer.Instance.Equals(kv.Value, v));

        private string KeyJson(DataTable t, RowKey key)
            => JsonNode.Array(key.Parts.Select((p, i) => DataValues.ToJson(p, t.Schema[t.Schema.PrimaryKey[i]].Type, _context.Types))).ToJson();

        private object[] KeyParts(DataTable t, string key)
            => JsonNode.Parse(key).Items.Select((n, i) => DataValues.FromJson(n, t.Schema[t.Schema.PrimaryKey[i]].Type, _context.Types)).ToArray();

        private JsonNode ValuesJson(Schema s, DataRecord r)
        {
            var o = JsonNode.Object();
            foreach (var f in s.Fields) o.Set(f.Name, DataValues.ToJson(r[f.Name], f.Type, _context.Types));
            return o;
        }

        private Dictionary<string, object> FromJson(Schema s, JsonNode n)
            => s.Fields.Where(f => n[f.Name] != null).ToDictionary(f => f.Name, f => DataValues.FromJson(n[f.Name], f.Type, _context.Types), StringComparer.Ordinal);

        private static Dictionary<string, object> Row(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);

        public void Dispose()
        {
            lock (_tracked) { foreach (var t in _tracked.Values) t.Subscription.Dispose(); _tracked.Clear(); }
        }
    }
}
