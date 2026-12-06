using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Reactive;

/// <summary>CHECKLIST 8.2-05: incremental evaluation of aggregate views on appends.</summary>
public class IncrementalTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    public void Dispose() => _ctx.Dispose();

    private static string Canon(QueryResult r) => string.Join(";", r.Rows.Select(x => string.Join(",", x.Select(DataValues.ToCanonicalString))).OrderBy(x => x, StringComparer.Ordinal));

    [Fact]
    public void Appends_Update_Aggregates_Without_Recomputing_And_Match_A_Full_Run()
    {
        var t = _ctx.Datasets.CreateTable("events", Schema.Builder().Add("kind", DataType.String).Add("amount", DataType.Decimal).Add("score", DataType.Float64).Build());
        t.InsertMany(Enumerable.Range(0, 100).Select(i => (IDictionary<string, object>)R(("kind", "k" + (i % 3)), ("amount", i * 1m), ("score", i * 0.5))));
        var plan = Query.From("events").Where("amount", Greater, 10m).GroupBy("kind")
            .Aggregate(Agg.Count("n"), Agg.Sum("amount", "total"), Agg.Min("score", "lo"), Agg.Max("score", "hi")).Plan;
        var view = _ctx.Views.Define("per_kind", plan);
        int updates = 0;
        using var sub = view.Subscribe(_ => Interlocked.Increment(ref updates));
        Assert.True(SpinWait.SpinUntil(() => view.State == ViewState.Ready, 5000));
        long computed = view.Computation.ComputeCount;

        for (int b = 0; b < 5; b++)
            t.InsertMany(Enumerable.Range(0, 20).Select(i => (IDictionary<string, object>)R(("kind", "k" + ((i + b) % 4)), ("amount", (b * 20 + i) * 0.5m), ("score", -i * 1.0))));
        Assert.True(SpinWait.SpinUntil(() => view.Computation.IncrementalCount == 5, 5000), $"incremental {view.Computation.IncrementalCount}");
        Assert.Equal(computed, view.Computation.ComputeCount);                    // never recomputed from scratch
        Assert.Equal(Canon(_ctx.Queries.Execute(plan)), Canon(view.Result));        // same as a full run (incl. the new group k3)
        Assert.Equal(t.Version, view.Result.DatasetVersions["events"]);

        // A change that is not an append falls back to recomputation, still correct.
        t.DeleteWhere(r => (decimal)r["amount"] > 90m);
        Assert.True(SpinWait.SpinUntil(() => view.Computation.ComputeCount > computed && view.State == ViewState.Ready, 5000));
        Assert.Equal(Canon(_ctx.Queries.Execute(plan)), Canon(view.Result));
    }

    [Fact]
    public void Plans_That_Cannot_Merge_Are_Recomputed()
    {
        Assert.Null(IncrementalPlan.TryCreate(Query.From("e").Aggregate(Agg.Mean("x", "m")).Plan));                 // mean is not mergeable as is
        Assert.Null(IncrementalPlan.TryCreate(Query.From("e").Where("x", Greater, Query.Param("p")).Aggregate(Agg.Count("n")).Plan));
        Assert.Null(IncrementalPlan.TryCreate(Query.From("e").Aggregate(Agg.Count("n")).OrderBy("n").Plan));
        Assert.NotNull(IncrementalPlan.TryCreate(Query.From("e").Aggregate(Agg.Count("n")).Plan));
    }
}
