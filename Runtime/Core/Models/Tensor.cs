using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Models
{
    using Query = AroAro.DataCore.Plan.Query;

    /// <summary>
    /// An n-dimensional array (SPEC §5.1 Tensor/Array: Shape, DType, Axes), row-major. Values are
    /// held as doubles; <c>int64</c> tensors hold exact integers up to 2^53. Immutable.
    /// </summary>
    public sealed class Tensor : IEquatable<Tensor>
    {
        private readonly double[] _data;

        public Tensor(int[] shape, double[] data, string dtype = "float64", IReadOnlyList<string> axes = null)
        {
            Shape = (int[])(shape ?? throw new ArgumentNullException(nameof(shape))).Clone();
            if (Shape.Any(s => s < 0)) throw new ArgumentException("Negative dimension.");
            long size = Shape.Aggregate(1L, (a, b) => a * b);
            if ((data ?? throw new ArgumentNullException(nameof(data))).Length != size) throw new ArgumentException($"Shape [{string.Join(",", Shape)}] needs {size} values, got {data.Length}.");
            if (dtype != "float64" && dtype != "float32" && dtype != "int64" && dtype != "int32") throw new ArgumentException($"Unknown dtype '{dtype}'.");
            _data = (double[])data.Clone();
            DType = dtype;
            Axes = axes?.ToArray();
            if (Axes != null && Axes.Count != Shape.Count) throw new ArgumentException("One axis name per dimension.");
        }

        public IReadOnlyList<int> Shape { get; }
        public string DType { get; }

        /// <summary>Optional axis names, e.g. <c>time, sensor</c>.</summary>
        public IReadOnlyList<string> Axes { get; }
        public int Rank => Shape.Count;
        public int Size => _data.Length;
        public IReadOnlyList<double> Values => _data;

        public static Tensor Of(params double[] values) => new Tensor(new[] { values.Length }, values);
        public static Tensor Matrix(double[,] m)
        {
            int r = m.GetLength(0), c = m.GetLength(1);
            var d = new double[r * c];
            for (int i = 0; i < r; i++) for (int j = 0; j < c; j++) d[i * c + j] = m[i, j];
            return new Tensor(new[] { r, c }, d);
        }

        private int Offset(IReadOnlyList<int> index)
        {
            if (index.Count != Rank) throw new ArgumentException($"Rank {Rank} needs {Rank} indexes.");
            int off = 0;
            for (int d = 0; d < Rank; d++)
            {
                int i = index[d] < 0 ? index[d] + Shape[d] : index[d];
                if (i < 0 || i >= Shape[d]) throw new IndexOutOfRangeException($"Index {index[d]} is outside axis {d} of size {Shape[d]}.");
                off = off * Shape[d] + i;
            }
            return off;
        }

        public double this[params int[] index] => _data[Offset(index)];

        /// <summary>Elements <paramref name="start"/> (inclusive) to <paramref name="end"/> (exclusive) along an axis.</summary>
        public Tensor Slice(int axis, int start, int end)
        {
            if (axis < 0 || axis >= Rank) throw new ArgumentOutOfRangeException(nameof(axis));
            start = Math.Max(0, start < 0 ? start + Shape[axis] : start);
            end = Math.Min(Shape[axis], end < 0 ? end + Shape[axis] : end);
            if (end < start) end = start;
            var shape = Shape.ToArray(); shape[axis] = end - start;
            int outer = Shape.Take(axis).Aggregate(1, (a, b) => a * b), inner = Shape.Skip(axis + 1).Aggregate(1, (a, b) => a * b);
            var data = new double[outer * (end - start) * inner];
            int k = 0;
            for (int o = 0; o < outer; o++)
                for (int i = start; i < end; i++)
                    for (int n = 0; n < inner; n++) data[k++] = _data[(o * Shape[axis] + i) * inner + n];
            return new Tensor(shape, data, DType, Axes);
        }

        public Tensor Reshape(params int[] shape)
        {
            int unknown = Array.IndexOf(shape, -1);
            if (unknown >= 0)
            {
                int known = shape.Where(x => x != -1).Aggregate(1, (a, b) => a * b);
                if (known == 0 || Size % known != 0) throw new ArgumentException($"Cannot reshape [{string.Join(",", Shape)}] to [{string.Join(",", shape)}].");
                var s = (int[])shape.Clone(); s[unknown] = Size / known; shape = s;
            }
            return new Tensor(shape, _data, DType, shape.Length == Rank ? Axes : null);
        }

        /// <summary>Sum over an axis (rank − 1 result), or over everything when <paramref name="axis"/> is null.</summary>
        public Tensor Sum(int? axis = null) => Reduce(axis, xs => xs.Sum());
        public Tensor Mean(int? axis = null) => Reduce(axis, xs => xs.Average());
        public Tensor Max(int? axis = null) => Reduce(axis, xs => xs.Max());
        public Tensor Min(int? axis = null) => Reduce(axis, xs => xs.Min());

        private Tensor Reduce(int? axis, Func<IEnumerable<double>, double> f)
        {
            if (axis == null) return new Tensor(Array.Empty<int>(), new[] { f(_data) }, Float(DType));
            int a = axis.Value < 0 ? axis.Value + Rank : axis.Value;                  // -1 = last axis, as in NumPy
            if (a < 0 || a >= Rank) throw new ArgumentOutOfRangeException(nameof(axis), $"Axis {axis} is out of range for rank {Rank}.");
            int outer = Shape.Take(a).Aggregate(1, (x, y) => x * y), n = Shape[a], inner = Shape.Skip(a + 1).Aggregate(1, (x, y) => x * y);
            var data = new double[outer * inner];
            for (int o = 0; o < outer; o++)
                for (int i = 0; i < inner; i++) data[o * inner + i] = f(Enumerable.Range(0, n).Select(j => _data[(o * n + j) * inner + i]));
            return new Tensor(Shape.Where((_, d) => d != a).ToArray(), data, Float(DType), Axes?.Where((_, d) => d != a).ToList());
        }

        private static string Float(string dtype) => dtype.StartsWith("int") ? "float64" : dtype;

        public Tensor Map(Func<double, double> f) { var d = _data.Select(f).ToArray(); return new Tensor(Shape.ToArray(), d, Keep(DType, d), Axes); }

        /// <summary>Integer dtypes survive an operation only while every value stays integral; otherwise the result is float64 (no silent truncation).</summary>
        private static string Keep(string dtype, double[] data) => dtype.StartsWith("int") && data.Any(v => v != Math.Floor(v) || double.IsInfinity(v)) ? "float64" : dtype;

        /// <summary>Element-wise with broadcasting of scalars (rank-0) and equal shapes.</summary>
        public static Tensor Zip(Tensor a, Tensor b, Func<double, double, double> f)
        {
            if (b.Rank == 0) return a.Map(x => f(x, b._data[0]));
            if (a.Rank == 0) return b.Map(x => f(a._data[0], x));
            if (!a.Shape.SequenceEqual(b.Shape)) throw new ArgumentException($"Shapes [{string.Join(",", a.Shape)}] and [{string.Join(",", b.Shape)}] differ.");
            var d = a._data.Zip(b._data, f).ToArray();
            return new Tensor(a.Shape.ToArray(), d, Keep(a.DType == b.DType ? a.DType : "float64", d), a.Axes);
        }

        public static Tensor operator +(Tensor a, Tensor b) => Zip(a, b, (x, y) => x + y);
        public static Tensor operator -(Tensor a, Tensor b) => Zip(a, b, (x, y) => x - y);
        public static Tensor operator *(Tensor a, Tensor b) => Zip(a, b, (x, y) => x * y);

        public Tensor MatMul(Tensor b)
        {
            if (Rank != 2 || b.Rank != 2 || Shape[1] != b.Shape[0]) throw new ArgumentException("matmul needs [n,k] x [k,m].");
            int n = Shape[0], k = Shape[1], m = b.Shape[1];
            var d = new double[n * m];
            for (int i = 0; i < n; i++) for (int j = 0; j < m; j++) { double s = 0; for (int x = 0; x < k; x++) s += _data[i * k + x] * b._data[x * m + j]; d[i * m + j] = s; }
            return new Tensor(new[] { n, m }, d, "float64");
        }

        public Tensor Transpose()
        {
            if (Rank != 2) throw new InvalidOperationException("transpose needs a matrix.");
            int r = Shape[0], c = Shape[1];
            var d = new double[Size];
            for (int i = 0; i < r; i++) for (int j = 0; j < c; j++) d[j * r + i] = _data[i * c + j];
            return new Tensor(new[] { c, r }, d, DType, Axes?.Reverse().ToList());
        }

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("shape", JsonNode.Array(Shape.Select(s => JsonNode.From((long)s)))).Set("dtype", DType)
                .Set("data", JsonNode.Array(_data.Select(v => DType.StartsWith("int") ? JsonNode.From((long)v) : JsonNode.From(v))));
            if (Axes != null) o.Set("axes", JsonNode.Array(Axes.Select(JsonNode.From)));
            return o;
        }

        public static Tensor FromJson(JsonNode n)
            => new Tensor(n.Required("shape").Items.Select(i => (int)i.AsInt64()).ToArray(), n.Required("data").Items.Select(i => i.AsDouble()).ToArray(),
                n.GetString("dtype", "float64"), n["axes"]?.Items.Select(i => i.AsString()).ToList());

        public bool Equals(Tensor o) => o != null && DType == o.DType && Shape.SequenceEqual(o.Shape) && _data.SequenceEqual(o._data);
        public override bool Equals(object obj) => obj is Tensor t && Equals(t);
        public override int GetHashCode() => HashCode.Combine(DType, Size, Size > 0 ? _data[0] : 0);
        public override string ToString() => $"tensor<{DType}>[{string.Join(",", Shape)}]";
    }

    /// <summary>The built-in <c>tensor</c> type (<c>DataType.Extension("tensor")</c>).</summary>
    public sealed class TensorTypeProvider : IDataTypeProvider
    {
        public static readonly DataType Type = DataType.Extension("tensor");
        public string Name => "tensor";
        public string Version => "1.0.0";

        public bool TryNormalize(object value, out object result, out string error)
        {
            error = null;
            switch (value)
            {
                case Tensor t: result = t; return true;
                case double[] d: result = Tensor.Of(d); return true;
                case double[,] m: result = Tensor.Matrix(m); return true;
                default: result = null; error = $"{value?.GetType().Name ?? "null"} is not a tensor."; return false;
            }
        }

        public JsonNode ToJson(object value) => ((Tensor)value).ToJson();
        public object FromJson(JsonNode node) => Tensor.FromJson(node);

        internal static void RegisterFunctions(FunctionRegistry r)
        {
            bool T(DataType t) => (t.Kind == DataTypeKind.Extension && t.ExtensionName == "tensor") || t.Kind == DataTypeKind.Null;
            bool N(DataType t) => t.IsNumeric || t.Kind == DataTypeKind.Null;
            Tensor X(object o) => (Tensor)o;
            r.Register(new ModelFunction("tensor_get", t => (DataType.Float64, t.Count >= 2 && T(t[0]) && t.Skip(1).All(N) ? null : "tensor_get(tensor, i[, j …])"),
                a => X(a[0])[a.Skip(1).Select(i => (int)TypeRules.ToDouble(i)).ToArray()]));
            r.Register(new ModelFunction("tensor_size", t => (DataType.Int64, t.Count == 1 && T(t[0]) ? null : "tensor_size(tensor)"), a => (long)X(a[0]).Size));
            r.Register(new ModelFunction("tensor_rank", t => (DataType.Int64, t.Count == 1 && T(t[0]) ? null : "tensor_rank(tensor)"), a => (long)X(a[0]).Rank));
            r.Register(new ModelFunction("tensor_dim", t => (DataType.Int64, t.Count == 2 && T(t[0]) && N(t[1]) ? null : "tensor_dim(tensor, axis)"), a => (long)X(a[0]).Shape[(int)TypeRules.ToDouble(a[1])]));
            r.Register(new ModelFunction("tensor_sum", t => (DataType.Float64, t.Count == 1 && T(t[0]) ? null : "tensor_sum(tensor)"), a => X(a[0]).Values.Sum()));
            r.Register(new ModelFunction("tensor_mean", t => (DataType.Float64, t.Count == 1 && T(t[0]) ? null : "tensor_mean(tensor)"), a => X(a[0]).Values.Average()));
            r.Register(new ModelFunction("tensor_slice", t => (Type, t.Count == 4 && T(t[0]) && N(t[1]) && N(t[2]) && N(t[3]) ? null : "tensor_slice(tensor, axis, start, end)"),
                a => X(a[0]).Slice((int)TypeRules.ToDouble(a[1]), (int)TypeRules.ToDouble(a[2]), (int)TypeRules.ToDouble(a[3]))));
            r.Register(new ModelFunction("tensor_scale", t => (Type, t.Count == 2 && T(t[0]) && N(t[1]) ? null : "tensor_scale(tensor, factor)"), a => X(a[0]).Map(v => v * TypeRules.ToDouble(a[1]))));
        }
    }
}
