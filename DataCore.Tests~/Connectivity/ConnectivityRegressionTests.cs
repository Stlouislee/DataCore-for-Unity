using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Streaming;
using DataCore.Tests.Connectivity;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>Independent-review probes for PR #175. Each asserts the CORRECT behaviour; a failure confirms a bug.</summary>
public class ConnectivityRegressionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-probe-" + Guid.NewGuid().ToString("N"));
    private readonly FakeNetwork _net = new();
    private readonly DataContext _ctx;
    private static readonly DateTimeOffset T0 = new(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    public ConnectivityRegressionTests()
    {
        Directory.CreateDirectory(_dir);
        _ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(_dir), network: _net) });
    }

    public void Dispose()
    {
        _ctx.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private DataContext GatewayServerContext(int rows)
    {
        var server = DataContext.Create();
        var t = server.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Add("amount", DataType.Float64).Build());
        t.InsertMany(Enumerable.Range(1, rows).Select(i => (IDictionary<string, object>)R(("id", i), ("amount", i * 1.0))));
        return server;
    }

    // ── Gateway ─────────────────────────────────────────────────

    [Fact]
    public void Gateway_Reference_Limit_Larger_Than_Server_Page_Returns_Limit_Rows()
    {
        using var server = GatewayServerContext(20);
        var gw = new GatewayServer(server, pageSize: 4);
        int calls = 0;
        _net.Handler = req =>
        {
            if (++calls > 50) throw new InvalidOperationException("paging loop");
            var (status, reply) = gw.Handle(req.Method, req.Url.Substring("https://gw".Length), req.Body == null ? null : Encoding.UTF8.GetString(req.Body));
            return FakeNetwork.Json(reply, status);
        };
        var conn = new ConnectionOptions { Retry = RetryPolicy.None }; conn["url"] = "https://gw";
        _ctx.Sources.Register("orders", new GatewayConnector(), new SourceOptions { Connection = conn });
        var r = _ctx.Queries.Execute(Query.From("orders").Limit(10).Plan);
        Assert.Equal(10, r.Count);
    }

    [Fact]
    public void GatewayServer_Limit_Zero_Does_Not_Return_A_Next_Page_Token()
    {
        using var server = GatewayServerContext(5);
        var (status, body) = new GatewayServer(server).Handle("POST", "/datasets/orders/read", "{\"limit\":0}");
        Assert.Equal(200, status);
        Assert.DoesNotContain("next_page_token", body);
    }

    [Fact]
    public void GatewayServer_Bad_Page_Token_Is_A_400_Not_An_Exception()
    {
        using var server = GatewayServerContext(5);
        var gw = new GatewayServer(server);
        var ex = Record.Exception(() => gw.Handle("POST", "/datasets/orders/read", "{\"page_token\":\"-5\"}"));
        Assert.Null(ex);
        var ex2 = Record.Exception(() => gw.Handle("POST", "/query", null));
        Assert.Null(ex2);
    }

    // ── HTTP ───────────────────────────────────────────────────

    [Fact]
    public async Task Http_Incremental_Cursor_Is_The_Numeric_Maximum()
    {
        _net.Handler = _ => FakeNetwork.Json("[{\"id\":1,\"t\":9},{\"id\":2,\"t\":10}]");
        var http = new HttpConnector();
        var conn = new ConnectionOptions(); conn["url"] = "https://api"; conn["cursor_field"] = "t";
        await http.ConnectAsync(conn, default);
        http.GetType().GetMethod("Attach", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(http, new object[] { _ctx.Platform });
        var r = await http.ReadAsync(new ReadRequest(new DatasetRef("x")) { Since = "8" }, default);
        Assert.Equal("10", r.Cursor);
    }

    [Fact]
    public async Task Http_Link_Paging_Stops_When_The_Server_Repeats_The_Next_Link()
    {
        int calls = 0;
        _net.Handler = _ => ++calls > 200 ? throw new InvalidOperationException("runaway") : FakeNetwork.Json("{\"rows\":[{\"a\":1}],\"next\":\"https://api/x?p=2\"}");
        var http = new HttpConnector();
        var conn = new ConnectionOptions { Retry = RetryPolicy.None }; conn["url"] = "https://api"; conn["paging"] = "link";
        await http.ConnectAsync(conn, default);
        http.GetType().GetMethod("Attach", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(http, new object[] { _ctx.Platform });
        try { await http.ReadAsync(new ReadRequest(new DatasetRef("x")), default); } catch (ConnectorException) { }
        Assert.True(calls <= 3, $"{calls} requests for a server that repeats its next link");
    }

    // ── SQL ────────────────────────────────────────────────────

    [Fact]
    public void Sql_Live_Subscription_With_Paging_Does_Not_Lose_Rows_Sharing_A_Cursor_Value()
    {
        var cs = $"Data Source={Path.Combine(_dir, "ev.sqlite")}";
        using (var c = new SqliteConnection(cs))
        {
            c.Open();
            var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE ev (id INTEGER, t INTEGER); INSERT INTO ev VALUES (0, 0);";
            cmd.ExecuteNonQuery();
        }
        var conn = new ConnectionOptions(); conn["page_size"] = "2"; conn["cursor_field"] = "t"; conn["poll_ms"] = "20";
        var src = _ctx.Sources.Register("ev", new SqlConnector(() => new SqliteConnection(cs)), new SourceOptions { Mode = SourceMode.LiveSubscription, Connection = conn });
        using (var c = new SqliteConnection(cs))
        {
            c.Open();
            var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO ev VALUES (1, 1); INSERT INTO ev VALUES (2, 2); INSERT INTO ev VALUES (3, 2);";
            cmd.ExecuteNonQuery();
        }
        SpinWait.SpinUntil(() => _ctx.Datasets.GetTable("ev").Count == 4, 3000);
        Assert.Equal(4, _ctx.Datasets.GetTable("ev").Count);
    }

    // ── Sources ────────────────────────────────────────────────

    private sealed class Switchable : DataConnectorBase
    {
        public volatile bool Down;
        private static readonly Schema S = Schema.Builder().Add("v", DataType.Int64).Build();
        public override ConnectorDescriptor Describe() => new() { Name = "switch", Capabilities = ConnectorCapabilities.Read };
        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<DatasetDescriptor>)Array.Empty<DatasetDescriptor>());
        public override Task<Schema> GetSchemaAsync(DatasetRef d, CancellationToken ct) => Down ? throw new IOException("down") : Task.FromResult(S);
        public override Task<DataResult> ReadAsync(ReadRequest r, CancellationToken ct)
            => Down ? throw new IOException("down") : Task.FromResult(new DataResult(S, new List<object[]> { new object[] { 1L }, new object[] { 2L } }));
    }

    [Fact]
    public async Task Cached_Reference_Keeps_Serving_Offline_After_A_Refresh_Request()
    {
        var c = new Switchable();
        var src = _ctx.Sources.Register("cr", c, new SourceOptions { Mode = SourceMode.CachedReference, CacheTtl = TimeSpan.Zero });
        Assert.Equal(2, _ctx.Queries.Execute(Query.From("cr").Plan).Count);
        c.Down = true;
        await src.RefreshAsync();
        Assert.Equal(2, _ctx.Queries.Execute(Query.From("cr").Plan).Count);   // offline: the cache still serves
    }

    // ── Messaging ──────────────────────────────────────────────

    [Fact]
    public void A_Message_With_A_Different_Number_Type_Does_Not_Throw_Into_The_Publisher()
    {
        var broker = new InMemoryBroker();
        _ctx.Transports.Register(broker);
        var conn = new ConnectionOptions(); conn["endpoint"] = "memory://x";
        var src = _ctx.Sources.Register("m", new MessageConnector(_ctx.Transports), new SourceOptions { Mode = SourceMode.LiveSubscription, Dataset = "t", Connection = conn });
        Assert.True(SpinWait.SpinUntil(() => src.Status.State == ConnectionState.Connected, 3000));
        broker.Publish("t", "{\"v\":1}");
        var ex = Record.Exception(() => broker.Publish("t", "{\"v\":1.5}"));
        Assert.Null(ex);
    }

    // ── Streams ────────────────────────────────────────────────

    private static Schema Keyed => Schema.Builder().Add("id", DataType.String).Add("v", DataType.Float64).Add("time", DataType.Timestamp).Build();

    [Fact]
    public void Keyed_Stream_Keeps_The_Latest_Event_Time_State_When_An_Older_Event_Arrives_Late()
    {
        var s = _ctx.Streams.Create("k", Keyed, new StreamOptions { KeyField = "id", EventTimeField = "time", AllowedLateness = TimeSpan.FromMinutes(5), ComputeInterval = TimeSpan.FromHours(1) });
        s.TryAppend(R(("id", "a"), ("v", 2.0), ("time", T0.AddMinutes(2))));
        s.TryAppend(R(("id", "a"), ("v", 1.0), ("time", T0.AddMinutes(1))));   // older, within lateness
        s.Process();
        Assert.Equal(2.0, s.Table.Records.Single()["v"]);
    }

    [Fact]
    public void One_Bad_Event_Does_Not_Lose_The_Valid_Events_Of_Its_Batch()
    {
        var s = _ctx.Streams.Create("b", Keyed, new StreamOptions { EventTimeField = "time", ComputeInterval = TimeSpan.FromHours(1) });
        s.TryAppend(R(("id", "a"), ("v", 1.0), ("time", T0)));
        s.TryAppend(R(("id", "b"), ("v", "not a number"), ("time", T0)));
        try { s.Process(); } catch (Exception) { }
        Assert.Equal(1, s.Table.Count + s.Stats.Pending);
    }

    [Fact]
    public void An_Event_Time_Given_As_Text_Is_Not_Replaced_By_Now()
    {
        var s = _ctx.Streams.Create("txt", Keyed, new StreamOptions { EventTimeField = "time", ComputeInterval = TimeSpan.FromHours(1) });
        s.TryAppend(R(("id", "a"), ("v", 1.0), ("time", "2024-06-01T12:00:00Z")));
        s.Process();
        Assert.Equal(T0, s.Table.Records.Single()["time"]);
    }

    // ── Resample ───────────────────────────────────────────────

    [Fact]
    public void Resample_Linear_Fill_With_Leading_Gaps_Does_Not_Throw()
    {
        var t = _ctx.Datasets.CreateTable("ts", Schema.Builder().Add("time", DataType.Timestamp).Add("x", DataType.Float64).Add("y", DataType.Float64).Build());
        t.Insert(R(("time", T0), ("x", 1.0), ("y", null)));
        t.Insert(R(("time", T0.AddSeconds(10)), ("x", 1.0), ("y", null)));
        t.Insert(R(("time", T0.AddSeconds(20)), ("x", 1.0), ("y", 3.0)));
        var res = _ctx.Jobs.RunAndWait("resample", new Dictionary<string, OperatorInput> { ["input"] = Query.From("ts") },
            new Dictionary<string, object> { ["time"] = "time", ["interval_seconds"] = 10.0, ["fields"] = new[] { "x", "y" }, ["fill"] = "linear" }).Table("output");
        Assert.Equal(3, res.Count);
    }

    // ── Incremental views ──────────────────────────────────────

    [Fact]
    public void Incremental_Group_Result_Has_The_Same_Row_Order_As_A_Full_Run()
    {
        var t = _ctx.Datasets.CreateTable("e", Schema.Builder().Add("k", DataType.String).Add("n", DataType.Int64).Build());
        t.Insert(R(("k", "m"), ("n", 1L)));
        var plan = Query.From("e").GroupBy("k").Aggregate(Agg.Sum("n", "total")).Plan;
        var view = _ctx.Views.Define("g", plan);
        using var sub = view.Subscribe(_ => { });
        Assert.True(SpinWait.SpinUntil(() => view.State == AroAro.DataCore.Reactive.ViewState.Ready, 5000));
        t.Insert(R(("k", "a"), ("n", 2L)));
        Assert.True(SpinWait.SpinUntil(() => view.Computation.IncrementalCount == 1, 5000));
        string Rows(QueryResult r) => string.Join(";", r.Rows.Select(x => string.Join(",", x.Select(DataValues.ToCanonicalString))));
        Assert.Equal(Rows(_ctx.Queries.Execute(plan)), Rows(view.Result));
    }

    // ── xlsx ───────────────────────────────────────────────────

    [Fact]
    public void Xlsx_Cells_Without_A_Reference_Are_Read_In_Order()
    {
        var path = Path.Combine(_dir, "noref.xlsx");
        using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
        {
            void Put(string name, string xml) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(xml); }
            const string M = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            Put("xl/workbook.xml", $"<workbook xmlns=\"{M}\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"S\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Put("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Put("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{M}\"><sheetData><row><c t=\"inlineStr\"><is><t>a</t></is></c><c t=\"inlineStr\"><is><t>b</t></is></c></row><row><c><v>1</v></c><c><v>2</v></c></row></sheetData></worksheet>");
        }
        using var s = File.OpenRead(path);
        var r = _ctx.Formats["xlsx"].Read(s, new FormatOptions());
        Assert.Equal(new[] { "a", "b" }, r.Schema.Fields.Select(f => f.Name));
    }

    private GatewayServer RemoteOrders(DataContext server)
    {
        var t = server.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Add("region", DataType.String).Add("amount", DataType.Float64).Build());
        t.InsertMany(Enumerable.Range(1, 30).Select(i => (IDictionary<string, object>)R(("id", i), ("region", i % 3 == 0 ? "N" : "S"), ("amount", i * 1.0))));
        var gw = new GatewayServer(server);
        _net.Handler = req =>
        {
            var (status, reply) = gw.Handle(req.Method, req.Url.Substring("https://gw".Length), req.Body == null ? null : Encoding.UTF8.GetString(req.Body));
            return FakeNetwork.Json(reply, status);
        };
        var conn = new ConnectionOptions { Retry = RetryPolicy.None }; conn["url"] = "https://gw";
        _ctx.Sources.Register("orders", new GatewayConnector(), new SourceOptions { Connection = conn });
        return gw;
    }

    [Fact]
    public void Remote_Execution_Keeps_List_Parameters_Local()
    {
        using var server = DataContext.Create();
        RemoteOrders(server);
        _ctx.Parameters.Create("regions", new[] { "N" }, DataType.ListOf(DataType.String));
        var plan = Query.From("orders").Where(new InExpr(new ColumnExpr("region"), "regions")).Aggregate(Agg.Count("n")).Plan;
        var local = _ctx.Queries.Execute(plan);
        var remote = _ctx.Queries.Execute(plan, null, new QueryOptions { AllowRemoteExecution = true });
        Assert.Equal(local[0, "n"], remote[0, "n"]);
    }

    [Fact]
    public void Remote_Execution_Keeps_Subqueries_Over_Local_Data_Local()
    {
        using var server = DataContext.Create();
        RemoteOrders(server);
        var vip = _ctx.Datasets.CreateTable("vip", Schema.Builder().Add("id", DataType.Int32).Build());
        vip.Insert(R(("id", 3))); vip.Insert(R(("id", 6)));
        var plan = Query.From("orders").Where(new InSubqueryExpr(new ColumnExpr("id"), Query.From("vip").Plan)).Aggregate(Agg.Count("n")).Plan;
        var local = _ctx.Queries.Execute(plan);
        Assert.Equal(2L, local[0, "n"]);
        var remote = _ctx.Queries.Execute(plan, null, new QueryOptions { AllowRemoteExecution = true });
        Assert.Equal(2L, remote[0, "n"]);
    }
}
