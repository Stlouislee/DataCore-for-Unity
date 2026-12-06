using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Models;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Quality;
using Xunit;

namespace DataCore.Tests.Models;

/// <summary>Independent review probes for PR #176. Each asserts CORRECT behaviour; a failure is a bug.</summary>
public class P7RegressionTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    public void Dispose() => _ctx.Dispose();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static readonly DateTimeOffset T0 = new(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private static Coordinate C(double x, double y) => new(x, y);
    private object Ev(ScalarExpr e) => _ctx.Queries.Execute(Query.Values(Schema.Builder().Add("x", DataType.Int32).Build(), new object[] { 1 }).Extend(new NamedExpr("v", e)).Plan)[0, "v"];

    // ── Simplex ──

    [Fact]
    public void Simplex_Degenerate_Artificial_Left_In_Basis_Gives_Infeasible_Optimum()
    {
        // min x + 2y + 4z  s.t. 2x + 2z >= 6, -x - z >= -3   (i.e. x + z = 3)  → x = 3, obj = 3 (scipy/HiGHS)
        var lp = new LinearProgram { Maximize = false, Objective = { ["x"] = 1, ["y"] = 2, ["z"] = 4 } };
        lp.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["x"] = 2, ["z"] = 2 }, ">=", 6));
        lp.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["x"] = -1, ["z"] = -1 }, ">=", -3));
        var s = new SimplexSolver().Solve(lp, default);
        Assert.Equal("optimal", s.Status);
        Assert.Equal(3.0, s.Objective, 6);
    }

    [Fact]
    public void Simplex_Redundant_Constraint_Gives_Infeasible_Point()
    {
        // max -y  s.t. y >= 6, x + y <= 6, x + y <= 6  → y = 6, x = 0, obj = -6
        var lp = new LinearProgram { Maximize = true, Objective = { ["x"] = 0, ["y"] = -1 } };
        lp.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["y"] = 1 }, ">=", 6));
        lp.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["x"] = 1, ["y"] = 1 }, "<=", 6));
        lp.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["x"] = 1, ["y"] = 1 }, "<=", 6));
        var s = new SimplexSolver().Solve(lp, default);
        Assert.Equal("optimal", s.Status);
        Assert.Equal(6.0, s.Values["y"], 6);
        Assert.Equal(-6.0, s.Objective, 6);
    }

    [Fact]
    public void Simplex_Reports_Unbounded_For_A_Bounded_Problem()
    {
        // min -x  s.t. x - 2y >= 4, 2x - y <= 8, 2x - 4y >= 8  → optimum -4 (x = 4, y = 0)
        var lp = new LinearProgram { Maximize = false, Objective = { ["x"] = -1, ["y"] = 0 } };
        lp.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["x"] = 1, ["y"] = -2 }, ">=", 4));
        lp.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["x"] = 2, ["y"] = -1 }, "<=", 8));
        lp.Constraints.Add(new LinearConstraint(new Dictionary<string, double> { ["x"] = 2, ["y"] = -4 }, ">=", 8));
        var s = new SimplexSolver().Solve(lp, default);
        Assert.Equal("optimal", s.Status);
        Assert.Equal(-4.0, s.Objective, 6);
    }

    // ── Geometry ──

    [Fact]
    public void Within_Line_Crossing_Out_Of_Concave_Polygon_Is_False()
    {
        var u = Geometry.Polygon(new[] { new[] { C(0, 0), C(3, 0), C(3, 3), C(2, 3), C(2, 1), C(1, 1), C(1, 3), C(0, 3) } });
        var line = Geometry.LineString(new[] { C(0.5, 2.5), C(2.5, 2.5) });   // both ends in the arms, middle in the notch
        Assert.False(SpatialOps.Within(line, u));
    }

    [Fact]
    public void Within_Polygon_Covering_A_Hole_Is_False()
    {
        var holed = Geometry.Polygon(new[] { new[] { C(0, 0), C(10, 0), C(10, 10), C(0, 10) }, new[] { C(4, 4), C(6, 4), C(6, 6), C(4, 6) } });
        var inner = Geometry.Polygon(new[] { new[] { C(3, 3), C(7, 3), C(7, 7), C(3, 7) } });
        Assert.False(SpatialOps.Within(inner, holed));
    }

    [Fact]
    public void Point_On_Line_Interior_Is_Within_The_Line()
    {
        Assert.True(SpatialOps.Within(Geometry.Point(1, 1), Geometry.LineString(new[] { C(0, 0), C(2, 2) })));
    }

    [Fact]
    public void Centroid_Of_Square_Is_Its_Centre()
    {
        var sq = Geometry.Polygon(new[] { new[] { C(0, 0), C(2, 0), C(2, 2), C(0, 2) } });
        var c = SpatialOps.Centroid(sq);
        Assert.Equal(1.0, c.X, 9);
        Assert.Equal(1.0, c.Y, 9);
    }

    [Fact]
    public void Geometry_Equality_Respects_Part_Structure()
    {
        var a = Geometry.Multi(GeometryKind.MultiLineString, new[] { Geometry.LineString(new[] { C(0, 0), C(1, 1), C(2, 2) }), Geometry.LineString(new[] { C(3, 3), C(4, 4) }) });
        var b = Geometry.Multi(GeometryKind.MultiLineString, new[] { Geometry.LineString(new[] { C(0, 0), C(1, 1) }), Geometry.LineString(new[] { C(2, 2), C(3, 3), C(4, 4) }) });
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Area_In_Epsg4326_Is_In_Square_Metres_Like_Length_And_Distance()
    {
        var sq = Geometry.Polygon(new[] { new[] { C(0, 0), C(1, 0), C(1, 1), C(0, 1) } }, "EPSG:4326");
        Assert.InRange(SpatialOps.Area(sq), 1.2e10, 1.25e10);   // ≈ 1.236e10 m² (spherical); currently 1.0 (square degrees)
    }

    [Fact]
    public void Ogc_Crs84_Urn_Normalizes_To_Wgs84()
    {
        Assert.Equal("EPSG:4326", CrsTransforms.Norm("urn:ogc:def:crs:OGC:1.3:CRS84"));
    }

    // ── Tensor ──

    [Fact]
    public void Int64_Tensor_Scaled_By_Fraction_Survives_Json_Round_Trip()
    {
        var t = new Tensor(new[] { 2 }, new double[] { 1, 3 }, "int64");
        var scaled = t.Map(v => v * 0.5);                              // what tensor_scale does
        Assert.Equal(scaled.Values, Tensor.FromJson(scaled.ToJson()).Values);
    }

    [Fact]
    public void Tensor_Reduce_Accepts_Negative_Axis()
    {
        var m = Tensor.Matrix(new double[,] { { 1, 2, 3 }, { 4, 5, 6 } });
        Assert.Equal(new double[] { 6, 15 }, m.Sum(-1).Values);
    }

    // ── Time series ──

    [Fact]
    public void Smooth_Keeps_Rows_With_Missing_Time()
    {
        var t = _ctx.Datasets.CreateTable("s", Schema.Builder().Key("id", DataType.Int32).Add("time", DataType.Timestamp).Add("v", DataType.Float64).Build());
        t.Insert(R(("id", 1), ("time", T0), ("v", 1.0)));
        t.Insert(R(("id", 2), ("time", null), ("v", 2.0)));
        t.Insert(R(("id", 3), ("time", T0.AddHours(1)), ("v", 3.0)));
        var r = _ctx.Jobs.RunAndWait("smooth", new Dictionary<string, OperatorInput> { ["input"] = "s" }, new Dictionary<string, object> { ["time"] = "time", ["value"] = "v" }).Table("output");
        Assert.Equal(3, r.Count);   // an "adds a column" operator must not silently drop rows
    }

    [Fact]
    public void AsOf_Tolerance_With_Numeric_Time_Is_In_Time_Units()
    {
        var l = _ctx.Datasets.CreateTable("l", Schema.Builder().Key("id", DataType.Int32).Add("t", DataType.Float64).Build());
        var rt = _ctx.Datasets.CreateTable("r", Schema.Builder().Key("rid", DataType.Int32).Add("t2", DataType.Float64).Add("v", DataType.Float64).Build());
        l.Insert(R(("id", 1), ("t", 10.0)));
        rt.Insert(R(("rid", 1), ("t2", 5.0), ("v", 42.0)));
        var r = _ctx.Jobs.RunAndWait("asof_join", new Dictionary<string, OperatorInput> { ["left"] = "l", ["right"] = "r" },
            new Dictionary<string, object> { ["left_time"] = "t", ["right_time"] = "t2", ["tolerance_seconds"] = 10.0 }).Table("output");
        Assert.Equal(42.0, r[0, "v"]);   // 5 s old, tolerance 10 s; currently (10-5)*86400 > 10 → null
    }

    // ── Profiling ──

    [Fact]
    public void Sampled_Distinct_Estimate_Does_Not_Inflate_Low_Cardinality()
    {
        var t = _ctx.Datasets.CreateTable("big", Schema.Builder().Key("id", DataType.Int32).Add("cat", DataType.String).Build());
        t.InsertMany(Enumerable.Range(0, 10_000).Select(i => (IDictionary<string, object>)R(("id", i), ("cat", (i % 3).ToString()))));
        var p = _ctx.Profiles.Get("big", new ProfileOptions { SampleSize = 100 });
        Assert.False(p.IsExact);
        Assert.InRange(p["cat"].Distinct, 3, 4);   // currently 3 * sqrt(100) = 30
    }

    [Fact]
    public void Date_Fields_Get_Temporal_Metrics()
    {
        var t = _ctx.Datasets.CreateTable("d", Schema.Builder().Key("id", DataType.Int32).Add("day", DataType.Date).Build());
        for (int i = 0; i < 5; i++) t.Insert(R(("id", i), ("day", new DateTime(2024, 1, 1 + i))));
        var f = _ctx.Profiles.Get("d")["day"];
        Assert.Equal("temporal", f.Kind);
        Assert.True(f.Metrics.ContainsKey("min"));   // DcDate values are skipped (only DateTimeOffset handled)
    }

    // ── Cross-model ──

    [Fact]
    public void Entity_With_A_Single_Reading_Still_Has_History()
    {
        var t = _ctx.Datasets.CreateTable("readings", Schema.Builder().Key("id", DataType.Int32)
            .Add(new Field("machine", DataType.String).WithRole(FieldRoles.EntityId).WithSemanticType("machine"))
            .Add(new Field("time", DataType.Timestamp).WithRole(FieldRoles.EventTime)).Add("temp", DataType.Float64).Build());
        t.Insert(R(("id", 1), ("machine", "M9"), ("time", T0), ("temp", 1.0)));
        var e = _ctx.Entity("machine", "M9");
        Assert.Single(e.History);       // currently classified "tabular" because Count == 1
        Assert.Empty(e.Attributes);
    }

    // ── Documents ──

    [Fact]
    public void Json_Length_Accepts_Its_Documented_Path_Argument()
    {
        Assert.Equal(2L, Ev(new CallExpr("json_length", new ScalarExpr[] { new LiteralExpr("{\"a\":[1,2]}"), new LiteralExpr("$.a") })));
    }

    [Fact]
    public void Json_Length_Of_Invalid_Json_Is_Null_Like_Json_Get()
    {
        Assert.Null(Ev(new CallExpr("json_length", new ScalarExpr[] { new LiteralExpr("not json") })));
    }
}

