using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Models
{
    using Query = AroAro.DataCore.Plan.Query;

    /// <summary>A scalar function from a resolver and an implementation (nulls in → null out unless told otherwise).</summary>
    internal sealed class ModelFunction : IScalarFunction
    {
        private readonly Func<IReadOnlyList<DataType>, (DataType Result, string Error)> _resolve;
        private readonly Func<IReadOnlyList<object>, object> _invoke;
        private readonly bool _nullIn;

        public ModelFunction(string name, Func<IReadOnlyList<DataType>, (DataType, string)> resolve, Func<IReadOnlyList<object>, object> invoke, bool nullIn = true, bool deterministic = true)
        {
            Name = name; _resolve = resolve; _invoke = invoke; _nullIn = nullIn; IsDeterministic = deterministic;
        }

        public string Name { get; }
        public bool IsDeterministic { get; }

        public bool TryResolve(IReadOnlyList<DataType> t, out DataType result, out string error)
        {
            (result, error) = _resolve(t);
            return error == null;
        }

        public object Invoke(IReadOnlyList<object> args) => _nullIn && args.Any(a => a == null) ? null : _invoke(args);
    }

    internal static class ModelFunctions
    {
        private static bool Geo(DataType t) => t.Kind == DataTypeKind.Geometry || t.Kind == DataTypeKind.Null;
        private static bool Num(DataType t) => t.IsNumeric || t.Kind == DataTypeKind.Null;
        private static bool Text(DataType t) => t.IsText || t.Kind == DataTypeKind.Null;
        private static bool Vec(DataType t) => (t.Kind == DataTypeKind.List && t.Element.IsNumeric) || t.Kind == DataTypeKind.Null;

        private static Func<IReadOnlyList<DataType>, (DataType, string)> Sig(DataType result, string usage, params Func<DataType, bool>[] args)
            => t => (result, t.Count == args.Length && t.Zip(args, (x, f) => f(x)).All(b => b) ? null : usage);

        private static Geometry G(object o) => (Geometry)o;
        private static double D(object o) => TypeRules.ToDouble(o);

        public static void Register(FunctionRegistry r)
        {
            // ── Spatial (SPEC §7.1 空间) ──
            r.Register(new ModelFunction("st_point", t => (DataType.Geometry, (t.Count == 2 || t.Count == 3) && Num(t[0]) && Num(t[1]) && (t.Count == 2 || Text(t[2])) ? null : "st_point(x, y[, crs])"),
                a => Geometry.Point(D(a[0]), D(a[1]), a.Count > 2 ? (string)a[2] : null)));
            r.Register(new ModelFunction("st_geomfromgeojson", Sig(DataType.Geometry, "st_geomfromgeojson(text)", Text), a => Geometry.FromGeoJson(JsonNode.Parse((string)a[0]))));
            r.Register(new ModelFunction("st_asgeojson", Sig(DataType.String, "st_asgeojson(geometry)", Geo), a => G(a[0]).ToGeoJson().ToJson()));
            r.Register(new ModelFunction("st_astext", Sig(DataType.String, "st_astext(geometry)", Geo), a => G(a[0]).ToWkt()));
            r.Register(new ModelFunction("st_x", Sig(DataType.Float64, "st_x(point)", Geo), a => G(a[0]).X));
            r.Register(new ModelFunction("st_y", Sig(DataType.Float64, "st_y(point)", Geo), a => G(a[0]).Y));
            r.Register(new ModelFunction("st_crs", Sig(DataType.String, "st_crs(geometry)", Geo), a => G(a[0]).Crs));
            r.Register(new ModelFunction("st_setcrs", Sig(DataType.Geometry, "st_setcrs(geometry, crs)", Geo, Text), a => G(a[0]).WithCrs((string)a[1])));
            r.Register(new ModelFunction("st_transform", Sig(DataType.Geometry, "st_transform(geometry, crs)", Geo, Text), a => CrsTransforms.Transform(G(a[0]), (string)a[1])));
            r.Register(new ModelFunction("st_distance", Sig(DataType.Float64, "st_distance(a, b) — metres for EPSG:4326, CRS units otherwise", Geo, Geo), a => SpatialOps.Distance(G(a[0]), G(a[1]))));
            r.Register(new ModelFunction("st_intersects", Sig(DataType.Bool, "st_intersects(a, b)", Geo, Geo), a => SpatialOps.Intersects(G(a[0]), G(a[1]))));
            r.Register(new ModelFunction("st_within", Sig(DataType.Bool, "st_within(a, b)", Geo, Geo), a => SpatialOps.Within(G(a[0]), G(a[1]))));
            r.Register(new ModelFunction("st_contains", Sig(DataType.Bool, "st_contains(a, b)", Geo, Geo), a => SpatialOps.Within(G(a[1]), G(a[0]))));
            r.Register(new ModelFunction("st_dwithin", Sig(DataType.Bool, "st_dwithin(a, b, distance)", Geo, Geo, Num), a => SpatialOps.Distance(G(a[0]), G(a[1])) <= D(a[2])));
            r.Register(new ModelFunction("st_area", Sig(DataType.Float64, "st_area(geometry)", Geo), a => SpatialOps.Area(G(a[0]))));
            r.Register(new ModelFunction("st_length", Sig(DataType.Float64, "st_length(geometry)", Geo), a => SpatialOps.Length(G(a[0]))));
            r.Register(new ModelFunction("st_centroid", Sig(DataType.Geometry, "st_centroid(geometry)", Geo), a => Geometry.Point(SpatialOps.Centroid(G(a[0])), G(a[0]).Crs)));
            r.Register(new ModelFunction("st_bounds", Sig(DataType.Geometry, "st_bounds(geometry)", Geo), a => G(a[0]).Bounds.ToPolygon(G(a[0]).Crs)));
            r.Register(new ModelFunction("st_makebox", t => (DataType.Geometry, (t.Count == 4 || t.Count == 5) && t.Take(4).All(Num) && (t.Count == 4 || Text(t[4])) ? null : "st_makebox(minx, miny, maxx, maxy[, crs])"),
                a => new Bounds(D(a[0]), D(a[1]), D(a[2]), D(a[3])).ToPolygon(a.Count > 4 ? (string)a[4] : null)));

            // ── Vectors (SPEC §7.1 向量) ──
            r.Register(new ModelFunction("dot_product", Sig(DataType.Float64, "dot_product(list<number>, list<number>)", Vec, Vec), a => Pair(a, (x, y) => x.Zip(y, (p, q) => p * q).Sum())));
            r.Register(new ModelFunction("cosine_similarity", Sig(DataType.Float64, "cosine_similarity(list<number>, list<number>)", Vec, Vec), a => Pair(a, (x, y) =>
            {
                double d = x.Zip(y, (p, q) => p * q).Sum(), nx = Math.Sqrt(x.Sum(v => v * v)), ny = Math.Sqrt(y.Sum(v => v * v));
                return nx == 0 || ny == 0 ? (object)null : d / (nx * ny);
            })));
            r.Register(new ModelFunction("l2_distance", Sig(DataType.Float64, "l2_distance(list<number>, list<number>)", Vec, Vec), a => Pair(a, (x, y) => Math.Sqrt(x.Zip(y, (p, q) => (p - q) * (p - q)).Sum()))));

            // ── Documents (SPEC §7.1 文档) ──
            r.Register(new ModelFunction("json_get", Sig(DataType.String, "json_get(json text, path) — path like $.a.b[0]", Text, Text), a => JsonPath.Get((string)a[0], (string)a[1]) is JsonNode n ? (n.Kind == JsonKind.String ? n.AsString() : n.IsNull ? null : n.ToJson()) : null));
            r.Register(new ModelFunction("json_number", Sig(DataType.Float64, "json_number(json text, path)", Text, Text), a => JsonPath.Get((string)a[0], (string)a[1]) is JsonNode n && n.Kind == JsonKind.Number ? n.AsDouble() : (object)null));
            r.Register(new ModelFunction("json_length", t => (DataType.Int64, (t.Count == 1 || t.Count == 2) && t.All(Text) ? null : "json_length(json text[, path])"),
                a => JsonPath.Get((string)a[0], a.Count > 1 ? (string)a[1] ?? "$" : "$") is JsonNode n
                    ? (n.Kind == JsonKind.Array ? (long)n.Items.Count : n.Kind == JsonKind.Object ? (long)n.Members.Count : (object)null) : null));   // invalid JSON → null, like json_get
            r.Register(new ModelFunction("text_match", Sig(DataType.Bool, "text_match(text, query) — every query word occurs (case-insensitive)", Text, Text), a => TextSearch.Score((string)a[0], (string)a[1]) >= 1));
            r.Register(new ModelFunction("text_score", Sig(DataType.Float64, "text_score(text, query) — share of query words found, weighted by frequency", Text, Text), a => TextSearch.Score((string)a[0], (string)a[1])));
        }

        private static object Pair(IReadOnlyList<object> a, Func<double[], double[], object> f)
        {
            var x = ((IEnumerable<object>)a[0]).Select(D).ToArray();
            var y = ((IEnumerable<object>)a[1]).Select(D).ToArray();
            if (x.Length != y.Length) throw new QueryExecutionException($"Vectors differ in length ({x.Length} and {y.Length}).");
            return f(x, y);
        }
    }

    /// <summary>JSON paths: <c>$.a.b[0]</c> or <c>a.b.0</c>.</summary>
    public static class JsonPath
    {
        public static JsonNode Get(string json, string path)
        {
            JsonNode n;
            try { n = JsonNode.Parse(json); } catch (FormatException) { return null; }
            return Get(n, path);
        }

        public static JsonNode Get(JsonNode n, string path)
        {
            foreach (var step in Steps(path))
            {
                if (n == null) return null;
                if (n.Kind == JsonKind.Array && int.TryParse(step, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) n = i >= 0 && i < n.Items.Count ? n.Items[i] : null;
                else if (n.Kind == JsonKind.Object) n = n[step];
                else return null;
            }
            return n;
        }

        internal static IEnumerable<string> Steps(string path)
        {
            var p = (path ?? "").Trim();
            if (p.StartsWith("$")) p = p.Substring(1);
            foreach (var part in p.Replace("[", ".").Replace("]", "").Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries)) yield return part.Trim('\'', '"');
        }
    }

    /// <summary>Simple text retrieval: case-insensitive word matching.</summary>
    public static class TextSearch
    {
        /// <summary>
        /// Lower-cased words split at anything that is not a letter or digit; runs of CJK characters (no
        /// spaces between words) become overlapping two-character tokens, so "数据平台" matches "数据".
        /// </summary>
        public static IReadOnlyList<string> Words(string text)
        {
            var words = new List<string>();
            var t = (text ?? "").ToLowerInvariant();
            int i = 0;
            while (i < t.Length)
            {
                if (!char.IsLetterOrDigit(t[i])) { i++; continue; }
                int start = i;
                bool cjk = IsCjk(t[i]);
                while (i < t.Length && char.IsLetterOrDigit(t[i]) && IsCjk(t[i]) == cjk) i++;
                if (!cjk) { words.Add(t.Substring(start, i - start)); continue; }
                if (i - start == 1) words.Add(t.Substring(start, 1));
                for (int k = start; k + 1 < i; k++) words.Add(t.Substring(k, 2));
            }
            return words;
        }

        private static bool IsCjk(char c) => (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) || (c >= 0x3040 && c <= 0x30FF) || (c >= 0xAC00 && c <= 0xD7AF) || (c >= 0xF900 && c <= 0xFAFF);

        /// <summary>1 + log(1 + matches) when every query word occurs, otherwise the share of query words found (&lt; 1).</summary>
        public static double Score(string text, string query)
        {
            var words = Words(text);
            var q = Words(query).Distinct().ToList();
            if (q.Count == 0) return 0;
            int found = q.Count(w => words.Contains(w));
            if (found < q.Count) return (double)found / q.Count;
            return 1 + Math.Log(1 + words.Count(q.Contains));
        }
    }
}
