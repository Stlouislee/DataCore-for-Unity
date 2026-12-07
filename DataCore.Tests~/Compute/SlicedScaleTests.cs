using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Models;
using AroAro.DataCore.Reactive;
using Xunit;
using Xunit.Abstractions;

namespace DataCore.Tests.Compute;

/// <summary>
/// Review of #186 (finding 2): at 100,000 nodes or targets no step of a sliced operator runs long —
/// a hub's neighbours, the adjacency setup and the per-target scan are cut into slices too.
/// </summary>
[Collection("Benchmarks")]
public class SlicedScaleTests
{
    private readonly ITestOutputHelper _out;
    public SlicedScaleTests(ITestOutputHelper output) { _out = output; }

    /// <summary>A step may exceed the 1 ms quantum by one unit of work; CI machines get generous slack. Steps with a GC are reported apart.</summary>
    private const double MaxStepMs = 25;

    private (double MaxStep, double MaxGcStep, int Steps, OperatorResult Result) Steps(DataContext ctx, string op, Dictionary<string, OperatorInput> inputs, Dictionary<string, object> ps)
    {
        var saved = DataCoreFrameLoop.Budget;
        DataCoreFrameLoop.Budget = TimeSpan.FromMilliseconds(4);   // 1 ms slices
        try
        {
            ctx.Jobs.Run(op, inputs, ps, new ExecutionOptions { Cooperative = false }).Wait();   // JIT warm-up
            GC.Collect();
            var job = ctx.Jobs.Run(op, inputs, ps, new ExecutionOptions { Cooperative = true });
            double max = 0, maxGc = 0;
            int steps = 0, at = 0;
            bool more = true;
            while (more)
            {
                int gcs = GC.CollectionCount(0);
                var sw = Stopwatch.StartNew();
                more = job.Cooperative.MoveNext();   // drive this job alone: no other frame-loop work in the measurement
                double ms = sw.Elapsed.TotalMilliseconds;
                steps++;
                if (GC.CollectionCount(0) == gcs) { if (ms > max) { max = ms; at = steps; } } else maxGc = Math.Max(maxGc, ms);
            }
            Assert.Equal(JobStatus.Succeeded, job.Status);
            _out.WriteLine($"{op,-22} steps {steps,6}  longest {max,6:F2} ms (#{at})  (with GC {maxGc,6:F2} ms)");
            return (max, maxGc, steps, job.Task.Result);
        }
        finally { DataCoreFrameLoop.Budget = saved; DataCoreFrameLoop.Pump(TimeSpan.FromTicks(1)); }
    }

    [Fact]
    public void A_Hub_Of_100000_Neighbours_And_100000_Targets_Stay_In_Short_Steps()
    {
        using var ctx = DataContext.Create();
        var g = ctx.Datasets.CreateGraph("star");
        const int n = 100_000;
        g.AddNodes(Enumerable.Range(0, n).Select(i => ((object)("n" + i), (IDictionary<string, object>)null)));
        g.AddEdges(Enumerable.Range(1, n - 1).Select(i => ((object)"n0", (object)("n" + i), (string)null, (IDictionary<string, object>)null)).ToList());
        var pts = ctx.Datasets.CreateTable("p1", Schema.Builder().Key("id", DataType.Int32).Add("g", DataType.Geometry).Build());
        pts.Insert(new Dictionary<string, object> { ["id"] = 0, ["g"] = Geometry.Point(0, 0) });
        var sites = ctx.Datasets.CreateTable("s1", Schema.Builder().Key("site", DataType.String).Add("loc", DataType.Geometry).Build());
        var rnd = new Random(1);
        sites.InsertMany(Enumerable.Range(0, n).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["site"] = "s" + i, ["loc"] = Geometry.Point(rnd.NextDouble(), rnd.NextDouble()) }));

        var cases = new (string Op, Dictionary<string, OperatorInput> In, Dictionary<string, object> P)[]
        {
            ("pagerank", new() { ["graph"] = "star" }, new() { ["iterations"] = 5 }),
            ("label_propagation", new() { ["graph"] = "star" }, new() { ["iterations"] = 2 }),
            ("connected_components", new() { ["graph"] = "star" }, new()),
            ("nearest", new() { ["input"] = "p1", ["targets"] = "s1" }, new() { ["geometry"] = "g", ["target_geometry"] = "loc", ["target_key"] = "site", ["k"] = 3 }),
        };
        var failures = new List<string>();
        foreach (var (op, i, p) in cases)
        {
            var (max, _, steps, result) = Steps(ctx, op, i, p);
            var oneGo = ctx.Jobs.Run(op, i, p, new ExecutionOptions { Cooperative = false }).Wait();
            Assert.Equal(SlicedWorkloads.Fingerprint(oneGo), SlicedWorkloads.Fingerprint(result));
            Assert.True(steps > 10, $"{op}: {steps} steps");
            if (max > MaxStepMs) failures.Add($"{op}: a step took {max:F1} ms");
        }
        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }
}
