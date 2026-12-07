using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Plan;

/// <summary>Review findings on P9 A (#183): each must behave exactly as the row engine does.</summary>
public class ColumnarRegressionTests
{
    private static DataContext Context(IFileSystem fs = null) =>
        DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: fs ?? new InMemoryFileSystem()) });

    private static string Outcome(Func<object> f)
    {
        try { return "ok " + f(); }
        catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
    }

    private static void SameOutcome(Func<bool, object> run)
    {
        var row = Outcome(() => run(false));
        var col = Outcome(() => run(true));
        Assert.Equal(row, col);
    }

    private static void Strings(DataContext ctx, int n, int bad)
    {
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int64).Add("s", DataType.String).Add("s2", DataType.String).Build());
        t.InsertMany(Enumerable.Range(0, n).Select(i => (IDictionary<string, object>)new Dictionary<string, object>
        { ["id"] = (long)i, ["s"] = i == bad ? "abc" : i.ToString(), ["s2"] = i == 0 ? "xyz" : i.ToString() }));
    }

    [Fact]
    public void The_Result_Cap_Is_Reported_Before_Errors_In_Later_Rows()
    {
        using var ctx = Context();
        Strings(ctx, 5000, 100);
        SameOutcome(c => ctx.Queries.ExecuteSql("SELECT CAST(s AS int64) AS x FROM t", options: new QueryOptions { Columnar = c, MaxResultRows = 10 }).Count);
        Assert.StartsWith("QueryLimitException", Outcome(() => ctx.Queries.ExecuteSql("SELECT CAST(s AS int64) AS x FROM t", options: new QueryOptions { Columnar = true, MaxResultRows = 10 }).Count));
    }

    [Fact]
    public void A_Stream_Stopped_Early_Raises_No_Error_From_Rows_Never_Read()
    {
        using var ctx = Context();
        Strings(ctx, 5000, 100);
        SameOutcome(c => ctx.Queries.Stream(ctx.Queries.ParseSql("SELECT CAST(s AS int64) AS x FROM t"), options: new QueryOptions { Columnar = c, MaxResultRows = long.MaxValue }, batchSize: 10).Batches().First().Count);
        SameOutcome(c => ctx.Queries.Stream(ctx.Queries.ParseSql("SELECT id FROM t WHERE CAST(s AS int64) >= 0"), options: new QueryOptions { Columnar = c, MaxResultRows = long.MaxValue }, batchSize: 10).Batches().First().Count);
    }

    [Fact]
    public void The_First_Error_Is_The_Row_Engines_In_Projections_And_Aggregates()
    {
        using var ctx = Context();
        Strings(ctx, 50, 1); // row 0 fails in y, row 1 fails in x
        SameOutcome(c => ctx.Queries.ExecuteSql("SELECT CAST(s AS int64) AS x, CAST(s2 AS int64) AS y FROM t", options: new QueryOptions { Columnar = c }).Count);
        var t = ctx.Datasets.CreateTable("big", Schema.Builder().Key("id", DataType.Int64).Add("big", DataType.Int64).Add("s", DataType.String).Build());
        t.InsertMany(Enumerable.Range(0, 50).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = (long)i, ["big"] = long.MaxValue / 2, ["s"] = i == 40 ? "abc" : "1" }));
        SameOutcome(c => ctx.Queries.ExecuteSql("SELECT SUM(big) AS a, SUM(CAST(s AS int64)) AS b FROM big", options: new QueryOptions { Columnar = c }).Count);
        SameOutcome(c => ctx.Queries.ExecuteSql("SELECT s, COUNT(*) AS n FROM big GROUP BY CAST(s AS int64), s", options: new QueryOptions { Columnar = c }).Count);
        SameOutcome(c => ctx.Queries.ExecuteSql("SELECT * FROM big ORDER BY CAST(s AS int64)", options: new QueryOptions { Columnar = c }).Count);
        SameOutcome(c => ctx.Queries.ExecuteSql("SELECT t.id FROM t JOIN big ON CAST(t.s AS int64) = big.id", options: new QueryOptions { Columnar = c }).Count);
    }

    private sealed class Mixed : IColumnarQuerySource
    {
        public string Name => "mixed";
        public Schema Schema { get; } = Schema.Builder().Add("k", DataType.Int64).Add("v", DataType.Int64).Build();
        public bool IsRemote => false;
        private IEnumerable<ColumnBatch> Batches()
        {
            yield return ColumnBatch.Slices(Schema, new List<object[]> { new object[] { 1, 10L }, new object[] { 2, 20L }, new object[] { 3.0, 1L } }).Single();
            yield return ColumnBatch.FromColumns(Schema, 3, new Array[] { new long[] { 1, 2, 3 }, new long[] { 5, 6, 7 } });
        }
        public IEnumerable<ColumnBatch> ScanColumns(CancellationToken ct) => Batches();
        public IEnumerable<object[]> Scan(CancellationToken ct) => Batches().SelectMany(b => b.ToRows());
    }

    [Fact]
    public void Equal_Keys_In_Different_Representations_Form_One_Group()
    {
        using var ctx = Context();
        ctx.Queries.RegisterSource(new Mixed());
        string Groups(bool c) => string.Join("; ", ctx.Queries.ExecuteSql("SELECT k, SUM(v) AS s FROM mixed GROUP BY k", options: new QueryOptions { Columnar = c }).Rows.Select(x => $"{x[0]}({x[0]?.GetType().Name})={x[1]}"));
        Assert.Equal(Groups(false), Groups(true));
        Assert.Equal(3, ctx.Queries.ExecuteSql("SELECT k, SUM(v) AS s FROM mixed GROUP BY k", options: new QueryOptions { Columnar = true }).Count);
    }

    [Fact]
    public void Spilling_Keeps_Values_Whose_Type_Differs_From_The_Field()
    {
        var fs = new InMemoryFileSystem();
        using var ctx = Context(fs);
        var a = ctx.Datasets.CreateTable("a", Schema.Builder().Key("id", DataType.Int64).Add("k", DataType.Int32).Add("p", DataType.String).Build());
        var b = ctx.Datasets.CreateTable("b", Schema.Builder().Key("id", DataType.Int64).Add("k", DataType.Int64).Add("q", DataType.String).Build());
        a.InsertMany(Enumerable.Range(0, 1000).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = (long)i, ["k"] = i, ["p"] = "p" + i }));
        b.InsertMany(Enumerable.Range(0, 60000).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = (long)i, ["k"] = (long)(i + 500), ["q"] = new string('q', 20) + i }));
        var memory = ctx.Queries.ExecuteSql("SELECT * FROM a FULL JOIN b USING (k)", options: new QueryOptions { MaxResultRows = long.MaxValue });
        var spilled = ctx.Queries.ExecuteSql("SELECT * FROM a FULL JOIN b USING (k)", options: new QueryOptions { MemoryBudgetMB = 1, MaxResultRows = long.MaxValue });
        Assert.Contains("partitions on disk", string.Join("|", spilled.Profile().All().Select(p => p.Detail)));
        Assert.Equal(DataTypeKind.Int64, memory.Schema.Fields[memory.Schema.IndexOf("k")].Type.Kind); // a coalesced field fits both sides
        Assert.Equal(memory.Count, spilled.Count);
        for (int r = 0; r < memory.Count; r += 97)
            for (int c = 0; c < memory.Schema.Fields.Count; c++)
            {
                Assert.Equal(memory.Rows[r][c]?.GetType(), spilled.Rows[r][c]?.GetType());
                Assert.Equal(memory.Rows[r][c], spilled.Rows[r][c]);
            }
        // An int64 field holding ints (an unnormalized source) sorts and spills without changing them.
        ctx.Queries.RegisterSource(new Mixed());
        var sorted = ctx.Queries.Execute(Query.From("mixed").OrderBy("v").Plan, options: new QueryOptions { MemoryBudgetMB = 0 });
        var plain = ctx.Queries.Execute(Query.From("mixed").OrderBy("v").Plan);
        Assert.Equal(plain.Rows.Select(x => x[0]?.GetType()), sorted.Rows.Select(x => x[0]?.GetType()));
    }

    [Fact]
    public void Many_Sorted_Runs_Are_Merged_In_Steps()
    {
        var fs = new InMemoryFileSystem();
        using var ctx = Context(fs);
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int64).Add("x", DataType.Float64).Build());
        var rnd = new Random(1);
        t.InsertMany(Enumerable.Range(0, 200_000).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = (long)i, ["x"] = rnd.NextDouble() }));
        var r = ctx.Queries.ExecuteSql("SELECT * FROM t ORDER BY x", options: new QueryOptions { MemoryBudgetMB = 1, MaxResultRows = long.MaxValue });
        Assert.Equal(200_000, r.Count);
        for (int i = 1; i < r.Count; i++) Assert.True((double)r.Rows[i - 1][1] <= (double)r.Rows[i][1]);
        Assert.Empty(fs.List(fs.Resolve("datacore-spill")));
    }

    [Fact]
    public void Lowering_The_Column_Cache_Budget_Evicts()
    {
        using var ctx = Context();
        var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int64).Build());
        t.InsertMany(Enumerable.Range(0, 20_000).Select(i => (IDictionary<string, object>)new Dictionary<string, object> { ["id"] = (long)i }));
        ctx.Queries.Execute(Query.From("t").Where(Query.Col("id") > 5L).Plan, options: new QueryOptions { Columnar = true });
        Assert.True(ctx.Queries.ColumnCacheUsedBytes > 0);
        ctx.Queries.ColumnCacheBytes = 1;
        Assert.Equal(0, ctx.Queries.ColumnCacheUsedBytes);
    }

    [Fact]
    public void Setting_Rows_On_A_Format_Result_Replaces_Its_Batches()
    {
        var schema = Schema.Builder().Add("a", DataType.Int64).Build();
        var r = new AroAro.DataCore.Connectivity.FormatResult { Schema = schema, Batches = new[] { ColumnBatch.FromColumns(schema, 1, new Array[] { new long[] { 1 } }) } };
        r.Rows = new List<object[]> { new object[] { 2L } };
        Assert.Null(r.Batches);
        Assert.Null(AroAro.DataCore.Connectivity.DataResult.FromBatches(schema, new ColumnBatch[0]).Rows.FirstOrDefault());
        Assert.Null(new AroAro.DataCore.Connectivity.DataResult(schema, (IReadOnlyList<object[]>)null).Rows);
    }
}
