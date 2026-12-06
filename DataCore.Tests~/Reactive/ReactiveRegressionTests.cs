using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;
using Xunit;
using static AroAro.DataCore.Plan.Agg;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Reactive;

/// <summary>Regressions from the PR #172 review (P1–P17): view chains, cycles, throttling, failure recovery, stamps, disposal.</summary>
public class ReactiveRegressionTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private readonly DataTable _orders;
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    public ReactiveRegressionTests()
    {
        _orders = _ctx.Datasets.CreateTable("orders", Schema.Builder()
            .Key("id", DataType.Int32).Add("region", DataType.String).Add("revenue", DataType.Decimal).Build());
        for (int i = 1; i <= 5; i++) _orders.Insert(R(("id", i), ("region", i <= 2 ? "A" : "C"), ("revenue", i * 100m)));
    }

    public void Dispose() { _ctx.Dispose(); DataCoreFrameLoop.Drain(); }

    private static bool Eventually(Func<bool> c, int ms = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (c()) return true; Thread.Sleep(5); }
        return c();
    }

    // P1: subscribed view over an unsubscribed (lazy) view never sees data changes.
    [Fact]
    public void P1_ViewOverLazyView_GetsDataChanges()
    {
        _ctx.Views.Define("big", Query.From("orders").Where(Query.Col("revenue") > 200m));
        var cnt = _ctx.Views.Define("big-count", Query.From("big").Aggregate(Count("n")));
        var seen = new ConcurrentQueue<long>();
        using var s = cnt.Subscribe(r => seen.Enqueue((long)r[0, "n"]));
        Assert.True(Eventually(() => seen.LastOrDefault() == 3));
        _orders.Insert(R(("id", 9), ("region", "x"), ("revenue", 999m)));
        Assert.True(Eventually(() => seen.LastOrDefault() == 4), $"downstream stuck at {seen.LastOrDefault()}, IsStale={cnt.IsStale}");
    }

    // P2: MinInterval (throttle) starves while changes keep arriving.
    [Fact]
    public void P2_Throttle_Does_Not_Starve()
    {
        var p = _ctx.Parameters.Create("min", 0m);
        var v = _ctx.Views.Define("thr", Query.From("orders").Where("revenue", GreaterOrEqual, p).Aggregate(Count("n")),
            new RefreshPolicy { MinInterval = TimeSpan.FromMilliseconds(100) });
        int ready = 0;
        using var s = v.Subscribe(_ => Interlocked.Increment(ref ready));
        Assert.True(Eventually(() => Volatile.Read(ref ready) == 1));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int i = 0;
        while (sw.ElapsedMilliseconds < 1500) { p.Value = (decimal)(++i % 7); Thread.Sleep(20); }
        int during = Volatile.Read(ref ready) - 1;
        // a 100 ms throttle over 1.5 s of continuous changes should yield ~10+ updates
        Assert.True(during >= 5, $"only {during} updates during 1.5 s of changes with a 100 ms throttle");
    }

    private sealed class FailIfMany : IQueryOperator
    {
        public string Name => "fail_if_many";
        public IReadOnlyList<QueryField> Describe(IReadOnlyList<IReadOnlyList<QueryField>> inputs, JsonNode args) => inputs[0];
        public IEnumerable<object[]> Execute(IReadOnlyList<IReadOnlyList<object[]>> inputs, JsonNode args, CancellationToken ct)
            => inputs[0].Count > 5 ? throw new InvalidOperationException("too many") : inputs[0];
    }

    // P3: a view whose first computation fails never recovers when its input is fixed.
    [Fact]
    public void P3_FirstFailure_Recovers_On_Input_Change()
    {
        _ctx.Queries.RegisterOperator(new FailIfMany());
        _orders.Insert(R(("id", 6), ("region", "x"), ("revenue", 1m)));
        var v = _ctx.Views.Define("fragile", Query.From("orders").Apply("fail_if_many").Aggregate(Count("n")));
        using var s = v.SubscribeUpdates(_ => { });
        Assert.True(Eventually(() => v.State == ViewState.Failed));
        _orders.Delete(6);
        Assert.True(Eventually(() => v.State == ViewState.Ready), $"still {v.State}; deps=[{string.Join(",", v.Dependencies)}]");
    }

    private sealed class Slow : IQueryOperator
    {
        public string Name => "slow";
        public IReadOnlyList<QueryField> Describe(IReadOnlyList<IReadOnlyList<QueryField>> inputs, JsonNode args) => inputs[0];
        public IEnumerable<object[]> Execute(IReadOnlyList<IReadOnlyList<object[]>> inputs, JsonNode args, CancellationToken ct)
        { ct.WaitHandle.WaitOne(400); return inputs[0]; }
    }

    // P4: upstream view changes during a lazy downstream compute -> downstream records the NEW upstream
    // version with OLD rows, is not stale, and serves the wrong result indefinitely.
    [Fact]
    public void P4_LostWakeup_ViewVersionRecordedAtCompletion()
    {
        _ctx.Queries.RegisterOperator(new Slow());
        var a = _ctx.Views.Define("a", Query.From("orders"));
        using var sa = a.Subscribe(_ => { });
        Assert.True(Eventually(() => a.State == ViewState.Ready));
        var b = _ctx.Views.Define("b", Query.From("a").Apply("slow"));
        var t = new Thread(() => { _ = b.Result; });
        t.Start();
        Thread.Sleep(100);                                         // b has read a's 5 rows and is sleeping
        _orders.Insert(R(("id", 9), ("region", "x"), ("revenue", 1m)));
        Assert.True(Eventually(() => a.Result.Count == 6 && a.State == ViewState.Ready));
        t.Join();
        Assert.Equal(6, b.Result.Count);                          // b should notice it read an old a
    }

    // P5: a view cycle created by redefining an upstream is not rejected and spins forever.
    [Fact]
    public void P5_Cycle_Through_Redefinition_Spins()
    {
        var a = _ctx.Views.Define("A", Query.From("orders"));
        var b = _ctx.Views.Define("B", Query.From("A").Where(Query.Col("id") > 0));
        using var sb = b.Subscribe(_ => { });
        Assert.True(Eventually(() => b.State == ViewState.Ready));
        a.Refresh().Wait(); a.Refresh().Wait();                    // A at v>=3 so the new A's v1 differs
        a.Dispose();
        Exception defineError = null;
        DataView a2 = null;
        try { a2 = _ctx.Views.Define("A", Query.From("B").Where(Query.Col("id") > 0)); }
        catch (Exception ex) { defineError = ex; }
        Assert.Null(a2);                                          // A → B → A is rejected statically
        Assert.IsType<QueryValidationException>(defineError);
        if (a2 == null) return;
        using var sa = a2.Subscribe(_ => { });
        Thread.Sleep(1000);
        long n = b.Computation.ComputeCount + a2.Computation.ComputeCount;
        Assert.True(n < 20, $"cycle A->B->A accepted and recomputed {n} times in 1 s (defineError={defineError?.Message})");
    }

    // P6: composite intersect with an operand that has nothing selected filters out everything.
    [Fact]
    public void P6_Intersect_With_Unbrushed_Operand()
    {
        var region = _ctx.Selections.Create("region"); region.SetIds("C");
        var price = _ctx.Selections.Create("price");   // nothing selected yet (Empty)
        var both = _ctx.Selections.Create("both");
        both.SetComposite(CompositeOperator.Intersect, new[] { region, price });
        // FilterBy(region) alone -> 3, FilterBy(price) alone -> 5 (empty matches all). Intersect should be 3.
        Assert.Equal(3, Query.From("orders").FilterBy(region, "region").Execute(_ctx).Count);
        Assert.Equal(3, Query.From("orders").FilterBy(both, "region").Execute(_ctx).Count);
    }

    [Fact]
    public void P6b_Intersect_Of_Two_Empty_Selections()
    {
        var x = _ctx.Selections.Create("x"); var y = _ctx.Selections.Create("y");
        var both = _ctx.Selections.Create("xy");
        both.SetComposite(CompositeOperator.Intersect, new[] { x, y });
        Assert.Equal(5, Query.From("orders").FilterBy(x, "id").Execute(_ctx).Count);
        Assert.Equal(5, Query.From("orders").FilterBy(both, "id").Execute(_ctx).Count);
    }

    [Fact]
    public void P6c_Difference_With_Empty_First_Operand()
    {
        var x = _ctx.Selections.Create("x"); var y = _ctx.Selections.Create("y"); y.SetIds(1, 2);
        var d = _ctx.Selections.Create("d");
        d.SetComposite(CompositeOperator.Difference, new[] { x, y });
        // "all minus {1,2}" if empty means all, or nothing; never all 5 including 1 and 2.
        Assert.NotEqual(5, Query.From("orders").FilterBy(d, "id").Execute(_ctx).Count);
    }

    // P7: two views with the same plan but different QueryOptions share one computation.
    [Fact]
    public void P7_Shared_Computation_Ignores_QueryOptions()
    {
        var plain = _ctx.Views.Define("plain", Query.From("orders"));
        var limited = _ctx.Views.Define("limited", Query.From("orders"),
            new RefreshPolicy { QueryOptions = new QueryOptions { MaxResultRows = 2 } });
        Assert.NotSame(plain.Computation, limited.Computation);
    }

    // P8: removing and recreating a parameter with the same name does not invalidate dependent views.
    [Fact]
    public void P8_Recreated_Parameter_Invalidates()
    {
        _ctx.Parameters.Create("r", "A");
        var v = _ctx.Views.Define("byp", Query.From("orders").Where("region", Equal, Query.Param("r")).Aggregate(Count("n")));
        Assert.Equal(2L, v.Result[0, "n"]);
        _ctx.Parameters.Remove("r");
        _ctx.Parameters.Create("r", "C");
        Assert.Equal(3L, v.Result[0, "n"]);
    }

    // P9: a failed Constrain leaves the constraints applied.
    [Fact]
    public void P9_Failed_Constrain_Is_Atomic()
    {
        var p = _ctx.Parameters.Create("k", 50L);
        Assert.ThrowsAny<Exception>(() => p.Constrain(maximum: 10L));
        Assert.Null(p.Maximum);
    }

    // P10: aliased scan breaks entity-typed selections.
    [Fact]
    public void P10_EntitySelection_With_Alias()
    {
        var m = _ctx.Datasets.CreateTable("machines", Schema.Builder()
            .Add(new Field("machine_id", DataType.String, false).WithRole(FieldRoles.PrimaryKey).WithRole(FieldRoles.EntityId).WithSemanticType("machine"))
            .PrimaryKey("machine_id").Build());
        m.Insert(R(("machine_id", "M1"))); m.Insert(R(("machine_id", "M2")));
        var sel = _ctx.Selections.Create("pick", entityType: "machine"); sel.SetIds("M1");
        Assert.Single(Query.From("machines").FilterBy(sel).Execute(_ctx).Rows);
        Assert.Single(Query.From("machines", "mm").FilterBy(sel).Execute(_ctx).Rows);
    }

    // P11: debounce timer fires after the view is disposed and still runs the query.
    [Fact]
    public void P11_Debounce_After_Dispose()
    {
        var p = _ctx.Parameters.Create("q", 0m);
        var v = _ctx.Views.Define("deb", Query.From("orders").Where("revenue", GreaterOrEqual, p).Aggregate(Count("n")),
            new RefreshPolicy { Debounce = TimeSpan.FromMilliseconds(150) });
        using var s = v.Subscribe(_ => { });
        Assert.True(Eventually(() => v.State == ViewState.Ready));
        p.Value = 1m;
        v.Dispose();
        long before = _ctx.Diagnostics.QueriesExecuted;
        Thread.Sleep(400);
        Assert.Equal(before, _ctx.Diagnostics.QueriesExecuted);
    }

    // P11b: a view disposed inside a Batch is still recomputed when the batch ends.
    [Fact]
    public void P11b_Batch_End_After_Dispose()
    {
        var p = _ctx.Parameters.Create("q2", 0m);
        var v = _ctx.Views.Define("bd", Query.From("orders").Where("revenue", GreaterOrEqual, p).Aggregate(Count("n")));
        using var s = v.Subscribe(_ => { });
        Assert.True(Eventually(() => v.State == ViewState.Ready));
        long before;
        using (_ctx.Views.Batch())
        {
            p.Value = 1m;
            v.Dispose();
            before = _ctx.Diagnostics.QueriesExecuted;
        }
        Thread.Sleep(300);
        Assert.Equal(before, _ctx.Diagnostics.QueriesExecuted);
    }

    // P12: Refresh on a disposed view still computes.
    [Fact]
    public void P12_Refresh_After_Dispose()
    {
        var v = _ctx.Views.Define("gone", Query.From("orders"));
        v.Dispose();
        long before = _ctx.Diagnostics.QueriesExecuted;
        try { v.Refresh().Wait(); } catch { }
        Assert.Equal(before, _ctx.Diagnostics.QueriesExecuted);
    }

    // P13: main-thread callbacks queued before dispose are still delivered after the context is disposed.
    [Fact]
    public void P13_MainThread_Delivery_After_Context_Dispose()
    {
        var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
        t.Insert(R(("id", 1)));
        var v = ctx.Views.Define("v", Query.From("t").Aggregate(Count("n")));
        int calls = 0;
        v.Subscribe(_ => calls++, onMainThread: true);
        Assert.True(Eventually(() => v.State == ViewState.Ready && DataCoreFrameLoop.Pending > 0));
        ctx.Dispose();
        DataCoreFrameLoop.Drain();
        Assert.Equal(0, calls);
    }

    // P14: Define fails half-way when the name is already a registered source, leaving a ghost view.
    [Fact]
    public void P14_Define_Is_Atomic()
    {
        _ctx.Queries.RegisterSource(new FixedSource("ext"));
        Assert.ThrowsAny<Exception>(() => _ctx.Views.Define("ext", Query.From("orders")));
        Assert.False(_ctx.Views.TryGet("ext", out _));
    }

    private sealed class FixedSource : IQuerySource
    {
        public FixedSource(string n) { Name = n; }
        public string Name { get; }
        public bool IsRemote => false;
        public Schema Schema => Schema.Builder().Add("x", DataType.Int32).Build();
        public IEnumerable<object[]> Scan(CancellationToken ct) => new[] { new object[] { 1 } };
    }

    // P15: Mapping changes do not invalidate views that use the entity-typed selection.
    [Fact]
    public void P15_Identity_Map_Change_Invalidates()
    {
        var logs = _ctx.Datasets.CreateTable("logs", Schema.Builder().Key("id", DataType.Int32).Add("a", DataType.String).Add("b", DataType.String).Build());
        logs.Insert(R(("id", 1), ("a", "M1"), ("b", "zz")));
        _ctx.Identity.Map("machine", "logs", "a");
        var sel = _ctx.Selections.Create("pm", entityType: "machine"); sel.SetIds("M1");
        var v = _ctx.Views.Define("lv", Query.From("logs").FilterBy(sel).Aggregate(Count("n")));
        Assert.Equal(1L, v.Result[0, "n"]);
        _ctx.Identity.Map("machine", "logs", "b");
        Assert.Equal(0L, v.Result[0, "n"]);
    }

    // P16: a Manual-refresh view whose input changed during the refresh never delivers the refreshed result
    // via Subscribe(Action<QueryResult>) -- covered by reasoning only.

    // P17: Graph selection mixes node and edge ids; ExpandBy treats edge ids as start nodes.
    [Fact]
    public void P17_Graph_Selection_Edge_Ids_Used_As_Nodes()
    {
        var g = _ctx.Datasets.CreateGraph("net");
        foreach (var n in new[] { "a", "b", "c", "e" }) g.AddNode(n);
        var e1 = g.AddEdge("a", "b");
        g.AddEdge("e", "c");
        var sel = _ctx.Selections.Create("gsel");
        // select node a and an edge whose id happens to equal node "e"
        sel.SetGraph(new object[] { "a" }, new object[] { "e" });
        var res = Query.ExpandBy("net", sel, EdgeDirection.Out).Execute().Column("node_id").Cast<string>().ToList();
        Assert.DoesNotContain("c", res);   // "c" is reached only by treating edge id "e" as a node
    }
}
