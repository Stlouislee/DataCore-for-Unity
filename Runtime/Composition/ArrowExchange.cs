using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;
using DcSchema = AroAro.DataCore.Model.Schema;
using DcField = AroAro.DataCore.Model.Field;
using DcType = AroAro.DataCore.Model.DataType;
using ArrowSchema = Apache.Arrow.Schema;

namespace AroAro.DataCore
{
    /// <summary>
    /// Exchange of tabular data with Apache Arrow (SPEC §18: Arrow as the standard columnar
    /// exchange representation). Conversion is lossless both ways: every field keeps its DataCore
    /// type in the Arrow field metadata (<c>datacore.type</c>), so types Arrow lacks (uuid, entity id,
    /// lists, structs…) travel as text and come back typed.
    /// </summary>
    public static class ArrowExchange
    {
        private const string TypeKey = "datacore.type";

        public static RecordBatch ToRecordBatch(QueryResult result) => ToRecordBatch(result.Schema, result.Rows);

        public static RecordBatch ToRecordBatch(TableSnapshot snapshot)
            => ToRecordBatch(snapshot.Schema, snapshot.Records.Select(r => r.Values.ToArray()).ToList());

        public static RecordBatch ToRecordBatch(DcSchema schema, IReadOnlyList<object[]> rows)
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            if (rows == null) throw new ArgumentNullException(nameof(rows));
            var fields = new List<Apache.Arrow.Field>();
            var arrays = new List<IArrowArray>();
            for (int c = 0; c < schema.Fields.Count; c++)
            {
                var f = schema.Fields[c];
                var (arrowType, array) = BuildColumn(f.Type, rows.Select(r => r[c]).ToList());
                var meta = new Dictionary<string, string> { [TypeKey] = f.Type.ToJson().ToString() };
                fields.Add(new Apache.Arrow.Field(f.Name, arrowType, f.Nullable, meta));
                arrays.Add(array);
            }
            var arrowSchema = new ArrowSchema(fields, new Dictionary<string, string> { ["datacore.schema"] = schema.ToJson().ToString() });
            return new RecordBatch(arrowSchema, arrays, rows.Count);
        }

