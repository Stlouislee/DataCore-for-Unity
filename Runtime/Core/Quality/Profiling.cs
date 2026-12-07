using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AroAro.DataCore.Model;
using AroAro.DataCore.Models;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Quality
{
    using Query = AroAro.DataCore.Plan.Query;

    public sealed class ProfileOptions
    {
        /// <summary>Profile a random sample of this many rows (estimates, flagged as such); null profiles every row (exact).</summary>
        public int? SampleSize { get; set; }
        public int Seed { get; set; } = 1;
        public int HistogramBins { get; set; } = 10;
        public int TopValues { get; set; } = 10;
        internal string Key => $"{SampleSize}|{Seed}|{HistogramBins}|{TopValues}";
    }

    /// <summary>One field's profile: common counts plus kind-specific metrics (SPEC §13.1).</summary>
    public sealed class FieldProfile
    {
        internal FieldProfile(string name, DataType type, string kind) { Name = name; Type = type; Kind = kind; }
        public string Name { get; }
        public DataType Type { get; }

        /// <summary><c>numeric</c>, <c>categorical</c>, <c>text</c>, <c>temporal</c>, <c>spatial</c> or <c>other</c>.</summary>
        public string Kind { get; }
        public long Count { get; internal set; }
        public long Missing { get; internal set; }
        public double MissingRate => Count == 0 ? 0 : (double)Missing / Count;
        public long Distinct { get; internal set; }
        /// <summary>No repeated value among the profiled rows (for a sampled profile: within the sample only).</summary>
        public bool IsUnique { get; internal set; }

        /// <summary>Kind-specific metrics: mean, quantiles, histogram, outliers; top values; lengths, patterns; range, interval, gaps; bounds, crs …</summary>
        public Dictionary<string, object> Metrics { get; } = new Dictionary<string, object>(StringComparer.Ordinal);

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("name", Name).Set("type", Type.ToString()).Set("kind", Kind).Set("count", Count).Set("missing", Missing)
                .Set("missing_rate", JsonNode.From(MissingRate)).Set("distinct", Distinct).Set("unique", IsUnique);
            var m = JsonNode.Object();
            foreach (var kv in Metrics.OrderBy(k => k.Key, StringComparer.Ordinal)) m.Set(kv.Key, Provenance.LineageStore.ValueJson(kv.Value is Geometry g ? g.ToWkt() : kv.Value));
            return o.Set("metrics", m);
        }
    }

    /// <summary>A dataset's profile (SPEC §4 DataProfile, §13.1), for one version.</summary>
    public sealed class DataProfile
    {
        internal DataProfile(string dataset, long version, bool exact, int profiledRows, long totalRows)
        {
            Dataset = dataset; Version = version; IsExact = exact; ProfiledRows = profiledRows; TotalRows = totalRows; ComputedAt = DateTimeOffset.UtcNow;
        }

        public string Dataset { get; }
        public long Version { get; }

        /// <summary>False when computed from a sample: counts are scaled estimates (SPEC §13.1 精确统计与采样估算明确区分).</summary>
        public bool IsExact { get; }
        public int ProfiledRows { get; }
        public long TotalRows { get; }
        public long EstimatedBytes { get; internal set; }
        public DateTimeOffset ComputedAt { get; }
        public DateTimeOffset? LastModified { get; internal set; }
        public List<FieldProfile> Fields { get; } = new List<FieldProfile>();

        /// <summary>Graph metrics (nodes, edges, degree distribution, components) for graph datasets.</summary>
        public Dictionary<string, object> Graph { get; } = new Dictionary<string, object>(StringComparer.Ordinal);

        public FieldProfile this[string field] => Fields.FirstOrDefault(f => f.Name == field);

        public JsonNode ToJson()
        {
            var g = JsonNode.Object();
            foreach (var kv in Graph) g.Set(kv.Key, Provenance.LineageStore.ValueJson(kv.Value));
            return JsonNode.Object().Set("dataset", Dataset).Set("version", Version).Set("exact", IsExact).Set("profiled_rows", (long)ProfiledRows)
                .Set("total_rows", TotalRows).Set("estimated_bytes", EstimatedBytes).Set("computed_at", ComputedAt.ToString("o"))
                .SetIf("last_modified", LastModified?.ToString("o")).Set("fields", JsonNode.Array(Fields.Select(f => f.ToJson()))).Set("graph", g);
        }
    }

    /// <summary>Adds metrics to field profiles (SPEC §20 <c>IDataProfiler</c>).</summary>
    public interface IDataProfiler
    {
        string Name { get; }
        bool Applies(Field field);
        IReadOnlyDictionary<string, object> Profile(Field field, IReadOnlyList<object> values);
    }

    /// <summary>
    /// Profiles of a context's datasets, computed on demand and kept per dataset version (a profile is
    /// recomputed only after the data changed).
    /// </summary>
    public sealed class ProfileStore
    {
        private readonly DataContext _context;
        private readonly Dictionary<string, DataProfile> _cache = new Dictionary<string, DataProfile>(StringComparer.Ordinal);

        internal ProfileStore(DataContext context) { _context = context; }

        public void Register(IDataProfiler profiler)
            => _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Profiler, profiler.Name, "1.0.0"), profiler);

        public DataProfile Get(string dataset, ProfileOptions options = null)
        {
            options ??= new ProfileOptions();
            var d = _context.Datasets[dataset];
            _context.Security.Demand(Security.DataAction.Read, "dataset", d.Name);
            string key = d.Id + "|" + options.Key;
            DataProfile p;
            lock (_cache) _cache.TryGetValue(key, out p);
            if (p == null || p.Version != d.Version)
            {
                p = Compute(d, options);
                lock (_cache) _cache[key] = p;
            }
            // Statistics describe the values: sensitive fields the caller may not read show counts only (SPEC §19).
            var schema = d is DataTable t ? t.Schema : ((DataGraph)d).NodeSchema;
            var masked = _context.Security.MaskedFields(d.Name, schema);
            return masked.Count == 0 ? p : Redact(p, masked);
        }

        private static DataProfile Redact(DataProfile p, HashSet<string> masked)
        {
            var r = new DataProfile(p.Dataset, p.Version, p.IsExact, p.ProfiledRows, p.TotalRows) { EstimatedBytes = p.EstimatedBytes, LastModified = p.LastModified };
            foreach (var kv in p.Graph) r.Graph[kv.Key] = kv.Value;
            foreach (var f in p.Fields)
            {
                if (!masked.Contains(f.Name)) { r.Fields.Add(f); continue; }
                var h = new FieldProfile(f.Name, f.Type, f.Kind) { Count = f.Count, Missing = f.Missing };
                h.Metrics["masked"] = true;
                r.Fields.Add(h);
            }
            return r;
        }

        private DataProfile Compute(Dataset d, ProfileOptions o)
        {
            if (d is DataGraph g) return ProfileGraph(g, o);
            var t = (DataTable)d;
            var snap = t.Snapshot();
            var all = snap.Records.ToList();
            bool exact = !o.SampleSize.HasValue || o.SampleSize.Value >= all.Count;
            var rows = exact ? all : Sample(all, o.SampleSize.Value, o.Seed);
            var p = new DataProfile(t.Name, snap.Version, exact, rows.Count, all.Count) { LastModified = d.LastModified };
            p.EstimatedBytes = all.Count * (24L + t.Schema.Fields.Count * 16L);
            double scale = exact || rows.Count == 0 ? 1 : (double)all.Count / rows.Count;
            var profilers = _context.Extensions.For(ExtensionPoints.Profiler).Select(e => e.Instance).OfType<IDataProfiler>().ToList();
            foreach (var f in t.Schema.Fields)
            {
                var values = rows.Select(r => r[f.Name]).ToList();
                var fp = ProfileField(f, values, o, scale);
                foreach (var pr in profilers.Where(x => x.Applies(f)))
                    foreach (var kv in pr.Profile(f, values)) fp.Metrics[pr.Name + "." + kv.Key] = kv.Value;
                p.Fields.Add(fp);
            }
            return p;
        }

        private static List<DataRecord> Sample(List<DataRecord> all, int n, int seed)
        {
            var rng = new Random(seed);
            var res = all.Take(n).ToList();   // reservoir sampling
            for (int i = n; i < all.Count; i++) { int j = rng.Next(i + 1); if (j < n) res[j] = all[i]; }
            return res;
        }

        internal static FieldProfile ProfileField(Field f, IReadOnlyList<object> values, ProfileOptions o, double scale = 1)
        {
            string kind = f.Type.IsNumeric ? "numeric" : f.Type.Kind == DataTypeKind.Categorical || f.Type.Kind == DataTypeKind.Bool ? "categorical"
                : f.Type.Kind == DataTypeKind.Timestamp || f.Type.Kind == DataTypeKind.Date ? "temporal"
                : f.Type.Kind == DataTypeKind.Geometry || f.Type.Kind == DataTypeKind.Coordinate ? "spatial" : f.Type.IsText ? "text" : "other";
            var fp = new FieldProfile(f.Name, f.Type, kind);
            var present = values.Where(v => v != null).ToList();
            fp.Count = (long)Math.Round(values.Count * scale);
            fp.Missing = (long)Math.Round((values.Count - present.Count) * scale);
            var distinct = present.Distinct(ValueEqualityComparer.Instance).Count();
            fp.Distinct = scale == 1 ? distinct : (long)Math.Round(EstimateDistinct(present, values.Count * scale));
            fp.IsUnique = present.Count > 0 && distinct == present.Count;
            switch (kind)
            {
                case "numeric": Numeric(fp, present.Select(TypeRules.ToDouble).Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList(), o); break;
                case "categorical": Top(fp, present, o, scale); break;
                case "text":
                    var lens = present.Select(v => ((string)v).Length).ToList();
                    if (lens.Count > 0) { fp.Metrics["min_length"] = (long)lens.Min(); fp.Metrics["max_length"] = (long)lens.Max(); fp.Metrics["mean_length"] = lens.Average(); }
                    fp.Metrics["empty"] = (long)lens.Count(l => l == 0);
                    var shapes = present.GroupBy(v => Shape((string)v)).OrderByDescending(g => g.Count()).Take(o.TopValues).ToList();
                    fp.Metrics["patterns"] = shapes.Select(g => (object)$"{g.Key} ({g.Count()})").ToList();
                    if (distinct <= Math.Max(20, present.Count / 10)) Top(fp, present, o, scale);
                    break;
                case "temporal":
                    // Timestamps and dates (dates as UTC midnight); min/max keep the field's own type.
                    var timed = present.Select(v => (V: v, T: v is DateTimeOffset d ? d : v is DcDate dd ? new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(dd.DaysSinceEpoch)
                        : v is DateTime dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : (DateTimeOffset?)null)).Where(x => x.T.HasValue).OrderBy(x => x.T.Value).ToList();
                    var ts = timed.Select(x => x.T.Value).ToList();
                    if (ts.Count > 0) { fp.Metrics["min"] = timed[0].V; fp.Metrics["max"] = timed[timed.Count - 1].V; fp.Metrics["span_seconds"] = (ts[ts.Count - 1] - ts[0]).TotalSeconds; }
                    if (ts.Count > 2)
                    {
                        var gaps = ts.Zip(ts.Skip(1), (a, b) => (b - a).TotalSeconds).ToList();
                        double med = DomainMedian(gaps);
                        fp.Metrics["median_interval_seconds"] = med;
                        var missing = gaps.Select((g, i) => (g, i)).Where(x => med > 0 && x.g > 2 * med).ToList();
                        fp.Metrics["gaps"] = (long)missing.Count;
                        if (missing.Count > 0)
                        {
                            var big = missing.OrderByDescending(x => x.g).First();
                            fp.Metrics["largest_gap_from"] = timed[big.i].V; fp.Metrics["largest_gap_to"] = timed[big.i + 1].V;
                        }
                    }
                    break;
                case "spatial":
                    var geos = present.Select(v => v as Geometry ?? (v is Coordinate c ? Geometry.Point(c) : null)).Where(g => g != null).ToList();
                    if (geos.Count > 0)
                    {
                        var b = geos.Select(g => g.Bounds).Aggregate((x, y) => x.Union(y));
                        fp.Metrics["bounds"] = b.ToString();
                        fp.Metrics["crs"] = geos.Select(g => g.Crs ?? f.Crs ?? "(unspecified)").Distinct().Count() == 1 ? (object)(geos[0].Crs ?? f.Crs ?? "(unspecified)") : "mixed";
                        fp.Metrics["geometry_types"] = geos.Select(g => g.Kind.ToString()).Distinct().Cast<object>().ToList();
                        // Coverage: share of a 10×10 grid over the bounds that holds at least one feature.
                        double w = Math.Max(1e-12, b.MaxX - b.MinX), h = Math.Max(1e-12, b.MaxY - b.MinY);
                        var cells = geos.Select(g => SpatialOps.Centroid(g)).Select(c => ((int)Math.Min(9, (c.X - b.MinX) / w * 10), (int)Math.Min(9, (c.Y - b.MinY) / h * 10))).Distinct().Count();
                        fp.Metrics["coverage"] = cells / 100.0;
                    }
                    break;
            }
            return fp;
        }

        private static double DomainMedian(List<double> xs) { var s = xs.OrderBy(x => x).ToList(); return s.Count == 0 ? 0 : s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2; }

        /// <summary>
        /// Distinct count of the population from a sample: the GEE estimator (Charikar et al. 2000) —
        /// values seen once stand for √(N/n) values each, values seen more often for themselves. A field
        /// with few, repeated values is not inflated.
        /// </summary>
        private static double EstimateDistinct(List<object> sample, double population)
        {
            if (sample.Count == 0) return 0;
            var freq = sample.GroupBy(v => v, ValueEqualityComparer.Instance).Select(g => g.Count()).ToList();
            int f1 = freq.Count(c => c == 1), more = freq.Count(c => c > 1);
            return Math.Min(population, Math.Sqrt(population / sample.Count) * f1 + more);
        }

        private static void Numeric(FieldProfile fp, List<double> xs, ProfileOptions o)
        {
            if (xs.Count == 0) return;
            double Q(double q) { double h = (xs.Count - 1) * q; int lo = (int)Math.Floor(h); return lo + 1 < xs.Count ? xs[lo] + (h - lo) * (xs[lo + 1] - xs[lo]) : xs[lo]; }
            double mean = xs.Average();
            fp.Metrics["min"] = xs[0]; fp.Metrics["max"] = xs[xs.Count - 1]; fp.Metrics["mean"] = mean;
            fp.Metrics["std"] = xs.Count > 1 ? Math.Sqrt(xs.Sum(x => (x - mean) * (x - mean)) / (xs.Count - 1)) : 0.0;
            double q1 = Q(0.25), q3 = Q(0.75);
            fp.Metrics["q1"] = q1; fp.Metrics["median"] = Q(0.5); fp.Metrics["q3"] = q3;
            double iqr = q3 - q1;
            fp.Metrics["outliers"] = (long)xs.Count(x => x < q1 - 1.5 * iqr || x > q3 + 1.5 * iqr);
            int bins = Math.Max(1, o.HistogramBins);
            double width = (xs[xs.Count - 1] - xs[0]) / bins;
            var hist = new long[bins];
            foreach (var x in xs) hist[width == 0 ? 0 : Math.Min(bins - 1, (int)((x - xs[0]) / width))]++;
            fp.Metrics["histogram"] = hist.Select(h => (object)h).ToList();
        }

        private static void Top(FieldProfile fp, List<object> present, ProfileOptions o, double scale)
        {
            var groups = present.GroupBy(v => DataValues.ToCanonicalString(v)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(o.TopValues).ToList();
            fp.Metrics["top_values"] = groups.Select(g => (object)$"{g.Key}: {Math.Round(g.Count() * scale)}").ToList();
            fp.Metrics["cardinality"] = (long)present.Distinct(ValueEqualityComparer.Instance).Count();
        }

        /// <summary>Character classes: letters → A/a, digits → 9, others kept; runs collapsed (<c>AB-1234</c> → <c>A-9</c>).</summary>
        internal static string Shape(string s)
        {
            var sb = new StringBuilder();
            foreach (var ch in s)
            {
                char c = char.IsUpper(ch) ? 'A' : char.IsLower(ch) ? 'a' : char.IsDigit(ch) ? '9' : ch;
                if (sb.Length == 0 || sb[sb.Length - 1] != c || !(c == 'A' || c == 'a' || c == '9')) sb.Append(c);
            }
            return sb.ToString();
        }

        private DataProfile ProfileGraph(DataGraph g, ProfileOptions o)
        {
            var snap = g.Snapshot();
            var nodes = snap.Nodes.ToList();
            var edges = snap.Edges.ToList();
            var p = new DataProfile(g.Name, g.Version, true, nodes.Count, nodes.Count) { LastModified = g.LastModified, EstimatedBytes = (nodes.Count + edges.Count) * 96L };
            foreach (var f in g.NodeSchema.Fields) p.Fields.Add(ProfileField(f, nodes.Select(n => n[f.Name]).ToList(), o));
            var key = g.NodeKeyField;
            var degree = nodes.ToDictionary(n => DataValues.ToCanonicalString(n[key]), _ => 0L, StringComparer.Ordinal);
            foreach (var e in edges)
            {
                foreach (var end in new[] { DataGraph.EdgeFromField, DataGraph.EdgeToField })
                {
                    var id = DataValues.ToCanonicalString(e[end]);
                    if (degree.ContainsKey(id)) degree[id]++;
                }
            }
            p.Graph["nodes"] = (long)nodes.Count; p.Graph["edges"] = (long)edges.Count;
            p.Graph["density"] = nodes.Count < 2 ? 0.0 : edges.Count / ((double)nodes.Count * (nodes.Count - 1));
            if (degree.Count > 0)
            {
                p.Graph["min_degree"] = degree.Values.Min(); p.Graph["max_degree"] = degree.Values.Max(); p.Graph["mean_degree"] = degree.Values.Average();
                p.Graph["degree_histogram"] = degree.Values.GroupBy(d => d).OrderBy(x => x.Key).Select(x => (object)$"{x.Key}: {x.Count()}").ToList();
                p.Graph["isolated"] = (long)degree.Values.Count(d => d == 0);
            }
            // Weakly connected components.
            var parent = degree.Keys.ToDictionary(k => k, k => k, StringComparer.Ordinal);
            string Find(string x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            foreach (var e in edges)
            {
                string a = DataValues.ToCanonicalString(e[DataGraph.EdgeFromField]), b = DataValues.ToCanonicalString(e[DataGraph.EdgeToField]);
                if (parent.ContainsKey(a) && parent.ContainsKey(b)) parent[Find(a)] = Find(b);
            }
            p.Graph["components"] = (long)parent.Keys.Select(Find).Distinct().Count();
            return p;
        }
    }
}
