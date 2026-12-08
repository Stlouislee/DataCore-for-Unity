using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>
/// CHECKLIST 10E-01 (DX K5): <see cref="DataFileProbe"/> returns the schema, row count, sample and issues of a file
/// for every built-in format, without a context. Fixtures: Fixtures/probe/make_probe.py (pyarrow 19, openpyxl 3).
/// </summary>
public class DataFileProbeTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "probe");

    private static FormatRegistry WithArrow()
    {
        var formats = new FormatRegistry();
        formats.Register(new ArrowIpcFormat());   // the Runtime assembly's format (UseRuntimeConnectivity adds it to contexts)
        return formats;
    }

    private static ProbeResult Probe(string file, FormatOptions options = null, IReadOnlyList<string> key = null, FormatRegistry formats = null, int sample = 50)
    {
        using var s = File.OpenRead(Path.Combine(Dir, file));
        return DataFileProbe.Probe(s, file, options, formats ?? WithArrow(), sample, key);
    }

    public static IEnumerable<object[]> TableFixtures => new[]
    {
        new object[] { "cities.csv", "csv" }, new object[] { "cities.tsv", "tsv" }, new object[] { "cities.json", "json" },
        new object[] { "cities.jsonl", "jsonl" }, new object[] { "cities.xlsx", "xlsx" }, new object[] { "cities.parquet", "parquet" },
        new object[] { "cities.arrow", "arrow" }, new object[] { "cities.arrows", "arrow" }
    };

    [Theory]
    [MemberData(nameof(TableFixtures))]
    public void Every_Table_Format_Returns_Its_Schema_Rows_And_Sample(string file, string format)
    {
        var p = Probe(file);
        Assert.Empty(p.Issues);
        Assert.Equal(format, p.Format);
        Assert.True(p.Readable);
        Assert.False(p.IsGraph);
        Assert.Equal(new[] { "id", "name", "pop", "capital" }, p.Schema.Fields.Select(f => f.Name));
        Assert.Equal(DataType.Int64, p.Schema["id"].Type);
        Assert.Equal(DataType.String, p.Schema["name"].Type);
        Assert.Equal(DataType.Float64, p.Schema["pop"].Type);
        Assert.Equal(DataType.Bool, p.Schema["capital"].Type);
        Assert.Equal(3, p.Rows);
        Assert.Equal(3, p.Sample.Count);
        Assert.Equal(new object[] { 2L, "Wellington", 0.2, true }, p.Sample[1]);
        Assert.Equal(new FileInfo(Path.Combine(Dir, file)).Length, p.Bytes);
    }

    [Fact]
    public void GeoJson_Returns_Properties_And_Geometry()
    {
        var p = Probe("cities.geojson");
        Assert.Empty(p.Issues);
        Assert.Equal("geojson", p.Format);
        Assert.Equal(3, p.Rows);
        Assert.Equal(DataType.Geometry, p.Schema["geometry"].Type);
        Assert.Equal("EPSG:4326", p.Schema["geometry"].Crs);
        Assert.Equal(DataType.Float64, p.Schema["pop"].Type);
        Assert.Equal("Wellington", p.Sample[1][p.Schema.IndexOf("name")]);
        Assert.NotNull(p.Sample[0][p.Schema.IndexOf("geometry")]);
    }

    [Fact]
    public void GraphML_Returns_Nodes_And_Edges()
    {
        var p = Probe("graph.graphml");
        Assert.Empty(p.Issues);
        Assert.Equal("graphml", p.Format);
        Assert.True(p.IsGraph);
        Assert.Equal(new[] { "id", "label" }, p.Schema.Fields.Select(f => f.Name));
        Assert.Equal(3, p.Rows);
        Assert.Equal(2, p.Edges);
        Assert.Equal(DataType.Float64, p.EdgeSchema["weight"].Type);
        Assert.Equal(new object[] { "a", "b", 1.5 }, p.EdgeSample[0]);
    }

    [Fact]
    public void Every_Built_In_Format_Has_A_Fixture()
    {
        var covered = new[] { "cities.csv", "cities.tsv", "cities.json", "cities.jsonl", "cities.xlsx", "cities.parquet", "cities.arrow", "cities.geojson", "graph.graphml" }
            .Select(f => WithArrow().ForPath(f).Name).ToHashSet();
        using var ctx = DataContext.Create().UseRuntimeConnectivity();
        Assert.Equal(ctx.Formats.All.Select(f => f.Name).OrderBy(n => n), covered.OrderBy(n => n));
    }

    [Fact]
    public void Sample_Is_Limited_And_Rows_Are_Exact()
    {
        var p = Probe("cities.csv", sample: 2);
        Assert.Equal(2, p.Sample.Count);
        Assert.Equal(3, p.Rows);
    }

    [Fact]
    public void Delimiter_And_Header_Options_Are_Used()
    {
        var p = Probe("cities_semicolon.csv", new FormatOptions { Delimiter = ';' });
        Assert.Empty(p.Issues);
        Assert.Equal(4, p.Schema.Fields.Count);
        var noHeader = Probe("cities.csv", new FormatOptions { HasHeader = false });
        Assert.Equal(4, noHeader.Rows);
        Assert.Equal("column1", noHeader.Schema.Fields[0].Name);
    }

    [Fact]
    public void Type_Overrides_Convert_Values_And_Report_What_Does_Not_Convert()
    {
        var target = Schema.Builder().Add("id", DataType.Int32).Add("name", DataType.String).Add("pop", DataType.Float64).Add("capital", DataType.Bool).Build();
        var p = Probe("cities_bad.csv", new FormatOptions { Schema = target }, key: new[] { "id" });
        Assert.Equal(target, p.Schema);
        Assert.Equal(1, p.Sample[0][0]);                        // converted to int32
        Assert.Null(p.Sample[1][2]);                            // 'lots' is not a float64
        Assert.Contains(p.Issues, i => i.Contains("1 row: 'pop' is not float64") && i.Contains("'lots'"));
        Assert.Equal(1, p.FailedValues["pop"]);
        Assert.Contains(p.Issues, i => i.Contains("key 'id' repeats"));

        // Parquet ignores a schema it is given; the probe converts anyway.
        var asText = Schema.Builder().Add("id", DataType.String).Add("pop", DataType.Int64).Build();
        var q = Probe("cities.parquet", new FormatOptions { Schema = asText });
        Assert.Equal("2", q.Sample[1][0]);
        Assert.Contains(q.Issues, i => i.Contains("3 rows: 'pop' is not int64"));
    }

    [Fact]
    public void Inference_Uses_Every_Row_So_A_Late_Odd_Value_Is_Not_A_Failure()
    {
        var csv = "n\n" + string.Concat(Enumerable.Range(0, 1500).Select(i => i + "\n")) + "many\n";
        var p = DataFileProbe.Probe(new MemoryStream(Encoding.UTF8.GetBytes(csv)), "late.csv");
        Assert.True(p.Readable);
        Assert.Equal(DataType.String, p.Schema["n"].Type);
        Assert.Equal(1501, p.Rows);
    }

    [Fact]
    public void Unreadable_Unknown_And_Empty_Files_Are_Issues_Not_Exceptions()
    {
        var bad = DataFileProbe.Probe(new MemoryStream(Encoding.UTF8.GetBytes("{ not json")), "x.json");
        Assert.False(bad.Readable);
        Assert.Equal("json", bad.Format);
        Assert.Contains("Not readable as json", Assert.Single(bad.Issues));

        var unknown = DataFileProbe.Probe(new MemoryStream(new byte[] { 1 }), "x.weird");
        Assert.Null(unknown.Format);
        Assert.Contains(".weird", Assert.Single(unknown.Issues));

        var empty = DataFileProbe.Probe(new MemoryStream(), "x.csv");
        Assert.Equal("The file is empty.", Assert.Single(empty.Issues));

        var named = DataFileProbe.Probe(new MemoryStream(Encoding.UTF8.GetBytes("a\n1\n")), "data.txt", format: "csv");
        Assert.Equal(1, named.Rows);
    }

    [Fact]
    public void Missing_Key_Field_And_Empty_Fields_Are_Reported()
    {
        var p = DataFileProbe.Probe(new MemoryStream(Encoding.UTF8.GetBytes("a,b\n1,\n2,\n")), "x.csv", key: new[] { "nope" });
        Assert.Contains("Field 'b' has no values.", p.Issues);
        Assert.Contains("Key field 'nope' is not in the file.", p.Issues);
    }

    [Fact]
    public void Load_Creates_A_Keyed_Table_Typed_To_The_Given_Schema()
    {
        using var ctx = DataContext.Create().UseRuntimeConnectivity();
        var target = Schema.Builder().Add("id", DataType.Int32).Add("name", DataType.String).Add("pop", DataType.Float64).Add("capital", DataType.Bool).Build();
        foreach (var file in new[] { "cities.csv", "cities.parquet", "cities.arrow" })
        {
            using var s = File.OpenRead(Path.Combine(Dir, file));
            var t = (DataTable)DataFiles.Load(ctx, Path.GetFileNameWithoutExtension(file) + "_" + Path.GetExtension(file).TrimStart('.'), s, file,
                new FormatOptions { Schema = target }, key: new[] { "id" });
            Assert.Equal(new[] { "id" }, t.Schema.PrimaryKey);
            Assert.Equal(DataType.Int32, t.Schema["id"].Type);
            Assert.Equal("Wellington", t.Find(2)["name"]);
        }
        using (var s = File.OpenRead(Path.Combine(Dir, "cities.csv")))
            Assert.Throws<InvalidOperationException>(() => DataFiles.Load(ctx, "cities_csv", s, "cities.csv"));
        using (var s = File.OpenRead(Path.Combine(Dir, "cities_bad.csv")))
        {
            // As the probe: an unconvertible value loads as null and is reported; a repeated key leaves the row out.
            var bad = (DataTable)DataFiles.Load(ctx, "bad", s, "cities_bad.csv", out var problems, new FormatOptions { Schema = target }, key: new[] { "id" });
            Assert.Equal(2, bad.Count);
            Assert.Null(bad.Find(2)["pop"]);
            Assert.Contains(problems, p => p.Contains("'pop' is not float64"));
            Assert.Contains(problems, p => p.Contains("1 row left out: key 'id' repeats"));
        }
        using (var s = File.OpenRead(Path.Combine(Dir, "graph.graphml")))
            Assert.IsType<DataGraph>(DataFiles.Load(ctx, "graph", s, "graph.graphml"));
    }

    [Fact]
    public void Write_Refuses_Formats_That_Cannot_Write()
    {
        var schema = Schema.Builder().Add("a", DataType.Int64).Build();
        Assert.Throws<CapabilityNotSupportedException>(() => DataFiles.Write(new MemoryStream(), new XlsxFormat(), schema, new[] { new object[] { 1L } }));
        var ms = new MemoryStream();
        DataFiles.Write(ms, new CsvFormat("csv", ','), schema, new[] { new object[] { 1L } }, new FormatOptions { Delimiter = ';', HasHeader = false });
        Assert.Equal("1\n", Encoding.UTF8.GetString(ms.ToArray()));
    }
}
