using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using AroAro.DataCore;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using Xunit;
using Xunit.Abstractions;

namespace DataCore.Tests.Plan;

internal static class EngineMode
{
    /// <summary>
    /// CI runs the whole suite a second time with DATACORE_TEST_ENGINE=row, so every query test also
    /// checks the row-at-a-time reference engine (9A-08).
    /// </summary>
    [ModuleInitializer]
    internal static void Init()
    {
        if (Environment.GetEnvironmentVariable("DATACORE_TEST_ENGINE") == "row") QueryOptions.DefaultColumnar = false;
    }
}

/// <summary>P9 A: columnar execution gives the row engine's results, value for value (9A-01..03, 9A-08).</summary>
public class ColumnarTests : IDisposable
{
    private readonly DataContext _ctx = DataContext.Create();
    private readonly ITestOutputHelper _out;
    private const int Rows = 10_000; // three chunks, the last one partial

    public ColumnarTests(ITestOutputHelper output)
    {
        _out = output;
        var t = _ctx.Datasets.CreateTable("t", Schema.Builder()
            .Key("id", DataType.Int32)
            .Add("i", DataType.Int32).Add("l", DataType.Int64).Add("d", DataType.Float64).Add("m", DataType.Decimal)
            .Add("s", DataType.String).Add("b", DataType.Bool).Add("ts", DataType.Timestamp).Add("u", DataType.UInt32)
            .Build());
        var rnd = new Random(7);
        var words = new[] { "alpha", "beta", "gamma", "Gamma", "δέλτα", "数据", "", "alphabet" };
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        object Maybe(object v) => rnd.Next(8) == 0 ? null : v;
        t.InsertMany(Enumerable.Range(0, Rows).Select(id => (IDictionary<string, object>)new Dictionary<string, object>
        {
            ["id"] = id,
            ["i"] = Maybe(rnd.Next(-50, 50)),
            ["l"] = Maybe(rnd.Next(10) == 0 ? long.MaxValue / (rnd.Next(1, 4)) : (long)rnd.Next(-1000, 1000)),
            ["d"] = Maybe(Math.Round(rnd.NextDouble() * 200 - 100, rnd.Next(0, 3))),
            ["m"] = Maybe((decimal)rnd.Next(-10000, 10000) / 100m),
            ["s"] = Maybe(words[rnd.Next(words.Length)]),
            ["b"] = Maybe(rnd.Next(2) == 0),
            ["ts"] = Maybe(start.AddMinutes(rnd.Next(0, 100_000))),
            ["u"] = Maybe((uint)rnd.Next(0, 100)),
        }));
    }

    public void Dispose() => _ctx.Dispose();

