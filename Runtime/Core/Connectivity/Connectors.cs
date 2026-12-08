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
    /// <c>root</c> may be a location on a mount (<c>shipped:/data</c>, see <see cref="DataLocation"/>); then the
    /// connector reads through the platform's <see cref="MountedFileSystem"/> and needs no file system of its own.
    /// </summary>
    public sealed class FileConnector : DataConnectorBase, Platform.IPlatformRequirements
    {
        internal FormatRegistry Formats { get; set; }

        private static readonly IReadOnlyList<string> NeedsFiles = new[] { AroAro.DataCore.Platform.PlatformRequirement.FileSystem };

        /// <summary><c>file-system</c>, unless <c>root</c> is on a content mount such as <c>shipped:</c> (readable on every platform).</summary>
        public IReadOnlyList<string> Requires => DataLocation.NeedsFileSystem(Options["root"]) ? NeedsFiles : Array.Empty<string>();

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor
        {
            Name = "file", Description = "Local files: CSV, TSV, JSON, JSONL, GeoJSON, GraphML, Excel",
            Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Write, Consistency = ConsistencyBoundary.PerRequest,
            Options = OptionList
        };

        /// <summary>The properties this connector reads (<see cref="ConnectorDescriptor.Options"/>).</summary>
        internal static readonly IReadOnlyList<ConnectorOptionDescriptor> OptionList = new[]
        {
            new ConnectorOptionDescriptor("root", "Directory the dataset paths are relative to (on the platform file system; default: its root)"),
            new ConnectorOptionDescriptor("format", "Format name when the file extension does not say it (csv, tsv, json, jsonl, geojson, graphml, xlsx, parquet …)"),
            new ConnectorOptionDescriptor("encoding", "Text encoding", defaultValue: "utf-8"),
            new ConnectorOptionDescriptor("delimiter", "Field delimiter for delimited text (\\t for tab)"),
            new ConnectorOptionDescriptor("header", "First row holds the field names", OptionTypes.Boolean, defaultValue: "true"),
            new ConnectorOptionDescriptor("sheet", "Worksheet to read (Excel)")
        };

        private IFileSystem Fs => DataLocation.RequireResolvable(DataPlatform.RequireFileSystem(Platform ?? DataPlatform.Current), Options["root"]);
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
            if (!request.Limit.HasValue && r.Batches != null) return Task.FromResult(DataResult.FromBatches(r.Schema, r.Batches)); // columnar files stay columnar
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
            IsRemote = true, Consistency = ConsistencyBoundary.PerRequest, Options = OptionList
        };

        /// <summary>Authentication properties (shared with the gateway connector, which sends its requests through this one).</summary>
        internal static readonly IReadOnlyList<ConnectorOptionDescriptor> AuthOptions = new[]
        {
            new ConnectorOptionDescriptor("auth", "Authentication; the secret comes from the credential store (Credential key)", OptionTypes.Choice, false, null, "bearer", "api-key", "basic"),
            new ConnectorOptionDescriptor("auth_header", "Header for auth=api-key", defaultValue: "X-API-Key")
        };

        /// <summary>The properties this connector reads (<see cref="ConnectorDescriptor.Options"/>).</summary>
        internal static readonly IReadOnlyList<ConnectorOptionDescriptor> OptionList = new[]
        {
            new ConnectorOptionDescriptor("url", "Base URL; a dataset's path is appended", required: true),
            new ConnectorOptionDescriptor("datasets", "Comma-separated dataset paths that Discover lists"),
            new ConnectorOptionDescriptor("paging", "How pages follow each other", OptionTypes.Choice, false, "none", "none", "link", "offset", "page", "cursor"),
            new ConnectorOptionDescriptor("page_size", "Rows per page", OptionTypes.Integer, defaultValue: "100"),
            new ConnectorOptionDescriptor("max_pages", "Stop after this many pages", OptionTypes.Integer, defaultValue: "10000"),
            new ConnectorOptionDescriptor("since_param", "Query parameter for incremental reads (the last cursor)"),
            new ConnectorOptionDescriptor("cursor_field", "Field whose largest value is the incremental cursor"),
            new ConnectorOptionDescriptor("poll_ms", "Polling interval of live subscriptions (ms)", OptionTypes.Integer, defaultValue: "5000")
        }.Concat(AuthOptions).ToArray();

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
            IsRemote = true, Options = OptionList
        };

        /// <summary>The properties this connector reads (<see cref="ConnectorDescriptor.Options"/>).</summary>
        internal static readonly IReadOnlyList<ConnectorOptionDescriptor> OptionList =
            new[] { new ConnectorOptionDescriptor("url", "Base URL of the DataCore gateway", required: true) }.Concat(HttpConnector.AuthOptions).ToArray();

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
