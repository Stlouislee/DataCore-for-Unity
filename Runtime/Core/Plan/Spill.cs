using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Plan
{
    // Out-of-memory operators (SPEC §18 分块计算 / Out-of-core, CHECKLIST 9A-06).
    //
    // With QueryOptions.MemoryBudgetMB set, the operators that must hold their input (sort, hash
    // aggregation, the build side of a hash join) estimate what they hold. Past the budget they write
    // to temporary files through the platform file system, and read back in pieces that fit. Results
    // are the same rows in the same order as in memory. Without a file system (WebGL) going past the
    // budget fails with CapabilityNotSupported rather than using more memory than allowed.

    /// <summary>A temporary file of rows, one JSON array per line, written once and read once.</summary>
    internal sealed class SpillFile : IDisposable
    {
        private readonly Platform.IFileSystem _fs;
        private StreamWriter _writer;

        public SpillFile(Platform.IFileSystem fs)
        {
            _fs = fs;
            Path = fs.Resolve("datacore-spill/" + Guid.NewGuid().ToString("N") + ".jsonl");
            _writer = new StreamWriter(fs.OpenWrite(Path), new UTF8Encoding(false));
        }

        public string Path { get; }
        public long Count { get; private set; }

        public void Write(JsonNode line)
        {
            _writer.Write(line.ToString());
            _writer.Write('\n');
            Count++;
        }

        public IEnumerable<JsonNode> Read()
        {
            Close();
            using (var reader = new StreamReader(_fs.OpenRead(Path), Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null) yield return JsonNode.Parse(line);
            }
        }

        private void Close() { _writer?.Dispose(); _writer = null; }

        public void Dispose()
        {
            Close();
            try { _fs.Delete(Path); } catch (IOException) { }
        }
    }

    internal static class Spill
    {
        /// <summary>The query's memory budget in bytes, or null when it has none.</summary>
        public static long? Budget(QueryEnvironment env) => env.Options.MemoryBudgetMB.HasValue ? env.Options.MemoryBudgetMB.Value * 1024 * 1024 : (long?)null;

        /// <summary>The file system to spill to, or the error the operator must raise.</summary>
        public static Platform.IFileSystem FileSystem(QueryEnvironment env, string op)
        {
            var p = env.Context.Platform;
            if (p.FileSystem == null || !p.Capabilities.FileSystem)
                throw new CapabilityNotSupportedException("spill-to-disk",
                    $"the {op} needs more than the query's memory budget ({env.Options.MemoryBudgetMB} MB) and this platform has no file system to spill to; raise MemoryBudgetMB, filter first, or run it on a backend with storage.");
            return p.FileSystem;
        }

        /// <summary>Rough managed size of a row: array, references and boxed values.</summary>
        public static long Estimate(object[] row)
        {
            if (row == null) return 0;
            long b = 32 + 8L * row.Length;
            foreach (var v in row)
                b += v switch
                {
                    null => 0,
                    string s => 26 + 2L * s.Length,
                    byte[] a => 24 + a.Length,
                    IReadOnlyList<object> l => 32 + Estimate(l.ToArray()),
                    IReadOnlyDictionary<string, object> d => 48 + Estimate(d.Values.ToArray()) + d.Keys.Sum(k => 26L + 2 * k.Length),
                    decimal _ => 32,
                    DateTimeOffset _ => 32,
                    _ => 24
                };
            return b;
        }

        /// <summary>The type a value's CLR representation stands for, or null when only the declared type can tell.</summary>
        private static DataType RuntimeType(object v) => v switch
        {
            int _ => DataType.Int32, long _ => DataType.Int64, uint _ => DataType.UInt32, ulong _ => DataType.UInt64,
            float _ => DataType.Float32, double _ => DataType.Float64, decimal _ => DataType.Decimal, bool _ => DataType.Bool,
            string _ => DataType.String, DateTimeOffset _ => DataType.Timestamp, TimeSpan _ => DataType.Duration,
            DcDate _ => DataType.Date, DcTime _ => DataType.Time, Guid _ => DataType.Uuid, byte[] _ => DataType.Binary,
            EntityId _ => DataType.EntityId, _ => null
        };

        private static readonly Dictionary<string, DataType> ByKind = new[]
        {
            DataType.Int32, DataType.Int64, DataType.UInt32, DataType.UInt64, DataType.Float32, DataType.Float64, DataType.Decimal, DataType.Bool,
            DataType.String, DataType.Timestamp, DataType.Duration, DataType.Date, DataType.Time, DataType.Uuid, DataType.Binary, DataType.EntityId
        }.ToDictionary(t => t.Kind.ToString(), StringComparer.Ordinal);

        private static bool Wraps(DataType declared) => declared.Kind == DataTypeKind.Struct || declared.Kind == DataTypeKind.Map;

        // Values are written by their own type, not cast to the declared one: operators may hold values of
        // another representation (an int in an int64 field, the right side of a coalesced join field), and
        // reading back must give exactly the value that was spilled.
        private static JsonNode EncodeValue(object v, DataType declared, TypeResolver resolver)
        {
            var rt = v == null ? null : RuntimeType(v);
            bool own = rt != null && rt.Kind != declared.Kind && !(declared.IsText && rt.IsText);
            if (!own && !Wraps(declared)) return DataValues.ToJson(v, declared, resolver);
            return JsonNode.Object().Set("$k", own ? rt.Kind.ToString() : "").Set("v", DataValues.ToJson(v, own ? rt : declared, resolver));
        }

        private static object DecodeValue(JsonNode n, DataType declared, TypeResolver resolver)
        {
            if (n.Kind == JsonKind.Object && (Wraps(declared) || n.Has("$k")))
            {
                string k = n.GetString("$k", "");
                var t = k.Length == 0 ? declared : ByKind[k];
                return DataValues.FromJson(n["v"], t, resolver);
            }
            return DataValues.FromJson(n, declared, resolver);
        }

        public static JsonNode Encode(object[] values, IReadOnlyList<DataType> types, TypeResolver resolver)
        {
            var a = JsonNode.Array();
            for (int i = 0; i < values.Length; i++) a.Add(EncodeValue(values[i], types[i], resolver));
            return a;
        }

        public static object[] Decode(JsonNode node, IReadOnlyList<DataType> types, TypeResolver resolver)
        {
            var items = node.Items;
            var o = new object[items.Count];
            for (int i = 0; i < o.Length; i++) o[i] = DecodeValue(items[i], types[i], resolver);
            return o;
        }
    }

    /// <summary>
    /// Sorts (row, keys) items in memory while they fit the budget, else in sorted runs on disk merged
    /// back together. Ties keep arrival order (stable), as the in-memory sort does.
    /// </summary>
    internal sealed class ExternalSorter : IDisposable
    {
        private readonly QueryEnvironment _env;
        private readonly long _budget;
        private readonly Comparison<object[]> _compareKeys;
        private readonly IReadOnlyList<DataType> _rowTypes, _keyTypes;
        private readonly string _op;
        private List<(object[] Row, object[] Keys, long Seq)> _buffer = new List<(object[], object[], long)>();
        private readonly List<SpillFile> _runs = new List<SpillFile>();
        private long _bytes, _seq;

        public ExternalSorter(QueryEnvironment env, long budget, IReadOnlyList<DataType> rowTypes, IReadOnlyList<DataType> keyTypes, Comparison<object[]> compareKeys, string op)
        {
            _env = env; _budget = budget; _rowTypes = rowTypes; _keyTypes = keyTypes; _compareKeys = compareKeys; _op = op;
        }

        /// <summary>Runs written to disk so far.</summary>
        public int Runs => _written;
        private int _written;

        public void Add(object[] row, object[] keys)
        {
            _buffer.Add((row, keys, _seq++));
            _bytes += Spill.Estimate(row) + Spill.Estimate(keys) + 32;
            if (_bytes > _budget) Flush();
        }

        private int Compare((object[] Row, object[] Keys, long Seq) a, (object[] Row, object[] Keys, long Seq) b)
        {
            int c = _compareKeys(a.Keys, b.Keys);
            return c != 0 ? c : a.Seq.CompareTo(b.Seq);
        }

        private void Flush()
        {
            if (_buffer.Count == 0) return;
            var fs = Spill.FileSystem(_env, _op);
            _buffer.Sort(Compare);
            var run = new SpillFile(fs);
            _written++;
            var types = _env.Types;
            foreach (var (row, keys, seq) in _buffer)
                run.Write(JsonNode.Array(new[] { JsonNode.From(seq), Spill.Encode(row, _rowTypes, types), Spill.Encode(keys, _keyTypes, types) }));
            _runs.Add(run);
            _buffer = new List<(object[], object[], long)>();
            _bytes = 0;
            if (_runs.Count >= MaxFanIn) Consolidate();
        }

        /// <summary>Most runs merged at once: past it, runs are merged into one first (bounded open files and merge cost).</summary>
        private const int MaxFanIn = 32;

        private void Consolidate()
        {
            var fs = Spill.FileSystem(_env, _op);
            var merged = new SpillFile(fs);
            var types = _env.Types;
            foreach (var (row, keys, seq) in Merge(_runs))
                merged.Write(JsonNode.Array(new[] { JsonNode.From(seq), Spill.Encode(row, _rowTypes, types), Spill.Encode(keys, _keyTypes, types) }));
            foreach (var r in _runs) r.Dispose();
            _runs.Clear();
            _runs.Add(merged);
        }

        private IEnumerable<(object[] Row, object[] Keys, long Seq)> Merge(List<SpillFile> runs)
        {
            var types = _env.Types;
            var readers = runs.Select(r => r.Read().Select(n => (Row: Spill.Decode(n.Items[1], _rowTypes, types), Keys: Spill.Decode(n.Items[2], _keyTypes, types), Seq: n.Items[0].AsInt64())).GetEnumerator()).ToList();
            try
            {
                var heads = new List<(int Run, (object[] Row, object[] Keys, long Seq) Item)>();
                for (int i = 0; i < readers.Count; i++) if (readers[i].MoveNext()) heads.Add((i, readers[i].Current));
                while (heads.Count > 0)
                {
                    int best = 0;
                    for (int i = 1; i < heads.Count; i++) if (Compare(heads[i].Item, heads[best].Item) < 0) best = i;
                    var (run, item) = heads[best];
                    _env.Tick();
                    yield return item;
                    if (readers[run].MoveNext()) heads[best] = (run, readers[run].Current);
                    else heads.RemoveAt(best);
                }
            }
            finally { foreach (var r in readers) r.Dispose(); }
        }

        /// <summary>The items in order. Enumerate once.</summary>
        public IEnumerable<(object[] Row, object[] Keys, long Seq)> Sorted()
        {
            if (_runs.Count == 0)
            {
                _buffer.Sort(Compare);
                foreach (var x in _buffer) yield return x;
                yield break;
            }
            Flush();
            foreach (var item in Merge(_runs)) yield return item;
        }

        public void Dispose() { foreach (var r in _runs) r.Dispose(); _runs.Clear(); }
    }

    /// <summary>Rows spread over files by key hash, so each partition can be processed within the budget.</summary>
    internal sealed class Partitions : IDisposable
    {
        public const int Count = 16;
        private readonly SpillFile[] _files = new SpillFile[Count];
        private readonly Platform.IFileSystem _fs;

        public Partitions(Platform.IFileSystem fs) { _fs = fs; }

        public static int Of(object[] key, int level)
        {
            unchecked
            {
                int h = 17 + level * 7919;
                foreach (var v in key) h = h * 31 + ValueEqualityComparer.Instance.GetHashCode(v);
                h ^= h >> 15; h *= (int)0x2c1b3c6d; h ^= h >> 12;
                return (h & int.MaxValue) % Count;
            }
        }

        public void Write(int partition, JsonNode line) => (_files[partition] ??= new SpillFile(_fs)).Write(line);
        public long Rows(int partition) => _files[partition]?.Count ?? 0;
        public IEnumerable<JsonNode> Read(int partition) => _files[partition]?.Read() ?? Enumerable.Empty<JsonNode>();

        public void Dispose() { foreach (var f in _files) f?.Dispose(); }
    }
}
