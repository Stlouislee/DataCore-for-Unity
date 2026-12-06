using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using Microsoft.Data.Sqlite;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Connectivity;

/// <summary>A scripted HTTP transport: routes requests to handlers, records them.</summary>
public sealed class FakeNetwork : INetworkTransport
{
    public readonly ConcurrentQueue<NetworkRequest> Requests = new();
    public Func<NetworkRequest, NetworkResponse> Handler = _ => new NetworkResponse { StatusCode = 404 };
    public Task<NetworkResponse> SendAsync(NetworkRequest request, CancellationToken ct = default)
    {
        Requests.Enqueue(request);
        return Task.FromResult(Handler(request));
    }
    public static NetworkResponse Json(string json, int status = 200) => new() { StatusCode = status, Body = Encoding.UTF8.GetBytes(json) };
}

public sealed class MemoryCredentials : ICredentialStore
{
    private readonly Dictionary<string, string> _s = new();
    public bool TryGet(string key, out string secret) => _s.TryGetValue(key, out secret);
    public void Set(string key, string secret) => _s[key] = secret;
    public bool Remove(string key) => _s.Remove(key);
}

/// <summary>CHECKLIST P6 (connectors): 4-03, 6-01…08, 6-10, 6-12, 6-14, 6-18…22, 6-25…27, 7.2-09, 12.2-07, 18-12, 19-03, 19-05, 20-01, 20-08, 24-03.</summary>
public class ConnectorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-conn-" + Guid.NewGuid().ToString("N"));
    private readonly ManagedFileSystem _fs;
    private readonly FakeNetwork _net = new();
    private readonly MemoryCredentials _creds = new();
    private readonly DataContext _ctx;

    public ConnectorTests()
    {
        Directory.CreateDirectory(_dir);
        _fs = new ManagedFileSystem(_dir);
        _ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: _fs, network: _net, credentials: _creds) });
    }

    public void Dispose()
    {
        _ctx.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private void File_(string name, string text, Encoding enc = null) => File.WriteAllText(Path.Combine(_dir, name), text, enc ?? new UTF8Encoding(false));

    // ── Formats ──────────────────────────────────────────────────

    [Fact]
    public void Csv_Tsv_Json_Jsonl_GeoJson_GraphMl_And_Excel_Are_Read()
    {
        File_("a.csv", "id,name,score,when\n1,\"Smith, J\",2.5,2024-01-02T03:04:05Z\n2,\"say \"\"hi\"\"\",,2024-01-03T00:00:00Z\n");
        File_("b.tsv", "id\tok\n1\ttrue\n2\tfalse\n");
        File_("c.json", "{\"data\":[{\"id\":1,\"tags\":[\"x\"]},{\"id\":2,\"v\":1.5}]}");
        File_("d.jsonl", "{\"id\":1}\n{\"id\":2,\"s\":\"x\"}\n");
        File_("e.geojson", "{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"id\":\"r1\",\"geometry\":{\"type\":\"Point\",\"coordinates\":[1,2]},\"properties\":{\"lanes\":2}}]}");
        File_("f.graphml", "<?xml version=\"1.0\"?><graphml xmlns=\"http://graphml.graphdrawing.org/xmlns\"><key id=\"w\" for=\"edge\" attr.name=\"weight\" attr.type=\"double\"/><key id=\"n\" for=\"node\" attr.name=\"label\" attr.type=\"string\"/><graph edgedefault=\"directed\"><node id=\"a\"><data key=\"n\">A</data></node><node id=\"b\"/><edge source=\"a\" target=\"b\"><data key=\"w\">2.5</data></edge></graph></graphml>");
        WriteXlsx(Path.Combine(_dir, "g.xlsx"));
        File_("h.csv", "x;y\n1;é\n", Encoding.GetEncoding("utf-16"));

        var file = new FileConnector();
        var src = _ctx.Sources.Register("files", file, new SourceOptions { Mode = SourceMode.Reference, Dataset = "a.csv" });
        var a = _ctx.Queries.Execute(Query.From("files").Plan);
        Assert.Equal(new[] { "id", "name", "score", "when" }, a.Schema.Fields.Select(f => f.Name));
        Assert.Equal(DataType.Int64, a.Schema["id"].Type);
        Assert.Equal(DataType.Timestamp, a.Schema["when"].Type);
        Assert.Equal("Smith, J", a[0, "name"]);
        Assert.Equal("say \"hi\"", a[1, "name"]);
        Assert.Null(a[1, "score"]);

        T Read<T>(string name, Func<FormatResult, T> f, FormatOptions o = null)
        {
            using var s = File.OpenRead(Path.Combine(_dir, name));
            return f(_ctx.Formats.ForPath(name).Read(s, o ?? new FormatOptions()));
        }
        Assert.Equal(false, Read("b.tsv", r => r.Rows[1][1]));
        Assert.Equal("[\"x\"]", Read("c.json", r => r.Rows[0][1]));
        Assert.Equal(1.5, Read("c.json", r => r.Rows[1][2]));
        Assert.Equal("x", Read("d.jsonl", r => r.Rows[1][1]));
        var geo = Read("e.geojson", r => r);
        Assert.Equal("Point", geo.Rows[0][geo.Schema.IndexOf("geometry_type")]);
        Assert.Equal("EPSG:4326", geo.Schema["geometry"].Crs);
        Assert.Equal(DataType.Geometry, geo.Schema["geometry"].Type);
        var gm = Read("f.graphml", r => r);
        Assert.True(gm.IsGraph);
        Assert.Equal("A", gm.Rows[0][1]);
        Assert.Equal(2.5, gm.Edges[0][2]);
        var x = Read("g.xlsx", r => r);
        Assert.Equal(new[] { "city", "pop" }, x.Schema.Fields.Select(f => f.Name));
        Assert.Equal("Oslo", x.Rows[0][0]);
        Assert.Equal(709000L, x.Rows[0][1]);
        var enc = Read("h.csv", r => r, new FormatOptions { Encoding = "utf-16", Delimiter = ';' });
        Assert.Equal("é", enc.Rows[0][1]);
        Assert.Throws<FormatException>(() => Read("a.csv", r => r, new FormatOptions { Schema = Schema.Builder().Add("name", DataType.Int32).Build() }));
        Assert.Contains(_ctx.Extensions.For(ExtensionPoints.Format), e => e.Descriptor.Name == "xlsx");
    }

    private static void WriteXlsx(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, string xml) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(xml); }
        const string M = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        Add("xl/workbook.xml", $"<workbook xmlns=\"{M}\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Cities\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
        Add("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
        Add("xl/sharedStrings.xml", $"<sst xmlns=\"{M}\"><si><t>city</t></si><si><t>pop</t></si><si><t>Oslo</t></si></sst>");
        Add("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{M}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>1</v></c></row><row r=\"2\"><c r=\"A2\" t=\"s\"><v>2</v></c><c r=\"B2\"><v>709000</v></c></row></sheetData></worksheet>");
    }

    // ── Import modes and policies ────────────────────────────────

    [Fact]
    public void Import_Never_Overwrites_Silently_And_Exports_Round_Trip()
    {
        File_("p.csv", "id,v\n1,a\n2,b\n");
        _ctx.Sources.Register("p", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "p.csv", Key = new[] { "id" } });
        var t = _ctx.Datasets.GetTable("p");
        Assert.Equal(2, t.Count);
        
        File_("p2.csv", "id,v\n2,B\n3,c\n");
        Assert.Throws<InvalidOperationException>(() => _ctx.Sources.Register("p2", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "p2.csv", Target = "p" }));
        _ctx.Sources.Register("p3", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "p2.csv", Target = "p", IfExists = ImportConflict.Upsert });
        Assert.Equal(3, t.Count);
        Assert.Equal("B", t.Find(2L)["v"]);
        _ctx.Sources.Register("p4", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "p2.csv", Target = "p", IfExists = ImportConflict.Replace });
        Assert.Equal(2, t.Count);

        // Export through the same format providers.
        using (var s = File.Create(Path.Combine(_dir, "out.jsonl"))) _ctx.Formats["jsonl"].Write(s, t.Schema, t.Records.Select(r => r.Values.ToArray()), new FormatOptions());
        _ctx.Sources.Register("back", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "out.jsonl" });
        Assert.Equal(2, _ctx.Datasets.GetTable("back").Count);
    }

    /// <summary>A connector over an in-memory table that counts reads and honours pushdown and paging.</summary>
    private sealed class CountingConnector : DataConnectorBase, IPushdownConnector
    {
        public readonly List<object[]> Rows = Enumerable.Range(1, 10_000).Select(i => new object[] { (long)i, i % 2 == 0 ? "even" : "odd" }).ToList();
        public static readonly Schema S = Schema.Builder().Add("id", DataType.Int64).Add("kind", DataType.String).Build();
        public int Reads, RowsSent;
        public bool Down;
        public override ConnectorDescriptor Describe() => new() { Name = "counting", Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Paging | ConnectorCapabilities.Pushdown, IsRemote = true };
        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<DatasetDescriptor>)new[] { new DatasetDescriptor(new DatasetRef("big")) });
        public override Task<Schema> GetSchemaAsync(DatasetRef d, CancellationToken ct) => Task.FromResult(S);
        public bool CanFilter(ScalarExpr p) => p is BinaryExpr b && b.Left is ColumnExpr c && c.Name == "id" && b.Right is LiteralExpr;
        public override Task<DataResult> ReadAsync(ReadRequest r, CancellationToken ct)
        {
            if (Down) throw new IOException("offline");
            Reads++;
            IEnumerable<object[]> q = Rows;
            if (r.Filter is BinaryExpr b && b.Operator == BinaryOperator.Greater) q = q.Where(x => (long)x[0] > Convert.ToInt64(((LiteralExpr)b.Right).Value));
            int offset = r.PageToken == null ? 0 : int.Parse(r.PageToken);
            var page = q.Skip(offset).Take((int)Math.Min(r.Limit ?? 1000, 1000)).ToList();
            RowsSent += page.Count;
            bool more = q.Skip(offset + page.Count).Any() && (!r.Limit.HasValue || page.Count < r.Limit);
            return Task.FromResult(new DataResult(S, page, more ? (offset + page.Count).ToString() : null, filterApplied: r.Filter != null));
        }
    }

    [Fact]
    public void Reference_Reads_On_Demand_With_Pushdown_And_Paging_Out_Of_Core()
    {
        var c = new CountingConnector();
        _ctx.Sources.Register("big", c, new SourceOptions { Mode = SourceMode.Reference });
        Assert.False(_ctx.Datasets.Contains("big"));                 // not copied locally
        var r = _ctx.Queries.Execute(Query.From("big").Where("id", Greater, 9_990L).Plan);
        Assert.Equal(10, r.Count);
        Assert.Equal(10, c.RowsSent);                                // the filter ran at the source
        Assert.Contains("connector:counting", _ctx.Queries.Explain(Query.From("big").Where("id", Greater, 9_990L).Plan));
        c.RowsSent = 0;
        Assert.Equal(5, _ctx.Queries.Execute(Query.From("big").Limit(5).Plan).Count);
        Assert.Equal(5, c.RowsSent);                                 // the limit too
        c.RowsSent = 0;
        // A streaming query over all 10,000 rows pulls pages as it goes: never everything at once.
        var stream = _ctx.Queries.Stream(Query.From("big").Plan, batchSize: 100);
        int seen = 0, maxSentAhead = 0;
        foreach (var batch in stream.Batches()) { seen += batch.Count; maxSentAhead = Math.Max(maxSentAhead, c.RowsSent - seen); if (seen >= 2000) break; }
        Assert.True(c.RowsSent <= 3000, $"read {c.RowsSent} rows for 2000 consumed");
        Assert.True(maxSentAhead <= 1000);
        // Filters the connector cannot express are evaluated locally — results are the same.
        Assert.Equal(5000, _ctx.Queries.Execute(Query.From("big").Where("kind", Equal, "even").Plan).Count);
    }

    [Fact]
    public void Cached_Reference_Serves_The_Cache_When_The_Source_Is_Unreachable()
    {
        var c = new CountingConnector();
        _ctx.Sources.Register("cached", c, new SourceOptions { Mode = SourceMode.CachedReference, CacheTtl = TimeSpan.Zero });
        Assert.Equal(10_000, _ctx.Queries.Execute(Query.From("cached").Aggregate(Agg.Count("n")).Plan)[0, "n"] is long n ? n : 0);
        c.Down = true;
        Assert.Equal(10_000L, _ctx.Queries.Execute(Query.From("cached").Aggregate(Agg.Count("n")).Plan)[0, "n"]);   // offline: cache
        Assert.NotNull(_ctx.Sources["cached"].LastError);
    }

    [Fact]
    public async Task Scheduled_Refresh_Reimports_At_The_Interval()
    {
        File_("s.csv", "id,v\n1,a\n");
        var src = _ctx.Sources.Register("s", new FileConnector(), new SourceOptions { Mode = SourceMode.ScheduledRefresh, Dataset = "s.csv", Key = new[] { "id" }, RefreshInterval = TimeSpan.FromMilliseconds(50) });
        var updated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        File_("s.csv", "id,v\n1,a\n2,b\n");
        src.Updated += _ => { if (_ctx.Datasets.GetTable("s").Count == 2) updated.TrySetResult(true); };
        Assert.True(await Task.WhenAny(updated.Task, Task.Delay(5000)) == updated.Task, "no refresh");
    }

    // ── HTTP ─────────────────────────────────────────────────────

    [Fact]
    public void Http_Pages_Authenticates_Retries_And_Reads_Incrementally()
    {
        _creds.Set("api", "s3cret");
        int calls = 0;
        _net.Handler = req =>
        {
            calls++;
            if (calls == 1) return FakeNetwork.Json("{}", 503);                      // transient: retried
            Assert.Equal("Bearer s3cret", req.Headers["Authorization"]);
            var off = req.Url.Contains("offset=") ? int.Parse(req.Url.Split("offset=")[1].Split('&')[0]) : 0;
            var since = req.Url.Contains("since=") ? long.Parse(Uri.UnescapeDataString(req.Url.Split("since=")[1].Split('&')[0])) : 0;
            var items = Enumerable.Range(1, 5).Where(i => i > since).Skip(off).Take(2).Select(i => $"{{\"id\":{i},\"t\":{i}}}");
            return FakeNetwork.Json("{\"items\":[" + string.Join(",", items) + "]}");
        };
        var conn = new ConnectionOptions { CredentialKey = "api", Retry = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(1) } };
        conn["url"] = "https://api.example/v1"; conn["paging"] = "offset"; conn["page_size"] = "2"; conn["auth"] = "bearer";
        conn["since_param"] = "since"; conn["cursor_field"] = "t";
        var src = _ctx.Sources.Register("api", new HttpConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "readings", Connection = conn });
        Assert.Equal(5, _ctx.Datasets.GetTable("api").Count);                     // 3 pages, one retried
        Assert.All(_net.Requests, r => Assert.StartsWith("https://api.example/v1/readings", r.Url));
        var http = (HttpConnector)src.Connector;
        var inc = http.ReadAsync(new ReadRequest(new DatasetRef("readings")) { Since = "3" }, default).Result;
        Assert.Equal(new object[] { 4L, 5L }, inc.Rows.Select(r => r[0]));
        Assert.Equal("5", inc.Cursor);
        // The secret never reaches the catalog or the source settings.
        Assert.DoesNotContain("s3cret", string.Join("|", _ctx.Catalog.Search(new CatalogQuery()).SelectMany(e => e.Metadata.Values)));
        Assert.DoesNotContain("s3cret", string.Join("|", conn.Properties.Values));

        _net.Handler = _ => FakeNetwork.Json("{\"error\":\"forbidden\"}", 403);
        int calls = 0;
        _net.Handler = _ => { calls++; return FakeNetwork.Json("{\"error\":\"forbidden\"}", 403); };
        var ex = Assert.Throws<AroAro.DataCore.Security.AccessDeniedException>(() => _ctx.Sources.Register("denied", new HttpConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "x", Connection = conn }));
        Assert.Contains("403", ex.Message);                                        // reported as a permission error (SPEC §19-14) …
        Assert.Equal(1, calls);                                                    // … and not retried
    }

    // ── Gateway: the same query locally and remotely ─────────────

    [Fact]
    public void Gateway_Gives_The_Same_Results_As_Local_Data_And_Runs_Plans_Remotely()
    {
        using var server = DataContext.Create();
        var t = server.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Add("region", DataType.String).Add("amount", DataType.Decimal).Build());
        t.InsertMany(Enumerable.Range(1, 50).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = i, ["region"] = i % 3 == 0 ? "N" : "S", ["amount"] = i * 1.5m }));
        var gateway = new GatewayServer(server, pageSize: 7);
        var bodies = new List<string>();
        _net.Handler = req =>
        {
            var path = req.Url.Substring("https://gw".Length);
            var body = req.Body == null ? null : Encoding.UTF8.GetString(req.Body);
            if (path.StartsWith("/query")) bodies.Add(body);
            var (status, reply) = gateway.Handle(req.Method, path, body);
            return FakeNetwork.Json(reply, status);
        };
        var conn = new ConnectionOptions(); conn["url"] = "https://gw";
        _ctx.Sources.Register("orders", new GatewayConnector(), new SourceOptions { Connection = conn });
        var local = DataContext.Create();
        var lt = local.Datasets.CreateTable("orders", t.Schema);
        lt.InsertMany(t.Records.Select(r => (IDictionary<string, object>)r.ToDictionary()));

        var q = Query.From("orders").Where("amount", Greater, 20m).GroupBy("region").Aggregate(Agg.Sum("amount", "total"), Agg.Count("n")).OrderBy("region").Plan;
        var remote = _ctx.Queries.Execute(q);                                       // no remote permission: scans remotely (paged), aggregates locally
        Assert.Empty(bodies);
        Assert.Equal(local.Queries.Execute(q).ToJson().ToJson(), remote.ToJson().ToJson());
        var pushed = _ctx.Queries.Execute(q, null, new QueryOptions { AllowRemoteExecution = true });   // the whole plan runs at the gateway
        Assert.Single(bodies);
        Assert.Equal(remote.ToJson().ToJson(), pushed.ToJson().ToJson());
        Assert.Equal(2, _ctx.Sources["orders"].Connector.DiscoverAsync(default).Result.Count == 1 ? 2 : 0);
        local.Dispose();
    }

    // ── Databases through ADO.NET ────────────────────────────────

    [Fact]
    public async Task Sqlite_Through_AdoNet_With_Pushdown_Paging_And_Guarded_Writes()
    {
        var cs = $"Data Source={Path.Combine(_dir, "db.sqlite")}";
        using (var c = new SqliteConnection(cs))
        {
            c.Open();
            var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE trips (id INTEGER PRIMARY KEY, city TEXT, km REAL); " +
                string.Concat(Enumerable.Range(1, 300).Select(i => $"INSERT INTO trips VALUES ({i}, '{(i % 2 == 0 ? "Oslo" : "oslo")}', {i * 0.5});"));
            cmd.ExecuteNonQuery();
        }
        var sql = new SqlConnector(() => new SqliteConnection(cs), SqlDialect.Sqlite);
        var conn = new ConnectionOptions(); conn["page_size"] = "100";
        var src = _ctx.Sources.Register("trips", sql, new SourceOptions { Connection = conn });
        Assert.Contains(await sql.DiscoverAsync(default), d => d.Dataset.Name == "trips");
        Assert.Equal(DataType.Float64, _ctx.Queries.Validate(Query.From("trips").Plan)["km"].Type);
        Assert.Equal(300, _ctx.Queries.Execute(Query.From("trips").Plan).Count);       // 3 pages
        var oslo = _ctx.Queries.Execute(Query.From("trips").Where("city", Equal, "Oslo").Where("km", Greater, 140.0).Plan);
        Assert.Equal(10, oslo.Count);                                                // case-sensitive, like DataCore
        Assert.Contains("connector:sql:sqlite", _ctx.Queries.Explain(Query.From("trips").Where("km", Greater, 140.0).Plan));
        Assert.True(sql.CanFilter(new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("city"), new LiteralExpr("x"))));
        Assert.False(new SqlConnector(() => new SqliteConnection(cs), SqlDialect.SqlServer).CanFilter(new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("city"), new LiteralExpr("x"))));

        var rows = new List<object[]> { new object[] { 1000L, "Bergen", 1.0 } };
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("city", DataType.String).Add("km", DataType.Float64).Build();
        await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => src.WriteAsync(schema, rows));     // read-only by default
        var writable = _ctx.Sources.Register("trips_rw", sql, new SourceOptions { AllowWrite = true, Dataset = "trips" });
        using (var tx = _ctx.BeginTransaction())
            await Assert.ThrowsAsync<InvalidOperationException>(() => writable.WriteAsync(schema, rows));  // no fake global ACID
        Assert.Equal(1, (await writable.WriteAsync(schema, rows)).Written);
        Assert.Equal(ConsistencyBoundary.PerRequest, writable.Descriptor.Consistency);
        Assert.Equal(301, _ctx.Queries.Execute(Query.From("trips").Plan).Count);
    }
}
