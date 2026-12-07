using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;
using Xunit;
using static AroAro.DataCore.Plan.CompareOp;

namespace DataCore.Tests.Plan;

/// <summary>CHECKLIST 7.2-20: the relational IR maps to Substrait plans (JSON form) and back.</summary>
public class SubstraitTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    public void Dispose() => _ctx.Dispose();

    public SubstraitTests()
    {
        var o = _ctx.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Add("cust", DataType.Int32).Add("amount", DataType.Decimal)
            .Add("day", DataType.Date).Add("note", DataType.String).Build());
        var c = _ctx.Datasets.CreateTable("customers", Schema.Builder().Key("cid", DataType.Int32).Add("region", DataType.String).Build());
        for (int i = 1; i <= 30; i++) o.Insert(R(("id", i), ("cust", i % 4), ("amount", i * 2.5m - 10m), ("day", new DcDate(19000 + i)), ("note", i % 5 == 0 ? null : "n" + i)));
        foreach (var (id, region) in new[] { (0, "north"), (1, "south"), (2, "north") }) c.Insert(R(("cid", id), ("region", region)));
    }

    public static IEnumerable<object[]> Plans()
    {
        Query Q(string t) => Query.From(t);
        yield return new object[] { "filter+project+sort+fetch", Q("orders").Where("amount", Greater, 20m).Where(new UnaryExpr(UnaryOperator.IsNotNull, new ColumnExpr("note")))
            .Select("id", "amount").OrderByDescending("amount").Limit(5).Plan };
        yield return new object[] { "extend+arith+case", Q("orders").Extend(new NamedExpr("double", new BinaryExpr(BinaryOperator.Multiply, new ColumnExpr("amount"), new LiteralExpr(2m))),
            new NamedExpr("size", new CaseExpr(new[] { ((ScalarExpr)new BinaryExpr(BinaryOperator.Greater, new ColumnExpr("amount"), new LiteralExpr(30m)), (ScalarExpr)new LiteralExpr("big")) }, new LiteralExpr("small")))).OrderBy("id").Plan };
        yield return new object[] { "aggregate", Q("orders").GroupBy("cust").Aggregate(Agg.Count("n"), Agg.Sum("amount", "total"), Agg.Mean("amount", "avg"), Agg.Max("day", "last")).OrderBy("cust").Plan };
        yield return new object[] { "join", Q("orders").Join(Q("customers"), new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("cust"), new ColumnExpr("cid")))
            .Where("region", Equal, "north").GroupBy("region").Aggregate(Agg.Sum("amount", "total")).Plan };
        yield return new object[] { "left join + in + strings", Q("orders").Join(Q("customers"), new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("cust"), new ColumnExpr("cid")), JoinKind.Left)
            .Where(new InExpr(new ColumnExpr("id"), new ScalarExpr[] { new LiteralExpr(3), new LiteralExpr(4), new LiteralExpr(7) })).Where("note", StartsWith, "n").OrderBy("id").Plan };
        yield return new object[] { "union + distinct", Q("orders").Select("cust").Union(Q("customers").Select(new NamedExpr("cust", new ColumnExpr("cid")))).Plan };
        yield return new object[] { "semi join", Q("customers").Join(Q("orders").Where("amount", Greater, 60m), new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("cid"), new ColumnExpr("cust")), JoinKind.Semi).Plan };
        yield return new object[] { "dates + cast + offset", Q("orders").Where("day", GreaterOrEqual, new DcDate(19010)).Extend(new NamedExpr("txt", new CastExpr(new ColumnExpr("id"), DataType.String)))
            .OrderBy("id").Plan };
    }

    [Theory]
    [MemberData(nameof(Plans))]
    public void Plans_Round_Trip_Through_Substrait_With_The_Same_Results(string name, PlanNode plan)
    {
        var expected = _ctx.Queries.Execute(plan);
        var substrait = Substrait.ToSubstrait(_ctx, plan);
        var json = substrait.ToJson();
        var back = Substrait.FromSubstrait(_ctx, JsonNode.Parse(json));
        var actual = _ctx.Queries.Execute(back);
        Assert.Equal(expected.Schema.Fields.Select(f => f.Name), actual.Schema.Fields.Select(f => f.Name));
        Assert.Equal(expected.Rows.Count, actual.Rows.Count);
        var order = expected.Rows.Select(r => string.Join("|", r.Select(v => v == null ? "∅" : DataValues.ToCanonicalString(v)))).OrderBy(s => s, StringComparer.Ordinal);
        var got = actual.Rows.Select(r => string.Join("|", r.Select(v => v == null ? "∅" : DataValues.ToCanonicalString(v)))).OrderBy(s => s, StringComparer.Ordinal);
        Assert.Equal(order, got);
        Assert.True(name.Length > 0);
    }

    [Fact]
    public void The_Json_Follows_The_Substrait_Plan_Message()
    {
        var plan = Query.From("orders").Where("amount", Greater, 20m).GroupBy("cust").Aggregate(Agg.Sum("amount", "total")).OrderBy("cust").Limit(2).Plan;
        var s = Substrait.ToSubstrait(_ctx, plan);
        var root = s.Required("relations").Items[0].Required("root");
        Assert.Equal(new[] { "cust", "total" }, root.Required("names").Items.Select(n => n.AsString()));
        var fetch = root.Required("input").Required("fetch");
        Assert.Equal("2", fetch.Required("count").AsString());
        var agg = fetch.Required("input").Required("sort").Required("input").Required("aggregate");
        Assert.NotNull(agg.Required("input").Required("filter").Required("input").Required("read").Required("namedTable"));
        Assert.Equal("orders", agg.Required("input").Required("filter").Required("input").Required("read").Required("namedTable").Required("names").Items[0].AsString());
        var fns = s.Required("extensions").Items.Select(e => e.Required("extensionFunction").Required("name").AsString()).ToList();
        Assert.Contains("gt", fns);
        Assert.Contains("sum", fns);
        Assert.All(s.Required("extensionUris").Items, u => Assert.StartsWith("https://github.com/substrait-io/substrait", u.Required("uri").AsString()));
        // Decimal literals: 16-byte little-endian two's complement, base64.
        var lit = agg.Required("input").Required("filter").Required("condition").Required("scalarFunction").Required("arguments").Items[1].Required("value").Required("literal").Required("decimal");
        Assert.Equal(16, Convert.FromBase64String(lit.Required("value").AsString()).Length);
    }

    [Fact]
    public void DataCore_Specific_Nodes_Are_Refused_Clearly()
    {
        var g = _ctx.Datasets.CreateGraph("g"); g.AddNode("a");
        Assert.Throws<NotSupportedException>(() => Substrait.ToSubstrait(_ctx, Query.Neighbors("g", "a").Plan));
        Assert.Throws<NotSupportedException>(() => Substrait.ToSubstrait(_ctx, Query.From("orders").Where(new BinaryExpr(BinaryOperator.Greater, new ColumnExpr("amount"), new ParameterExpr("p"))).Plan));
    }
}
