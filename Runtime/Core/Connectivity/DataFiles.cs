using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>What <see cref="DataFileProbe.Probe"/> found in a data file (DX K5).</summary>
    public sealed class ProbeResult
    {
        /// <summary>The format that read the file (<c>csv</c>, <c>parquet</c> …), or <c>null</c> when none could.</summary>
        public string Format { get; internal set; }

        /// <summary>The schema of the rows (graphs: of the nodes). <c>null</c> when the file could not be read.</summary>
        public Schema Schema { get; internal set; }

        /// <summary>Rows (graphs: nodes). Exact: the whole file is read.</summary>
        public long? Rows { get; internal set; }

        /// <summary>The first rows (graphs: nodes), values typed as <see cref="Schema"/> says; a value that does not convert is <c>null</c>.</summary>
        public IReadOnlyList<object[]> Sample { get; internal set; } = Array.Empty<object[]>();

        /// <summary>
        /// What is wrong or worth knowing, one line each: the file could not be read, a value does not convert to its
        /// field's type, a key value is missing or repeated, a field has no values, rows have more cells than the
        /// header, graph node ids repeat or edges point at missing nodes, the file is empty.
        /// </summary>
        public IReadOnlyList<string> Issues { get; internal set; } = Array.Empty<string>();

        /// <summary>Values that did not convert to their field's type (they read as null), per field.</summary>
        public IReadOnlyDictionary<string, int> FailedValues { get; internal set; } = new Dictionary<string, int>();

        /// <summary>True for graph files (GraphML): <see cref="EdgeSchema"/>, <see cref="Edges"/> and <see cref="EdgeSample"/> are set.</summary>
        public bool IsGraph => EdgeSchema != null;
        public Schema EdgeSchema { get; internal set; }
        public long? Edges { get; internal set; }
        public IReadOnlyList<object[]> EdgeSample { get; internal set; } = Array.Empty<object[]>();

        /// <summary>Bytes read from the stream.</summary>
        public long Bytes { get; internal set; }

        /// <summary>True when the file was read (it may still have <see cref="Issues"/>).</summary>
        public bool Readable => Schema != null;
    }

    /// <summary>
    /// Looks into a data file without creating a context (DX K5): its format, schema, row count, the first rows and
    /// a list of issues. Works on any stream, so it serves editor importers, CI checks and runtime previews of a
    /// file the user picked. Uses the same format providers as <see cref="FileConnector"/>, and types values exactly
    /// as <see cref="DataFiles.Load"/> does. A file's content never makes it throw: problems are <see cref="ProbeResult.Issues"/>.
    /// <code>
    /// using var s = File.OpenRead("cities.csv");
    /// var probe = DataFileProbe.Probe(s, "cities.csv", key: new[] { "id" });
    /// foreach (var issue in probe.Issues) Console.WriteLine(issue);
    /// </code>
    /// </summary>
    public static class DataFileProbe
    {
        /// <param name="input">The file's bytes (read to the end; not closed). A seekable stream is read in place.</param>
        /// <param name="fileName">Name or path; its extension chooses the format unless <paramref name="format"/> is given.</param>
        /// <param name="options">
        /// Encoding, delimiter, header, sheet. With <see cref="FormatOptions.Schema"/> the values are typed to that
        /// schema; without it, types are inferred from all rows (not only <see cref="FormatOptions.InferRows"/>), so a
        /// probe never fails on a late odd value. Values that do not convert are reported and read as null.
        /// </param>
        /// <param name="formats">The formats to choose from; default the built-ins (<see cref="FormatRegistry()"/>).</param>
        /// <param name="sampleRows">Rows in <see cref="ProbeResult.Sample"/>.</param>
        /// <param name="key">Fields that should identify a row: missing and repeated values are reported.</param>
        /// <param name="format">Format name, when the extension does not say it.</param>
        /// <param name="types">Type overrides by field name, applied to the inferred schema (ignored with <see cref="FormatOptions.Schema"/>).</param>
        public static ProbeResult Probe(Stream input, string fileName, FormatOptions options = null, FormatRegistry formats = null, int sampleRows = 50,
            IReadOnlyList<string> key = null, string format = null, IReadOnlyDictionary<string, DataType> types = null)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            formats ??= new FormatRegistry();
            var issues = new List<string>();
            var result = new ProbeResult();
            IDataFormatProvider provider;
            try { provider = format != null ? formats[format] : formats.TryForPath(fileName); }
            catch (ResourceNotFoundException) { provider = null; }
            if (provider == null)
            {
                issues.Add(format != null ? $"No format named '{format}'." : $"No format reads '{Path.GetExtension(fileName ?? "")}' files; name one or register an IDataFormatProvider.");
                result.Issues = issues;
                return result;
            }
            result.Format = provider.Name;
            Stream s = input;
            if (!s.CanSeek)
            {
                var copy = new MemoryStream();
                s.CopyTo(copy);
                copy.Position = 0;
                s = copy;
            }
            result.Bytes = s.Length - s.Position;
            if (result.Bytes == 0) { issues.Add("The file is empty."); result.Issues = issues; return result; }

            DataFiles.TypedRead read;
            try { read = DataFiles.ReadTyped(provider, s, options, types, inferAll: true, collect: true); }
            catch (Exception ex) when (IsReadError(ex))
            {
                issues.Add(ex is OutOfMemoryException ? $"Not readable as {provider.Name}: the file is too large or corrupt (out of memory)." : $"Not readable as {provider.Name}: {ex.Message}");
                result.Issues = issues;
                return result;
            }
            issues.AddRange(read.Problems);
            result.FailedValues = read.Failed;
            var schema = read.Schema;
            var rows = read.Rows;
            result.Schema = schema;
            result.Rows = rows.Count;
            result.Sample = rows.Take(Math.Max(0, sampleRows)).ToList();
            if (read.Graph != null)
            {
                result.EdgeSchema = read.Graph.EdgeSchema;
                result.Edges = read.Graph.Edges.Count;
                result.EdgeSample = read.Graph.Edges.Take(Math.Max(0, sampleRows)).ToList();
            }
            if (rows.Count == 0) issues.Add(read.Graph != null ? "The graph has no nodes." : "The file has no rows.");
            if (rows.Count > 0 && read.Graph == null)
                for (int i = 0; i < schema.Fields.Count; i++)
                    if (rows.All(r => i >= r.Length || r[i] == null) && !read.Failed.ContainsKey(schema.Fields[i].Name)) issues.Add($"Field '{schema.Fields[i].Name}' has no values.");
            if (key != null && key.Count > 0 && read.Graph == null) issues.AddRange(CheckKey(schema, rows, key));
            result.Issues = issues;
            return result;
        }

        /// <summary>The problems a key would have on these rows: unknown fields, missing values, repeated values.</summary>
        internal static IEnumerable<string> CheckKey(Schema schema, IReadOnlyList<object[]> rows, IReadOnlyList<string> key)
        {
            var idx = key.Select(k => schema.IndexOf(k)).ToArray();
            for (int i = 0; i < key.Count; i++)
                if (idx[i] < 0) { yield return $"Key field '{key[i]}' is not in the file."; yield break; }
            int missing = 0, repeated = 0;
            string firstRepeat = null;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in rows)
            {
                var parts = idx.Select(i => i < r.Length ? r[i] : null).ToArray();
                if (parts.Any(p => p == null)) { missing++; continue; }
                var text = DataFiles.KeyText(parts);
                if (!keys.Add(text)) { repeated++; firstRepeat ??= string.Join(", ", parts.Select(DataValues.ToCanonicalString)); }
            }
            var name = string.Join(", ", key);
            if (missing > 0) yield return $"{Rows(missing)}: key '{name}' has no value.";
            if (repeated > 0) yield return $"{Rows(repeated)}: key '{name}' repeats an earlier row (first: {firstRepeat}).";
        }

        internal static string Rows(int n) => n == 1 ? "1 row" : n.ToString(CultureInfo.InvariantCulture) + " rows";

        /// <summary>Errors that come from a file's content (or its size), never from a bug in the caller.</summary>
        internal static bool IsReadError(Exception ex)
            => ex is FormatException || ex is InvalidDataException || ex is NotSupportedException || ex is CapabilityNotSupportedException
               || ex is ResourceNotFoundException || ex is System.Xml.XmlException || ex is IOException || ex is DataTypeMismatchException
               || ex is ArgumentException || ex is InvalidOperationException || ex is IndexOutOfRangeException || ex is OverflowException
               || ex is OutOfMemoryException || ex is InvalidCastException || ex is KeyNotFoundException || ex is NullReferenceException;
    }

    /// <summary>
    /// Reads and loads data files with the format providers (DX K5, K6): typed to a given schema when there is one,
    /// into a table (or a graph, for GraphML) of a context. Text formats (CSV, TSV, Excel, JSON) are typed straight
    /// from the file's text, so a type override (to <c>string</c>, say) keeps the original text.
    /// </summary>
    public static class DataFiles
    {
        /// <summary>
        /// Reads a file. With <see cref="FormatOptions.Schema"/> the rows are typed to that schema whatever the format
        /// (Parquet and Arrow included), failing on the first value that does not convert.
        /// </summary>
        public static FormatResult Read(Stream input, string fileName, FormatOptions options = null, FormatRegistry formats = null, string format = null)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            formats ??= new FormatRegistry();
            var provider = format != null ? formats[format] : formats.ForPath(fileName);
            var r = ReadTyped(provider, input, options, null, inferAll: options?.Schema != null, collect: false);
            if (r.Graph != null) return r.Graph;
            return new FormatResult { Schema = r.Schema, Rows = r.Rows };
        }

        /// <summary>
        /// Reads a file into a new table (or graph) of <paramref name="context"/>, with the context's formats.
        /// <paramref name="key"/> makes those fields the table's primary key. Values that do not convert to their
        /// field's type load as null, rows without a key value or with a repeated key are left out, and each such
        /// problem is in <paramref name="problems"/> (the same rules as <see cref="DataFileProbe"/>).
        /// </summary>
        public static Dataset Load(DataContext context, string dataset, Stream input, string fileName, out IReadOnlyList<string> problems,
            FormatOptions options = null, IReadOnlyList<string> key = null, ImportConflict ifExists = ImportConflict.Fail, string format = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (string.IsNullOrEmpty(dataset)) throw new ArgumentException("A dataset needs a name.", nameof(dataset));
            if (input == null) throw new ArgumentNullException(nameof(input));
            var provider = format != null ? context.Formats[format] : context.Formats.ForPath(fileName);
            var r = ReadTyped(provider, input, options, null, inferAll: false, collect: true);
            var report = new List<string>(r.Problems);
            problems = report;
            var description = $"From file '{Path.GetFileName(fileName ?? "")}'";
            if (context.Datasets.TryGet(dataset, out var existing))
            {
                switch (ifExists)
                {
                    case ImportConflict.Fail: throw new InvalidOperationException($"Dataset '{dataset}' already exists; choose Replace, Append or Upsert (loads never overwrite silently).");
                    case ImportConflict.Replace:
                        if (existing is DataTable rt && r.Graph == null && SameFields(rt.Schema, r.Schema)) { rt.Replace(Records(rt.Schema, r.Schema, Keyed(rt.Schema, r.Schema, r.Rows, rt.Schema.PrimaryKey, report))); return rt; }
                        context.Datasets.Drop(dataset);
                        break;
                    case ImportConflict.Append: case ImportConflict.Upsert:
                        if (!(existing is DataTable t) || r.Graph != null) throw new InvalidOperationException($"'{dataset}' is not a table; only tables take Append or Upsert.");
                        var rows = Keyed(t.Schema, r.Schema, r.Rows, t.Schema.PrimaryKey, report);
                        if (ifExists == ImportConflict.Append) t.InsertMany(Records(t.Schema, r.Schema, rows)); else t.UpsertMany(Records(t.Schema, r.Schema, rows));
                        return t;
                }
            }
            if (r.Graph != null) return LoadGraph(context, dataset, r.Graph, description);
            var b = Schema.Builder();
            foreach (var f in r.Schema.Fields)
                b.Add(key != null && key.Contains(f.Name) ? f.AsNullable(false) : f);
            if (key != null && key.Count > 0)
            {
                foreach (var k in key) if (!r.Schema.Contains(k)) throw new ArgumentException($"Key field '{k}' is not in '{fileName}'.", nameof(key));
                b.PrimaryKey(key.ToArray());
            }
            var table = context.Datasets.CreateTable(dataset, b.Build(), description);
            try { table.InsertMany(Records(table.Schema, r.Schema, Keyed(table.Schema, r.Schema, r.Rows, key, report))); }
            catch { context.Datasets.Drop(dataset); throw; }
            return table;
        }

        /// <summary>As <see cref="Load(DataContext, string, Stream, string, out IReadOnlyList{string}, FormatOptions, IReadOnlyList{string}, ImportConflict, string)"/>, without the problems.</summary>
        public static Dataset Load(DataContext context, string dataset, Stream input, string fileName, FormatOptions options = null,
            IReadOnlyList<string> key = null, ImportConflict ifExists = ImportConflict.Fail, string format = null)
            => Load(context, dataset, input, fileName, out _, options, key, ifExists, format);

        /// <summary>Rows that can be keyed: without a missing or repeated key value (each left-out row is reported).</summary>
        private static IReadOnlyList<object[]> Keyed(Schema target, Schema source, IReadOnlyList<object[]> rows, IReadOnlyList<string> key, List<string> report)
        {
            if (key == null || key.Count == 0) return rows;
            var idx = key.Select(source.IndexOf).ToArray();
            if (idx.Any(i => i < 0)) return rows;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<object[]>(rows.Count);
            int missing = 0, repeated = 0;
            foreach (var r in rows)
            {
                var parts = idx.Select(i => i < r.Length ? r[i] : null).ToArray();
                if (parts.Any(p => p == null)) { missing++; continue; }
                if (!seen.Add(KeyText(parts))) { repeated++; continue; }
                kept.Add(r);
            }
            var name = string.Join(", ", key);
            if (missing > 0) report.Add($"{DataFileProbe.Rows(missing)} left out: key '{name}' has no value.");
            if (repeated > 0) report.Add($"{DataFileProbe.Rows(repeated)} left out: key '{name}' repeats an earlier row.");
            return kept;
        }

        /// <summary>Graph files become graphs: nodes (first field the id) and edges (source, target, properties).</summary>
        internal static DataGraph LoadGraph(DataContext ctx, string name, FormatResult r, string description)
        {
            var eb = Schema.Builder();
            foreach (var f in r.EdgeSchema.Fields.Skip(2)) eb.Add(f);
            var g = ctx.Datasets.CreateGraph(name, r.Schema, eb.Build(), description);
            var nodeFields = r.Schema.Fields.Skip(1).ToList();
            g.AddNodes(r.Rows.Select(n => ((object)n[0], (IDictionary<string, object>)nodeFields.Select((f, i) => (f.Name, n[i + 1])).Where(x => x.Item2 != null).ToDictionary(x => x.Name, x => x.Item2))));
            var edgeFields = r.EdgeSchema.Fields.Skip(2).ToList();
            g.AddEdges(r.Edges.Select(e => ((object)e[0], (object)e[1], (string)null, (IDictionary<string, object>)edgeFields.Select((f, i) => (f.Name, e[i + 2])).Where(x => x.Item2 != null).ToDictionary(x => x.Name, x => x.Item2))));
            return g;
        }

        /// <summary>Writes rows with a format; formats that cannot write are refused with <see cref="CapabilityNotSupportedException"/>.</summary>
        public static void Write(Stream output, IDataFormatProvider format, Schema schema, IEnumerable<object[]> rows, FormatOptions options = null)
        {
            if (format == null) throw new ArgumentNullException(nameof(format));
            if (!format.CanWrite) throw new CapabilityNotSupportedException("format-write:" + format.Name, $"{format.Name} files cannot be written; export to another format.");
            format.Write(output, schema, rows, options ?? new FormatOptions());
        }

        private static bool SameFields(Schema a, Schema b) => a.Fields.Count == b.Fields.Count && a.Fields.Zip(b.Fields, (x, y) => x.Name == y.Name && x.Type.Equals(y.Type)).All(x => x);

        private static IEnumerable<IDictionary<string, object>> Records(Schema target, Schema source, IEnumerable<object[]> rows)
        {
            var idx = target.Fields.Select(f => source.IndexOf(f.Name)).ToArray();
            foreach (var r in rows)
            {
                var d = new Dictionary<string, object>(StringComparer.Ordinal);
                for (int i = 0; i < idx.Length; i++) if (idx[i] >= 0 && idx[i] < r.Length && r[idx[i]] != null) d[target.Fields[i].Name] = r[idx[i]];
                yield return d;
            }
        }

        internal static string KeyText(IEnumerable<object> parts) => string.Join("\u001f", parts.Select(DataValues.ToCanonicalString));

        internal static FormatOptions Copy(FormatOptions o) => new FormatOptions
        {
            Encoding = o.Encoding, Delimiter = o.Delimiter, HasHeader = o.HasHeader, Schema = o.Schema, InferRows = o.InferRows, Sheet = o.Sheet, NullValues = o.NullValues
        };

        // ── Typed reading ─────────────────────────────────────────

        internal sealed class TypedRead
        {
            public Schema Schema;
            public List<object[]> Rows = new List<object[]>();
            public List<string> Problems = new List<string>();
            public Dictionary<string, int> Failed = new Dictionary<string, int>(StringComparer.Ordinal);

            /// <summary>Graph files: the nodes and edges as read (Schema/Rows are the nodes).</summary>
            public FormatResult Graph;

            /// <summary>Text formats: the cells as text (write-back keeps untouched cells from it).</summary>
            public TextGrid Grid;
        }

        /// <summary>
        /// Reads typed to <see cref="FormatOptions.Schema"/> (or the inferred schema with <paramref name="types"/> applied).
        /// Text formats are typed from their text; others are converted from what the format read. Collecting, a value
        /// that does not convert is null and counted; otherwise the first one throws.
        /// </summary>
        internal static TypedRead ReadTyped(IDataFormatProvider provider, Stream input, FormatOptions options, IReadOnlyDictionary<string, DataType> types, bool inferAll, bool collect)
        {
            var o = Copy(options ?? new FormatOptions());
            var target = o.Schema;
            o.Schema = null;
            if (inferAll) o.InferRows = int.MaxValue;
            var r = new TypedRead();
            if (provider is ITextGridFormat text)
            {
                var g = text.ReadGrid(input, o);
                r.Grid = g;
                r.Schema = target ?? Apply(g.Inferred(o), types, r.Problems);
                var conv = g.Json ? WithoutNullSpellings(o) : o;
                var at = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < g.Names.Count; i++) if (!at.ContainsKey(g.Names[i])) at[g.Names[i]] = i;
                var idx = r.Schema.Fields.Select(f => at.TryGetValue(f.Name, out var i) ? i : -1).ToArray();
                for (int i = 0; i < idx.Length; i++) if (idx[i] < 0) r.Problems.Add($"Field '{r.Schema.Fields[i].Name}' is not in the file; it will be empty.");
                var first = new string[idx.Length];
                var failures = new int[idx.Length];
                for (int n = 0; n < g.Rows.Count; n++)
                {
                    var cells = g.Rows[n];
                    var values = new object[idx.Length];
                    for (int i = 0; i < idx.Length; i++)
                    {
                        var cell = idx[i] >= 0 && idx[i] < cells.Length ? cells[idx[i]] : null;
                        if (cell == null) continue;
                        var type = r.Schema.Fields[i].Type;
                        if (TryText(cell, type, conv, out var v)) { values[i] = v; continue; }
                        if (!collect) throw new FormatException($"Row {n + g.FirstLine}, field '{r.Schema.Fields[i].Name}': '{cell}' is not {type}.");
                        if (failures[i]++ == 0) first[i] = $"row {n + g.FirstLine}: '{cell}'";
                    }
                    r.Rows.Add(values);
                }
                Report(r, failures, first);
                if (g.LongRows > 0) r.Problems.Add($"{DataFileProbe.Rows(g.LongRows)} {(g.LongRows == 1 ? "has" : "have")} more cells than the header (first at row {g.FirstLongRow}); the extra cells are not read.");
                return r;
            }

            var raw = provider.Read(input, o);
            if (raw.IsGraph)
            {
                r.Graph = raw;
                r.Schema = raw.Schema;
                r.Rows = raw.Rows;
                CheckGraph(raw, r.Problems);
                return r;
            }
            r.Schema = target ?? Apply(raw.Schema, types, r.Problems);
            var src = raw.Schema;
            var map = r.Schema.Fields.Select(f => src.IndexOf(f.Name)).ToArray();
            for (int i = 0; i < map.Length; i++) if (map[i] < 0) r.Problems.Add($"Field '{r.Schema.Fields[i].Name}' is not in the file; it will be empty.");
            var firstAt = new string[map.Length];
            var fails = new int[map.Length];
            var rows = raw.Rows;
            for (int n = 0; n < rows.Count; n++)
            {
                var row = rows[n];
                var values = new object[map.Length];
                for (int i = 0; i < map.Length; i++)
                {
                    var v = map[i] >= 0 && map[i] < row.Length ? row[map[i]] : null;
                    if (v == null) continue;
                    var type = r.Schema.Fields[i].Type;
                    if (src.Fields[map[i]].Type.Equals(type)) { values[i] = v; continue; }
                    if (DataValues.TryCast(v, type, out var c, out _)) { values[i] = c; continue; }
                    var t = DataValues.ToCanonicalString(v);
                    if (!collect) throw new FormatException($"Row {n + 1}, field '{r.Schema.Fields[i].Name}': '{t}' is not {type}.");
                    if (fails[i]++ == 0) firstAt[i] = $"row {n + 1}: '{t}'";
                }
                r.Rows.Add(values);
            }
            Report(r, fails, firstAt);
            return r;
        }

        private static void Report(TypedRead r, int[] failures, string[] first)
        {
            for (int i = 0; i < failures.Length; i++)
                if (failures[i] > 0)
                {
                    var f = r.Schema.Fields[i];
                    r.Failed[f.Name] = failures[i];
                    r.Problems.Add($"{DataFileProbe.Rows(failures[i])}: '{f.Name}' is not {f.Type} (first at {first[i]}); read as null.");
                }
        }

        private static bool TryText(string text, DataType type, FormatOptions o, out object value)
        {
            try { value = Infer.Value(text, type, o); return true; }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is DataTypeMismatchException || ex is ArgumentException) { }
            return DataValues.TryCast(text, type, out value, out _);
        }

        private static FormatOptions WithoutNullSpellings(FormatOptions o)
        {
            var c = Copy(o);
            c.NullValues = Array.Empty<string>();
            return c;
        }

        private static Schema Apply(Schema inferred, IReadOnlyDictionary<string, DataType> types, List<string> problems)
        {
            if (types == null || types.Count == 0) return inferred;
            var b = Schema.Builder();
            foreach (var f in inferred.Fields) b.Add(types.TryGetValue(f.Name, out var t) && t != null ? f.WithType(t) : f);
            foreach (var k in types.Keys.Where(k => !inferred.Contains(k))) problems.Add($"Type override for '{k}': no such field.");
            return b.Build();
        }

        private static void CheckGraph(FormatResult g, List<string> problems)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            int dup = 0;
            string firstDup = null;
            foreach (var n in g.Rows)
            {
                var id = DataValues.ToCanonicalString(n[0]);
                if (!ids.Add(id)) { dup++; firstDup ??= id; }
            }
            if (dup > 0) problems.Add($"{(dup == 1 ? "1 node id repeats" : dup + " node ids repeat")} (first: '{firstDup}').");
            int dangling = 0;
            string firstDangling = null;
            foreach (var e in g.Edges)
            {
                string s = DataValues.ToCanonicalString(e[0]), t = DataValues.ToCanonicalString(e[1]);
                if (!ids.Contains(s) || !ids.Contains(t)) { dangling++; firstDangling ??= $"{s} → {t}"; }
            }
            if (dangling > 0) problems.Add($"{(dangling == 1 ? "1 edge points" : dangling + " edges point")} at a node that is not in the file (first: {firstDangling}).");
        }
    }
}
