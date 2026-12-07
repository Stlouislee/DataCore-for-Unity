using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Reactive;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace DataCore.Tests.Compute;

/// <summary>CHECKLIST 9D-01: heavy built-in operators run in frame-budget slices with the same results.</summary>
[Collection("Benchmarks")]
public class SlicedOperatorTests
{
    private readonly ITestOutputHelper _out;
    public SlicedOperatorTests(ITestOutputHelper output) { _out = output; }

    /// <summary>
    /// Bit-exact fingerprints of each operator's result, captured from the implementation before it
    /// was made sliceable (commit 698cd4f). The sliced form must do the same floating-point
    /// operations in the same order. (The resample input avoids Math.Sin, whose last bits differ between
    /// runtimes and operating systems; its fingerprint was captured the same way after that change.)
    /// </summary>
    private static readonly Dictionary<string, string> Golden = new Dictionary<string, string>
    {
        ["pagerank"] = "B82A652981300029525B490F",
        ["label_propagation"] = "08B5B72E5E4FFBDF5DB30A58",
        ["betweenness_centrality"] = "808B05D85BCE86C40516E88E",
        ["connected_components"] = "1AF74B72A0B32958E6BE275E",
        ["kmeans"] = "F4BA2C0583A1A80B895EF68B",
        ["linear_regression"] = "CC308E096B8F997CB9A0C8D0",
        ["logistic_regression"] = "60255FD93264A0187819EB32",
        ["linear_program"] = "10036D54D493CB148C4EE35A",
        ["resample"] = "1AA51AF0375BE4D8CCE3BC2A",
        ["spatial_cluster"] = "1FF91C62B225D25BF38EE35A",
        ["nearest"] = "CD03EEA382DC3D43162A8544",
    };

    [Fact]
    public void Results_Match_The_Pre_Slicing_Implementation_Bit_For_Bit()
    {
        using var ctx = DataContext.Create();
        var lines = new List<string>();
        foreach (var w in SlicedWorkloads.Build(ctx))
        {
            var r = ctx.Jobs.RunAndWait(w.Operator, w.Inputs, w.Parameters, new ExecutionOptions { Seed = w.Seed });
            var fp = SlicedWorkloads.Fingerprint(r);
            lines.Add($"[\"{w.Operator}\"] = \"{fp}\",");
            if (Golden.TryGetValue(w.Operator, out var want)) Assert.True(want == fp, $"{w.Operator}: fingerprint {fp}, want {want}");
        }
        _out.WriteLine(string.Join("\n", lines));
        Assert.Equal(11, lines.Count);
        Assert.True(Golden.Count == 11, "golden fingerprints:\n" + string.Join("\n", lines));
    }

    /// <summary>A host without threads, like WebGL: work offloaded to the scheduler runs inline.</summary>
    internal sealed class ThreadlessScheduler : IDataScheduler
    {
        public bool UsesBackgroundThreads => false;
        public Task<T> Run<T>(Func<T> work, CancellationToken ct = default) => DataCoreScheduler.InlineOffload(() => work(), ct).ContinueWith(t => (T)t.Result, TaskContinuationOptions.ExecuteSynchronously);
        public IDataTimer CreateTimer(Action callback) => DataCoreScheduler.CreateTimer(callback);
    }

    internal static DataContext Threadless() => DataContext.Create(new DataContextOptions { Platform = new DataPlatform(scheduler: new ThreadlessScheduler()) });

