using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.LiteDb;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using Xunit;

namespace DataCore.Tests.Plan;

/// <summary>CHECKLIST P2: query IR, front ends, planner, execution, pushdown, safety.</summary>
public class QueryTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();

    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    public QueryTests()
    {
        var orders = _ctx.Datasets.CreateTable("orders", Schema.Builder()
            .Key("id", DataType.Int32)
            .Add(new Field("region", DataType.String).AsIndexed())
            .Add("category", DataType.String)
            .Add("revenue", DataType.Decimal)
            .Add("customer", DataType.Int32)
            .Build());
        orders.InsertMany(new[]
        {
            R(("id", 1), ("region", "Auckland"), ("category", "Retail"), ("revenue", 100.50m), ("customer", 1)),
            R(("id", 2), ("region", "Auckland"), ("category", "Retail"), ("revenue", 200.25m), ("customer", 2)),
            R(("id", 3), ("region", "Auckland"), ("category", "Services"), ("revenue", 50m), ("customer", 1)),
            R(("id", 4), ("region", "Christchurch"), ("category", "Retail"), ("revenue", 990m), ("customer", 3)),
            R(("id", 5), ("region", "Christchurch"), ("category", "Services"), ("revenue", 570m), ("customer", null)),
            R(("id", 6), ("region", null), ("category", "Technology"), ("revenue", 250m), ("customer", 9)),
        }.Cast<IDictionary<string, object>>());
        var customers = _ctx.Datasets.CreateTable("customers", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Build());
        customers.InsertMany(new[] { R(("id", 1), ("name", "Ana")), R(("id", 2), ("name", "Ben")), R(("id", 3), ("name", "Cy")), R(("id", 4), ("name", "Di")) }.Cast<IDictionary<string, object>>());

        var g = _ctx.Datasets.CreateGraph("plant", edgeProperties: Schema.Builder().Add("weight", DataType.Float64).Build());
        foreach (var n in new[] { "A", "B", "C", "D", "E" }) g.AddNode(n);
        g.AddEdge("A", "B", "feeds", R(("weight", 1.0)));
        g.AddEdge("B", "C", "feeds", R(("weight", 1.0)));
        g.AddEdge("A", "C", "feeds", R(("weight", 5.0)));
        g.AddEdge("C", "D", "monitors", R(("weight", 1.0)));
    }

    public void Dispose() => _ctx.Dispose();

    private QueryResult Run(PlanNode plan, ParameterValues p = null) => _ctx.Queries.Execute(plan, p);

    // ── Portable IR (7.2-01, 7.2-02, 7.2-22, 24-04) ──────────────

    [Fact]
    public void The_Spec_Json_Plan_Runs_As_Written()
    {
        var plan = PlanNode.Parse(@"{
          ""operator"": ""aggregate"",
          ""input"": {
            ""operator"": ""filter"",
            ""input"": { ""operator"": ""scan"", ""dataset"": ""orders"" },
            ""predicate"": { ""field"": ""region"", ""op"": ""eq"", ""parameter"": ""selected-region"" }
          },
          ""groupBy"": [""category""],
          ""aggregations"": [ { ""function"": ""sum"", ""field"": ""revenue"", ""as"": ""total_revenue"" } ]
        }");
        Assert.Equal(new[] { "selected-region" }, plan.Parameters());
        Assert.Equal(new[] { "orders" }, plan.Datasets());
        var r = Run(plan, new ParameterValues().Set("selected-region", "Auckland"));
        Assert.Equal(new[] { "category", "total_revenue" }, r.Schema.Fields.Select(f => f.Name));
        var totals = r.ToDictionaries().ToDictionary(d => (string)d["category"], d => (decimal)d["total_revenue"]);
        Assert.Equal(300.75m, totals["Retail"]); // exact decimal
        Assert.Equal(50m, totals["Services"]);
    }

    [Fact]
    public void Every_Plan_Kind_Round_Trips_Through_Json()
    {
        var plans = new PlanNode[]
        {
            Query.From("orders", "o").Where(Query.Col("revenue") > 100m & Query.Col("region").IsNotNull()).Select("id", "region").OrderByDescending("id").Page(2, 2),
            Query.From("orders").GroupBy("region").Aggregate(Agg.Sum("revenue"), Agg.CountDistinct("customer")),
            Query.From("orders", "o").Join(Query.From("customers", "c"), Query.Col("o.customer").Eq(Query.Col("c.id")), JoinKind.Left),
            Query.From("orders").Select("region").Union(Query.From("customers").Select(new NamedExpr("region", Query.Col("name"))), all: true),
            Query.From("orders").Window(Win.Rank("r", new[] { new SortKey(Query.Col("revenue"), true) }, new[] { "region" })),
            Query.From("orders").Pivot(new[] { "region" }, "category", new object[] { "Retail", "Services" }, Agg.Sum("revenue")),
            Query.From("orders").Unpivot(new[] { "region", "category" }),
            Query.Neighbors("plant", "A", EdgeDirection.Out, "feeds", 1, 3),
            Query.ShortestPath("plant", "A", "D", weightField: "weight"),
            Query.Match("plant", new[] { new PatternNode("a"), new PatternNode("b", Query.Col("id").Eq("C")) }, new[] { new PatternEdge("a", "b", "feeds") }),
            Query.From("orders").WhereIn("customer", Query.From("customers").Where("name", CompareOp.StartsWith, "A").Select("id")),
            Query.From("orders").Where(new ExistsExpr(Query.From("customers").Where("id", CompareOp.Equal, 4))).Where(new CaseExpr(new[] { ((ScalarExpr)Query.Col("id").Eq(1), (ScalarExpr)true) }, false)),
            Query.From("orders").Select(new NamedExpr("x", Query.Col("revenue").CastTo(DataType.String))).Distinct(),
        };
        foreach (var p in plans)
        {
            var text = p.ToJsonText();
            var back = PlanNode.Parse(text);
            Assert.Equal(text, back.ToJsonText());
            Assert.Equal(Run(p).ToJson().ToString(), Run(back).ToJson().ToString());
        }
    }

    [Fact]
    public void Plans_Can_Be_Inspected_And_Rewritten_Programmatically()
    {
        var plan = Query.From("orders").Where("region", CompareOp.Equal, Query.Param("r")).Select("id").Plan;
        var filter = plan.Descendants().OfType<FilterNode>().Single();
        Assert.Equal(new[] { "region" }, filter.Predicate.ReferencedColumns());
        var rewritten = new ProjectNode(new FilterNode(filter.Input, Query.Col("region").Eq("Christchurch")), ((ProjectNode)plan).Fields);
        Assert.Empty(rewritten.Parameters());
        Assert.Equal(2, Run(rewritten).Count);
    }

    // ── Front ends agree (7.2-03, 7.2-04) ───────────────────────

    [Fact]
    public void Fluent_And_Sql_Produce_The_Same_Results()
    {
        var pairs = new (PlanNode Fluent, string Sql)[]
        {
            (Query.From("orders").Where("region", CompareOp.Equal, "Auckland").Select("id", "revenue").OrderBy("id"),
             "SELECT id, revenue FROM orders WHERE region = 'Auckland' ORDER BY id"),
            (Query.From("orders").GroupBy("region").Aggregate(Agg.Sum("revenue", "total"), Agg.Count("n")).Where(Query.Col("n") > 1L).OrderBy("region"),
             "SELECT region, SUM(revenue) AS total, COUNT(*) AS n FROM orders GROUP BY region HAVING COUNT(*) > 1 ORDER BY region"),
            (Query.From("orders", "o").Join(Query.From("customers", "c"), Query.Col("o.customer").Eq(Query.Col("c.id"))).Select(new NamedExpr("id", Query.Col("o.id")), "name").OrderBy("id"),
             "SELECT o.id AS id, name FROM orders o JOIN customers c ON o.customer = c.id ORDER BY id"),
            (Query.From("orders").WhereIn("customer", Query.From("customers").Where("name", CompareOp.Like, "A%").Select("id")).Select("id"),
             "SELECT id FROM orders WHERE customer IN (SELECT id FROM customers WHERE name LIKE 'A%')"),
            (Query.From("orders").Select("category").Distinct().OrderBy("category"),
             "SELECT DISTINCT category FROM orders ORDER BY category"),
        };
        foreach (var (fluent, sql) in pairs)
        {
            var a = Run(fluent).ToJson();
            var b = _ctx.Queries.ExecuteSql(sql).ToJson();
            Assert.Equal(a["rows"].ToString(), b["rows"].ToString());
        }
    }

    [Fact]
    public void Sql_Supports_Case_Cast_Between_Parameters_And_Set_Operations()
    {
        var r = _ctx.Queries.ExecuteSql(@"
            SELECT id, CASE WHEN revenue > 500 THEN 'big' ELSE 'small' END AS size, CAST(revenue AS string) AS text
            FROM orders WHERE revenue BETWEEN :lo AND :hi AND category IS NOT NULL
            UNION ALL
            SELECT id, 'none', 'x' FROM orders WHERE region IS NULL
            ORDER BY id LIMIT 10", new ParameterValues().Set("lo", 100m).Set("hi", 600m));
        Assert.Equal(new object[] { 1, 2, 5, 6, 6 }, r.Column("id"));
        Assert.Equal("big", r[2, "size"]);
        Assert.Equal("100.50", r[0, "text"]);
    }

    // ── Relational operators (7.1-01 … 7.1-11, 7.1-19) ───────────

    [Fact]
    public void Paging_By_Offset_And_By_Keyset()
    {
        var page2 = Run(Query.From("orders").OrderBy("id").Page(2, 2));
        Assert.Equal(new object[] { 3, 4 }, page2.Column("id"));

        var keys = new[] { new SortKey(Query.Col("revenue"), descending: true), new SortKey(Query.Col("id")) };
        string cursor = null;
        var seen = new List<object>();
        do
        {
            var page = Run(Query.From("orders").PageAfter(keys, 4, cursor));
            seen.AddRange(page.Column("id"));
            cursor = Query.NextCursor(page, new[] { "revenue", "id" }, 4);
        } while (cursor != null);
        Assert.Equal(new object[] { 4, 5, 6, 2, 1, 3 }, seen);
    }

    [Fact]
    public void Set_Operations()
    {
        var a = Query.Values(Schema.Builder().Add("x", DataType.Int64).Build(), new object[] { 1L }, new object[] { 2L }, new object[] { 2L }, new object[] { 3L });
        var b = Query.Values(Schema.Builder().Add("x", DataType.Int64).Build(), new object[] { 2L }, new object[] { 4L });
        Assert.Equal(new object[] { 1L, 2L, 3L, 4L }, Run(a.Union(b)).Column("x"));
        Assert.Equal(6, Run(a.Union(b, all: true)).Count);
        Assert.Equal(new object[] { 2L }, Run(a.Intersect(b)).Column("x"));
        Assert.Equal(new object[] { 1L, 3L }, Run(a.Except(b)).Column("x"));
        Assert.Equal(new object[] { 1L, 2L, 3L }, Run(a.Except(b, all: true)).Column("x"));
    }

    [Fact]
    public void All_Join_Kinds_Handle_Missing_Keys()
    {
        var o = Query.From("orders", "o");
        var c = Query.From("customers", "c");
        var on = Query.Col("o.customer").Eq(Query.Col("c.id"));
        Assert.Equal(4, Run(o.Join(c, on)).Count);
        Assert.Equal(6, Run(o.Join(c, on, JoinKind.Left)).Count);
        Assert.Equal(5, Run(o.Join(c, on, JoinKind.Right)).Count);  // Di has no orders
        Assert.Equal(7, Run(o.Join(c, on, JoinKind.Full)).Count);
        Assert.Equal(4, Run(o.Join(c, on, JoinKind.Semi)).Count);
        Assert.Equal(2, Run(o.Join(c, on, JoinKind.Anti)).Count);   // null customer and customer 9
        var r = Run(o.Join(c, on, JoinKind.Left));
        Assert.Contains("o.id", r.Schema.Fields.Select(f => f.Name)); // clashing names are qualified
        Assert.Contains("c.id", r.Schema.Fields.Select(f => f.Name));
        var joined = Run(Query.From("orders").Join("customers", "id", JoinKind.Inner));
        Assert.Equal(4, joined.Count); // USING joins on equal 'id'
    }

    [Fact]
    public void Aggregates_Are_Exact_And_Custom_Aggregates_Can_Be_Added()
    {
        _ctx.Queries.Functions.Register(new ProductAggregate());
        var r = Run(Query.From("orders").Aggregate(
            Agg.Sum("revenue"), Agg.Mean("revenue"), Agg.Min("revenue"), Agg.Max("revenue"), Agg.Variance("revenue"), Agg.Median("revenue"),
            Agg.Count(), Agg.Count("customer", "with_customer"), Agg.CountDistinct("region"), Agg.Of("product", "id", "prod")));
        Assert.Equal(2160.75m, r[0, "sum_revenue"]);
        Assert.Equal(360.125m, r[0, "mean_revenue"]);
        Assert.Equal(6L, r[0, "count"]);
        Assert.Equal(5L, r[0, "with_customer"]);
        Assert.Equal(2L, r[0, "count_distinct_region"]);
        Assert.Equal(720L, r[0, "prod"]);
        var empty = Run(Query.From("orders").Where(Query.Col("id") > 100).Aggregate(Agg.Count(), Agg.Sum("revenue")));
        Assert.Equal(1, empty.Count);
        Assert.Equal(0L, empty[0, "count"]);
        Assert.Null(empty[0, "sum_revenue"]);
    }

    private sealed class ProductAggregate : IAggregateFunction
    {
        public string Name => "product";
        public bool TryResolve(DataType t, out DataType result, out string error) { result = DataType.Int64; error = t != null && t.IsInteger ? null : "integers only"; return error == null; }
        public IAccumulator CreateAccumulator(DataType t) => new Acc();
        private sealed class Acc : IAccumulator { long _p = 1; public void Add(object v) { if (v != null) _p *= Convert.ToInt64(v); } public object Result() => _p; }
    }

    [Fact]
    public void Integer_Overflow_Is_An_Error_Not_A_Wrap()
    {
        var ex = Assert.Throws<QueryExecutionException>(() => Run(Query.Values(Schema.Builder().Add("x", DataType.Int64).Build(), new object[] { long.MaxValue })
            .Select(new NamedExpr("y", Query.Col("x") + 1L))));
        Assert.Equal("execution_error", ex.Code);
    }

    [Fact]
    public void Pivot_Unpivot_Computed_Columns_And_Casts()
    {
        var p = Run(Query.From("orders").Where(Query.Col("region").IsNotNull()).Pivot(new[] { "region" }, "category", new object[] { "Retail", "Services" }, Agg.Sum("revenue")).OrderBy("region"));
        Assert.Equal(new[] { "region", "Retail", "Services" }, p.Schema.Fields.Select(f => f.Name));
        Assert.Equal(300.75m, p[0, "Retail"]);
        Assert.Equal(570m, p[1, "Services"]);

        var u = Run(Query.From("customers").Where("id", CompareOp.Equal, 1).Unpivot(new[] { "name" }));
        Assert.Equal("name", u[0, "name"]);
        Assert.Equal("Ana", u[0, "value"]);

        var c = Run(Query.From("orders").Where("id", CompareOp.Equal, 1)
            .Select(new NamedExpr("with_tax", Query.Col("revenue") * 1.15m), new NamedExpr("as_text", Query.Col("id").CastTo(DataType.String)), new NamedExpr("upper", ScalarExpr.Call("upper", Query.Col("region")))));
        Assert.Equal(115.575m, c[0, "with_tax"]);
        Assert.Equal("1", c[0, "as_text"]);
        Assert.Equal("AUCKLAND", c[0, "upper"]);
    }

    [Fact]
    public void Window_Functions()
    {
        var byRevenue = new[] { new SortKey(Query.Col("revenue"), descending: true) };
        var byId = new[] { new SortKey(Query.Col("id")) };
        var r = Run(Query.From("orders").Where(Query.Col("region").IsNotNull()).Window(
            Win.Rank("rank", byRevenue, new[] { "region" }),
            Win.RowNumber("rn", null, byId),
            Win.Lag("prev", "revenue", byId),
            Win.Lead("next", "revenue", byId),
            Win.Cumulative("running", "sum", "revenue", byId, new[] { "region" }),
            Win.Rolling("avg2", "mean", "revenue", 1, byId)).OrderBy("id"));
        Assert.Equal(new object[] { 2L, 1L, 3L, 1L, 2L }, r.Column("rank"));
        Assert.Equal(new object[] { 1L, 2L, 3L, 4L, 5L }, r.Column("rn"));
        Assert.Equal(new object[] { null, 100.50m, 200.25m, 50m, 990m }, r.Column("prev"));
        Assert.Equal(new object[] { 200.25m, 50m, 990m, 570m, null }, r.Column("next"));
        Assert.Equal(new object[] { 100.50m, 300.75m, 350.75m, 990m, 1560m }, r.Column("running"));
        Assert.Equal(150.375m, r[1, "avg2"]);
    }

    // ── Graph queries (7.1-12, 7.1-13) ───────────────────────────

    [Fact]
    public void Graph_Traversal_Paths_Subgraphs_And_Patterns()
    {
        var bfs = Run(Query.Neighbors("plant", "A", EdgeDirection.Out, null, 1, 3));
        Assert.Equal(new object[] { "B", "C", "D" }, bfs.Column("node_id"));
        Assert.Equal(new object[] { 1L, 1L, 2L }, bfs.Column("depth"));
        var dfs = Run(Query.Neighbors("plant", "A", EdgeDirection.Out, null, 1, 3, TraversalOrder.DepthFirst));
        Assert.Equal(new object[] { "B", "C", "D" }, dfs.Column("node_id"));
        Assert.Equal(new object[] { 1L, 1L, 2L }, dfs.Column("depth")); // depth is the shortest distance, as in BFS
        Assert.Equal(new object[] { "B", "C" }, Run(Query.Neighbors("plant", "A", EdgeDirection.Out, "feeds", 1, 5)).Column("node_id").Take(2));
        var fromList = Run(Query.Neighbors("plant", Query.Param("starts"), EdgeDirection.In, null, 0, 1), new ParameterValues().Set("starts", new[] { "C", "D" }));
        Assert.Contains("A", fromList.Column("node_id"));

        var hops = Run(Query.ShortestPath("plant", "A", "D"));
        Assert.Equal(new object[] { "A", "C", "D" }, hops.Column("node_id"));
        var cheapest = Run(Query.ShortestPath("plant", "A", "D", weightField: "weight"));
        Assert.Equal(new object[] { "A", "B", "C", "D" }, cheapest.Column("node_id"));
        Assert.Equal(3.0, cheapest[3, "cost"]);
        Assert.Equal(0, Run(Query.ShortestPath("plant", "D", "A")).Count);

        // Subgraph: edges whose both ends are in a node set.
        var sub = Run(Query.Edges("plant").Where(Query.Col("from").In("A", "B", "C") & Query.Col("to").In("A", "B", "C")));
        Assert.Equal(3, sub.Count);

        var pattern = Run(Query.Match("plant",
            new[] { new PatternNode("x"), new PatternNode("y"), new PatternNode("z") },
            new[] { new PatternEdge("x", "y", "feeds"), new PatternEdge("y", "z", "feeds"), new PatternEdge("x", "z", "feeds") }));
        Assert.Equal(1, pattern.Count);
        Assert.Equal("A", pattern[0, "x.id"]);
        Assert.Equal("C", pattern[0, "z.id"]);
    }

    // ── Validation and errors (7.2-06, 7.2-10, 7.2-17, 17.2-05) ──

    [Fact]
    public void Invalid_Plans_Fail_Validation_With_A_Clear_Error()
    {
        void Invalid(PlanNode p, string expected, ParameterValues pv = null)
        {
            var ex = Assert.Throws<QueryValidationException>(() => _ctx.Queries.Validate(p, pv ?? new ParameterValues()));
            Assert.Contains(expected, ex.Message);
            Assert.Equal("validation_error", ex.Code);
        }
        Invalid(Query.From("nope"), "Unknown dataset");
        Invalid(Query.From("orders").Where("regoin", CompareOp.Equal, "x"), "Unknown field 'regoin'");
        Invalid(Query.From("orders").Where("region", CompareOp.Equal, 5), "Cannot compare string");
        Invalid(Query.From("orders").Select(new NamedExpr("x", ScalarExpr.Call("nosuch", Query.Col("id")))), "Unknown function");
        Invalid(Query.From("orders").Where(Query.Col("id")), "must be boolean");
        Assert.Throws<QueryValidationException>(() => _ctx.Queries.Execute(Query.From("orders").Where("region", CompareOp.Equal, Query.Param("r"))));
        Assert.Equal(new[] { "category", "n" }, _ctx.Queries.Validate(Query.From("orders").GroupBy("category").Aggregate(Agg.Count("n")).Plan).Fields.Select(f => f.Name));
        var notSupported = Assert.Throws<CapabilityNotSupportedException>(() => _ctx.Queries.Execute(Query.From("orders").Apply("unregistered")));
        Assert.Equal("capability_not_supported", notSupported.Code);
    }

    // ── Planning, optimization, explain (7.2-13, 7.2-18, 5.3-16) ─

    [Fact]
    public void Explain_Shows_Key_And_Index_Lookups_And_Rewrites()
    {
        var byKey = _ctx.Queries.Explain(Query.From("orders").Where("id", CompareOp.Equal, 4));
        Assert.Contains("key lookup id = 4", byKey);
        var byIndex = _ctx.Queries.Execute(Query.From("orders").Where("region", CompareOp.Equal, "Auckland").Where(Query.Col("revenue") > 60m));
        Assert.Contains("index lookup region = Auckland", byIndex.Explain());
        Assert.Equal(3, byIndex.ScannedRows);   // only the indexed rows were read
        Assert.Equal(2, byIndex.Count);
        var sorted = _ctx.Queries.Explain(Query.From("orders").OrderBy("id").Where(Query.Col("revenue") > 100m));
        Assert.True(sorted.IndexOf("sort", StringComparison.Ordinal) < sorted.IndexOf("filter", StringComparison.Ordinal)); // filter moved below sort
    }

    // ── Pushdown conformance (7.2-08, 7.2-14, 18-07) ─────────────

    [Fact]
    public void LiteDb_Pushdown_Returns_Exactly_What_The_Managed_Engine_Returns()
    {
        string path = Path.Combine(Path.GetTempPath(), "dc-push-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var store = new DataCoreStore(path);
            var legacy = store.CreateTabular("sales");
            var rnd = new Random(7);
            var regions = new[] { "North", "south", "South", "East", null };
            for (int i = 0; i < 300; i++)
                legacy.AddRow(new Dictionary<string, object> { ["n"] = i % 17 == 0 ? double.NaN : rnd.Next(0, 100) / 4.0, ["region"] = regions[i % 5] ?? (object)null });
            var source = new LiteDbQuerySource(legacy);
            _ctx.Queries.RegisterSource(source);

            var predicates = new ScalarExpr[]
            {
                Query.Col("n") > 10.0,
                Query.Col("n") <= 3,
                Query.Col("region").Eq("South"),
                Query.Col("region").Ne("South"),
                Query.Col("region").StartsWith("So"),
                Query.Col("region").IsNull(),
                Query.Col("n").IsNotNull() & Query.Col("region").In("North", "East"),
                (Query.Col("n") >= 20.0) | Query.Col("region").EndsWith("th"),
                Query.Col("region").Contains("out") & (Query.Col("n") < 5.5),
                !(Query.Col("n") > 10.0),     // declined by the source, run in the managed engine
            };
            foreach (var p in predicates)
            {
                var plan = Query.From("sales").Where(p).Plan;
                var pushed = _ctx.Queries.Execute(plan);
                var managed = _ctx.Queries.Execute(plan, null, new QueryOptions { AllowPushdown = false });
                Assert.Equal(managed.ToJson().ToString(), pushed.ToJson().ToString());
            }
            Assert.True(source.EngineRuns > 0, "nothing ran inside LiteDB");
            Assert.Contains("[litedb]", _ctx.Queries.Explain(Query.From("sales").Where(Query.Col("n") > 10.0).Limit(5)));
            Assert.Equal(5, _ctx.Queries.Execute(Query.From("sales").Where(Query.Col("n") > 10.0).Limit(5)).Count);
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    // ── Limits, cancellation, safety (7.2-15, 7.2-16, 19-10, 18-10) ─

    [Fact]
    public void Limits_Timeouts_And_Cancellation_Stop_Queries()
    {
        var big = Query.Values(Schema.Builder().Add("i", DataType.Int64).Build(), Enumerable.Range(0, 5000).Select(i => new object[] { (long)i }).ToArray());
        var rows = Assert.Throws<QueryLimitException>(() => _ctx.Queries.Execute(big, null, new QueryOptions { MaxResultRows = 100 }));
        Assert.Equal("max_result_rows", rows.Limit);
        Assert.Equal("limit_exceeded", rows.Code);
        var scan = Assert.Throws<QueryLimitException>(() => _ctx.Queries.Execute(Query.From("orders"), null, new QueryOptions { MaxScannedRows = 3 }));
        Assert.Equal("max_scanned_rows", scan.Limit);
        var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _ctx.Queries.Execute(big.Window(Win.RowNumber("rn", null, new[] { new SortKey(Query.Col("i")) })), null, new QueryOptions { Cancellation = cts.Token }));
        var timeout = Assert.Throws<QueryLimitException>(() => _ctx.Queries.Execute(
            Query.Values(Schema.Builder().Add("i", DataType.Int64).Build(), Enumerable.Range(0, 300).Select(i => new object[] { (long)i }).ToArray()).Join(
                Query.Values(Schema.Builder().Add("j", DataType.Int64).Build(), Enumerable.Range(0, 300).Select(i => new object[] { (long)i }).ToArray()), Query.Col("i") < Query.Col("j")),
            null, new QueryOptions { Timeout = TimeSpan.FromTicks(1) }));
        Assert.Equal("timeout", timeout.Code);
    }

    [Fact]
    public void Raw_Sql_Is_Off_By_Default()
    {
        string path = Path.Combine(Path.GetTempPath(), "dc-raw-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var store = new DataCoreStore(path);
            var t = store.CreateTabular("t");
            t.AddRow(new Dictionary<string, object> { ["a"] = 1.0 });
            var ex = Assert.Throws<CapabilityNotSupportedException>(() => t.ExecuteRaw("SELECT $ FROM t"));
            Assert.Equal("raw-query", ex.Capability);
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    [Fact]
    public void Remote_Sources_Need_Explicit_Permission()
    {
        _ctx.Queries.RegisterSource(new FakeSource("remote_api", remote: true));
        Assert.Throws<CapabilityNotSupportedException>(() => _ctx.Queries.Execute(Query.From("remote_api")));
        Assert.Equal(2, _ctx.Queries.Execute(Query.From("remote_api"), null, new QueryOptions { AllowRemoteExecution = true }).Count);
    }

    private sealed class FakeSource : IQuerySource
    {
        public FakeSource(string name, bool remote) { Name = name; IsRemote = remote; }
        public string Name { get; }
        public bool IsRemote { get; }
        public Schema Schema { get; } = Schema.Builder().Add("v", DataType.Int64).Build();
        public IEnumerable<object[]> Scan(CancellationToken ct) => new[] { new object[] { 1L }, new object[] { 2L } };
    }

    // ── Results: streaming, columnar, async, provenance (18-02/03/04/08) ─

    [Fact]
    public async Task Results_Stream_In_Batches_And_Run_Async()
    {
        var plan = Query.Values(Schema.Builder().Add("i", DataType.Int64).Build(), Enumerable.Range(0, 2500).Select(i => new object[] { (long)i }).ToArray()).Plan;
        var batches = _ctx.Queries.Stream(plan, batchSize: 1000).Batches().ToList();
        Assert.Equal(new[] { 1000, 1000, 500 }, batches.Select(b => b.Count));
        var r = await _ctx.Queries.ExecuteAsync(Query.From("orders").OrderBy("id"));
        decimal[] revenue = r.Column<decimal>("revenue");
        Assert.Equal(100.50m, revenue[0]);
        Assert.Equal(1, r.DatasetVersions["orders"]);
        Assert.True(r.IsDeterministic);
        Assert.False(_ctx.Queries.Execute(Query.From("orders").Select(new NamedExpr("t", ScalarExpr.Call("now")))).IsDeterministic);
    }


    // ── Arrow exchange (18-15), execution providers (20-06), authorization (7.2-11) ─

    [Fact]
    public void Arrow_Exchange_Round_Trips_Every_Type_Through_Ipc()
    {
        var schema = Schema.Builder().Key("id", DataType.Int64).Add("b", DataType.Bool).Add("i", DataType.Int32).Add("u", DataType.UInt64)
            .Add("f", DataType.Float32).Add("d", DataType.Float64).Add("m", DataType.Decimal).Add("s", DataType.String)
            .Add("date", DataType.Date).Add("ts", DataType.Timestamp).Add("g", DataType.Uuid).Add("e", DataType.EntityId)
            .Add("bin", DataType.Binary).Add("list", DataType.ListOf(DataType.Int64)).Build();
        var t = _ctx.Datasets.CreateTable("arrow_all", schema);
        t.Insert(R(("id", 1L), ("b", true), ("i", -3), ("u", ulong.MaxValue), ("f", 1.5f), ("d", 0.1), ("m", 12.345m), ("s", "ü"),
            ("date", new DcDate(2026, 2, 1)), ("ts", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(3)), ("g", Guid.NewGuid()),
            ("e", new EntityId("m", "1")), ("bin", new byte[] { 9 }), ("list", new object[] { 1L, null })));
        t.Insert(R(("id", 2L), ("m", 7m)));
        var result = _ctx.Queries.Execute(Query.From("arrow_all").OrderBy("id"));
        var batch = ArrowExchange.ToRecordBatch(result);
        using var ms = new MemoryStream();
        ArrowExchange.WriteStream(ms, new[] { batch });
        ms.Position = 0;
        var (back, rows) = ArrowExchange.FromRecordBatch(ArrowExchange.ReadStream(ms).Single());
        Assert.Equal(result.Count, rows.Count);
        for (int r = 0; r < rows.Count; r++)
            for (int c = 0; c < schema.Fields.Count; c++)
            {
                Assert.True(DataValues.Equals(result.Rows[r][c], rows[r][c]), $"{schema.Fields[c].Name}: {result.Rows[r][c]} vs {rows[r][c]}");
                Assert.Equal(result.Rows[r][c]?.GetType(), rows[r][c]?.GetType());
            }
        Assert.Equal(DataType.Uuid, back["g"].Type);
    }

    [Fact]
    public void Execution_Providers_Run_Subtrees_They_Accept()
    {
        var provider = new CountingProvider { Ctx = _ctx };
        _ctx.Queries.RegisterProvider(provider);
        var plan = Query.From("orders").Aggregate(Agg.Count("n")).Plan;
        var r = _ctx.Queries.Execute(plan);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(6L, r[0, "n"]);
        Assert.Contains("[counting]", r.Explain());
        var managed = _ctx.Queries.Execute(plan, null, new QueryOptions { AllowPushdown = false });
        Assert.Equal(managed.ToJson().ToString(), r.ToJson().ToString());
        Assert.Contains(_ctx.Extensions.For(ExtensionPoints.Execution), e => e.Descriptor.Name == "counting");
    }

    /// <summary>A toy engine that answers "count rows of a table" without the managed engine.</summary>
    private sealed class CountingProvider : IExecutionProvider
    {
        public int Calls;
        public string Name => "counting";
        public bool IsRemote => false;
        public bool CanExecute(PlanNode plan) => plan is AggregateNode a && a.GroupBy.Count == 0 && a.Aggregates.Count == 1
            && a.Aggregates[0].Function == "count" && a.Aggregates[0].Argument == null && a.Input is ScanNode;
        public IEnumerable<object[]> Execute(PlanNode plan, IReadOnlyList<QueryField> fields, ParameterValues p, CancellationToken ct)
        {
            Calls++;
            return new[] { new object[] { (long)Ctx.Datasets.GetTable(((ScanNode)((AggregateNode)plan).Input).Dataset).Count } };
        }
        public DataContext Ctx;
    }

    [Fact]
    public void An_Authorizer_Can_Refuse_A_Query_Before_It_Reads_Data()
    {
        _ctx.Queries.Authorizer = new DenyDataset("customers");
        Assert.Equal(6, _ctx.Queries.Execute(Query.From("orders")).Count);
        var ex = Assert.Throws<QueryAccessDeniedException>(() => _ctx.Queries.Execute(Query.From("orders").WhereIn("customer", Query.From("customers").Select("id"))));
        Assert.Equal("access_denied", ex.Code);
        _ctx.Queries.Authorizer = null;
    }

    private sealed class DenyDataset : IQueryAuthorizer
    {
        private readonly string _name;
        public DenyDataset(string name) { _name = name; }
        public void Authorize(QueryAccess access)
        {
            if (access.Datasets.Contains(_name)) throw new QueryAccessDeniedException($"'{_name}' is not readable here.");
        }
    }

    // ── Extensions and named queries (20-05, 7.1-21) ─────────────

    [Fact]
    public void Extension_Operators_And_Named_Queries()
    {
        _ctx.Queries.RegisterOperator(new TopOperator());
        var top = _ctx.Queries.Execute(Query.From("orders").Apply("top_by", JsonNode.Object().Set("field", "revenue").Set("n", 2L)));
        Assert.Equal(new object[] { 4, 5 }, top.Column("id"));
        Assert.Contains("extension:top_by", top.Explain());

        _ctx.Queries.SaveNamed("auckland", Query.From("orders").Where("region", CompareOp.Equal, "Auckland"));
        Assert.Equal(3, _ctx.Queries.Execute(Query.From("auckland")).Count);
        Assert.Equal(1, _ctx.Queries.ExecuteSql("SELECT id FROM auckland WHERE category = 'Services'").Count);
        Assert.NotNull(_ctx.Catalog.Find(ResourceKinds.Query, "auckland"));
    }

    private sealed class TopOperator : IQueryOperator
    {
        public string Name => "top_by";
        public IReadOnlyList<QueryField> Describe(IReadOnlyList<IReadOnlyList<QueryField>> inputs, JsonNode args) => inputs[0];
        public IEnumerable<object[]> Execute(IReadOnlyList<IReadOnlyList<object[]>> inputs, JsonNode args, CancellationToken ct)
        {
            // This test operator knows the input layout: the 4th field is revenue.
            return inputs[0].OrderByDescending(r => (decimal)r[3]).Take((int)args["n"].AsInt64());
        }
    }
}
