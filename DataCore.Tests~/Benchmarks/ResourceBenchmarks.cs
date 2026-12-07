using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Streaming;
using Xunit;
using Xunit.Abstractions;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Benchmarks;

/// <summary>
/// CHECKLIST 24-15 (资源管理, with numbers): large queries stream in bounded memory, continuous streams
/// keep bounded state and per-batch cost, frequent user operations stay inside the frame budget.
/// Thresholds are generous (CI machines vary); the printed figures are the benchmark.
/// </summary>
[CollectionDefinition("Benchmarks", DisableParallelization = true)]
public class BenchmarkCollection { }

[Collection("Benchmarks")]
public class ResourceBenchmarks
{
    private readonly ITestOutputHelper _out;
    public ResourceBenchmarks(ITestOutputHelper o) { _out = o; }
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    /// <summary>Five million generated rows: never all in memory.</summary>
    private sealed class Generated : IQuerySource
    {
        public string Name => "big";
        public Schema Schema { get; } = Schema.Builder().Add("id", DataType.Int64).Add("v", DataType.Float64).Add("tag", DataType.String).Build();
        public bool IsRemote => false;
        public IEnumerable<object[]> Scan(CancellationToken ct)
        {
            for (long i = 0; i < 5_000_000; i++) yield return new object[] { i, (double)(i % 1000), (i % 7).ToString() };
        }
    }

