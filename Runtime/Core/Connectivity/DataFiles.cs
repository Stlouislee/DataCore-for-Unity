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
        /// field's type, a key value is missing or repeated, a field has no values, the file is empty.
        /// </summary>
        public IReadOnlyList<string> Issues { get; internal set; } = Array.Empty<string>();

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
    /// file the user picked. Uses the same format providers as <see cref="FileConnector"/>.
    /// <code>
    /// using var s = File.OpenRead("cities.csv");
    /// var probe = DataFileProbe.Probe(s, "cities.csv", key: new[] { "id" });
    /// foreach (var issue in probe.Issues) Console.WriteLine(issue);
    /// </code>
    /// </summary>
    public static class DataFileProbe
    {
        /// <param name="input">The file's bytes (read to the end; not closed).</param>
        /// <param name="fileName">Name or path; its extension chooses the format unless <paramref name="format"/> is given.</param>
        /// <param name="options">
        /// Encoding, delimiter, header, sheet. With <see cref="FormatOptions.Schema"/> the values are converted to that
        /// schema (for type overrides) and every value that does not convert is reported; without it, types are
        /// inferred from all rows (not only <see cref="FormatOptions.InferRows"/>), so a probe never fails on a late odd value.
        /// </param>
        /// <param name="formats">The formats to choose from; default the built-ins (<see cref="FormatRegistry()"/>).</param>
        /// <param name="sampleRows">Rows in <see cref="ProbeResult.Sample"/>.</param>
        /// <param name="key">Fields that should identify a row: missing and repeated values are reported.</param>
        /// <param name="format">Format name, when the extension does not say it.</param>
        public static ProbeResult Probe(Stream input, string fileName, FormatOptions options = null, FormatRegistry formats = null, int sampleRows = 50,
            IReadOnlyList<string> key = null, string format = null)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            formats ??= new FormatRegistry();
            var issues = new List<string>();
            var result = new ProbeResult();
            byte[] bytes;
            using (var ms = new MemoryStream()) { input.CopyTo(ms); bytes = ms.ToArray(); }
            result.Bytes = bytes.Length;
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
            if (bytes.Length == 0) { issues.Add("The file is empty."); result.Issues = issues; return result; }

            FormatResult raw;
            try { raw = DataFiles.ReadRaw(provider, bytes, options, inferAll: true); }
            catch (Exception ex) when (IsReadError(ex))
            {
                issues.Add($"Not readable as {provider.Name}: {ex.Message}");
                result.Issues = issues;
                return result;
            }

            var target = options?.Schema;
            IReadOnlyList<object[]> rows = raw.Rows;
            Schema schema = raw.Schema;
            if (target != null && !raw.IsGraph)
            {
                var (conformed, problems) = DataFiles.Conform(raw.Schema, rows, target, options ?? new FormatOptions(), collect: true);
                rows = conformed; schema = target;
                issues.AddRange(problems);
            }
            result.Schema = schema;
            result.Rows = rows.Count;
            result.Sample = rows.Take(Math.Max(0, sampleRows)).ToList();
            if (raw.IsGraph)
            {
                result.EdgeSchema = raw.EdgeSchema;
                result.Edges = raw.Edges.Count;
                result.EdgeSample = raw.Edges.Take(Math.Max(0, sampleRows)).ToList();
            }
            if (rows.Count == 0) issues.Add(raw.IsGraph ? "The graph has no nodes." : "The file has no rows.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in schema.Fields)
                if (!seen.Add(f.Name)) issues.Add($"Field '{f.Name}' appears more than once.");
            if (rows.Count > 0)
                for (int i = 0; i < schema.Fields.Count; i++)
                    if (rows.All(r => i >= r.Length || r[i] == null)) issues.Add($"Field '{schema.Fields[i].Name}' has no values.");
            if (key != null && key.Count > 0) issues.AddRange(CheckKey(schema, rows, key));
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
                var text = string.Join("\u001f", parts.Select(DataValues.ToCanonicalString));
                if (!keys.Add(text)) { repeated++; firstRepeat ??= string.Join(", ", parts.Select(DataValues.ToCanonicalString)); }
            }
            var name = string.Join(", ", key);
            if (missing > 0) yield return $"{Rows(missing)}: key '{name}' has no value.";
            if (repeated > 0) yield return $"{Rows(repeated)}: key '{name}' repeats an earlier row (first: {firstRepeat}).";
        }

        internal static string Rows(int n) => n == 1 ? "1 row" : n.ToString(CultureInfo.InvariantCulture) + " rows";

        internal static bool IsReadError(Exception ex)
            => ex is FormatException || ex is InvalidDataException || ex is NotSupportedException || ex is CapabilityNotSupportedException
               || ex is ResourceNotFoundException || ex is System.Xml.XmlException || ex is IOException || ex is DataTypeMismatchException
               || ex is ArgumentException || ex is InvalidOperationException || ex is IndexOutOfRangeException || ex is OverflowException;
    }

    /// <summary>
    /// Reads and loads data files with the format providers (DX K5, K6): typed to a given schema when there is one,
    /// into a table (or a graph, for GraphML) of a context. <see cref="FileConnector"/> reads files the same way.
    /// </summary>
    public static class DataFiles
    {
        /// <summary>
        /// Reads a file. With <see cref="FormatOptions.Schema"/> the rows are converted to that schema whatever the
        /// format (Parquet and Arrow included), failing on the first value that does not convert.
        /// </summary>
        public static FormatResult Read(Stream input, string fileName, FormatOptions options = null, FormatRegistry formats = null, string format = null)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            formats ??= new FormatRegistry();
            var provider = format != null ? formats[format] : formats.ForPath(fileName);
            byte[] bytes;
            using (var ms = new MemoryStream()) { input.CopyTo(ms); bytes = ms.ToArray(); }
            var raw = ReadRaw(provider, bytes, options, inferAll: options?.Schema != null);
            if (options?.Schema == null || raw.IsGraph) return raw;
            var (rows, _) = Conform(raw.Schema, raw.Rows, options.Schema, options, collect: false);
            return new FormatResult { Schema = options.Schema, Rows = rows.ToList() };
        }

        /// <summary>
        /// Reads a file into a new table (or graph) of <paramref name="context"/>, with the context's formats.
        /// <paramref name="key"/> makes those fields the table's primary key.
        /// </summary>
        public static Dataset Load(DataContext context, string dataset, Stream input, string fileName, FormatOptions options = null,
            IReadOnlyList<string> key = null, ImportConflict ifExists = ImportConflict.Fail, string format = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (string.IsNullOrEmpty(dataset)) throw new ArgumentException("A dataset needs a name.", nameof(dataset));
            var r = Read(input, fileName, options, context.Formats, format);
            var description = $"From file '{Path.GetFileName(fileName ?? "")}'";
            if (context.Datasets.TryGet(dataset, out var existing))
            {
                switch (ifExists)
                {
                    case ImportConflict.Fail: throw new InvalidOperationException($"Dataset '{dataset}' already exists; choose Replace, Append or Upsert (loads never overwrite silently).");
                    case ImportConflict.Replace:
                        if (existing is DataTable rt && !r.IsGraph && SameFields(rt.Schema, r.Schema)) { rt.Replace(Records(rt.Schema, r.Schema, r.Rows)); return rt; }
                        context.Datasets.Drop(dataset);
                        break;
                    case ImportConflict.Append: case ImportConflict.Upsert:
                        if (!(existing is DataTable t) || r.IsGraph) throw new InvalidOperationException($"'{dataset}' is not a table; only tables take Append or Upsert.");
                        if (ifExists == ImportConflict.Append) t.InsertMany(Records(t.Schema, r.Schema, r.Rows)); else t.UpsertMany(Records(t.Schema, r.Schema, r.Rows));
                        return t;
                }
            }
            if (r.IsGraph) return LoadGraph(context, dataset, r, description);
            var b = Schema.Builder();
            foreach (var f in r.Schema.Fields)
                b.Add(key != null && key.Contains(f.Name) ? f.AsNullable(false) : f);
            if (key != null && key.Count > 0)
            {
                foreach (var k in key) if (!r.Schema.Contains(k)) throw new ArgumentException($"Key field '{k}' is not in '{fileName}'.", nameof(key));
                b.PrimaryKey(key.ToArray());
            }
            var table = context.Datasets.CreateTable(dataset, b.Build(), description);
            try { table.InsertMany(Records(table.Schema, r.Schema, r.Rows)); }
            catch { context.Datasets.Drop(dataset); throw; }
            return table;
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

        /// <summary>Reads with the provider, without a target schema (types inferred, from every row when <paramref name="inferAll"/>).</summary>
        internal static FormatResult ReadRaw(IDataFormatProvider provider, byte[] bytes, FormatOptions options, bool inferAll)
        {
            var o = Copy(options ?? new FormatOptions());
            o.Schema = null;
            if (inferAll) o.InferRows = int.MaxValue;
            using (var s = new MemoryStream(bytes, writable: false)) return provider.Read(s, o);
        }

        internal static FormatOptions Copy(FormatOptions o) => new FormatOptions
        {
            Encoding = o.Encoding, Delimiter = o.Delimiter, HasHeader = o.HasHeader, Schema = o.Schema, InferRows = o.InferRows, Sheet = o.Sheet, NullValues = o.NullValues
        };

        /// <summary>
        /// Converts rows read as <paramref name="source"/> to <paramref name="target"/> (fields by name; a target field
        /// the file lacks is null). Collecting, it reports each field's failures and keeps going (failed values become null);
        /// otherwise it throws on the first.
        /// </summary>
        internal static (IReadOnlyList<object[]> Rows, IReadOnlyList<string> Problems) Conform(Schema source, IReadOnlyList<object[]> rows, Schema target, FormatOptions o, bool collect)
        {
            var idx = target.Fields.Select(f => source.IndexOf(f.Name)).ToArray();
            var problems = new List<string>();
            for (int i = 0; i < idx.Length; i++)
                if (idx[i] < 0) problems.Add($"Field '{target.Fields[i].Name}' is not in the file; it will be empty.");
            var failures = new int[idx.Length];
            var first = new string[idx.Length];
            var output = new List<object[]>(rows.Count);
            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                var values = new object[idx.Length];
                for (int i = 0; i < idx.Length; i++)
                {
                    var v = idx[i] >= 0 && idx[i] < row.Length ? row[idx[i]] : null;
                    if (v == null) continue;
                    var type = target.Fields[i].Type;
                    if (source.Fields[idx[i]].Type.Equals(type)) { values[i] = v; continue; }
                    if (TryConvert(v, type, o, out var converted)) { values[i] = converted; continue; }
                    var text = DataValues.ToCanonicalString(v);
                    if (!collect) throw new FormatException($"Row {r + 1}, field '{target.Fields[i].Name}': '{text}' is not {type}.");
                    if (failures[i]++ == 0) first[i] = $"row {r + 1}: '{text}'";
                }
                output.Add(values);
            }
            for (int i = 0; i < idx.Length; i++)
                if (failures[i] > 0) problems.Add($"{DataFileProbe.Rows(failures[i])}: '{target.Fields[i].Name}' is not {target.Fields[i].Type} (first at {first[i]}).");
            return (output, problems);
        }

        private static bool TryConvert(object v, DataType type, FormatOptions o, out object result)
        {
            if (v is string s)
            {
                try { result = Infer.Value(s, type, o); return true; }
                catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is DataTypeMismatchException || ex is ArgumentException) { }
            }
            return DataValues.TryCast(v, type, out result, out _);
        }
    }
}
