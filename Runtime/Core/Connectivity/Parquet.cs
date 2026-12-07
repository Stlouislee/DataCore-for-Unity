using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>
    /// Apache Parquet files (SPEC §6 本地文件: Parquet; §6-27 export), managed code only, so it runs on
    /// every platform. Reads flat schemas (nested or repeated columns are refused with a clear error)
    /// with PLAIN, dictionary and RLE/bit-packed encodings, DELTA_BINARY_PACKED integers, data pages v1 and
    /// v2, uncompressed, Snappy or GZIP; logical types string, enum, JSON, UUID, decimal, date, time,
    /// timestamp (millis/micros/nanos, INT96) and integers. Writes flat schemas as one row group of
    /// PLAIN-encoded, uncompressed v1 pages with standard logical types.
    /// </summary>
    public sealed class ParquetFormat : IDataFormatProvider
    {
        public string Name => "parquet";
        public IReadOnlyList<string> Extensions { get; } = new[] { "parquet", "parq" };
        public string MediaType => "application/vnd.apache.parquet";
        public bool CanRead => true;
        public bool CanWrite => true;

        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("PAR1");

        // ── Reading ────────────────────────────────────────────────

        private sealed class Column
        {
            public string Name; public int Physical; public int TypeLength; public bool Optional;
            public int? Converted; public Dictionary<short, object> Logical; public int Scale; public DataType Type;
        }

        public FormatResult Read(Stream input, FormatOptions options)
        {
            byte[] file;
            using (var ms = new MemoryStream()) { input.CopyTo(ms); file = ms.ToArray(); }
            if (file.Length < 12 || !file.Take(4).SequenceEqual(Magic) || !file.Skip(file.Length - 4).SequenceEqual(Magic))
                throw new FormatException("Not a Parquet file (missing PAR1 magic).");
            int metaLen = BitConverter.ToInt32(file, file.Length - 8);
            if (metaLen <= 0 || metaLen > file.Length - 12) throw new FormatException("Corrupt Parquet footer.");
            var meta = new ThriftReader(file, file.Length - 8 - metaLen).ReadStruct();

            var elements = ((List<object>)meta[2]).Cast<Dictionary<short, object>>().ToList();
            var columns = new List<Column>();
            for (int i = 1; i < elements.Count; i++)
            {
                var e = elements[i];
                if (e.ContainsKey(5) && I(e[5]) > 0) throw new NotSupportedException($"Parquet column '{S(e[4])}' is nested; only flat schemas can be read.");
                int rep = e.ContainsKey(3) ? I(e[3]) : 0;
                if (rep == 2) throw new NotSupportedException($"Parquet column '{S(e[4])}' is repeated; only flat schemas can be read.");
                var c = new Column
                {
                    Name = S(e[4]), Physical = I(e[1]), TypeLength = e.ContainsKey(2) ? I(e[2]) : 0, Optional = rep == 1,
                    Converted = e.ContainsKey(6) ? I(e[6]) : (int?)null, Logical = e.ContainsKey(10) ? (Dictionary<short, object>)e[10] : null,
                    Scale = e.ContainsKey(7) ? I(e[7]) : 0
                };
                if (c.Logical != null && c.Logical.TryGetValue(5, out var dec)) c.Scale = I(((Dictionary<short, object>)dec)[1]);
                c.Type = MapType(c);
                columns.Add(c);
            }
            var b = Schema.Builder();
            foreach (var c in columns) b.Add(new Field(c.Name, c.Type, c.Optional));
            var schema = b.Build();

            // Parquet is columnar: each row group becomes column batches directly; rows are only built if asked for.
            var batches = new List<Plan.ColumnBatch>();
            foreach (Dictionary<short, object> rg in (List<object>)(meta.TryGetValue(4, out var rgs) ? rgs : new List<object>()))
            {
                long n = L(rg[3]);
                var chunks = ((List<object>)rg[1]).Cast<Dictionary<short, object>>().ToList();
                var values = new object[columns.Count][];
                for (int ci = 0; ci < columns.Count; ci++)
                {
                    var md = (Dictionary<short, object>)chunks[ci][3];
                    values[ci] = ReadChunk(file, columns[ci], md, (int)n);
                }
                for (int start = 0; start < n; start += 4096)
                {
                    int m = (int)Math.Min(4096, n - start);
                    var slice = new object[columns.Count][];
                    for (int ci = 0; ci < columns.Count; ci++) { slice[ci] = new object[m]; Array.Copy(values[ci], start, slice[ci], 0, m); }
                    batches.Add(Plan.ColumnBatch.FromBoxedColumns(schema, m, slice));
                }
            }
            return new FormatResult { Schema = schema, Batches = batches };
        }

        private static DataType MapType(Column c)
        {
            var lt = c.Logical;
            bool Has(short k) => lt != null && lt.ContainsKey(k);
            if (Has(5) || c.Converted == 5) return DataType.Decimal;
            switch (c.Physical)
            {
                case 0: return DataType.Bool;
                case 1:
                    if (Has(6) || c.Converted == 6) return DataType.Date;
                    if (Has(7) || c.Converted == 7) return DataType.Duration;
                    if (c.Converted == 14 || c.Converted == 13 || (Has(10) && ((Dictionary<short, object>)lt[10]).TryGetValue(2, out var sg) && !(bool)sg && I(((Dictionary<short, object>)lt[10])[1]) == 32)) return DataType.Int64;
                    return DataType.Int32;
                case 2:
                    if (Has(8) || c.Converted == 9 || c.Converted == 10) return DataType.Timestamp;
                    if (Has(7) || c.Converted == 8) return DataType.Duration;
                    return DataType.Int64;
                case 3: return DataType.Timestamp;
                case 4: return DataType.Float32;
                case 5: return DataType.Float64;
                case 6: return Has(1) || Has(4) || Has(12) || c.Converted == 0 || c.Converted == 4 || c.Converted == 19 ? DataType.String : DataType.Binary;
                case 7: return Has(14) ? DataType.Uuid : DataType.Binary;
                default: throw new NotSupportedException($"Parquet physical type {c.Physical} is not supported.");
            }
        }

        private static object[] ReadChunk(byte[] file, Column c, Dictionary<short, object> md, int rows)
        {
            int codec = I(md[4]);
            long numValues = L(md[5]);
            long start = md.ContainsKey(11) && L(md[11]) > 0 ? Math.Min(L(md[11]), L(md[9])) : L(md[9]);
            var result = new object[rows];
            int filled = 0;
            object[] dictionary = null;
            long pos = start, seen = 0;
            while (seen < numValues)
            {
                var tr = new ThriftReader(file, (int)pos);
                var ph = tr.ReadStruct();
                pos = tr.Position;
                int type = I(ph[1]), uncompressed = I(ph[2]), compressed = I(ph[3]);
                var raw = new ArraySegment<byte>(file, (int)pos, compressed);
                pos += compressed;
                if (type == 2)
                {
                    var dh = (Dictionary<short, object>)ph[7];
                    var data = Decompress(raw, codec, uncompressed);
                    int off = 0;
                    dictionary = Plain(data, ref off, c, I(dh[1]));
                }
                else if (type == 0 || type == 3)
                {
                    int count, encoding; byte[] data; int off = 0; int[] defs;
                    if (type == 0)
                    {
                        var dh = (Dictionary<short, object>)ph[5];
                        count = I(dh[1]); encoding = I(dh[2]);
                        data = Decompress(raw, codec, uncompressed);
                        if (c.Optional)
                        {
                            int len = BitConverter.ToInt32(data, 0); off = 4;
                            defs = Rle(data, ref off, off + len, 1, count); off = 4 + len;
                        }
                        else defs = null;
                    }
                    else
                    {
                        var dh = (Dictionary<short, object>)ph[8];
                        count = I(dh[1]); encoding = I(dh[4]);
                        int defLen = I(dh[5]), repLen = I(dh[6]);
                        bool isCompressed = !dh.ContainsKey(7) || (bool)dh[7];
                        var levels = raw.Array.Skip(raw.Offset).Take(defLen + repLen).ToArray();
                        var rest = new ArraySegment<byte>(raw.Array, raw.Offset + defLen + repLen, compressed - defLen - repLen);
                        data = isCompressed ? Decompress(rest, codec, uncompressed - defLen - repLen) : rest.ToArray();
                        int lo = repLen;
                        defs = c.Optional ? Rle(levels, ref lo, repLen + defLen, 1, count) : null;
                    }
                    int present = defs == null ? count : defs.Count(d => d == 1);
                    object[] vals;
                    if (encoding == 0) vals = Plain(data, ref off, c, present);
                    else if (encoding == 2 || encoding == 8)
                    {
                        if (dictionary == null) throw new FormatException("Dictionary-encoded page without a dictionary.");
                        int width = data[off++];
                        var idx = Rle(data, ref off, data.Length, width, present);
                        vals = idx.Select(i => dictionary[i]).ToArray();
                    }
                    else if (encoding == 3 && c.Physical == 0)
                    {
                        int o = off + 4;   // RLE booleans carry a length prefix
                        vals = Rle(data, ref o, data.Length, 1, present).Select(v => (object)(v == 1)).ToArray();
                    }
                    else if (encoding == 5 && (c.Physical == 1 || c.Physical == 2))
                        vals = DeltaBinaryPacked(data, ref off, present).Select(v => Convert(c, c.Physical == 1 ? (object)(int)v : v)).ToArray();
                    else throw new NotSupportedException($"Parquet encoding {encoding} is not supported (column '{c.Name}').");
                    int vi = 0;
                    for (int i = 0; i < count && filled < rows; i++)
                        result[filled++] = defs == null || defs[i] == 1 ? vals[vi++] : null;
                    seen += count;
                }
                else { /* index pages: skip */ }
            }
            return result;
        }

        private static byte[] Decompress(ArraySegment<byte> raw, int codec, int size)
        {
            switch (codec)
            {
                case 0: return raw.ToArray();
                case 1: return Snappy.Decompress(raw.Array, raw.Offset, raw.Count);
                case 2:
                    using (var gz = new GZipStream(new MemoryStream(raw.Array, raw.Offset, raw.Count), CompressionMode.Decompress))
                    using (var ms = new MemoryStream(size)) { gz.CopyTo(ms); return ms.ToArray(); }
                default: throw new NotSupportedException($"Parquet compression codec {codec} is not supported (use uncompressed, Snappy or GZIP).");
            }
        }

        private static object[] Plain(byte[] d, ref int off, Column c, int n)
        {
            var r = new object[n];
            switch (c.Physical)
            {
                case 0: for (int i = 0; i < n; i++) r[i] = ((d[off + i / 8] >> (i % 8)) & 1) == 1; off += (n + 7) / 8; break;
                case 1: for (int i = 0; i < n; i++, off += 4) r[i] = Convert(c, BitConverter.ToInt32(d, off)); break;
                case 2: for (int i = 0; i < n; i++, off += 8) r[i] = Convert(c, BitConverter.ToInt64(d, off)); break;
                case 3:
                    for (int i = 0; i < n; i++, off += 12)
                    {
                        long nanos = BitConverter.ToInt64(d, off); int julian = BitConverter.ToInt32(d, off + 8);
                        r[i] = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(julian - 2440588).AddTicks(nanos / 100);
                    }
                    break;
                case 4: for (int i = 0; i < n; i++, off += 4) r[i] = BitConverter.ToSingle(d, off); break;
                case 5: for (int i = 0; i < n; i++, off += 8) r[i] = BitConverter.ToDouble(d, off); break;
                case 6:
                    for (int i = 0; i < n; i++)
                    {
                        int len = BitConverter.ToInt32(d, off); off += 4;
                        var bytes = new byte[len]; Buffer.BlockCopy(d, off, bytes, 0, len); off += len;
                        r[i] = Convert(c, bytes);
                    }
                    break;
                case 7:
                    for (int i = 0; i < n; i++)
                    {
                        var bytes = new byte[c.TypeLength]; Buffer.BlockCopy(d, off, bytes, 0, c.TypeLength); off += c.TypeLength;
                        r[i] = Convert(c, bytes);
                    }
                    break;
            }
            return r;
        }

        private static readonly DateTimeOffset Epoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

        private static object Convert(Column c, object v)
        {
            var k = c.Type.Kind;
            switch (v)
            {
                case int i:
                    if (k == DataTypeKind.Decimal) return (decimal)i / Pow10(c.Scale);
                    if (k == DataTypeKind.Date) return new DcDate(i);
                    if (k == DataTypeKind.Duration) return TimeSpan.FromMilliseconds(i);
                    if (k == DataTypeKind.Int64) return (long)(uint)i;
                    return i;
                case long l:
                    if (k == DataTypeKind.Decimal) return (decimal)l / Pow10(c.Scale);
                    if (k == DataTypeKind.Timestamp) return Epoch.AddTicks(TimestampTicks(c, l));
                    if (k == DataTypeKind.Duration) return TimeSpan.FromTicks(TimestampTicks(c, l));
                    return l;
                case byte[] b:
                    if (k == DataTypeKind.String) return Encoding.UTF8.GetString(b);
                    if (k == DataTypeKind.Decimal)
                    {
                        var be = b.Reverse().ToArray();
                        var big = new BigInteger(be);           // big-endian two's complement → little-endian
                        return (decimal)big / Pow10(c.Scale);
                    }
                    if (k == DataTypeKind.Uuid)
                        return new Guid(BitConverter.ToString(b).Replace("-", ""));
                    return b;
            }
            return v;
        }

        private static long TimestampTicks(Column c, long v)
        {
            int unit = 1;  // micros
            if (c.Converted == 9 || c.Converted == 7) unit = 0;
            if (c.Logical != null)
                foreach (short key in new short[] { 8, 7 })
                    if (c.Logical.TryGetValue(key, out var t) && ((Dictionary<short, object>)t).TryGetValue(2, out var u))
                        unit = ((Dictionary<short, object>)u).Keys.First() - 1;
            return unit == 0 ? v * TimeSpan.TicksPerMillisecond : unit == 1 ? v * 10 : v / 100;
        }

        private static decimal Pow10(int n) { decimal p = 1; for (int i = 0; i < n; i++) p *= 10; return p; }

        /// <summary>RLE / bit-packed hybrid (definition levels, dictionary indices, booleans).</summary>
        private static int[] Rle(byte[] d, ref int off, int end, int width, int count)
        {
            var r = new int[count];
            int n = 0, bytes = (width + 7) / 8;
            while (n < count && off < end)
            {
                long header = Varint(d, ref off);
                if ((header & 1) == 0)
                {
                    int run = (int)(header >> 1), v = 0;
                    for (int i = 0; i < bytes; i++) v |= d[off++] << (8 * i);
                    for (int i = 0; i < run && n < count; i++) r[n++] = v;
                }
                else
                {
                    int values = (int)(header >> 1) * 8;
                    long bitPos = (long)off * 8;
                    for (int i = 0; i < values; i++)
                    {
                        int v = 0;
                        for (int b = 0; b < width; b++, bitPos++)
                            if (((d[bitPos >> 3] >> (int)(bitPos & 7)) & 1) == 1) v |= 1 << b;
                        if (n < count) r[n++] = v;
                    }
                    off += (int)(header >> 1) * width;
                }
            }
            return r;
        }

        private static long[] DeltaBinaryPacked(byte[] d, ref int off, int count)
        {
            long blockSize = Varint(d, ref off), miniblocks = Varint(d, ref off), total = Varint(d, ref off);
            long first = ZigZag(Varint(d, ref off));
            var r = new long[Math.Max(count, (int)total)];
            if (total == 0) return new long[0];
            r[0] = first;
            int n = 1; long last = first, perMini = blockSize / miniblocks;
            while (n < total)
            {
                long minDelta = ZigZag(Varint(d, ref off));
                var widths = new int[miniblocks];
                for (int i = 0; i < miniblocks; i++) widths[i] = d[off++];
                for (int m = 0; m < miniblocks; m++)
                {
                    if (n >= total) break;   // remaining miniblocks of the last block are absent
                    long bitPos = (long)off * 8;
                    for (int i = 0; i < perMini; i++)
                    {
                        long v = 0;
                        for (int b = 0; b < widths[m]; b++, bitPos++)
                            if (((d[bitPos >> 3] >> (int)(bitPos & 7)) & 1) == 1) v |= 1L << b;
                        if (n < total) { last += minDelta + v; r[n++] = last; }
                    }
                    off += (int)(perMini * widths[m] / 8);
                }
            }
            return r.Take(count).ToArray();
        }

        private static long Varint(byte[] d, ref int off)
        {
            long v = 0; int shift = 0;
            while (true) { byte b = d[off++]; v |= (long)(b & 0x7F) << shift; if ((b & 0x80) == 0) return v; shift += 7; }
        }

        private static long ZigZag(long v) => (long)((ulong)v >> 1) ^ -(v & 1);
        private static int I(object o) => System.Convert.ToInt32(o);
        private static long L(object o) => System.Convert.ToInt64(o);
        private static string S(object o) => o is byte[] b ? Encoding.UTF8.GetString(b) : (string)o;

        // ── Writing ────────────────────────────────────────────────

        public void Write(Stream output, Schema schema, IEnumerable<object[]> rows, FormatOptions options)
        {
            var data = rows.ToList();
            using (var body = new MemoryStream())
            {
                body.Write(Magic, 0, 4);
                var chunks = new List<(long Offset, long Size, int Physical, string Name)>();
                var schemaElements = new List<ThriftWriter>();
                var root = new ThriftWriter();
                root.String(4, "schema"); root.I32(5, schema.Fields.Count); root.Stop();
                schemaElements.Add(root);
                for (int c = 0; c < schema.Fields.Count; c++)
                {
                    var f = schema.Fields[c];
                    var (physical, element, encode) = WriterFor(f, data.Select(r => r[c]).ToList());
                    schemaElements.Add(element);
                    var defs = data.Select(r => r[c] == null ? 0 : 1).ToList();
                    var page = new MemoryStream();
                    var lv = RleLevels(defs);
                    page.Write(BitConverter.GetBytes(lv.Length), 0, 4);
                    page.Write(lv, 0, lv.Length);
                    encode(page, data.Select(r => r[c]).Where(v => v != null).ToList());
                    var pageBytes = page.ToArray();
                    var dph = new ThriftWriter();
                    dph.I32(1, data.Count); dph.I32(2, 0); dph.I32(3, 3); dph.I32(4, 3); dph.Stop();
                    var ph = new ThriftWriter();
                    ph.I32(1, 0); ph.I32(2, pageBytes.Length); ph.I32(3, pageBytes.Length); ph.Struct(5, dph); ph.Stop();
                    long offset = body.Position;
                    var phb = ph.ToArray();
                    body.Write(phb, 0, phb.Length);
                    body.Write(pageBytes, 0, pageBytes.Length);
                    chunks.Add((offset, body.Position - offset, physical, f.Name));
                }
                var cols = chunks.Select(ch =>
                {
                    var md = new ThriftWriter();
                    md.I32(1, ch.Physical); md.ListI32(2, new[] { 0, 3 }); md.ListString(3, new[] { ch.Name }); md.I32(4, 0);
                    md.I64(5, data.Count); md.I64(6, ch.Size); md.I64(7, ch.Size); md.I64(9, ch.Offset); md.Stop();
                    var cc = new ThriftWriter(); cc.I64(2, ch.Offset); cc.Struct(3, md); cc.Stop();
                    return cc;
                }).ToList();
                var rg = new ThriftWriter();
                rg.ListStruct(1, cols); rg.I64(2, chunks.Sum(c => c.Size)); rg.I64(3, data.Count); rg.Stop();
                var meta = new ThriftWriter();
                meta.I32(1, 1); meta.ListStruct(2, schemaElements); meta.I64(3, data.Count); meta.ListStruct(4, new List<ThriftWriter> { rg });
                meta.String(6, "AroAro DataCore " + Provenance.DataCoreInfo.Version); meta.Stop();
                var mb = meta.ToArray();
                body.Write(mb, 0, mb.Length);
                body.Write(BitConverter.GetBytes(mb.Length), 0, 4);
                body.Write(Magic, 0, 4);
                body.Position = 0;
                body.CopyTo(output);
            }
        }

        private static (int Physical, ThriftWriter Element, Action<Stream, List<object>> Encode) WriterFor(Field f, List<object> values)
        {
            var e = new ThriftWriter();
            void Head(int physical) { e.I32(1, physical); e.I32(3, 1); e.String(4, f.Name); }
            void Logical(Action<ThriftWriter> body) { var lt = new ThriftWriter(); body(lt); lt.Stop(); e.Struct(10, lt); }
            void Bytes(Stream s, byte[] b) { s.Write(BitConverter.GetBytes(b.Length), 0, 4); s.Write(b, 0, b.Length); }
            switch (f.Type.Kind)
            {
                case DataTypeKind.Bool:
                    Head(0); e.Stop();
                    return (0, e, (s, vs) => { var b = new byte[(vs.Count + 7) / 8]; for (int i = 0; i < vs.Count; i++) if ((bool)vs[i]) b[i / 8] |= (byte)(1 << (i % 8)); s.Write(b, 0, b.Length); });
                case DataTypeKind.Int32:
                    Head(1); e.Stop();
                    return (1, e, (s, vs) => { foreach (var v in vs) s.Write(BitConverter.GetBytes(System.Convert.ToInt32(v)), 0, 4); });
                case DataTypeKind.Int64: case DataTypeKind.UInt32:
                    Head(2); e.Stop();
                    return (2, e, (s, vs) => { foreach (var v in vs) s.Write(BitConverter.GetBytes(System.Convert.ToInt64(v)), 0, 8); });
                case DataTypeKind.Float32:
                    Head(4); e.Stop();
                    return (4, e, (s, vs) => { foreach (var v in vs) s.Write(BitConverter.GetBytes(System.Convert.ToSingle(v)), 0, 4); });
                case DataTypeKind.Float64:
                    Head(5); e.Stop();
                    return (5, e, (s, vs) => { foreach (var v in vs) s.Write(BitConverter.GetBytes(System.Convert.ToDouble(v)), 0, 8); });
                case DataTypeKind.Date:
                    Head(1); e.I32(6, 6); Logical(l => { var x = new ThriftWriter(); x.Stop(); l.Struct(6, x); }); e.Stop();
                    return (1, e, (s, vs) => { foreach (DcDate v in vs) s.Write(BitConverter.GetBytes(v.DaysSinceEpoch), 0, 4); });
                case DataTypeKind.Timestamp:
                    Head(2); e.I32(6, 10);
                    Logical(l => { var unit = new ThriftWriter(); var micros = new ThriftWriter(); micros.Stop(); unit.Struct(2, micros); unit.Stop();
                        var ts = new ThriftWriter(); ts.Bool(1, true); ts.Struct(2, unit); ts.Stop(); l.Struct(8, ts); });
                    e.Stop();
                    return (2, e, (s, vs) => { foreach (DateTimeOffset v in vs) s.Write(BitConverter.GetBytes((v.UtcTicks - Epoch.UtcTicks) / 10), 0, 8); });
                case DataTypeKind.Decimal:
                {
                    int scale = Math.Min(28, values.Where(v => v != null).Select(v => (int)((decimal.GetBits((decimal)v)[3] >> 16) & 0xFF)).DefaultIfEmpty(0).Max());
                    Head(6); e.I32(6, 5); e.I32(7, scale); e.I32(8, 38);
                    Logical(l => { var d = new ThriftWriter(); d.I32(1, scale); d.I32(2, 38); d.Stop(); l.Struct(5, d); });
                    e.Stop();
                    return (6, e, (s, vs) =>
                    {
                        foreach (decimal v in vs)
                        {
                            var unscaled = new BigInteger(decimal.Truncate(v * Pow10(scale)));
                            Bytes(s, unscaled.ToByteArray().Reverse().ToArray());   // big-endian two's complement
                        }
                    });
                }
                case DataTypeKind.Binary:
                    Head(6); e.Stop();
                    return (6, e, (s, vs) => { foreach (byte[] v in vs) Bytes(s, v); });
                default:
                    // Text, and every other type as its canonical text.
                    Head(6); e.I32(6, 0); Logical(l => { var x = new ThriftWriter(); x.Stop(); l.Struct(1, x); }); e.Stop();
                    return (6, e, (s, vs) => { foreach (var v in vs) Bytes(s, Encoding.UTF8.GetBytes(v as string ?? DataValues.ToCanonicalString(v))); });
            }
        }

        /// <summary>Definition levels (bit width 1) as RLE runs.</summary>
        private static byte[] RleLevels(List<int> defs)
        {
            var ms = new MemoryStream();
            int i = 0;
            while (i < defs.Count)
            {
                int j = i;
                while (j < defs.Count && defs[j] == defs[i]) j++;
                WriteVarint(ms, (long)(j - i) << 1);
                ms.WriteByte((byte)defs[i]);
                i = j;
            }
            return ms.ToArray();
        }

        private static void WriteVarint(Stream s, long v)
        {
            ulong u = (ulong)v;
            while (u >= 0x80) { s.WriteByte((byte)(u | 0x80)); u >>= 7; }
            s.WriteByte((byte)u);
        }

        // ── Thrift compact protocol ────────────────────────────────

        private sealed class ThriftReader
        {
            private readonly byte[] _d;
            public int Position;
            public ThriftReader(byte[] d, int pos) { _d = d; Position = pos; }

            public Dictionary<short, object> ReadStruct()
            {
                var r = new Dictionary<short, object>();
                short last = 0;
                while (true)
                {
                    byte h = _d[Position++];
                    if (h == 0) return r;
                    int type = h & 0x0F, delta = h >> 4;
                    short id = delta != 0 ? (short)(last + delta) : (short)ZigZag(Varint(_d, ref Position));
                    last = id;
                    r[id] = ReadValue(type);
                }
            }

            private object ReadValue(int type)
            {
                switch (type)
                {
                    case 1: return true;
                    case 2: return false;
                    case 3: return (sbyte)_d[Position++];
                    case 4: case 5: case 6: return ZigZag(Varint(_d, ref Position));
                    case 7: { double v = BitConverter.ToDouble(_d, Position); Position += 8; return v; }
                    case 8: { int len = (int)Varint(_d, ref Position); var b = new byte[len]; Buffer.BlockCopy(_d, Position, b, 0, len); Position += len; return b; }
                    case 9: case 10:
                    {
                        byte h = _d[Position++];
                        int size = h >> 4, et = h & 0x0F;
                        if (size == 15) size = (int)Varint(_d, ref Position);
                        var list = new List<object>(size);
                        for (int i = 0; i < size; i++) list.Add(et == 1 || et == 2 ? (object)(_d[Position++] == 1) : ReadValue(et));
                        return list;
                    }
                    case 11:
                    {
                        int size = (int)Varint(_d, ref Position);
                        var map = new List<object>();
                        if (size == 0) return map;
                        byte kv = _d[Position++];
                        for (int i = 0; i < size; i++) map.Add((ReadValue(kv >> 4), ReadValue(kv & 0x0F)));
                        return map;
                    }
                    case 12: return ReadStruct();
                    default: throw new FormatException($"Unknown Thrift type {type} in Parquet metadata.");
                }
            }
        }

        private sealed class ThriftWriter
        {
            private readonly MemoryStream _s = new MemoryStream();
            private short _last;
            public byte[] ToArray() => _s.ToArray();
            private void Header(short id, int type)
            {
                int delta = id - _last;
                if (delta > 0 && delta <= 15) _s.WriteByte((byte)((delta << 4) | type));
                else { _s.WriteByte((byte)type); WriteVarint(_s, (id << 1) ^ (id >> 15)); }
                _last = id;
            }
            private void Zig(long v) => WriteVarint(_s, (v << 1) ^ (v >> 63));
            public void I32(short id, int v) { Header(id, 5); Zig(v); }
            public void I64(short id, long v) { Header(id, 6); Zig(v); }
            public void Bool(short id, bool v) => Header(id, v ? 1 : 2);
            public void String(short id, string v) { Header(id, 8); var b = Encoding.UTF8.GetBytes(v); WriteVarint(_s, b.Length); _s.Write(b, 0, b.Length); }
            public void Struct(short id, ThriftWriter w) { Header(id, 12); var b = w.ToArray(); _s.Write(b, 0, b.Length); }
            private void ListHeader(int size, int et) { if (size < 15) _s.WriteByte((byte)((size << 4) | et)); else { _s.WriteByte((byte)(0xF0 | et)); WriteVarint(_s, size); } }
            public void ListI32(short id, IReadOnlyList<int> v) { Header(id, 9); ListHeader(v.Count, 5); foreach (var x in v) Zig(x); }
            public void ListString(short id, IReadOnlyList<string> v) { Header(id, 9); ListHeader(v.Count, 8); foreach (var x in v) { var b = Encoding.UTF8.GetBytes(x); WriteVarint(_s, b.Length); _s.Write(b, 0, b.Length); } }
            public void ListStruct(short id, IReadOnlyList<ThriftWriter> v) { Header(id, 9); ListHeader(v.Count, 12); foreach (var x in v) { var b = x.ToArray(); _s.Write(b, 0, b.Length); } }
            public void Stop() => _s.WriteByte(0);
        }
    }

    /// <summary>Snappy block decompression (the default Parquet codec).</summary>
    internal static class Snappy
    {
        public static byte[] Decompress(byte[] src, int offset, int count)
        {
            int p = offset, end = offset + count;
            long len = 0; int shift = 0;
            while (true) { byte b = src[p++]; len |= (long)(b & 0x7F) << shift; if ((b & 0x80) == 0) break; shift += 7; }
            var dst = new byte[len];
            int o = 0;
            while (p < end)
            {
                byte tag = src[p++];
                switch (tag & 3)
                {
                    case 0:
                    {
                        int l = tag >> 2;
                        if (l >= 60) { int nb = l - 59; l = 0; for (int i = 0; i < nb; i++) l |= src[p++] << (8 * i); }
                        l += 1;
                        Buffer.BlockCopy(src, p, dst, o, l); p += l; o += l;
                        break;
                    }
                    case 1: { int l = ((tag >> 2) & 7) + 4, off = ((tag >> 5) << 8) | src[p++]; Copy(dst, ref o, off, l); break; }
                    case 2: { int l = (tag >> 2) + 1, off = src[p] | (src[p + 1] << 8); p += 2; Copy(dst, ref o, off, l); break; }
                    default: { int l = (tag >> 2) + 1, off = src[p] | (src[p + 1] << 8) | (src[p + 2] << 16) | (src[p + 3] << 24); p += 4; Copy(dst, ref o, off, l); break; }
                }
            }
            if (o != len) throw new FormatException("Corrupt Snappy block.");
            return dst;
        }

        private static void Copy(byte[] d, ref int o, int off, int len)
        {
            if (off <= 0 || off > o) throw new FormatException("Corrupt Snappy block (bad offset).");
            for (int i = 0; i < len; i++, o++) d[o] = d[o - off];   // overlapping copies repeat bytes
        }
    }
}
