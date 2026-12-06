using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Agent;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Agent;

/// <summary>CHECKLIST P4 (agent): 15.1-01…04, 06, 07, 09, 11; 15.2-01; 15.3-01…06; 24-11.</summary>
public class AgentToolTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static JsonNode J(string json) => JsonNode.Parse(json);

    public AgentToolTests()
    {
        var machines = _ctx.Datasets.CreateTable("machines", Schema.Builder()
            .Add(new Field("machine_id", DataType.String, false).WithRole(FieldRoles.EntityId).WithSemanticType("machine"))
            .Add("site", DataType.String).PrimaryKey("machine_id").Build(), "Plant machines");
        foreach (var (id, site) in new[] { ("M1", "north"), ("M2", "north"), ("M3", "south"), ("M4", "south"), ("M5", "south") })
            machines.Insert(R(("machine_id", id), ("site", site)));
        var readings = _ctx.Datasets.CreateTable("readings", Schema.Builder()
            .Key("id", DataType.Int32)
            .Add("machine_id", DataType.String)
            .Add(new Field("temperature", DataType.Float64).WithUnit("degC").WithSemanticType("temperature"))
            .ForeignKey(new ForeignKey(new[] { "machine_id" }, "machines")).Build(), "Temperature readings, last week");
        int n = 0;
        foreach (var m in new[] { "M1", "M2", "M3", "M4", "M5" })
            for (int i = 0; i < 6; i++) readings.Insert(R(("id", ++n), ("machine_id", m), ("temperature", 50.0 + i % 3)));
        readings.Insert(R(("id", ++n), ("machine_id", "M3"), ("temperature", 98.0)));   // the anomaly
        var links = _ctx.Datasets.CreateGraph("links");
        foreach (var m in new[] { "M1", "M2", "M3", "M4", "M5" }) links.AddNode(m);
        links.AddEdge("M3", "M4", "feeds"); links.AddEdge("M4", "M5", "feeds"); links.AddEdge("M1", "M2", "feeds");
        _ctx.Identity.Map("machine", "readings", "machine_id");
        _ctx.Parameters.Create("site", "north");
        _ctx.Selections.Create("highlighted", entityType: "machine");
    }

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void Tool_Schemas_Are_Structured_And_Respect_Permissions()
    {
        var readOnly = new AgentToolbox(_ctx, new AgentToolOptions { AllowInteraction = false });
        Assert.All(readOnly.Tools, t => Assert.Equal(ToolEffect.Read, t.Effect));
        Assert.DoesNotContain(readOnly.Tools, t => t.Name == "insert_rows");
        var ex = Assert.Throws<AgentToolException>(() => readOnly.Invoke("set_selection", J("{\"name\":\"highlighted\",\"ids\":[\"M1\"]}")));
        Assert.Equal("not_permitted", ex.ToolCode);

        var full = new AgentToolbox(_ctx, new AgentToolOptions { AllowMutation = true });
        var schemas = full.ToolSchemas();
        foreach (var t in schemas.Items)
        {
            Assert.Equal("object", t["input_schema"]["type"].AsString());
            Assert.False(string.IsNullOrEmpty(t["description"].AsString()));
        }
        var names = schemas.Items.Select(t => t["name"].AsString()).ToList();
        foreach (var expected in new[] { "list_datasets", "search_catalog", "list_views", "get_schema", "get_profile", "get_relationships",
                     "validate_query", "explain_query", "execute_query", "list_operators", "describe_operator", "run_operator",
                     "job_status", "cancel_job", "insert_rows", "update_rows", "delete_rows", "create_dataset",
                     "get_parameters", "set_parameter", "get_selection", "set_selection", "materialize", "export_result" })
            Assert.Contains(expected, names);

        // Errors come back structured from InvokeJson, never as exceptions.
        var reply = J(full.InvokeJson("get_schema", "{\"name\":\"nope\"}"));
        Assert.False(reply["ok"].AsBoolean());
        Assert.Equal("not_found", reply["error"]["code"].AsString());
        Assert.Equal("unknown_tool", J(full.InvokeJson("frobnicate", "{}"))["error"]["code"].AsString());
        Assert.Equal("invalid_arguments", J(full.InvokeJson("get_schema", "{not json")) ["error"]["code"].AsString());
    }

    [Fact]
    public void Discovery_Understanding_And_Query()
    {
        var tb = new AgentToolbox(_ctx);
        Assert.Equal(3, tb.Invoke("list_datasets").Items.Count);
        var found = tb.Invoke("search_catalog", J("{\"semantic_type\":\"temperature\"}"));
        Assert.Equal("readings", found.Items.Single()["name"].AsString());

        var schema = tb.Invoke("get_schema", J("{\"name\":\"readings\"}"));
        Assert.Contains("degC", schema.ToJson());
        var profile = tb.Invoke("get_profile", J("{\"name\":\"readings\",\"fields\":[\"temperature\"]}"));
        var t = profile["fields"].Items.Single();
        Assert.Equal(31L, t["count"].AsInt64());
        Assert.Equal(98.0, t["metrics"]["max"].AsDouble());
        var rel = tb.Invoke("get_relationships", J("{\"name\":\"machines\"}"));
        Assert.Equal("readings", rel["referenced_by"].Items.Single()["from"].AsString());
        Assert.Equal("feeds", tb.Invoke("get_relationships", J("{\"name\":\"links\"}"))["graph"]["edge_types"].Items.Single().AsString());

        var plan = Query.From("readings").Where("temperature", Greater, 90.0).Plan.ToJson();
        var ok = tb.Invoke("validate_query", JsonNode.Object().Set("plan", plan));
        Assert.True(ok["valid"].AsBoolean());
        var bad = tb.Invoke("validate_query", JsonNode.Object().Set("plan", Query.From("readings").Where("nope", Greater, 1.0).Plan.ToJson()));
        Assert.False(bad["valid"].AsBoolean());
        Assert.Contains("Filter", tb.Invoke("explain_query", JsonNode.Object().Set("plan", plan))["plan"].AsString(), StringComparison.OrdinalIgnoreCase);
        var rows = tb.Invoke("execute_query", JsonNode.Object().Set("plan", plan));
        Assert.Equal(1L, rows["row_count"].AsInt64());
        Assert.Equal("M3", rows["rows"].Items[0]["machine_id"].AsString());
        Assert.True(rows["dataset_versions"].Has("readings"));

        var capped = tb.Invoke("execute_query", JsonNode.Object().Set("plan", Query.From("readings").Plan.ToJson()).Set("max_rows", 5L));
        Assert.True(capped["truncated"].AsBoolean());
        Assert.Equal(5, capped["rows"].Items.Count);
    }

    [Fact]
    public void Mutation_Is_Atomic_And_Goes_Through_The_Same_Contract()
    {
        var tb = new AgentToolbox(_ctx, new AgentToolOptions { AllowMutation = true });
        var changes = new ConcurrentQueue<DataChangeSet>();
        using var sub = _ctx.Changes.Subscribe(changes.Enqueue);
        tb.Invoke("create_dataset", J("{\"name\":\"notes\",\"schema\":{\"fields\":[{\"name\":\"id\",\"type\":\"int32\",\"nullable\":false},{\"name\":\"text\",\"type\":\"string\"}],\"primary_key\":[\"id\"]}}"));
        tb.Invoke("insert_rows", J("{\"dataset\":\"notes\",\"rows\":[{\"id\":1,\"text\":\"a\"},{\"id\":2,\"text\":\"b\"}]}"));
        var notes = _ctx.Datasets.GetTable("notes");
        Assert.Equal(2, notes.Count);
        // One bad row fails the whole batch.
        Assert.Throws<AgentToolException>(() => tb.Invoke("insert_rows", J("{\"dataset\":\"notes\",\"rows\":[{\"id\":3,\"text\":\"c\"},{\"id\":1,\"text\":\"dup\"}]}")));
        Assert.Equal(2, notes.Count);
        tb.Invoke("update_rows", J("{\"dataset\":\"notes\",\"updates\":[{\"key\":2,\"changes\":{\"text\":\"B\"}}]}"));
        Assert.Equal("B", notes.Find(2)["text"]);
        tb.Invoke("delete_rows", J("{\"dataset\":\"notes\",\"keys\":[1]}"));
        Assert.Equal(1, notes.Count);
        Assert.Equal("not_found", Assert.Throws<AgentToolException>(() => tb.Invoke("delete_rows", J("{\"dataset\":\"notes\",\"keys\":[42]}"))).ToolCode);
        Assert.Contains(changes, c => c.DatasetName == "notes");
    }

    [Fact]
    public void Parameters_Selections_And_Jobs()
    {
        var tb = new AgentToolbox(_ctx);
        var view = _ctx.Views.Define("by-site", Query.From("machines").Where("site", Equal, Query.Param("site")).Aggregate(Agg.Count("n")));
        Assert.Equal(2L, view.Result[0, "n"]);
        tb.Invoke("set_parameter", J("{\"name\":\"site\",\"value\":\"south\"}"));
        Assert.Equal(3L, view.Result[0, "n"]);
        Assert.Equal("agent", _ctx.Parameters["site"].History.Last().Source);
        Assert.Equal("south", tb.Invoke("get_parameters", J("{\"name\":\"site\"}"))["value"].AsString());

        tb.Invoke("set_selection", J("{\"name\":\"highlighted\",\"ids\":[\"M3\"]}"));
        Assert.Equal(new object[] { "M3" }, _ctx.Selections["highlighted"].Ids.ToArray());
        Assert.Equal("highlighted", tb.Invoke("get_selection").Items.Single()["name"].AsString());
        tb.Invoke("set_selection", J("{\"name\":\"highlighted\",\"clear\":true}"));
        Assert.True(_ctx.Selections["highlighted"].IsEmpty);

        var ops = tb.Invoke("list_operators", J("{\"domain\":\"graph\"}"));
        Assert.Contains(ops.Items, o => o["name"].AsString() == "pagerank");
        Assert.Equal("graph", tb.Invoke("describe_operator", J("{\"name\":\"pagerank\"}"))["inputs"].Items[0]["kind"].AsString());
        var job = tb.Invoke("run_operator", J("{\"operator\":\"connected_components\",\"inputs\":{\"graph\":\"links\"}}"));
        Assert.Equal("succeeded", job["status"].AsString());
        Assert.Equal(2L, job["metrics"]["count"].AsInt64());
        var again = tb.Invoke("job_status", JsonNode.Object().Set("job_id", job["job_id"].AsString()));
        Assert.Equal(5L, again["outputs"]["components"]["row_count"].AsInt64());
        Assert.NotEmpty(tb.Invoke("list_jobs").Items);
        var failed = tb.Invoke("run_operator", J("{\"operator\":\"shortest_paths\",\"inputs\":{\"graph\":\"links\"},\"parameters\":{\"source\":\"nope\"}}"));
        Assert.Equal("failed", failed["status"].AsString());
        Assert.Contains("nope", failed["error"].AsString());
    }

    /// <summary>
    /// SPEC §15.2: discover → detect anomalies → graph relationships → materialize → update the
    /// shared selection → whatever follows the selection reacts. (Anomaly detection here is a
    /// z-score over the built-in normalize operator; dedicated detectors arrive with P7.)
    /// </summary>
    [Fact]
    public void Section_15_2_Scenario_End_To_End()
    {
        var tb = new AgentToolbox(_ctx, new AgentToolOptions { AllowMutation = true });
        // The app follows the shared selection (in Unity a DataSelectionBinding does this).
        var highlighted = _ctx.Views.Define("highlighted-machines", Query.From("machines").FilterBy(_ctx.Selections["highlighted"], "machine_id"));
        var seen = new ConcurrentQueue<int>();
        using var s = highlighted.Subscribe(r => seen.Enqueue(r.Count));
        SpinWait.SpinUntil(() => seen.Count > 0, 5000);

        // 1. Discover
        var temp = tb.Invoke("search_catalog", J("{\"semantic_type\":\"temperature\"}")).Items.Single()["name"].AsString();
        // 2. Anomalies: z-score of temperature, keep |z| > 3
        var z = tb.Invoke("run_operator", JsonNode.Object().Set("operator", "normalize")
            .Set("inputs", JsonNode.Object().Set("input", temp))
            .Set("parameters", J("{\"fields\":[\"temperature\"],\"method\":\"zscore\"}")));
        tb.Invoke("materialize", JsonNode.Object().Set("dataset", "readings_z").Set("job_id", z["job_id"].AsString()));
        var anomalous = tb.Invoke("execute_query", JsonNode.Object().Set("plan",
            Query.From("readings_z").Where(Query.Col("temperature") > 3.0).Select("machine_id").Distinct().Plan.ToJson()));
        var hot = anomalous["rows"].Items.Select(r => r["machine_id"].AsString()).ToList();
        Assert.Equal(new[] { "M3" }, hot);
        // 3. Graph: machines connected to the anomalous ones
        var neighbors = tb.Invoke("execute_query", JsonNode.Object().Set("plan",
            Query.Neighbors("links", hot.Single(), EdgeDirection.Both).Plan.ToJson()));
        var connected = neighbors["rows"].Items.Select(r => r["node_id"].AsString()).ToList();
        Assert.Contains("M4", connected);
        // 4. Materialize the result
        tb.Invoke("materialize", JsonNode.Object().Set("dataset", "at_risk").Set("plan",
            Query.From("machines").WhereIn("machine_id", hot.Concat(connected).Cast<object>().ToArray()).Plan.ToJson()).Set("description", "Hot machines and their neighbours"));
        Assert.Equal(2, _ctx.Datasets.GetTable("at_risk").Count);
        // 5. Update the shared selection
        tb.Invoke("set_selection", JsonNode.Object().Set("name", "highlighted").Set("ids", JsonNode.Array(hot.Concat(connected).Select(JsonNode.From))));
        // 6. The app reacts
        Assert.True(SpinWait.SpinUntil(() => seen.LastOrDefault() == 2, 5000), $"last={seen.LastOrDefault()}");
    }

    [Fact]
    public void Export_And_Materialize_Query_Results()
    {
        var tb = new AgentToolbox(_ctx, new AgentToolOptions { AllowMutation = true });
        var csv = tb.Invoke("export_result", JsonNode.Object().Set("plan", Query.From("machines").OrderBy("machine_id").Limit(2).Plan.ToJson()));
        Assert.Equal("machine_id,site\nM1,north\nM2,north\n", csv["content"].AsString());
        var json = tb.Invoke("export_result", JsonNode.Object().Set("plan", Query.From("machines").Limit(1).Plan.ToJson()).Set("format", "json"));
        Assert.Equal(1, JsonNode.Parse(json["content"].AsString())["rows"].Items.Count);
        var m = tb.Invoke("materialize", JsonNode.Object().Set("dataset", "south").Set("plan", Query.From("machines").Where("site", Equal, "south").Plan.ToJson()));
        Assert.Equal(3L, m["rows"].AsInt64());
        Assert.NotNull(_ctx.Catalog.Find(ResourceKinds.Dataset, "south"));
    }

    // ── Adapters (15.3-04, 15.3-05) ──────────────────────────────

    [Fact]
    public void Mcp_Adapter_Speaks_Json_Rpc()
    {
        var mcp = new McpServer(new AgentToolbox(_ctx));
        var init = J(mcp.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}}}"));
        Assert.Equal(McpServer.ProtocolVersion, init["result"]["protocolVersion"].AsString());
        Assert.Null(mcp.Handle("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"));
        var list = J(mcp.Handle("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}"));
        var tool = list["result"]["tools"].Items.First(t => t["name"].AsString() == "list_datasets");
        Assert.True(tool["annotations"]["readOnlyHint"].AsBoolean());
        Assert.Equal("object", tool["inputSchema"]["type"].AsString());
        var call = J(mcp.Handle("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"get_schema\",\"arguments\":{\"name\":\"machines\"}}}"));
        Assert.False(call["result"]["isError"].AsBoolean());
        Assert.Contains("machine_id", call["result"]["content"].Items[0]["text"].AsString());
        var err = J(mcp.Handle("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"insert_rows\",\"arguments\":{}}}"));
        Assert.True(err["result"]["isError"].AsBoolean());   // not permitted: mutation is off by default
        Assert.Equal(-32601L, J(mcp.Handle("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"nope\"}"))["error"]["code"].AsInt64());
        Assert.Equal(-32700L, J(mcp.Handle("{oops"))["error"]["code"].AsInt64());

        var input = new System.IO.StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}\n\n{\"jsonrpc\":\"2.0\",\"method\":\"notifications/x\"}\n");
        var output = new System.IO.StringWriter();
        mcp.Run(input, output);
        Assert.Equal("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\n", output.ToString());
    }

    [Fact]
    public void Http_Adapter_Routes_And_Authenticates()
    {
        var http = new HttpApiAdapter(new AgentToolbox(_ctx), bearerToken: "s3cret");
        Assert.Equal(401, http.Handle("GET", "/tools", null).Status);
        Assert.Equal(200, http.Handle("GET", "/health", null, "Bearer s3cret").Status);
        var (status, body) = http.Handle("GET", "/tools", null, "Bearer s3cret");
        Assert.Equal(200, status);
        Assert.Contains("execute_query", body);
        var run = http.Handle("POST", "/tools/list_datasets", "{}", "Bearer s3cret");
        Assert.Equal(200, run.Status);
        Assert.True(J(run.Body)["ok"].AsBoolean());
        Assert.Equal(404, http.Handle("POST", "/tools/get_schema", "{\"name\":\"nope\"}", "Bearer s3cret").Status);
        Assert.Equal(403, http.Handle("POST", "/tools/insert_rows", "{}", "Bearer s3cret").Status);
        Assert.Equal(405, http.Handle("GET", "/tools/list_datasets", null, "Bearer s3cret").Status);
        // Browser pages cannot drive it: any Origin is refused, and posts must be JSON.
        Assert.Equal(403, http.Handle("POST", "/tools/list_datasets", "{}", "Bearer s3cret", origin: "https://evil.example").Status);
        Assert.Equal(415, http.Handle("POST", "/tools/list_datasets", "{}", "Bearer s3cret", contentType: "text/plain").Status);
        Assert.Equal(200, http.Handle("POST", "/tools/list_datasets", "{}", "Bearer s3cret", contentType: "application/json; charset=utf-8").Status);
        // No token given: one is generated; anonymous access must be chosen explicitly.
        var generated = new HttpApiAdapter(new AgentToolbox(_ctx));
        Assert.False(string.IsNullOrEmpty(generated.BearerToken));
        Assert.Equal(401, generated.Handle("GET", "/tools", null).Status);
        Assert.Null(new HttpApiAdapter(new AgentToolbox(_ctx), allowAnonymous: true).BearerToken);
    }

    [Fact]
    public void Core_Has_No_Agent_Or_Llm_Dependencies()
    {
        // 15.3-06: the adapters are a separate, opt-in assembly; Core references nothing but the BCL.
        var core = typeof(AgentToolbox).Assembly;
        Assert.DoesNotContain(core.GetReferencedAssemblies(), a => a.Name!.Contains("Adapters") || a.Name!.Contains("Anthropic") || a.Name!.Contains("OpenAI"));
        Assert.NotEqual(core, typeof(McpServer).Assembly);
    }
}