        private static (IArrowType, IArrowArray) BuildColumn(DcType t, List<object> values)
        {
            switch (t.Kind)
            {
                case DataTypeKind.Bool:
                    { var b = new BooleanArray.Builder(); foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append((bool)v); } return (BooleanType.Default, b.Build()); }
                case DataTypeKind.Int32:
                    { var b = new Int32Array.Builder(); foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append((int)v); } return (Int32Type.Default, b.Build()); }
                case DataTypeKind.Int64:
                    { var b = new Int64Array.Builder(); foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append((long)v); } return (Int64Type.Default, b.Build()); }
                case DataTypeKind.UInt32:
                    { var b = new UInt32Array.Builder(); foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append((uint)v); } return (UInt32Type.Default, b.Build()); }
                case DataTypeKind.UInt64:
                    { var b = new UInt64Array.Builder(); foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append((ulong)v); } return (UInt64Type.Default, b.Build()); }
                case DataTypeKind.Float32:
                    { var b = new FloatArray.Builder(); foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append((float)v); } return (FloatType.Default, b.Build()); }
                case DataTypeKind.Float64:
                    { var b = new DoubleArray.Builder(); foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append((double)v); } return (DoubleType.Default, b.Build()); }
                case DataTypeKind.Decimal when !FitsDecimal128(values):
                case DataTypeKind.Timestamp when !FitsNanoseconds(values):
                    return TextColumn(t, values); // outside Arrow's range for the type: travel as exact text
                case DataTypeKind.Decimal:
                    {
                        int scale = values.Where(v => v != null).Select(v => Scale((decimal)v)).DefaultIfEmpty(0).Max();
                        var type = new Decimal128Type(38, scale);
                        var b = new Decimal128Array.Builder(type);
                        foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append((decimal)v); }
                        return (type, b.Build());
                    }
                case DataTypeKind.String:
                case DataTypeKind.Categorical:
                    { var b = new StringArray.Builder(); foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append((string)v); } return (StringType.Default, b.Build()); }
                case DataTypeKind.Timestamp:
                    {
                        // Nanoseconds since the epoch keep .NET's 100 ns ticks exactly.
                        var type = new TimestampType(TimeUnit.Nanosecond, "UTC");
                        var b = new Int64Array.Builder();
                        var epoch = DateTimeOffset.FromUnixTimeSeconds(0).UtcTicks;
                        foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append(checked((((DateTimeOffset)v).UtcTicks - epoch) * 100)); }
                        var ints = b.Build();
                        return (type, new TimestampArray(new ArrayData(type, ints.Length, ints.NullCount, 0, ints.Data.Buffers)));
                    }
                case DataTypeKind.Date:
                    {
                        var b = new Int32Array.Builder();
                        foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append(((DcDate)v).DaysSinceEpoch); }
                        var ints = b.Build();
                        return (Date32Type.Default, new Date32Array(new ArrayData(Date32Type.Default, ints.Length, ints.NullCount, 0, ints.Data.Buffers)));
                    }
                case DataTypeKind.Binary:
                    { var b = new BinaryArray.Builder(); foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append(((byte[])v).AsSpan()); } return (BinaryType.Default, b.Build()); }
                default:
                    return TextColumn(t, values);
            }
        }

        /// <summary>Types (or values) without a lossless Arrow counterpart travel as their DataCore JSON text.</summary>
        private static (IArrowType, IArrowArray) TextColumn(DcType t, List<object> values)
        {
            var b = new StringArray.Builder();
            foreach (var v in values) { if (v == null) b.AppendNull(); else b.Append(DataValues.ToJson(v, t).ToString()); }
            return (StringType.Default, b.Build());
        }

        private static bool FitsNanoseconds(List<object> values)
        {
            long epoch = DateTimeOffset.FromUnixTimeSeconds(0).UtcTicks;
            const long limit = long.MaxValue / 100;
            return values.All(v => v == null || Math.Abs(((DateTimeOffset)v).UtcTicks - epoch) <= limit);
        }

        /// <summary>Precision 38 must hold the largest integer part plus the largest scale.</summary>
        private static bool FitsDecimal128(List<object> values)
        {
            var present = values.Where(v => v != null).Cast<decimal>().ToList();
            if (present.Count == 0) return true;
            int scale = present.Max(Scale);
            int integerDigits = present.Max(d => decimal.Truncate(Math.Abs(d)) == 0 ? 1 : decimal.Truncate(Math.Abs(d)).ToString(System.Globalization.CultureInfo.InvariantCulture).Length);
            return integerDigits + scale <= 38;
        }

        private static int Scale(decimal d) => (decimal.GetBits(d)[3] >> 16) & 0xFF;

        /// <summary>Reads a record batch back into a DataCore schema and rows.</summary>
        public static (DcSchema Schema, List<object[]> Rows) FromRecordBatch(RecordBatch batch)
        {
            if (batch == null) throw new ArgumentNullException(nameof(batch));
            var fields = new List<DcField>();
            var columns = new List<object[]>();
            for (int c = 0; c < batch.Schema.FieldsList.Count; c++)
            {
                var af = batch.Schema.FieldsList[c];
                var type = af.Metadata != null && af.Metadata.TryGetValue(TypeKey, out var json)
                    ? DcType.FromJson(JsonNode.Parse(json))
                    : InferType(af.DataType);
                fields.Add(new DcField(af.Name, type, af.IsNullable));
                columns.Add(ReadColumn(batch.Column(c), type, batch.Length));
            }
            var schema = batch.Schema.Metadata != null && batch.Schema.Metadata.TryGetValue("datacore.schema", out var sj)
                ? DcSchema.Parse(sj)
                : fields.Aggregate(DcSchema.Builder(), (b, f) => b.Add(f)).Build();
            var rows = Enumerable.Range(0, batch.Length).Select(r => columns.Select(col => col[r]).ToArray()).ToList();
            return (schema, rows);
        }

        /// <summary>The DataCore schema of an Arrow schema: from the DataCore metadata when present, else inferred from the Arrow types.</summary>
        public static DcSchema SchemaOf(ArrowSchema schema)
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            if (schema.Metadata != null && schema.Metadata.TryGetValue("datacore.schema", out var sj)) return DcSchema.Parse(sj);
            var b = DcSchema.Builder();
            foreach (var af in schema.FieldsList)
                b.Add(new DcField(af.Name, af.Metadata != null && af.Metadata.TryGetValue(TypeKey, out var json) ? DcType.FromJson(JsonNode.Parse(json)) : InferType(af.DataType), af.IsNullable));
            return b.Build();
        }

        private static DcType InferType(IArrowType t) => t.TypeId switch
        {
            ArrowTypeId.Boolean => DcType.Bool,
            ArrowTypeId.Int8 or ArrowTypeId.Int16 or ArrowTypeId.Int32 => DcType.Int32,
            ArrowTypeId.Int64 => DcType.Int64,
            ArrowTypeId.UInt8 or ArrowTypeId.UInt16 or ArrowTypeId.UInt32 => DcType.UInt32,
            ArrowTypeId.UInt64 => DcType.UInt64,
            ArrowTypeId.Float => DcType.Float32,
            ArrowTypeId.Double => DcType.Float64,
            ArrowTypeId.Decimal128 => DcType.Decimal,
            ArrowTypeId.String => DcType.String,
            ArrowTypeId.Timestamp => DcType.Timestamp,
            ArrowTypeId.Date32 => DcType.Date,
            ArrowTypeId.Binary => DcType.Binary,
            _ => throw new CapabilityNotSupportedException("arrow-type:" + t.Name, "this Arrow type has no DataCore mapping.")
        };

        private static object[] ReadColumn(IArrowArray array, DcType t, int length)
        {
            var o = new object[length];
            for (int i = 0; i < length; i++)
            {
                if (array.IsNull(i)) continue;
                object v;
                switch (array)
                {
                    case BooleanArray a: v = a.GetValue(i); break;
                    case Int8Array a: v = (int)a.GetValue(i); break;
                    case Int16Array a: v = (int)a.GetValue(i); break;
                    case Int32Array a: v = a.GetValue(i); break;
                    case Int64Array a: v = a.GetValue(i); break;
                    case UInt8Array a: v = (uint)a.GetValue(i); break;
                    case UInt16Array a: v = (uint)a.GetValue(i); break;
                    case UInt32Array a: v = a.GetValue(i); break;
                    case UInt64Array a: v = a.GetValue(i); break;
                    case FloatArray a: v = a.GetValue(i); break;
                    case DoubleArray a: v = a.GetValue(i); break;
                    case Decimal128Array a: v = a.GetValue(i); break;
                    case StringArray a:
                        var s = a.GetString(i);
                        v = t.IsText ? s : DataValues.FromJson(JsonNode.Parse(s), t);
                        break;
                    // A decimal read from Decimal128 carries the column's scale (7m comes back as 7.000m): equal value, wider scale.
                    case TimestampArray a:
                        var ts = (TimestampType)a.Data.DataType;
                        long raw = a.Values[i];
                        long ticks = ts.Unit switch
                        {
                            TimeUnit.Second => raw * TimeSpan.TicksPerSecond,
                            TimeUnit.Millisecond => raw * TimeSpan.TicksPerMillisecond,
                            TimeUnit.Microsecond => raw * 10,
                            _ => raw / 100
                        };
                        v = new DateTimeOffset(DateTimeOffset.FromUnixTimeSeconds(0).UtcTicks + ticks, TimeSpan.Zero);
                        break;
                    case Date32Array a: v = new DcDate(a.Values[i]); break;
                    case BinaryArray a: v = a.GetBytes(i).ToArray(); break;
                    default: throw new CapabilityNotSupportedException("arrow-array:" + array.GetType().Name, "unsupported Arrow array.");
                }
                o[i] = DataValues.Normalize(v, t);
            }
            return o;
        }

        /// <summary>Writes batches in the Arrow IPC stream format.</summary>
        public static void WriteStream(Stream stream, IEnumerable<RecordBatch> batches)
        {
            ArrowStreamWriter writer = null;
            try
            {
                foreach (var b in batches)
                {
                    writer ??= new ArrowStreamWriter(stream, b.Schema, leaveOpen: true);
                    writer.WriteRecordBatch(b);
                }
                writer?.WriteEnd();
            }
            finally { writer?.Dispose(); }
        }

        /// <summary>
        /// Reads record batches from the Arrow IPC stream format, or the file format (<c>ARROW1</c> magic, Feather v2).
        /// Lengths in the file are checked against its size first, so a corrupt length is a <see cref="FormatException"/>,
        /// not a huge allocation.
        /// </summary>
        public static IEnumerable<RecordBatch> ReadStream(Stream stream)
        {
            if (!stream.CanSeek)
            {
                var copy = new MemoryStream();
                stream.CopyTo(copy);
                copy.Position = 0;
                stream = copy;
            }
            long start = stream.Position;
            var magic = new byte[6];
            int n = 0, read;
            while (n < magic.Length && (read = stream.Read(magic, n, magic.Length - n)) > 0) n += read;
            stream.Position = start;
            bool file = n == 6 && System.Text.Encoding.ASCII.GetString(magic) == "ARROW1";
            CheckLengths(stream, start, file);
            using var reader = file ? new ArrowFileReader(stream, leaveOpen: true) : new ArrowStreamReader(stream, leaveOpen: true);
            RecordBatch b;
            while ((b = reader.ReadNextRecordBatch()) != null) yield return b;
        }

        /// <summary>True when the bytes are the Arrow IPC file format (they start with <c>ARROW1</c>).</summary>
        public static bool IsFileFormat(byte[] bytes) => bytes != null && bytes.Length >= 6 && System.Text.Encoding.ASCII.GetString(bytes, 0, 6) == "ARROW1";

        private static void CheckLengths(Stream s, long start, bool file)
        {
            long size = s.Length - start;
            var buf = new byte[8];
            int ReadAt(long at, int count)
            {
                s.Position = at;
                int got = 0, r;
                while (got < count && (r = s.Read(buf, got, count - got)) > 0) got += r;
                return got;
            }
            try
            {
                if (file)
                {
                    // ARROW1, padding, …, footer, int32 footer length, ARROW1
                    if (size < 18 || ReadAt(start + size - 6, 6) < 6 || System.Text.Encoding.ASCII.GetString(buf, 0, 6) != "ARROW1")
                        throw new FormatException("Not a complete Arrow IPC file (missing the closing ARROW1 magic).");
                    ReadAt(start + size - 10, 4);
                    int footer = BitConverter.ToInt32(buf, 0);
                    if (footer <= 0 || footer > size - 16) throw new FormatException($"Corrupt Arrow IPC file: footer length {footer} does not fit a {size}-byte file.");
                }
                else if (size >= 8)
                {
                    ReadAt(start, 8);
                    int first = BitConverter.ToInt32(buf, 0);
                    int length = first == -1 ? BitConverter.ToInt32(buf, 4) : first;   // continuation marker, then the length (older streams: the length)
                    if (length < 0 || length > size) throw new FormatException($"Corrupt Arrow IPC stream: message length {length} does not fit a {size}-byte file.");
                }
            }
            finally { s.Position = start; }
        }
    }
}
