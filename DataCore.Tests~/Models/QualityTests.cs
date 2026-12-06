using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Agent;
using AroAro.DataCore.Model;
using AroAro.DataCore.Models;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Quality;
using AroAro.DataCore.Serialization;
using Xunit;

namespace DataCore.Tests.Models;

/// <summary>CHECKLIST P7 (quality): 4-06, 13.1-01…08, 13.2-01…07, 15.1-02, 20-09, 20-10.</summary>
public class QualityTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static readonly DateTimeOffset T0 = new(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);
    public void Dispose() => _ctx.Dispose();

    private DataTable Customers()
    {
        var t = _ctx.Datasets.CreateTable("customers", Schema.Builder().Key("id", DataType.Int32)
            .Add("segment", DataType.Categorical).Add("phone", DataType.String).Add("spend", DataType.Float64)
            .Add(new Field("seen", DataType.Timestamp).WithRole(FieldRoles.EventTime)).Add("home", DataType.Geometry).Build());
        for (int i = 0; i < 100; i++)
            t.Insert(R(("id", i), ("segment", i % 4 == 0 ? "gold" : "basic"), ("phone", i % 10 == 0 ? null : $"+47 {i:000}-{i * 7 % 1000:000}"),
                ("spend", i == 99 ? 10_000.0 : 100.0 + i), ("seen", T0.AddHours(i < 50 ? i : i + 10)), ("home", Geometry.Point(10 + i % 10 * 0.1, 59 + i / 10 * 0.1, "EPSG:4326"))));
        return t;
    }

    [Fact]
    public void Profiles_Cover_Every_Kind_Of_Field()
    {
        var t = Customers();
        var p = _ctx.Profiles.Get("customers");
        Assert.True(p.IsExact);
        Assert.Equal(100, p.TotalRows);
        Assert.Equal(t.Version, p.Version);
        Assert.True(p.EstimatedBytes > 0);
        Assert.NotNull(p.LastModified);
        var id = p["id"];
        Assert.True(id.IsUnique);
        var spend = p["spend"];
        Assert.Equal("numeric", spend.Kind);
        Assert.Equal(1L, spend.Metrics["outliers"]);                                     // the 10,000
        Assert.Equal(149.5, (double)spend.Metrics["median"], 9);
        Assert.Equal(10, ((List<object>)spend.Metrics["histogram"]).Count);
        var seg = p["segment"];
        Assert.Equal("categorical", seg.Kind);
        Assert.Equal(2L, seg.Metrics["cardinality"]);
        Assert.Equal("basic: 75", ((List<object>)seg.Metrics["top_values"])[0]);
        var phone = p["phone"];
        Assert.Equal(10, phone.Missing);
        Assert.Equal(0.1, phone.MissingRate, 9);
        Assert.Equal("+9 9-9 (90)", ((List<object>)phone.Metrics["patterns"])[0]);
        var seen = p["seen"];
        Assert.Equal(3600.0, seen.Metrics["median_interval_seconds"]);
        Assert.Equal(1L, seen.Metrics["gaps"]);                                          // the 10-hour hole
        Assert.Equal(T0.AddHours(49), seen.Metrics["largest_gap_from"]);
        var home = p["home"];
        Assert.Equal("spatial", home.Kind);
        Assert.Equal("EPSG:4326", home.Metrics["crs"]);
        Assert.Equal(1.0, (double)home.Metrics["coverage"], 9);
        Assert.Contains("10", (string)home.Metrics["bounds"]);
    }

    [Fact]
    public void Sampled_Profiles_Are_Estimates_And_Profiles_Follow_The_Version()
    {
        var t = Customers();
        var s = _ctx.Profiles.Get("customers", new ProfileOptions { SampleSize = 20, Seed = 3 });
        Assert.False(s.IsExact);
        Assert.Equal(20, s.ProfiledRows);
        Assert.Equal(100, s["id"].Count);                                               // scaled to the dataset
        var exact = _ctx.Profiles.Get("customers");
        Assert.Same(exact, _ctx.Profiles.Get("customers"));                             // cached for the version
        t.Insert(R(("id", 1000), ("segment", "gold"), ("spend", 1.0), ("seen", T0)));
        var after = _ctx.Profiles.Get("customers");
        Assert.NotSame(exact, after);
        Assert.Equal(101, after.TotalRows);
    }

    private sealed class PhoneCountry : IDataProfiler
    {
        public string Name => "phone";
        public bool Applies(Field f) => f.Name == "phone";
        public IReadOnlyDictionary<string, object> Profile(Field f, IReadOnlyList<object> values)
            => new Dictionary<string, object> { ["norwegian"] = (long)values.Count(v => v is string s && s.StartsWith("+47")) };
    }

    [Fact]
    public void Graph_Profiles_And_Custom_Profilers()
    {
        Customers();
        _ctx.Profiles.Register(new PhoneCountry());
        Assert.Equal(90L, _ctx.Profiles.Get("customers")["phone"].Metrics["phone.norwegian"]);
        var g = _ctx.Datasets.CreateGraph("g");
        foreach (var n in new[] { "a", "b", "c", "d" }) g.AddNode(n);
        g.AddEdge("a", "b"); g.AddEdge("b", "c");
        var gp = _ctx.Profiles.Get("g");
        Assert.Equal(4L, gp.Graph["nodes"]);
        Assert.Equal(2L, gp.Graph["edges"]);
        Assert.Equal(2L, gp.Graph["components"]);
        Assert.Equal(1L, gp.Graph["isolated"]);
        Assert.Equal(2L, gp.Graph["max_degree"]);
        // Agents get the same profile.
        var tool = new AgentToolbox(_ctx).Invoke("get_profile", JsonNode.Parse("{\"name\":\"g\"}"));
        Assert.Equal(2, tool["graph"]["edges"].AsInt64());
    }

    private sealed class NoWeekendOrders : IDataValidator
    {
        public string Name => "no-weekend-orders";
        public bool Applies(Dataset d) => d.Name == "orders";
        public IEnumerable<ValidationIssue> Validate(DataContext c, Dataset d)
            => ((DataTable)d).Records.Where(r => ((DateTimeOffset)r["placed"]).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                .Select(r => new ValidationIssue(Name, d.Name, r.Key, "placed", r["placed"], "placed on a weekend", IssueSeverity.Warning));
    }

    [Fact]
    public void Validation_Finds_Every_Kind_Of_Issue_And_Writes_A_Queryable_Table()
    {
        var customers = _ctx.Datasets.CreateTable("c", Schema.Builder().Key("id", DataType.Int32).Add("email", DataType.String).Build());
        customers.Insert(R(("id", 1), ("email", "a@x.org"))); customers.Insert(R(("id", 2), ("email", "not-an-email")));
        var orders = _ctx.Datasets.CreateTable("orders", Schema.Builder().Key("oid", DataType.Int32).Add("cid", DataType.Int32)
            .Add(new Field("amount", DataType.Decimal).WithUnit("EUR").WithSemanticType("money")).Add("start", DataType.Timestamp).Add("end", DataType.Timestamp)
            .Add("placed", DataType.Timestamp).ForeignKey(new ForeignKey(new[] { "cid" }, "c")).Build());
        orders.Insert(R(("oid", 1), ("cid", 1), ("amount", 10m), ("start", T0), ("end", T0.AddDays(1)), ("placed", T0)));                 // 2024-06-01 is a Saturday
        orders.Insert(R(("oid", 2), ("cid", 9), ("amount", -5m), ("start", T0.AddDays(2)), ("end", T0.AddDays(1)), ("placed", T0.AddDays(2))));
        var refunds = _ctx.Datasets.CreateTable("refunds", Schema.Builder().Key("rid", DataType.Int32).Add(new Field("amount", DataType.Decimal).WithUnit("USD").WithSemanticType("money")).Build());

        _ctx.Validation.Add(ValidationRule.Range("orders", "amount", min: 0m));
        _ctx.Validation.Add(ValidationRule.Pattern("c", "email", "^[^@]+@[^@]+$"));
        _ctx.Validation.Add(ValidationRule.Expression("orders", "start_before_end", new BinaryExpr(BinaryOperator.LessOrEqual, new ColumnExpr("start"), new ColumnExpr("end"))));
        _ctx.Validation.Add(ValidationRule.Unique("c", "email"));
        _ctx.Validation.Add(ValidationRule.AllowedValues("orders", "cid", 1, 2, 3));
        _ctx.Validation.Add(new NoWeekendOrders());

        var report = _ctx.Validation.Run();
        Assert.False(report.IsValid);
        string Rules() => string.Join(",", report.Issues.Select(i => i.Rule).OrderBy(x => x));
        Assert.Contains(report.Issues, i => i.Rule == "schema.foreign_key" && i.Key.Equals(orders.Find(2).Key));
        Assert.Contains(report.Issues, i => i.Rule == "range(amount)");
        Assert.Contains(report.Issues, i => i.Rule == "pattern(email)" && (string)i.Value == "not-an-email");
        Assert.Contains(report.Issues, i => i.Rule == "start_before_end" && i.Key.Equals(orders.Find(2).Key));
        Assert.Contains(report.Issues, i => i.Rule == "allowed(cid)");
        Assert.Contains(report.Issues, i => i.Rule == "no-weekend-orders" && i.Severity == IssueSeverity.Warning);
        Assert.Contains(report.Issues, i => i.Rule == "consistency.unit" && i.Dataset == "refunds");

        // The issues are data: query, view, bind them.
        var byRule = _ctx.Queries.Execute(Query.From("_validation").GroupBy("rule").Aggregate(Agg.Count("n")).OrderBy("rule").Plan);
        Assert.Equal(report.Issues.Select(i => i.Rule).Distinct().Count(), byRule.Count);
        var errors = _ctx.Views.Define("errors", Query.From("_validation").Where("severity", CompareOp.Equal, "error").Aggregate(Agg.Count("n")).Plan);
        long before = (long)errors.Result[0, "n"];
        orders.Patch(2, R(("cid", 1), ("amount", 5m), ("start", T0)));
        _ctx.Validation.Run();
        Assert.True((long)errors.Result[0, "n"] < before);                               // re-running replaces the table; views follow
        Assert.Contains(_ctx.Extensions.For(ExtensionPoints.Validator), e => e.Descriptor.Name.StartsWith("no-weekend-orders"));
    }

    [Fact]
    public void Schema_Type_And_Crs_Checks()
    {
        var t = _ctx.Datasets.CreateTable("places", Schema.Builder().Key("id", DataType.Int32).Add(new Field("pos", DataType.Geometry).WithCrs("EPSG:4326")).Build());
        t.Insert(R(("id", 1), ("pos", Geometry.Point(10, 59, "EPSG:4326"))));
        t.Insert(R(("id", 2), ("pos", Geometry.Point(1_100_000, 8_200_000, "EPSG:3857"))));
        var r = _ctx.Validation.Run("places", reportDataset: null);
        Assert.Contains(r.Issues, i => i.Rule == "schema.crs" && i.Key.Equals(t.Find(2).Key));
        Assert.Contains(r.Issues, i => i.Rule == "consistency.crs");
        Assert.False(_ctx.Datasets.Contains("_validation"));                             // no report table asked for
    }
}