    private static long Managed() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return GC.GetTotalMemory(true); }

    [Fact]
    public void Large_Queries_Stream_And_Aggregate_In_Bounded_Memory()
    {
        using var ctx = DataContext.Create();
        ctx.Queries.RegisterSource(new Generated());
        long before = Managed();
        var sw = Stopwatch.StartNew();
        long seen = 0, peak = 0;
        foreach (var batch in ctx.Queries.Stream(Query.From("big").Where("v", Less, 500.0).Plan, batchSize: 4096).Batches())
        {
            seen += batch.Count;
            if (seen % (4096 * 100) == 0) peak = Math.Max(peak, GC.GetTotalMemory(false) - before);
        }
        _out.WriteLine($"streamed {seen:N0} of 5,000,000 rows in {sw.ElapsedMilliseconds} ms, peak +{peak / 1024 / 1024} MB");
        Assert.Equal(2_500_000, seen);
        Assert.True(peak < 200L * 1024 * 1024, $"streaming held {peak / 1024 / 1024} MB");                // materialized it would be ~2.5M rows × 3 boxed values

        sw.Restart();
        var agg = ctx.Queries.Execute(Query.From("big").GroupBy("tag").Aggregate(Agg.Count("id", "n"), Agg.Mean("v", "mean")).Plan);
        long after = Managed() - before;
        _out.WriteLine($"aggregated 5,000,000 rows into {agg.Count} groups in {sw.ElapsedMilliseconds} ms, retained +{after / 1024} KB");
        Assert.Equal(7, agg.Count);
        Assert.True(after < 50L * 1024 * 1024);
        // The result cap protects UI and memory when someone forgets a limit.
        Assert.Throws<QueryLimitException>(() => ctx.Queries.Execute(Query.From("big").Plan, options: new QueryOptions { MaxResultRows = 10_000 }));
    }

    [Fact]
    public void Columnar_Execution_Is_Faster_Than_Row_By_Row_And_Allocates_Less()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("facts", Schema.Builder().Key("id", DataType.Int64).Add("v", DataType.Float64).Add("q", DataType.Int64).Add("tag", DataType.String).Build());
        var tags = Enumerable.Range(0, 7).Select(i => "t" + i).ToArray();
        t.InsertMany(Enumerable.Range(0, 1_000_000).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = (long)i, ["v"] = (double)(i % 1000), ["q"] = (long)(i % 37), ["tag"] = tags[i % 7] }));
        var plan = Query.From("facts").Where(Query.Col("v") < 500.0 & Query.Col("q") > 3L)
            .GroupBy("tag").Aggregate(Agg.Count(), Agg.Sum("v", "sum"), Agg.Mean("q", "mean"), Agg.Max("v", "max")).Plan;

        (double Ms, long Bytes, QueryResult Result) Measure(bool columnar)
        {
            var options = new QueryOptions { Columnar = columnar };
            ctx.Queries.Execute(plan, options: options); // warm up
            var best = double.MaxValue; long bytes = long.MaxValue; QueryResult r = null;
            for (int i = 0; i < 3; i++)
            {
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                r = ctx.Queries.Execute(plan, options: options);
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
                bytes = Math.Min(bytes, GC.GetAllocatedBytesForCurrentThread() - a0);
            }
            return (best, bytes, r);
        }
        var row = Measure(false);
        var col = Measure(true);
        _out.WriteLine($"1,000,000-row filter + aggregate: row {row.Ms:0} ms / {row.Bytes / 1024 / 1024} MB allocated, columnar {col.Ms:0} ms / {col.Bytes / 1024 / 1024} MB allocated ({row.Ms / col.Ms:0.0}x faster)");
        Assert.Equal(row.Result.Count, col.Result.Count);
        for (int i = 0; i < row.Result.Count; i++) Assert.Equal(row.Result.Rows[i], col.Result.Rows[i]);
        Assert.True(row.Ms / col.Ms >= 3, $"columnar only {row.Ms / col.Ms:0.0}x faster");
        Assert.True(col.Bytes * 2 < row.Bytes, "columnar should allocate well under half as much");
        Assert.True(col.Bytes < 5L * 1_000_000, $"columnar allocated {col.Bytes / 1_000_000.0:0.0} bytes per row; it should be close to none"); // 9A-09
    }

    private sealed class GeneratedColumns : IColumnarQuerySource
    {
        public string Name => "bigcols";
        public Schema Schema { get; } = Schema.Builder().Add("id", DataType.Int64).Add("v", DataType.Float64).Add("tag", DataType.String).Build();
        public bool IsRemote => false;
        private static readonly string[] Tags = Enumerable.Range(0, 7).Select(i => i.ToString()).ToArray();
        public IEnumerable<ColumnBatch> ScanColumns(CancellationToken ct)
        {
            const int n = 4096;
            for (long start = 0; start < 5_000_000; start += n)
            {
                int m = (int)Math.Min(n, 5_000_000 - start);
                var ids = new long[m]; var vs = new double[m]; var tags = new string[m];
                for (int i = 0; i < m; i++) { long id = start + i; ids[i] = id; vs[i] = id % 1000; tags[i] = Tags[id % 7]; }
                yield return ColumnBatch.FromColumns(Schema, m, new Array[] { ids, vs, tags });
            }
        }
        public IEnumerable<object[]> Scan(CancellationToken ct)
        {
            for (long i = 0; i < 5_000_000; i++) yield return new object[] { i, (double)(i % 1000), Tags[i % 7] };
        }
    }

    [Fact]
    public void Five_Million_Rows_Filter_And_Aggregate_Faster_In_Columns()
    {
        using var ctx = DataContext.Create();
        ctx.Queries.RegisterSource(new GeneratedColumns());
        var plan = Query.From("bigcols").Where(Query.Col("v") < 500.0).GroupBy("tag").Aggregate(Agg.Count("id", "n"), Agg.Mean("v", "mean"), Agg.Max("id", "max")).Plan;
        (QueryResult R, double Ms) Best(bool columnar)
        {
            QueryResult r = null; double best = double.MaxValue;
            for (int i = 0; i < 2; i++) // best of two: the first run also pays for JIT compilation
            {
                var sw = Stopwatch.StartNew();
                r = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = columnar });
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            }
            return (r, best);
        }
        var (row, rowMs) = Best(false);
        var (col, colMs) = Best(true);
        _out.WriteLine($"5,000,000 rows filter + aggregate: row engine {rowMs:0} ms, columnar {colMs:0} ms ({rowMs / colMs:0.0}x)");
        Assert.Equal(7, col.Count);
        for (int i = 0; i < 7; i++) Assert.Equal(row.Rows[i], col.Rows[i]);
        Assert.True(rowMs / colMs >= 3, $"columnar only {rowMs / colMs:0.0}x faster");
    }

    [Fact]
    public void Sorting_Past_The_Budget_Keeps_Peak_Memory_Bounded()
    {
        long Peak(QueryOptions options)
        {
            using var ctx = DataContext.Create(new DataContextOptions { Platform = new AroAro.DataCore.Platform.DataPlatform(fileSystem: new AroAro.DataCore.Workspaces.InMemoryFileSystem()) });
            ctx.Queries.RegisterSource(new Generated());
            long before = Managed(), peak = 0, n = 0;
            foreach (var batch in ctx.Queries.Stream(Query.From("big").Where("v", Less, 100.0).OrderBy(new SortKey(Query.Col("tag")), new SortKey(Query.Col("id"), descending: true)).Plan, options: options, batchSize: 4096).Batches())
                if ((n += batch.Count) % (4096 * 25) == 0) peak = Math.Max(peak, Managed() - before);
            Assert.Equal(500_000, n);
            return peak;
        }
        long memory = Peak(new QueryOptions { MaxResultRows = long.MaxValue });
        long spilled = Peak(new QueryOptions { MaxResultRows = long.MaxValue, MemoryBudgetMB = 16 });
        _out.WriteLine($"sorting 500,000 of 5,000,000 rows: peak +{memory / 1024 / 1024} MB in memory, +{spilled / 1024 / 1024} MB with a 16 MB budget");
        Assert.True(spilled * 2 < memory, "spilling should hold well under half of what an in-memory sort holds");
    }

    [Fact]
    public void Continuous_Streams_Keep_Bounded_State_And_Constant_Cost_Per_Batch()
    {
        using var ctx = DataContext.Create();
        var s = ctx.Streams.Create("ticks", Schema.Builder().Add("sensor", DataType.String).Add(new Field("at", DataType.Timestamp).WithRole(FieldRoles.EventTime)).Add("v", DataType.Float64).Build(),
            new StreamOptions { EventTimeField = "at", MaxRows = 20_000, Capacity = 5_000 });
        var view = ctx.Views.Define("by_sensor", Query.From("ticks").GroupBy("sensor").Aggregate(Agg.Count("v", "n"), Agg.Max("v", "max")).Plan);
        using var sub = view.Subscribe(_ => { });
        var t0 = DateTimeOffset.UtcNow;
        var costs = new List<double>();
        for (int b = 0; b < 40; b++)
        {
            for (int i = 0; i < 2_500; i++) s.TryAppend(R(("sensor", "s" + i % 10), ("at", t0.AddMilliseconds(b * 2500 + i)), ("v", (double)i)));
            var sw = Stopwatch.StartNew();
            s.Process();
            _ = view.Result;
            costs.Add(sw.Elapsed.TotalMilliseconds);
        }
        _out.WriteLine($"100,000 events in 40 batches: first {costs.Take(5).Average():0.0} ms/batch, last {costs.Skip(35).Average():0.0} ms/batch, rows kept {ctx.Datasets.GetTable("ticks").Count:N0}");
        Assert.True(ctx.Datasets.GetTable("ticks").Count <= 20_000);                                    // retention bounds memory
        Assert.True(s.Stats.Pending <= 5_000);
        double Median(IEnumerable<double> xs) { var o = xs.OrderBy(x => x).ToList(); return o[o.Count / 2]; }
        // O(batch), not O(history): late batches cost about what early ones did (medians: robust to GC and JIT spikes).
        Assert.True(Median(costs.Skip(30)) < Math.Max(50, Median(costs.Skip(2).Take(10)) * 3), "per-batch cost grew with history");
    }

    [Fact]
    public void Main_Thread_Work_Respects_The_Frame_Budget()
    {
        DataCoreFrameLoop.Drain();
        int done = 0;
        for (int i = 0; i < 2_000; i++) DataCoreFrameLoop.Post(() => { Thread.SpinWait(20_000); Interlocked.Increment(ref done); });
        var budget = TimeSpan.FromMilliseconds(4);
        var frames = new List<double>();
        while (DataCoreFrameLoop.Pending > 0 && frames.Count < 10_000)
        {
            DataCoreFrameLoop.Pump(budget);
            frames.Add(DataCoreFrameLoop.LastFrameTime.TotalMilliseconds);
        }
        double p95 = frames.OrderBy(x => x).ElementAt((int)(frames.Count * 0.95));
        _out.WriteLine($"2,000 callbacks over {frames.Count} frames; frame p95 {p95:0.00} ms, max {frames.Max():0.00} ms (budget 4 ms)");
        Assert.Equal(2_000, done);
        Assert.True(frames.Count > 1, "all work ran in one frame");
        Assert.True(p95 < 4 + 10, $"frames overran the budget: p95 {p95} ms");                    // budget + at most one slice
    }

    [Fact]
    public void Frequent_Interaction_Recomputes_Only_What_Is_Needed()
    {
        using var ctx = DataContext.Create();
        var t = ctx.Datasets.CreateTable("items", Schema.Builder().Key("id", DataType.Int32).Add("group", DataType.String).Add("v", DataType.Float64).Build());
        t.InsertMany(Enumerable.Range(0, 50_000).Select(i => (IDictionary<string, object>)R(("id", i), ("group", "g" + i % 50), ("v", (double)i))));
        var sel = ctx.Selections.Create("brush");
        var view = ctx.Views.Define("brushed", Query.From("items").WhereIn("group", sel).GroupBy("group").Aggregate(Agg.Sum("v", "total")).Plan);
        using var sub = view.Subscribe(_ => { });
        long before = Managed();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 300; i++) sel.SetIds(new object[] { "g" + i % 50 }, source: "pointer");       // a pointer dragging over groups
        _ = view.Result;
        var elapsed = sw.Elapsed;
        long grown = Managed() - before;
        var stats = ctx.Diagnostics.Views().Single(v => v.Name == "brushed");
        _out.WriteLine($"300 selection changes in {elapsed.TotalMilliseconds:0} ms; {stats.ComputeCount} recomputes; memory +{grown / 1024} KB");
        Assert.True(stats.ComputeCount < 300, "every change recomputed eagerly");                        // lazy/coalesced: only when read
        Assert.True(grown < 20L * 1024 * 1024);
        Assert.Equal(1, view.Result.Count);
    }
}
