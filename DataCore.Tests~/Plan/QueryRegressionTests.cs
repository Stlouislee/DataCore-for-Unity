using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.LiteDb;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;
using Xunit;
using Xunit.Abstractions;

namespace DataCore.Tests.Plan;

/// <summary>Regression tests from the independent review of the P2 query engine (PR #171).</summary>
public class QueryRegressionTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private readonly ITestOutputHelper _out;
    public QueryRegressionTests(ITestOutputHelper o) { _out = o; }
    public void Dispose() => _ctx.Dispose();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private string Ids(QueryResult r, string f) => string.Join(",", r.Column(f).Select(v => v?.ToString() ?? "null"));

    [Fact]
    public void P01_Dfs_Misses_Reachable_Nodes()
    {
        var g = _ctx.Datasets.CreateGraph("g");
        foreach (var n in new[] { "A", "B", "C", "D" }) g.AddNode(n);
        g.AddEdge("A", "B", "t"); g.AddEdge("B", "C", "t"); g.AddEdge("C", "D", "t"); g.AddEdge("A", "C", "t");
        var bfs = _ctx.Queries.Execute(Query.Neighbors("g", "A", EdgeDirection.Out, null, 1, 2));
        var dfs = _ctx.Queries.Execute(Query.Neighbors("g", "A", EdgeDirection.Out, null, 1, 2, TraversalOrder.DepthFirst));
        _out.WriteLine("bfs=" + Ids(bfs, "node_id") + " dfs=" + Ids(dfs, "node_id"));
        Assert.Equal(bfs.Count, dfs.Count);
    }

    private void Table(string name, string col, params long[] vals)
    {
        var t = _ctx.Datasets.CreateTable(name, Schema.Builder().Key("k", DataType.Int64).Add(col, DataType.Int64).Build());
        long k = 0;
        foreach (var v in vals) t.Insert(R(("k", k++), (col, v)));
    }

    [Fact]
    public void P02_Sql_Intersect_Precedence()
    {
        Table("t1", "x", 1); Table("t2", "x", 2); Table("t3", "x", 2);
        var r = _ctx.Queries.ExecuteSql("SELECT x FROM t1 UNION SELECT x FROM t2 INTERSECT SELECT x FROM t3");
        _out.WriteLine(Ids(r, "x"));
        Assert.Equal(2, r.Count); // SQL standard: {1} UNION ({2} INTERSECT {2}) = {1,2}
    }

    [Fact]
    public void P03_Sql_OrderBy_Alias_Mixed_With_Input_Column()
    {
        var t = _ctx.Datasets.CreateTable("abc", Schema.Builder().Key("a", DataType.Int64).Add("b", DataType.Int64).Add("c", DataType.Int64).Build());
        t.Insert(R(("a", 1L), ("b", 3L), ("c", 0L)));
        t.Insert(R(("a", 2L), ("b", 1L), ("c", 0L)));
        t.Insert(R(("a", 3L), ("b", 2L), ("c", 0L)));
        var r = _ctx.Queries.ExecuteSql("SELECT a AS b FROM abc ORDER BY b, c");
        _out.WriteLine(Ids(r, "b"));
        Assert.Equal("1,2,3", Ids(r, "b"));
    }

    [Fact]
    public void P04_Sql_Null_Literal_Typing()
    {
        Table("n", "x", 1, 2, 3);
        var errs = new List<string>();
        foreach (var sql in new[] {
            "SELECT CASE WHEN x > 1 THEN x ELSE NULL END AS y FROM n",
            "SELECT x FROM n WHERE x NOT IN (1, NULL)",
            "SELECT COALESCE(x, NULL) AS y FROM n",
            "SELECT x FROM n WHERE x = NULL" })
        {
            try { var r = _ctx.Queries.ExecuteSql(sql); errs.Add("OK " + r.Count + " : " + sql); }
            catch (Exception e) { errs.Add(e.GetType().Name + ": " + e.Message + " : " + sql); }
        }
        foreach (var e in errs) _out.WriteLine(e);
        Assert.DoesNotContain(errs, e => !e.StartsWith("OK"));
    }

    [Fact]
    public void P05_Keyset_Paging_Decimal_Precision_And_Timestamp()
    {
        var t = _ctx.Datasets.CreateTable("kp", Schema.Builder().Key("id", DataType.Int64).Add("m", DataType.Decimal).Add("ts", DataType.Timestamp).Build());
        t.Insert(R(("id", 1L), ("m", 1.00000000000000001m), ("ts", DateTimeOffset.UnixEpoch)));
        t.Insert(R(("id", 2L), ("m", 1.00000000000000002m), ("ts", DateTimeOffset.UnixEpoch.AddDays(1))));
        var keys = new[] { new SortKey(Query.Col("m"), descending: true), new SortKey(Query.Col("id")) };
        string cursor = null; var seen = new List<object>();
        do
        {
            var page = _ctx.Queries.Execute(Query.From("kp").PageAfter(keys, 1, cursor));
            seen.AddRange(page.Column("id"));
            cursor = Query.NextCursor(page, new[] { "m", "id" }, 1);
            _out.WriteLine("cursor=" + cursor);
        } while (cursor != null && seen.Count < 5);
        _out.WriteLine("seen=" + string.Join(",", seen));
        string tsErr = null;
        try
        {
            var tk = new[] { new SortKey(Query.Col("ts")), new SortKey(Query.Col("id")) };
            var p1 = _ctx.Queries.Execute(Query.From("kp").PageAfter(tk, 1));
            var c = Query.NextCursor(p1, new[] { "ts", "id" }, 1);
            _ctx.Queries.Execute(Query.From("kp").PageAfter(tk, 1, c));
        }
        catch (Exception e) { tsErr = e.Message; }
        _out.WriteLine("ts: " + tsErr);
        Assert.Equal(2, seen.Count);
        Assert.Null(tsErr);
    }

    [Fact]
    public void P06_Arrow_Timestamp_Out_Of_Ns_Range()
    {
        var t = _ctx.Datasets.CreateTable("ar", Schema.Builder().Key("id", DataType.Int64).Add("ts", DataType.Timestamp).Build());
        t.Insert(R(("id", 1L), ("ts", new DateTimeOffset(2300, 1, 1, 0, 0, 0, TimeSpan.Zero))));
        var r = _ctx.Queries.Execute(Query.From("ar"));
        var ex = Record.Exception(() => ArrowExchange.ToRecordBatch(r));
        _out.WriteLine(ex?.GetType().Name + " " + ex?.Message);
        Assert.Null(ex);
    }

    [Fact]
    public void P06b_Arrow_Decimal_Mixed_Scale()
    {
        var t = _ctx.Datasets.CreateTable("ad", Schema.Builder().Key("id", DataType.Int64).Add("m", DataType.Decimal).Build());
        t.Insert(R(("id", 1L), ("m", 0.1234567890123456789012345678m)));
        t.Insert(R(("id", 2L), ("m", 12345678901234567890m)));
        var r = _ctx.Queries.Execute(Query.From("ad"));
        Exception ex = null; List<object[]> rows = null;
        try { rows = ArrowExchange.FromRecordBatch(ArrowExchange.ToRecordBatch(r)).Rows; } catch (Exception e) { ex = e; }
        _out.WriteLine(ex?.GetType().Name + " " + ex?.Message);
        if (rows != null) foreach (var row in rows) _out.WriteLine(row[1]?.ToString());
        Assert.Null(ex);
        Assert.Equal(12345678901234567890m, rows[1][1]);
    }

    [Fact]
    public void P07_LiteDb_Mixed_Type_Columns_Pushdown_Equivalence()
    {
        string path = Path.Combine(Path.GetTempPath(), "dc-probe-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var store = new DataCoreStore(path);
            var legacy = store.CreateTabular("mixed");
            legacy.AddRow(new Dictionary<string, object> { ["n"] = 1.0, ["s"] = "a", ["d"] = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
            legacy.AddRow(new Dictionary<string, object> { ["n"] = "abc", ["s"] = 5, ["d"] = new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc) });
            legacy.AddRow(new Dictionary<string, object> { ["n"] = 20.0, ["s"] = "5", ["d"] = null });
            var source = new LiteDbQuerySource(legacy);
            _ctx.Queries.RegisterSource(source);
            foreach (var f in source.Schema.Fields) _out.WriteLine($"{f.Name}: {f.Type}");
            var all = _ctx.Queries.Execute(Query.From("mixed"), null, new QueryOptions { AllowPushdown = false });
            foreach (var row in all.Rows) _out.WriteLine(string.Join(" | ", row.Select(v => v == null ? "null" : v + ":" + v.GetType().Name)));
            Assert.Equal(DataType.Timestamp, source.Schema["d"].Type);         // legacy DateTime columns are instants
            Assert.Null(all.Rows[1][0]);                                       // "abc" in a numeric column is missing
            var jan1 = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var preds = new (string, ScalarExpr)[]
            {
                ("n ne 5", Query.Col("n").Ne(5.0)),
                ("n is null", Query.Col("n").IsNull()),
                ("n > 10", Query.Col("n") > 10.0),
                ("s = '5'", Query.Col("s").Eq("5")),
                ("s starts 5", Query.Col("s").StartsWith("5")),
                ("d = jan 1", Query.Col("d").Eq(Query.Lit(jan1))),
                ("d > jan 1", Query.Col("d") > Query.Lit(jan1)),
                ("d is null", Query.Col("d").IsNull()),
            };
            var bad = new List<string>();
            foreach (var (name, p) in preds)
            {
                var plan = Query.From("mixed").Where(p).Plan;
                var pushed = _ctx.Queries.Execute(plan).ToJson()["rows"].ToString();
                var managed = _ctx.Queries.Execute(plan, null, new QueryOptions { AllowPushdown = false }).ToJson()["rows"].ToString();
                _out.WriteLine($"{name}: pushed={pushed} managed={managed}");
                if (pushed != managed) bad.Add(name);
            }
            Assert.Empty(bad);
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    [Fact]
    public void P08_Named_Query_With_Parameter_And_Explain_With_Parameters()
    {
        Table("np", "x", 1, 2, 3);
        var errs = new List<string>();
        try { _ctx.Queries.SaveNamed("big", Query.From("np").Where(Query.Col("x") > Query.Param("min"))); errs.Add("save ok"); }
        catch (Exception e) { errs.Add("save: " + e.Message); }
        try { _ctx.Queries.Explain(Query.From("np").Where(Query.Col("x") > Query.Param("min"))); errs.Add("explain ok"); }
        catch (Exception e) { errs.Add("explain: " + e.Message); }
        foreach (var e in errs) _out.WriteLine(e);
        Assert.Equal(new[] { "save ok", "explain ok" }, errs);
    }

    [Fact]
    public void P09_Window_Aggregate_Without_Order_Is_Cumulative()
    {
        Table("w", "x", 1, 2, 3);
        var r = _ctx.Queries.Execute(Query.From("w").Window(new WindowCall("total", "sum", new ScalarExpr[] { Query.Col("x") }, null, null)));
        _out.WriteLine(Ids(r, "total"));
        Assert.Equal("6,6,6", Ids(r, "total"));
    }

    [Fact]
    public void P10_Sql_Join_On_Derived_Table_Alias()
    {
        Table("dl", "x", 1, 2);
        Table("dr", "x", 2, 3);
        Exception ex = Record.Exception(() => _ctx.Queries.ExecuteSql("SELECT a.x FROM dl a JOIN (SELECT x FROM dr) b ON a.x = b.x"));
        _out.WriteLine(ex?.Message ?? "ok");
        Assert.Null(ex);
    }

    [Fact]
    public void P11_Dfs_Depth_Bigger_Than_Shortest()
    {
        // DFS reports C at depth 2 (via B) although it is a direct neighbour; with min_depth=2..2 BFS and DFS disagree on membership
        var g = _ctx.Datasets.CreateGraph("g2");
        foreach (var n in new[] { "A", "B", "C" }) g.AddNode(n);
        g.AddEdge("A", "B", "t"); g.AddEdge("B", "C", "t"); g.AddEdge("A", "C", "t");
        var bfs = _ctx.Queries.Execute(Query.Neighbors("g2", "A", EdgeDirection.Out, null, 1, 1));
        var dfs = _ctx.Queries.Execute(Query.Neighbors("g2", "A", EdgeDirection.Out, null, 1, 1, TraversalOrder.DepthFirst));
        _out.WriteLine("bfs=" + Ids(bfs, "node_id") + " dfs=" + Ids(dfs, "node_id"));
        var dfs2 = _ctx.Queries.Execute(Query.Neighbors("g2", "A", EdgeDirection.Out, null, 1, 3, TraversalOrder.DepthFirst));
        _out.WriteLine("dfs depths=" + Ids(dfs2, "node_id") + " / " + Ids(dfs2, "depth"));
        Assert.Equal(Ids(bfs, "node_id"), Ids(dfs, "node_id"));
    }

    [Fact]
    public void P12_Pattern_Self_Loop_Both_Direction_Duplicates()
    {
        var g = _ctx.Datasets.CreateGraph("g3");
        g.AddNode("A");
        g.AddEdge("A", "A", "t");
        var r = _ctx.Queries.Execute(Query.Match("g3", new[] { new PatternNode("x") }, new[] { new PatternEdge("x", "x", "t", "e", EdgeDirection.Both) }));
        _out.WriteLine("rows=" + r.Count);
        var n = _ctx.Queries.Execute(Query.Neighbors("g3", "A", EdgeDirection.Both, null, 0, 1));
        _out.WriteLine("neighbors=" + Ids(n, "node_id"));
        Assert.Equal(1, r.Count);
    }

    [Fact]
    public void P13_Stream_Ignores_MaxResultRows()
    {
        Table("s", "x", 1, 2, 3, 4, 5);
        // Streaming enforces the result limit like Execute does: it stops with a limit error.
        var ex = Assert.Throws<QueryLimitException>(() => _ctx.Queries.Stream(Query.From("s"), null, new QueryOptions { MaxResultRows = 2 }).Batches().SelectMany(b => b).Count());
        Assert.Equal("max_result_rows", ex.Limit);
    }

    [Fact]
    public void P14_Sql_Concat_Null()
    {
        var t = _ctx.Datasets.CreateTable("cc", Schema.Builder().Key("id", DataType.Int64).Add("a", DataType.String).Build());
        t.Insert(R(("id", 1L), ("a", null)));
        var r = _ctx.Queries.ExecuteSql("SELECT 'x' || a AS v FROM cc");
        _out.WriteLine("v=" + (r[0, "v"] ?? "null"));
        Assert.Null(r[0, "v"]);
    }

    [Fact]
    public void P15_Index_Lookup_Vs_Scan_Equivalence()
    {
        var t = _ctx.Datasets.CreateTable("ix", Schema.Builder().Key("id", DataType.Int32).Add(new Field("f", DataType.Float64).AsIndexed())
            .Add(new Field("s", DataType.String).AsIndexed()).Add(new Field("ts", DataType.Timestamp).AsIndexed()).Build());
        t.Insert(R(("id", 1), ("f", 1.0), ("s", "a"), ("ts", new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.FromHours(2)))));
        t.Insert(R(("id", 2), ("f", 2.5), ("s", "A"), ("ts", new DateTimeOffset(2024, 1, 1, 10, 0, 0, TimeSpan.Zero))));
        var preds = new ScalarExpr[]
        {
            Query.Col("id").Eq(1L), Query.Col("id").Eq(1.0), Query.Col("id").Eq(1m), Query.Col("ix.id").Eq(2),
            Query.Col("f").Eq(1L), Query.Col("f").Eq(2.5m), Query.Col("s").Eq("a"),
            Query.Col("ts").Eq(Query.Lit(new DateTimeOffset(2024, 1, 1, 10, 0, 0, TimeSpan.Zero))),
            Query.Col("id").Eq(Query.Param("p")),
        };
        var bad = new List<string>();
        foreach (var p in preds)
        {
            var plan = Query.From("ix").Where(p).Plan;
            var pv = new ParameterValues().Set("p", 2L);
            string a, b;
            try { a = _ctx.Queries.Execute(plan, pv).ToJson()["rows"].ToString(); } catch (Exception e) { a = "ERR " + e.Message; }
            // force full scan by wrapping predicate in a no-op OR
            var scanPlan = Query.From("ix").Where(p | Query.Lit(false)).Plan;
            try { b = _ctx.Queries.Execute(scanPlan, pv).ToJson()["rows"].ToString(); } catch (Exception e) { b = "ERR " + e.Message; }
            _out.WriteLine($"{p}: lookup={a} scan={b}");
            if (a != b) bad.Add(p.ToString());
        }
        Assert.Empty(bad);
    }

    [Fact]
    public void P16_Json_Roundtrip_Extra_Nodes()
    {
        Table("j1", "x", 1, 2);
        Table("j2", "x", 2, 3);
        var plans = new PlanNode[]
        {
            Query.From("j1").Join(Query.From("j2"), "x", JoinKind.Full),
            Query.From("j1").Skip(1),
            Query.From("j1").OrderBy(new SortKey(Query.Col("x"), true, false)),
            Query.From("j1").WhereInParameter("x", "ids"),
            Query.From("j1").Where(new ExistsExpr(Query.From("j2"), negated: true)),
            Query.From("j1").Window(Win.Rolling("r", "sum", "x", 2, new[] { new SortKey(Query.Col("x")) })),
            Query.From("j1").Select(new NamedExpr("y", Query.Lit(null, DataType.Int64))),
            Query.From("j1").Where(new InExpr(Query.Col("x"), new ScalarExpr[] { Query.Lit(1L), Query.Lit(null, DataType.Int64) }, true)),
        };
        var pv = new ParameterValues().Set("ids", new object[] { 1L });
        foreach (var p in plans)
        {
            var text = p.ToJsonText();
            var back = PlanNode.Parse(text);
            Assert.Equal(text, back.ToJsonText());
            Assert.Equal(_ctx.Queries.Execute(p, pv).ToJson().ToString(), _ctx.Queries.Execute(back, pv).ToJson().ToString());
        }
    }

    [Fact]
    public void Cancellation_Stops_Even_Small_Queries()
    {
        Table("small", "x", 1, 2, 3);
        var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _ctx.Queries.Execute(Query.From("small"), null, new QueryOptions { Cancellation = cts.Token }));
    }

    [Fact]
    public void Sql_Odds_And_Ends()
    {
        Table("oe", "x", 1, 2);
        Assert.Throws<QueryValidationException>(() => _ctx.Queries.ExecuteSql("SELECT * FROM oe ORDER BY 1"));
        Assert.Throws<QueryValidationException>(() => _ctx.Queries.ExecuteSql("SELECT x FROM oe WHERE x = 1.2.3"));
        var r = _ctx.Queries.ExecuteSql("SELECT first(x) AS f, last(x) AS l FROM oe");
        Assert.Equal(1L, r[0, "f"]);
        Assert.Equal(1, _ctx.Queries.ExecuteSql("SELECT x FROM oe WHERE x > :min-1", new ParameterValues().Set("min", 2L)).Count); // ":min" minus 1
        _ctx.Queries.SaveNamed("named_oe", Query.From("oe"));
        string seen = null;
        _ctx.Queries.Authorizer = new Spy(a => seen = string.Join(",", a.Datasets.OrderBy(d => d)));
        _ctx.Queries.Execute(Query.From("named_oe"));
        Assert.Contains("named_oe", seen);
        _ctx.Queries.Authorizer = null;
    }

    private sealed class Spy : IQueryAuthorizer
    {
        private readonly Action<QueryAccess> _a;
        public Spy(Action<QueryAccess> a) { _a = a; }
        public void Authorize(QueryAccess access) => _a(access);
    }

    [Fact]
    public void P17_Optimizer_Filter_Into_Join_With_Using()
    {
        Table("u1", "x", 1, 2, 3);
        Table("u2", "x", 2, 3, 4);
        var q = Query.From("u1").Join(Query.From("u2"), "x", JoinKind.Inner).Where(Query.Col("u2.k") > 0L);
        var a = _ctx.Queries.Execute(q).ToJson()["rows"].ToString();
        _out.WriteLine(_ctx.Queries.Explain(q));
        _out.WriteLine(a);
    }

    [Fact]
    public void P18_Self_Join_Same_Dataset_Filter_Pushdown()
    {
        Table("sj", "x", 1, 2, 3);
        var q = Query.From("sj").Join(Query.From("sj", "b"), Query.Col("sj.k").Eq(Query.Col("b.k"))).Where(Query.Col("sj.x") > 1L & Query.Col("b.x") < 3L);
        var a = _ctx.Queries.Execute(q).ToJson()["rows"].ToString();
        var m = _ctx.Queries.Execute(q, null, new QueryOptions { AllowPushdown = false }).ToJson()["rows"].ToString();
        _out.WriteLine(a);
        Assert.Equal(1, _ctx.Queries.Execute(q).Count);
    }
}
