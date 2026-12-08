using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>Write-back was refused because it could not be done without changing content that was not edited.</summary>
    public sealed class WriteBackRefusedException : InvalidOperationException
    {
        public WriteBackRefusedException(string message) : base(message) { }
    }

    /// <summary>
    /// Writes edited rows back into a data file's bytes, losslessly or not at all (DX §5 E12, story D2). Only what
    /// was edited changes:
    /// <list type="bullet">
    /// <item>CSV/TSV: untouched rows and cells keep their exact text, quoting and line endings; edited cells and new
    /// rows are written in the column's existing style where one can be seen (date-only, <c>T</c> or space, <c>Z</c>
    /// or an offset, TRUE/true, quoted).</item>
    /// <item>JSON Lines: untouched lines are kept as they are; edited lines keep their member order. Nested values are refused.</item>
    /// <item>JSON, Parquet, Arrow (whole-file formats): only when DataCore's writer reproduces the unedited file byte
    /// for byte (a file DataCore wrote); otherwise refused, as rewriting would change compression, encodings,
    /// formatting or the container. JSON with nested values or a wrapper object is refused.</item>
    /// </list>
    /// Text is written in the file's encoding (its byte-order mark kept); a value the encoding cannot hold is refused.
    /// Every result is read back and compared with the intended rows before it is returned.
    /// </summary>
    public static class DataFileWriteBack
    {
        /// <param name="original">The file as it is now.</param>
        /// <param name="schema">The rows' fields (the table's schema): the same fields, in the same order, as the file's.</param>
        /// <param name="rows">All rows as they should be, values in <paramref name="schema"/> order.</param>
        /// <param name="key">Fields that match rows to the file's rows; without a key rows match by position (rows can then only be added).</param>
        /// <param name="options">The options the file is read with (encoding, delimiter, header; <see cref="FormatOptions.Schema"/> its types).</param>
        /// <returns>The new file content; <paramref name="original"/> itself when nothing changed.</returns>
        /// <exception cref="WriteBackRefusedException">The change cannot be written without altering content that was not edited.</exception>
        /// <exception cref="CapabilityNotSupportedException">The format cannot be written at all.</exception>
        public static byte[] Write(byte[] original, string fileName, Schema schema, IReadOnlyList<object[]> rows, IReadOnlyList<string> key,
            FormatOptions options = null, FormatRegistry formats = null, string format = null)
        {
            if (original == null) throw new ArgumentNullException(nameof(original));
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            if (rows == null) throw new ArgumentNullException(nameof(rows));
            formats ??= new FormatRegistry();
            var provider = format != null ? formats[format] : formats.ForPath(fileName);
            if (!provider.CanWrite) throw new CapabilityNotSupportedException("format-write:" + provider.Name, $"{provider.Name} files cannot be written back; export the table to another format instead.");
            var o = DataFiles.Copy(options ?? new FormatOptions());
            o.Schema ??= schema;
            key ??= Array.Empty<string>();

            DataFiles.TypedRead old;
            try { old = DataFiles.ReadTyped(provider, new MemoryStream(original, false), o, null, inferAll: false, collect: true); }
            catch (Exception ex) when (DataFileProbe.IsReadError(ex)) { throw new WriteBackRefusedException($"The file can no longer be read as {provider.Name} ({ex.Message}); nothing was written."); }
            if (old.Graph != null) throw new WriteBackRefusedException("Graph files are not written back.");
            if (!old.Schema.Fields.Select(f => f.Name).SequenceEqual(schema.Fields.Select(f => f.Name)) || !old.Schema.Fields.Zip(schema.Fields, (a, b) => a.Type.Equals(b.Type)).All(x => x))
                throw new WriteBackRefusedException("The table's fields or types differ from the file's; write-back only changes values. Export the table instead.");

            var plan = Match(old.Rows, schema, rows, key);
            if (!plan.Changed) return original;

            byte[] result;
            List<object[]> expected;
            switch (provider)
            {
                case CsvFormat _: result = Delimited(original, old, plan, schema, o, provider, out expected); break;
                case JsonLinesFormat _: result = Lines(original, old, plan, schema, o, out expected); break;
                default: result = Whole(original, old, plan, schema, o, provider, out expected); break;
            }
            Verify(provider, result, o, expected);
            return result;
        }

        // ── Matching table rows to file rows ──────────────────────

        private sealed class Plan
        {
            /// <summary>Per file row: the table row it becomes, or null when it was deleted; <see cref="Keep"/> rows are never touched.</summary>
            public object[][] Target;
            public bool[] Keep, Same;
            public List<object[]> Added = new List<object[]>();
            public bool Changed;
        }

        private static Plan Match(List<object[]> fileRows, Schema schema, IReadOnlyList<object[]> rows, IReadOnlyList<string> key)
        {
            var p = new Plan { Target = new object[fileRows.Count][], Keep = new bool[fileRows.Count], Same = new bool[fileRows.Count] };
            if (key.Count == 0)
            {
                if (rows.Count < fileRows.Count) throw new WriteBackRefusedException("Rows were removed from a table without a key, so they cannot be matched to the file's rows. Set a key in the import settings.");
                for (int i = 0; i < fileRows.Count; i++) { p.Target[i] = rows[i]; p.Same[i] = SameRow(fileRows[i], rows[i]); }
                for (int i = fileRows.Count; i < rows.Count; i++) p.Added.Add(rows[i]);
            }
            else
            {
                var idx = key.Select(k => schema.IndexOf(k)).ToArray();
                if (idx.Any(i => i < 0)) throw new WriteBackRefusedException($"Key '{string.Join(", ", key)}' is not in the table.");
                var byKey = new Dictionary<string, object[]>(StringComparer.Ordinal);
                foreach (var r in rows) byKey[DataFiles.KeyText(idx.Select(i => r[i]))] = r;
                var used = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < fileRows.Count; i++)
                {
                    var parts = idx.Select(c => fileRows[i][c]).ToArray();
                    var k = DataFiles.KeyText(parts);
                    // Rows the table never had (no key value, or a repeated key) stay exactly as they are.
                    if (parts.Any(x => x == null) || !used.Add(k)) { p.Keep[i] = true; continue; }
                    if (byKey.TryGetValue(k, out var t)) { p.Target[i] = t; p.Same[i] = SameRow(fileRows[i], t); }
                }
                foreach (var r in rows) if (!used.Contains(DataFiles.KeyText(idx.Select(i => r[i])))) p.Added.Add(r);
            }
            p.Changed = p.Added.Count > 0 || Enumerable.Range(0, fileRows.Count).Any(i => !p.Keep[i] && !p.Same[i]);
            return p;
        }

        private static bool SameRow(object[] a, object[] b) => a.Length == b.Length && a.Zip(b, DataValues.Equals).All(x => x);

        private static List<object[]> Expected(List<object[]> fileRows, Plan p)
        {
            var list = new List<object[]>();
            for (int i = 0; i < fileRows.Count; i++)
            {
                if (p.Keep[i]) list.Add(fileRows[i]);
                else if (p.Target[i] != null) list.Add(p.Same[i] ? fileRows[i] : p.Target[i]);
            }
            list.AddRange(p.Added);
            return list;
        }

        private static void Verify(IDataFormatProvider provider, byte[] bytes, FormatOptions o, List<object[]> expected)
        {
            DataFiles.TypedRead back;
            try { back = DataFiles.ReadTyped(provider, new MemoryStream(bytes, false), o, null, inferAll: false, collect: true); }
            catch (Exception ex) when (DataFileProbe.IsReadError(ex)) { throw new WriteBackRefusedException($"The written file would not read back ({ex.Message}); nothing was written."); }
            if (back.Rows.Count != expected.Count) throw new WriteBackRefusedException($"The written file would read back {back.Rows.Count} rows, not {expected.Count}; nothing was written.");
            for (int i = 0; i < expected.Count; i++)
                if (!SameRow(back.Rows[i], expected[i]))
                {
                    int c = Enumerable.Range(0, expected[i].Length).First(j => j >= back.Rows[i].Length || !DataValues.Equals(back.Rows[i][j], expected[i][j]));
                    throw new WriteBackRefusedException($"Row {i + 1}, field '{o.Schema.Fields[c].Name}': '{DataValues.ToCanonicalString(expected[i][c])}' cannot be written "
                        + $"so that it reads back the same in this {provider.Name} file (it would read '{DataValues.ToCanonicalString(c < back.Rows[i].Length ? back.Rows[i][c] : null)}'); nothing was written.");
                }
        }

        // ── Text and encodings ────────────────────────────────────

        private static (Encoding Encoding, byte[] Bom, string Text) Decode(byte[] bytes, FormatOptions o)
        {
            Encoding enc;
            int bom = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { enc = new UTF8Encoding(false, true); bom = 3; }
            else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { enc = new UnicodeEncoding(false, false, true); bom = 2; }
            else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { enc = new UnicodeEncoding(true, false, true); bom = 2; }
            else
            {
                var name = o.Encoding;
                enc = string.IsNullOrEmpty(name) || name.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || name.Equals("utf8", StringComparison.OrdinalIgnoreCase)
                    ? new UTF8Encoding(false, true)
                    : Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            }
            try { return (enc, bytes.Take(bom).ToArray(), enc.GetString(bytes, bom, bytes.Length - bom)); }
            catch (DecoderFallbackException) { throw new WriteBackRefusedException($"The file has bytes that are not valid {enc.WebName}; rewriting it would change them. Check the import encoding."); }
        }

        private static byte[] Encode((Encoding Encoding, byte[] Bom, string Text) file, string text)
        {
            try { return file.Bom.Concat(file.Encoding.GetBytes(text)).ToArray(); }
            catch (EncoderFallbackException ex) { throw new WriteBackRefusedException($"'{ex.CharUnknown}' cannot be written in the file's encoding ({file.Encoding.WebName}); nothing was written."); }
        }

        // ── CSV / TSV ─────────────────────────────────────────────

        private struct Record { public int Start, End, TermEnd; public List<(int S, int E)> Cells; }

        /// <summary>The records of delimited text with their positions, exactly as <see cref="CsvFormat"/> splits them.</summary>
        private static List<Record> Scan(string text, char d)
        {
            var records = new List<Record>();
            var cells = new List<(int, int)>();
            int cellStart = 0;
            bool quoted = false, any = false;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (quoted)
                {
                    if (ch == '"') { if (i + 1 < text.Length && text[i + 1] == '"') i++; else quoted = false; }
                    continue;
                }
                if (ch == '"') { quoted = true; any = true; }
                else if (ch == d) { cells.Add((cellStart, i)); cellStart = i + 1; any = true; }
                else if (ch == '\n' || ch == '\r')
                {
                    int end = i;
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    if (any)
                    {
                        cells.Add((cellStart, end));
                        records.Add(new Record { Start = cells[0].Item1, End = end, TermEnd = i + 1, Cells = cells });
                        cells = new List<(int, int)>();
                    }
                    else cells.Clear();
                    cellStart = i + 1;
                    any = false;
                }
                else any = true;
            }
            if (quoted) throw new WriteBackRefusedException("The file has an unterminated quoted field.");
            if (any) { cells.Add((cellStart, text.Length)); records.Add(new Record { Start = cells[0].Item1, End = text.Length, TermEnd = text.Length, Cells = cells }); }
            return records;
        }

        private static byte[] Delimited(byte[] original, DataFiles.TypedRead old, Plan plan, Schema schema, FormatOptions o, IDataFormatProvider provider, out List<object[]> expected)
        {
            var file = Decode(original, o);
            var text = file.Text;
            char d = o.Delimiter ?? (provider.Name == "tsv" ? '\t' : ',');
            var records = Scan(text, d);
            int first = o.HasHeader ? 1 : 0;
            if (records.Count - first != old.Rows.Count) throw new WriteBackRefusedException("The file's rows could not be matched to what was read; nothing was written.");
            var names = old.Grid.Names;
            var col = schema.Fields.Select(f => names.IndexOf(f.Name)).ToArray();
            var styles = new Dictionary<int, (string Sample, bool Quoted)>();
            (string Sample, bool Quoted) Style(int c)
            {
                if (styles.TryGetValue(c, out var st)) return st;
                string sample = null; int quotedCells = 0, cellsSeen = 0;
                for (int r = first; r < records.Count && cellsSeen < 200; r++)
                {
                    if (c >= records[r].Cells.Count) continue;
                    var (s, e) = records[r].Cells[c];
                    if (e <= s) continue;
                    cellsSeen++;
                    if (text[s] == '"') quotedCells++;
                    else sample ??= text.Substring(s, e - s);
                }
                return styles[c] = (sample, cellsSeen > 0 && quotedCells == cellsSeen);
            }
            string Cell(object v, int field)
            {
                var c = col[field];
                var st = c >= 0 ? Style(c) : (null, false);
                var s = Format(v, schema.Fields[field].Type, st.Sample);
                bool quote = st.Quoted && s.Length > 0 || s.IndexOf(d) >= 0 || s.IndexOf('"') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0;
                return quote ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
            }

            var sb = new StringBuilder(text.Length + 64);
            int pos = 0;
            for (int r = 0; r < records.Count; r++)
            {
                var rec = records[r];
                sb.Append(text, pos, rec.Start - pos);                       // blank lines before the row stay
                pos = rec.TermEnd;
                if (r < first) { sb.Append(text, rec.Start, rec.TermEnd - rec.Start); continue; }   // the header, as it is
                int i = r - first;
                if (!plan.Keep[i] && plan.Target[i] == null) continue;      // deleted: the row and its line ending go
                if (plan.Keep[i] || plan.Same[i]) { sb.Append(text, rec.Start, rec.TermEnd - rec.Start); continue; }
                var target = plan.Target[i];
                var cells = rec.Cells.Select(x => text.Substring(x.S, x.E - x.S)).ToList();
                for (int f = 0; f < schema.Fields.Count; f++)
                {
                    if (DataValues.Equals(old.Rows[i][f], target[f]) || col[f] < 0) continue;  // untouched cells keep their text
                    while (cells.Count <= col[f]) cells.Add("");
                    cells[col[f]] = Cell(target[f], f);
                }
                sb.Append(string.Join(d.ToString(), cells)).Append(text, rec.End, rec.TermEnd - rec.End);
            }
            sb.Append(text, pos, text.Length - pos);
            if (plan.Added.Count > 0)
            {
                var term = records.Count > 0 ? records.Select(x => text.Substring(x.End, x.TermEnd - x.End)).Where(t => t.Length > 0).GroupBy(t => t).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? "\n" : "\n";
                if (sb.Length > 0 && sb[sb.Length - 1] != '\n' && sb[sb.Length - 1] != '\r') sb.Append(term);
                int width = Math.Max(names.Count, col.Where(c => c >= 0).DefaultIfEmpty(-1).Max() + 1);
                foreach (var row in plan.Added)
                {
                    var cells = Enumerable.Repeat("", width).ToArray();
                    for (int f = 0; f < schema.Fields.Count; f++) if (col[f] >= 0) cells[col[f]] = Cell(row[f], f);
                    sb.Append(string.Join(d.ToString(), cells)).Append(term);
                }
            }
            expected = Expected(old.Rows, plan);
            return Encode(file, sb.ToString());
        }

        private static readonly Regex Offset = new Regex(@"[+-]\d\d:?\d\d$");

        /// <summary>A value as text in the column's style, when the column shows one.</summary>
        private static string Format(object v, DataType type, string sample)
        {
            if (v == null) return "";
            switch (v)
            {
                case bool b:
                    var t = b ? "true" : "false";
                    if (sample == null) return t;
                    if (sample.Length > 1 && sample.ToUpperInvariant() == sample) return t.ToUpperInvariant();
                    if (char.IsUpper(sample[0])) return char.ToUpperInvariant(t[0]) + t.Substring(1);
                    return t;
                case DateTimeOffset dto when sample != null && sample.Length >= 10 && sample[4] == '-':
                    var utc = dto.ToUniversalTime();
                    if (sample.Length == 10 && utc.TimeOfDay == TimeSpan.Zero) return utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    char sep = sample.Length > 10 && sample[10] == ' ' ? ' ' : 'T';
                    string frac = utc.Ticks % TimeSpan.TicksPerSecond == 0 ? "" : ".FFFFFFF";
                    if (sample.EndsWith("Z", StringComparison.OrdinalIgnoreCase))
                        return utc.ToString("yyyy-MM-dd'" + sep + "'HH:mm:ss" + frac, CultureInfo.InvariantCulture) + "Z";
                    var m = Offset.Match(sample);
                    if (m.Success && sample.Length > 16)
                    {
                        var off = m.Value.Replace(":", "");
                        var span = new TimeSpan(int.Parse(off.Substring(1, 2), CultureInfo.InvariantCulture), int.Parse(off.Substring(3, 2), CultureInfo.InvariantCulture), 0);
                        if (off[0] == '-') span = -span;
                        var local = dto.ToOffset(span);
                        return local.ToString("yyyy-MM-dd'" + sep + "'HH:mm:ss" + frac, CultureInfo.InvariantCulture) + (m.Value.Contains(":") ? local.ToString("zzz", CultureInfo.InvariantCulture) : local.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", ""));
                    }
                    return utc.ToString("yyyy-MM-dd'" + sep + "'HH:mm:ss" + frac, CultureInfo.InvariantCulture);
                default:
                    return DataValues.ToCanonicalString(v);
            }
        }

        // ── JSON Lines ────────────────────────────────────────────

        private static byte[] Lines(byte[] original, DataFiles.TypedRead old, Plan plan, Schema schema, FormatOptions o, out List<object[]> expected)
        {
            if (old.Grid.HasNested) throw new WriteBackRefusedException("The file has nested objects or arrays, which would be written back as text; write-back is refused for it.");
            var file = Decode(original, o);
            var text = file.Text;
            var sb = new StringBuilder(text.Length + 64);
            int row = 0, pos = 0, crlf = 0, lf = 0;
            while (pos < text.Length)
            {
                int nl = text.IndexOf('\n', pos);
                int end = nl < 0 ? text.Length : nl + 1;
                var line = text.Substring(pos, end - pos);
                pos = end;
                var body = line.TrimEnd('\n');
                bool cr = body.EndsWith("\r", StringComparison.Ordinal);
                if (nl >= 0) { if (cr) crlf++; else lf++; }
                if (body.Trim().Length == 0) { sb.Append(line); continue; }
                int i = row++;
                if (plan.Keep[i] || plan.Same[i]) { sb.Append(line); continue; }
                if (plan.Target[i] == null) continue;                        // deleted line
                var obj = JsonNode.Parse(body.Trim());
                for (int f = 0; f < schema.Fields.Count; f++)
                    if (!DataValues.Equals(old.Rows[i][f], plan.Target[i][f]))
                        obj.Set(schema.Fields[f].Name, plan.Target[i][f] == null ? JsonNode.Null : DataValues.ToJson(plan.Target[i][f], schema.Fields[f].Type));
                int lead = body.Length - body.TrimStart().Length;
                sb.Append(body, 0, lead).Append(obj.ToJson()).Append(cr ? "\r" : "").Append(nl >= 0 ? "\n" : "");
            }
            if (plan.Added.Count > 0)
            {
                var term = crlf > lf ? "\r\n" : "\n";
                if (sb.Length > 0 && sb[sb.Length - 1] != '\n') sb.Append(term);
                foreach (var r in plan.Added) sb.Append(Infer.RowJson(schema, r).ToJson()).Append(term);
            }
            expected = Expected(old.Rows, plan);
            return Encode(file, sb.ToString());
        }

        // ── Whole-file formats (JSON, Parquet, Arrow …) ────────────

        private static byte[] Whole(byte[] original, DataFiles.TypedRead old, Plan plan, Schema schema, FormatOptions o, IDataFormatProvider provider, out List<object[]> expected)
        {
            if (provider is JsonFormat)
            {
                if (old.Grid != null && old.Grid.HasNested) throw new WriteBackRefusedException("The file has nested objects or arrays, which would be written back as text; write-back is refused for it.");
                var start = Decode(original, o).Text.TrimStart();
                if (!start.StartsWith("[", StringComparison.Ordinal)) throw new WriteBackRefusedException("The file's rows are inside a wrapper object, which write-back would drop; write-back is refused for it.");
            }
            if (original.Length >= 6 && Encoding.ASCII.GetString(original, 0, 6) == "ARROW1")
                throw new WriteBackRefusedException("The file is in the Arrow IPC file format (Feather v2); DataCore writes only the stream format, so write-back is refused. Export a copy instead.");
            var wo = DataFiles.Copy(o);
            wo.Schema = null;
            byte[] Render(IEnumerable<object[]> rs)
            {
                using (var ms = new MemoryStream()) { provider.Write(ms, schema, rs, wo); return ms.ToArray(); }
            }
            byte[] again;
            try { again = Render(old.Rows); }
            catch (EncoderFallbackException ex) { throw new WriteBackRefusedException($"'{ex.CharUnknown}' cannot be written in the file's encoding; nothing was written."); }
            if (!again.SequenceEqual(original))
                throw new WriteBackRefusedException($"This {provider.Name} file was not written by DataCore (its compression, encodings, metadata or formatting differ), so writing it back would change parts that were not edited. "
                    + "Export the table to a new file instead, or keep the data as CSV/TSV/JSON Lines, which write back cell by cell.");
            expected = Expected(old.Rows, plan);
            try { return Render(expected); }
            catch (EncoderFallbackException ex) { throw new WriteBackRefusedException($"'{ex.CharUnknown}' cannot be written in the file's encoding; nothing was written."); }
        }
    }
}
