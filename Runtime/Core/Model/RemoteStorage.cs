using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// Keeps a context's data on a service (SPEC §12.1 Remote Storage): server-side, shared and
    /// cross-device data. Speaks the protocol of <see cref="StorageServer"/>. Several contexts may share
    /// one store: a commit states the dataset versions it was based on and is refused (a
    /// <see cref="StorageConflictException"/>) when another writer changed those datasets meanwhile —
    /// the consistency boundary is the single commit, never a pretended global transaction (SPEC §12.2).
    /// The storage contract is synchronous, so calls block: use it on desktop, mobile and servers, not
    /// on WebGL (single-threaded; use <see cref="Sync.DataSync"/> there).
    /// </summary>
    public sealed class RemoteStorageProvider : IStorageProvider
    {
        private readonly HttpConnector _http = new HttpConnector();
        private readonly string _url;
        private readonly Dictionary<string, long> _known = new Dictionary<string, long>(StringComparer.Ordinal);
        private TypeResolver _types;

        public RemoteStorageProvider(ConnectionOptions options, INetworkTransport network, ICredentialStore credentials = null)
        {
            _url = ((options ?? throw new ArgumentNullException(nameof(options)))["url"] ?? throw new ArgumentException("The provider needs a 'url'.")).TrimEnd('/');
            _http.Attach(new DataPlatform(network: network ?? throw new ArgumentNullException(nameof(network)), credentials: credentials));
            _http.ConnectAsync(options, CancellationToken.None).GetAwaiter().GetResult();
        }

        public StorageProviderInfo Info { get; } = new StorageProviderInfo("remote", "1.0.0",
            StorageCapabilities.Persistent | StorageCapabilities.AtomicMultiDataset | StorageCapabilities.SharedAccess,
            new[] { "desktop", "android", "ios", "server" }, "Data kept on a storage service over HTTP; shared between contexts and devices.");

        public void Open(TypeResolver types) { _types = types; }

        private JsonNode Call(string path, string method = "GET", JsonNode body = null)
        {
            try { return _http.GetJson(_url + path, CancellationToken.None, method, body).GetAwaiter().GetResult(); }
            catch (ConnectorException ex) when (ex.Status == 409) { throw new StorageConflictException(ex.Message); }
            catch (ConnectorException ex) { throw new StorageException($"The storage service failed: {ex.Message}", ex); }
        }

        public IReadOnlyList<StoredDataset> LoadCatalog()
        {
            var list = Call("/storage/catalog").Required("datasets").Items.Select(d => new StoredDataset(d.Required("id").AsString(), d.Required("name").AsString(),
                d.Required("kind").AsString(), d["version"].AsInt64(), d["definition"])).ToList();
            lock (_known) { _known.Clear(); foreach (var d in list) _known[d.Id] = d.Version; }
            return list;
        }

        public IEnumerable<StoredRecord> LoadRecords(string datasetId, string collection, Schema schema)
        {
            var rows = Call($"/storage/records/{Uri.EscapeDataString(datasetId)}/{Uri.EscapeDataString(collection)}").Required("rows");
            return rows.Members.Select(m =>
            {
                var values = new object[schema.Fields.Count];
                for (int i = 0; i < values.Length; i++) values[i] = DataValues.FromJson(m.Value[schema.Fields[i].Name], schema.Fields[i].Type, _types);
                return new StoredRecord(m.Key, values);
            }).ToList();
        }

        public void Commit(StorageCommit commit)
        {
            var expected = JsonNode.Object();
            lock (_known)
            {
                foreach (var id in commit.CatalogUpserts.Select(d => d.Id).Concat(commit.DroppedDatasetIds).Concat(commit.Writes.Select(w => w.DatasetId)).Distinct())
                    expected.Set(id, _known.TryGetValue(id, out var v) ? JsonNode.From(v) : JsonNode.Null);
            }
            var body = JsonNode.Object().Set("transaction", commit.TransactionId).Set("expected", expected)
                .Set("catalog", JsonNode.Array(commit.CatalogUpserts.Select(d => JsonNode.Object().Set("id", d.Id).Set("name", d.Name).Set("kind", d.Kind).Set("version", d.Version).Set("definition", d.Definition ?? JsonNode.Null))))
                .Set("dropped", JsonNode.Array(commit.DroppedDatasetIds.Select(JsonNode.From)))
                .Set("writes", JsonNode.Array(commit.Writes.Select(w =>
                {
                    var ups = JsonNode.Object();
                    foreach (var r in w.Upserts)
                    {
                        var o = JsonNode.Object();
                        foreach (var f in r.Schema.Fields) o.Set(f.Name, DataValues.ToJson(r[f.Name], f.Type, _types));
                        ups.Set(r.Key.ToStorageString(), o);
                    }
                    return JsonNode.Object().Set("dataset", w.DatasetId).Set("collection", w.Collection).Set("truncate", w.Truncate)
                        .Set("upserts", ups).Set("deletes", JsonNode.Array(w.Deletes.Select(k => JsonNode.From(k.ToStorageString()))));
                })));
            Call("/storage/commit", "POST", body);
            lock (_known)
            {
                foreach (var id in commit.DroppedDatasetIds) _known.Remove(id);
                foreach (var d in commit.CatalogUpserts) _known[d.Id] = d.Version;
            }
        }

        public void Dispose() { }
    }

    /// <summary>Another writer changed the data this commit was based on; reload and try again.</summary>
    public sealed class StorageConflictException : StorageException
    {
        public StorageConflictException(string message) : base(message) { }
        public override string Code => "storage_conflict";
    }

    /// <summary>
    /// A reference storage service for <see cref="RemoteStorageProvider"/>: the catalog and encoded rows,
    /// commits applied atomically with per-dataset optimistic checks, callers authenticated and authorized
    /// by the service itself (SPEC §19). State in memory; <see cref="Export"/>/<see cref="Import"/> to persist.
    /// </summary>
    public sealed class StorageServer
    {
        private readonly object _sync = new object();
        private Dictionary<string, JsonNode> _catalog = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        private Dictionary<string, Dictionary<string, JsonNode>> _rows = new Dictionary<string, Dictionary<string, JsonNode>>(StringComparer.Ordinal);

        public IIdentityProvider IdentityProvider { get; set; }
        /// <summary>Reads need <see cref="DataAction.Read"/>, commits <see cref="DataAction.Write"/> on each dataset (by name).</summary>
        public List<IPolicyProvider> Policies { get; } = new List<IPolicyProvider>();

        public (int Status, string Body) Handle(string method, string path, string body, string authorization = null)
        {
            DataPrincipal who = null;
            if (IdentityProvider != null && (who = IdentityProvider.Authenticate(authorization)) == null) return (401, Err("unauthorized", "A valid credential is required."));
            try
            {
                var parts = path.Split('?')[0].Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
                lock (_sync)
                {
                    if (method == "GET" && parts.Length == 2 && parts[0] == "storage" && parts[1] == "catalog")
                        return (200, JsonNode.Object().Set("datasets", JsonNode.Array(_catalog.Values.Where(d => Allowed(who, DataAction.Read, d.Required("name").AsString())))).ToJson());
                    if (method == "GET" && parts.Length == 4 && parts[0] == "storage" && parts[1] == "records")
                    {
                        if (_catalog.TryGetValue(parts[2], out var d) && !Allowed(who, DataAction.Read, d.Required("name").AsString())) return (403, Err("access_denied", "Not allowed to read this dataset."));
                        var rows = JsonNode.Object();
                        if (_rows.TryGetValue(parts[2] + "/" + parts[3], out var c)) foreach (var kv in c) rows.Set(kv.Key, kv.Value);
                        return (200, JsonNode.Object().Set("rows", rows).ToJson());
                    }
                    if (method == "POST" && parts.Length == 2 && parts[0] == "storage" && parts[1] == "commit")
                        return Commit(JsonNode.Parse(body), who);
                }
                return (404, Err("not_found", method + " " + path));
            }
            catch (Exception ex) when (ex is FormatException || ex is KeyNotFoundException || ex is ArgumentException) { return (400, Err("bad_request", ex.Message)); }
        }

        private (int, string) Commit(JsonNode c, DataPrincipal who)
        {
            // Every dataset the commit touches is found here, not taken from the client's word (SPEC §19).
            var expected = c.Required("expected").Members.ToDictionary(m => m.Key, m => m.Value, StringComparer.Ordinal);
            var upserts = c.Required("catalog").Items.ToDictionary(d => d.Required("id").AsString(), d => d, StringComparer.Ordinal);
            var dropped = new HashSet<string>(c.Required("dropped").Items.Select(x => x.AsString()), StringComparer.Ordinal);
            var touched = new HashSet<string>(upserts.Keys.Concat(dropped).Concat(c.Required("writes").Items.Select(w => w.Required("dataset").AsString())), StringComparer.Ordinal);
            foreach (var id in touched)
            {
                bool exists = _catalog.TryGetValue(id, out var d);
                long? current = exists ? d["version"].AsInt64() : (long?)null;
                long? seen = expected.TryGetValue(id, out var e) && !e.IsNull ? e.AsInt64() : (long?)null;
                if (current != seen) return (409, Err("conflict", $"dataset {id} changed on the service (version {current?.ToString() ?? "none"}, expected {seen?.ToString() ?? "none"})."));
                string name = exists ? d.Required("name").AsString() : upserts.TryGetValue(id, out var u) ? u.Required("name").AsString() : null;
                if (name == null) return (400, Err("bad_request", $"writes to unknown dataset {id}."));
                var action = dropped.Contains(id) ? DataAction.Drop : exists ? DataAction.Write : DataAction.Create;
                if (!Allowed(who, action, name)) return (403, Err("access_denied", $"Not allowed to {action} '{name}'."));
                if (upserts.TryGetValue(id, out var up) && up.Required("name").AsString() != name && !Allowed(who, DataAction.Create, up.Required("name").AsString()))
                    return (403, Err("access_denied", $"Not allowed to rename to '{up.Required("name").AsString()}'."));
            }
            // Names stay unique across the store.
            var after = _catalog.Where(kv => !dropped.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value.Required("name").AsString(), StringComparer.Ordinal);
            foreach (var kv in upserts) after[kv.Key] = kv.Value.Required("name").AsString();
            var dup = after.GroupBy(kv => kv.Value, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) return (409, Err("conflict", $"a dataset named '{dup.Key}' already exists."));
            var catalog = new Dictionary<string, JsonNode>(_catalog, StringComparer.Ordinal);
            var rows = new Dictionary<string, Dictionary<string, JsonNode>>(_rows, StringComparer.Ordinal);
            foreach (var id in c.Required("dropped").Items.Select(x => x.AsString()))
            {
                catalog.Remove(id);
                foreach (var k in rows.Keys.Where(k => k.StartsWith(id + "/", StringComparison.Ordinal)).ToList()) rows.Remove(k);
            }
            foreach (var d in c.Required("catalog").Items) catalog[d.Required("id").AsString()] = d;
            foreach (var w in c.Required("writes").Items)
            {
                string key = w.Required("dataset").AsString() + "/" + w.Required("collection").AsString();
                var coll = w["truncate"]?.AsBoolean() == true || !rows.TryGetValue(key, out var existing) ? new Dictionary<string, JsonNode>(StringComparer.Ordinal) : new Dictionary<string, JsonNode>(existing, StringComparer.Ordinal);
                foreach (var k in w.Required("deletes").Items) coll.Remove(k.AsString());
                foreach (var m in w.Required("upserts").Members) coll[m.Key] = m.Value;
                rows[key] = coll;
            }
            _catalog = catalog; _rows = rows;                                               // all or nothing
            return (200, "{\"ok\":true}");
        }

        private bool Allowed(DataPrincipal who, DataAction action, string dataset)
        {
            if (Policies.Count == 0) return true;
            who ??= DataPrincipal.Anonymous;   // policies without an identity provider: callers are anonymous, not trusted
            var req = new AccessRequest(who, action, "dataset", dataset);
            return Policies.All(p => p.Authorize(req).Allowed);
        }

        public JsonNode Export()
        {
            lock (_sync)
            {
                var rows = JsonNode.Object();
                foreach (var kv in _rows) { var o = JsonNode.Object(); foreach (var r in kv.Value) o.Set(r.Key, r.Value); rows.Set(kv.Key, o); }
                return JsonNode.Object().Set("catalog", JsonNode.Array(_catalog.Values)).Set("rows", rows);
            }
        }

        public void Import(JsonNode state)
        {
            lock (_sync)
            {
                _catalog = state.Required("catalog").Items.ToDictionary(d => d.Required("id").AsString(), d => d, StringComparer.Ordinal);
                _rows = state.Required("rows").Members.ToDictionary(m => m.Key, m => m.Value.Members.ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal), StringComparer.Ordinal);
            }
        }

        private static string Err(string code, string message) => JsonNode.Object().Set("error", JsonNode.Object().Set("code", code).Set("message", message)).ToJson();
    }

    /// <summary>Keeps secrets in process memory only (tests, short sessions). Apps plug the OS keychain or keystore for anything lasting.</summary>
    public sealed class InMemoryCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        public bool TryGet(string key, out string secret) { lock (_secrets) return _secrets.TryGetValue(key, out secret); }
        public void Set(string key, string secret) { lock (_secrets) _secrets[key] = secret; }
        public bool Remove(string key) { lock (_secrets) return _secrets.Remove(key); }
    }
}
