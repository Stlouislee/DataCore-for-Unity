using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AroAro.DataCore;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Models;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Models;

/// <summary>CHECKLIST P7 (models): 5.1-03…07, 5.2-09, 5.4-06, 6-09, 7.1-09, 7.1-14…18, 7.1-23, 9.1-04, 18-13, 20-02, 24-02.</summary>
public class ModelTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static readonly DateTimeOffset T0 = new(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);
    public void Dispose() => _ctx.Dispose();

    private static CallExpr F(string name, params ScalarExpr[] args) => new(name, args);
    private static LiteralExpr L(object v) => new(v);

    // ── Spatial ──────────────────────────────────────────────────

    [Fact]
    public void Spatial_Values_Functions_Crs_And_Joins()
    {
        var parks = _ctx.Datasets.CreateTable("parks", Schema.Builder().Key("name", DataType.String)
            .Add(new Field("area", DataType.Geometry).WithCrs("EPSG:4326")).Build());
        var square = Geometry.Polygon(new[] { new[] { new Coordinate(10, 59), new Coordinate(11, 59), new Coordinate(11, 60), new Coordinate(10, 60) } }, "EPSG:4326");
        parks.Insert(R(("name", "big"), ("area", square)));
        var places = _ctx.Datasets.CreateTable("places", Schema.Builder().Key("id", DataType.Int32).Add("at", DataType.Geometry).Build());
        places.Insert(R(("id", 1), ("at", Geometry.Point(10.5, 59.5, "EPSG:4326"))));
        places.Insert(R(("id", 2), ("at", Geometry.Point(12, 61, "EPSG:4326"))));
        places.Insert(R(("id", 3), ("at", Geometry.Point(10, 59.5, "EPSG:4326"))));       // on the boundary

        // Spatial join and filter, through the ordinary query engine.
        var inside = _ctx.Queries.Execute(Query.From("places").Join(Query.From("parks"), F("st_within", Query.Col("at"), Query.Col("area"))).OrderBy("id").Plan);
        Assert.Equal(new object[] { 1, 3 }, inside.Column("id"));
        var d = (double)_ctx.Queries.Execute(Query.From("places").Where("id", Equal, 2).Extend(new NamedExpr("d", F("st_distance", Query.Col("at"), L(square)))).Plan)[0, "d"];
        Assert.InRange(d, 120_000, 130_000);                                            // metres (haversine) to the nearest corner (11, 60)
        Assert.Equal(111_195, (double)Ev(F("st_distance", F("st_point", L(0.0), L(0.0), L("EPSG:4326")), F("st_point", L(1.0), L(0.0), L("EPSG:4326")))), 0);
        Assert.True((bool)Ev(F("st_intersects", L(square), F("st_makebox", L(10.9), L(59.9), L(12.0), L(61.0), L("EPSG:4326")))));
        Assert.Equal(6_275_300_211.7, (double)Ev(F("st_area", L(square))), 0);                // m² on the sphere (R = 6371008.8), like st_length/st_distance
        Assert.Equal("POINT (10.5 59.5)", Ev(F("st_astext", F("st_point", L(10.5), L(59.5)))));

        // Different coordinate systems are never mixed silently; transform explicitly (EPSG:4326 ↔ 3857).
        var merc = CrsTransforms.Transform(Geometry.Point(10.5, 59.5, "EPSG:4326"), "EPSG:3857");
        Assert.Equal(1_168_854.6533293733, merc.X, 3);
        Assert.Throws<QueryExecutionException>(() => Ev(F("st_within", L(merc), L(square))));
        Assert.True((bool)Ev(F("st_within", F("st_transform", L(merc), L("EPSG:4326")), L(square))));
        Assert.Equal(59.5, CrsTransforms.Transform(merc, "EPSG:4326").Y, 9);

        // Spatial selection drives filters on any dataset with a geometry.
        var sel = _ctx.Selections.Create("map-brush");
        sel.SetSpatial(square);
        Assert.Equal(2, _ctx.Queries.Execute(Query.From("places").FilterBy(sel).Plan).Count);
        var restored = _ctx.Selections.Create("copy");
        restored.Restore(sel.ToJson());
        Assert.Equal(2, _ctx.Queries.Execute(Query.From("places").FilterBy(restored).Plan).Count);

        // Geometry round-trips through JSON (projects, gateway, agents).
        Assert.Equal(square, Geometry.FromGeoJson(square.ToGeoJson()));
        Assert.Equal(square, DataValues.FromJson(DataValues.ToJson(square, DataType.Geometry), DataType.Geometry));
    }

    private object Ev(ScalarExpr e) => _ctx.Queries.Execute(Query.Values(Schema.Builder().Add("x", DataType.Int32).Build(), new object[] { 1 }).Extend(new NamedExpr("v", e)).Plan)[0, "v"];

    [Fact]
    public void GeoJson_Files_Become_Spatial_Datasets()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dc-geo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "roads.geojson"), "{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"id\":\"r1\",\"geometry\":{\"type\":\"LineString\",\"coordinates\":[[10,59],[10.1,59.1]]},\"properties\":{\"lanes\":2}}]}");
            using var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(dir)) });
            ctx.Sources.Register("roads", new AroAro.DataCore.Connectivity.FileConnector(), AroAro.DataCore.Connectivity.SourceOptions.Import(null, AroAro.DataCore.Connectivity.ImportConflict.Fail) is var o ? new AroAro.DataCore.Connectivity.SourceOptions { Mode = o.Mode, Dataset = "roads.geojson" } : null);
            var t = ctx.Datasets.GetTable("roads");
            var g = (Geometry)t.Records.Single()["geometry"];
            Assert.Equal(GeometryKind.LineString, g.Kind);
            Assert.Equal("EPSG:4326", g.Crs);
            Assert.True(ctx.Models.Classify("roads").ContainsKey("spatial"));
            Assert.InRange((double)ctx.Queries.Execute(Query.From("roads").Extend(new NamedExpr("len", F("st_length", Query.Col("geometry")))).Plan)[0, "len"], 12_000, 14_000);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ── Documents and vectors ────────────────────────────────────

    [Fact]
    public void Documents_Paths_Explode_Flatten_And_Text_Search()
    {
        var docs = _ctx.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Add("doc_json", DataType.String).Add("tags", DataType.ListOf(DataType.String)).Add("note", DataType.String).Build());
        docs.Insert(R(("id", 1), ("doc_json", "{\"customer\":{\"name\":\"Ada\",\"city\":\"Oslo\"},\"items\":[{\"sku\":\"a\",\"qty\":2},{\"sku\":\"b\",\"qty\":1}]}"), ("tags", new List<object> { "rush", "vip" }.AsReadOnly()), ("note", "Leave at the front door")));
        docs.Insert(R(("id", 2), ("doc_json", "{\"customer\":{\"name\":\"Bo\"},\"items\":[]}"), ("tags", new List<object>().AsReadOnly()), ("note", "door code 1234")));
        Assert.Equal("Oslo", Ev(F("json_get", L("{\"customer\":{\"city\":\"Oslo\"}}"), L("$.customer.city"))));
        Assert.Equal(2.0, Ev(F("json_number", L("{\"items\":[{\"qty\":2}]}"), L("$.items[0].qty"))));
        var tags = _ctx.Queries.Execute(Query.From("orders").Explode("tags", "tag", ordinal: "pos").Plan);
        Assert.Equal(new object[] { "rush", "vip" }, tags.Column("tag"));
        Assert.Equal(new object[] { 0L, 1L }, tags.Column("pos"));
        var items = _ctx.Queries.Execute(Query.From("orders").Extend(new NamedExpr("items", F("json_get", Query.Col("doc_json"), L("$.items")))).Explode("items", "item", keepEmpty: true)
            .Extend(new NamedExpr("qty", F("json_number", Query.Col("item"), L("qty")))).Plan);
        Assert.Equal(3, items.Count);                                                  // two items + the empty order kept
        Assert.Equal(3.0, items.Column("qty").Where(q => q != null).Sum(q => (double)q));
        var flat = _ctx.Jobs.RunAndWait("flatten_json", new Dictionary<string, OperatorInput> { ["input"] = "orders" }, new Dictionary<string, object> { ["field"] = "doc_json" }).Table("output");
        Assert.Equal("Ada", flat[0, "customer.name"]);
        Assert.Null(flat[1, "customer.city"]);
        var found = _ctx.Queries.Execute(Query.From("orders").Where(F("text_match", Query.Col("note"), L("Front DOOR"))).Plan);
        Assert.Equal(new object[] { 1 }, found.Column("id"));
        Assert.True(_ctx.Models.Classify("orders").ContainsKey("document"));
    }

    [Fact]
    public void Vectors_Give_Similarity_And_Top_K()
    {
        var v = _ctx.Datasets.CreateTable("docs", Schema.Builder().Key("id", DataType.Int32).Add("emb", DataType.ListOf(DataType.Float64)).Build());
        v.Insert(R(("id", 1), ("emb", new List<object> { 1.0, 0.0 }.AsReadOnly())));
        v.Insert(R(("id", 2), ("emb", new List<object> { 0.7, 0.7 }.AsReadOnly())));
        v.Insert(R(("id", 3), ("emb", new List<object> { 0.0, 1.0 }.AsReadOnly())));
        var q = L(new List<object> { 0.9, 0.1 }.AsReadOnly());
        var top = _ctx.Queries.Execute(Query.From("docs").Extend(new NamedExpr("score", F("cosine_similarity", Query.Col("emb"), q))).OrderByDescending("score").Limit(2).Plan);
        Assert.Equal(new object[] { 1, 2 }, top.Column("id"));
        Assert.Equal(Math.Sqrt(2), (double)Ev(F("l2_distance", L(new List<object> { 0.0, 0.0 }.AsReadOnly()), L(new List<object> { 1.0, 1.0 }.AsReadOnly()))), 12);
    }

    // ── Tensors and assets ───────────────────────────────────────

    [Fact]
    public void Tensors_Are_Values_With_Shape_DType_And_Operations()
    {
        var m = Tensor.Matrix(new double[,] { { 1, 2, 3 }, { 4, 5, 6 } });
        Assert.Equal(new[] { 2, 3 }, m.Shape);
        Assert.Equal(6, m[1, 2]);
        Assert.Equal(new double[] { 2, 3, 5, 6 }, m.Slice(1, 1, 3).Values);
        Assert.Equal(new double[] { 5, 7, 9 }, m.Sum(0).Values);
        Assert.Equal(new double[] { 14, 32, 32, 77 }, m.MatMul(m.Transpose()).Values);
        var t = _ctx.Datasets.CreateTable("frames", Schema.Builder().Key("id", DataType.Int32).Add("data", TensorTypeProvider.Type).Build());
        t.Insert(R(("id", 1), ("data", m)));
        var r = _ctx.Queries.Execute(Query.From("frames").Extend(new NamedExpr("x", F("tensor_get", Query.Col("data"), L(0), L(1))), new NamedExpr("s", F("tensor_sum", Query.Col("data"))),
            new NamedExpr("cols", F("tensor_dim", Query.Col("data"), L(1)))).Plan);
        Assert.Equal(2.0, r[0, "x"]);
        Assert.Equal(21.0, r[0, "s"]);
        Assert.Equal(3L, r[0, "cols"]);
        Assert.Equal(m, Tensor.FromJson(m.ToJson()));
        Assert.True(_ctx.Models.Classify("frames").ContainsKey("tensor"));
    }

    [Fact]
    public async System.Threading.Tasks.Task Assets_Are_Referenced_Read_And_Streamed_Not_Decoded()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dc-asset-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "mesh.glb"), new byte[] { 1, 2, 3, 4, 5 });
            using var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(dir)) });
            var b = ctx.Assets.Describe("mesh.glb");
            Assert.Equal("model/gltf-binary", b.ContentType);
            Assert.Equal(5L, b.Length);
            var t = ctx.Datasets.CreateTable("assets", Schema.Builder().Key("id", DataType.Int32).Add("file", DataType.BlobRef).Build());
            t.Insert(R(("id", 1), ("file", b)));
            Assert.Equal("model/gltf-binary", ctx.Queries.Execute(Query.From("assets").Extend(new NamedExpr("type", F("blob_type", Query.Col("file")))).Plan)[0, "type"]);
            using (var s = await ctx.Assets.OpenAsync(b)) Assert.Equal(1, s.ReadByte());   // streamed
            Assert.Equal(5, (await ctx.Assets.ReadAllAsync(b)).Length);
            Assert.True(ctx.Models.Classify("assets").ContainsKey("asset"));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ── Time series ──────────────────────────────────────────────

    private DataTable Sensors()
    {
        var t = _ctx.Datasets.CreateTable("readings", Schema.Builder().Key("id", DataType.Int32)
            .Add(new Field("machine", DataType.String).WithRole(FieldRoles.EntityId).WithSemanticType("machine"))
            .Add(new Field("time", DataType.Timestamp).WithRole(FieldRoles.EventTime)).Add("temp", DataType.Float64).Build());
        int n = 0;
        foreach (var m in new[] { "M1", "M2" })
            for (int h = 0; h < 48; h++)
                t.Insert(R(("id", ++n), ("machine", m), ("time", T0.AddHours(h)), ("temp", (m == "M1" ? 50.0 : 60.0) + h * 0.1 + (h % 2) * 0.05 + (m == "M1" && h == 30 ? 25 : 0))));
        return t;
    }

    [Fact]
    public void Time_Series_Model_Windows_Smoothing_Trend_Anomalies_Forecast_And_AsOf()
    {
        Sensors();
        var ts = TimeSeries.Of(_ctx, "readings");
        Assert.Equal("time", ts.Time);
        Assert.Equal("machine", ts.Series);
        var windows = _ctx.Queries.Execute(ts.Window(TimeSpan.FromHours(6)).Plan);
        Assert.Equal(16, windows.Count);                                               // 8 windows × 2 machines
        var latest = _ctx.Queries.Execute(ts.Latest().Plan);
        Assert.Equal(2, latest.Count);
        Assert.All(latest.Column("time"), t => Assert.Equal(T0.AddHours(47), t));
        Assert.Equal(24, _ctx.Queries.Execute(ts.Between(T0, T0.AddHours(12)).Plan).Count);

        OperatorResult Run(string op, params (string, object)[] p) => _ctx.Jobs.RunAndWait(op, new Dictionary<string, OperatorInput> { ["input"] = "readings" }, p.ToDictionary(x => x.Item1, x => x.Item2));
        var anomalies = Run("anomaly_detection", ("time", "time"), ("value", "temp"), ("series", "machine"));
        Assert.Equal(1L, anomalies.Metrics["anomalies"]);
        var flagged = anomalies.Table("output").Rows.Single(r => (bool)r[anomalies.Table("output").Index("is_anomaly")]);
        Assert.Equal(T0.AddHours(30), flagged[2]);
        var trend = Run("trend", ("time", "time"), ("value", "temp"), ("series", "machine")).Table("output");
        Assert.InRange((double)trend.Rows.Single(r => (string)r[0] == "M2")[1], 2.39, 2.41);   // 0.1 per hour = 2.4 per day
        var smooth = Run("smooth", ("time", "time"), ("value", "temp"), ("series", "machine"), ("window", 2)).Table("output");
        Assert.Equal(50.075, (double)smooth.Rows[1][smooth.Index("temp_smooth")], 9);   // mean of 50.0 and 50.15
        var fc = Run("forecast", ("time", "time"), ("value", "temp"), ("series", "machine"), ("horizon", 3)).Table("output");
        Assert.Equal(6, fc.Count);
        Assert.Equal(T0.AddHours(48), fc.Rows.First(r => (string)r[0] == "M2")[1]);

        var events = _ctx.Datasets.CreateTable("events", Schema.Builder().Key("eid", DataType.Int32).Add("machine", DataType.String).Add("at", DataType.Timestamp).Build());
        events.Insert(R(("eid", 1), ("machine", "M1"), ("at", T0.AddHours(10).AddMinutes(30))));
        events.Insert(R(("eid", 2), ("machine", "M2"), ("at", T0.AddMinutes(-5))));
        var asof = _ctx.Jobs.RunAndWait("asof_join", new Dictionary<string, OperatorInput> { ["left"] = "events", ["right"] = "readings" },
            new Dictionary<string, object> { ["left_time"] = "at", ["right_time"] = "time", ["by"] = "machine" }).Table("output");
        Assert.Equal(T0.AddHours(10), asof.Rows.Single(r => (int)r[0] == 1)[asof.Index("time")]);   // the reading just before
        Assert.Null(asof.Rows.Single(r => (int)r[0] == 2)[asof.Index("time")]);                    // nothing before
    }

    // ── Spatial analytics ────────────────────────────────────────

    [Fact]
    public void Spatial_Clustering_Grid_Aggregation_And_Nearest()
    {
        var pts = _ctx.Datasets.CreateTable("pts", Schema.Builder().Key("id", DataType.Int32).Add("g", DataType.Geometry).Add("w", DataType.Float64).Build());
        int n = 0;
        foreach (var (cx, cy) in new[] { (0.0, 0.0), (100.0, 100.0) })
            for (int i = 0; i < 5; i++) pts.Insert(R(("id", ++n), ("g", Geometry.Point(cx + i * 0.5, cy + i * 0.3)), ("w", 1.0)));
        pts.Insert(R(("id", ++n), ("g", Geometry.Point(50, 50)), ("w", 9.0)));          // noise
        var cl = _ctx.Jobs.RunAndWait("spatial_cluster", new Dictionary<string, OperatorInput> { ["input"] = "pts" }, new Dictionary<string, object> { ["geometry"] = "g", ["eps"] = 1.0, ["min_points"] = 3 });
        Assert.Equal(2L, cl.Metrics["clusters"]);
        Assert.Equal(-1, cl.Table("output").Rows.Single(r => (int)r[0] == 11)[3]);
        var grid = _ctx.Jobs.RunAndWait("grid_aggregate", new Dictionary<string, OperatorInput> { ["input"] = "pts" }, new Dictionary<string, object> { ["geometry"] = "g", ["cell_size"] = 10.0, ["value"] = "w" }).Table("output");
        Assert.Equal(3, grid.Count);
        Assert.Equal(9.0, grid.Rows.Single(r => (long)r[0] == 5)[4]);
        var sites = _ctx.Datasets.CreateTable("sites", Schema.Builder().Key("site", DataType.String).Add("loc", DataType.Geometry).Build());
        sites.Insert(R(("site", "A"), ("loc", Geometry.Point(1, 1)))); sites.Insert(R(("site", "B"), ("loc", Geometry.Point(99, 99))));
        var near = _ctx.Jobs.RunAndWait("nearest", new Dictionary<string, OperatorInput> { ["input"] = "pts", ["targets"] = "sites" },
            new Dictionary<string, object> { ["geometry"] = "g", ["target_geometry"] = "loc", ["target_key"] = "site" }).Table("output");
        Assert.Equal("A", near.Rows.Single(r => (int)r[0] == 1)[near.Index("nearest_site")]);
        Assert.Equal("B", near.Rows.Single(r => (int)r[0] == 6)[near.Index("nearest_site")]);
    }

    // ── Cross-model ──────────────────────────────────────────────

    [Fact]
    public void One_Entity_Across_Table_Graph_Time_Series_And_Space()
    {
        Sensors();
        var machines = _ctx.Datasets.CreateTable("machines", Schema.Builder()
            .Add(new Field("machine_id", DataType.String, false).WithRole(FieldRoles.EntityId).WithSemanticType("machine")).Add("model", DataType.String).PrimaryKey("machine_id").Build());
        machines.Insert(R(("machine_id", "M1"), ("model", "X100"))); machines.Insert(R(("machine_id", "M2"), ("model", "X200")));
        var plant = _ctx.Datasets.CreateGraph("plant");
        plant.AddNode("M1"); plant.AddNode("M2"); plant.AddNode("PUMP-7"); plant.AddEdge("M1", "PUMP-7", "feeds"); plant.AddEdge("M2", "M1", "feeds");
        var sites = _ctx.Datasets.CreateTable("locations", Schema.Builder().Key("machine", DataType.String).Add("pos", DataType.Geometry).Build());
        sites.Insert(R(("machine", "M1"), ("pos", Geometry.Point(10.7, 59.9, "EPSG:4326"))));
        _ctx.Identity.Map("machine", "plant", "id");
        _ctx.Identity.Map("machine", "locations", "machine");
        // readings.machine and machines.machine_id are declared by their schemas (EntityId role + semantic type).

        var m1 = _ctx.Entity("machine", "M1");                                      // SPEC §5.4: select Machine-001…
        Assert.Equal("X100", m1.Attributes.Single()["model"]);                       // … its attributes,
        Assert.Equal(new[] { "M2", "PUMP-7" }, m1.Related.Select(n => (string)n["id"]).OrderBy(x => x));   // related devices,
        Assert.Equal(48, m1.History.Count());                                        // sensor history (newest first),
        Assert.Equal(T0.AddHours(47), m1.History.First()["time"]);
        Assert.Equal(10.7, m1.Locations.Single().X);                                 // and location.
        Assert.Null(_ctx.Entity("machine", "PUMP-7")["machines"]);                    // no guessing: only mapped datasets

        var joined = _ctx.Queries.Execute(_ctx.EntityJoin("machines", "locations", "machine").Plan);
        Assert.Equal(1, joined.Count);

        var g2t = _ctx.Jobs.RunAndWait("graph_to_table", new Dictionary<string, OperatorInput> { ["graph"] = "plant" }).Table("output");
        Assert.Equal(2, g2t.Count);
        var links = _ctx.Datasets.CreateTable("links", Schema.Builder().Key("n", DataType.Int32).Add("a", DataType.String).Add("b", DataType.String).Add("w", DataType.Float64).Build());
        links.Insert(R(("n", 1), ("a", "x"), ("b", "y"), ("w", 2.0))); links.Insert(R(("n", 2), ("a", "y"), ("b", "z"), ("w", 3.0)));
        var t2g = _ctx.Jobs.RunAndWait("table_to_graph", new Dictionary<string, OperatorInput> { ["input"] = "links" }, new Dictionary<string, object> { ["from"] = "a", ["to"] = "b" });
        Assert.Equal(3, t2g.Table("nodes").Count);
        Assert.Equal(2, t2g.Table("edges").Count);
    }

    // ── Machine learning and optimization ────────────────────────

    private sealed class Doubler : IInferenceModel
    {
        public string Name => "doubler";
        public DataType OutputType => DataType.Float64;
        public IReadOnlyList<object> Predict(RowSet rows, CancellationToken ct) => rows.Rows.Select(r => (object)((double)r[1] * 2)).ToList();
    }

    private sealed class CharEmbedding : IEmbeddingProvider
    {
        public string Name => "chars";
        public IReadOnlyList<float[]> Embed(IReadOnlyList<string> texts, CancellationToken ct) => texts.Select(t => new[] { (float)t.Length, t.Count(char.IsUpper) }).ToList();
    }

    [Fact]
    public void Clustering_Classification_Inference_Embeddings_And_Linear_Programs()
    {
        var pts = _ctx.Datasets.CreateTable("data", Schema.Builder().Key("id", DataType.Int32).Add("x", DataType.Float64).Add("y", DataType.Float64).Add("label", DataType.Bool).Add("text", DataType.String).Build());
        var rng = new Random(3);
        for (int i = 0; i < 60; i++)
        {
            bool b = i % 2 == 0;
            pts.Insert(R(("id", i), ("x", (b ? 5.0 : 0.0) + rng.NextDouble()), ("y", (b ? 5.0 : 0.0) + rng.NextDouble()), ("label", b), ("text", b ? "Big" : "small")));
        }
        var km = _ctx.Jobs.RunAndWait("kmeans", new Dictionary<string, OperatorInput> { ["input"] = "data" }, new Dictionary<string, object> { ["features"] = new[] { "x", "y" }, ["k"] = 2 },
            new ExecutionOptions { Seed = 1 });
        var labels = km.Table("output").Rows.GroupBy(r => (bool)r[3]).Select(g => g.Select(r => r[5]).Distinct().Count()).ToList();
        Assert.All(labels, c => Assert.Equal(1, c));                                    // each true class lands in one cluster
        var lr = _ctx.Jobs.RunAndWait("logistic_regression", new Dictionary<string, OperatorInput> { ["input"] = "data" }, new Dictionary<string, object> { ["target"] = "label", ["features"] = new[] { "x", "y" } });
        Assert.Equal(1.0, (double)lr.Metrics["accuracy"]);
        _ctx.Datasets.CreateTable("model", lr.Table("model").Schema).InsertMany(lr.Table("model").Rows.Select(r => (IDictionary<string, object>)lr.Table("model").Schema.Fields.Select((f, i) => (f.Name, r[i])).ToDictionary(x => x.Name, x => x.Item2)));
        var pred = _ctx.Jobs.RunAndWait("predict", new Dictionary<string, OperatorInput> { ["input"] = "data", ["model"] = "model" }).Table("output");
        Assert.All(pred.Rows, r => Assert.Equal(r[3], r[pred.Index("prediction")]));

        InferenceModels.Register(_ctx, new Doubler());
        var doubled = _ctx.Jobs.RunAndWait("predict", new Dictionary<string, OperatorInput> { ["input"] = Query.From("data").Select("id", "x") }, new Dictionary<string, object> { ["model_name"] = "doubler" }).Table("output");
        Assert.Equal((double)doubled[0, "x"] * 2, doubled[0, "prediction"]);
        InferenceModels.Register(_ctx, new CharEmbedding());
        var emb = _ctx.Jobs.RunAndWait("embed", new Dictionary<string, OperatorInput> { ["input"] = "data" }, new Dictionary<string, object> { ["field"] = "text", ["provider"] = "chars" }).Table("output");
        Assert.Equal(new object[] { 3.0, 1.0 }, ((IEnumerable<object>)emb[0, "embedding"]).ToArray());

        // max 3x + 5y  s.t.  x ≤ 4, 2y ≤ 12, 3x + 2y ≤ 18  →  x = 2, y = 6, 36
        var obj = _ctx.Datasets.CreateTable("obj", Schema.Builder().Add("variable", DataType.String).Add("coefficient", DataType.Float64).Build());
        obj.Insert(R(("variable", "x"), ("coefficient", 3.0))); obj.Insert(R(("variable", "y"), ("coefficient", 5.0)));
        var cons = _ctx.Datasets.CreateTable("cons", Schema.Builder().Add("constraint", DataType.String).Add("variable", DataType.String).Add("coefficient", DataType.Float64).Add("op", DataType.String).Add("rhs", DataType.Float64).Build());
        foreach (var (c, v, k, op, rhs) in new[] { ("c1", "x", 1.0, "<=", 4.0), ("c2", "y", 2.0, "<=", 12.0), ("c3", "x", 3.0, "<=", 18.0), ("c3", "y", 2.0, "<=", 18.0) })
            cons.Insert(R(("constraint", c), ("variable", v), ("coefficient", k), ("op", op), ("rhs", rhs)));
        var lp = _ctx.Jobs.RunAndWait("linear_program", new Dictionary<string, OperatorInput> { ["objective"] = "obj", ["constraints"] = "cons" });
        Assert.Equal(36.0, (double)lp.Metrics["objective"], 9);
        Assert.Equal(2.0, (double)lp.Table("solution").Rows.Single(r => (string)r[0] == "x")[1], 9);
        var infeasible = new LinearProgram { Objective = { ["x"] = 1 } };
        infeasible.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["x"] = 1 }, ">=", 5));
        infeasible.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["x"] = 1 }, "<=", 3));
        Assert.Equal("infeasible", new SimplexSolver().Solve(infeasible, default).Status);
        var min = new LinearProgram { Maximize = false, Objective = { ["a"] = 2, ["b"] = 3 } };
        min.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["a"] = 1, ["b"] = 1 }, ">=", 10));
        min.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["a"] = 1 }, "<=", 4));
        Assert.Equal(26.0, new SimplexSolver().Solve(min, default).Objective, 9);       // a = 4, b = 6
    }

    // ── Sampling and model registry ──────────────────────────────

    [Fact]
    public void Explicit_Sampling_Is_Reproducible_With_A_Seed()
    {
        var t = _ctx.Datasets.CreateTable("big", Schema.Builder().Key("id", DataType.Int32).Build());
        t.InsertMany(Enumerable.Range(0, 1000).Select(i => (IDictionary<string, object>)R(("id", i))));
        var a = _ctx.Queries.Execute(Query.From("big").Sample(50, seed: 7).Plan);
        var b = _ctx.Queries.Execute(Query.From("big").Sample(50, seed: 7).Plan);
        Assert.Equal(50, a.Count);
        Assert.Equal(a.Column("id"), b.Column("id"));
        Assert.True(a.IsDeterministic);
        Assert.False(_ctx.Queries.Execute(Query.From("big").Sample(50).Plan).IsDeterministic);
        Assert.InRange(_ctx.Queries.Execute(Query.From("big").SampleFraction(0.1, seed: 1).Plan).Count, 60, 140);
        Assert.Equal(Query.From("big").Sample(5, 3).Plan.ToJsonText(), PlanNode.Parse(Query.From("big").Sample(5, 3).Plan.ToJsonText()).ToJsonText());
    }

    private sealed class Hexagons : IDataModelProvider
    {
        public string Name => "h3";
        public string Description => "H3 cell ids";
        public ModelMatch Match(Schema s) => s.Contains("h3") ? ModelMatch.Yes(new Dictionary<string, string> { ["cell"] = "h3" }) : ModelMatch.No("no h3 field");
    }

    [Fact]
    public void Model_Providers_Classify_Datasets_And_Are_Extensible()
    {
        Sensors();
        var kinds = _ctx.Models.Classify("readings");
        Assert.True(kinds.ContainsKey("tabular"));
        Assert.Equal("machine", kinds["time-series"].Roles["series"]);
        _ctx.Models.Register(new Hexagons());
        var h = _ctx.Datasets.CreateTable("cells", Schema.Builder().Add("h3", DataType.String).Build());
        Assert.True(_ctx.Models.Classify("cells").ContainsKey("h3"));
        Assert.Contains(_ctx.Extensions.For(ExtensionPoints.DataModel), e => e.Descriptor.Name.StartsWith("h3"));
        var g = _ctx.Datasets.CreateGraph("g");
        Assert.True(_ctx.Models.Classify("g").ContainsKey("graph"));
    }
}
