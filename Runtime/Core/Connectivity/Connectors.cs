using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Connectivity
{
    internal static class Async
    {
        /// <summary>A delay on the platform scheduler (works without threads).</summary>
        public static Task Delay(IDataPlatform platform, TimeSpan delay, CancellationToken ct)
        {
            if (delay <= TimeSpan.Zero) return Task.CompletedTask;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var timer = (platform?.Scheduler ?? DataPlatform.Current.Scheduler).CreateTimer(() => tcs.TrySetResult(true));
            var reg = ct.Register(() => { timer.Dispose(); tcs.TrySetCanceled(); });
            timer.Schedule((int)Math.Max(1, delay.TotalMilliseconds));
            return tcs.Task.ContinueWith(t => { reg.Dispose(); timer.Dispose(); return t; }, TaskScheduler.Default).Unwrap();
        }

        public static T Wait<T>(Task<T> t) => t.GetAwaiter().GetResult();
    }

    // ── Files ──────────────────────────────────────────────────────

    /// <summary>
    /// Files through the platform file system (SPEC §6 本地文件): CSV, TSV, JSON, JSONL, GeoJSON,
    /// GraphML, Excel — any registered <see cref="IDataFormatProvider"/>. Properties: <c>root</c>
    /// (directory), <c>format</c> (override), <c>encoding</c>, <c>delimiter</c>, <c>header</c>, <c>sheet</c>.
    /// Discover lists files under <c>root</c>; a dataset's path is its file name.
    /// </summary>
    public sealed class FileConnector : DataConnectorBase, Platform.IPlatformRequirements
    {
        internal FormatRegistry Formats { get; set; }

        public IReadOnlyList<string> Requires { get; } = new[] { AroAro.DataCore.Platform.PlatformRequirement.FileSystem };

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor
        {
            Name = "file", Description = "Local files: CSV, TSV, JSON, JSONL, GeoJSON, GraphML, Excel",
            Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Write, Consistency = ConsistencyBoundary.PerRequest
        };

        private IFileSystem Fs => DataPlatform.RequireFileSystem(Platform ?? DataPlatform.Current);
        private string Path(DatasetRef d) => Options["root"] == null ? d.Path : Options["root"].TrimEnd('/', '\\') + "/" + d.Path;

        internal FormatOptions FormatOptions() => new FormatOptions
        {
            Encoding = Options["encoding"] ?? "utf-8",
            Delimiter = Options["delimiter"] is string d && d.Length > 0 ? (d == "\\t" ? '\t' : d[0]) : (char?)null,
            HasHeader = Options["header"] != "false",
            Sheet = Options["sheet"]
        };

        private IDataFormatProvider FormatFor(DatasetRef d) => Options["format"] != null ? Formats[Options["format"]] : Formats.ForPath(d.Path);

        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct)
        {
            var root = Options["root"] ?? ".";
            IReadOnlyList<DatasetDescriptor> found = Fs.List(root).Select(f => System.IO.Path.GetFileName(f))
                .Where(f => Formats.All.Any(x => x.Extensions.Contains(System.IO.Path.GetExtension(f).TrimStart('.').ToLowerInvariant())))
                .Select(f => new DatasetDescriptor(new DatasetRef(System.IO.Path.GetFileNameWithoutExtension(f), f), f.EndsWith(".graphml", StringComparison.OrdinalIgnoreCase) ? "graph" : "table"))
                .ToList();
            return Task.FromResult(found);
        }

        internal FormatResult ReadFile(DatasetRef d)
        {
            var path = Path(d);
            if (!Fs.Exists(path)) throw new ResourceNotFoundException("file", path);
            using (var s = Fs.OpenRead(path)) return FormatFor(d).Read(s, FormatOptions());
        }

        public override Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct) => Task.FromResult(ReadFile(dataset).Schema);

        public override Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
        {
            var r = ReadFile(request.Dataset);
            IReadOnlyList<object[]> rows = request.Limit.HasValue ? r.Rows.Take((int)Math.Min(int.MaxValue, request.Limit.Value)).ToList() : r.Rows;
            return Task.FromResult(new DataResult(r.Schema, rows));
        }

        /// <summary>Writes (replaces) the file — only for sources that allow writing.</summary>
        public override Task<WriteResult> WriteAsync(WriteRequest request, CancellationToken ct)
        {
            if (request.Operation != ChangeOperation.Replace) throw new CapabilityNotSupportedException("file-write:" + request.Operation, "files are written whole (Replace).");
            using (var s = Fs.OpenWrite(Path(request.Dataset))) FormatFor(request.Dataset).Write(s, request.Schema, request.Rows, FormatOptions());
            return Task.FromResult(new WriteResult(request.Rows.Count));
        }
    }

    // ── HTTP / REST ────────────────────────────────────────────────

    /// <summary>
    /// REST APIs over the platform network transport (SPEC §6 HTTP API: 分页、认证、重试、增量读取).
    /// Properties: <c>url</c> (base), <c>datasets</c> (comma list of paths), <c>paging</c>
    /// (<c>none</c>|<c>link</c>|<c>offset</c>|<c>page</c>|<c>cursor</c>), <c>page_size</c>,
    /// <c>auth</c> (<c>bearer</c>|<c>api-key</c>|<c>basic</c>; secret from the credential store),
    /// <c>auth_header</c>, <c>since_param</c> and <c>cursor_field</c> (incremental reads).
    /// Responses are JSON arrays or objects with <c>rows</c>/<c>data</c>/<c>items</c>/<c>results</c>.
    /// </summary>
    public sealed class HttpConnector : DataConnectorBase, Platform.IPlatformRequirements
    {
        public IReadOnlyList<string> Requires { get; } = new[] { AroAro.DataCore.Platform.PlatformRequirement.Http };

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor
        {
            Name = "http", Description = "REST/JSON APIs with paging, authentication, retry and incremental reads",
            Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Paging | ConnectorCapabilities.Incremental | ConnectorCapabilities.Subscribe,
            IsRemote = true, Consistency = ConsistencyBoundary.PerRequest
        };

        private INetworkTransport Net => DataPlatform.RequireNetwork(Platform ?? DataPlatform.Current);

        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct)
        {
            IReadOnlyList<DatasetDescriptor> list = (Options["datasets"] ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => new DatasetDescriptor(new DatasetRef(p.Trim().Trim('/').Replace('/', '_'), p.Trim()))).ToList();
            return Task.FromResult(list);
        }

        public override async Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct)
            => (await ReadAsync(new ReadRequest(dataset) { Limit = 100 }, ct).ConfigureAwait(false)).Schema;

        public override async Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
        {
            string paging = Options["paging"] ?? "none";
            int pageSize = int.TryParse(Options["page_size"], out var ps) ? ps : 100;
            var all = new List<JsonNode>();
            string token = request.PageToken;
            string url = null;
            int maxPages = int.TryParse(Options["max_pages"], out var mp) ? mp : 10_000;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 0; ; page++)
            {
                if (page >= maxPages) throw new ConnectorException(Options["url"], null, $"more than {maxPages} pages; stopping (set 'max_pages').");
                if (token != null && !seen.Add(token)) throw new ConnectorException(Options["url"], null, $"the server returned the same page token '{token}' twice; stopping.");
                url = PageUrl(request, paging, pageSize, token);
                var body = await GetJson(url, ct).ConfigureAwait(false);
                var items = (body.Kind == JsonKind.Array ? body : body["rows"] ?? body["data"] ?? body["items"] ?? body["results"])?.Items
                    ?? throw new FormatException($"{url}: expected a JSON array or an object with rows/data/items/results.");
                all.AddRange(items);
                token = NextToken(paging, body, items.Count, pageSize, token);
                if (token == null || (request.Limit.HasValue && all.Count >= request.Limit.Value)) break;
                if (request.PageToken != null) break; // the caller pages itself
            }
            var result = Infer.FromObjects(request.Limit.HasValue ? all.Take((int)request.Limit.Value).ToList() : all, new FormatOptions());
            string cursor = null;
            if (Options["cursor_field"] is string cf && result.Schema.Contains(cf))
            {
                int i = result.Schema.IndexOf(cf);
                // The largest value by the field's own ordering (numbers as numbers, not text).
                var max = result.Rows.Select(r => r[i]).Where(v => v != null).OrderBy(v => v, Comparer<object>.Create(DataValues.Compare)).LastOrDefault();
                cursor = max == null ? request.Since : DataValues.ToCanonicalString(max);
            }
            return new DataResult(result.Schema, result.Rows, request.PageToken != null ? token : null, cursor ?? request.Since);
        }

        private string PageUrl(ReadRequest r, string paging, int size, string token)
        {
            if (paging == "link" && token != null) return token;
            var url = (Options["url"] ?? throw new ArgumentException("The HTTP connector needs a 'url'.")).TrimEnd('/') + "/" + r.Dataset.Path.TrimStart('/');
            var q = new List<string>();
            switch (paging)
            {
                case "offset": q.Add("offset=" + (token ?? "0")); q.Add("limit=" + size); break;
                case "page": q.Add("page=" + (token ?? "1")); q.Add("per_page=" + size); break;
                case "cursor": if (token != null) q.Add("cursor=" + Uri.EscapeDataString(token)); break;
            }
            if (r.Since != null && Options["since_param"] is string sp) q.Add(sp + "=" + Uri.EscapeDataString(r.Since));
            return q.Count == 0 ? url : url + (url.Contains("?") ? "&" : "?") + string.Join("&", q);
        }

        private static string NextToken(string paging, JsonNode body, int count, int size, string token)
        {
            switch (paging)
            {
                case "link": return body.Kind == JsonKind.Object ? body.GetString("next") : null;
                case "offset": return count < size ? null : ((token == null ? 0 : long.Parse(token, CultureInfo.InvariantCulture)) + count).ToString(CultureInfo.InvariantCulture);
                case "page": return count < size ? null : ((token == null ? 1 : long.Parse(token, CultureInfo.InvariantCulture)) + 1).ToString(CultureInfo.InvariantCulture);
                case "cursor": return body.Kind == JsonKind.Object ? body.GetString("next_cursor") : null;
                default: return null;
            }
        }

        internal async Task<JsonNode> GetJson(string url, CancellationToken ct, string method = "GET", JsonNode payload = null)
        {
            var retry = Options.Retry ?? RetryPolicy.Default;
            for (int attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var req = new NetworkRequest { Method = method, Url = url, Timeout = Options.Timeout };
                req.Headers["Accept"] = "application/json";
                if (payload != null) { req.Headers["Content-Type"] = "application/json"; req.Body = new UTF8Encoding(false).GetBytes(payload.ToJson()); }
                Authenticate(req);
                NetworkResponse resp = null;
                Exception error = null;
                try { resp = await Net.SendAsync(req, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is DataCoreException)) { error = ex; }
                if (resp != null && resp.IsSuccess) return JsonNode.Parse(Encoding.UTF8.GetString(resp.Body ?? Array.Empty<byte>()));
                if (resp != null && (resp.StatusCode == 401 || resp.StatusCode == 403))
                {
                    // The server's own authorization decides (SPEC §19: the client is not the trust boundary); report it as such.
                    throw new Security.AccessDeniedException($"{url}: the server refused access ({resp.StatusCode}): {Encoding.UTF8.GetString(resp.Body ?? Array.Empty<byte>())}");
                }
                bool transient = error != null || resp.StatusCode == 429 || resp.StatusCode >= 500 || resp.StatusCode == 408;
                if (!transient || attempt >= retry.MaxAttempts)
                    throw new ConnectorException(url, resp?.StatusCode, error?.Message ?? Encoding.UTF8.GetString(resp?.Body ?? Array.Empty<byte>()), error);
                var wait = retry.Delay(attempt);
                if (resp != null && resp.Headers.TryGetValue("Retry-After", out var ra) && int.TryParse(ra, out var secs)) wait = TimeSpan.FromSeconds(Math.Min(secs, retry.MaxDelay.TotalSeconds));
                await Async.Delay(Platform, wait, ct).ConfigureAwait(false);
            }
        }

        private void Authenticate(NetworkRequest req)
        {
            switch (Options["auth"])
            {
                case null: return;
                case "bearer": req.Headers["Authorization"] = "Bearer " + Secret(); return;
                case "basic": req.Headers["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Secret())); return;
                case "api-key": req.Headers[Options["auth_header"] ?? "X-API-Key"] = Secret(); return;
                default: throw new ArgumentException($"Unknown auth '{Options["auth"]}'.");
            }
        }

        /// <summary>Live changes by polling incremental reads (<c>poll_ms</c>, default 5000; needs <c>cursor_field</c>).</summary>
        public override IDataSubscription Subscribe(SubscriptionRequest request)
            => new PollingSubscription(this, Platform, request, TimeSpan.FromMilliseconds(int.TryParse(Options["poll_ms"], out var ms) ? ms : 5000), Options.Retry ?? RetryPolicy.Default);
    }

    /// <summary>A failed call to an external system.</summary>
    public sealed class ConnectorException : DataCoreException
    {
        public ConnectorException(string target, int? status, string message, Exception inner = null)
            : base($"{target}: {(status.HasValue ? "HTTP " + status + ": " : "")}{message}", inner) { Status = status; }
        public int? Status { get; }
        public override string Code => "connector_error";
    }

    /// <summary>
    /// Live subscription by polling incremental reads; reconnects with backoff after failures and
    /// resumes from the last cursor (SPEC §10 断线重连).
    /// </summary>
    public sealed class PollingSubscription : IDataSubscription
    {
        private readonly IDataConnector _connector;
        private readonly IDataPlatform _platform;
        private readonly SubscriptionRequest _request;
        private readonly TimeSpan _interval;
        private readonly RetryPolicy _retry;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private string _cursor;

        public PollingSubscription(IDataConnector connector, IDataPlatform platform, SubscriptionRequest request, TimeSpan interval, RetryPolicy retry)
        {
            _connector = connector; _platform = platform; _request = request; _interval = interval; _retry = retry; _cursor = request.Since;
            Status = new ConnectionStatus(ConnectionState.Disconnected);
        }

        public event Action<ChangeBatch> Changed;
        public event Action<ConnectionStatus> StatusChanged;
        public ConnectionStatus Status { get; private set; }
        public string Cursor => _cursor;

        private void SetStatus(ConnectionState s, string message = null) { Status = new ConnectionStatus(s, message); StatusChanged?.Invoke(Status); }

        public void Start() => _ = Loop();

        private async Task Loop()
        {
            int failures = 0;
            SetStatus(ConnectionState.Connecting);
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var r = await _connector.ReadAsync(new ReadRequest(_request.Dataset) { Since = _cursor }, _stop.Token).ConfigureAwait(false);
                    if (failures > 0 || Status.State != ConnectionState.Connected) SetStatus(ConnectionState.Connected);
                    failures = 0;
                    if (r.Rows.Count > 0 && r.Cursor != _cursor) Changed?.Invoke(new ChangeBatch(r.Schema, ChangeOperation.Upsert, r.Rows, cursor: r.Cursor));
                    _cursor = r.Cursor ?? _cursor;
                    await Async.Delay(_platform, _interval, _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    failures++;
                    SetStatus(failures >= _retry.MaxAttempts * 4 ? ConnectionState.Failed : ConnectionState.Reconnecting, ex.Message);
                    try { await Async.Delay(_platform, _retry.Delay(failures), _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
            SetStatus(ConnectionState.Disconnected);
        }

        public void Dispose() => _stop.Cancel();
    }

    // ── Gateway ────────────────────────────────────────────────────

    /// <summary>
    /// The DataCore HTTP Gateway client (SPEC §6: backends a device cannot reach directly — databases,
    /// graph stores — served with the same logical access). Datasets, schemas, paged and filtered
    /// reads, and whole query plans run remotely (a remote execution engine, SPEC §7.2).
    /// Property: <c>url</c>.
    /// </summary>
    public sealed class GatewayConnector : DataConnectorBase, IPushdownConnector, Platform.IPlatformRequirements
    {
        /// <summary>The gateway evaluates filters with DataCore semantics; only expressions tied to local state (parameters, selections, subqueries) stay local.</summary>
        public bool CanFilter(ScalarExpr e)
            => !(e is ParameterExpr || e is SelectionExpr || e is InSubqueryExpr || e is ExistsExpr || (e is InExpr i && i.ListParameter != null)) && e.Children.All(CanFilter);

        private readonly HttpConnector _http = new HttpConnector();

        public IReadOnlyList<string> Requires { get; } = new[] { AroAro.DataCore.Platform.PlatformRequirement.Http };

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor
        {
            Name = "gateway", Description = "DataCore HTTP Gateway: remote datasets with pushdown and remote query execution",
            Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Paging | ConnectorCapabilities.Pushdown | ConnectorCapabilities.QueryExecution,
            IsRemote = true
        };

        public override async Task<ConnectionStatus> ConnectAsync(ConnectionOptions options, CancellationToken ct)
        {
            await base.ConnectAsync(options, ct).ConfigureAwait(false);
            _http.Attach(Platform);
            await _http.ConnectAsync(options, ct).ConfigureAwait(false);
            return ConnectionStatus.Connected;
        }

        private string Url(string path) => (Options["url"] ?? throw new ArgumentException("The gateway connector needs a 'url'.")).TrimEnd('/') + path;

        public override async Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct)
            => (await _http.GetJson(Url("/datasets"), ct).ConfigureAwait(false)).Items
                .Select(d => new DatasetDescriptor(new DatasetRef(d.Required("name").AsString()), d.GetString("kind", "table"), d.Has("rows") ? d.GetInt64("rows") : (long?)null)).ToList();

        public override async Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct)
            => Schema.FromJson(await _http.GetJson(Url("/datasets/" + Uri.EscapeDataString(dataset.Path) + "/schema"), ct).ConfigureAwait(false));

        public override async Task<DataResult> ReadAsync(ReadRequest r, CancellationToken ct)
        {
            JsonNode reply;
            if (r.Plan != null)
                reply = await _http.GetJson(Url("/query"), ct, "POST", JsonNode.Object().Set("plan", r.Plan.ToJson())).ConfigureAwait(false);
            else
            {
                var body = JsonNode.Object();
                if (r.Filter != null) body.Set("filter", r.Filter.ToJson());
                if (r.Limit.HasValue) body.Set("limit", r.Limit.Value);
                if (r.PageToken != null) body.Set("page_token", r.PageToken);
                reply = await _http.GetJson(Url("/datasets/" + Uri.EscapeDataString(r.Dataset.Path) + "/read"), ct, "POST", body).ConfigureAwait(false);
            }
            var schema = Schema.FromJson(reply.Required("schema"));
            var rows = reply.Required("rows").Items.Select(row => schema.Fields.Select((f, i) => DataValues.FromJson(row.Items[i], f.Type)).ToArray()).ToList();
            return new DataResult(schema, rows, reply.GetString("next_page_token"), filterApplied: r.Filter != null);
        }
    }

    /// <summary>
    /// Serves a context through the gateway protocol (transport-free; host it with any HTTP server):
    /// <c>GET /datasets</c>, <c>GET /datasets/{name}/schema</c>, <c>POST /datasets/{name}/read</c>
    /// (<c>filter</c>, <c>limit</c>, <c>page_token</c>), <c>POST /query</c> (<c>plan</c>).
    /// </summary>
    public sealed class GatewayServer
    {
        private readonly DataContext _context;
        public GatewayServer(DataContext context, int pageSize = 5000) { _context = context; PageSize = pageSize; }
        public int PageSize { get; }

        /// <summary>When set, every request must carry a credential it accepts; the request then runs as that principal under the server's policies.</summary>
        public Security.IIdentityProvider IdentityProvider { get; set; }

        public (int Status, string Body) Handle(string method, string path, string body) => Handle(method, path, body, null);

        public (int Status, string Body) Handle(string method, string path, string body, string authorization)
        {
            IDisposable who = null;
            if (IdentityProvider != null)
            {
                var principal = IdentityProvider.Authenticate(authorization);
                if (principal == null) return (401, Error("unauthorized", "A valid credential is required."));
                who = _context.Security.As(principal);
            }
            using (who) return HandleAs(method, path, body);
        }

        private (int Status, string Body) HandleAs(string method, string path, string body)
        {
            try
            {
                var parts = (path ?? "/").Split('?')[0].Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
                if (method == "GET" && parts.Length == 1 && parts[0] == "datasets")
                    return (200, JsonNode.Array(_context.Datasets.All.Select(d => JsonNode.Object().Set("name", d.Name).Set("kind", Dataset.KindName(d.Kind))
                        .Set("rows", (long)(d is Model.DataTable t ? t.Count : ((DataGraph)d).NodeCount)))).ToJson());
                if (method == "GET" && parts.Length == 3 && parts[0] == "datasets" && parts[2] == "schema")
                    return (200, _context.Queries.Validate(Plan.Query.From(parts[1]).Plan).ToJson().ToJson());
                if (method == "POST" && parts.Length == 3 && parts[0] == "datasets" && parts[2] == "read")
                {
                    var a = string.IsNullOrWhiteSpace(body) ? JsonNode.Object() : JsonNode.Parse(body);
                    long offset = a.Has("page_token") ? long.Parse(a.GetString("page_token"), CultureInfo.InvariantCulture) : 0;
                    if (offset < 0) throw new ArgumentException("page_token must not be negative.");
                    // 'limit' is the number of rows still wanted from this position (the client sends what it still needs).
                    long? limit = a.Has("limit") ? a.GetInt64("limit") : (long?)null;
                    if (limit < 0) throw new ArgumentException("limit must not be negative.");
                    var q = Plan.Query.From(parts[1]);
                    if (a.Has("filter")) q = q.Where(ScalarExpr.FromJson(a["filter"]));
                    long take = Math.Min(limit ?? long.MaxValue, PageSize);
                    var r = take == 0 ? null : _context.Queries.Execute(new LimitNode(q.Plan, take + 1, offset));
                    var schema = r?.Schema ?? _context.Queries.Validate(q.Plan);
                    var rows = r == null ? new List<object[]>() : r.Rows.Take((int)take).ToList();
                    var reply = Result(schema, rows);
                    bool more = r != null && r.Count > take && (!limit.HasValue || take < limit.Value);
                    if (more) reply.Set("next_page_token", (offset + take).ToString(CultureInfo.InvariantCulture));
                    return (200, reply.ToJson());
                }
                if (method == "POST" && parts.Length == 3 && parts[0] == "operators" && parts[2] == "run")
                {
                    // Isolated execution: the operator runs here, on data sent with the request (SPEC §19 隔离执行).
                    var a = JsonNode.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                    var op = _context.Operators[parts[1]];
                    var inputs = new Dictionary<string, Compute.OperatorInput>(StringComparer.Ordinal);
                    foreach (var m in a["inputs"]?.Members ?? Array.Empty<KeyValuePair<string, JsonNode>>())
                    {
                        var schema = Schema.FromJson(m.Value.Required("schema"), _context.Types);
                        var rows = m.Value.Required("rows").Items.Select(row => schema.Fields.Select((f, i) => DataValues.FromJson(row.Items[i], f.Type, _context.Types)).ToArray()).ToList();
                        inputs[m.Key] = Compute.OperatorInput.FromValue(Compute.OperatorValue.Of(new Compute.RowSet(schema, rows)));
                    }
                    var parameters = (a["parameters"]?.Members ?? Array.Empty<KeyValuePair<string, JsonNode>>()).ToDictionary(m => m.Key,
                        m => op.Descriptor.Parameters.FirstOrDefault(p => p.Name == m.Key) is Compute.OperatorParameter decl && !m.Value.IsNull ? DataValues.FromJson(m.Value, decl.Type, _context.Types) : Infer.Untyped(m.Value));
                    var result = _context.Jobs.RunAndWait(op.Descriptor.Name, inputs, parameters);
                    var outs = JsonNode.Object();
                    foreach (var o in result.Outputs.Where(o => o.Value.Kind == Compute.PortKind.Table)) outs.Set(o.Key, Result(o.Value.Table.Schema, o.Value.Table.Rows));
                    var metrics = JsonNode.Object();
                    foreach (var kv in result.Metrics ?? new Dictionary<string, object>()) metrics.Set(kv.Key, Provenance.LineageStore.ValueJson(kv.Value));
                    return (200, JsonNode.Object().Set("outputs", outs).Set("metrics", metrics).ToJson());
                }
                if (method == "POST" && parts.Length == 1 && parts[0] == "query")
                {
                    if (string.IsNullOrWhiteSpace(body)) throw new FormatException("A 'plan' is required.");
                    var r = _context.Queries.Execute(PlanNode.FromJson(JsonNode.Parse(body).Required("plan")));
                    return (200, Result(r.Schema, r.Rows).ToJson());
                }
                return (404, Error("not_found", $"No route {method} /{string.Join("/", parts)}."));
            }
            catch (Security.AccessDeniedException ex) { return (403, Error("access_denied", ex.Message)); }
            catch (ResourceNotFoundException ex) { return (404, Error("not_found", ex.Message)); }
            catch (QueryValidationException ex) { return (400, Error("invalid_query", ex.Message)); }
            catch (FormatException ex) { return (400, Error("invalid_request", ex.Message)); }
            catch (ArgumentException ex) { return (400, Error("invalid_request", ex.Message)); }
            catch (KeyNotFoundException ex) { return (400, Error("invalid_request", ex.Message)); }
            catch (DataCoreException ex) { return (400, Error(ex.Code, ex.Message)); }
        }

        private static JsonNode Result(Schema schema, IEnumerable<object[]> rows)
            => JsonNode.Object().Set("schema", schema.ToJson()).Set("rows", JsonNode.Array(rows.Select(r => JsonNode.Array(schema.Fields.Select((f, i) => DataValues.ToJson(r[i], f.Type))))));

        private static string Error(string code, string message) => JsonNode.Object().Set("error", JsonNode.Object().Set("code", code).Set("message", message)).ToJson();
    }

    // ── SQL databases (ADO.NET) ────────────────────────────────────

    /// <summary>SQL flavour differences that matter for generated statements.</summary>
    public sealed class SqlDialect
    {
        public static readonly SqlDialect Sqlite = new SqlDialect { Name = "sqlite", TablesQuery = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'", CaseSensitiveStrings = true };
        public static readonly SqlDialect PostgreSql = new SqlDialect { Name = "postgresql", QuoteOpen = "\"", QuoteClose = "\"", CaseSensitiveStrings = true };
        public static readonly SqlDialect MySql = new SqlDialect { Name = "mysql", QuoteOpen = "`", QuoteClose = "`" };
        public static readonly SqlDialect SqlServer = new SqlDialect { Name = "sqlserver", QuoteOpen = "[", QuoteClose = "]", LimitStyle = "top" };

        public string Name { get; set; } = "standard";
        public string QuoteOpen { get; set; } = "\"";
        public string QuoteClose { get; set; } = "\"";

        /// <summary><c>limit</c> (LIMIT n OFFSET m) or <c>top</c> (SELECT TOP n … / OFFSET FETCH).</summary>
        public string LimitStyle { get; set; } = "limit";
        public string TablesQuery { get; set; } = "SELECT table_name FROM information_schema.tables WHERE table_schema NOT IN ('information_schema','pg_catalog')";

        /// <summary>String comparisons are ordinal and case-sensitive by default (only then are string filters pushed down).</summary>
        public bool CaseSensitiveStrings { get; set; }
        public string ParameterPrefix { get; set; } = "@";

        public string Quote(string id) => QuoteOpen + id.Replace(QuoteClose, QuoteClose + QuoteClose) + QuoteClose;
    }

    /// <summary>
    /// Relational databases through ADO.NET (SPEC §6 数据库): SQLite, PostgreSQL, MySQL, SQL Server —
    /// pass the provider's connection factory (e.g. <c>() => new SqliteConnection(cs)</c>) and its
    /// dialect. Filters that keep DataCore's semantics and limits run in the database; writes
    /// (only when allowed) run in one database transaction per request.
    /// </summary>
    public sealed class SqlConnector : DataConnectorBase, IPushdownConnector, Platform.IPlatformRequirements
    {
        private readonly Func<DbConnection> _factory;
        private readonly SqlDialect _dialect;

        public SqlConnector(Func<DbConnection> connectionFactory, SqlDialect dialect = null)
        {
            _factory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _dialect = dialect ?? SqlDialect.Sqlite;
        }

        /// <summary>Database drivers open sockets: not in WebGL (reach the database through a gateway there).</summary>
        public IReadOnlyList<string> Requires { get; } = new[] { AroAro.DataCore.Platform.PlatformRequirement.RawSockets };

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor
        {
            Name = "sql:" + _dialect.Name, Description = "SQL database via ADO.NET (" + _dialect.Name + ")",
            Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Write | ConnectorCapabilities.Paging | ConnectorCapabilities.Pushdown | ConnectorCapabilities.Incremental | ConnectorCapabilities.Subscribe,
            Consistency = ConsistencyBoundary.PerRequest, IsRemote = Options["remote"] == "true"
        };

        private DbConnection Open()
        {
            var c = _factory();
            if (c.State != System.Data.ConnectionState.Open) c.Open();
            return c;
        }

        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct)
        {
            using (var c = Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = _dialect.TablesQuery;
                var list = new List<DatasetDescriptor>();
                using (var r = cmd.ExecuteReader()) while (r.Read()) list.Add(new DatasetDescriptor(new DatasetRef(r.GetString(0))));
                return Task.FromResult((IReadOnlyList<DatasetDescriptor>)list);
            }
        }

        public override Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct)
        {
            using (var c = Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = $"SELECT * FROM {_dialect.Quote(dataset.Path)} WHERE 1=0";
                using (var r = cmd.ExecuteReader()) return Task.FromResult(SchemaOf(r));
            }
        }

        private static Schema SchemaOf(DbDataReader r)
        {
            var b = Schema.Builder();
            for (int i = 0; i < r.FieldCount; i++) b.Add(r.GetName(i), TypeOf(r.GetFieldType(i), r.GetDataTypeName(i)));
            return b.Build();
        }

        private static DataType TypeOf(Type t, string declared)
        {
            var d = (declared ?? "").ToUpperInvariant();
            if (t == typeof(long) || t == typeof(int) || t == typeof(short) || t == typeof(byte)) return d.Contains("BOOL") ? DataType.Bool : DataType.Int64;
            if (t == typeof(double) || t == typeof(float)) return DataType.Float64;
            if (t == typeof(decimal)) return DataType.Decimal;
            if (t == typeof(bool)) return DataType.Bool;
            if (t == typeof(DateTime) || t == typeof(DateTimeOffset)) return DataType.Timestamp;
            if (t == typeof(byte[])) return DataType.Binary;
            if (d.Contains("INT")) return DataType.Int64;
            if (d.Contains("REAL") || d.Contains("FLOA") || d.Contains("DOUB")) return DataType.Float64;
            if (d.Contains("DEC") || d.Contains("NUMERIC")) return DataType.Decimal;
            return DataType.String;
        }

        public bool CanFilter(ScalarExpr e) => Translate(e, new List<object>()) != null;

        /// <summary>SQL for a predicate, or null if it cannot be expressed with the same meaning.</summary>
        internal string Translate(ScalarExpr e, List<object> args)
        {
            string P(object v) { args.Add(v); return _dialect.ParameterPrefix + "p" + (args.Count - 1); }
            bool StringSafe(object v) => !(v is string) || _dialect.CaseSensitiveStrings;
            switch (e)
            {
                case ColumnExpr c when c.Name.IndexOf('.') < 0: return _dialect.Quote(c.Name);
                case LiteralExpr l when l.Value != null && StringSafe(l.Value) && !(l.Value is DateTimeOffset): return P(l.Value);
                case UnaryExpr u when u.Operator == UnaryOperator.IsNull || u.Operator == UnaryOperator.IsNotNull:
                    var col = Translate(u.Operand, args);
                    return u.Operand is ColumnExpr && col != null ? $"({col} IS {(u.Operator == UnaryOperator.IsNull ? "" : "NOT ")}NULL)" : null;
                case UnaryExpr u when u.Operator == UnaryOperator.Not:
                    var inner = Translate(u.Operand, args);
                    return inner == null ? null : $"(NOT {inner})";
                case BinaryExpr b:
                    string op;
                    switch (b.Operator)
                    {
                        case BinaryOperator.Equal: op = "="; break;
                        case BinaryOperator.NotEqual: op = "<>"; break;
                        case BinaryOperator.Less: op = "<"; break;
                        case BinaryOperator.LessOrEqual: op = "<="; break;
                        case BinaryOperator.Greater: op = ">"; break;
                        case BinaryOperator.GreaterOrEqual: op = ">="; break;
                        case BinaryOperator.And: op = "AND"; break;
                        case BinaryOperator.Or: op = "OR"; break;
                        default: return null;
                    }
                    // Only column-vs-literal comparisons (and AND/OR of translatable parts): no type coercion surprises.
                    if (op != "AND" && op != "OR" && !(b.Left is ColumnExpr && b.Right is LiteralExpr || b.Left is LiteralExpr && b.Right is ColumnExpr)) return null;
                    // String ordering follows the database collation, not DataCore's ordinal order: only equality is pushed.
                    if ((op == "<" || op == "<=" || op == ">" || op == ">=") && (b.Left is LiteralExpr ll && ll.Value is string || b.Right is LiteralExpr rl && rl.Value is string)) return null;
                    var l2 = Translate(b.Left, args);
                    var r2 = Translate(b.Right, args);
                    return l2 == null || r2 == null ? null : $"({l2} {op} {r2})";
                case InExpr i when i.ListParameter == null && i.Operand is ColumnExpr && i.Values.All(v => v is LiteralExpr lv && lv.Value != null && StringSafe(lv.Value)):
                    var operand = Translate(i.Operand, args);
                    return $"({operand} {(i.Negated ? "NOT IN" : "IN")} ({string.Join(", ", i.Values.Select(v => P(((LiteralExpr)v).Value)))}))";
                default: return null;
            }
        }

        public override Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
        {
            using (var c = Open())
            using (var cmd = c.CreateCommand())
            {
                var args = new List<object>();
                string where = request.Filter != null ? Translate(request.Filter, args) : null;
                var clauses = new List<string>();
                if (where != null) clauses.Add(where);
                if (request.Since != null && Options["cursor_field"] is string cf)
                {
                    clauses.Add($"{_dialect.Quote(cf)} > {_dialect.ParameterPrefix}p{args.Count}");
                    // Bind the cursor with the field's type (a text cursor against a number column fails on strict databases).
                    var cfType = GetSchemaAsync(request.Dataset, ct).Result is Schema ss && ss.Contains(cf) ? ss[cf].Type : DataType.String;
                    var typed = DataValues.Cast(request.Since, cfType);
                    args.Add(typed is DateTimeOffset dto0 ? (object)dto0.UtcDateTime : typed);
                }
                bool incremental = request.Since != null;
                long offset = request.PageToken != null ? long.Parse(request.PageToken, CultureInfo.InvariantCulture) : 0;
                int pageSize = int.TryParse(Options["page_size"], out var ps) ? ps : int.MaxValue;
                // Incremental reads take everything after the cursor: a page boundary inside equal cursor values would lose rows.
                long take = Math.Min(request.Limit ?? long.MaxValue, !incremental && (request.PageToken != null || Options["page_size"] != null) ? pageSize : long.MaxValue);
                string cols = request.Fields == null ? "*" : string.Join(", ", request.Fields.Select(_dialect.Quote));
                string sql = $"SELECT {cols} FROM {_dialect.Quote(request.Dataset.Path)}" + (clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : "");
                if (Options["cursor_field"] is string order) sql += $" ORDER BY {_dialect.Quote(order)}";
                else if (take != long.MaxValue || offset > 0) sql += " ORDER BY 1";   // paging needs a stable order
                if (take != long.MaxValue || offset > 0)
                    sql += _dialect.LimitStyle == "top"
                        ? $" OFFSET {offset} ROWS" + (take != long.MaxValue ? $" FETCH NEXT {take + 1} ROWS ONLY" : "")
                        : (take != long.MaxValue ? $" LIMIT {take + 1}" : " LIMIT -1") + (offset > 0 ? $" OFFSET {offset}" : "");
                cmd.CommandText = sql;
                for (int i = 0; i < args.Count; i++)
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = _dialect.ParameterPrefix + "p" + i;
                    p.Value = args[i] ?? DBNull.Value;
                    cmd.Parameters.Add(p);
                }
                var rows = new List<object[]>();
                Schema schema;
                using (var r = cmd.ExecuteReader())
                {
                    schema = SchemaOf(r);
                    while (r.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        var v = new object[r.FieldCount];
                        for (int i = 0; i < v.Length; i++) v[i] = r.IsDBNull(i) ? null : DataValues.Normalize(Plain(r.GetValue(i)), schema.Fields[i].Type);
                        rows.Add(v);
                    }
                }
                string next = null;
                if (take != long.MaxValue && rows.Count > take) { rows.RemoveAt(rows.Count - 1); next = (offset + take).ToString(CultureInfo.InvariantCulture); }
                string cursor = request.Since;
                if (Options["cursor_field"] is string cfield && schema.Contains(cfield))
                {
                    int ci = schema.IndexOf(cfield);
                    var last = rows.Select(x => x[ci]).Where(x => x != null).LastOrDefault();
                    if (last != null) cursor = DataValues.ToCanonicalString(last);
                }
                return Task.FromResult(new DataResult(schema, rows, !incremental && (request.PageToken != null || Options["page_size"] != null) ? next : null, cursor, filterApplied: where != null || request.Filter == null));
            }
        }

        private static object Plain(object v) => v is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : v;

        public override Task<WriteResult> WriteAsync(WriteRequest request, CancellationToken ct)
        {
            if (request.Operation != ChangeOperation.Append)
                throw new CapabilityNotSupportedException("sql-write:" + request.Operation, "SQL sources accept appends (INSERT); updates need the database's own tools.");
            using (var c = Open())
            using (var tx = c.BeginTransaction())
            {
                var names = request.Schema.Fields.Select(f => f.Name).ToList();
                foreach (var row in request.Rows)
                {
                    using (var cmd = c.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = $"INSERT INTO {_dialect.Quote(request.Dataset.Path)} ({string.Join(", ", names.Select(_dialect.Quote))}) VALUES ({string.Join(", ", names.Select((n, i) => _dialect.ParameterPrefix + "p" + i))})";
                        for (int i = 0; i < names.Count; i++)
                        {
                            var p = cmd.CreateParameter();
                            p.ParameterName = _dialect.ParameterPrefix + "p" + i;
                            p.Value = row[i] is DateTimeOffset dto ? dto.UtcDateTime : row[i] ?? DBNull.Value;
                            cmd.Parameters.Add(p);
                        }
                        cmd.ExecuteNonQuery();
                    }
                }
                tx.Commit();
                return Task.FromResult(new WriteResult(request.Rows.Count));
            }
        }

        public override IDataSubscription Subscribe(SubscriptionRequest request)
            => new PollingSubscription(this, Platform, request, TimeSpan.FromMilliseconds(int.TryParse(Options["poll_ms"], out var ms) ? ms : 5000), Options.Retry ?? RetryPolicy.Default);
    }

    /// <summary>A connector that decides per predicate whether it can filter with the same meaning as DataCore.</summary>
    public interface IPushdownConnector
    {
        bool CanFilter(ScalarExpr predicate);
    }

    /// <summary>
    /// Runs operators on a DataCore gateway (SPEC §19: isolated execution — the operator never runs in
    /// this process). Register it as a compute provider; jobs on its backend, and untrusted operators
    /// when isolation is required, go there. The caller's credential travels with each call.
    /// </summary>
    public sealed class GatewayOperatorExecutor : Platform.IOperatorExecutor
    {
        private readonly HttpConnector _http = new HttpConnector();
        private readonly ConnectionOptions _options;

        public GatewayOperatorExecutor(string name, ConnectionOptions options, INetworkTransport network, ICredentialStore credentials = null)
        {
            Name = name ?? "remote:gateway";
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _http.Attach(new DataPlatform(network: network, credentials: credentials));
            _http.ConnectAsync(options, CancellationToken.None).GetAwaiter().GetResult();
        }

        public string Name { get; }
        public bool IsRemote => true;
        public bool IsIsolated => true;

        public async Task<Compute.OperatorResult> ExecuteAsync(string operatorName, IReadOnlyDictionary<string, Compute.OperatorValue> inputs, IReadOnlyDictionary<string, object> parameters, CancellationToken ct)
        {
            var ins = JsonNode.Object();
            foreach (var kv in inputs)
            {
                if (kv.Value.Kind != Compute.PortKind.Table) throw new CapabilityNotSupportedException("isolated-input:" + kv.Value.Kind, "only table inputs can be sent to an isolated executor.");
                var t = kv.Value.Table;
                ins.Set(kv.Key, JsonNode.Object().Set("schema", t.Schema.ToJson()).Set("rows", JsonNode.Array(t.Rows.Select(r => JsonNode.Array(t.Schema.Fields.Select((f, i) => DataValues.ToJson(r[i], f.Type)))))));
            }
            var ps = JsonNode.Object();
            foreach (var kv in parameters ?? new Dictionary<string, object>()) ps.Set(kv.Key, Provenance.LineageStore.ValueJson(kv.Value));
            var url = (_options["url"] ?? throw new ArgumentException("The executor needs a 'url'.")).TrimEnd('/') + "/operators/" + Uri.EscapeDataString(operatorName) + "/run";
            var reply = await _http.GetJson(url, ct, "POST", JsonNode.Object().Set("inputs", ins).Set("parameters", ps)).ConfigureAwait(false);
            var outputs = new Dictionary<string, Compute.OperatorValue>(StringComparer.Ordinal);
            foreach (var o in reply.Required("outputs").Members)
            {
                var schema = Schema.FromJson(o.Value.Required("schema"));
                outputs[o.Key] = Compute.OperatorValue.Of(new Compute.RowSet(schema, o.Value.Required("rows").Items.Select(row => schema.Fields.Select((f, i) => DataValues.FromJson(row.Items[i], f.Type)).ToArray()).ToList()));
            }
            var metrics = (reply["metrics"]?.Members ?? Array.Empty<KeyValuePair<string, JsonNode>>()).ToDictionary(m => m.Key, m => Infer.Untyped(m.Value));
            return new Compute.OperatorResult(outputs, metrics);
        }
    }
}
