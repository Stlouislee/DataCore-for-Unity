using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Agent;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Models;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Sync;
using AroAro.DataCore.Streaming;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Scenarios;

/// <summary>
/// CHECKLIST 22-02: each application scenario of SPEC §22 exercised end to end with the duties DataCore
/// takes in it (the city-traffic example itself is CityTrafficExampleTests).
/// </summary>
public class ScenarioTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-scn-" + Guid.NewGuid().ToString("N"));
    private readonly DataContext _ctx;
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static readonly DateTimeOffset T0 = new(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private static Dictionary<string, OperatorInput> In(params (string, OperatorInput)[] x) => x.ToDictionary(p => p.Item1, p => p.Item2);

    public ScenarioTests()
    {
        Directory.CreateDirectory(_dir);
        _ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(_dir)) });
    }

    public void Dispose() { _ctx.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Business_Analytics_Multi_Source_Metrics_Filter_Drill_Down_Export()
    {
        File.WriteAllText(Path.Combine(_dir, "stores.csv"), "store,region,city\n1,North,Oslo\n2,North,Bergen\n3,South,Rome\n");
        _ctx.Sources.Register("stores", new FileConnector(), new SourceOptions { Mode = SourceMode.Reference, Dataset = "stores.csv" });
        var sales = _ctx.Datasets.CreateTable("sales", Schema.Builder().Key("id", DataType.Int32).Add("store", DataType.Int64).Add("amount", DataType.Decimal).Build());
        int id = 0;
        foreach (var (store, amount) in new[] { (1L, 100m), (1L, 50m), (2L, 70m), (3L, 200m) }) sales.Insert(R(("id", ++id), ("store", store), ("amount", amount)));
        var joined = Query.From("sales", "s").Join(Query.From("stores", "t"), new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("s.store"), new ColumnExpr("t.store")));
        var byRegion = _ctx.Queries.Execute(joined.GroupBy("t.region").Aggregate(Agg.Sum("s.amount", "revenue")).OrderBy("t.region").Plan);
        Assert.Equal(new object[] { 220m, 200m }, byRegion.Column("revenue"));                                     // metric across sources
        var drill = _ctx.Queries.Execute(joined.Where("t.region", Equal, "North").GroupBy("t.city").Aggregate(Agg.Sum("s.amount", "revenue")).OrderBy("t.city").Plan);
        Assert.Equal(new object[] { "Bergen", "Oslo" }, drill.Column("t.city"));                                    // drill-down
        var csv = new AgentToolbox(_ctx).Invoke("export_result", JsonNode.Object().Set("plan", joined.GroupBy("t.region").Aggregate(Agg.Sum("s.amount", "revenue")).Plan.ToJson()).Set("format", "csv"));
        Assert.Contains("North", csv.ToJson());                                                                   // export
    }

    [Fact]
    public void Industrial_Digital_Twin_Entities_State_Telemetry_Replay()
    {
        var plant = _ctx.Datasets.CreateGraph("plant");
        plant.AddNode("line-1"); plant.AddNode("M-1"); plant.AddNode("M-2");
        plant.AddEdge("line-1", "M-1", "contains"); plant.AddEdge("line-1", "M-2", "contains");
        var state = _ctx.Datasets.CreateTable("machines", Schema.Builder().Key("machine", DataType.String).Add("status", DataType.String).Build());
        state.Insert(R(("machine", "M-1"), ("status", "running"))); state.Insert(R(("machine", "M-2"), ("status", "stopped")));
        var telemetry = _ctx.Streams.Create("telemetry", Schema.Builder().Add("machine", DataType.String).Add(new Field("at", DataType.Timestamp).WithRole(FieldRoles.EventTime)).Add("temp", DataType.Float64).Build(),
            new StreamOptions { EventTimeField = "at" });
        for (int i = 0; i < 10; i++) telemetry.TryAppend(R(("machine", i % 2 == 0 ? "M-1" : "M-2"), ("at", T0.AddMinutes(i)), ("temp", 60.0 + i)));
        telemetry.Process();
        Assert.Equal(new[] { "M-1", "M-2" }, plant.Neighbors("line-1").OrderBy(x => x));                                // entity relations
        var hot = _ctx.Queries.Execute(Query.From("telemetry").Where("temp", Greater, 65.0).Plan);
        Assert.Equal(4, hot.Count);                                                                                // live telemetry is queryable
        var replay = _ctx.Streams.Create("replay", Schema.Builder().Add("machine", DataType.String).Add("at", DataType.Timestamp).Add("temp", DataType.Float64).Build(), new StreamOptions { EventTimeField = "at" });
        Assert.Equal(10, StreamReplay.ReplayAsync(_ctx, "telemetry", "at", replay, speed: 0).GetAwaiter().GetResult());     // history replay
        replay.Process();
        Assert.Equal(10, _ctx.Datasets.GetTable("replay").Count);
        Assert.Equal("stopped", state.Find("M-2")["status"]);
    }

    [Fact]
    public void Financial_Risk_Exact_Numbers_Networks_Scenarios_Provenance()
    {
        var pos = _ctx.Datasets.CreateTable("positions", Schema.Builder().Key("id", DataType.Int32).Add("counterparty", DataType.String).Add("exposure", DataType.Decimal).Build());
        for (int i = 1; i <= 10; i++) pos.Insert(R(("id", i), ("counterparty", i <= 5 ? "A" : "B"), ("exposure", 0.1m)));
        var total = (decimal)_ctx.Queries.Execute(Query.From("positions").Aggregate(Agg.Sum("exposure", "t")).Plan)[0, "t"];
        Assert.Equal(1.0m, total);                                                                                // exact: no 0.9999999
        var net = _ctx.Datasets.CreateGraph("guarantees");
        foreach (var n in new[] { "A", "B", "C" }) net.AddNode(n);
        net.AddEdge("A", "C"); net.AddEdge("B", "C");
        Assert.Equal(new[] { "A", "B" }, net.Neighbors("C").OrderBy(x => x));                                      // relationship network
        var stress = _ctx.Workspaces.Fork("stress");
        stress.Context.Datasets.GetTable("positions").Patch(1, R(("exposure", 5m)));
        Assert.Contains("positions", stress.CompareToBase().Summary);                                              // scenario analysis
        Assert.Equal(0.1m, pos.Find(1)["exposure"]);                                                               // base untouched
        var report = _ctx.Queries.Materialize(Query.From("positions").GroupBy("counterparty").Aggregate(Agg.Sum("exposure", "exposure")).Plan, "exposure_report");
        var lin = _ctx.Lineage.For("exposure_report").Last();
        Assert.Contains(lin.Sources, s => s.Dataset == "positions");                                              // provenance
    }

    [Fact]
    public void Scientific_Research_Arrays_Pipelines_Parameters_Reproducibility()
    {
        var m = Tensor.Matrix(new double[,] { { 1, 2 }, { 3, 4 } });
        Assert.Equal(new double[] { 4, 6 }, m.Sum(0).Values);                                                      // multi-dimensional arrays
        var obs = _ctx.Datasets.CreateTable("obs", Schema.Builder().Key("id", DataType.Int32).Add("x", DataType.Float64).Add("y", DataType.Float64).Build());
        var rng = new Random(1);
        for (int i = 0; i < 200; i++) obs.Insert(R(("id", i), ("x", rng.NextDouble()), ("y", rng.NextDouble())));
        var threshold = _ctx.Parameters.Create("threshold", 0.5);
        var filtered = _ctx.Views.Define("filtered", Query.From("obs").Where(new BinaryExpr(BinaryOperator.Greater, new ColumnExpr("x"), new ParameterExpr("threshold"))).Plan);
        var clusters = _ctx.Views.Define("clusters", new ComputeNode("kmeans", new Dictionary<string, PlanNode> { ["input"] = new ScanNode("filtered") },
            JsonNode.Parse("{\"features\":[\"x\",\"y\"],\"k\":3}")));
        int before = filtered.Result.Count;
        threshold.Value = 0.8;                                                                                     // experiment parameter → pipeline recomputes
        Assert.True(filtered.Result.Count < before);
        var first = clusters.Result.Column("cluster");
        var again = _ctx.Jobs.RunAndWait("kmeans", In(("input", Query.From("obs").Where(new BinaryExpr(BinaryOperator.Greater, new ColumnExpr("x"), new LiteralExpr(0.8))))),
            new Dictionary<string, object> { ["features"] = new[] { "x", "y" }, ["k"] = 3 }).Table("output");
        Assert.Equal(first, again.Rows.Select(r => r[again.Index("cluster")]));                                    // reproducible: runs are seeded (0 unless given)
    }

    [Fact]
    public void Geographic_Spatial_Queries_Crs_Entity_Mapping_Analysis()
    {
        var sites = _ctx.Datasets.CreateTable("sites", Schema.Builder().Key("id", DataType.String).Add(new Field("at", DataType.Geometry).WithCrs("EPSG:4326")).Build());
        sites.Insert(R(("id", "s1"), ("at", Geometry.Point(10.75, 59.91, "EPSG:4326"))));
        sites.Insert(R(("id", "s2"), ("at", Geometry.Point(10.80, 59.95, "EPSG:4326"))));
        sites.Insert(R(("id", "s3"), ("at", Geometry.Point(5.32, 60.39, "EPSG:4326"))));
        var oslo = Geometry.Polygon(new[] { new[] { new Coordinate(10.5, 59.8), new Coordinate(11, 59.8), new Coordinate(11, 60.1), new Coordinate(10.5, 60.1) } }, "EPSG:4326");
        var inside = _ctx.Queries.Execute(Query.From("sites").Where(new CallExpr("st_within", new ScalarExpr[] { new ColumnExpr("at"), new LiteralExpr(oslo) })).Plan);
        Assert.Equal(2, inside.Count);                                                                             // spatial query
        var merc = CrsTransforms.Transform(Geometry.Point(10.75, 59.91, "EPSG:4326"), "EPSG:3857");
        Assert.InRange(merc.X, 1_196_000, 1_197_500);                                                              // coordinate transform
        _ctx.Identity.Map("site", "sites", "id");
        Assert.Equal(5.32, Assert.Single(_ctx.Entity("site", "s3").Locations).X);                                   // entity mapping
        var grid = _ctx.Jobs.RunAndWait("grid_aggregate", In(("input", "sites")), new Dictionary<string, object> { ["geometry"] = "at", ["cell_size"] = 1.0 }).Table("output");
        Assert.Equal(2, grid.Count);                                                                               // spatial analysis
    }

    [Fact]
    public void Education_Data_Driven_Scenarios_Interactive_Experiments_Learning_Record()
    {
        var experiment = _ctx.Parameters.Create("gravity", 9.81);
        var trials = _ctx.Datasets.CreateTable("trials", Schema.Builder().Key("t", DataType.Int32).Build());
        for (int i = 0; i <= 5; i++) trials.Insert(R(("t", i)));
        var fall = _ctx.Views.Define("fall", Query.From("trials").Extend(new NamedExpr("distance",
            new BinaryExpr(BinaryOperator.Multiply, new BinaryExpr(BinaryOperator.Multiply, new LiteralExpr(0.5), new ParameterExpr("gravity")),
                new BinaryExpr(BinaryOperator.Multiply, new ColumnExpr("t"), new ColumnExpr("t"))))).Plan);
        Assert.Equal(4.905, (double)fall.Result[1, "distance"], 6);
        experiment.Value = 1.62;                                                                                   // the learner moves the slider: "on the Moon"
        Assert.Equal(0.81, (double)fall.Result[1, "distance"], 6);
        var picked = _ctx.Selections.Create("picked");
        picked.SetIds(new object[] { 3 }, source: "learner");
        picked.SetIds(new object[] { 4 }, source: "learner");
        Assert.Equal(2, picked.History.Count(h => h.Source == "learner"));                                        // learning process record
    }

    [Fact]
    public void Simulation_Parameters_Snapshots_Jobs_Scenario_Comparison()
    {
        var scenarios = _ctx.Datasets.CreateTable("scenarios", Schema.Builder().Key("scenario", DataType.String).Add("beta", DataType.Float64).Build());
        scenarios.Insert(R(("scenario", "mild"), ("beta", 0.2))); scenarios.Insert(R(("scenario", "severe"), ("beta", 0.5)));
        var ws = _ctx.Workspaces.Fork("sim");
        var cp = ws.Checkpoint("before");                                                                          // state snapshot
        var job = ws.Context.Jobs.Run("sir_epidemic", In(("scenarios", "scenarios")), new Dictionary<string, object> { ["steps"] = 50 });
        var result = job.Wait().Table("trajectory");                                                                   // simulation job
        double Peak(string s) => result.Rows.Where(r => (string)r[result.Index("scenario")] == s).Max(r => (double)r[result.Index("infected")]);
        Assert.True(Peak("severe") > Peak("mild"));                                                                // scenario comparison
        ws.Context.Datasets.GetTable("scenarios").Patch("mild", R(("beta", 0.9)));
        ws.Rollback("before");
        Assert.Equal(0.2, ws.Context.Datasets.GetTable("scenarios").Find("mild")["beta"]);
    }

    [Fact]
    public void Ai_Data_App_Discovery_Tools_Workspaces_Shared_State()
    {
        var t = _ctx.Datasets.CreateTable("tickets", Schema.Builder().Key("id", DataType.Int32).Add("status", DataType.String).Build());
        t.Insert(R(("id", 1), ("status", "open"))); t.Insert(R(("id", 2), ("status", "closed")));
        var agent = new AgentToolbox(_ctx);
        Assert.Contains("tickets", agent.Invoke("list_datasets", JsonNode.Object()).ToJson());                    // discovery
        var rows = agent.Invoke("execute_query", JsonNode.Object().Set("plan", Query.From("tickets").Where("status", Equal, "open").Plan.ToJson()));
        Assert.Single(rows["rows"].Items);                                                                         // tool call
        agent.Invoke("create_workspace", JsonNode.Object().Set("name", "agent-analysis"));
        Assert.True(_ctx.Workspaces.TryGet("agent-analysis", out _));                                              // analysis workspace
        var focus = _ctx.Selections.Create("focus");
        var linked = _ctx.Views.Define("focused", Query.From("tickets").WhereIn("id", focus).Plan);
        agent.Invoke("set_selection", JsonNode.Parse("{\"name\":\"focus\",\"ids\":[2]}"));
        Assert.Equal(2, linked.Result[0, "id"]);                                                                    // the agent's choice is the user's view
    }

    [Fact]
    public void Mobile_Local_Cache_Offline_Queries_Incremental_Sync()
    {
        var server = new SyncServer();
        var office = DataContext.Create();
        var t = office.Datasets.CreateTable("visits", Schema.Builder().Key("id", DataType.Int32).Add("note", DataType.String).Build());
        t.Insert(R(("id", 1), ("note", "first")));
        office.Sync.Track("visits", server); office.Sync.SyncAsync("visits").Wait();
        var phone = DataContext.Create();
        var link = new DataCore.Tests.Sync.FlakyProvider(server);
        phone.Sync.Track("visits", link);
        phone.Sync.SyncAsync("visits").Wait();                                                                    // local copy
        link.Online = false;
        Assert.Equal(1, phone.Queries.Execute(Query.From("visits").Plan).Count);                                   // offline query
        phone.Datasets.GetTable("visits").Insert(R(("id", 2), ("note", "in the field")));
        Assert.Equal("offline", phone.Sync.SyncAsync("visits").Result.Status);
        link.Online = true;
        var r = phone.Sync.SyncAsync("visits").Result;
        Assert.Equal((0, 1), (r.Pulled, r.Pushed));                                                                 // incremental: only the new visit
        office.Sync.SyncAsync("visits").Wait();
        Assert.Equal(2, t.Count);
        office.Dispose(); phone.Dispose();
    }

    [Fact]
    public void Immersive_Analytics_Spatial_Interaction_Entity_Selection_Linked_Views()
    {
        var objects = _ctx.Datasets.CreateTable("objects", Schema.Builder().Key("id", DataType.String).Add(new Field("pos", DataType.Geometry).WithRole(FieldRoles.Geometry)).Add("kind", DataType.String).Build());
        objects.Insert(R(("id", "a"), ("pos", Geometry.Point(0, 0)), ("kind", "pump")));
        objects.Insert(R(("id", "b"), ("pos", Geometry.Point(5, 5)), ("kind", "valve")));
        objects.Insert(R(("id", "c"), ("pos", Geometry.Point(1, 1)), ("kind", "valve")));
        var brush = _ctx.Selections.Create("brush");
        var table = _ctx.Views.Define("brushed", Query.From("objects").WhereIn("id", brush).OrderBy("id").Plan);
        var chart = _ctx.Views.Define("brushed_kinds", Query.From("brushed").GroupBy("kind").Aggregate(Agg.Count("id", "n")).OrderBy("kind").Plan);
        brush.SetSpatial(Geometry.Polygon(new[] { new[] { new Coordinate(-1, -1), new Coordinate(2, -1), new Coordinate(2, 2), new Coordinate(-1, 2) } }), "pos", "hand-ray");
        Assert.Equal(new object[] { "a", "c" }, table.Result.Column("id"));                                        // spatial interaction
        Assert.Equal(2, chart.Result.Count);                                                                       // linked views follow
        brush.SetIds(new object[] { "b" }, source: "gaze");                                                        // entity selection
        Assert.Equal(new object[] { "b" }, table.Result.Column("id"));
        Assert.Equal("valve", chart.Result[0, "kind"]);
    }
}
