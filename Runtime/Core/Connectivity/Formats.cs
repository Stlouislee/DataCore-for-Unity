using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>Options for reading and writing files (SPEC §6 文件导入可指定编码、分隔符、表头).</summary>
    public sealed class FormatOptions
    {
        /// <summary>Text encoding name (default UTF-8; a BOM wins).</summary>
        public string Encoding { get; set; } = "utf-8";
        public char? Delimiter { get; set; }
        public bool HasHeader { get; set; } = true;

        /// <summary>Use this schema instead of inferring one (fields by name).</summary>
        public Schema Schema { get; set; }

        /// <summary>Rows sampled to infer types. Default 1000.</summary>
        public int InferRows { get; set; } = 1000;

        /// <summary>Excel: sheet name (default the first).</summary>
        public string Sheet { get; set; }

        /// <summary>Text that means "missing" in addition to the empty string.</summary>
        public IReadOnlyList<string> NullValues { get; set; } = new[] { "", "NULL", "null", "NA", "N/A" };

        internal Encoding TextEncoding => System.Text.Encoding.GetEncoding(Encoding ?? "utf-8");
    }

    /// <summary>Rows read from a file: a table, or a graph's nodes and edges.</summary>
    public sealed class FormatResult
    {
        private List<object[]> _rows;

        public Schema Schema { get; set; }

        /// <summary>The rows (built from <see cref="Batches"/> on first use when the format read columns).</summary>
        public List<object[]> Rows
        {
            get => _rows ??= Batches != null ? Batches.SelectMany(b => b.ToRows()).ToList() : new List<object[]>();
            set { _rows = value; Batches = null; } // rows set by hand replace what was read
        }

        /// <summary>Columnar formats (Parquet) read into column batches; queries scan them without building rows.</summary>
        public IReadOnlyList<Plan.ColumnBatch> Batches { get; set; }
        public bool IsGraph => Edges != null;
        public Schema EdgeSchema { get; set; }
        public List<object[]> Edges { get; set; }
    }

    /// <summary>A file format (SPEC §20 <c>IDataFormatProvider</c>): read into rows, write rows out.</summary>
    public interface IDataFormatProvider
    {
        string Name { get; }
        IReadOnlyList<string> Extensions { get; }
        string MediaType { get; }
        bool CanRead { get; }
        bool CanWrite { get; }
        FormatResult Read(Stream input, FormatOptions options);
        void Write(Stream output, Schema schema, IEnumerable<object[]> rows, FormatOptions options);
    }

    /// <summary>The formats of a context; built-ins plus any registered.</summary>
    public sealed class FormatRegistry
    {
        private readonly DataContext _context;
        private readonly List<IDataFormatProvider> _formats = new List<IDataFormatProvider>();

        /// <summary>The built-in formats, not tied to a context (for <see cref="DataFileProbe"/>, tools and CI). Register more with <see cref="Register"/>.</summary>
        public FormatRegistry() : this(null) { }

        internal FormatRegistry(DataContext context)
        {
            _context = context;
            foreach (var f in new IDataFormatProvider[] { new CsvFormat("csv", ','), new CsvFormat("tsv", '\t'), new JsonFormat(), new JsonLinesFormat(), new GeoJsonFormat(), new GraphMLFormat(), new XlsxFormat(), new ParquetFormat() })
                Register(f);
        }

        public void Register(IDataFormatProvider format)
        {
            if (format == null) throw new ArgumentNullException(nameof(format));
            lock (_formats) { _formats.RemoveAll(f => f.Name == format.Name); _formats.Add(format); }
            _context?.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Format, format.Name, "1.0.0", format.MediaType,
                capabilities: new[] { format.CanRead ? "read" : null, format.CanWrite ? "write" : null }.Where(x => x != null)), format);
        }

        public IReadOnlyList<IDataFormatProvider> All { get { lock (_formats) return _formats.ToList(); } }

        public IDataFormatProvider this[string name]
        {
            get { lock (_formats) return _formats.FirstOrDefault(f => f.Name == name) ?? throw new ResourceNotFoundException("format", name); }
        }

        /// <summary>The format for a file name by extension, or <c>null</c> when none reads it.</summary>
        public IDataFormatProvider TryForPath(string path)
        {
            var ext = Path.GetExtension(path ?? "").TrimStart('.').ToLowerInvariant();
            lock (_formats) return _formats.LastOrDefault(f => f.Extensions.Contains(ext));
        }

        /// <summary>The format for a file name by extension (<c>.csv</c>, <c>.jsonl</c> …).</summary>
        public IDataFormatProvider ForPath(string path)
        {
            var ext = Path.GetExtension(path ?? "").TrimStart('.').ToLowerInvariant();
            lock (_formats) return _formats.LastOrDefault(f => f.Extensions.Contains(ext))
                ?? throw new CapabilityNotSupportedException("format:" + ext, $"no format reads '.{ext}' files; register an IDataFormatProvider.");
        }
    }

    internal static class Infer
    {
        public static Schema Schema(IReadOnlyList<string> names, IReadOnlyList<string[]> rows, FormatOptions o)
        {
            var b = Model.Schema.Builder();
            for (int c = 0; c < names.Count; c++)
            {
                var sample = rows.Take(o.InferRows).Select(r => c < r.Length ? r[c] : null).Where(v => v != null && !o.NullValues.Contains(v)).ToList();
                b.Add(names[c], TypeOf(sample));
            }
            return b.Build();
        }

        public static DataType TypeOf(IReadOnlyList<string> sample)
        {
            if (sample.Count == 0) return DataType.String;
            // Leading zeros (postcodes, ids) mean text, not numbers.
            if (sample.Any(v => v.Length > 1 && v[0] == '0' && char.IsDigit(v[1]))) return DataType.String;
            if (sample.All(v => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))) return DataType.Int64;
            if (sample.All(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _))) return DataType.Float64;
            if (sample.All(v => v == "true" || v == "false" || v == "True" || v == "False" || v == "TRUE" || v == "FALSE")) return DataType.Bool;
            if (sample.All(v => v.Length >= 10 && v[4] == '-' && DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))) return DataType.Timestamp;
            return DataType.String;
        }

        public static object Value(string text, DataType type, FormatOptions o)
        {
            if (text == null || o.NullValues.Contains(text)) return null;
            if (type.Equals(DataType.Bool)) return bool.Parse(text);
            if (type.Equals(DataType.Timestamp)) return DataValues.Normalize(DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal), type);
            return DataValues.Cast(text, type);
        }

        public static FormatResult Table(IReadOnlyList<string> names, IReadOnlyList<string[]> rows, FormatOptions o)
        {
            var schema = o.Schema ?? Schema(names, rows, o);
            var at = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < names.Count; i++) if (!at.ContainsKey(names[i])) at[names[i]] = i;
            var idx = schema.Fields.Select(f => at.TryGetValue(f.Name, out var i) ? i : -1).ToArray();
            var result = new FormatResult { Schema = schema };
            int line = o.HasHeader ? 2 : 1;
            foreach (var r in rows)
            {
                var values = new object[schema.Fields.Count];
                for (int i = 0; i < values.Length; i++)
                {
                    string text = idx[i] >= 0 && idx[i] < r.Length ? r[idx[i]] : null;
                    try { values[i] = Value(text, schema.Fields[i].Type, o); }
                    catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is DataTypeMismatchException)
                    {
                        throw new FormatException($"Row {line}, field '{schema.Fields[i].Name}': '{text}' is not {schema.Fields[i].Type}.", ex);
                    }
                }
                result.Rows.Add(values);
                line++;
            }
            return result;
        }

        public static string Text(Stream s, FormatOptions o)
        {
            using (var r = new StreamReader(s, o.TextEncoding, detectEncodingFromByteOrderMarks: true)) return r.ReadToEnd();
        }

        public static void WriteText(Stream s, string text, FormatOptions o = null)
        {
            var bytes = WriteEncoding(o).GetBytes(text);
            s.Write(bytes, 0, bytes.Length);
        }

        /// <summary>
        /// The encoding text is written in: <see cref="FormatOptions.Encoding"/> (UTF-8 without a BOM by default). A
        /// character the encoding cannot hold fails (<see cref="EncoderFallbackException"/>) instead of becoming '?'.
        /// </summary>
        public static Encoding WriteEncoding(FormatOptions o)
        {
            var name = o?.Encoding;
            if (string.IsNullOrEmpty(name) || name.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || name.Equals("utf8", StringComparison.OrdinalIgnoreCase))
                return new UTF8Encoding(false, throwOnInvalidBytes: true);
            return System.Text.Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
        }

        /// <summary>A JSON value without a declared type.</summary>
        public static object Untyped(JsonNode v)
        {
            switch (v?.Kind)
            {
                case null: case JsonKind.Null: return null;
                case JsonKind.Boolean: return v.AsBoolean();
                case JsonKind.String: return v.AsString();
                case JsonKind.Number: return long.TryParse(v.NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? (object)l : v.AsDouble();
                default: return v.ToJson();
            }
        }

        public static DataType TypeOfValues(IEnumerable<object> values)
        {
            var present = values.Where(v => v != null).ToList();
            if (present.Count == 0) return DataType.String;
            if (present.All(v => v is long)) return DataType.Int64;
            if (present.All(v => v is long || v is double)) return DataType.Float64;
            if (present.All(v => v is bool)) return DataType.Bool;
            return DataType.String;
        }

        public static FormatResult FromObjects(IReadOnlyList<JsonNode> objects, FormatOptions o)
        {
            var names = new List<string>();
            foreach (var obj in objects) foreach (var m in obj.Members) if (!names.Contains(m.Key)) names.Add(m.Key);
            var raw = objects.Select(obj => names.Select(n => Untyped(obj[n])).ToArray()).ToList();
            Schema schema = o.Schema;
            if (schema == null)
            {
                var b = Model.Schema.Builder();
                for (int i = 0; i < names.Count; i++) b.Add(names[i], TypeOfValues(raw.Take(o.InferRows).Select(r => r[i])));
                schema = b.Build();
            }
            var result = new FormatResult { Schema = schema };
            foreach (var obj in objects)
                result.Rows.Add(schema.Fields.Select(f => obj[f.Name] == null || obj[f.Name].IsNull ? null
                    : f.Type.Equals(DataType.String) && obj[f.Name].Kind != JsonKind.String ? obj[f.Name].ToJson()
                    : DataValues.FromJson(obj[f.Name], f.Type)).ToArray());
            return result;
        }

        public static JsonNode RowJson(Schema schema, object[] row)
        {
            var o = JsonNode.Object();
            for (int i = 0; i < schema.Fields.Count; i++) o.Set(schema.Fields[i].Name, DataValues.ToJson(row[i], schema.Fields[i].Type));
            return o;
        }
    }

    /// <summary>CSV and TSV (RFC 4180 quoting; encoding, delimiter and header options).</summary>
    public sealed class CsvFormat : IDataFormatProvider, ITextGridFormat
    {
        private readonly char _delimiter;
        public CsvFormat(string name, char delimiter) { Name = name; _delimiter = delimiter; Extensions = new[] { name }; }
        public string Name { get; }
        public IReadOnlyList<string> Extensions { get; }
        public string MediaType => _delimiter == '\t' ? "text/tab-separated-values" : "text/csv";
        public bool CanRead => true;
        public bool CanWrite => true;

        public FormatResult Read(Stream input, FormatOptions o)
        {
            var g = ReadGrid(input, o);
            if (g.Names.Count == 0 && g.Rows.Count == 0) return new FormatResult { Schema = o.Schema ?? Schema.Builder().Build() };
            return Infer.Table(g.Names, g.Rows, o);
        }

        TextGrid ITextGridFormat.ReadGrid(Stream input, FormatOptions o) => ReadGrid(input, o);

        /// <summary>The cells as text, unconverted (typed reads keep the original text this way).</summary>
        internal TextGrid ReadGrid(Stream input, FormatOptions o)
        {
            var records = Parse(Infer.Text(input, o), o.Delimiter ?? _delimiter);
            if (records.Count == 0) return new TextGrid();
            var names = o.HasHeader ? records[0].Select(h => h.Trim()).ToList() : Enumerable.Range(1, records.Max(r => r.Length)).Select(i => "column" + i).ToList();
            return TextGrid.Of(names, o.HasHeader ? records.Skip(1).ToList() : records, o.HasHeader ? 2 : 1, o);
        }

        internal static List<string[]> Parse(string text, char d)
        {
            var rows = new List<string[]>();
            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false, any = false;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (quoted)
                {
                    if (ch == '"') { if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; } else quoted = false; }
                    else cell.Append(ch);
                    continue;
                }
                if (ch == '"') { quoted = true; any = true; }
                else if (ch == d) { row.Add(cell.ToString()); cell.Clear(); any = true; }
                else if (ch == '\n' || ch == '\r')
                {
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    if (any || cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row.ToArray()); }
                    row.Clear(); cell.Clear(); any = false;
                }
                else { cell.Append(ch); any = true; }
            }
            if (quoted) throw new FormatException("Unterminated quoted field.");
            if (any || cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row.ToArray()); }
            return rows;
        }

        public void Write(Stream output, Schema schema, IEnumerable<object[]> rows, FormatOptions o)
        {
            char d = o?.Delimiter ?? _delimiter;
            var sb = new StringBuilder();
            if (o?.HasHeader != false) sb.Append(string.Join(d.ToString(), schema.Fields.Select(f => Cell(f.Name, d)))).Append('\n');
            foreach (var r in rows) sb.Append(string.Join(d.ToString(), r.Select(v => Cell(DataValues.ToCanonicalString(v), d)))).Append('\n');
            Infer.WriteText(output, sb.ToString(), o);
        }

        private static string Cell(string s, char d)
            => s == null ? "" : s.IndexOfAny(new[] { d, '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    /// <summary>JSON: an array of objects, or an object with a <c>rows</c>/<c>data</c>/<c>items</c> array.</summary>
    public sealed class JsonFormat : IDataFormatProvider, ITextGridFormat
    {
        public string Name => "json";
        public IReadOnlyList<string> Extensions { get; } = new[] { "json" };
        public string MediaType => "application/json";
        public bool CanRead => true;
        public bool CanWrite => true;

        public FormatResult Read(Stream input, FormatOptions o) => FromNode(JsonNode.Parse(Infer.Text(input, o)), o);

        TextGrid ITextGridFormat.ReadGrid(Stream input, FormatOptions o) => TextGrid.OfJson(Items(JsonNode.Parse(Infer.Text(input, o))), o);

        internal static IReadOnlyList<JsonNode> Items(JsonNode n)
            => (n.Kind == JsonKind.Array ? n : n["rows"] ?? n["data"] ?? n["items"] ?? n["results"]
                ?? throw new FormatException("Expected an array of objects, or an object with 'rows', 'data', 'items' or 'results'.")).Items;

        internal static FormatResult FromNode(JsonNode n, FormatOptions o)
        {
            var arr = n.Kind == JsonKind.Array ? n : n["rows"] ?? n["data"] ?? n["items"] ?? n["results"]
                ?? throw new FormatException("Expected an array of objects, or an object with 'rows', 'data', 'items' or 'results'.");
            return Infer.FromObjects(arr.Items, o);
        }

        public void Write(Stream output, Schema schema, IEnumerable<object[]> rows, FormatOptions o)
            => Infer.WriteText(output, JsonNode.Array(rows.Select(r => Infer.RowJson(schema, r))).ToJson(indented: true), o);
    }

    /// <summary>JSON Lines: one object per line.</summary>
    public sealed class JsonLinesFormat : IDataFormatProvider, ITextGridFormat
    {
        public string Name => "jsonl";
        public IReadOnlyList<string> Extensions { get; } = new[] { "jsonl", "ndjson" };
        public string MediaType => "application/x-ndjson";
        public bool CanRead => true;
        public bool CanWrite => true;

        public FormatResult Read(Stream input, FormatOptions o) => Infer.FromObjects(Objects(input, o), o);

        TextGrid ITextGridFormat.ReadGrid(Stream input, FormatOptions o) => TextGrid.OfJson(Objects(input, o), o);

        private static List<JsonNode> Objects(Stream input, FormatOptions o)
        {
            var lines = Infer.Text(input, o).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var objects = new List<JsonNode>();
            for (int i = 0; i < lines.Count; i++)
            {
                try { objects.Add(JsonNode.Parse(lines[i])); }
                catch (FormatException ex) { throw new FormatException($"Line {i + 1}: {ex.Message}", ex); }
            }
            return objects;
        }

        public void Write(Stream output, Schema schema, IEnumerable<object[]> rows, FormatOptions o)
            => Infer.WriteText(output, string.Concat(rows.Select(r => Infer.RowJson(schema, r).ToJson() + "\n")), o);
    }

    /// <summary>GeoJSON FeatureCollection → a table: <c>id</c>, <c>geometry_type</c>, <c>geometry</c> (GeoJSON text) and the properties.</summary>
    public sealed class GeoJsonFormat : IDataFormatProvider
    {
        public string Name => "geojson";
        public IReadOnlyList<string> Extensions { get; } = new[] { "geojson" };
        public string MediaType => "application/geo+json";
        public bool CanRead => true;
        public bool CanWrite => false;

        public FormatResult Read(Stream input, FormatOptions o)
        {
            var n = JsonNode.Parse(Infer.Text(input, o));
            var features = n.GetString("type") == "FeatureCollection" ? n.Required("features").Items : new[] { n };
            var objects = features.Select((f, i) =>
            {
                var obj = JsonNode.Object().Set("id", f["id"] ?? JsonNode.From((long)i)).Set("geometry_type", f["geometry"]?.GetString("type"));
                foreach (var m in f["properties"]?.Members ?? Array.Empty<KeyValuePair<string, JsonNode>>()) if (m.Key != "geometry") obj.Set(m.Key, m.Value);
                return obj;
            }).ToList();
            var r = Infer.FromObjects(objects, o);
            // Geometry as a real spatial value (SPEC §5.2), in WGS 84 as GeoJSON requires (RFC 7946).
            var b = Schema.Builder();
            foreach (var f in r.Schema.Fields) b.Add(f);
            b.Add(new Field("geometry", DataType.Geometry).WithSemanticType("geometry").WithCrs("EPSG:4326"));
            r.Schema = b.Build();
            for (int i = 0; i < r.Rows.Count; i++)
            {
                var g = features[i]["geometry"];
                var geom = g == null || g.IsNull ? null : Models.Geometry.FromGeoJson(g, "EPSG:4326");
                r.Rows[i] = r.Rows[i].Concat(new object[] { geom }).ToArray();
            }
            return r;
        }

        public void Write(Stream output, Schema schema, IEnumerable<object[]> rows, FormatOptions o)
            => throw new CapabilityNotSupportedException("format-write:geojson", "writing GeoJSON is not supported yet.");
    }

    /// <summary>GraphML → nodes and edges (attributes by their declared keys).</summary>
    public sealed class GraphMLFormat : IDataFormatProvider
    {
        public string Name => "graphml";
        public IReadOnlyList<string> Extensions { get; } = new[] { "graphml" };
        public string MediaType => "application/graphml+xml";
        public bool CanRead => true;
        public bool CanWrite => false;

        public FormatResult Read(Stream input, FormatOptions o)
        {
            var doc = new XmlDocument { XmlResolver = null };
            using (var r = XmlReader.Create(new StringReader(Infer.Text(input, o)), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })) doc.Load(r);
            var ns = new XmlNamespaceManager(doc.NameTable);
            ns.AddNamespace("g", doc.DocumentElement?.NamespaceURI ?? "");
            string P(string x) => string.IsNullOrEmpty(doc.DocumentElement?.NamespaceURI) ? x.Replace("g:", "") : x;
            var keys = new Dictionary<string, (string Name, string For, string Type)>();
            foreach (XmlElement k in doc.SelectNodes(P("//g:key"), ns))
                keys[k.GetAttribute("id")] = (k.HasAttribute("attr.name") ? k.GetAttribute("attr.name") : k.GetAttribute("id"), k.GetAttribute("for"), k.GetAttribute("attr.type"));
            DataType T(string t) => t == "int" || t == "long" ? DataType.Int64 : t == "float" || t == "double" ? DataType.Float64 : t == "boolean" ? DataType.Bool : DataType.String;
            var nodeKeys = keys.Where(k => k.Value.For == "node" || k.Value.For == "all").ToList();
            var edgeKeys = keys.Where(k => k.Value.For == "edge" || k.Value.For == "all").ToList();
            var nb = Schema.Builder().Key("id", DataType.String);
            foreach (var k in nodeKeys) if (k.Value.Name != "id") nb.Add(k.Value.Name, T(k.Value.Type));
            var eb = Schema.Builder().Add("source", DataType.String).Add("target", DataType.String);
            foreach (var k in edgeKeys) if (k.Value.Name != "source" && k.Value.Name != "target") eb.Add(k.Value.Name, T(k.Value.Type));
            var result = new FormatResult { Schema = nb.Build(), EdgeSchema = eb.Build(), Edges = new List<object[]>() };
            object[] Values(XmlElement e, Schema s, int start, List<KeyValuePair<string, (string Name, string For, string Type)>> ks)
            {
                var v = new object[s.Fields.Count];
                foreach (XmlElement d in e.SelectNodes(P("g:data"), ns))
                {
                    var key = ks.FirstOrDefault(k => k.Key == d.GetAttribute("key"));
                    if (key.Key == null) continue;
                    int i = s.IndexOf(key.Value.Name);
                    if (i >= start) v[i] = Infer.Value(d.InnerText, s.Fields[i].Type, o);
                }
                return v;
            }
            foreach (XmlElement n in doc.SelectNodes(P("//g:node"), ns)) { var v = Values(n, result.Schema, 1, nodeKeys); v[0] = n.GetAttribute("id"); result.Rows.Add(v); }
            foreach (XmlElement e in doc.SelectNodes(P("//g:edge"), ns)) { var v = Values(e, result.EdgeSchema, 2, edgeKeys); v[0] = e.GetAttribute("source"); v[1] = e.GetAttribute("target"); result.Edges.Add(v); }
            return result;
        }

        public void Write(Stream output, Schema schema, IEnumerable<object[]> rows, FormatOptions o)
            => throw new CapabilityNotSupportedException("format-write:graphml", "writing GraphML is not supported yet.");
    }

    /// <summary>Excel .xlsx (Office Open XML): reads one sheet; the first row is the header.</summary>
    public sealed class XlsxFormat : IDataFormatProvider, ITextGridFormat
    {
        public string Name => "xlsx";
        public IReadOnlyList<string> Extensions { get; } = new[] { "xlsx" };
        public string MediaType => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
        public bool CanRead => true;
        public bool CanWrite => false;

        /// <summary>Columns in a sheet (A … XFD, as Excel).</summary>
        public const int MaxColumns = 16384;

        /// <summary>Largest decompressed size of one part of a workbook; a larger part (a zip bomb) is refused, not unpacked.</summary>
        public static long MaxPartBytes { get; set; } = 256L << 20;

        public FormatResult Read(Stream input, FormatOptions o)
        {
            var g = ReadGrid(input, o);
            if (g.Names.Count == 0 && g.Rows.Count == 0) return new FormatResult { Schema = o.Schema ?? Schema.Builder().Build() };
            return Infer.Table(g.Names, g.Rows, o);
        }

        TextGrid ITextGridFormat.ReadGrid(Stream input, FormatOptions o) => ReadGrid(input, o);

        internal TextGrid ReadGrid(Stream input, FormatOptions o)
        {
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
            {
                XmlDocument Load(string path)
                {
                    var entry = zip.GetEntry(path);
                    if (entry == null) return null;
                    if (entry.Length > MaxPartBytes) throw new FormatException($"Workbook part '{path}' unpacks to {entry.Length} bytes (limit {MaxPartBytes}).");
                    var doc = new XmlDocument { XmlResolver = null };
                    using (var s = new LimitedStream(entry.Open(), MaxPartBytes, path))
                    using (var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })) doc.Load(r);
                    return doc;
                }
                const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
                var ns = new XmlNamespaceManager(new NameTable());
                ns.AddNamespace("m", Main);
                ns.AddNamespace("r", Rel);
                ns.AddNamespace("p", "http://schemas.openxmlformats.org/package/2006/relationships");
                var shared = new List<string>();
                var sst = Load("xl/sharedStrings.xml");
                if (sst != null) foreach (XmlElement si in sst.SelectNodes("//m:si", ns)) shared.Add(string.Concat(si.SelectNodes(".//m:t", ns).Cast<XmlNode>().Select(t => t.InnerText)));
                var wb = Load("xl/workbook.xml") ?? throw new FormatException("Not an .xlsx workbook.");
                var sheets = wb.SelectNodes("//m:sheets/m:sheet", ns).Cast<XmlElement>().ToList();
                var sheet = (o.Sheet == null ? sheets.FirstOrDefault() : sheets.FirstOrDefault(s => s.GetAttribute("name") == o.Sheet))
                    ?? throw new ResourceNotFoundException("sheet", o.Sheet ?? "(first)");
                var rid = sheet.GetAttribute("id", Rel);
                var rels = Load("xl/_rels/workbook.xml.rels");
                var target = rels?.SelectNodes("//p:Relationship", ns).Cast<XmlElement>().FirstOrDefault(r => r.GetAttribute("Id") == rid)?.GetAttribute("Target") ?? "worksheets/sheet1.xml";
                var ws = Load("xl/" + target.TrimStart('/').Replace("xl/", "")) ?? throw new FormatException($"Sheet part '{target}' is missing.");
                var grid = new List<string[]>();
                foreach (XmlElement row in ws.SelectNodes("//m:sheetData/m:row", ns))
                {
                    var cells = new SortedDictionary<int, string>();
                    int previous = -1;
                    foreach (XmlElement c in row.SelectNodes("m:c", ns))
                    {
                        // 'r' is optional: without it a cell is the one after the previous cell.
                        int col = c.HasAttribute("r") ? Column(c.GetAttribute("r")) : previous + 1;
                        if (col < 0 || col >= MaxColumns) throw new FormatException($"Cell '{c.GetAttribute("r")}' is beyond column XFD.");
                        previous = col;
                        string type = c.GetAttribute("t"), v = c.SelectSingleNode("m:v", ns)?.InnerText;
                        cells[col] = type == "s" && v != null ? shared[int.Parse(v, CultureInfo.InvariantCulture)]
                            : type == "inlineStr" ? c.SelectSingleNode(".//m:t", ns)?.InnerText
                            : type == "b" ? (v == "1" ? "true" : "false") : v;
                    }
                    int width = cells.Count == 0 ? 0 : cells.Keys.Max() + 1;
                    grid.Add(Enumerable.Range(0, width).Select(i => cells.TryGetValue(i, out var s) ? s : null).ToArray());
                }
                if (grid.Count == 0) return new TextGrid();
                int w2 = grid.Max(r => r.Length);
                var names = o.HasHeader ? Enumerable.Range(0, w2).Select(i => i < grid[0].Length && grid[0][i] != null ? grid[0][i] : "column" + (i + 1)).ToList()
                    : Enumerable.Range(1, w2).Select(i => "column" + i).ToList();
                return TextGrid.Of(names, o.HasHeader ? grid.Skip(1).ToList() : grid, o.HasHeader ? 2 : 1, o);
            }
        }

        private static int Column(string reference)
        {
            int col = 0;
            foreach (var ch in reference)
            {
                if (!char.IsLetter(ch)) break;
                col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
                if (col > MaxColumns) return MaxColumns;          // beyond XFD: refused by the caller, never a huge row
            }
            return col - 1;
        }

        public void Write(Stream output, Schema schema, IEnumerable<object[]> rows, FormatOptions o)
            => throw new CapabilityNotSupportedException("format-write:xlsx", "writing Excel is not supported; export CSV.");
    }
}
