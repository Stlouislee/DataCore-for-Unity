using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using static AroAro.DataCore.Plan.Agg;
using Q = AroAro.DataCore.Plan.Query;
using SortKey = AroAro.DataCore.Plan.SortKey;

namespace AroAro.DataCore
{
    /// <summary>
    /// A query corpus for checking an execution provider against the managed engine (SPEC §20: a
    /// provider must return the same rows): two tables with missing values and unmatched keys, and
    /// plans covering filters, projections, aggregates, sorts, limits, distinct and joins.
    /// Used by the headless DuckDB tests and the WebGL smoke run.
    /// </summary>
    public static class ProviderConformance
    {
        public const string Orders = "pc_orders";
        public const string Customers = "pc_customers";

        /// <summary>Text beyond ASCII (surrogate pairs, U+FF61, ß, İ, composed and decomposed é) and integers beyond 2^53.</summary>
        public const string Edge = "pc_edge";

        /// <summary>Creates the corpus tables in <paramref name="context"/> (deterministic contents).</summary>
        public static void CreateData(DataContext context, int orders = 400)
        {
            var e = context.Datasets.CreateTable(Edge, Schema.Builder().Key("id", DataType.Int64).Add("v", DataType.String).Add("n", DataType.Int64).Add("d", DataType.Float64).Build());
            var texts = new object[] { "a", "\uFF61", "\U0001F600", "\u00E9", "Z", "\u00DF", "\u0130", null, "\u03A3", "e\u0301", "x\U0001F600y", "\u00E9" };
            e.InsertMany(texts.Select((v, i) => (IDictionary<string, object>)new Dictionary<string, object>
            {
                ["id"] = (long)i,
                ["v"] = v,
                ["n"] = i == 3 ? 9007199254740993L : i == 4 ? 9007199254740992L : i == 5 ? -9007199254740993L : (long)(i * 7 - 20),
                ["d"] = i == 1 ? -0.0 : i == 2 ? 0.0 : i == 6 ? (object)null : (i - 5) * 1.25
            }));
            var c = context.Datasets.CreateTable(Customers, Schema.Builder().Key("name", DataType.String).Add("region", DataType.String).Add("tier", DataType.Int32).Add("vip", DataType.Bool).Build());
            var regions = new[] { "north", "south", "east", "west" };
            c.InsertMany(Enumerable.Range(0, 30).Select(i => (IDictionary<string, object>)new Dictionary<string, object>
            {
                ["name"] = "cust" + i.ToString("D2", CultureInfo.InvariantCulture),
                ["region"] = i % 11 == 10 ? null : regions[i % 4],
                ["tier"] = i % 7 == 3 ? null : (object)(i % 3 + 1),
                ["vip"] = i % 5 == 0
            }));
            var o = context.Datasets.CreateTable(Orders, Schema.Builder().Key("id", DataType.Int32).Add("customer", DataType.String).Add("amount", DataType.Float64)
                .Add("qty", DataType.Int64).Add("status", DataType.String).Add("express", DataType.Bool).Build());
            var statuses = new[] { "open", "shipped", "closed", "returned" };
            var rnd = new Random(4242);
            o.InsertMany(Enumerable.Range(1, orders).Select(i => (IDictionary<string, object>)new Dictionary<string, object>
            {
                ["id"] = i,
                ["customer"] = i % 37 == 0 ? "ghost" + (i % 3) : "cust" + rnd.Next(26).ToString("D2", CultureInfo.InvariantCulture),
                ["amount"] = i % 23 == 0 ? null : (object)Math.Round(rnd.NextDouble() * 500 - 20, 2),
                ["qty"] = (long)rnd.Next(1, 12),
                ["status"] = i % 19 == 0 ? null : statuses[rnd.Next(statuses.Length)],
                ["express"] = rnd.Next(4) == 0
            }));
        }