    [Fact]
    public void Without_Threads_Each_Frame_Stays_Within_The_Budget_And_Results_Are_Unchanged()
    {
        var budget = TimeSpan.FromMilliseconds(4);
        const double toleranceMs = 3, preemptionMs = 16, gcToleranceMs = 20;
        var saved = DataCoreFrameLoop.Budget;
        DataCoreFrameLoop.Drain();
        Dictionary<string, string> reference;
        using (var threaded = DataContext.Create())
            reference = SlicedWorkloads.Build(threaded, scale: 3).ToDictionary(w => w.Operator,
                w => SlicedWorkloads.Fingerprint(threaded.Jobs.Run(w.Operator, w.Inputs, w.Parameters, new ExecutionOptions { Seed = w.Seed }).Task.Result));
        using var ctx = Threadless();
        try
        {
            DataCoreFrameLoop.Budget = budget;
            foreach (var w in SlicedWorkloads.Build(ctx, scale: 3))
            {
                // Warm-up: the first run pays for JIT compilation (an IL2CPP player has none).
                ctx.Jobs.Run(w.Operator, w.Inputs, w.Parameters, new ExecutionOptions { Seed = w.Seed }).Wait();
                // A shared test machine can preempt the process mid-frame; an operator passes if one of three runs keeps its frames in budget.
                string failure = null;
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    DataCoreFrameLoop.Drain();   // drop finished jobs still queued (the warm-up, an earlier attempt)
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    var job = ctx.Jobs.Run(w.Operator, w.Inputs, w.Parameters, new ExecutionOptions { Seed = w.Seed });
                    Assert.False(job.Task.IsCompleted);   // nothing ran on the caller's frame
                    var frames = new List<double>();
                    var gcFrames = new List<double>();   // frames with a garbage collection: the collector's pause is not the operator's slice
                    int shared = 0;
                    while (!job.Task.IsCompleted && frames.Count + gcFrames.Count + shared < 100_000)
                    {
                        int gcs = GC.CollectionCount(0);
                        bool alone = DataCoreFrameLoop.Pending == 1;   // only this job queued: the frame measures its slices alone
                        DataCoreFrameLoop.Pump();
                        if (!alone) { shared++; continue; }   // work posted by other tests' background threads shares the static loop
                        (GC.CollectionCount(0) == gcs ? frames : gcFrames).Add(DataCoreFrameLoop.LastFrameTime.TotalMilliseconds);
                    }
                    Assert.Equal(JobStatus.Succeeded, job.Status);
                    Assert.Equal(reference[w.Operator], SlicedWorkloads.Fingerprint(job.Task.Result));   // same result as on a thread
                    if (frames.Count == 0) frames.Add(0);   // every frame had a collection or shared work: nothing of its own to judge
                    frames.Sort();
                    double max = frames[^1], p50 = frames[frames.Count / 2], p95 = frames[(int)(frames.Count * 0.95)];
                    double gcMax = gcFrames.Count > 0 ? gcFrames.Max() : 0, total = frames.Sum() + gcFrames.Sum();
                    _out.WriteLine($"{w.Operator,-24} frames {frames.Count + gcFrames.Count,5}  p50 {p50,5:F2}  p95 {p95,5:F2}  max {max,5:F2} ms" +
                        $"  (+{gcFrames.Count} with GC, max {gcMax,5:F2} ms; {shared} shared)  total {total,7:F1} ms" +
                        $"  longest step {job.Cooperative.LongestStep.TotalMilliseconds:F2} ms of {job.Cooperative.Steps}" + (attempt > 1 ? $"  [attempt {attempt}]" : ""));
                    Assert.True(total < 2 * budget.TotalMilliseconds || frames.Count + gcFrames.Count > 1, $"{w.Operator}: {total:F1} ms of work ran in one frame");
                    // Every frame within budget + tolerance; one frame in a hundred may be longer by an OS preemption (not the operator's slice).
                    int over = frames.Count(f => f > budget.TotalMilliseconds + toleranceMs);
                    failure = over > frames.Count / 100 ? $"{w.Operator}: {over} of {frames.Count} frames over {budget.TotalMilliseconds} + {toleranceMs} ms (max {max:F2} ms)"
                        : max > budget.TotalMilliseconds + preemptionMs ? $"{w.Operator}: a frame took {max:F2} ms"
                        : gcMax > budget.TotalMilliseconds + gcToleranceMs ? $"{w.Operator}: a frame with a collection took {gcMax:F2} ms"
                        : null;
                    if (failure == null) break;
                }
                Assert.True(failure == null, failure);
            }
        }
        finally { DataCoreFrameLoop.Budget = saved; }
    }

    [Fact]
    public void Without_Threads_A_Sliced_Job_Reports_Progress_And_Can_Be_Cancelled_Between_Frames()
    {
        DataCoreFrameLoop.Drain();
        using var ctx = Threadless();
        var w = SlicedWorkloads.Build(ctx).Single(x => x.Operator == "pagerank");
        var progress = new List<double>();
        var job = ctx.Jobs.Run(w.Operator, w.Inputs, w.Parameters);
        job.Changed += j => { lock (progress) progress.Add(j.Progress); };
        // Pump until the job reports progress, however long that takes on this machine (a fixed number of
        // frames made the test depend on machine load), then cancel between frames.
        for (int i = 0; i < 100_000 && !job.Task.IsCompleted; i++)
        {
            DataCoreFrameLoop.Pump(TimeSpan.FromMilliseconds(1));
            lock (progress) if (progress.Any(p => p > 0 && p < 0.5)) break;
        }
        Assert.Equal(JobStatus.Running, job.Status);
        job.Cancel();
        // Other work posted to the shared static loop (e.g. callbacks from earlier tests' background views)
        // may come first in a pump: pump until the job has seen the cancellation, and check the job itself.
        for (int i = 0; i < 1000 && !job.Task.IsCompleted; i++) DataCoreFrameLoop.Pump(TimeSpan.FromMilliseconds(1));
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.True(job.Task.IsCanceled);
        DataCoreFrameLoop.Pump(TimeSpan.FromMilliseconds(1));
        Assert.False(DataCoreFrameLoop.IsQueued(job.Cooperative));   // the loop dropped the cancelled job
        Assert.Contains(ctx.Lineage.History, r => r.Operator == "pagerank" && r.Status == "cancelled");
    }

    [Fact]
    public void Blocking_Waits_Finish_A_Sliced_Job_Without_A_Frame_Loop()
    {
        DataCoreFrameLoop.Drain();
        using var ctx = Threadless();
        var w = SlicedWorkloads.Build(ctx).Single(x => x.Operator == "kmeans");
        var r = ctx.Jobs.RunAndWait(w.Operator, w.Inputs, w.Parameters, new ExecutionOptions { Seed = w.Seed });
        Assert.Equal(Golden["kmeans"], SlicedWorkloads.Fingerprint(r));
        var job = ctx.Jobs.Run(w.Operator, w.Inputs, w.Parameters, new ExecutionOptions { Seed = w.Seed });
        Assert.Equal(Golden["kmeans"], SlicedWorkloads.Fingerprint(job.Wait()));
        DataCoreFrameLoop.Pump();
        Assert.False(DataCoreFrameLoop.IsQueued(job.Cooperative));   // the frame loop drops the finished job at its next pump
    }

    [Fact]
    public void With_Threads_Cooperative_Can_Be_Requested_And_Errors_Fail_The_Job()
    {
        DataCoreFrameLoop.Drain();
        using var ctx = DataContext.Create();
        var w = SlicedWorkloads.Build(ctx).Single(x => x.Operator == "linear_regression");
        var job = ctx.Jobs.Run(w.Operator, w.Inputs, w.Parameters, new ExecutionOptions { Cooperative = true });
        Assert.False(job.Task.IsCompleted);
        while (!job.Task.IsCompleted) DataCoreFrameLoop.Pump(TimeSpan.FromMilliseconds(1));
        Assert.Equal(Golden["linear_regression"], SlicedWorkloads.Fingerprint(job.Task.Result));

        // A constant feature fails mid-run: the job fails with the operator's error.
        var t = ctx.Datasets.CreateTable("flat", Schema.Builder().Add("x", DataType.Float64).Add("y", DataType.Float64).Build());
        t.InsertMany(Enumerable.Range(0, 10).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["x"] = 1.0, ["y"] = (double)i }));
        var bad = ctx.Jobs.Run("linear_regression", new Dictionary<string, OperatorInput> { ["input"] = "flat" },
            new Dictionary<string, object> { ["target"] = "y", ["features"] = new[] { "x" } }, new ExecutionOptions { Cooperative = true });
        while (!bad.Task.IsCompleted) DataCoreFrameLoop.Pump(TimeSpan.FromMilliseconds(1));
        Assert.Equal(JobStatus.Failed, bad.Status);
        Assert.IsType<OperatorException>(bad.Error);
    }
}
