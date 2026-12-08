using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>
/// PR #193 review: write-back is lossless or refused (10E-03), type overrides keep the original text, loads report
/// like the probe, and hostile files are issues, not hangs or crashes (10E-01).
/// </summary>
public class DataFileWriteBackTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "probe");

    private static FormatRegistry Formats()
    {
        var f = new FormatRegistry();
        f.Register(new ArrowIpcFormat());
        return f;
    }

    /// <summary>Reads a file as the importer and the editor do: probe for the schema, then typed rows.</summary>
    private static (FormatOptions Options, List<object[]> Rows) Open(byte[] bytes, string file, FormatOptions o = null)
    {
        o ??= new FormatOptions();
        var probe = DataFileProbe.Probe(new MemoryStream(bytes), file, o, Formats());
        Assert.True(probe.Readable, string.Join("; ", probe.Issues));
        var typed = DataFiles.Copy(o);
        typed.Schema = probe.Schema;
        var rows = DataFiles.Read(new MemoryStream(bytes), file, typed, Formats()).Rows.Select(r => (object[])r.Clone()).ToList();
        return (typed, rows);
    }

    private static byte[] Back(byte[] original, string file, FormatOptions o, List<object[]> rows, params string[] key)
        => DataFileWriteBack.Write(original, file, o.Schema, rows, key, o, Formats());

    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

    // A file with what a canonical rewrite would damage: BOM, CRLF, a quoted cell, date-only, offsets, 20-digit ids, TRUE.
    private const string Messy = "id,name,day,at,big,ok\r\n"
        + "1,\"Auckland, NZ\",2024-01-01,2024-01-01T10:00:00+13:00,12345678901234567890,TRUE\r\n"
        + "2,Wellington,2024-02-01,2024-02-01T09:30:00+13:00,98765432109876543210,FALSE\r\n"
        + "\r\n"
        + "3,Christchurch,2024-03-01,2024-03-01T08:00:00+13:00,11111111111111111111,TRUE\r\n";

    private static byte[] MessyBytes => new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Utf8.GetBytes(Messy)).ToArray();

    // ── #4 CSV: cell-level patching ──

    [Fact]
    public void Unedited_Csv_Write_Back_Is_Byte_Identical()
    {
        var bytes = MessyBytes;
        var (o, rows) = Open(bytes, "m.csv");
        Assert.Equal(bytes, Back(bytes, "m.csv", o, rows, "id"));
        Assert.Equal(bytes, Back(bytes, "m.csv", o, rows));          // without a key too
    }

    [Fact]
    public void One_Cell_Edit_Changes_Only_That_Cell()
    {
        var bytes = MessyBytes;
        var (o, rows) = Open(bytes, "m.csv");
        rows[1][1] = "Te Whanganui-a-Tara";
        var result = Back(bytes, "m.csv", o, rows, "id");
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, result.Take(3));
        Assert.Equal(Messy.Replace(",Wellington,", ",Te Whanganui-a-Tara,"), Utf8.GetString(result, 3, result.Length - 3));
    }

    [Fact]
    public void Edited_Cells_And_New_Rows_Use_The_Columns_Style()
    {
        var bytes = MessyBytes;
        var (o, rows) = Open(bytes, "m.csv");
        int day = o.Schema.IndexOf("day"), at = o.Schema.IndexOf("at"), ok = o.Schema.IndexOf("ok");
        rows[0][day] = ((DateTimeOffset)rows[0][day]).AddDays(1);
        rows[0][at] = ((DateTimeOffset)rows[0][at]).AddHours(1);
        rows[0][ok] = false;
        rows.Add(new object[] { 4L, "Hamilton, NZ", rows[2][day], rows[2][at], 4.0, true });
        rows.RemoveAt(2);                                              // delete Christchurch
        var text = Utf8.GetString(Back(bytes, "m.csv", o, rows, "id")).TrimStart('﻿');
        var lines = text.Split("\r\n");
        Assert.Equal("1,\"Auckland, NZ\",2024-01-02,2024-01-01T11:00:00+13:00,12345678901234567890,FALSE", lines[1]);
        Assert.Equal("2,Wellington,2024-02-01,2024-02-01T09:30:00+13:00,98765432109876543210,FALSE", lines[2]);
        Assert.Equal("", lines[3]);                                   // the blank line stays
        Assert.Equal("4,\"Hamilton, NZ\",2024-03-01,2024-03-01T08:00:00+13:00,4,TRUE", lines[4]);
        Assert.DoesNotContain("Christchurch", text);
        Assert.EndsWith("\r\n", text);
    }

    [Fact]
    public void A_Value_That_Would_Read_Back_Differently_Is_Refused()
    {
        var bytes = Utf8.GetBytes("id,name\n1,a\n2,b\n");
        var (o, rows) = Open(bytes, "x.csv");
        rows[0][1] = "NA";                                              // reads back as null
        var ex = Assert.Throws<WriteBackRefusedException>(() => Back(bytes, "x.csv", o, rows, "id"));
        Assert.Contains("'NA'", ex.Message);
    }

    [Fact]
    public void Rows_The_Table_Never_Had_Stay_Untouched()
    {
        // A repeated key and a missing key: those rows were left out of the table and must not be deleted.
        var bytes = Utf8.GetBytes("id,v\n1,a\n1,dup\n,nokey\n2,b\n");
        var (o, rows) = Open(bytes, "x.csv");
        var table = new List<object[]> { rows[0], rows[3] };
        table[1] = new object[] { 2L, "B" };
        Assert.Equal("id,v\n1,a\n1,dup\n,nokey\n2,B\n", Utf8.GetString(Back(bytes, "x.csv", o, table, "id")));
    }

    // ── #2 Encodings ──

    [Fact]
    public void Write_Back_Keeps_The_Files_Encoding_And_Refuses_What_It_Cannot_Hold()
    {
        var latin1 = Encoding.Latin1;
        var bytes = latin1.GetBytes("id,city\n1,Zürich\n2,Köln\n");
        var (o, rows) = Open(bytes, "x.csv", new FormatOptions { Encoding = "iso-8859-1" });
        rows[1][1] = "Düsseldorf";
        Assert.Equal(latin1.GetBytes("id,city\n1,Zürich\n2,Düsseldorf\n"), Back(bytes, "x.csv", o, rows, "id"));
        rows[1][1] = "東京";
        Assert.Throws<WriteBackRefusedException>(() => Back(bytes, "x.csv", o, rows, "id"));

        var writer = new MemoryStream();
        new CsvFormat("csv", ',').Write(writer, o.Schema, new[] { new object[] { 1L, "Zürich" } }, new FormatOptions { Encoding = "iso-8859-1" });
        Assert.Equal(latin1.GetBytes("id,city\n1,Zürich\n"), writer.ToArray());
    }

    // ── #3 JSON / JSON Lines ──

    [Fact]
    public void Json_Lines_Keep_Untouched_Lines_And_Refuse_Nested_Values()
    {
        var bytes = Utf8.GetBytes("{\"id\": 1, \"price\": 1.50, \"name\": \"a\"}\r\n{\"id\": 2, \"price\": 2.50, \"name\": \"b\"}\r\n");
        var (o, rows) = Open(bytes, "x.jsonl");
        Assert.Equal(bytes, Back(bytes, "x.jsonl", o, rows, "id"));
        rows[1][2] = "B";
        Assert.Equal("{\"id\": 1, \"price\": 1.50, \"name\": \"a\"}\r\n{\"id\":2,\"price\":2.50,\"name\":\"B\"}\r\n", Utf8.GetString(Back(bytes, "x.jsonl", o, rows, "id")));

        var nested = Utf8.GetBytes("{\"id\":1,\"tags\":[1,2]}\n{\"id\":2,\"tags\":[3]}\n");
        var (no, nrows) = Open(nested, "n.jsonl");
        nrows[0][0] = 5L;
        Assert.Throws<WriteBackRefusedException>(() => Back(nested, "n.jsonl", no, nrows));
    }

    [Fact]
    public void Json_Is_Written_Back_Only_When_DataCore_Reproduces_It()
    {
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("name", DataType.String).Build();
        var ms = new MemoryStream();
        new JsonFormat().Write(ms, schema, new[] { new object[] { 1L, "a" }, new object[] { 2L, "b" } }, new FormatOptions());
        var ours = ms.ToArray();
        var (o, rows) = Open(ours, "x.json");
        rows[1][1] = "B";
        var back = Back(ours, "x.json", o, rows, "id");
        Assert.Contains("\"B\"", Utf8.GetString(back));

        var compact = Utf8.GetBytes("[{\"id\":1,\"name\":\"a\"},{\"id\":2,\"name\":\"b\"}]");
        (o, rows) = Open(compact, "c.json");
        rows[1][1] = "B";
        Assert.Contains("not written by DataCore", Assert.Throws<WriteBackRefusedException>(() => Back(compact, "c.json", o, rows, "id")).Message);

        var wrapped = Utf8.GetBytes("{\"rows\":[{\"id\":1,\"name\":\"a\"}]}");
        (o, rows) = Open(wrapped, "w.json");
        rows[0][1] = "B";
        Assert.Contains("wrapper", Assert.Throws<WriteBackRefusedException>(() => Back(wrapped, "w.json", o, rows, "id")).Message);

        var nested = Utf8.GetBytes("[{\"id\":1,\"p\":{\"x\":1}}]");
        (o, rows) = Open(nested, "n.json");
        rows[0][0] = 2L;
        Assert.Contains("nested", Assert.Throws<WriteBackRefusedException>(() => Back(nested, "n.json", o, rows)).Message);
    }

    // ── #1 Binary containers ──

    [Fact]
    public void Arrow_File_Format_And_Foreign_Parquet_Are_Refused_DataCore_Written_Files_Round_Trip()
    {
        foreach (var file in new[] { "cities.arrow", "cities.parquet" })
        {
            var bytes = File.ReadAllBytes(Path.Combine(Dir, file));
            var (o, rows) = Open(bytes, file);
            rows[0][1] = "Tāmaki Makaurau";
            Assert.Throws<WriteBackRefusedException>(() => Back(bytes, file, o, rows, "id"));
        }
        foreach (var (file, format) in new (string, IDataFormatProvider)[] { ("ours.parquet", new ParquetFormat()), ("ours.arrows", new ArrowIpcFormat()) })
        {
            var schema = Schema.Builder().Add("id", DataType.Int64).Add("name", DataType.String).Build();
            var ms = new MemoryStream();
            format.Write(ms, schema, new[] { new object[] { 1L, "a" }, new object[] { 2L, "b" } }, new FormatOptions());
            var bytes = ms.ToArray();
            var (o, rows) = Open(bytes, file);
            rows[1][1] = "B";
            var back = Back(bytes, file, o, rows, "id");
            Assert.Equal("B", DataFiles.Read(new MemoryStream(back), file, o, Formats()).Rows[1][1]);
        }
    }

    // ── #6 / #7 Type overrides and loads ──

    [Fact]
    public void A_String_Override_Keeps_The_Original_Text()
    {
        var csv = Utf8.GetBytes("id,amount,day,code\n1,1.50,2024-01-01,007\n2,2.00,2024-01-02,010\n");
        var types = new Dictionary<string, DataType> { ["amount"] = DataType.String, ["day"] = DataType.String, ["id"] = DataType.String };
        var p = DataFileProbe.Probe(new MemoryStream(csv), "x.csv", types: types);
        Assert.Equal(new object[] { "1", "1.50", "2024-01-01", "007" }, p.Sample[0]);

        var json = Utf8.GetBytes("[{\"id\":1,\"amount\":1.50,\"flag\":true}]");
        var j = DataFileProbe.Probe(new MemoryStream(json), "x.json", types: new Dictionary<string, DataType> { ["amount"] = DataType.String, ["flag"] = DataType.String });
        Assert.Equal("1.50", j.Sample[0][1]);
        Assert.Equal("true", j.Sample[0][2]);
        Assert.Equal(DataType.Int64, j.Schema["id"].Type);

        using var ctx = DataContext.Create();
        var t = (DataTable)DataFiles.Load(ctx, "x", new MemoryStream(csv), "x.csv", new FormatOptions { Schema = p.Schema }, key: new[] { "id" });
        Assert.Equal("1.50", t.Find("1")["amount"]);
    }

    [Fact]
    public void Load_Reports_Like_The_Probe_Instead_Of_Throwing()
    {
        var csv = Utf8.GetBytes("id,n\n1,5\n2,lots\n,7\n");
        var schema = Schema.Builder().Add("id", DataType.Int64).Add("n", DataType.Int64).Build();
        var probe = DataFileProbe.Probe(new MemoryStream(csv), "x.csv", new FormatOptions { Schema = schema }, key: new[] { "id" });
        using var ctx = DataContext.Create();
        var t = (DataTable)DataFiles.Load(ctx, "x", new MemoryStream(csv), "x.csv", out var problems, new FormatOptions { Schema = schema }, key: new[] { "id" });
        Assert.Equal(2, t.Count);
        Assert.Null(t.Find(2L)["n"]);
        Assert.Contains(problems, x => x.Contains("'n' is not int64"));
        Assert.Contains(problems, x => x.Contains("left out: key 'id' has no value"));
        Assert.Contains(probe.Issues, x => x.Contains("'n' is not int64"));
        Assert.Equal(1, probe.FailedValues["n"]);
    }

    // ── #8 / #9 Hostile files ──

    private static byte[] Xlsx(string sheetXml)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string name, string text) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(text); }
            Put("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"s\" r:id=\"rId1\"/></sheets></workbook>");
            Put("xl/worksheets/sheet1.xml", sheetXml);
        }
        return ms.ToArray();
    }

    [Fact]
    public void Xlsx_With_A_Far_Away_Column_Or_A_Huge_Part_Is_An_Issue()
    {
        var far = Xlsx("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row><c r=\"A1\" t=\"inlineStr\"><is><t>a</t></is></c><c r=\"ZZZZZZZ1\"><v>1</v></c></row></sheetData></worksheet>");
        var started = DateTime.UtcNow;
        var p = DataFileProbe.Probe(new MemoryStream(far), "x.xlsx");
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.Contains("beyond column XFD", Assert.Single(p.Issues));

        var at = Xlsx("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row><c r=\"XFD1\"><v>1</v></c></row><row><c r=\"XFD2\"><v>2</v></c></row></sheetData></worksheet>");
        Assert.Equal(16384, DataFileProbe.Probe(new MemoryStream(at), "x.xlsx").Schema.Fields.Count);

        var big = Xlsx("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>" + string.Concat(Enumerable.Repeat("<row><c><v>1</v></c></row>", 5000)) + "</sheetData></worksheet>");
        long limit = XlsxFormat.MaxPartBytes;
        try
        {
            XlsxFormat.MaxPartBytes = 4096;
            Assert.Contains("unpacks to", Assert.Single(DataFileProbe.Probe(new MemoryStream(big), "x.xlsx").Issues));
        }
        finally { XlsxFormat.MaxPartBytes = limit; }
    }

    [Fact]
    public void Corrupt_Arrow_Lengths_Are_Issues_Not_Huge_Allocations()
    {
        var bytes = File.ReadAllBytes(Path.Combine(Dir, "cities.arrow"));
        BitConverter.GetBytes(0x7FFFFFF0).CopyTo(bytes, bytes.Length - 10);
        var p = DataFileProbe.Probe(new MemoryStream(bytes), "x.arrow", formats: Formats());
        Assert.False(p.Readable);
        Assert.Contains("footer length", Assert.Single(p.Issues));

        var stream = File.ReadAllBytes(Path.Combine(Dir, "cities.arrows"));
        BitConverter.GetBytes(0x7FFFFFF0).CopyTo(stream, 4);
        Assert.Contains("message length", Assert.Single(DataFileProbe.Probe(new MemoryStream(stream), "x.arrows", formats: Formats()).Issues));
    }

    // ── Low: more probe issues ──

    [Fact]
    public void Probe_Reports_Graph_Id_Problems_And_Rows_With_Extra_Cells()
    {
        var graph = Utf8.GetBytes("<graphml xmlns=\"http://graphml.graphdrawing.org/xmlns\"><graph><node id=\"a\"/><node id=\"a\"/><node id=\"b\"/><edge source=\"a\" target=\"zz\"/></graph></graphml>");
        var g = DataFileProbe.Probe(new MemoryStream(graph), "g.graphml");
        Assert.Contains(g.Issues, i => i.Contains("1 node id repeats") && i.Contains("'a'"));
        Assert.Contains(g.Issues, i => i.Contains("1 edge points at a node that is not in the file") && i.Contains("a → zz"));

        var csv = DataFileProbe.Probe(new MemoryStream(Utf8.GetBytes("a,b\n1,2\n3,4,5\n")), "x.csv");
        Assert.Contains(csv.Issues, i => i.Contains("1 row has more cells than the header (first at row 3)"));
    }
}