        private static ScalarExpr C(string name) => new ColumnExpr(name);
        private static ScalarExpr L(object v) => new LiteralExpr(v);

        /// <summary>The corpus: name, plan and parameters.</summary>
        public static IReadOnlyList<(string Name, PlanNode Plan, ParameterValues Parameters)> Corpus()
        {
            var none = ParameterValues.None;
            var list = new List<(string, PlanNode, ParameterValues)>
            {
                ("scan", Q.From(Orders), none),
                ("filter-and", Q.From(Orders).Where(C("amount") > 100.0 & C("status").Eq("open")), none),
                ("filter-or-not-null", Q.From(Orders).Where(!(C("qty") < 5L) | C("status").IsNull()), none),
                ("filter-in-like", Q.From(Orders).Where(C("status").In("open", "closed") & C("customer").Like("cust1%")), none),
                ("filter-text-functions", Q.From(Orders).Where(C("customer").StartsWith("ghost") | C("status").EndsWith("ed") & C("customer").Contains("2")), none),
                ("project-arithmetic", Q.From(Orders).Select(new NamedExpr("id", C("id")), new NamedExpr("total", C("amount") * C("qty")),
                    new NamedExpr("half", C("qty") / 2L), new NamedExpr("rest", C("qty") % 3L), new NamedExpr("next", C("id") + 1), new NamedExpr("neg", -C("amount"))), none),
                ("project-functions", Q.From(Orders).Select(new NamedExpr("id", C("id")), new NamedExpr("hi", ScalarExpr.Call("ceil", C("amount"))),
                    new NamedExpr("lo", ScalarExpr.Call("floor", C("amount"))), new NamedExpr("abs", ScalarExpr.Call("abs", C("amount"))), new NamedExpr("absq", ScalarExpr.Call("abs", C("qty") - 6L))), none),
                ("project-case", Q.From(Orders).Select(new NamedExpr("id", C("id")),
                    new NamedExpr("size", new CaseExpr(new[] { (C("amount") > 300.0, L("large")), (C("amount") > 100.0, L("medium")) }, L("small"))),
                    new NamedExpr("label", C("status") + L("/") + C("customer"))), none),
                ("extend", Q.From(Orders).Extend(new NamedExpr("value", C("amount") * 1.1), new NamedExpr("qty", C("qty") * 2L)), none),
                ("aggregate-by-customer", Q.From(Orders).GroupBy("customer").Aggregate(Count("n"), Sum("qty", "units"), Mean("amount", "avg_amount"),
                    Min("amount", "lo"), Max("qty", "most"), CountDistinct("status", "statuses")), none),
                ("aggregate-global", Q.From(Orders).Aggregate(Count("n"), Sum("amount", "total"), Variance("amount", "var"), StdDev("qty", "sd"), Median("amount", "med")), none),
                ("aggregate-empty", Q.From(Orders).Where(C("qty") > 1000L).Aggregate(Count("n"), Sum("qty", "units"), Max("amount", "hi")), none),
                ("aggregate-expression-key", Q.From(Orders).GroupBy(new NamedExpr("bucket", C("qty") % 4L), new NamedExpr("express", C("express"))).Aggregate(Count("n"), Sum(C("amount") * C("qty"), "value")), none),
                ("sort", Q.From(Orders).OrderBy(new SortKey(C("amount"), descending: true), new SortKey(C("id"))), none),
                ("sort-stable-nulls", Q.From(Orders).OrderBy(new SortKey(C("amount"), nullsFirst: false), new SortKey(C("qty"), descending: true)), none),
                ("sort-limit-offset", Q.From(Orders).OrderBy(new SortKey(C("qty"), descending: true)).Skip(5).Limit(20), none),
                ("limit-unsorted", Q.From(Orders).Where(C("express").Eq(true)).Limit(15), none),
                ("distinct", Q.From(Orders).Select("customer", "status").Distinct(), none),
                ("join-inner", Q.From(Orders).Join(Q.From(Customers), C("customer").Eq(C("name"))).Select("id", "customer", "region", "tier", "amount"), none),
                ("join-left", Q.From(Orders).LeftJoin(Q.From(Customers), C("customer").Eq(C("name")) & C("vip").Eq(true)), none),
                ("join-full", Q.Of(new JoinNode(JoinKind.Full, Q.From(Orders).Where(C("id") < 60), Q.From(Customers), C("customer").Eq(C("name")))), none),
                ("join-semi", Q.From(Customers).SemiJoin(Q.From(Orders).Where(C("amount") > 400.0), C("name").Eq(C("customer"))), none),
                ("join-anti", Q.From(Customers).AntiJoin(Q.From(Orders), C("name").Eq(C("customer"))), none),
                ("join-aggregate-sort", Q.From(Orders).Join(Q.From(Customers), C("customer").Eq(C("name"))).GroupBy("region").Aggregate(Count("n"), Sum("amount", "revenue"))
                    .OrderBy(new SortKey(C("revenue"), descending: true)), none),
                ("having", Q.From(Orders).GroupBy("customer").Aggregate(Sum("qty", "units")).Where(C("units") > 30L).OrderBy(new SortKey(C("units"), descending: true)), none),
                ("join-alias-collision", Q.Of(new JoinNode(JoinKind.Inner, new AliasNode(Q.From(Orders).Select("id", "customer", "status"), "a"),
                    new AliasNode(Q.From(Orders).Select("id", "customer", "qty"), "b"), C("a.customer").Eq(C("b.customer")) & (C("a.id") < C("b.id")) & (C("b.id") < 40))), none),
                ("parameter", Q.From(Orders).Where(C("amount") >= new ParameterExpr("min") & C("status").Eq(new ParameterExpr("status"))),
                    new ParameterValues().Set("min", 250.0).Set("status", "shipped")),
                ("empty-limit-0", Q.From(Orders).Limit(0), none),
                ("empty-filter", Q.From(Orders).Where(C("qty") > 1000L).Select("id", "customer", "amount"), none),
                // Text beyond ASCII and integers beyond 2^53: only what both engines answer the same way.
                ("edge-scan", Q.From(Edge), none),
                ("edge-text-equality", Q.From(Edge).Where(C("v").Eq("\u00E9") | C("v").Ne("a") & C("v").Eq("\U0001F600")), none),
                ("edge-text-in", Q.From(Edge).Where(C("v").In("\U0001F600", "\u00DF", "e\u0301")), none),
                ("edge-text-substring", Q.From(Edge).Where(C("v").Contains("\U0001F600") | C("v").StartsWith("\u0130") | C("v").EndsWith("\u0301")), none),
                ("edge-text-like", Q.From(Edge).Where(C("v").Like("%\U0001F600%")), none),
                ("edge-text-group", Q.From(Edge).GroupBy("v").Aggregate(Count("n"), Sum("n", "total")), none),
                ("edge-text-distinct", Q.From(Edge).Select("v").Distinct(), none),
                ("edge-text-concat", Q.From(Edge).Select(new NamedExpr("id", C("id")), new NamedExpr("w", C("v") + L("\uFF61"))), none),
                ("edge-text-count-distinct", Q.From(Edge).Aggregate(CountDistinct("v", "kinds")), none),
                ("edge-text-join", Q.Of(new JoinNode(JoinKind.Inner, new AliasNode(Q.From(Edge).Select("id", "v"), "a"), new AliasNode(Q.From(Edge).Select("id", "v"), "b"), C("a.v").Eq(C("b.v")))), none),
                ("edge-big-int-equality", Q.From(Edge).Where(C("n").Eq(9007199254740993L) | C("n").Eq(-9007199254740993L)), none),
                ("edge-big-int-order", Q.From(Edge).Where(C("n") > 9007199254740992L | C("n") < 0L).OrderBy(new SortKey(C("n"), descending: true)), none),
                ("edge-big-int-arithmetic", Q.From(Edge).Select(new NamedExpr("id", C("id")), new NamedExpr("m", (L(0L) - C("n")) % 3L), new NamedExpr("s", C("n") - 1L)), none),
                ("edge-float-zero", Q.From(Edge).Where(C("d").Eq(0.0)).OrderBy("d"), none),
                ("edge-float-order", Q.From(Edge).OrderBy(new SortKey(C("d"), descending: true, nullsFirst: true)), none),
            };
            return list;
        }

