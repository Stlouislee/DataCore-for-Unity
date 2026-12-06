using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Agent;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Provenance;
using AroAro.DataCore.Serialization;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Workspaces;

/// <summary>CHECKLIST P5 (provenance): 4-19, 12-01, 12.3-07, 13.3-01…03, 15.1-05, 15.1-08, 15.1-10, 24-10.</summary>
public class ProvenanceTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private readonly DataTable _sales;
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static JsonNode J(string s) => JsonNode.Parse(s);

    public ProvenanceTests()
    {
        _sales = _ctx.Datasets.CreateTable("sales", Schema.Builder().Key("id", DataType.Int32).Add("region", DataType.String).Add("amount", DataType.Float64).Build());
        _sales.InsertMany(new[] { ("N", 10.0), ("N", 10.0), ("S", 30.0), ("S", 50.0) }.Select((x, i) => (IDictionary<string, object>)R(("id", i + 1), ("region", x.Item1), ("amount", x.Item2))));
        _ctx.Parameters.Create("min", 0.0);
    }

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void Query_Materialization_Records_Sources_Plan_And_Parameters()
    {
        var plan = Query.From("sales").Where("amount", GreaterOrEqual, Query.Param("min")).GroupBy("region").Aggregate(Agg.Sum("amount", "total")).Plan;
        var t = _ctx.Queries.Materialize(plan, "totals", "Totals by region");
        var rec = _ctx.Lineage.Latest("totals");
        Assert.Equal("query", rec.Kind);
        Assert.Equal(t.Version, rec.OutputVersion);
        Assert.Equal(new SourceVersion("sales", _sales.Version), rec.Sources.Single());
        Assert.Equal(plan.ToJsonText(), rec.Query);
        Assert.Equal(0.0, rec.Parameters["min"].AsDouble());
        Assert.Contains("DataCore " + DataCoreInfo.Version, rec.Environment);
        Assert.True(_ctx.Lineage.Check(rec).IsReproducible);
        Assert.Equal(new[] { "sales" }, _ctx.Lineage.Upstream("totals"));
        Assert.Equal(new[] { "totals" }, _ctx.Lineage.Downstream("sales"));
    }

    [Fact]
    public void Operator_Results_Record_Operator_Version_Seed_And_Row_Level_Lineage()
    {
        var job = _ctx.Jobs.Run("deduplicate", new Dictionary<string, OperatorInput> { ["input"] = "sales" },
            new Dictionary<string, object> { ["keys"] = new[] { "region", "amount" } }, new ExecutionOptions { Seed = 42 });
        var result = job.Wait();
        Assert.Equal("succeeded", job.Provenance.Status);
        Assert.Contains(_ctx.Lineage.History, r => r.Operator == "deduplicate" && r.Output == null);   // execution history
        var t = _ctx.Jobs.Materialize(result, "output", "sales_dedup");
        var rec = _ctx.Lineage.Latest("sales_dedup");
        Assert.Equal("deduplicate", rec.Operator);
        Assert.Equal(_ctx.Operators["deduplicate"].Descriptor.Version, rec.OperatorVersion);
        Assert.Equal(42, rec.Seed);
        Assert.Equal("managed", rec.Backend);
        Assert.Equal(J("[\"region\",\"amount\"]").ToJson(), rec.Parameters["keys"].ToJson());
        Assert.Equal(new SourceVersion("sales", _sales.Version), rec.Sources.Single());
        // Record level: the first output row stands for input rows 1 and 2 (the duplicates).
        var first = t.Records.First().Key.ToString();
        Assert.Equal(new[] { new RowKey(1).ToString(), new RowKey(2).ToString() }, rec.RowMap[first]);
        Assert.Equal(rec.ToJson().ToJson(), LineageRecord.FromJson(rec.ToJson()).ToJson().ToJson());
    }

    [Fact]
    public void Results_Whose_Sources_Moved_On_Are_Marked_Irreproducible_Unless_Pinned()
    {
        long v1 = _sales.Version;
        _ctx.Queries.Materialize(Query.From("sales").Plan, "copy1");
        var rec = _ctx.Lineage.Latest("copy1");
        _sales.Patch(1, R(("amount", 11.0)));
        var check = _ctx.Lineage.Check(rec);
        Assert.False(check.IsReproducible);
        Assert.Contains($"'sales' v{v1} is no longer available", check.Reasons.Single());

        var pin = _ctx.Versions.Pin("sales", "quarterly report");
        _ctx.Queries.Materialize(Query.From("sales").Plan, "copy2");
        var rec2 = _ctx.Lineage.Latest("copy2");
        _sales.Patch(1, R(("amount", 12.0)));
        Assert.True(_ctx.Lineage.Check(rec2).IsReproducible);       // the pinned version is still there
        // The pinned version can be queried as it was.
        var old = _ctx.Queries.Execute(Query.From(pin.SourceName).Where("id", Equal, 1).Plan);
        Assert.Equal(11.0, old[0, "amount"]);
        Assert.Equal(12.0, _sales.Find(1)["amount"]);
        Assert.True(_ctx.Versions.IsAvailable("sales", pin.Version));
        Assert.True(_ctx.Versions.Unpin("sales", pin.Version));
        Assert.False(_ctx.Lineage.Check(rec2).IsReproducible);

        // Non-deterministic without a seed, or external work, is also flagged.
        var r3 = _ctx.Lineage.Latest("copy2").CopyFor("x", 1, null);
        Assert.False(_ctx.Lineage.Check(new LineageRecord { Status = "succeeded", Deterministic = false }).IsReproducible);
        Assert.False(_ctx.Lineage.Check(new LineageRecord { Status = "succeeded", External = true, Backend = "remote:cloud" }).IsReproducible);
    }

    [Fact]
    public void Artifacts_Are_Kept_Apart_From_Datasets_With_Lineage()
    {
        _ctx.Queries.Materialize(Query.From("sales").Plan, "snapshot");
        var a = _ctx.Artifacts.SaveDataset("q3-snapshot", "snapshot", "Q3 data");
        Assert.Equal(_ctx.Lineage.Latest("snapshot").Id, a.LineageId);
        Assert.Equal(ArtifactKind.Dataset, a.Kind);
        var report = _ctx.Artifacts.SaveText("report.md", "# Q3\nAll good.", "text/markdown", ArtifactKind.Report);
        Assert.Equal("# Q3\nAll good.", _ctx.Artifacts["report.md"].Text);
        Assert.NotNull(_ctx.Catalog.Find(ResourceKinds.Artifact, "report.md"));
        Assert.DoesNotContain(_ctx.Datasets.All, d => d.Name == "report.md");
        Assert.True(_ctx.Artifacts.Delete("report.md"));
        Assert.Null(_ctx.Catalog.Find(ResourceKinds.Artifact, "report.md"));
    }

    [Fact]
    public void Agent_Workspace_And_Provenance_Tools()
    {
        var tb = new AgentToolbox(_ctx, new AgentToolOptions { AllowMutation = true });
        var schemas = tb.ToolSchemas();
        Assert.True(schemas.Items.First(t => t["name"].AsString() == "execute_query")["input_schema"]["properties"].Has("workspace"));

        tb.Invoke("create_workspace", J("{\"name\":\"scenario\"}"));
        // The same tools, inside the workspace: the main data is untouched.
        tb.Invoke("update_rows", J("{\"workspace\":\"scenario\",\"dataset\":\"sales\",\"updates\":[{\"key\":3,\"changes\":{\"amount\":99}}]}"));
        Assert.Equal(30.0, _sales.Find(3)["amount"]);
        var inWs = tb.Invoke("execute_query", JsonNode.Object().Set("workspace", "scenario").Set("plan", Query.From("sales").Where("id", Equal, 3).Plan.ToJson()));
        Assert.Equal(99.0, inWs["rows"].Items[0]["amount"].AsDouble());
        var diff = tb.Invoke("compare_workspaces", J("{\"b\":\"scenario\"}"));
        Assert.Equal("sales: +0 ~1 -0", diff["summary"].AsString());
        Assert.Equal("amount", diff["datasets"].Items[0]["records"].Items[0]["fields"].Items[0]["field"].AsString());
        tb.Invoke("checkpoint_workspace", J("{\"name\":\"scenario\",\"checkpoint\":\"cp\"}"));
        var merged = tb.Invoke("merge_workspace", J("{\"name\":\"scenario\"}"));
        Assert.True(merged["applied"].AsBoolean());
        Assert.Equal(99.0, _sales.Find(3)["amount"]);
        Assert.Single(tb.Invoke("list_workspaces").Items);
        Assert.Equal("not_found", Assert.Throws<AgentToolException>(() => tb.Invoke("list_datasets", J("{\"workspace\":\"nope\"}"))).ToolCode);

        tb.Invoke("materialize", JsonNode.Object().Set("dataset", "big_sales").Set("plan", Query.From("sales").Where("amount", Greater, 20.0).Plan.ToJson()));
        var lin = tb.Invoke("get_lineage", J("{\"dataset\":\"big_sales\"}"));
        Assert.True(lin["reproducible"].AsBoolean());
        Assert.Contains(lin["upstream"].Items, i => i.AsString() == "sales");
        Assert.Contains(lin["upstream"].Items, i => i.AsString() == "workspace:scenario/sales");   // transitive: sales came from the merge
        Assert.Equal("query", lin["lineage"]["kind"].AsString());
        tb.Invoke("pin_version", J("{\"dataset\":\"sales\"}"));
        Assert.Single(tb.Invoke("get_versions", J("{\"dataset\":\"sales\"}"))["pinned"].Items);
        Assert.NotEmpty(tb.Invoke("execution_history").Items);
        tb.Invoke("save_artifact", J("{\"name\":\"note\",\"content\":\"hi\",\"kind\":\"report\"}"));
        Assert.Equal("hi", tb.Invoke("get_artifact", J("{\"name\":\"note\"}"))["content"].AsString());
        Assert.Single(tb.Invoke("list_artifacts").Items);
    }

    [Fact]
    public void Merges_Are_Recorded_In_Lineage()
    {
        var ws = _ctx.Workspaces.Fork("w");
        ws.Context.Datasets.GetTable("sales").Patch(1, R(("amount", 1.0)));
        ws.MergeIntoBase();
        var rec = _ctx.Lineage.Latest("sales");
        Assert.Equal("merge", rec.Kind);
        Assert.Equal(_sales.Version, rec.OutputVersion);
        Assert.Contains(rec.Sources, s => s.Dataset == "workspace:w/sales");
    }
}