    private (QueryResult Result, Exception Error) Run(PlanNode plan, bool columnar)
    {
        try { return (_ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = columnar }), null); }
        catch (Exception ex) { return (null, ex); }
    }

    private static void AssertSame(QueryResult a, QueryResult b)
    {
        Assert.Equal(a.Count, b.Count);
        for (int r = 0; r < a.Count; r++)
            for (int c = 0; c < a.Schema.Fields.Count; c++)
            {
                var x = a.Rows[r][c]; var y = b.Rows[r][c];
                Assert.Equal(x?.GetType(), y?.GetType()); // same CLR type, not just an equal value
                Assert.True(Equals(x, y), $"row {r} field {a.Schema.Fields[c].Name}: {x} vs {y}");
            }
    }

    /// <summary>Same rows, or the same failure.</summary>
    private void Compare(PlanNode plan, string label)
    {
        var row = Run(plan, false);
        var col = Run(plan, true);
        if (row.Error != null || col.Error != null)
        {
            Assert.True(row.Error != null && col.Error != null, $"{label}: row engine {(row.Error == null ? "succeeded" : row.Error.Message)}, columnar {(col.Error == null ? "succeeded" : col.Error.Message)}");
            Assert.Equal(row.Error.GetType(), col.Error.GetType());
            Assert.Equal((row.Error as DataCoreException)?.Code, (col.Error as DataCoreException)?.Code);
            Assert.Equal(row.Error.Message, col.Error.Message); // the same first error, not just the same kind
            return;
        }
        AssertSame(row.Result, col.Result);
    }

    // ── Random differential testing (9A-08) ──────────────────────

    private sealed class Gen
    {
        private readonly Random _r;
        public Gen(int seed) { _r = new Random(seed); }
        private T Pick<T>(params T[] items) => items[_r.Next(items.Length)];

        public ScalarExpr Number(int depth)
        {
            if (depth <= 0 || _r.Next(3) == 0)
                return _r.Next(5) switch
                {
                    0 => Query.Col(Pick("i", "l", "d", "m", "u", "id")),
                    1 => Query.Lit(_r.Next(-20, 20)),
                    2 => Query.Lit((long)_r.Next(-20, 20) * (_r.Next(6) == 0 ? 1_000_000_000_000L : 1L)),
                    3 => Query.Lit(Math.Round(_r.NextDouble() * 40 - 20, 1)),
                    _ => Query.Lit((decimal)_r.Next(-2000, 2000) / 100m),
                };
            var op = Pick(BinaryOperator.Add, BinaryOperator.Subtract, BinaryOperator.Multiply, BinaryOperator.Divide, BinaryOperator.Modulo);
            if (_r.Next(8) == 0) return new UnaryExpr(UnaryOperator.Negate, Number(depth - 1));
            if (_r.Next(10) == 0) return Number(depth - 1).CastTo(DataType.Float64);
            return new BinaryExpr(op, Number(depth - 1), Number(depth - 1));
        }

        public ScalarExpr Predicate(int depth)
        {
            if (depth <= 0 || _r.Next(3) == 0)
            {
                var cmp = Pick(BinaryOperator.Equal, BinaryOperator.NotEqual, BinaryOperator.Less, BinaryOperator.LessOrEqual, BinaryOperator.Greater, BinaryOperator.GreaterOrEqual);
                switch (_r.Next(9))
                {
                    case 0: case 1: case 2: return new BinaryExpr(cmp, Number(depth), Number(depth));
                    case 3: return new BinaryExpr(cmp, Query.Col("s"), _r.Next(3) == 0 ? (ScalarExpr)Query.Col("s") : Query.Lit(Pick("alpha", "beta", "Gamma", "数据", "")));
                    case 4: return new BinaryExpr(cmp, Query.Col("ts"), Query.Lit(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.FromHours(_r.Next(-5, 5)))));
                    case 5: return Pick<ScalarExpr>(Query.Col("b"), Query.Col(Pick("i", "s", "d", "ts", "b")).IsNull(), Query.Col(Pick("l", "m", "u")).IsNotNull());
                    case 6: return Query.Col(Pick("i", "l", "u")).In(_r.Next(-5, 5), _r.Next(-5, 5), _r.Next(3) == 0 ? null : (object)_r.Next(0, 50));
                    case 7: return Query.Col("s").In("alpha", "数据", _r.Next(2) == 0 ? null : "beta");
                    default: return Pick(Query.Col("s").Like(Pick("a%", "%a", "_eta", "%")), Query.Col("s").StartsWith("al"), Query.Col("s").Contains("mm"));
                }
            }
            return _r.Next(5) switch
            {
                0 => !Predicate(depth - 1),
                1 or 2 => Predicate(depth - 1) & Predicate(depth - 1),
                _ => Predicate(depth - 1) | Predicate(depth - 1)
            };
        }
    }

    [Fact]
    public void Random_Filters_And_Projections_Match_The_Row_Engine()
    {
        int failedBoth = 0, checkedPlans = 0;
        for (int seed = 0; seed < 300; seed++)
        {
            var g = new Gen(seed);
            var where = g.Predicate(3);
            var plan = Query.From("t").Where(where)
                .Select(new NamedExpr("id", Query.Col("id")), new NamedExpr("x", g.Number(2)), new NamedExpr("p", g.Predicate(1)), new NamedExpr("s", Query.Col("s")), new NamedExpr("ts", Query.Col("ts")))
                .Plan;
            var row = Run(plan, false);
            if (row.Error != null) failedBoth++;
            Compare(plan, $"seed {seed}: {plan.ToJsonText()}");
            checkedPlans++;
        }
        _out.WriteLine($"{checkedPlans} plans; {failedBoth} failed in both engines (overflow, type errors)");
        Assert.True(failedBoth < checkedPlans / 2, "most random plans should run");
    }

    [Fact]
    public void Filters_On_Every_Type_Match_The_Row_Engine()
    {
        foreach (var w in new ScalarExpr[]
        {
            Query.Col("i") > 0, Query.Col("l") <= 10L, Query.Col("d") > 1.5, Query.Col("m") >= 0.5m, Query.Col("u") < 10,
            Query.Col("s").Eq("alpha"), Query.Col("s") > "beta", Query.Col("b"), !Query.Col("b"),
            Query.Col("ts") < Query.Lit(new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.FromHours(13))),
            Query.Col("i").Eq(Query.Col("l")), Query.Col("d").Eq(Query.Col("i")), Query.Col("m").Ne(Query.Col("d")),
            Query.Col("i").IsNull() | Query.Col("s").IsNull(), Query.Col("i").In(1, 2, 3), Query.Col("i").In(1, null),
        })
            Compare(Query.From("t").Where(w).Plan, w.ToString());
    }


    // ── Aggregation, sorting, joins, distinct (9A-05) ─────────────

    private static readonly string[] Numeric = { "i", "l", "d", "m", "u" };

    [Fact]
    public void Aggregates_Match_The_Row_Engine_For_Every_Key_And_Value_Type()
    {
        var aggs = new List<AggregateCall> { Agg.Count() };
        foreach (var f in Numeric)
            aggs.AddRange(new[] { Agg.Sum(f, "sum_" + f), Agg.Mean(f, "mean_" + f), Agg.Min(f, "min_" + f), Agg.Max(f, "max_" + f),
                Agg.Variance(f, "var_" + f), Agg.Count(f, "n_" + f), Agg.CountDistinct(f), Agg.Median(f, "med_" + f) });
        aggs.AddRange(new[] { Agg.Min("s", "min_s"), Agg.Max("ts", "max_ts"), Agg.CountDistinct("s") });
        // The sum of l overflows int64 in some groups: both engines must fail alike, so sums of l run separately.
        var safe = aggs.Where(a => a.Name != "sum_l" && a.Name != "mean_l").ToArray();
        foreach (var keys in new[] { new string[0], new[] { "i" }, new[] { "l" }, new[] { "s" }, new[] { "b" }, new[] { "ts" }, new[] { "s", "b" }, new[] { "u", "s", "b" } })
        {
            Compare(Query.From("t").GroupBy(keys).Aggregate(safe).Plan, "group by " + string.Join(",", keys));
            Compare(Query.From("t").Where(Query.Col("i") > 0).GroupBy(keys).Aggregate(Agg.Sum("l", "sum_l"), Agg.Mean("l", "mean_l")).Plan, "sum l by " + string.Join(",", keys));
        }
        Compare(Query.From("t").GroupBy(new NamedExpr("k", Query.Col("i") % 3)).Aggregate(Agg.Sum(Query.Col("d") * 2.0, "x")).Plan, "expression key");
        Compare(Query.From("t").Where(Query.Col("i") > 1000).Aggregate(Agg.Count(), Agg.Sum("d", "x")).Plan, "global aggregate over no rows");
    }

    [Fact]
    public void Sorts_Match_The_Row_Engine()
    {
        foreach (var f in new[] { "i", "l", "d", "m", "s", "b", "ts", "u" })
            foreach (var desc in new[] { false, true })
                foreach (var nullsFirst in new bool?[] { null, true, false })
                    Compare(Query.From("t").OrderBy(new SortKey(Query.Col(f), desc, nullsFirst)).Plan, $"sort {f} desc={desc} nulls={nullsFirst}");
        Compare(Query.From("t").OrderBy(new SortKey(Query.Col("s")), new SortKey(Query.Col("d"), true), new SortKey(Query.Col("id"))).Plan, "multi-key sort");
        Compare(Query.From("t").Where(Query.Col("b")).OrderBy(new SortKey(Query.Col("l") * 2L)).Plan, "expression sort key");
    }

    [Fact]
    public void Joins_Match_The_Row_Engine()
    {
        var dim = _ctx.Datasets.CreateTable("dim", Schema.Builder().Key("k", DataType.Int32).Add("s", DataType.String).Add("w", DataType.Float64).Build());
        dim.InsertMany(Enumerable.Range(-30, 60).Select(k => (IDictionary<string, object>)new Dictionary<string, object> { ["k"] = k, ["s"] = k % 4 == 0 ? "alpha" : k % 4 == 1 ? "beta" : null, ["w"] = k * 0.5 }));
        foreach (var kind in new[] { JoinKind.Inner, JoinKind.Left, JoinKind.Right, JoinKind.Full, JoinKind.Semi, JoinKind.Anti })
        {
            Compare(Query.From("t").Join(Query.From("dim", "d"), Query.Col("t.i").Eq(Query.Col("d.k")), kind).Plan, $"{kind} on int key");
            Compare(Query.From("t").Where(Query.Col("l") > 0L).Join(Query.From("dim", "d"), Query.Col("t.s").Eq(Query.Col("d.s")) & (Query.Col("t.d") > Query.Col("d.w")), kind).Plan, $"{kind} on text key + condition");
        }
    }

    [Fact]
    public void Distinct_Matches_The_Row_Engine()
    {
        Compare(Query.From("t").Select("s", "b").Distinct().Plan, "distinct s,b");
        Compare(Query.From("t").Select(new NamedExpr("k", Query.Col("i") % 5)).Distinct().GroupBy("k").Aggregate(Agg.Count()).Plan, "distinct then group");
    }

    [Fact]
    public void Random_Grouped_Queries_Match_The_Row_Engine()
    {
        for (int seed = 0; seed < 100; seed++)
        {
            var g = new Gen(1000 + seed);
            var r = new Random(seed);
            var key = new[] { "i", "s", "b", "u" }[r.Next(4)];
            var value = Numeric[r.Next(Numeric.Length)];
            var plan = Query.From("t").Where(g.Predicate(2)).GroupBy(key)
                .Aggregate(Agg.Count(), Agg.Sum(value, "sum"), Agg.Min(value, "min"), Agg.Max(value, "max"), Agg.Mean(value, "mean"))
                .OrderBy(new SortKey(Query.Col(key))).Plan;
            Compare(plan, $"seed {seed}: {plan.ToJsonText()}");
        }
    }

    // ── Semantics the kernels must keep ─────────────────────────

    [Fact]
    public void And_Does_Not_Evaluate_Its_Right_Side_Where_The_Left_Is_False()
    {
        // MAX * l overflows unless l is 0 or 1; the left side is false there, so the row engine never multiplies.
        var plan = Query.From("t").Where(Query.Col("l").In(0L, 1L) & (Query.Lit(long.MaxValue) * Query.Col("l")) > 0L).Plan;
        var row = Run(plan, false);
        Assert.Null(row.Error);
        var col = Run(plan, true);
        Assert.Null(col.Error);
        AssertSame(row.Result, col.Result);
        Assert.Contains("columnar", _ctx.Queries.Explain(plan, options: new QueryOptions { Columnar = true }));
    }

    [Fact]
    public void Or_Does_Not_Evaluate_Its_Right_Side_Where_The_Left_Is_True()
    {
        var plan = Query.From("t").Where(!Query.Col("l").In(0L, 1L) | (Query.Lit(long.MaxValue) * Query.Col("l")) > 0L).Plan;
        Compare(plan, "or");
        Assert.Null(Run(plan, true).Error);
    }

    [Fact]
    public void Comparisons_Do_Not_Evaluate_The_Right_Side_Where_The_Left_Is_Missing()
    {
        // i is missing in ~1/8 of rows; the right side overflows only on those rows.
        var plan = Query.From("t").Where(Query.Col("i") < (Query.Lit(long.MaxValue) * (Query.Col("i").IsNull().CastTo(DataType.Int64) + 1L))).Plan;
        var row = Run(plan, false);
        var col = Run(plan, true);
        Assert.Equal(row.Error?.GetType(), col.Error?.GetType());
    }

    [Fact]
    public void Below_A_Limit_The_Pipeline_Runs_Row_By_Row_So_Later_Rows_Are_Not_Evaluated()
    {
        // Overflow only on rows after the first match; the row engine stops at the limit.
        var t = _ctx.Datasets.CreateTable("late", Schema.Builder().Key("id", DataType.Int32).Add("x", DataType.Int64).Build());
        t.InsertMany(Enumerable.Range(0, 5000).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = i, ["x"] = i < 10 ? 1L : 3L }));
        var plan = Query.From("late").Where((Query.Lit(long.MaxValue / 2) * Query.Col("x")) > 0L).Limit(5).Plan;
        var col = Run(plan, true);
        Assert.Null(col.Error);
        Assert.Equal(5, col.Result.Count);
        Assert.DoesNotContain("columnar", _ctx.Queries.Explain(plan, options: new QueryOptions { Columnar = true }));
        // Without the limit both engines fail the same way.
        Compare(Query.From("late").Where((Query.Lit(long.MaxValue / 2) * Query.Col("x")) > 0L).Plan, "no limit");
    }

    [Fact]
    public void Profile_And_Explain_Say_Which_Operators_Ran_Columnar()
    {
        var plan = Query.From("t").Where(Query.Col("i") > 0).Select("id", "i").Plan;
        var r = _ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true });
        Assert.All(r.Profile().All(), p => Assert.True(p.Columnar, p.Operator));
        Assert.Equal(Rows, r.Profile().All().First(p => p.Operator == "scan").Rows);
        var rows = _ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = false });
        Assert.All(rows.Profile().All(), p => Assert.False(p.Columnar, p.Operator));
        Assert.Equal(rows.Count, r.Count);
    }

    [Fact]
    public void Scanned_Row_Limits_Still_Apply()
    {
        var plan = Query.From("t").Where(Query.Col("i") > 0).Plan;
        var ex = Assert.Throws<QueryLimitException>(() => _ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true, MaxScannedRows = 5000 }));
        Assert.Equal("limit_exceeded", ex.Code);
    }

    [Fact]
    public void Cancellation_Is_Checked_Per_Chunk()
    {
        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _ctx.Queries.Execute(Query.From("t").Where(Query.Col("i") > 0).Plan, options: new QueryOptions { Columnar = true, Cancellation = cts.Token }));
    }
}
