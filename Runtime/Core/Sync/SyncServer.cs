using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Sync
{
    /// <summary>
    /// A reference sync service: versioned records per dataset, tombstones for deletes, optimistic
    /// per-record pushes, artifacts by hash. Use it in process, or serve it over HTTP with
    /// <see cref="Handle"/> (the service authorizes callers itself: SPEC §19 the client is not the
    /// trust boundary). Keeps its state in memory; snapshot it with <see cref="Export"/>/<see cref="Import"/>.
    /// </summary>
    public sealed class SyncServer : ISyncProvider, IArtifactSyncProvider
    {
        private sealed class Ds
        {
            public JsonNode Schema;
            public long Version;
            public readonly Dictionary<string, (JsonNode Values, long Version)> Rows = new Dictionary<string, (JsonNode, long)>(StringComparer.Ordinal);
        }

        private readonly object _sync = new object();
        private readonly Dictionary<string, Ds> _data = new Dictionary<string, Ds>(StringComparer.Ordinal);
        private readonly Dictionary<string, (SyncArtifactInfo Info, byte[] Content)> _artifacts = new Dictionary<string, (SyncArtifactInfo, byte[])>(StringComparer.Ordinal);

        public string Name => "sync-server";

        /// <summary>When set (for <see cref="Handle"/>), every request needs a credential it accepts.</summary>
        public IIdentityProvider IdentityProvider { get; set; }

        /// <summary>Server-side authorization: reads need <see cref="DataAction.Read"/>, pushes <see cref="DataAction.Write"/> on the dataset.</summary>
        public List<IPolicyProvider> Policies { get; } = new List<IPolicyProvider>();

        public Task<IReadOnlyList<SyncDatasetInfo>> ListAsync(CancellationToken ct)
        {
            lock (_sync) return Task.FromResult<IReadOnlyList<SyncDatasetInfo>>(_data.Select(kv => new SyncDatasetInfo(kv.Key, kv.Value.Version, kv.Value.Schema)).ToList());
        }

        public Task<SyncPage> PullAsync(string dataset, long sinceVersion, string cursor, int pageSize, CancellationToken ct)
        {
            lock (_sync)
            {
                if (!_data.TryGetValue(dataset, out var d)) return Task.FromResult(new SyncPage(Array.Empty<SyncRecord>(), null, sinceVersion));
                long after = cursor != null ? long.Parse(cursor, CultureInfo.InvariantCulture) : sinceVersion;
                var rows = d.Rows.Where(r => r.Value.Version > after).OrderBy(r => r.Value.Version).Take(Math.Max(1, pageSize) + 1).ToList();
                bool more = rows.Count > pageSize;
                var page = rows.Take(pageSize).Select(r => new SyncRecord(r.Key, r.Value.Values, r.Value.Version)).ToList();
                return Task.FromResult(more
                    ? new SyncPage(page, page[page.Count - 1].Version.ToString(CultureInfo.InvariantCulture), d.Version)
                    : new SyncPage(page, null, d.Version));
            }
        }

        public Task<SyncPushResult> PushAsync(string dataset, JsonNode schema, IReadOnlyList<SyncPush> changes, CancellationToken ct)
        {
            lock (_sync)
            {
                if (!_data.TryGetValue(dataset, out var d)) _data[dataset] = d = new Ds { Schema = schema };
                var accepted = new Dictionary<string, long>(StringComparer.Ordinal);
                var conflicts = new List<string>();
                foreach (var c in changes)
                {
                    long current = d.Rows.TryGetValue(c.Key, out var row) ? row.Version : 0;
                    if (current != c.BaseVersion) { conflicts.Add(c.Key); continue; }
                    d.Rows[c.Key] = (c.Values == null || c.Values.IsNull ? null : c.Values, ++d.Version);
                    accepted[c.Key] = d.Version;
                }
                return Task.FromResult(new SyncPushResult(accepted, conflicts));
            }
        }

        public Task<IReadOnlyList<SyncArtifactInfo>> ListArtifactsAsync(CancellationToken ct)
        {
            lock (_sync) return Task.FromResult<IReadOnlyList<SyncArtifactInfo>>(_artifacts.Values.Select(a => a.Info).ToList());
        }

        public Task<byte[]> GetArtifactAsync(string name, CancellationToken ct)
        {
            lock (_sync) return Task.FromResult(_artifacts.TryGetValue(name, out var a) ? a.Content : throw new ResourceNotFoundException("artifact", name));
        }

        public Task<bool> PutArtifactAsync(SyncArtifactInfo info, byte[] content, string baseHash, CancellationToken ct)
        {
            lock (_sync)
            {
                string current = _artifacts.TryGetValue(info.Name, out var a) ? a.Info.Hash : null;
                if (current != baseHash) return Task.FromResult(false);
                _artifacts[info.Name] = (new SyncArtifactInfo(info.Name, DataSync.Hash(content), info.MediaType, info.Kind), content);
                return Task.FromResult(true);
            }
        }

        /// <summary>The whole state as JSON (to persist the service).</summary>
        public JsonNode Export()
        {
            lock (_sync)
            {
                var ds = JsonNode.Object();
                foreach (var kv in _data)
                    ds.Set(kv.Key, JsonNode.Object().Set("schema", kv.Value.Schema).Set("version", kv.Value.Version)
                        .Set("rows", JsonNode.Array(kv.Value.Rows.Select(r => JsonNode.Object().Set("key", r.Key).Set("values", r.Value.Values ?? JsonNode.Null).Set("version", r.Value.Version)))));
                var arts = JsonNode.Array(_artifacts.Values.Select(a => JsonNode.Object().Set("name", a.Info.Name).Set("media_type", a.Info.MediaType).Set("kind", a.Info.Kind)
                    .Set("content", Convert.ToBase64String(a.Content))));
                return JsonNode.Object().Set("datasets", ds).Set("artifacts", arts);
            }
        }

        public void Import(JsonNode state)
        {
            lock (_sync)
            {
                _data.Clear(); _artifacts.Clear();
                foreach (var m in state["datasets"]?.Members ?? Array.Empty<KeyValuePair<string, JsonNode>>())
                {
                    var d = new Ds { Schema = m.Value["schema"], Version = m.Value["version"].AsInt64() };
                    foreach (var r in m.Value["rows"].Items) d.Rows[r["key"].AsString()] = (r["values"].IsNull ? null : r["values"], r["version"].AsInt64());
                    _data[m.Key] = d;
                }
                foreach (var a in state["artifacts"]?.Items ?? Array.Empty<JsonNode>())
                {
                    var bytes = Convert.FromBase64String(a["content"].AsString());
                    _artifacts[a["name"].AsString()] = (new SyncArtifactInfo(a["name"].AsString(), DataSync.Hash(bytes), a.GetString("media_type"), a.GetString("kind")), bytes);
                }
            }
        }

        // ── HTTP ───────────────────────────────────────────────────

        /// <summary>
        /// Serves the protocol <see cref="HttpSyncProvider"/> speaks: <c>GET /sync</c>,
        /// <c>GET /sync/{dataset}?since=&amp;cursor=&amp;limit=</c>, <c>POST /sync/{dataset}</c>,
        /// <c>GET /artifacts</c>, <c>GET|PUT /artifacts/{name}</c>.
        /// </summary>
        public (int Status, string Body) Handle(string method, string pathAndQuery, string body, string authorization = null)
        {
            DataPrincipal who = null;
            if (IdentityProvider != null)
            {
                who = IdentityProvider.Authenticate(authorization);
                if (who == null) return (401, Err("unauthorized", "A valid credential is required."));
            }
            try
            {
                var (path, query) = Split(pathAndQuery);
                var parts = path.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
                if (method == "GET" && parts.Length == 1 && parts[0] == "sync")
                    return (200, JsonNode.Array(ListAsync(default).Result.Where(d => Allowed(who, DataAction.Read, "dataset", d.Name))
                        .Select(d => JsonNode.Object().Set("name", d.Name).Set("version", d.Version).Set("schema", d.Schema))).ToJson());
                if (parts.Length == 2 && parts[0] == "sync")
                {
                    if (method == "GET")
                    {
                        Demand(who, DataAction.Read, "dataset", parts[1]);
                        var page = PullAsync(parts[1], long.Parse(Q(query, "since") ?? "0", CultureInfo.InvariantCulture), Q(query, "cursor"),
                            int.Parse(Q(query, "limit") ?? "500", CultureInfo.InvariantCulture), default).Result;
                        return (200, JsonNode.Object().Set("version", page.Version).Set("next", page.NextCursor == null ? JsonNode.Null : JsonNode.From(page.NextCursor))
                            .Set("records", JsonNode.Array(page.Records.Select(r => JsonNode.Object().Set("key", r.Key).Set("values", r.Values ?? JsonNode.Null).Set("version", r.Version)))).ToJson());
                    }
                    if (method == "POST")
                    {
                        Demand(who, DataAction.Write, "dataset", parts[1]);
                        var a = JsonNode.Parse(body);
                        var res = PushAsync(parts[1], a["schema"], a.Required("changes").Items.Select(c => new SyncPush(c.Required("key").AsString(), c["values"] == null || c["values"].IsNull ? null : c["values"], c["base"]?.AsInt64() ?? 0)).ToList(), default).Result;
                        var acc = JsonNode.Object();
                        foreach (var kv in res.Accepted) acc.Set(kv.Key, kv.Value);
                        return (200, JsonNode.Object().Set("accepted", acc).Set("conflicts", JsonNode.Array(res.Conflicts.Select(JsonNode.From))).ToJson());
                    }
                }
                if (method == "GET" && parts.Length == 1 && parts[0] == "artifacts")
                    return (200, JsonNode.Array(ListArtifactsAsync(default).Result.Where(x => Allowed(who, DataAction.Read, "artifact", x.Name))
                        .Select(x => JsonNode.Object().Set("name", x.Name).Set("hash", x.Hash).Set("media_type", x.MediaType).Set("kind", x.Kind))).ToJson());
                if (parts.Length == 2 && parts[0] == "artifacts")
                {
                    if (method == "GET")
                    {
                        Demand(who, DataAction.Read, "artifact", parts[1]);
                        return (200, JsonNode.Object().Set("content", Convert.ToBase64String(GetArtifactAsync(parts[1], default).Result)).ToJson());
                    }
                    if (method == "PUT")
                    {
                        Demand(who, DataAction.Write, "artifact", parts[1]);
                        var a = JsonNode.Parse(body);
                        bool ok = PutArtifactAsync(new SyncArtifactInfo(parts[1], null, a.GetString("media_type"), a.GetString("kind")), Convert.FromBase64String(a.Required("content").AsString()),
                            a["base"] == null || a["base"].IsNull ? null : a["base"].AsString(), default).Result;
                        return ok ? (200, "{\"ok\":true}") : (409, Err("conflict", "The artifact changed on the service."));
                    }
                }
                return (404, Err("not_found", $"{method} {path}"));
            }
            catch (AccessDeniedException ex) { return (403, Err("access_denied", ex.Message)); }
            catch (AggregateException ex) when (ex.InnerException is ResourceNotFoundException nf) { return (404, Err("not_found", nf.Message)); }
            catch (Exception ex) when (ex is FormatException || ex is KeyNotFoundException || ex is ArgumentException) { return (400, Err("bad_request", ex.Message)); }
        }

        private bool Allowed(DataPrincipal who, DataAction action, string kind, string resource)
        {
            if (Policies.Count == 0) return true;
            who ??= DataPrincipal.Anonymous;   // policies without an identity provider: callers are anonymous, not trusted
            var req = new AccessRequest(who, action, kind, resource);
            return Policies.All(p => p.Authorize(req).Allowed);
        }

        private void Demand(DataPrincipal who, DataAction action, string kind, string resource)
        {
            if (!Allowed(who, action, kind, resource)) throw new AccessDeniedException($"{who} may not {action} {kind} '{resource}'.");
        }

        private static (string, string) Split(string p) { int q = p.IndexOf('?'); return q < 0 ? (p, "") : (p.Substring(0, q), p.Substring(q + 1)); }
        private static string Q(string query, string name)
            => query.Split('&').Select(x => x.Split(new[] { '=' }, 2)).Where(x => x.Length == 2 && x[0] == name).Select(x => Uri.UnescapeDataString(x[1])).FirstOrDefault();
        private static string Err(string code, string message) => JsonNode.Object().Set("error", JsonNode.Object().Set("code", code).Set("message", message)).ToJson();
    }

    /// <summary>Talks to a <see cref="SyncServer"/> (or anything speaking its protocol) over HTTP; the credential travels with each call.</summary>
    public sealed class HttpSyncProvider : ISyncProvider, IArtifactSyncProvider
    {
        private readonly HttpConnector _http = new HttpConnector();
        private readonly string _url;

        public HttpSyncProvider(ConnectionOptions options, INetworkTransport network, ICredentialStore credentials = null)
        {
            _url = ((options ?? throw new ArgumentNullException(nameof(options)))["url"] ?? throw new ArgumentException("The provider needs a 'url'.")).TrimEnd('/');
            _http.Attach(new DataPlatform(network: network, credentials: credentials));
            _http.ConnectAsync(options, CancellationToken.None).GetAwaiter().GetResult();
        }

        public string Name => "http-sync";

        public async Task<IReadOnlyList<SyncDatasetInfo>> ListAsync(CancellationToken ct)
            => (await _http.GetJson(_url + "/sync", ct).ConfigureAwait(false)).Items.Select(d => new SyncDatasetInfo(d.Required("name").AsString(), d["version"].AsInt64(), d["schema"])).ToList();

        public async Task<SyncPage> PullAsync(string dataset, long sinceVersion, string cursor, int pageSize, CancellationToken ct)
        {
            var url = $"{_url}/sync/{Uri.EscapeDataString(dataset)}?since={sinceVersion.ToString(CultureInfo.InvariantCulture)}&limit={pageSize.ToString(CultureInfo.InvariantCulture)}"
                + (cursor != null ? "&cursor=" + Uri.EscapeDataString(cursor) : "");
            var n = await _http.GetJson(url, ct).ConfigureAwait(false);
            return new SyncPage(n.Required("records").Items.Select(r => new SyncRecord(r.Required("key").AsString(), r["values"].IsNull ? null : r["values"], r["version"].AsInt64())).ToList(),
                n["next"] == null || n["next"].IsNull ? null : n["next"].AsString(), n["version"].AsInt64());
        }

        public async Task<SyncPushResult> PushAsync(string dataset, JsonNode schema, IReadOnlyList<SyncPush> changes, CancellationToken ct)
        {
            var body = JsonNode.Object().Set("schema", schema).Set("changes", JsonNode.Array(changes.Select(c => JsonNode.Object().Set("key", c.Key).Set("values", c.Values ?? JsonNode.Null).Set("base", c.BaseVersion))));
            var n = await _http.GetJson($"{_url}/sync/{Uri.EscapeDataString(dataset)}", ct, "POST", body).ConfigureAwait(false);
            return new SyncPushResult(n.Required("accepted").Members.ToDictionary(m => m.Key, m => m.Value.AsInt64(), StringComparer.Ordinal), n.Required("conflicts").Items.Select(c => c.AsString()).ToList());
        }

        public async Task<IReadOnlyList<SyncArtifactInfo>> ListArtifactsAsync(CancellationToken ct)
            => (await _http.GetJson(_url + "/artifacts", ct).ConfigureAwait(false)).Items.Select(a => new SyncArtifactInfo(a.Required("name").AsString(), a.GetString("hash"), a.GetString("media_type"), a.GetString("kind"))).ToList();

        public async Task<byte[]> GetArtifactAsync(string name, CancellationToken ct)
            => Convert.FromBase64String((await _http.GetJson($"{_url}/artifacts/{Uri.EscapeDataString(name)}", ct).ConfigureAwait(false)).Required("content").AsString());

        public async Task<bool> PutArtifactAsync(SyncArtifactInfo info, byte[] content, string baseHash, CancellationToken ct)
        {
            try
            {
                await _http.GetJson($"{_url}/artifacts/{Uri.EscapeDataString(info.Name)}", ct, "PUT", JsonNode.Object().Set("media_type", info.MediaType).Set("kind", info.Kind)
                    .Set("content", Convert.ToBase64String(content)).Set("base", baseHash == null ? JsonNode.Null : JsonNode.From(baseHash))).ConfigureAwait(false);
                return true;
            }
            catch (ConnectorException ex) when (ex.Status == 409) { return false; }
        }
    }
}
