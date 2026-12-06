using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;
using Xunit;
using static AroAro.DataCore.Plan.Agg;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Reactive;

/// <summary>CHECKLIST P3: parameters, selections, identity, views, dataflow, scheduling.</summary>
public class ReactiveTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private readonly DataTable _orders;

    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    public ReactiveTests()
    {
        _orders = _ctx.Datasets.CreateTable("orders", Schema.Builder()
            .Key("id", DataType.Int32).Add("region", DataType.String).Add("category", DataType.String).Add("revenue", DataType.Decimal).Build());
        _orders.InsertMany(new[]
        {
            R(("id", 1), ("region", "Auckland"), ("category", "Retail"), ("revenue", 150m)),
            R(("id", 2), ("region", "Auckland"), ("category", "Services"), ("revenue", 80m)),
            R(("id", 3), ("region", "Christchurch"), ("category", "Technology"), ("revenue", 250m)),
            R(("id", 4), ("region", "Christchurch"), ("category", "Services"), ("revenue", 570m)),
            R(("id", 5), ("region", "Christchurch"), ("category", "Retail"), ("revenue", 990m)),
        }.Cast<IDictionary<string, object>>());
    }

    public void Dispose()
    {
        _ctx.Dispose();
        DataCoreFrameLoop.Drain();
    }

    private static void WaitUntil(Func<bool> condition, int ms = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > ms) throw new TimeoutException("condition not met");
            Thread.Sleep(5);
        }
    }

    private static decimal Total(QueryResult r) => r.Rows.Sum(row => (decimal)row[r.Schema.IndexOf("sum_revenue")]);

    // ── The spec's own examples (4-21, 8.1-01, 9.2-03) ───────────

    [Fact]
    public async Task Spec_Section_4_Example_Runs_As_Written()
    {
        var orders = _ctx.Datasets.GetTable("orders");
        var query = orders.Query()
            .Where("region", Equal, "Auckland")
            .GroupBy("category")
            .Aggregate(Sum("revenue"));
        var snapshot = await query.ExecuteAsync();
        Assert.Equal(230m, Total(snapshot));
        var view = _ctx.Views.Create("regional-revenue", query);
        Assert.Equal(230m, Total(view.Result));
        Assert.Equal(ViewState.Ready, view.State);
    }

    [Fact]
    public void Spec_Section_8_1_Parameters_Drive_A_Shared_View()
    {
        var region = _ctx.Parameters.Create("region", "Auckland");
        var minimum = _ctx.Parameters.Create("minimum", 100m);
        var salesView = _ctx.Views.Define("sales-summary",
            Query.From("orders")
                .Where("region", Equal, region)
                .Where("revenue", GreaterOrEqual, minimum)
                .GroupBy("category")
                .Aggregate(Sum("revenue")));

        var chart = new ConcurrentQueue<decimal>();
        var table = new ConcurrentQueue<decimal>();
        using var a = salesView.Subscribe(result => chart.Enqueue(Total(result)));
        using var b = salesView.Subscribe(result => table.Enqueue(Total(result)));
        WaitUntil(() => chart.Count >= 1 && table.Count >= 1);
        Assert.Equal(150m, chart.Last());

        region.Value = "Christchurch";
        WaitUntil(() => chart.LastOrDefault() == 1810m);
        minimum.Value = 500m;
        WaitUntil(() => chart.LastOrDefault() == 1560m && table.LastOrDefault() == 1560m);
        Assert.Equal(new[] { "dataset:orders", "parameter:minimum", "parameter:region" }, salesView.Dependencies.OrderBy(d => d));
    }

    [Fact]
    public void Spec_Section_9_2_Selection_Filters_Linked_View()
    {
        var readings = _ctx.Datasets.CreateTable("sensor-readings", Schema.Builder().Key("id", DataType.Int32).Add("machine_id", DataType.String).Add("t", DataType.Float64).Build());
        readings.InsertMany(new[] { R(("id", 1), ("machine_id", "M001"), ("t", 20.0)), R(("id", 2), ("machine_id", "M002"), ("t", 30.0)), R(("id", 3), ("machine_id", "M003"), ("t", 40.0)) }.Cast<IDictionary<string, object>>());
        var selection = _ctx.Selections.Create("selected-machines");
        selection.SetIds("M001", "M003");
        var telemetry = _ctx.Views.Define("selected-telemetry", Query.From("sensor-readings").WhereIn("machine_id", selection));
        Assert.Equal(2, telemetry.Result.Count);
        selection.Add("M002", source: "scene:click");
        Assert.True(telemetry.IsStale);
        Assert.Equal(3, telemetry.Result.Count);
        Assert.Equal("scene:click", selection.History.Last().Source);
        selection.Clear();
        Assert.Equal(3, telemetry.Result.Count); // empty selection matches everything (cross-filter default)
    }

    // ── Dataflow semantics (8.2-xx, 8.3-xx) ──────────────────────

    [Fact]
    public void Data_Changes_Invalidate_And_Recompute_Subscribed_Views()
    {
        var view = _ctx.Views.Define("all", Query.From("orders").Aggregate(Count("n")));
        var counts = new ConcurrentQueue<long>();
        using var s = view.Subscribe(r => counts.Enqueue((long)r[0, "n"]));
        WaitUntil(() => counts.LastOrDefault() == 5);
        _orders.Insert(R(("id", 6), ("region", "Wellington"), ("category", "Retail"), ("revenue", 1m)));
        WaitUntil(() => counts.LastOrDefault() == 6);
        Assert.True(view.InputVersions["dataset:orders"] >= 2);
    }

    [Fact]
    public void Identical_Views_Share_One_Computation_And_Unsubscribed_Views_Are_Lazy()
    {
        var plan = Query.From("orders").GroupBy("region").Aggregate(Sum("revenue")).Plan;
        var v1 = _ctx.Views.Define("by-region-1", plan);
        var v2 = _ctx.Views.Define("by-region-2", plan);
        Assert.Equal(ViewState.Unloaded, v1.State);       // lazy: nothing computed yet
        _orders.Patch(1, R(("revenue", 151m)));
        Assert.Equal(0, _ctx.Diagnostics.Views().First(v => v.Name == "by-region-1").ComputeCount);
        Assert.Equal(2, v1.Result.Count);
        Assert.Same(v1.Result, v2.Result);                 // one shared result
        Assert.Equal(1, _ctx.Diagnostics.Views().First(v => v.Name == "by-region-2").ComputeCount);
    }

    [Fact]
    public void A_Stale_View_Keeps_Its_Previous_Result_And_Says_So()
    {
        var view = _ctx.Views.Define("manual", Query.From("orders").Aggregate(Count("n")), RefreshPolicy.Manual);
        Assert.Equal(5L, view.Result[0, "n"]);
        var updates = new ConcurrentQueue<ViewUpdate>();
        using var s = view.SubscribeUpdates(u => updates.Enqueue(u));
        _orders.Insert(R(("id", 9), ("region", "x"), ("category", "y"), ("revenue", 1m)));
        WaitUntil(() => updates.Any(u => u.State == ViewState.Stale));
        var stale = updates.Last();
        Assert.True(stale.IsStale);
        Assert.Equal(5L, stale.Result[0, "n"]);            // old result still shown
        Assert.Equal(5L, view.Result[0, "n"]);             // manual: no recompute on read
        view.Refresh().Wait();
        Assert.Equal(6L, view.Result[0, "n"]);
        Assert.Equal(ViewState.Ready, view.State);
    }

    [Fact]
    public void A_Slow_Older_Computation_Never_Overwrites_A_Newer_Result()
    {
        _ctx.Queries.RegisterOperator(new SlowOperator());
        var p = _ctx.Parameters.Create("which", "Auckland");
        var view = _ctx.Views.Define("slow", Query.From("orders").Where("region", Equal, p).Apply("slow_if_auckland"));
        var seen = new ConcurrentQueue<(long Version, string Region)>();
        using var s = view.SubscribeUpdates(u => { if (u.State == ViewState.Ready) seen.Enqueue((u.OutputVersion, (string)u.Result[0, "region"])); });
        Thread.Sleep(50);                         // the Auckland computation is now sleeping
        p.Value = "Christchurch";                 // cancels it and starts a fast one
        WaitUntil(() => seen.Any(x => x.Region == "Christchurch"));
        Thread.Sleep(600);                        // give the old one time to finish if it were not cancelled
        Assert.Equal("Christchurch", (string)view.Result[0, "region"]);
        Assert.DoesNotContain(seen.SkipWhile(x => x.Region != "Christchurch"), x => x.Region == "Auckland");
        var versions = seen.Select(x => x.Version).ToList();
        Assert.Equal(versions.OrderBy(x => x), versions);
    }

    private sealed class SlowOperator : IQueryOperator
    {
        public string Name => "slow_if_auckland";
        public IReadOnlyList<QueryField> Describe(IReadOnlyList<IReadOnlyList<QueryField>> inputs, JsonNode args) => inputs[0];
        public IEnumerable<object[]> Execute(IReadOnlyList<IReadOnlyList<object[]>> inputs, JsonNode args, CancellationToken ct)
        {
            if (inputs[0].Any(r => (string)r[1] == "Auckland")) ct.WaitHandle.WaitOne(400);
            ct.ThrowIfCancellationRequested();
            return inputs[0];
        }
    }

    [Fact]
    public void Debounce_Coalesces_Bursts_Of_Changes()
    {
        var p = _ctx.Parameters.Create("min", 0m);
        var view = _ctx.Views.Define("debounced", Query.From("orders").Where("revenue", GreaterOrEqual, p).Aggregate(Count("n")),
            new RefreshPolicy { Debounce = TimeSpan.FromMilliseconds(150) });
        var results = new ConcurrentQueue<long>();
        using var s = view.Subscribe(r => results.Enqueue((long)r[0, "n"]));
        WaitUntil(() => results.Count == 1);
        for (int i = 1; i <= 10; i++) p.Value = (decimal)(i * 10);
        WaitUntil(() => results.LastOrDefault() == 4); // revenue >= 100: four orders
        Thread.Sleep(300);
        Assert.True(results.Count <= 3, $"expected the burst to be coalesced, got {results.Count} results");
    }

    [Fact]
    public void Refresh_Policies_OnDemand_Interval_And_Ttl()
    {
        var onDemand = _ctx.Views.Define("od", Query.From("orders").Aggregate(Count("n")), RefreshPolicy.OnDemand);
        Assert.Equal(5L, onDemand.Result[0, "n"]);
        _orders.Delete(5);
        Assert.Equal(4L, onDemand.Result[0, "n"]);

        var interval = _ctx.Views.Define("iv", Query.From("orders").Aggregate(Count("n")), RefreshPolicy.Every(TimeSpan.FromMilliseconds(40)));
        var hits = 0;
        using var s = interval.Subscribe(_ => Interlocked.Increment(ref hits));
        WaitUntil(() => Volatile.Read(ref hits) >= 3);

        var ttl = _ctx.Views.Define("ttl", Query.From("orders").Aggregate(Count("n")), new RefreshPolicy { Mode = RefreshMode.OnDemand, TimeToLive = TimeSpan.FromMilliseconds(30) });
        Assert.Equal(4L, ttl.Result[0, "n"]);
        Assert.False(ttl.IsStale);
        Thread.Sleep(60);
        Assert.True(ttl.IsStale);
    }

    [Fact]
    public void A_Batch_Of_Commits_Triggers_One_Update()
    {
        var view = _ctx.Views.Define("batched", Query.From("orders").Aggregate(Count("n")));
        var counts = new ConcurrentQueue<long>();
        using var s = view.Subscribe(r => counts.Enqueue((long)r[0, "n"]));
        WaitUntil(() => counts.Count == 1);
        using (_ctx.Views.Batch())
            for (int i = 10; i < 15; i++) _orders.Insert(R(("id", i), ("region", "b"), ("category", "c"), ("revenue", 1m)));
        WaitUntil(() => counts.LastOrDefault() == 10);
        Thread.Sleep(100);
        Assert.Equal(2, counts.Count);
    }

    [Fact]
    public void Views_Can_Read_Views_And_Cycles_Are_Rejected()
    {
        var bigOrders = _ctx.Views.Define("big", Query.From("orders").Where(Query.Col("revenue") > 200m));
        var bigCount = _ctx.Views.Define("big-count", Query.From("big").Aggregate(Count("n")));
        var counts = new ConcurrentQueue<long>();
        using var s = bigCount.Subscribe(r => counts.Enqueue((long)r[0, "n"]));
        WaitUntil(() => counts.LastOrDefault() == 3);
        _orders.Insert(R(("id", 7), ("region", "x"), ("category", "y"), ("revenue", 999m)));
        WaitUntil(() => counts.LastOrDefault() == 4);   // "big" has no subscriber: the change still flows through it
        Assert.Contains("view:big", bigCount.Dependencies);

        // Direct and indirect cycles are rejected when the view is defined.
        Assert.Throws<QueryValidationException>(() => _ctx.Views.Define("self", Query.From("self")));
        bigOrders.Dispose();
        var cyc = Assert.Throws<QueryValidationException>(() => _ctx.Views.Define("big", Query.From("big-count")));
        Assert.Contains("big → big-count → big", cyc.Message);
        Assert.False(_ctx.Views.TryGet("big", out _));
    }

    [Fact]
    public void Explicit_Iteration_Instead_Of_Cycles()
    {
        // Repeatedly double a value until it exceeds 1000.
        var step = Query.Values(Schema.Builder().Add("x", DataType.Int64).Build(), new object[] { 1L })
            .Select(new NamedExpr("x", Query.Param("x") * 2L)).Plan;
        var run = Dataflow.Iterate(_ctx, step, prev => new ParameterValues().Set("x", prev == null ? 1L : (long)prev[0, "x"]), 50,
            (a, b) => (long)b[0, "x"] > 1000);
        Assert.True(run.Converged);
        Assert.Equal(1024L, run.Result[0, "x"]);
    }

    [Fact]
    public void Parameters_Validate_Their_Values()
    {
        var p = _ctx.Parameters.Create("cat", "Retail").Constrain(new object[] { "Retail", "Services" });
        Assert.Throws<QueryValidationException>(() => p.Value = "Toys");
        Assert.Throws<QueryValidationException>(() => p.Value = 5);
        var n = _ctx.Parameters.Create("n", 5L).Constrain(minimum: 1L, maximum: 10L, nullable: false);
        Assert.Throws<QueryValidationException>(() => n.Value = 11L);
        Assert.Throws<QueryValidationException>(() => n.Value = null);
        Assert.False(n.Set(5L));                // unchanged value: no version bump
        Assert.True(n.Set(6L, "agent:planner"));
        Assert.Equal("agent:planner", n.History.Last().Source);
        Assert.Equal(1, n.Version);
    }

    // ── Selections and linking (9.1, 9.2) ─────────────────────────

    [Fact]
    public void Selection_Kinds_And_Named_Selections()
    {
        var predicate = _ctx.Selections.Create("expensive");
        predicate.SetPredicate(Query.Col("revenue") > 500m);
        Assert.Equal(2, Query.From("orders").FilterBy(predicate).Execute(_ctx).Count);

        var range = _ctx.Selections.Create("mid");
        range.SetRange("revenue", 100m, 300m);
        Assert.Equal(new object[] { 1, 3 }, Query.From("orders").FilterBy(range).OrderBy("id").Select("id").Execute(_ctx).Column("id"));

        var points = _ctx.Selections.Create("ids");
        points.SetIds(1, 2, 3);
        var union = _ctx.Selections.Create("union");
        union.SetComposite(CompositeOperator.Union, new[] { predicate, range });
        Assert.Equal(4, Query.From("orders").FilterBy(union).Execute(_ctx).Count);      // ids 1, 3 (range) and 4, 5 (predicate)
        var inter = _ctx.Selections.Create("inter");
        inter.SetComposite(CompositeOperator.Intersect, new[] { range, predicate });
        Assert.Equal(0, Query.From("orders").FilterBy(inter).Execute(_ctx).Count);
        var diff = _ctx.Selections.Create("diff");
        diff.SetComposite(CompositeOperator.Difference, new[] { union, range });
        Assert.Equal(2, Query.From("orders").FilterBy(diff).Execute(_ctx).Count);
        long before = union.Version;
        range.SetRange("revenue", 0m, 100m);   // composites follow their operands
        Assert.True(union.Version > before);

        var json = points.ToJson().ToString();
        var restored = _ctx.Selections.Create("restored");
        restored.Restore(JsonNode.Parse(json));
        Assert.Equal(3, Query.From("orders").WhereIn("id", restored).Execute(_ctx).Count);
        Assert.NotNull(_ctx.Catalog.Find(ResourceKinds.Selection, "restored"));
        Assert.Throws<QueryValidationException>(() => Query.From("orders").FilterBy(points).Execute(_ctx)); // ids need a field
    }

    [Fact]
    public void Linking_Semantics_Filter_Highlight_Exclude_Compare_Expand_Drill()
    {
        var sel = _ctx.Selections.Create("cats");
        sel.SetIds("Retail");
        Assert.Equal(2, Query.From("orders").FilterBy(sel, "category").Execute(_ctx).Count);
        Assert.Equal(3, Query.From("orders").ExcludeBy(sel, "category").Execute(_ctx).Count);
        var hl = Query.From("orders").HighlightBy(sel, "category").OrderBy("id").Execute(_ctx);
        Assert.Equal(new object[] { true, false, false, false, true }, hl.Column("selected"));
        var cmp = Query.From("orders").CompareBy(sel, "category", Sum("revenue")).OrderBy("selected").Execute(_ctx);
        Assert.Equal(900m, cmp[0, "sum_revenue"]);
        Assert.Equal(1140m, cmp[1, "sum_revenue"]);

        var g = _ctx.Datasets.CreateGraph("net");
        foreach (var n in new[] { "a", "b", "c" }) g.AddNode(n);
        g.AddEdge("a", "b"); g.AddEdge("b", "c");
        var nodes = _ctx.Selections.Create("nodes");
        nodes.SetGraph(new object[] { "a" });
        Assert.Equal(new object[] { "b" }, Query.ExpandBy("net", nodes).Execute().Column("node_id"));

        var byRegion = Query.From("orders").GroupBy("region").Aggregate(Sum("revenue")).Bind(_ctx);
        var rows = Query.DrillThrough(byRegion, new Dictionary<string, object> { ["region"] = "Auckland" }).Execute();
        Assert.Equal(2, rows.Count);
        var down = Query.DrillDown(byRegion, new Dictionary<string, object> { ["region"] = "Christchurch" }, "category").Execute();
        Assert.Equal(3, down.Count);
    }

    // ── Entity identity (5.4-04, 5.4-05) ─────────────────────────

    [Fact]
    public void Identity_Is_Declared_Never_Inferred()
    {
        var machines = _ctx.Datasets.CreateTable("machines", Schema.Builder()
            .Add(new Field("machine_id", DataType.String, false).WithRole(FieldRoles.PrimaryKey).WithRole(FieldRoles.EntityId).WithSemanticType("machine"))
            .Add("site", DataType.String).PrimaryKey("machine_id").Build());
        machines.Insert(R(("machine_id", "M1"), ("site", "north")));
        var logs = _ctx.Datasets.CreateTable("logs", Schema.Builder().Key("id", DataType.Int32).Add("device", DataType.String).Add("other", DataType.String).Build());
        logs.InsertMany(new[] { R(("id", 1), ("device", "m-1"), ("other", "M1")), R(("id", 2), ("device", "m-2"), ("other", "M1")) }.Cast<IDictionary<string, object>>());

        Assert.Single(_ctx.Identity.For("machine"));      // only the schema-declared field; "other" holds equal strings but is not mapped
        _ctx.Identity.Map("machine", "logs", "device", key => "m-" + ((string)key).Substring(1));
        var resolved = _ctx.Identity.Resolve("machine", "M1");
        Assert.Equal(new[] { "logs", "machines" }, resolved.Select(r => r.Dataset).OrderBy(x => x));

        var sel = _ctx.Selections.Create("picked", entityType: "machine");
        sel.SetIds("M1");
        Assert.Single(Query.From("machines").FilterBy(sel).Execute(_ctx).Rows);
        var logRows = Query.From("logs").FilterBy(sel).Execute(_ctx);
        Assert.Equal(new object[] { 1 }, logRows.Column("id"));   // through the mapping's conversion, not "other"
    }

    // ── Scheduling: frame budget, cooperative mode, memory (18-05/06/09/16/17) ─

    [Fact]
    public void Main_Thread_Subscribers_Are_Served_By_The_Frame_Loop()
    {
        var view = _ctx.Views.Define("mt", Query.From("orders").Aggregate(Count("n")));
        int calls = 0;
        using var s = view.Subscribe(_ => calls++, onMainThread: true);
        WaitUntil(() => view.State == ViewState.Ready && DataCoreFrameLoop.Pending > 0);
        Assert.Equal(0, calls);                    // computed, but nothing delivered until the host pumps
        DataCoreFrameLoop.Pump(TimeSpan.FromMilliseconds(2));
        Assert.Equal(1, calls);
        Assert.True(DataCoreFrameLoop.LastFrameTime < TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public void Without_Threads_Views_Compute_Cooperatively_In_Frame_Slices()
    {
        using var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(scheduler: new InlineScheduler()) });
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        t.InsertMany(Enumerable.Range(0, 2000).Select(i => (IDictionary<string, object>)R(("id", i))));
        var view = ctx.Views.Define("v", Query.From("t").Where(Query.Col("id") >= 0));
        QueryResult got = null;
        using var s = view.Subscribe(r => got = r);
        Assert.Null(got);
        int frames = 0;
        while (got == null && frames++ < 1000) DataCoreFrameLoop.Pump(TimeSpan.FromTicks(1));
        Assert.NotNull(got);
        Assert.Equal(2000, got.Count);
        Assert.True(frames > 2, "the work should have been spread over several frames");
    }

    private sealed class InlineScheduler : IDataScheduler
    {
        public bool UsesBackgroundThreads => false;
        public Task<T> Run<T>(Func<T> work, CancellationToken ct = default) => Task.FromResult(work());
        public IDataTimer CreateTimer(Action callback) => DataCoreScheduler.CreateTimer(callback);
    }

    [Fact]
    public void Unsubscribed_Results_Are_Released_Over_The_Memory_Budget()
    {
        _ctx.Views.MemoryBudgetBytes = 1;
        var a = _ctx.Views.Define("a", Query.From("orders"));
        var b = _ctx.Views.Define("b", Query.From("orders").Where(Query.Col("id") > 1));
        Assert.Equal(5, a.Result.Count);
        Assert.Equal(4, b.Result.Count);   // computing b pushes a out of the cache
        Assert.Equal(ViewState.Unloaded, a.State);
        Assert.Equal(5, a.Result.Count);   // recomputed on demand
        b.Release();
        Assert.Equal(ViewState.Unloaded, b.State);
    }

    // ── Observability (3-03) ─────────────────────────────────────

    [Fact]
    public void Diagnostics_Report_Views_Queries_And_Events()
    {
        var v = _ctx.Views.Define("diag", Query.From("orders").Aggregate(Count("n")));
        _ = v.Result;
        var status = _ctx.Diagnostics.Views().Single(x => x.Name == "diag");
        Assert.Equal(ViewState.Ready, status.State);
        Assert.Equal(1, status.Rows);
        Assert.True(_ctx.Diagnostics.QueriesExecuted >= 1);
        Assert.Contains(_ctx.Diagnostics.Events, e => e.Category == "view" && e.Subject == "diag");
    }
}
