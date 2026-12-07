using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Plan;

/// <summary>P9 A3: column cache, columnar sources and Parquet, column batches from chunks, spilling (9A-04, 9A-06, 9A-07).</summary>
public class ColumnarIoTests
{
    private static DataContext Context(IFileSystem fs = null) =>
        DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: fs ?? new InMemoryFileSystem()) });

    private static DataTable Fill(DataContext ctx, string name, int n, int keys = 1000)
    {
        var t = ctx.Datasets.CreateTable(name, Schema.Builder().Key("id", DataType.Int64).Add("k", DataType.Int32).Add("s", DataType.String).Add("d", DataType.Float64).Add("m", DataType.Decimal).Add("ts", DataType.Timestamp).Build());
        var rnd = new Random(n);
        var t0 = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        t.InsertMany(Enumerable.Range(0, n).Select(i => (IDictionary<string, object>)new Dictionary<string, object>
        {
            ["id"] = (long)i, ["k"] = rnd.Next(keys), ["s"] = rnd.Next(9) == 0 ? null : "v" + rnd.Next(keys),
            ["d"] = rnd.Next(10) == 0 ? null : (object)Math.Round(rnd.NextDouble() * 100, 2), ["m"] = (decimal)rnd.Next(100000) / 100m, ["ts"] = t0.AddSeconds(rnd.Next(1_000_000)),
        }));
        return t;
    }

    private static void AssertSameRows(QueryResult a, QueryResult b)
    {
        Assert.Equal(a.Count, b.Count);
        for (int r = 0; r < a.Count; r++)
            for (int c = 0; c < a.Schema.Fields.Count; c++)
            {
                Assert.Equal(a.Rows[r][c]?.GetType(), b.Rows[r][c]?.GetType());
                Assert.True(Equals(a.Rows[r][c], b.Rows[r][c]), $"row {r} field {a.Schema.Fields[c].Name}: {a.Rows[r][c]} vs {b.Rows[r][c]}");
            }
    }

    private static string DetailOf(QueryResult r, string op) => string.Join(" | ", r.Profile().All().Where(p => p.Operator == op).Select(p => p.Detail));

    // ── Column cache (9A-04) ─────────────────────────────────────

    [Fact]
    public void Unchanged_Datasets_Reuse_Cached_Columns_And_Writes_Invalidate_Them()
    {
        using var ctx = Context();
        var t = Fill(ctx, "t", 20_000);
        var plan = Query.From("t").Where(Query.Col("k") < 500).Aggregate(Agg.Count(), Agg.Sum("d", "x")).Plan;
        var first = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true });
        Assert.DoesNotContain("cached", DetailOf(first, "scan"));
        var second = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true });
        Assert.Contains("cached columns", DetailOf(second, "scan"));
        AssertSameRows(first, second);
        Assert.True(ctx.Queries.ColumnCacheUsedBytes > 0);

        t.Insert(new Dictionary<string, object> { ["id"] = 99_999L, ["k"] = 1, ["s"] = "new", ["d"] = 1000.0, ["m"] = 1m, ["ts"] = DateTimeOffset.UtcNow });
        var third = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true });
        Assert.DoesNotContain("cached", DetailOf(third, "scan"));
        Assert.Equal((long)first[0, "count"] + 1, third[0, "count"]);
        AssertSameRows(ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = false }), third);

        ctx.Queries.ColumnCacheBytes = 0;
        Assert.Equal(0, ctx.Queries.ColumnCacheUsedBytes);
        Assert.DoesNotContain("cached", DetailOf(ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true }), "scan"));
    }

    [Fact]
    public void Cached_Columns_Are_Not_Used_For_Masked_Or_Transactional_Reads()
    {
        using var ctx = Context();
        Fill(ctx, "t", 5000);
        var plan = Query.From("t").Where(Query.Col("k") < 10).Plan;
        ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true });
        using (var tx = ctx.BeginTransaction())
        {
            ctx.Datasets.GetTable("t").Insert(new Dictionary<string, object> { ["id"] = -1L, ["k"] = 0, ["s"] = "tx", ["d"] = 0.0, ["m"] = 0m, ["ts"] = DateTimeOffset.UtcNow });
            var inside = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true });
            Assert.DoesNotContain("cached", DetailOf(inside, "scan"));
            Assert.Contains(inside.Rows, r => (string)r[2] == "tx"); // sees its own uncommitted write
            tx.Rollback();
        }
        Assert.DoesNotContain(ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true }).Rows, r => (string)r[2] == "tx");
    }

    // ── Columnar sources and Parquet (9A-04) ─────────────────────

    private sealed class Columns : IColumnarQuerySource
    {
        public int ColumnScans, RowScans;
        public string Name => "cols";
        public Schema Schema { get; } = Schema.Builder().Add("id", DataType.Int64).Add("v", DataType.Float64).Add("tag", DataType.String).Build();
        public bool IsRemote => false;
        private IEnumerable<ColumnBatch> Batches()
        {
            for (int b = 0; b < 5; b++)
            {
                int n = 2000;
                var ids = new long[n]; var vs = new double[n]; var tags = new string[n];
                for (int i = 0; i < n; i++) { ids[i] = b * n + i; vs[i] = i % 13 == 0 ? double.NaN : i % 100; tags[i] = "t" + (i % 5); }
                yield return ColumnBatch.FromColumns(Schema, n, new Array[] { ids, vs, tags });
            }
        }
        public IEnumerable<ColumnBatch> ScanColumns(CancellationToken ct) { ColumnScans++; return Batches(); }
        public IEnumerable<object[]> Scan(CancellationToken ct) { RowScans++; return Batches().SelectMany(b => b.ToRows()); }
    }

    [Fact]
    public void Columnar_Sources_Are_Read_In_Columns_With_The_Row_Engines_Results()
    {
        using var ctx = Context();
        var src = new Columns();
        ctx.Queries.RegisterSource(src);
        var plan = Query.From("cols").Where(Query.Col("v") > 10.0).GroupBy("tag").Aggregate(Agg.Count(), Agg.Mean("v", "mean"), Agg.Max("id", "max")).OrderBy("tag").Plan;
        var col = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true });
        Assert.Equal(1, src.ColumnScans);
        Assert.Equal(0, src.RowScans);
        Assert.True(col.Profile().All().First(p => p.Operator == "scan").Columnar);
        var row = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = false });
        Assert.Equal(1, src.RowScans);
        AssertSameRows(row, col);
        // NaN in a float64 column is a missing value, as everywhere else.
        Assert.Equal(10_000 - 5 * (2000 / 13 + 1), (long)ctx.Queries.Execute(Query.From("cols").WhereNotNull("v").Aggregate(Agg.Count()).Plan)[0, "count"]);
    }

    [Fact]
    public void ColumnBatch_FromColumns_Checks_Its_Input()
    {
        var schema = Schema.Builder().Add("a", DataType.Int32).Add("b", DataType.Decimal).Build();
        Assert.Throws<ArgumentException>(() => ColumnBatch.FromColumns(schema, 3, new Array[] { new int[3] }));
        Assert.Throws<ArgumentException>(() => ColumnBatch.FromColumns(schema, 3, new Array[] { new int[2], new decimal[3] }));
        Assert.ThrowsAny<Exception>(() => ColumnBatch.FromColumns(schema, 1, new Array[] { new[] { "x" }, new decimal[1] }));
        var b = ColumnBatch.FromColumns(schema, 2, new Array[] { new[] { 1, 2 }, new[] { 1.25m, 2.5m } }, new[] { null, new[] { false, true } });
        Assert.Equal(new object[] { 1, 2 }, b.Values("a"));
        Assert.Equal(new object[] { 1.25m, null }, b.Values("b"));
        Assert.True(b.IsNull("b", 1));
    }

    [Fact]
    public void Parquet_Files_Are_Scanned_In_Columns()
    {
        var fs = new InMemoryFileSystem();
        var schema = Schema.Builder().Add("id", DataType.Int32).Add("x", DataType.Float64).Add("s", DataType.String).Add("m", DataType.Decimal).Build();
        var rows = Enumerable.Range(0, 10_000).Select(i => new object[] { i, i % 7 == 0 ? null : (object)(i / 4.0), "s" + (i % 11), i * 0.01m }).ToList();
        using (var f = fs.OpenWrite(fs.Resolve("big.parquet"))) new ParquetFormat().Write(f, schema, rows, new FormatOptions());
        FormatResult read;
        using (var f = fs.OpenRead(fs.Resolve("big.parquet"))) read = new ParquetFormat().Read(f, new FormatOptions());
        Assert.NotNull(read.Batches);
        Assert.Equal(10_000, read.Batches.Sum(b => b.Count));
        Assert.Equal(rows[4321], read.Rows[4321]); // rows on request, same values

        using var ctx = Context(fs);
        ctx.Sources.Register("pq", new FileConnector(), new SourceOptions { Mode = SourceMode.Reference, Dataset = "big.parquet" });
        var plan = Query.From("pq").Where(Query.Col("x") > 100.0).GroupBy("s").Aggregate(Agg.Count(), Agg.Sum("m", "total")).OrderBy("s").Plan;
        var col = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = true });
        Assert.True(col.Profile().All().First(p => p.Operator == "scan").Columnar);
        AssertSameRows(ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = false }), col);
    }

    // ── Column batches straight from chunks (9A-07) ──────────────

    [Fact]
    public void Column_Batches_Come_From_Chunks_In_The_Requested_Size()
    {
        using var ctx = Context();
        Fill(ctx, "t", 12_345);
        var plan = Query.From("t").Where(Query.Col("k") < 700).Select("id", "k", "d", "m", "s").Plan;
        var all = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = false });
        var batches = ctx.Queries.Stream(plan, options: new QueryOptions { Columnar = true, MaxResultRows = long.MaxValue }, batchSize: 1000).ColumnBatches().ToList();
        Assert.All(batches.Take(batches.Count - 1), b => Assert.Equal(1000, b.Count));
        Assert.Equal(all.Count, batches.Sum(b => b.Count));
        int r = 0;
        foreach (var b in batches)
        {
            var ids = b.Longs("id"); var ks = b.Longs("k"); var ds = b.Doubles("d"); var ms = b.Decimals("m"); var ss = b.Values("s");
            for (int i = 0; i < b.Count; i++, r++)
            {
                Assert.Equal((long)all.Rows[r][0], ids[i]);
                Assert.Equal((long)(int)all.Rows[r][1], ks[i]);
                if (all.Rows[r][2] == null) Assert.True(b.IsNull("d", i) && double.IsNaN(ds[i])); else Assert.Equal((double)all.Rows[r][2], ds[i]);
                Assert.Equal((decimal)all.Rows[r][3], ms[i]);
                Assert.Equal(all.Rows[r][4], ss[i]);
            }
            ids[0] = -42; // the caller's copy: changing it must not touch cached columns
        }
        Assert.DoesNotContain(ctx.Queries.Execute(plan).Rows, x => (long)x[0] == -42);
    }

    [Fact]
    public void Column_Batches_Respect_The_Result_Cap()
    {
        using var ctx = Context();
        Fill(ctx, "t", 9000);
        Assert.Throws<QueryLimitException>(() => ctx.Queries.Stream(Query.From("t").Plan, options: new QueryOptions { Columnar = true, MaxResultRows = 5000 }).ColumnBatches().ToList());
    }

    // ── Spilling past the memory budget (9A-06) ──────────────────

    private static QueryOptions Budget(long mb, bool columnar = true) => new QueryOptions { MemoryBudgetMB = mb, Columnar = columnar, MaxResultRows = long.MaxValue };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sorts_Past_The_Budget_Spill_And_Give_The_Same_Order(bool columnar)
    {
        var fs = new InMemoryFileSystem();
        using var ctx = Context(fs);
        Fill(ctx, "t", 60_000);
        var plan = Query.From("t").OrderBy(new SortKey(Query.Col("s")), new SortKey(Query.Col("d"), descending: true)).Plan;
        var memory = ctx.Queries.Execute(plan, options: new QueryOptions { Columnar = columnar });
        var spilled = ctx.Queries.Execute(plan, options: Budget(1, columnar));
        Assert.Contains("spilled", DetailOf(spilled, "sort"));
        AssertSameRows(memory, spilled);
        Assert.Empty(fs.List(fs.Resolve("datacore-spill"))); // temporary files removed
    }

    [Fact]
    public void Aggregations_Past_The_Budget_Spill_And_Keep_First_Appearance_Order()
    {
        var fs = new InMemoryFileSystem();
        using var ctx = Context(fs);
        Fill(ctx, "t", 80_000, keys: 40_000);
        var plan = Query.From("t").GroupBy("s", "k").Aggregate(Agg.Count(), Agg.Sum("d", "sum"), Agg.CountDistinct("m"), Agg.Median("d", "med"), Agg.Max("ts", "last")).Plan;
        var memory = ctx.Queries.Execute(plan, options: new QueryOptions { MaxResultRows = long.MaxValue });
        var spilled = ctx.Queries.Execute(plan, options: Budget(2));
        Assert.Contains("spilled", DetailOf(spilled, "aggregate"));
        AssertSameRows(memory, spilled);
        Assert.Empty(fs.List(fs.Resolve("datacore-spill")));
    }

    [Fact]
    public void Joins_Past_The_Budget_Partition_And_Keep_The_Join_Order()
    {
        var fs = new InMemoryFileSystem();
        using var ctx = Context(fs);
        Fill(ctx, "big", 50_000, keys: 20_000);
        Fill(ctx, "probe", 3000, keys: 25_000);
        foreach (var kind in new[] { JoinKind.Inner, JoinKind.Left, JoinKind.Right, JoinKind.Full, JoinKind.Semi, JoinKind.Anti })
        {
            var plan = Query.From("probe", "p").Join(Query.From("big", "b"), Query.Col("p.k").Eq(Query.Col("b.k")) & (Query.Col("p.d") < Query.Col("b.d")), kind).Plan;
            var memory = ctx.Queries.Execute(plan, options: new QueryOptions { MaxResultRows = long.MaxValue });
            var spilled = ctx.Queries.Execute(plan, options: Budget(1));
            Assert.Contains("partitions on disk", DetailOf(spilled, "join"));
            AssertSameRows(memory, spilled);
        }
        Assert.Empty(fs.List(fs.Resolve("datacore-spill")));
    }

    [Fact]
    public void Without_A_File_System_Going_Past_The_Budget_Is_A_Clear_Error()
    {
        using var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(PlatformValidator.WebGL) });
        Fill(ctx, "t", 60_000);
        var ex = Assert.Throws<CapabilityNotSupportedException>(() => ctx.Queries.Execute(Query.From("t").OrderBy("s").Plan, options: Budget(1)));
        Assert.Equal("capability_not_supported", ex.Code);
        Assert.Contains("MemoryBudgetMB", ex.Message);
        // Within the budget nothing is needed.
        Assert.Equal(60_000, ctx.Queries.Execute(Query.From("t").OrderBy("s").Plan, options: Budget(500)).Count);
    }

    [Fact]
    public void Joins_Without_Equality_Keys_Cannot_Partition_And_Say_So()
    {
        using var ctx = Context();
        Fill(ctx, "a", 100);
        Fill(ctx, "b", 40_000);
        var plan = Query.From("a", "x").Join(Query.From("b", "y"), Query.Col("x.d") < Query.Col("y.d")).Plan;
        Assert.Throws<CapabilityNotSupportedException>(() => ctx.Queries.Execute(plan, options: Budget(1)));
    }
}