        /// <summary>
        /// Plans a provider must decline because the two engines disagree on them (with a fragment of the
        /// reason): text order (UTF-16 vs UTF-8), case mapping and length, LIKE '_', float modulo, and
        /// integer-vs-float comparisons.
        /// </summary>
        public static IReadOnlyList<(string Name, PlanNode Plan, string Reason)> Declined() => new List<(string, PlanNode, string)>
        {
            ("sort-text", Q.From(Edge).OrderBy("v"), "orders text"),
            ("compare-text", Q.From(Edge).Where(C("v") < L("\uFF00")), "orders text"),
            ("max-text", Q.From(Edge).Aggregate(Max("v", "mx")), "max"),
            ("min-text", Q.From(Orders).GroupBy("customer").Aggregate(Min("status", "first")), "min"),
            ("length", Q.From(Edge).Select(new NamedExpr("n", ScalarExpr.Call("length", C("v")))), "length"),
            ("upper", Q.From(Edge).Select(new NamedExpr("u", ScalarExpr.Call("upper", C("v")))), "upper"),
            ("lower", Q.From(Edge).Select(new NamedExpr("u", ScalarExpr.Call("lower", C("v")))), "lower"),
            ("like-underscore", Q.From(Edge).Where(C("v").Like("_")), "'_'"),
            ("float-modulo", Q.From(Edge).Select(new NamedExpr("m", (L(0.0) - C("d")) % 3.0)), "float modulo"),
            ("int-vs-float-equality", Q.From(Edge).Where(C("n").Eq(9007199254740992.0)), "comparison of"),
            ("int-vs-float-order", Q.From(Edge).Where(C("n") > 9007199254740992.0), "comparison of"),
            ("int-in-float-list", Q.From(Edge).Where(C("n").In(2.0, 4.0)), "IN list"),
        };

