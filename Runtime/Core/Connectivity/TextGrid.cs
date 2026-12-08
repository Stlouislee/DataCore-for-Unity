using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>A format whose values are text before they are typed (CSV, TSV, Excel, JSON): typed reads keep the original text.</summary>
    internal interface ITextGridFormat
    {
        TextGrid ReadGrid(Stream input, FormatOptions options);
    }

    /// <summary>A file's cells as text, with the header names; values are typed later, so a type override sees the original text.</summary>
    internal sealed class TextGrid
    {
        public List<string> Names = new List<string>();
        public List<string[]> Rows = new List<string[]>();

        /// <summary>The line (1-based) of the first data row, for messages.</summary>
        public int FirstLine = 1;

        /// <summary>JSON: the text of a non-string value is its JSON; null-value spellings do not apply.</summary>
        public bool Json;

        /// <summary>JSON: some value is an object or an array.</summary>
        public bool HasNested;

        /// <summary>Delimited text: rows with more cells than the header, and the first of them.</summary>
        public int LongRows, FirstLongRow;

        private Schema _jsonSchema;

        /// <summary>The types the format itself would infer (CSV/Excel from the text; JSON from the JSON value kinds).</summary>
        public Schema Inferred(FormatOptions o) => Json ? _jsonSchema : Names.Count == 0 ? Schema.Builder().Build() : Infer.Schema(Names, Rows, o);

        public static TextGrid Of(List<string> names, List<string[]> rows, int firstLine, FormatOptions o)
        {
            var g = new TextGrid { Names = names, Rows = rows, FirstLine = firstLine };
            if (o.HasHeader)
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i].Length > names.Count) { if (g.LongRows++ == 0) g.FirstLongRow = i + firstLine; }
            return g;
        }

        public static TextGrid OfJson(IReadOnlyList<JsonNode> objects, FormatOptions o)
        {
            var g = new TextGrid { Json = true };
            var at = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var obj in objects)
            {
                if (obj.Kind != JsonKind.Object) throw new FormatException("Expected JSON objects (one per row).");
                foreach (var m in obj.Members) if (!at.ContainsKey(m.Key)) { at[m.Key] = g.Names.Count; g.Names.Add(m.Key); }
            }
            foreach (var obj in objects)
            {
                var row = new string[g.Names.Count];
                foreach (var m in obj.Members)
                {
                    var v = m.Value;
                    if (v == null || v.IsNull) continue;
                    if (v.Kind == JsonKind.Object || v.Kind == JsonKind.Array) g.HasNested = true;
                    row[at[m.Key]] = v.Kind == JsonKind.String ? v.AsString() : v.ToJson();
                }
                g.Rows.Add(row);
            }
            var b = Schema.Builder();
            for (int i = 0; i < g.Names.Count; i++)
            {
                var name = g.Names[i];
                b.Add(name, Infer.TypeOfValues(objects.Take(o.InferRows).Select(x => Infer.Untyped(x[name]))));
            }
            g._jsonSchema = b.Build();
            return g;
        }
    }

    /// <summary>A read-only stream that fails once more than a limit has been read (decompression limits).</summary>
    internal sealed class LimitedStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        private readonly string _what;
        private long _read;

        public LimitedStream(Stream inner, long limit, string what) { _inner = inner; _limit = limit; _what = what; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            _read += n;
            if (_read > _limit) throw new FormatException($"'{_what}' unpacks to more than {_limit} bytes.");
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}
