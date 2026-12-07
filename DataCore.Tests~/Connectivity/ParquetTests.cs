using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>CHECKLIST 6-07, 6-27: Parquet files read (fixtures written by pyarrow 19, see Fixtures/parquet/make_parquet.py) and written.</summary>
public class ParquetTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "parquet");
    private static FormatResult Read(string file) { using var s = File.OpenRead(Path.Combine(Dir, file)); return new ParquetFormat().Read(s, new FormatOptions()); }
    private static object V(FormatResult r, int row, string field) => r.Rows[row][r.Schema.IndexOf(field)];

    [Theory]
    [InlineData("basic_snappy.parquet")]
    [InlineData("v2_gzip_plain.parquet")]
    public void Reads_Every_Type_Encoding_And_Codec_pyarrow_Writes(string file)
    {
        var r = Read(file);
        Assert.Equal(7, r.Rows.Count);
        Assert.Equal(DataType.Int32, r.Schema["id"].Type);
        Assert.Equal(Enumerable.Range(1, 7).Cast<object>(), r.Rows.Select(x => x[0]));
        Assert.Equal(60_000_000_000L, V(r, 6, "big"));
        Assert.Equal(1.5f, V(r, 3, "f32"));
        Assert.Null(V(r, 3, "score"));
        Assert.Equal(1.25 * 4, V(r, 4, "score"));
        Assert.Equal(false, V(r, 1, "ok"));
        Assert.Null(V(r, 2, "name"));
        Assert.Equal("name-1", V(r, 4, "name"));
        Assert.Equal(new DcDate(2024, 1, 3), V(r, 2, "day"));
        Assert.Equal(new DateTimeOffset(2024, 1, 1, 12, 0, 5, TimeSpan.Zero).AddTicks(1_234_560), V(r, 5, "at_us"));
        Assert.Equal(new DateTimeOffset(2024, 1, 1, 12, 0, 2, 5, TimeSpan.Zero), V(r, 2, "at_ms"));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_123).AddTicks(4567), V(r, 1, "at_ns"));   // …456,790 ns, truncated to 100 ns ticks
        Assert.Equal(3.35m, V(r, 3, "price"));
        Assert.Null(V(r, 4, "price"));
        Assert.Equal(-6.5m, V(r, 6, "neg"));
        Assert.Equal(new byte[] { 2, 253 }, V(r, 2, "blob"));
        Assert.Equal(Enumerable.Repeat((byte)0, 15).Append((byte)5).ToArray(), V(r, 5, "uid"));        // fixed_size_binary(16) without a UUID annotation stays bytes
        Assert.True(r.Schema["score"].Nullable);
    }

    [Fact]
    public void Reads_Delta_Encoding_Many_Pages_And_Row_Groups()
    {
        var d = Read("delta_uncompressed.parquet");
        Assert.Equal(Enumerable.Range(1, 7).Cast<object>(), d.Rows.Select(x => x[0]));
        Assert.Equal(Enumerable.Range(0, 7).Select(i => (object)(i * 10_000_000_000L)), d.Rows.Select(x => x[1]));
        var m = Read("many_rows.parquet");
        Assert.Equal(300, m.Rows.Count);
        Assert.Equal(Enumerable.Range(0, 300).Select(i => (object)(long)i), m.Rows.Select(x => x[0]));
        Assert.Equal(Enumerable.Range(0, 300).Select(i => (object)(i % 5)), m.Rows.Select(x => x[1]));
    }

    [Fact]
    public void Nested_Columns_Are_Refused_Clearly()
    {
        var ex = Assert.Throws<NotSupportedException>(() => Read("nested.parquet"));
        Assert.Contains("tags", ex.Message);
    }

    [Fact]
    public void Writes_Files_That_Read_Back_And_Imports_Through_Sources()
    {
        var schema = Schema.Builder().Add("id", DataType.Int32).Add("n", DataType.Int64).Add("x", DataType.Float64).Add("ok", DataType.Bool).Add("s", DataType.String)
            .Add("d", DataType.Date).Add("t", DataType.Timestamp).Add("m", DataType.Decimal).Add("b", DataType.Binary).Build();
        var t0 = new DateTimeOffset(2024, 5, 1, 8, 30, 0, TimeSpan.Zero).AddTicks(12_340);
        var rows = Enumerable.Range(0, 1000).Select(i => new object[] { i, (long)i * 1000, i % 7 == 0 ? null : (object)(i / 4.0), i % 2 == 0, i % 5 == 0 ? null : "s" + i,
            new DcDate(19000 + i), t0.AddMinutes(i), i % 3 == 0 ? null : (object)(i * 1.25m - 300m), new byte[] { (byte)i } }).ToList();
        var dir = Path.Combine(Path.GetTempPath(), "dc-pq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using (var f = File.Create(Path.Combine(dir, "out.parquet"))) new ParquetFormat().Write(f, schema, rows, new FormatOptions());
        File.Copy(Path.Combine(dir, "out.parquet"), Path.Combine(Path.GetTempPath(), "dc-parquet-written.parquet"), overwrite: true);   // for manual checks with other tools
        FormatResult back;
        using (var f = File.OpenRead(Path.Combine(dir, "out.parquet"))) back = new ParquetFormat().Read(f, new FormatOptions());
        Assert.Equal(1000, back.Rows.Count);
        for (int i = 0; i < 1000; i += 37)
            for (int c = 0; c < schema.Fields.Count; c++)
                Assert.Equal(rows[i][c], back.Rows[i][c]);

        using var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(dir)) });
        ctx.Sources.Register("pq", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "out.parquet" });
        Assert.Equal(1000, ctx.Datasets.GetTable("pq").Count);
        Assert.Equal(-298.75m, ctx.Queries.Execute(Query.From("pq").Where("id", CompareOp.Equal, 1).Plan)[0, "m"]);
        Assert.Contains(ctx.Formats.All, f => f.Name == "parquet");
        Directory.Delete(dir, true);
    }
}
