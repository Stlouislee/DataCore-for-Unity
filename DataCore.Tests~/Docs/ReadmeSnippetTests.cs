using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Agent;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Docs;

/// <summary>The code shown in README.md, kept compiling and running (if it changes here, change it there).</summary>
public class ReadmeSnippetTests
{
    [Fact]
    public async Task Readme_Quick_Start_Runs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dc-readme-" + Guid.NewGuid().ToString("N"));
        // ── README: Quick start ──────────────────────────────────────
        using var dc = DataContext.Create();

        // 1. Data with a schema
        var trips = dc.Datasets.CreateTable("trips", Schema.Builder()
            .Key("id", DataType.Int32)
            .Add("city", DataType.String)
            .Add("km", DataType.Float64)
            .Build());
        trips.Insert(new Dictionary<string, object> { ["id"] = 1, ["city"] = "Oslo", ["km"] = 12.5 });
        trips.Insert(new Dictionary<string, object> { ["id"] = 2, ["city"] = "Rome", ["km"] = 3.0 });

        // 2. Queries are data (IR): run, explain, save, send to an agent
        var longTrips = Query.From("trips").Where("km", CompareOp.Greater, 5.0).OrderBy("id");
        QueryResult rows = dc.Queries.Execute(longTrips.Plan);
        string json = longTrips.Plan.ToJsonText();

        // 3. Reactive views follow data, parameters and selections
        var minKm = dc.Parameters.Create("min-km", 5.0);
        var byCity = dc.Views.Define("by-city", Query.From("trips")
            .Where(new BinaryExpr(BinaryOperator.Greater, new ColumnExpr("km"), new ParameterExpr("min-km")))
            .GroupBy("city").Aggregate(Agg.Sum("km", "total")).Plan);
        using var sub = byCity.Subscribe(result => Console.WriteLine($"{result.Count} cities"));
        minKm.Value = 1.0;                                   // the view recomputes; subscribers are told

        var picked = dc.Selections.Create("picked");
        var pickedTrips = dc.Views.Define("picked-trips", Query.From("trips").WhereIn("id", picked).Plan);
        picked.SetIds(2);                                    // linked views follow the selection

        // 4. Operators run as jobs (progress, cancellation, provenance)
        var stats = await dc.Jobs.Run("describe", new Dictionary<string, OperatorInput> { ["input"] = "trips" }).Task;

        // 5. What-if analysis in a workspace, without touching the original
        var whatIf = dc.Workspaces.Fork("what-if");
        whatIf.Context.Datasets.GetTable("trips").Patch(1, new Dictionary<string, object> { ["km"] = 99.0 });
        Console.WriteLine(whatIf.CompareToBase().Summary);

        // 6. Save everything as a portable project
        DataProject.Save(dc, "City.dcproject", fileSystem: new ManagedFileSystem(dir));
        // ────────────────────────────────────────────────────────────

        Assert.Single(rows.Rows);
        Assert.Contains("filter", json);
        Assert.Equal(2, byCity.Result.Count);
        Assert.Equal(2, pickedTrips.Result[0, "id"]);
        Assert.NotNull(stats.Table("output"));
        Assert.Equal(12.5, trips.Find(1)["km"]);
        using (var back = DataProject.Open("City.dcproject", new ManagedFileSystem(dir))) Assert.Equal(2, back.Datasets.GetTable("trips").Count);
        Directory.Delete(dir, true);

        // README: agents
        var tools = new AgentToolbox(dc);
        var listed = tools.Invoke("list_datasets", JsonNode.Object());
        Assert.Contains("trips", listed.ToJson());
    }
}
