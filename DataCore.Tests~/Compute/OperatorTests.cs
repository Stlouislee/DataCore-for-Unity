using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Algorithms;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using Xunit;

namespace DataCore.Tests.Compute;

/// <summary>CHECKLIST P4 (operators): 4-13, 4-15, 7.3-01…08, 7.3-14, 17.2-04, 17.2-06, 19-07, 20-04, 24-09.</summary>
public class OperatorTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static Dictionary<string, OperatorInput> In(params (string, OperatorInput)[] i) => i.ToDictionary(x => x.Item1, x => x.Item2);
    private static Dictionary<string, object> P(params (string, object)[] p) => p.ToDictionary(x => x.Item1, x => x.Item2);

    public OperatorTests()
    {
        var t = _ctx.Datasets.CreateTable("m", Schema.Builder().Key("id", DataType.Int32).Add("g", DataType.String).Add("x", DataType.Float64).Add("y", DataType.Float64).Add("name", DataType.String).Build());
        t.InsertMany(new[]
        {
            R(("id", 1), ("g", "a"), ("x", 1.0), ("y", 3.0), ("name", "  Alpha  Beta ")),
            R(("id", 2), ("g", "a"), ("x", 2.0), ("y", 5.0), ("name", "x")),
            R(("id", 3), ("g", "b"), ("x", 3.0), ("y", 7.0), ("name", "x")),
            R(("id", 4), ("g", "b"), ("x", null), ("y", 9.0), ("name", "   ")),
            R(("id", 5), ("g", "b"), ("x", 5.0), ("y", 11.0), ("name", "x")),
        }.Cast<IDictionary<string, object>>());
        var g = _ctx.Datasets.CreateGraph("net", edgeProperties: Schema.Builder().Add("w", DataType.Float64).Build());
        foreach (var n in new[] { "a", "b", "c", "d", "e" }) g.AddNode(n);
        g.AddEdge("a", "b", null, R(("w", 1.0))); g.AddEdge("b", "c", null, R(("w", 1.0))); g.AddEdge("a", "c", null, R(("w", 5.0)));
        g.AddEdge("c", "a", null, R(("w", 1.0)));
        g.AddEdge("d", "e", null, R(("w", 1.0)));
    }

    public void Dispose() => _ctx.Dispose();

    private OperatorResult Run(string op, string input, params (string, object)[] p) => _ctx.Jobs.RunAndWait(op, In((op is "pagerank" or "degree_centrality" or "betweenness_centrality" or "connected_components" or "label_propagation" or "shortest_paths" ? "graph" : "input", input)), P(p));

    [Fact]
    public void Operators_Describe_Themselves_And_Are_Discoverable()
    {
        var list = _ctx.Operators.List();
        Assert.True(list.Count >= 15);
        var pr = _ctx.Operators["pagerank"].Descriptor;
        Assert.Equal(PortKind.Graph, pr.Inputs.Single().Kind);
        Assert.True(pr.Deterministic);
        Assert.False(pr.HasSideEffects);
        Assert.Contains("managed", pr.Backends);
        var json = pr.ToJson().ToString();
        Assert.Contains("\"damping\"", json);
        Assert.Contains(_ctx.Catalog.Search(new CatalogQuery { Kind = ResourceKinds.Operator, Tag = "statistics" }), e => e.Name == "t_test");
        Assert.Contains(_ctx.Extensions.For(ExtensionPoints.Operator), e => e.Descriptor.Name == "normalize");
    }

    [Fact]
    public void Invalid_Inputs_And_Parameters_Are_Rejected_Before_Running()
    {
        Assert.Throws<OperatorException>(() => _ctx.Jobs.Run("normalize", In(("input", "m")), P(("fields", new[] { "nope" }))));
        Assert.Throws<OperatorException>(() => _ctx.Jobs.Run("normalize", In(("input", "m")), P(("fields", new[] { "x" }), ("method", "log"))));
        Assert.Throws<OperatorException>(() => _ctx.Jobs.Run("normalize", In(("input", "m")), P(("fieldz", new[] { "x" }))));
        Assert.Throws<OperatorException>(() => _ctx.Jobs.Run("pagerank", In(("graph", "m"))));      // a table is not a graph
        Assert.Throws<ResourceNotFoundException>(() => _ctx.Jobs.Run("no_such_operator", In()));
    }

    // ── Data processing (7.3-06) ─────────────────────────────────

    [Fact]
    public void Data_Processing_Operators()
    {
        var dedup = Run("deduplicate", "m", ("keys", new[] { "g" })).Table("output");
        Assert.Equal(new object[] { 1, 3 }, dedup.Column("id"));

        var filled = Run("fill_missing", "m", ("field", "x"), ("strategy", "mean")).Table("output");
        Assert.Equal(2.75, filled[3, "x"]);
        var fwd = Run("fill_missing", "m", ("field", "x"), ("strategy", "forward")).Table("output");
        Assert.Equal(3.0, fwd[3, "x"]);

        var mm = Run("normalize", "m", ("fields", new[] { "y" })).Table("output");
        Assert.Equal(new object[] { 0.0, 0.25, 0.5, 0.75, 1.0 }, mm.Column("y"));
        var z = Run("normalize", "m", ("fields", new[] { "y" }), ("method", "zscore")).Table("output");
        Assert.Equal(0.0, (double)z[2, "y"], 12);

        var oh = Run("one_hot", "m", ("field", "g"), ("categories", new[] { "a", "b" })).Table("output");
        Assert.Equal(new object[] { true, true, false, false, false }, oh.Column("g_a"));

        var clean = Run("clean_text", "m", ("fields", new[] { "name" }), ("lower", true)).Table("output");
        Assert.Equal("alpha beta", clean[0, "name"]);
        Assert.Null(clean[3, "name"]);
    }

    // ── Statistics (7.3-07) ──────────────────────────────────────

    [Fact]
    public void Statistics_Operators_Match_Known_Values()
    {
        var d = Run("describe", "m").Table("output");
        int y = d.Rows.ToList().FindIndex(r => (string)r[0] == "y");
        Assert.Equal(7.0, d[y, "mean"]);
        Assert.Equal(Math.Sqrt(10), (double)d[y, "std"], 12);
        Assert.Equal(7.0, d[y, "median"]);
        Assert.Equal(1L, d[d.Rows.ToList().FindIndex(r => (string)r[0] == "x"), "missing"]);

        var corr = Run("correlation", "m", ("fields", new[] { "x", "y" })).Table("output");
        Assert.Equal(1.0, (double)corr.Rows.Single(r => (string)r[0] == "x" && (string)r[1] == "y")[2], 12); // y = 2x + 1

        var reg = Run("linear_regression", "m", ("target", "y"), ("features", new[] { "x" }));
        Assert.Equal(1.0, (double)reg.Table("coefficients")[0, "coefficient"], 9);
        Assert.Equal(2.0, (double)reg.Table("coefficients")[1, "coefficient"], 9);
        Assert.Equal(1.0, (double)reg.Metrics["r2"], 12);

        var tt = Run("t_test", "m", ("field", "y"), ("group", "g"), ("a", "a"), ("b", "b")).Table("output");
        Assert.True((double)tt[0, "t"] < 0);
        double p = (double)tt[0, "p_value"];
        // Reference (scipy.stats.ttest_ind(equal_var=False)) of {3,5} vs {7,9,11}.
        Assert.Equal(-3.273268353539886, (double)tt[0, "t"], 9);
        Assert.Equal(2.8823529411764697, (double)tt[0, "df"], 9);
        Assert.Equal(0.049416256862577515, p, 6);
    }

    // ── Graph analytics (7.3-08) ─────────────────────────────────

    [Fact]
    public void Graph_Operators()
    {
        var pr = Run("pagerank", "net").Table("scores");
        Assert.Equal(1.0, pr.Column("pagerank").Sum(v => (double)v), 9);
        var byNode = pr.Rows.ToDictionary(r => (string)r[0], r => (double)r[1]);
        Assert.True(byNode["c"] > byNode["b"]);
        Assert.True(byNode["e"] > byNode["d"]);

        var deg = Run("degree_centrality", "net").Table("scores");
        Assert.Equal(2L, deg.Rows.Single(r => (string)r[0] == "a")[2]);

        var btw = Run("betweenness_centrality", "net").Table("scores").Rows.ToDictionary(r => (string)r[0], r => (double)r[1]);
        Assert.Equal(1.0, btw["a"], 9);   // c→b only via a
        Assert.Equal(1.0, btw["c"], 9);   // b→a only via c
        Assert.Equal(0.0, btw["b"], 9);   // a→c is direct
        Assert.Equal(0.0, btw["d"], 9);

        var cc = Run("connected_components", "net");
        Assert.Equal(2L, cc.Metrics["count"]);

        var comm1 = _ctx.Jobs.RunAndWait("label_propagation", In(("graph", "net")), null, new ExecutionOptions { Seed = 7 }).Table("communities");
        var comm2 = _ctx.Jobs.RunAndWait("label_propagation", In(("graph", "net")), null, new ExecutionOptions { Seed = 7 }).Table("communities");
        Assert.Equal(comm1.Column("community"), comm2.Column("community")); // reproducible with a seed

        var sp = Run("shortest_paths", "net", ("source", "a"), ("weight", "w")).Table("distances").Rows.ToDictionary(r => (string)r[0], r => (double)r[1]);
        Assert.Equal(2.0, sp["c"]);
        Assert.False(sp.ContainsKey("d"));
    }

    // ── Jobs (4-15) ──────────────────────────────────────────────

    [Fact]
    public void Jobs_Report_Status_Progress_And_Can_Be_Cancelled()
    {
        _ctx.Operators.Register(new SlowOperator());
        var job = _ctx.Jobs.Run("slow", In(), P(("ms", 5000L)));
        var states = new ConcurrentQueue<JobStatus>();
        job.Changed += j => states.Enqueue(j.Status);
        SpinWait.SpinUntil(() => job.Progress > 0, 5000);
        Assert.Equal(JobStatus.Running, job.Status);
        job.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => job.Task.GetAwaiter().GetResult());
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Same(job, _ctx.Jobs.Get(job.Id));

        var timed = _ctx.Jobs.Run("slow", In(), P(("ms", 5000L)), new ExecutionOptions { Timeout = TimeSpan.FromMilliseconds(50) });
        Assert.ThrowsAny<OperationCanceledException>(() => timed.Task.GetAwaiter().GetResult());

        var ok = _ctx.Jobs.Run("slow", In(), P(("ms", 1L)));
        ok.Wait(TimeSpan.FromSeconds(5));
        Assert.Equal(JobStatus.Succeeded, ok.Status);
        Assert.Equal(1.0, ok.Progress);
    }

    private sealed class SlowOperator : OperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "slow", Outputs = new[] { new PortDescriptor("done", PortKind.Scalar) },
            Parameters = new[] { new OperatorParameter("ms", DataType.Int64, required: true) }
        };

        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            long ms = c.Param<long>("ms");
            for (long i = 0; i < ms; i += 10)
            {
                ct.ThrowIfCancellationRequested();
                c.Report((double)i / ms);
                Thread.Sleep(10);
            }
            return new OperatorResult(new Dictionary<string, OperatorValue> { ["done"] = OperatorValue.OfScalar(true) });
        }
    }

    // ── Backends and policy (17.2-04, 17.2-06, 19-07) ────────────

    [Fact]
    public void Backend_Selection_Never_Silently_Changes_Where_Data_Goes()
    {
        _ctx.Operators.Register(new RemoteCapableOperator());
        // Only a remote backend is available for this operator: refused without permission.
        var ex = Assert.Throws<CapabilityNotSupportedException>(() => _ctx.Jobs.Run("remote_only", In(("input", "m"))));
        Assert.Contains("remote", ex.Message);
        Assert.Throws<CapabilityNotSupportedException>(() => _ctx.Jobs.Run("normalize", In(("input", "m")), P(("fields", new[] { "x" })),
            new ExecutionOptions { PreferredBackend = BackendPreference.Gpu }));        // no GPU kernel: refuse, do not fall back
        Assert.Throws<CapabilityNotSupportedException>(() => _ctx.Jobs.Run("betweenness_centrality", In(("graph", "net")), null,
            new ExecutionOptions { MemoryBudgetMB = 0 }));
        _ctx.Operators.Register(new WritesFiles());
        Assert.Throws<CapabilityNotSupportedException>(() => _ctx.Jobs.Run("writes_files", In(("input", "m"))));
        Assert.Equal("managed", _ctx.Jobs.Run("writes_files", In(("input", "m")), null, new ExecutionOptions { AllowSideEffects = true }).Backend);

        using var remoteCtx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(compute: new[] { new RemoteCompute() }) });
        remoteCtx.Datasets.CreateTable("m", Schema.Builder().Key("id", DataType.Int32).Build());
        remoteCtx.Operators.Register(new RemoteCapableOperator());
        Assert.Throws<CapabilityNotSupportedException>(() => remoteCtx.Jobs.Run("remote_only", In(("input", "m"))));
        var job = remoteCtx.Jobs.Run("remote_only", In(("input", "m")), null, new ExecutionOptions { AllowRemoteExecution = true });
        Assert.Equal("remote:cloud", job.Backend);
    }

    private sealed class RemoteCompute : IComputeProvider { public string Name => "remote:cloud"; public bool IsRemote => true; }

    private sealed class RemoteCapableOperator : OperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "remote_only", Backends = new[] { "remote:cloud" }, Inputs = new[] { new PortDescriptor("input", PortKind.Table) },
            Outputs = new[] { new PortDescriptor("output", PortKind.Table) }
        };
        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct) => OperatorResult.Single("output", c.Table("input"));
    }

    private sealed class WritesFiles : OperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "writes_files", HasSideEffects = true, Inputs = new[] { new PortDescriptor("input", PortKind.Table) }, Outputs = new[] { new PortDescriptor("output", PortKind.Table, optional: true) }
        };
        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct) => new OperatorResult(new Dictionary<string, OperatorValue>());
    }

    // ── Composition (7.3-02, 7.3-05, 24-09) ──────────────────────

    [Fact]
    public void Third_Party_Multi_Input_Multi_Output_Operators_Compose_In_Views()
    {
        _ctx.Operators.Register(new SplitByThreshold());
        var other = _ctx.Datasets.CreateTable("thresholds", Schema.Builder().Key("k", DataType.String).Add("v", DataType.Float64).Build());
        other.Insert(R(("k", "t"), ("v", 6.0)));

        var multi = _ctx.Jobs.RunAndWait("split", In(("data", "m"), ("threshold", "thresholds")), P(("field", "y")));
        Assert.Equal(2, multi.Table("low").Count);
        Assert.Equal(3, multi.Table("high").Count);

        // Inside a plan: operator output feeds a query, and the view follows both inputs.
        var plan = Query.Of(new ComputeNode("split", new Dictionary<string, PlanNode> { ["data"] = new ScanNode("m"), ["threshold"] = new ScanNode("thresholds") },
            JsonNode.Object().Set("field", "y"), "high")).Aggregate(Agg.Count("n")).Plan;
        Assert.Equal(PlanNode.Parse(plan.ToJsonText()).ToJsonText(), plan.ToJsonText());
        var view = _ctx.Views.Define("high-count", plan);
        Assert.Equal(3L, view.Result[0, "n"]);
        other.Patch("t", R(("v", 8.0)));
        Assert.Equal(2L, view.Result[0, "n"]);
        Assert.Contains("dataset:thresholds", view.Dependencies);

        var pagerankTop = _ctx.Queries.Execute(Query.Of(new ComputeNode("pagerank", new Dictionary<string, PlanNode> { ["graph"] = new ScanNode("net") }, JsonNode.Object()))
            .OrderByDescending("pagerank").Limit(1));
        Assert.Equal("c", pagerankTop[0, "node_id"]);
    }

    /// <summary>Two inputs, two outputs: rows below / at-or-above a threshold read from another table.</summary>
    private sealed class SplitByThreshold : OperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "split", Domain = "custom",
            Inputs = new[] { new PortDescriptor("data", PortKind.Table), new PortDescriptor("threshold", PortKind.Table) },
            Outputs = new[] { new PortDescriptor("low", PortKind.Table), new PortDescriptor("high", PortKind.Table) },
            Parameters = new[] { new OperatorParameter("field", DataType.String, required: true) }
        };

        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            var data = c.Table("data");
            double t = (double)c.Table("threshold").Rows[0][1];
            int f = data.Index(c.Param<string>("field"));
            return new OperatorResult(new Dictionary<string, OperatorValue>
            {
                ["low"] = OperatorValue.Of(new RowSet(data.Schema, data.Rows.Where(r => (double)r[f] < t).ToList())),
                ["high"] = OperatorValue.Of(new RowSet(data.Schema, data.Rows.Where(r => (double)r[f] >= t).ToList()))
            });
        }

        public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p) => s["data"];
    }

    [Fact]
    public void Results_Can_Be_Materialized_As_Datasets()
    {
        var r = Run("normalize", "m", ("fields", new[] { "x" }));
        var t = _ctx.Jobs.Materialize(r, "output", "m_normalized", "x rescaled to [0,1]");
        Assert.Equal(5, t.Count);
        Assert.Equal(DataType.Float64, t.Schema["x"].Type);
        Assert.NotNull(_ctx.Catalog.Find(ResourceKinds.Dataset, "m_normalized"));
    }

    // ── Legacy algorithms (7.3-04) ───────────────────────────────

    [Fact]
    public void Legacy_Algorithms_Run_As_Operators()
    {
        _ctx.Operators.Register(new LegacyAlgorithmOperator(AlgorithmRegistry.Default.Get("MinMaxNormalize")));
        var d = _ctx.Operators["legacy.MinMaxNormalize"].Descriptor;
        Assert.Contains(d.Parameters, p => p.Name == "columns");
        var r = _ctx.Jobs.RunAndWait("legacy.MinMaxNormalize", In(("input", Query.From("m").Select("id", "y"))), P(("columns", new[] { "y" })));
        Assert.Equal(new object[] { 0.0, 0.25, 0.5, 0.75, 1.0 }, r.Table("output").Column("y"));
    }

    // ── SPEC §17.2 example, as written (17.2-06) ─────────────────

    [Fact]
    public async Task Spec_17_2_Example_Runs()
    {
        var graph = _ctx.Datasets.GetGraph("net");
        var result = await _ctx.Compute.ExecuteAsync(
            operatorId: "community-detection",
            input: graph,
            options: new ExecutionOptions
            {
                PreferredBackend = BackendPreference.Auto,
                MemoryBudgetMB = 256,
                AllowRemoteExecution = false
            }
        );
        Assert.Equal(5, result.Table("communities").Count);
        await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => _ctx.Compute.ExecuteAsync("pagerank", graph,
            new ExecutionOptions { PreferredBackend = BackendPreference.Gpu }));
        var multi = await _ctx.Compute.ExecuteAsync("correlation", Query.From("m"), parameters: P(("fields", new[] { "x", "y" })));
        Assert.Equal(3, multi.Table("output").Count);
        _ctx.Operators.Alias("rank", "pagerank");
        Assert.Same(_ctx.Operators["pagerank"], _ctx.Operators["rank"]);
    }

    [Fact]
    public void Sample_Datasets_Load_Through_The_Extension_Registry()
    {
        Assert.Contains(_ctx.Extensions.For(ExtensionPoints.SampleDataset), e => e.Descriptor.Name == "anscombe");
        var a = (DataTable)_ctx.Samples.Load("anscombe").Single();
        Assert.Equal(44, a.Count);
        // Same regression line for every series: y ≈ 3 + 0.5 x
        var reg = _ctx.Jobs.RunAndWait("linear_regression", In(("input", Query.From("anscombe").Where("series", CompareOp.Equal, "IV"))),
            P(("target", "y"), ("features", new[] { "x" })));
        Assert.Equal(3.0, (double)reg.Table("coefficients")[0, "coefficient"], 2);
        Assert.Equal(0.5, (double)reg.Table("coefficients")[1, "coefficient"], 2);
        Assert.Throws<InvalidOperationException>(() => _ctx.Samples.Load("anscombe"));

        var net = _ctx.Samples.Load("sensor-network");
        Assert.Equal(3, net.Count);
        Assert.Equal(12 * 7 * 24, ((DataTable)_ctx.Datasets["sample_readings"]).Count);
        Assert.Equal(1L, _ctx.Jobs.RunAndWait("connected_components", In(("graph", "sample_feeds"))).Metrics["count"]); // M03→M08 joins the two lines
    }
}