public class P7LowSeverityRegressionTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    public void Dispose() => _ctx.Dispose();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public void Validation_Edge_Cases()
    {
        var t = _ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("code", DataType.String).Add("a", DataType.String).Add("b", DataType.String).Build());
        t.Insert(R(("id", 1), ("code", "AB12x"), ("a", null), ("b", "x")));
        t.Insert(R(("id", 2), ("code", "AB12"), ("a", null), ("b", "x")));
        var parent = _ctx.Datasets.CreateTable("p", Schema.Builder().Add("name", DataType.String).Build());
        var child = _ctx.Datasets.CreateTable("c", Schema.Builder().Key("id", DataType.Int32).Add("pname", DataType.String).ForeignKey(new ForeignKey(new[] { "pname" }, "p")).Build());
        child.Insert(R(("id", 1), ("pname", "zz")));
        _ctx.Validation.Add(ValidationRule.Pattern("t", "code", "[A-Z]+[0-9]+"));
        _ctx.Validation.Add(ValidationRule.Unique("t", "a", "b"));
        var r = _ctx.Validation.Run(reportDataset: null);
        Assert.Single(r.Issues, i => i.Rule == "pattern(code)");                         // whole-value match: "AB12x" fails, "AB12" passes
        Assert.DoesNotContain(r.Issues, i => i.Rule == "unique(a,b)");                    // null in a composite key: not duplicates
        Assert.Contains(r.Issues, i => i.Rule == "schema.foreign_key" && i.Dataset == "c" && i.Message.Contains("no key"));   // no crash
    }

    [Fact]
    public void Operator_Input_Checks()
    {
        var t = _ctx.Datasets.CreateTable("docs", Schema.Builder().Key("id", DataType.Int32).Add("doc", DataType.String).Build());
        t.Insert(R(("id", 1), ("doc", "{\"id\": 5}")));
        Assert.ThrowsAny<Exception>(() => _ctx.Jobs.RunAndWait("flatten_json", new Dictionary<string, OperatorInput> { ["input"] = "docs" }, new Dictionary<string, object> { ["field"] = "doc" }));
        Assert.NotNull(_ctx.Jobs.RunAndWait("flatten_json", new Dictionary<string, OperatorInput> { ["input"] = "docs" }, new Dictionary<string, object> { ["field"] = "doc", ["prefix"] = "doc_" }));

        var obj = _ctx.Datasets.CreateTable("obj", Schema.Builder().Key("var", DataType.String).Add("c", DataType.Float64).Build());
        obj.Insert(R(("var", "x"), ("c", 1.0)));
        var cons = _ctx.Datasets.CreateTable("cons", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Add("var", DataType.String).Add("a", DataType.Float64)
            .Add("op", DataType.String).Add("rhs", DataType.Float64).Build());
        cons.Insert(R(("id", 1), ("name", "c1"), ("var", "x"), ("a", 1.0), ("op", "<="), ("rhs", 4.0)));
        cons.Insert(R(("id", 2), ("name", "c1"), ("var", "x"), ("a", 1.0), ("op", "<="), ("rhs", 4.0)));   // x appears twice: 2x ≤ 4
        var sol = _ctx.Jobs.RunAndWait("linear_program", new Dictionary<string, OperatorInput> { ["objective"] = "obj", ["constraints"] = Query.From("cons").Select("name", "var", "a", "op", "rhs") }).Table("solution");
        Assert.Equal(2.0, (double)sol.Rows.First(r => (string)r[0] == "x")[1], 9);
        cons.Insert(R(("id", 3), ("name", "c1"), ("var", "x"), ("a", 1.0), ("op", ">="), ("rhs", 4.0)));
        Assert.ThrowsAny<Exception>(() => _ctx.Jobs.RunAndWait("linear_program", new Dictionary<string, OperatorInput> { ["objective"] = "obj", ["constraints"] = Query.From("cons").Select("name", "var", "a", "op", "rhs") }));
    }

    [Fact]
    public void Replacing_A_Model_Leaves_One_Registration()
    {
        var first = _ctx.Models.All.First();                                             // created on first use
        int before = _ctx.Extensions.For(ExtensionPoints.DataModel).Count;
        Assert.Equal(5, before);
        _ctx.Models.Register(first);
        Assert.Equal(before, _ctx.Extensions.For(ExtensionPoints.DataModel).Count);
    }
}

public class TextSearchCjkTests
{
    [Fact]
    public void Cjk_Text_Is_Searchable_Without_Spaces()
    {
        Assert.True(TextSearch.Score("DataCore 是一个数据平台", "数据") >= 1);
        Assert.True(TextSearch.Score("DataCore 是一个数据平台", "数据平台 datacore") >= 1);
        Assert.True(TextSearch.Score("DataCore 是一个数据平台", "图表") < 1);
        Assert.Equal(new[] { "hello", "world" }, TextSearch.Words("Hello, world!"));
    }
}
