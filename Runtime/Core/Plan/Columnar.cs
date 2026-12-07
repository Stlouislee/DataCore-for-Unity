using System;
using System.Collections.Generic;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Plan
{
    // Columnar execution (SPEC §18 列式批量访问、分块读取与计算).
    //
    // Operators that support it pass Chunks: up to Chunk.Size rows held as one typed vector per
    // field plus a selection vector naming the rows still active. Operators that don't are fed
    // through an adapter (chunks <-> rows), so every plan still runs. The row-at-a-time engine stays
    // the semantic reference: kernels below reproduce its results value for value, and fall back to
    // evaluating the compiled row closure for anything they don't specialise.
    //
    // Two rules keep the semantics identical:
    //  * Kernels only evaluate the rows in the selection they are given. AND, OR and comparisons
    //    narrow the selection before evaluating their right side, as the row engine short-circuits.
    //  * Chunks read ahead. A pipeline only runs columnar when its output is consumed in full
    //    (see Columnar.Mark): below a LIMIT or an EXISTS the row engine runs, so rows past the
    //    stopping point are never evaluated (and cannot raise errors the row engine would not).

    /// <summary>A column of a chunk. Positions outside the chunk's selection hold unspecified values.</summary>
    internal abstract class ColumnVector
    {
        protected ColumnVector(int length) { Length = length; }
        public int Length { get; }
        /// <summary>The value at <paramref name="i"/> exactly as the row engine holds it (boxed).</summary>
        public abstract object Get(int i);
        public abstract bool IsNull(int i);
    }

    /// <summary>Values of one CLR value type, with a null mask and, when built from boxed values, the original boxes.</summary>
    internal sealed class Vec<T> : ColumnVector where T : struct
    {
        public Vec(T[] values, bool[] nulls, object[] boxes) : this(values.Length, values, nulls, boxes) { }
        public Vec(int length, T[] values, bool[] nulls, object[] boxes) : base(length) { Values = values; Nulls = nulls; Boxes = boxes; }
        public readonly T[] Values;
        /// <summary>Null mask, or null when no value is missing.</summary>
        public readonly bool[] Nulls;
        /// <summary>The boxed values this vector was read from (so turning it back into rows allocates nothing), or null.</summary>
        public readonly object[] Boxes;
        public override object Get(int i) => Nulls != null && Nulls[i] ? null : Boxes != null ? Boxes[i] : (object)Values[i];
        public override bool IsNull(int i) => Nulls != null && Nulls[i];
    }

    /// <summary>Booleans as produced by predicates: true, false or missing.</summary>
    internal sealed class BoolVec : ColumnVector
    {
        private static readonly object True = true, False = false;
        public BoolVec(int length) : base(length) { Values = Arena.Bools(length); Nulls = Arena.Bools(length); }
        public readonly bool[] Values;
        public readonly bool[] Nulls;
        public void Set(int i, bool v) { Values[i] = v; Nulls[i] = false; }
        public void SetNull(int i) { Values[i] = false; Nulls[i] = true; }

        public void Set(int i, object v)
        {
            if (v is bool b) { Values[i] = b; Nulls[i] = false; }
            else { Values[i] = false; Nulls[i] = true; }
        }
        public override object Get(int i) => Nulls[i] ? null : Values[i] ? True : False;
        public override bool IsNull(int i) => Nulls[i];
    }

    /// <summary>Any values, boxed.</summary>
    internal sealed class ObjVec : ColumnVector
    {
        public ObjVec(object[] values) : base(values.Length) { Values = values; }
        public readonly object[] Values;
        public override object Get(int i) => Values[i];
        public override bool IsNull(int i) => Values[i] == null;
    }

    /// <summary>The same value at every position.</summary>
    internal sealed class ConstVec : ColumnVector
    {
        public ConstVec(int length, object value) : base(length) { Value = value; }
        public readonly object Value;
        public override object Get(int i) => Value;
        public override bool IsNull(int i) => Value == null;
    }

    /// <summary>
    /// Scratch arrays for vectors that never leave the operator evaluating them (a filter's predicate):
    /// handed out cleared, and reused for the next chunk after <see cref="Reset"/>. Anything else allocates.
    /// </summary>
    internal sealed class Arena
    {
        [ThreadStatic] private static Arena _current;

        private readonly List<bool[]> _bools = new List<bool[]>();
        private readonly List<int[]> _ints = new List<int[]>();
        private readonly List<long[]> _longs = new List<long[]>();
        private readonly List<double[]> _doubles = new List<double[]>();
        private int _b, _i, _l, _d;

        /// <summary>Makes this arena current for the calling thread until the returned scope ends.</summary>
        public Scope Enter() { var s = new Scope(_current); _current = this; return s; }

        /// <summary>No arena: what is evaluated now escapes (projections, keys kept by operators).</summary>
        public static Scope None() { var s = new Scope(_current); _current = null; return s; }

        public readonly struct Scope : IDisposable
        {
            private readonly Arena _previous;
            public Scope(Arena previous) { _previous = previous; }
            public void Dispose() => _current = _previous;
        }

        public void Reset() { _b = _i = _l = _d = 0; }

        private static T[] Take<T>(List<T[]> pool, ref int used, int n)
        {
            if (n > Chunk.Size) return new T[n];
            if (used == pool.Count) pool.Add(new T[Chunk.Size]);
            var a = pool[used++];
            Array.Clear(a, 0, n);
            return a;
        }

        public static bool[] Bools(int n) { var a = _current; return a == null ? new bool[n] : Take(a._bools, ref a._b, n); }
        public static int[] Ints(int n) { var a = _current; return a == null ? new int[n] : Take(a._ints, ref a._i, n); }
        public static long[] Longs(int n) { var a = _current; return a == null ? new long[n] : Take(a._longs, ref a._l, n); }
        public static double[] Doubles(int n) { var a = _current; return a == null ? new double[n] : Take(a._doubles, ref a._d, n); }
    }

    /// <summary>Up to <see cref="Size"/> rows in columns, with the active rows named by <see cref="Sel"/>.</summary>
    internal sealed class Chunk
    {
        public const int Size = 4096;

        public Chunk(int count, ColumnVector[] columns, int[] sel, int active)
        {
            Count = count;
            Columns = columns;
            Sel = sel;
            Active = sel == null ? count : active;
        }

        /// <summary>Physical rows (vector length).</summary>
        public int Count { get; }
        public ColumnVector[] Columns { get; }
        /// <summary>Indices of active rows (first <see cref="Active"/> entries), or null when all rows are active.</summary>
        public int[] Sel { get; }
        public int Active { get; }
        public int Row(int k) => Sel == null ? k : Sel[k];

        public object[] RowAt(int i)
        {
            var r = new object[Columns.Length];
            for (int c = 0; c < r.Length; c++) r[c] = Columns[c].Get(i);
            return r;
        }
    }

    /// <summary>
    /// Column vectors of full dataset scans, kept per snapshot so repeated queries on an unchanged dataset
    /// do not rebuild them. An entry is valid while the dataset hands out the same immutable snapshot at
    /// the same version; a write replaces the snapshot, so the next scan rebuilds. Bounded by a byte
    /// budget, least recently used first out.
    /// </summary>
    internal sealed class ColumnCache
    {
        private sealed class Entry { public object Snapshot; public long Version; public List<Chunk> Chunks; public long Bytes; public long Used; }
        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private long _bytes, _clock;

        /// <summary>Most bytes all entries may hold (default 256 MB; 0 turns the cache off).</summary>
        public long BudgetBytes { get; set; } = 256L * 1024 * 1024;
        public long Bytes { get { lock (_entries) return _bytes; } }
        public int Count { get { lock (_entries) return _entries.Count; } }

        public List<Chunk> TryGet(string key, object snapshot, long version)
        {
            lock (_entries)
            {
                if (!_entries.TryGetValue(key, out var e)) return null;
                if (!ReferenceEquals(e.Snapshot, snapshot) || e.Version != version) { Remove(key, e); return null; }
                e.Used = ++_clock;
                return e.Chunks;
            }
        }

        public void Put(string key, object snapshot, long version, List<Chunk> chunks, long bytes)
        {
            lock (_entries)
            {
                if (_entries.TryGetValue(key, out var old)) Remove(key, old);
                if (bytes > BudgetBytes) return;
                while (_bytes + bytes > BudgetBytes && _entries.Count > 0)
                {
                    string lru = null; Entry le = null;
                    foreach (var kv in _entries) if (le == null || kv.Value.Used < le.Used) { lru = kv.Key; le = kv.Value; }
                    Remove(lru, le);
                }
                _entries[key] = new Entry { Snapshot = snapshot, Version = version, Chunks = chunks, Bytes = bytes, Used = ++_clock };
                _bytes += bytes;
            }
        }

        public void Clear() { lock (_entries) { _entries.Clear(); _bytes = 0; } }

        /// <summary>Evicts least recently used entries until the cache fits its budget.</summary>
        public void Trim()
        {
            lock (_entries)
                while (_bytes > BudgetBytes && _entries.Count > 0)
                {
                    string lru = null; Entry le = null;
                    foreach (var kv in _entries) if (le == null || kv.Value.Used < le.Used) { lru = kv.Key; le = kv.Value; }
                    Remove(lru, le);
                }
        }

        private void Remove(string key, Entry e) { _entries.Remove(key); _bytes -= e.Bytes; }
    }

    internal static class Columnar
    {
        // ── Building vectors ───────────────────────────────────────────

        /// <summary>A vector over boxed values: typed when every value has the type's exact CLR type, boxed otherwise.</summary>
        public static ColumnVector FromBoxes(object[] boxes, DataType type)
        {
            ColumnVector v = null;
            switch (type.Kind)
            {
                case DataTypeKind.Int32: v = Typed<int>(boxes); break;
                case DataTypeKind.Int64: v = Typed<long>(boxes); break;
                case DataTypeKind.Float64: v = Typed<double>(boxes); break;
                case DataTypeKind.Decimal: v = Typed<decimal>(boxes); break;
                case DataTypeKind.Bool: v = Typed<bool>(boxes); break;
                case DataTypeKind.Timestamp: v = Typed<DateTimeOffset>(boxes); break;
            }
            return v ?? new ObjVec(boxes);
        }

        private static Vec<T> Typed<T>(object[] boxes) where T : struct
        {
            var values = new T[boxes.Length];
            bool[] nulls = null;
            for (int i = 0; i < boxes.Length; i++)
            {
                var o = boxes[i];
                if (o == null) { (nulls ??= new bool[boxes.Length])[i] = true; continue; }
                if (o is T t) values[i] = t;
                else return null; // not normalized to this type: keep the values as they are
            }
            return new Vec<T>(values, nulls, boxes);
        }

        public static Chunk FromRows(IReadOnlyList<QueryField> fields, List<object[]> rows)
        {
            int n = rows.Count, w = fields.Count;
            var cols = new ColumnVector[w];
            for (int c = 0; c < w; c++)
            {
                var boxes = new object[n];
                for (int i = 0; i < n; i++) boxes[i] = rows[i][c];
                cols[c] = FromBoxes(boxes, fields[c].Type);
            }
            return new Chunk(n, cols, null, n);
        }

        // ── Evaluating expressions ──────────────────────────────────────

        /// <summary>Evaluates <paramref name="c"/> on the selected rows of <paramref name="ch"/> (all rows when <paramref name="sel"/> is null).</summary>
        public static ColumnVector Eval(Compiled c, Chunk ch, int[] sel, int n)
        {
            if (n == 0) return new ConstVec(ch.Count, null);
            if (c.IsConstant) return new ConstVec(ch.Count, c.Eval(null));
            if (c.Vec != null) return c.Vec(ch, sel, n);
            return Fallback(c, ch, sel, n);
        }

        /// <summary>The row closure, run per selected row on a scratch row holding the columns it reads.</summary>
        public static ColumnVector Fallback(Compiled c, Chunk ch, int[] sel, int n)
        {
            var output = new object[ch.Count];
            var row = new object[ch.Columns.Length];
            var refs = c.Refs;
            for (int k = 0; k < n; k++)
            {
                int i = sel == null ? k : sel[k];
                if (refs == null) for (int j = 0; j < row.Length; j++) row[j] = ch.Columns[j].Get(i);
                else foreach (int j in refs) row[j] = ch.Columns[j].Get(i);
                output[i] = c.Eval(row);
            }
            return FromBoxes(output, c.Type);
        }

        /// <summary>The selected rows where <paramref name="v"/> is not missing (the selection itself when none is).</summary>
        public static int[] NonNull(ColumnVector v, int[] sel, ref int n)
        {
            if (v is ConstVec cv) { if (cv.Value == null) n = 0; return sel; }
            if (v is Vec<long> vl && vl.Nulls == null) return sel;
            if (v is Vec<double> vd && vd.Nulls == null) return sel;
            if (v is Vec<int> vi && vi.Nulls == null) return sel;
            var output = Arena.Ints(n);
            int m = 0;
            for (int k = 0; k < n; k++) { int i = sel == null ? k : sel[k]; if (!v.IsNull(i)) output[m++] = i; }
            n = m;
            return output;
        }

        /// <summary>The selected rows where <paramref name="v"/> is (<paramref name="keepTrue"/>) or is not false/true, for AND/OR short-circuits.</summary>
        public static int[] Where(ColumnVector v, int[] sel, ref int n, Func<object, bool> keep)
        {
            var output = Arena.Ints(n);
            int m = 0;
            for (int k = 0; k < n; k++) { int i = sel == null ? k : sel[k]; if (keep(v.Get(i))) output[m++] = i; }
            n = m;
            return output;
        }

        // Typed views of a vector over the selected rows (exact, or null when not representable).

        public static long[] Longs(ColumnVector v, int[] sel, int n)
        {
            switch (v)
            {
                case Vec<long> l: return l.Values;
                case Vec<int> iv:
                    {
                        var a = Arena.Longs(iv.Length);
                        for (int k = 0; k < n; k++) { int i = sel == null ? k : sel[k]; a[i] = iv.Values[i]; }
                        return a;
                    }
                case ConstVec c when c.Value is long || c.Value is int:
                    {
                        long x = c.Value is long cl ? cl : (int)c.Value;
                        var a = Arena.Longs(c.Length);
                        for (int k = 0; k < n; k++) a[sel == null ? k : sel[k]] = x;
                        return a;
                    }
            }
            return null;
        }

        // ── Column cache (9A-04) ───────────────────────────────────────

        /// <summary>Approximate bytes a chunk's vectors hold (values, masks and box arrays; not the boxed objects, which the records own).</summary>
        public static long Bytes(Chunk ch)
        {
            long b = 0;
            foreach (var c in ch.Columns)
                b += c switch
                {
                    Vec<long> v => v.Length * (8L + (v.Boxes != null ? 8 : 0) + (v.Nulls != null ? 1 : 0)),
                    Vec<double> v => v.Length * (8L + (v.Boxes != null ? 8 : 0) + (v.Nulls != null ? 1 : 0)),
                    Vec<int> v => v.Length * (4L + (v.Boxes != null ? 8 : 0) + (v.Nulls != null ? 1 : 0)),
                    Vec<decimal> v => v.Length * (16L + (v.Boxes != null ? 8 : 0) + (v.Nulls != null ? 1 : 0)),
                    Vec<DateTimeOffset> v => v.Length * (16L + (v.Boxes != null ? 8 : 0) + (v.Nulls != null ? 1 : 0)),
                    _ => c.Length * 9L
                };
            return b;
        }

        public static double[] Doubles(ColumnVector v, int[] sel, int n, bool widen)
        {
            switch (v)
            {
                case Vec<double> d: return d.Values;
                case ConstVec c when c.Value is double:
                    { double x = (double)c.Value; var a = Arena.Doubles(c.Length); for (int k = 0; k < n; k++) a[sel == null ? k : sel[k]] = x; return a; }
            }
            if (!widen) return null;
            switch (v)
            {
                case Vec<long> l: { var a = Arena.Doubles(l.Length); for (int k = 0; k < n; k++) { int i = sel == null ? k : sel[k]; a[i] = l.Values[i]; } return a; }
                case Vec<int> iv: { var a = Arena.Doubles(iv.Length); for (int k = 0; k < n; k++) { int i = sel == null ? k : sel[k]; a[i] = iv.Values[i]; } return a; }
                case ConstVec c when c.Value is long || c.Value is int:
                    { double x = c.Value is long cl ? cl : (int)c.Value; var a = Arena.Doubles(c.Length); for (int k = 0; k < n; k++) a[sel == null ? k : sel[k]] = x; return a; }
            }
            return null;
        }

        private static T[] Exact<T>(ColumnVector v, int[] sel, int n) where T : struct
        {
            if (v is Vec<T> t) return t.Values;
            if (v is ConstVec c && c.Value is T x) { var a = new T[c.Length]; for (int k = 0; k < n; k++) a[sel == null ? k : sel[k]] = x; return a; } // rare types: plain allocation
            return null;
        }

        private static string[] Strings(ColumnVector v, int[] sel, int n)
        {
            if (v is ConstVec c) { if (!(c.Value is string s)) return null; var a = new string[c.Length]; for (int k = 0; k < n; k++) a[sel == null ? k : sel[k]] = s; return a; }
            if (!(v is ObjVec o)) return null;
            var r = new string[o.Length];
            for (int k = 0; k < n; k++)
            {
                int i = sel == null ? k : sel[k];
                var x = o.Values[i];
                if (x == null) continue;
                if (!(x is string xs)) return null;
                r[i] = xs;
            }
            return r;
        }

        // ── Kernels ─────────────────────────────────────────────────────

        /// <summary>A comparison of two operands known non-missing on <paramref name="sel"/>.</summary>
        public static BoolVec Compare(BinaryOperator op, ColumnVector a, ColumnVector b, int length, int[] sel, int n)
        {
            var r = new BoolVec(length);
            for (int i = 0; i < length; i++) r.Nulls[i] = true;
            if (b is ConstVec cb && cb.Value != null && ScalarCompare(op, a, cb.Value, sel, n, r)) return r;
            bool done =
                TypedCompare(op, Longs(a, sel, n), Longs(b, sel, n), b, sel, n, r) ||
                TypedCompare(op, Exact<double>(a, sel, n), Exact<double>(b, sel, n), b, sel, n, r) ||
                TypedCompare(op, Exact<decimal>(a, sel, n), Exact<decimal>(b, sel, n), b, sel, n, r) ||
                TypedCompare(op, Exact<DateTimeOffset>(a, sel, n), Exact<DateTimeOffset>(b, sel, n), b, sel, n, r) ||
                StringCompare(op, a, b, sel, n, r);
            if (done) return r;
            bool equality = op == BinaryOperator.Equal || op == BinaryOperator.NotEqual;
            for (int k = 0; k < n; k++)
            {
                int i = sel == null ? k : sel[k];
                var x = a.Get(i);
                var y = b.Get(i);
                if (x == null || y == null) continue;
                if (equality)
                {
                    bool eq = ValueEqualityComparer.Instance.Equals(x, y) || (x is not string && DataValues.Compare(x, y) == 0 && IsNumber(x) && IsNumber(y));
                    r.Values[i] = op == BinaryOperator.Equal ? eq : !eq;
                }
                else r.Values[i] = Holds(op, DataValues.Compare(x, y));
                r.Nulls[i] = false;
            }
            return r;
        }

        private static bool IsNumber(object v) => v is int || v is long || v is uint || v is ulong || v is decimal || v is double || v is float;

        private static bool Holds(BinaryOperator op, int c) => op switch
        {
            BinaryOperator.Equal => c == 0,
            BinaryOperator.NotEqual => c != 0,
            BinaryOperator.Less => c < 0,
            BinaryOperator.LessOrEqual => c <= 0,
            BinaryOperator.Greater => c > 0,
            _ => c >= 0
        };

        /// <summary>Column against a constant of the same family, compared on the unboxed scalar.</summary>
        private static bool ScalarCompare(BinaryOperator op, ColumnVector a, object c, int[] sel, int n, BoolVec r)
        {
            switch (a)
            {
                case Vec<long> l when c is long || c is int: Scalar(op, l.Values, c is long cl ? cl : (int)c, sel, n, r); return true;
                case Vec<int> iv when c is int ci: Scalar(op, iv.Values, ci, sel, n, r); return true;
                case Vec<int> iv when c is long cl2: Scalar(op, Longs(iv, sel, n), cl2, sel, n, r); return true;
                case Vec<double> d when c is double cd: Scalar(op, d.Values, cd, sel, n, r); return true;
                case Vec<decimal> m when c is decimal cm: Scalar(op, m.Values, cm, sel, n, r); return true;
                case Vec<DateTimeOffset> t when c is DateTimeOffset ct: Scalar(op, t.Values, ct, sel, n, r); return true;
            }
            return false;
        }

        private static void Scalar<T>(BinaryOperator op, T[] x, T c, int[] sel, int n, BoolVec r) where T : IComparable<T>
        {
            for (int k = 0; k < n; k++)
            {
                int i = sel == null ? k : sel[k];
                r.Values[i] = Holds(op, x[i].CompareTo(c));
                r.Nulls[i] = false;
            }
        }

        private static bool[] NullsOf(ColumnVector v) => v switch { Vec<long> l => l.Nulls, Vec<int> i => i.Nulls, Vec<double> d => d.Nulls, Vec<decimal> m => m.Nulls, Vec<DateTimeOffset> t => t.Nulls, _ => null };

        // For same-typed values, the row engine's equality is CompareTo == 0 and its order is CompareTo
        // (DataValues.Compare's fast paths; DateTimeOffset compares instants as CompareTo does).
        private static bool TypedCompare<T>(BinaryOperator op, T[] x, T[] y, ColumnVector bv, int[] sel, int n, BoolVec r) where T : IComparable<T>
        {
            if (x == null || y == null) return false;
            if (bv is ConstVec) // column against a constant: compare with the scalar
            {
                T c = y[sel == null ? 0 : sel[0]];
                for (int k = 0; k < n; k++)
                {
                    int i = sel == null ? k : sel[k];
                    r.Values[i] = Holds(op, x[i].CompareTo(c));
                    r.Nulls[i] = false;
                }
                return true;
            }
            for (int k = 0; k < n; k++)
            {
                int i = sel == null ? k : sel[k];
                r.Values[i] = Holds(op, x[i].CompareTo(y[i]));
                r.Nulls[i] = false;
            }
            return true;
        }

        private static bool StringCompare(BinaryOperator op, ColumnVector a, ColumnVector b, int[] sel, int n, BoolVec r)
        {
            var x = Strings(a, sel, n);
            if (x == null) return false;
            var y = Strings(b, sel, n);
            if (y == null) return false;
            for (int k = 0; k < n; k++)
            {
                int i = sel == null ? k : sel[k];
                if (x[i] == null || y[i] == null) continue;
                r.Values[i] = op == BinaryOperator.Equal ? string.Equals(x[i], y[i], StringComparison.Ordinal)
                    : op == BinaryOperator.NotEqual ? !string.Equals(x[i], y[i], StringComparison.Ordinal)
                    : Holds(op, string.CompareOrdinal(x[i], y[i]));
                r.Nulls[i] = false;
            }
            return true;
        }

        /// <summary>Arithmetic with <see cref="TypeRules.Apply"/> semantics (result type <paramref name="type"/>).</summary>
        public static ColumnVector Arithmetic(BinaryOperator op, ColumnVector a, ColumnVector b, DataType type, int length, int[] sel, int n)
        {
            if (type.Kind == DataTypeKind.Float64)
            {
                var x = Doubles(a, sel, n, true);
                var y = x != null ? Doubles(b, sel, n, true) : null;
                if (x != null && y != null)
                {
                    var values = Arena.Doubles(length);
                    var nulls = Arena.Bools(length);
                    for (int i = 0; i < length; i++) nulls[i] = true;
                    bool[] an = NullsOf(a), bn = NullsOf(b);
                    object ac = (a as ConstVec)?.Value, bc = (b as ConstVec)?.Value;
                    bool aNull = a is ConstVec && ac == null, bNull = b is ConstVec && bc == null;
                    for (int k = 0; k < n; k++)
                    {
                        int i = sel == null ? k : sel[k];
                        if (aNull || bNull || (an != null && an[i]) || (bn != null && bn[i])) continue;
                        double p = x[i], q = y[i];
                        double v = op switch
                        {
                            BinaryOperator.Add => p + q,
                            BinaryOperator.Subtract => p - q,
                            BinaryOperator.Multiply => p * q,
                            BinaryOperator.Divide => q == 0 ? double.NaN : p / q,
                            BinaryOperator.Modulo => q == 0 ? double.NaN : p % q,
                            _ => double.NaN
                        };
                        if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                        values[i] = v;
                        nulls[i] = false;
                    }
                    return new Vec<double>(length, values, nulls, null);
                }
            }
            else if (type.Kind == DataTypeKind.Int64 && op != BinaryOperator.Divide)
            {
                var x = Longs(a, sel, n);
                var y = x != null ? Longs(b, sel, n) : null;
                if (x != null && y != null)
                {
                    var values = Arena.Longs(length);
                    var nulls = Arena.Bools(length);
                    for (int i = 0; i < length; i++) nulls[i] = true;
                    bool[] an = NullsOf(a), bn = NullsOf(b);
                    for (int k = 0; k < n; k++)
                    {
                        int i = sel == null ? k : sel[k];
                        if ((an != null && an[i]) || (bn != null && bn[i])) continue;
                        long p = x[i], q = y[i];
                        if (op == BinaryOperator.Modulo && q == 0) continue;
                        try
                        {
                            values[i] = op switch
                            {
                                BinaryOperator.Add => checked(p + q),
                                BinaryOperator.Subtract => checked(p - q),
                                BinaryOperator.Multiply => checked(p * q),
                                _ => p % q
                            };
                        }
                        catch (OverflowException) { TypeRules.Apply(op, p, q, type); throw; } // the row engine's error
                        nulls[i] = false;
                    }
                    return new Vec<long>(length, values, nulls, null);
                }
            }
            var output = new object[length];
            for (int k = 0; k < n; k++)
            {
                int i = sel == null ? k : sel[k];
                output[i] = TypeRules.Apply(op, a.Get(i), b.Get(i), type);
            }
            return FromBoxes(output, type);
        }

        // ── Planning ────────────────────────────────────────────────────

        /// <summary>
        /// Turns on columnar execution for nodes that support it and whose output is consumed in full
        /// (<paramref name="consumedFully"/>). Inputs of operators that stop early (LIMIT) or that are
        /// not known to read everything run row by row.
        /// </summary>
        public static void Mark(PhysicalNode node, bool consumedFully)
        {
            MarkChildren(node, consumedFully);
            // Streaming operators only run on chunks when their input already comes in columns:
            // turning rows into chunks just to filter them and back into rows costs more than it saves.
            bool streaming = node is FilterOp || node is ProjectOp || node is DistinctOp;
            node.Columnar = consumedFully && node.SupportsChunks && (!streaming || node.Children[0].Columnar);
        }

        private static void MarkChildren(PhysicalNode node, bool consumedFully)
        {
            switch (node)
            {
                case FilterOp _:
                case ProjectOp _:
                case DistinctOp _:
                case UnpivotOp _:
                    Mark(node.Children[0], consumedFully);
                    break;
                case AggregateOp _:
                case SortOp _:
                case WindowOp _:
                case PivotOp _:
                    Mark(node.Children[0], true);
                    break;
                case JoinOp _:
                    Mark(node.Children[0], consumedFully); // probe side streams
                    Mark(node.Children[1], true);          // build side is read whole
                    break;
                case SetOpExec s:
                    Mark(node.Children[0], consumedFully);
                    Mark(node.Children[1], s.IsUnion ? consumedFully : true);
                    break;
                default:
                    foreach (var c in node.Children) Mark(c, false);
                    break;
            }
        }
    }
}