        /// <summary>Null when the two results are equal (same fields, same rows in the same order; doubles within a relative 1e-9); else what differs.</summary>
        public static string Compare(Schema expectedSchema, IReadOnlyList<object[]> expected, Schema actualSchema, IReadOnlyList<object[]> actual)
        {
            var en = expectedSchema.Fields.Select(f => f.Name + ":" + f.Type).ToList();
            var an = actualSchema.Fields.Select(f => f.Name + ":" + f.Type).ToList();
            if (!en.SequenceEqual(an)) return $"fields differ: [{string.Join(", ", en)}] vs [{string.Join(", ", an)}]";
            if (expected.Count != actual.Count) return $"{actual.Count} rows, expected {expected.Count}";
            for (int r = 0; r < expected.Count; r++)
                for (int c = 0; c < en.Count; c++)
                    if (!Same(expected[r][c], actual[r][c]))
                        return $"row {r} field '{expectedSchema.Fields[c].Name}': {Show(actual[r][c])}, expected {Show(expected[r][c])}";
            return null;
        }

        private static bool Same(object a, object b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (a is double x && b is double y) return x == y || Math.Abs(x - y) <= 1e-9 * Math.Max(Math.Abs(x), Math.Abs(y));
            return ValueEqualityComparer.Instance.Equals(a, b);
        }

        private static string Show(object v) => v == null ? "null" : v is double d ? d.ToString("R", CultureInfo.InvariantCulture) : DataValues.ToCanonicalString(v) + " (" + v.GetType().Name + ")";
    }
}
