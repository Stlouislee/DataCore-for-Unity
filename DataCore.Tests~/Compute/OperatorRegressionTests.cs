using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Agent;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using Xunit;

namespace DataCore.Tests.Compute;

/// <summary>
/// Review probes for PR #173 (P4). Each test asserts the CORRECT behaviour; a failing probe
/// confirms a bug.
/// </summary>
public class OperatorRegressionTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static Dictionary<string, OperatorInput> In(params (string, OperatorInput)[] i) => i.ToDictionary(x => x.Item1, x => x.Item2);
    private static Dictionary<string, object> P(params (string, object)[] p) => p.ToDictionary(x => x.Item1, x => x.Item2);
    private static JsonNode J(string json) => JsonNode.Parse(json);

    public OperatorRegressionTests()
    {
        var t = _ctx.Datasets.CreateTable("m", Schema.Builder().Key("id", DataType.Int32).Add("g", DataType.String).Add("x", DataType.Float64).Add("y", DataType.Float64).Build());
        t.InsertMany(new[]
        {
            R(("id", 1), ("g", "a"), ("x", 1.0), ("y", 3.0)),
            R(("id", 2), ("g", "a"), ("x", 2.0), ("y", 5.0)),
            R(("id", 3), ("g", "b"), ("x", 3.0), ("y", 7.0)),
            R(("id", 4), ("g", "b"), ("x", null), ("y", 9.0)),
            R(("id", 5), ("g", "b"), ("x", 5.0), ("y", 11.0)),
        }.Cast<IDictionary<string, object>>());
        var g = _ctx.Datasets.CreateGraph("net");
        foreach (var n in new[] { "a", "b", "c" }) g.AddNode(n);
        g.AddEdge("a", "b"); g.AddEdge("b", "c");
    }

    public void Dispose() => _ctx.Dispose();

    // ── Test operators ───────────────────────────────────────────

    /// <summary>Has side effects (counts its runs as the "effect").</summary>
    private sealed class SideEffectOp : OperatorBase
    {
        public static int Runs;
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "side_effect", HasSideEffects = true,
            Inputs = new[] { new PortDescriptor("input", PortKind.Table) }, Outputs = new[] { new PortDescriptor("output", PortKind.Table) }
        };
        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct) { Interlocked.Increment(ref Runs); return OperatorResult.Single("output", c.Table("input")); }
        public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p) => s["input"];
    }

    /// <summary>Only offers a remote backend.</summary>
    private sealed class RemoteOnlyOp : OperatorBase
    {
        public static string LastBackend;
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "remote_only", Backends = new[] { "remote:cloud" },
            Inputs = new[] { new PortDescriptor("input", PortKind.Table) }, Outputs = new[] { new PortDescriptor("output", PortKind.Table) }
        };
        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct) { LastBackend = c.Backend; return OperatorResult.Single("output", c.Table("input")); }
        public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p) => s["input"];
    }

    /// <summary>Pure, counts runs (to see whether Explain/Validate execute it).</summary>
    private sealed class CountingOp : OperatorBase
    {
        public int Runs;
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "counting", Inputs = new[] { new PortDescriptor("input", PortKind.Table) }, Outputs = new[] { new PortDescriptor("output", PortKind.Table) }
        };
        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct) { Interlocked.Increment(ref Runs); return OperatorResult.Single("output", c.Table("input")); }
        public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p) => s["input"];
    }

    private static ComputeNode Compute(string op, string input, string port = "input", JsonNode parameters = null)
        => new ComputeNode(op, new Dictionary<string, PlanNode> { [port] = new ScanNode(input) }, parameters ?? JsonNode.Object());

    // ── Policy enforcement for operators inside plans (17.2-04, 19-07, §19) ─────

    [Fact]
    public void Probe_ComputeNode_Refuses_SideEffect_Operator_Without_Permission()
    {
        _ctx.Operators.Register(new SideEffectOp());
        int before = SideEffectOp.Runs;
        // Jobs.Run refuses it; a query must not be a way around that.
        Assert.Throws<CapabilityNotSupportedException>(() => _ctx.Jobs.Run("side_effect", In(("input", "m"))));
        Assert.ThrowsAny<DataCoreException>(() => _ctx.Queries.Execute(Compute("side_effect", "m")));
        Assert.Equal(before, SideEffectOp.Runs);
    }

    [Fact]
    public void Probe_ComputeNode_Does_Not_Run_Remote_Only_Operator_Locally_Without_Permission()
    {
        _ctx.Operators.Register(new RemoteOnlyOp());
        RemoteOnlyOp.LastBackend = null;
        Assert.Throws<CapabilityNotSupportedException>(() => _ctx.Jobs.Run("remote_only", In(("input", "m"))));
        try { _ctx.Queries.Execute(Compute("remote_only", "m")); } catch (DataCoreException) { }
        Assert.Null(RemoteOnlyOp.LastBackend); // must not have run (and certainly not on a "managed" backend it does not declare)
    }

    [Fact]
    public void Probe_Agent_ReadOnly_Toolbox_Cannot_Run_Operators_Through_Execute_Query()
    {
        _ctx.Operators.Register(new SideEffectOp());
        int before = SideEffectOp.Runs;
        var readOnly = new AgentToolbox(_ctx, new AgentToolOptions { AllowInteraction = false });
        Assert.DoesNotContain(readOnly.Tools, t => t.Name == "run_operator");
        var plan = Compute("side_effect", "m").ToJson().ToJson();
        var reply = J(readOnly.InvokeJson("execute_query", "{\"plan\":" + plan + "}"));
        Assert.False(reply["ok"].AsBoolean());
        Assert.Equal(before, SideEffectOp.Runs);
    }

    // ── Explain / Validate do not execute; Validate catches bad operator params ─────

    [Fact]
    public void Probe_Explain_And_Validate_Do_Not_Run_The_Operator()
    {
        var op = new CountingOp();
        _ctx.Operators.Register(op);
        _ctx.Queries.Validate(Compute("counting", "m"));
        _ctx.Queries.Explain(Compute("counting", "m"));
        Assert.Equal(0, op.Runs);
    }

    [Fact]
    public void Probe_Validate_Rejects_Compute_Node_Naming_A_Missing_Field()
    {
        var plan = Compute("normalize", "m", parameters: JsonNode.Object().Set("fields", JsonNode.Array(new[] { JsonNode.From("nope") })));
        Assert.Throws<QueryValidationException>(() => _ctx.Queries.Validate(plan));
    }

    // ── Views over operators react to graph changes ─────

    [Fact]
    public void Probe_View_Over_Graph_Operator_Follows_Graph_Changes()
    {
        var view = _ctx.Views.Define("pr", Query.Of(new ComputeNode("pagerank", new Dictionary<string, PlanNode> { ["graph"] = new ScanNode("net") }, JsonNode.Object())).Plan);
        Assert.Equal(3, view.Result.Count);
        _ctx.Datasets.GetGraph("net").AddNode("d");
        Assert.Equal(4, view.Result.Count);
    }

    // ── Views as operator inputs (documented: "dataset, view or dataset name") ─────

    [Fact]
    public void Probe_Compute_Facade_Accepts_A_View_As_Input()
    {
        var v = _ctx.Views.Define("m_view", Query.From("m").Plan);
        var r = _ctx.Compute.ExecuteAsync("describe", v).GetAwaiter().GetResult();
        Assert.True(r.Table("output").Count > 0);
    }

    [Fact]
    public void Probe_Agent_Run_Operator_Accepts_A_View_Name()
    {
        _ctx.Views.Define("m_view", Query.From("m").Plan);
        var tb = new AgentToolbox(_ctx);
        var reply = J(tb.InvokeJson("run_operator", "{\"operator\":\"describe\",\"inputs\":{\"input\":\"m_view\"}}"));
        Assert.True(reply["ok"].AsBoolean(), reply.ToJson());
        Assert.Equal("succeeded", reply["result"]["status"].AsString());
    }

    // ── Numeric correctness ─────

    [Fact]
    public void Probe_LinearRegression_Is_Accurate_With_Large_Offsets()
    {
        // y = 2x + 1 exactly, x around 1e6. numpy.polyfit gives slope 2, intercept 1.
        var t = _ctx.Datasets.CreateTable("big", Schema.Builder().Key("id", DataType.Int32).Add("x", DataType.Float64).Add("y", DataType.Float64).Build());
        for (int i = 0; i < 10; i++) t.Insert(R(("id", i), ("x", 1e6 + i), ("y", 2 * (1e6 + i) + 1)));
        var c = _ctx.Jobs.RunAndWait("linear_regression", In(("input", "big")), P(("target", "y"), ("features", new[] { "x" }))).Table("coefficients");
        Assert.Equal(2.0, (double)c[1, "coefficient"], 6);
        Assert.Equal(1.0, (double)c[0, "coefficient"], 3);
    }

    [Fact]
    public void Probe_LinearRegression_Works_On_Small_Scale_Features()
    {
        // x in micro-units: y = 1e7 x. Not collinear; numpy.polyfit gives slope 1e7, intercept 0.
        var t = _ctx.Datasets.CreateTable("small", Schema.Builder().Key("id", DataType.Int32).Add("x", DataType.Float64).Add("y", DataType.Float64).Build());
        for (int i = 0; i < 10; i++) t.Insert(R(("id", i), ("x", i * 1e-7), ("y", (double)i)));
        var c = _ctx.Jobs.RunAndWait("linear_regression", In(("input", "small")), P(("target", "y"), ("features", new[] { "x" }))).Table("coefficients");
        Assert.Equal(1e7, (double)c[1, "coefficient"], 0);
    }

    // ── Operator parameter / input edge cases ─────

    [Fact]
    public void Probe_Normalize_Duplicate_Field_Is_Not_Applied_Twice()
    {
        var once = _ctx.Jobs.RunAndWait("normalize", In(("input", "m")), P(("fields", new[] { "y" }))).Table("output").Column("y").ToList();
        var twice = _ctx.Jobs.RunAndWait("normalize", In(("input", "m")), P(("fields", new[] { "y", "y" }))).Table("output").Column("y").ToList();
        Assert.Equal(once, twice);
    }

    [Fact]
    public void Probe_OneHot_Output_Rows_Match_Schema_When_A_Category_Field_Already_Exists()
    {
        var t = _ctx.Datasets.CreateTable("c", Schema.Builder().Key("id", DataType.Int32).Add("g", DataType.String).Add("g_a", DataType.String).Build());
        t.Insert(R(("id", 1), ("g", "a"), ("g_a", "old")));
        try
        {
            var r = _ctx.Jobs.RunAndWait("one_hot", In(("input", "c")), P(("field", "g"), ("categories", new[] { "a" }))).Table("output");
            Assert.All(r.Rows, row => Assert.Equal(r.Schema.Fields.Count, row.Length));
            Assert.Equal(true, r[0, "g_a"]);
        }
        catch (OperatorException) { /* refusing the collision is also correct */ }
    }

    [Fact]
    public void Probe_Normalize_Output_Keeps_The_Primary_Key()
    {
        // Query result schemas never carry keys; the operator's own output schema keeps them, and the roles that carry identity.
        var input = Schema.Builder().Add(new Field("id", DataType.Int32, false).WithRole(FieldRoles.EntityId)).Add("y", DataType.Int32).PrimaryKey("id").Build();
        var s = _ctx.Operators["normalize"].OutputSchema("output", new Dictionary<string, Schema> { ["input"] = input },
            OperatorRegistry.BindParameters(_ctx.Operators["normalize"].Descriptor, new Dictionary<string, object> { ["fields"] = new List<object> { "y" }.AsReadOnly() }));
        Assert.Equal(new[] { "id" }, s.PrimaryKey);
        Assert.True(s["id"].HasRole(FieldRoles.EntityId));
        Assert.Equal(DataType.Float64, s["y"].Type);
    }

    [Fact]
    public void Probe_Correlation_Rejects_Non_Numeric_Field_Before_Running()
    {
        Assert.Throws<OperatorException>(() => _ctx.Jobs.Run("correlation", In(("input", "m")), P(("fields", new[] { "g", "y" }))));
    }

    [Fact]
    public void Probe_FillMissing_Value_Strategy_Requires_A_Value()
    {
        Assert.Throws<OperatorException>(() => _ctx.Jobs.Run("fill_missing", In(("input", "m")), P(("field", "x"))));
    }

    [Fact]
    public void Probe_Alias_Of_An_Alias_Resolves()
    {
        _ctx.Operators.Alias("rank2", "centrality"); // centrality is itself an alias of pagerank
        Assert.True(_ctx.Operators.TryGet("rank2", out var op));
        Assert.Same(_ctx.Operators["pagerank"], op);
    }

    // ── Agent / MCP robustness ─────

    [Fact]
    public void Probe_InvokeJson_Never_Throws_For_Bad_Arguments()
    {
        var tb = new AgentToolbox(_ctx);
        var reply = tb.InvokeJson("run_operator", "{\"operator\":\"describe\",\"inputs\":{\"input\":\"m\"},\"timeout_ms\":9223372036854775807}");
        Assert.NotNull(reply);
    }

    [Fact]
    public void Probe_Mcp_Returns_An_Error_For_Non_Object_Params()
    {
        var mcp = new McpServer(new AgentToolbox(_ctx));
        string reply = mcp.Handle("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":[1]}");
        Assert.Equal(-32602L, J(reply)["error"]["code"].AsInt64());
    }

    [Fact]
    public void Probe_Mcp_Stdio_Loop_Survives_A_Bad_Message()
    {
        var mcp = new McpServer(new AgentToolbox(_ctx));
        var input = new System.IO.StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":[1]}\n{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}\n");
        var output = new System.IO.StringWriter();
        mcp.Run(input, output);
        Assert.Contains("\"id\":2", output.ToString());
    }

    // ── Memory budget is checked before the input is materialized ─────

    [Fact]
    public void Probe_Memory_Budget_Is_Checked_Before_Reading_The_Input()
    {
        // The input is a query whose execution is observable (a counting operator); budget 0 must refuse before reading it.
        var op = new CountingOp();
        _ctx.Operators.Register(op);
        Assert.Throws<CapabilityNotSupportedException>(() => _ctx.Jobs.Run("describe", In(("input", OperatorInput.FromQuery(Compute("counting", "m")))), null,
            new ExecutionOptions { MemoryBudgetMB = 0 }));
        Assert.Equal(0, op.Runs);
    }
}
