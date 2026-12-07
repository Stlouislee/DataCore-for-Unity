using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Models;
using AroAro.DataCore.Plan;
using static AroAro.DataCore.Compute.BuiltInOperators;

namespace AroAro.DataCore.Compute
{
    /// <summary>Time series, spatial, document, cross-model, machine learning and optimization operators (SPEC §7.3).</summary>
    internal static class DomainOperators
    {
        public static IEnumerable<IDataOperator> All() => new IDataOperator[]
        {
            new Smooth(), new Trend(), new AnomalyDetect(), new Forecast(), new AsOfJoin(),
            new SpatialCluster(), new GridAggregate(), new Nearest(),
            new FlattenJson(), new TableToGraph(), new GraphToTable(),
            new KMeans(), new LogisticRegression(), new Predict(), new Embed(), new LinearProgramOperator()
        };

        private static OperatorParameter P(string name, DataType type, string description, bool required = false, object def = null, params object[] allowed)
            => new OperatorParameter(name, type, description, required, def, allowed.Length > 0 ? allowed : null);

        /// <summary>Rows without a time: column-adding operators keep them, with nulls in the new columns.</summary>
        private static IEnumerable<object[]> Untimed(RowSet t, int ti, params object[] added) => t.Rows.Where(r => r[ti] == null).Select(r => r.Concat(added).ToArray());

        /// <summary>Rows of one series, ordered by time (rows without a time are not part of any series).</summary>
        private static IEnumerable<(object Key, List<object[]> Rows)> Series(RowSet t, int ti, int si)
            => t.Rows.Where(r => r[ti] != null).GroupBy(r => si < 0 ? null : r[si], ValueEqualityComparer.Instance)
                .Select(g => (g.Key, g.OrderBy(r => r[ti], Comparer<object>.Create(DataValues.Compare)).ToList()));

        // ── Time series (SPEC §7.3 Time Series: 平滑、趋势、异常检测、预测) ──

        private sealed class Smooth : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "smooth", Domain = "time-series", Description = "Moving average or exponential smoothing of a value, per series, in time order; adds '<value>_smooth'.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { P("time", DataType.String, "Time field", true), P("value", DataType.String, "Numeric field", true), P("series", DataType.String, "Series key"),
                    P("method", DataType.String, "moving_average | exponential", false, "moving_average", "moving_average", "exponential"),
                    P("window", DataType.Int32, "Moving-average window (rows)", false, 3), P("alpha", DataType.Float64, "Exponential smoothing factor (0, 1]", false, 0.3) }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "input", ParamFields(p, "time", "value", "series")).Concat(NonNumeric(i, "input", ParamFields(p, "value")));
            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
                => Rebuild(s["input"], null, new Field((string)p["value"] + "_smooth", DataType.Float64));
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int ti = t.Index(c.Param<string>("time")), vi = t.Index(c.Param<string>("value")), si = c.Param<string>("series") == null ? -1 : t.Index(c.Param<string>("series"));
                int w = Math.Max(1, c.Param<int>("window")); double alpha = c.Param<double>("alpha");
                bool ewma = c.Param<string>("method") == "exponential";
                var rows = new List<object[]>();
                foreach (var (_, series) in Series(t, ti, si))
                {
                    double? e = null;
                    var window = new Queue<double>();
                    foreach (var r in series)
                    {
                        double? v = r[vi] == null ? (double?)null : TypeRules.ToDouble(r[vi]);
                        double? sm = null;
                        if (v.HasValue)
                        {
                            if (ewma) sm = e = e.HasValue ? alpha * v.Value + (1 - alpha) * e.Value : v.Value;
                            else { window.Enqueue(v.Value); if (window.Count > w) window.Dequeue(); sm = window.Average(); }
                        }
                        rows.Add(r.Concat(new object[] { sm }).ToArray());
                    }
                }
                rows.AddRange(Untimed(t, ti, (object)null));
                return OperatorResult.Single("output", new RowSet(OutputSchema("output", new Dictionary<string, Schema> { ["input"] = t.Schema }, c.Parameters), rows));
            }
        }

        private sealed class Trend : OperatorBase
        {
            private static readonly Schema Out = Schema.Builder().Add("series", DataType.String).Add("slope_per_day", DataType.Float64).Add("intercept", DataType.Float64).Add("r2", DataType.Float64).Add("n", DataType.Int64).Build();
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "trend", Domain = "time-series", Description = "Linear trend of a value over time per series (slope per day, least squares).",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut("output", Out) },
                Parameters = new[] { P("time", DataType.String, "Time field", true), P("value", DataType.String, "Numeric field", true), P("series", DataType.String, "Series key") }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "input", ParamFields(p, "time", "value", "series")).Concat(NonNumeric(i, "input", ParamFields(p, "value")));
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int ti = t.Index(c.Param<string>("time")), vi = t.Index(c.Param<string>("value")), si = c.Param<string>("series") == null ? -1 : t.Index(c.Param<string>("series"));
                var rows = new List<object[]>();
                foreach (var (key, series) in Series(t, ti, si))
                {
                    var pts = series.Where(r => r[vi] != null).Select(r => (X: Days(r[ti]), Y: TypeRules.ToDouble(r[vi]))).ToList();
                    if (pts.Count < 2) continue;
                    double mx = pts.Average(p => p.X), my = pts.Average(p => p.Y);
                    double sxx = pts.Sum(p => (p.X - mx) * (p.X - mx)), sxy = pts.Sum(p => (p.X - mx) * (p.Y - my)), syy = pts.Sum(p => (p.Y - my) * (p.Y - my));
                    double slope = sxx == 0 ? 0 : sxy / sxx;
                    rows.Add(new object[] { DataValues.ToCanonicalString(key), slope, my - slope * mx, syy == 0 ? 1.0 : sxy * sxy / (sxx * syy), (long)pts.Count });
                }
                return OperatorResult.Single("output", RowSet.Build(Out, rows));
            }
        }

        /// <summary>a − b in seconds for timestamps; in the field's own units for numeric times.</summary>
        internal static double Seconds(object a, object b) => a is DateTimeOffset x && b is DateTimeOffset y ? (x - y).TotalSeconds : TypeRules.ToDouble(a) - TypeRules.ToDouble(b);

        internal static double Days(object time) => time is DateTimeOffset d ? d.UtcTicks / (double)TimeSpan.TicksPerDay : TypeRules.ToDouble(time);

        /// <summary>Anomalies: values far (in robust z-score) from the rolling median of their series.</summary>
        private sealed class AnomalyDetect : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "anomaly_detection", Domain = "time-series",
                Description = "Flags values whose robust z-score (distance from the rolling median in MADs) exceeds a threshold; adds 'anomaly_score' and 'is_anomaly'.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { P("time", DataType.String, "Time field", true), P("value", DataType.String, "Numeric field", true), P("series", DataType.String, "Series key"),
                    P("window", DataType.Int32, "Rolling window (rows, centred on the past)", false, 24), P("threshold", DataType.Float64, "Robust z-score threshold", false, 3.5) }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "input", ParamFields(p, "time", "value", "series")).Concat(NonNumeric(i, "input", ParamFields(p, "value")));
            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
                => Rebuild(s["input"], null, new Field("anomaly_score", DataType.Float64), new Field("is_anomaly", DataType.Bool, false));
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int ti = t.Index(c.Param<string>("time")), vi = t.Index(c.Param<string>("value")), si = c.Param<string>("series") == null ? -1 : t.Index(c.Param<string>("series"));
                int w = Math.Max(3, c.Param<int>("window")); double thr = c.Param<double>("threshold");
                var rows = new List<object[]>();
                long anomalies = 0;
                foreach (var (_, series) in Series(t, ti, si))
                {
                    var values = series.Select(r => r[vi] == null ? (double?)null : TypeRules.ToDouble(r[vi])).ToList();
                    for (int i = 0; i < series.Count; i++)
                    {
                        double? score = null;
                        if (values[i].HasValue)
                        {
                            // The window before the point plus the point's neighbourhood, excluding the point itself.
                            var ctx = Enumerable.Range(Math.Max(0, i - w), Math.Min(series.Count, i + w / 2 + 1) - Math.Max(0, i - w)).Where(j => j != i && values[j].HasValue).Select(j => values[j].Value).ToList();
                            if (ctx.Count >= 3)
                            {
                                double med = Median(ctx), mad = Median(ctx.Select(x => Math.Abs(x - med)).ToList());
                                score = mad == 0 ? (Math.Abs(values[i].Value - med) < 1e-12 ? 0 : double.PositiveInfinity) : 0.6745 * Math.Abs(values[i].Value - med) / mad;
                            }
                        }
                        bool flag = score.HasValue && score.Value > thr;
                        if (flag) anomalies++;
                        rows.Add(series[i].Concat(new object[] { score.HasValue && double.IsInfinity(score.Value) ? double.MaxValue : score, flag }).ToArray());
                    }
                }
                rows.AddRange(Untimed(t, ti, null, false));
                return OperatorResult.Single("output", new RowSet(OutputSchema("output", new Dictionary<string, Schema> { ["input"] = t.Schema }, c.Parameters), rows),
                    new Dictionary<string, object> { ["anomalies"] = anomalies });
            }
        }

        internal static double Median(List<double> xs)
        {
            var s = xs.OrderBy(x => x).ToList();
            return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
        }

        /// <summary>Holt's linear exponential smoothing (level + trend), per series.</summary>
        private sealed class Forecast : OperatorBase
        {
            private static readonly Schema Out = Schema.Builder().Add("series", DataType.String).Add("time", DataType.Timestamp).Add("forecast", DataType.Float64).Add("step", DataType.Int32).Build();
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "forecast", Domain = "time-series", Description = "Forecasts the next values of each series with Holt's linear exponential smoothing at the series' median interval.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut("output", Out) },
                Parameters = new[] { P("time", DataType.String, "Time field", true), P("value", DataType.String, "Numeric field", true), P("series", DataType.String, "Series key"),
                    P("horizon", DataType.Int32, "Steps ahead", false, 5), P("alpha", DataType.Float64, "Level smoothing", false, 0.5), P("beta", DataType.Float64, "Trend smoothing", false, 0.3) }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "input", ParamFields(p, "time", "value", "series")).Concat(NonNumeric(i, "input", ParamFields(p, "value")));
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int ti = t.Index(c.Param<string>("time")), vi = t.Index(c.Param<string>("value")), si = c.Param<string>("series") == null ? -1 : t.Index(c.Param<string>("series"));
                double a = c.Param<double>("alpha"), b = c.Param<double>("beta");
                int h = c.Param<int>("horizon");
                var rows = new List<object[]>();
                foreach (var (key, series) in Series(t, ti, si))
                {
                    var pts = series.Where(r => r[vi] != null && r[ti] is DateTimeOffset).Select(r => ((DateTimeOffset)r[ti], TypeRules.ToDouble(r[vi]))).ToList();
                    if (pts.Count < 2) continue;
                    double level = pts[0].Item2, trend = pts[1].Item2 - pts[0].Item2;
                    foreach (var (_, y) in pts.Skip(1)) { double prev = level; level = a * y + (1 - a) * (level + trend); trend = b * (level - prev) + (1 - b) * trend; }
                    var step = TimeSpan.FromTicks((long)Median(pts.Zip(pts.Skip(1), (p, q) => (double)(q.Item1 - p.Item1).Ticks).ToList()));
                    for (int k = 1; k <= h; k++) rows.Add(new object[] { DataValues.ToCanonicalString(key), pts.Last().Item1 + TimeSpan.FromTicks(step.Ticks * k), level + k * trend, k });
                }
                return OperatorResult.Single("output", RowSet.Build(Out, rows));
            }
        }

        /// <summary>As-of join (SPEC §7.1 时间): each left row gets the latest right row at or before its time (per key, within a tolerance).</summary>
        private sealed class AsOfJoin : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "asof_join", Domain = "time-series", Description = "For each left row, the latest right row with time ≤ the left time (same key; within tolerance seconds if given).",
                Inputs = new[] { TableIn("left"), TableIn("right") }, Outputs = new[] { TableOut() },
                Parameters = new[] { P("left_time", DataType.String, "Left time field", true), P("right_time", DataType.String, "Right time field", true),
                    P("by", DataType.String, "Key field present in both"), P("tolerance_seconds", DataType.Float64, "Maximum age of the matched right row (seconds for timestamps, the field's units for numeric times)") }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "left", ParamFields(p, "left_time", "by")).Concat(MissingFields(i, "right", ParamFields(p, "right_time", "by")));
            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
            {
                var b = Schema.Builder();
                foreach (var f in s["left"].Fields) b.Add(new Field(f.Name, f.Type).WithUnit(f.Unit).WithSemanticType(f.SemanticType));
                foreach (var f in s["right"].Fields.Where(f => f.Name != (string)p["by"])) b.Add(new Field(s["left"].Contains(f.Name) ? "right_" + f.Name : f.Name, f.Type).WithUnit(f.Unit));
                return b.Build();
            }
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var l = c.Table("left"); var r = c.Table("right");
                string by = c.Param<string>("by");
                int lt = l.Index(c.Param<string>("left_time")), rt = r.Index(c.Param<string>("right_time")), lb = by == null ? -1 : l.Index(by), rb = by == null ? -1 : r.Index(by);
                var tol = c.Param<double?>("tolerance_seconds");
                var keep = Enumerable.Range(0, r.Schema.Fields.Count).Where(i => i != rb).ToArray();
                var index = r.Rows.Where(x => x[rt] != null).GroupBy(x => rb < 0 ? null : x[rb], ValueEqualityComparer.Instance)
                    .ToDictionary(g => new ValuesKey(new[] { g.Key }), g => g.OrderBy(x => x[rt], Comparer<object>.Create(DataValues.Compare)).ToList());
                var rows = new List<object[]>();
                foreach (var row in l.Rows)
                {
                    object[] match = null;
                    if (row[lt] != null && index.TryGetValue(new ValuesKey(new[] { lb < 0 ? null : row[lb] }), out var cand))
                    {
                        int lo = 0, hi = cand.Count - 1, best = -1;
                        while (lo <= hi) { int mid = (lo + hi) / 2; if (DataValues.Compare(cand[mid][rt], row[lt]) <= 0) { best = mid; lo = mid + 1; } else hi = mid - 1; }
                        if (best >= 0 && (!tol.HasValue || Seconds(row[lt], cand[best][rt]) <= tol.Value)) match = cand[best];
                    }
                    rows.Add(row.Concat(keep.Select(i => match?[i])).ToArray());
                }
                return OperatorResult.Single("output", new RowSet(OutputSchema("output", new Dictionary<string, Schema> { ["left"] = l.Schema, ["right"] = r.Schema }, c.Parameters), rows));
            }
        }

        // ── Spatial analytics (SPEC §7.3) ──

        private static Geometry Geo(object v) => v as Geometry ?? (v is Coordinate c ? Geometry.Point(c) : null);

        /// <summary>DBSCAN over points (metres for EPSG:4326, CRS units otherwise).</summary>
        private sealed class SpatialCluster : SlicedOperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "spatial_cluster", Domain = "spatial", Cost = CostHint.Quadratic, Description = "DBSCAN clustering of geometries by distance; adds 'cluster' (-1 for noise).",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { P("geometry", DataType.String, "Geometry field", true), P("eps", DataType.Float64, "Neighbourhood distance", true), P("min_points", DataType.Int32, "Core point size", false, 3) }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p) => MissingFields(i, "input", ParamFields(p, "geometry"));
            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p) => Rebuild(s["input"], null, new Field("cluster", DataType.Int32, false));
            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var s = c.Slicer;
                var t = c.Table("input");
                int gi = t.Index(c.Param<string>("geometry"));
                double eps = c.Param<double>("eps"); int minPts = c.Param<int>("min_points");
                var g = t.Rows.Select(r => Geo(r[gi])).ToList();
                var label = Enumerable.Repeat(int.MinValue, g.Count).ToArray();
                // Enumerable.Range(0, n).Where(j => close(i, j)).ToList(), a slice of candidates at a time.
                IEnumerable<OperatorResult> Neighbours(int i, List<int> into)
                {
                    into.Clear();
                    for (int j = 0; j < g.Count; j++)
                    {
                        if (g[i] != null && g[j] != null && SpatialOps.Distance(g[i], g[j]) <= eps) into.Add(j);
                        if (s.Tick()) yield return null;
                    }
                }
                int cluster = 0;
                for (int i = 0; i < g.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (s.Due) yield return null;
                    if (label[i] != int.MinValue) continue;
                    var n = new List<int>();
                    foreach (var step in Neighbours(i, n)) yield return step;
                    if (n.Count < minPts) { label[i] = -1; continue; }
                    label[i] = cluster;
                    var queue = new Queue<int>(n.Where(j => j != i));
                    while (queue.Count > 0)
                    {
                        if (s.Tick()) yield return null;
                        int j = queue.Dequeue();
                        if (label[j] == -1) label[j] = cluster;
                        if (label[j] != int.MinValue) continue;
                        label[j] = cluster;
                        var nj = new List<int>();
                        foreach (var step in Neighbours(j, nj)) yield return step;
                        // Points already in a cluster would be dequeued and skipped (their label never changes again): not queued.
                        if (nj.Count >= minPts) foreach (var k in nj) if (label[k] < 0) queue.Enqueue(k);
                        if (s.Due) yield return null;
                    }
                    cluster++;
                    c.Report((double)(i + 1) / g.Count);
                }
                var rows = t.Rows.Select((r, i) => r.Concat(new object[] { label[i] == int.MinValue ? -1 : label[i] }).ToArray()).ToList();
                yield return OperatorResult.Single("output", new RowSet(OutputSchema("output", new Dictionary<string, Schema> { ["input"] = t.Schema }, c.Parameters), rows),
                    new Dictionary<string, object> { ["clusters"] = (long)cluster, ["noise"] = (long)label.Count(x => x == -1 || x == int.MinValue) });
            }
        }

        /// <summary>Spatial aggregation into a square grid (counts and sums per cell).</summary>
        private sealed class GridAggregate : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "grid_aggregate", Domain = "spatial", Description = "Counts geometries (by centroid) per square grid cell; optionally sums a value. Outputs cell polygons.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { P("geometry", DataType.String, "Geometry field", true), P("cell_size", DataType.Float64, "Cell size in CRS units", true), P("value", DataType.String, "Numeric field to sum") }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p) => MissingFields(i, "input", ParamFields(p, "geometry", "value"));
            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
                => Schema.Builder().Add("cell_x", DataType.Int64).Add("cell_y", DataType.Int64).Add("cell", DataType.Geometry).Add("count", DataType.Int64).Add("sum", DataType.Float64).Build();
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int gi = t.Index(c.Param<string>("geometry")), vi = c.Param<string>("value") == null ? -1 : t.Index(c.Param<string>("value"));
                double size = c.Param<double>("cell_size");
                string crs = null;
                var cells = new Dictionary<(long, long), (long Count, double Sum)>();
                foreach (var r in t.Rows)
                {
                    var g = Geo(r[gi]);
                    if (g == null) continue;
                    crs ??= g.Crs;
                    var ctr = SpatialOps.Centroid(g);
                    var key = ((long)Math.Floor(ctr.X / size), (long)Math.Floor(ctr.Y / size));
                    cells.TryGetValue(key, out var acc);
                    cells[key] = (acc.Count + 1, acc.Sum + (vi >= 0 && r[vi] != null ? TypeRules.ToDouble(r[vi]) : 0));
                }
                var rows = cells.OrderBy(k => k.Key.Item1).ThenBy(k => k.Key.Item2).Select(k => new object[]
                {
                    k.Key.Item1, k.Key.Item2, new Bounds(k.Key.Item1 * size, k.Key.Item2 * size, (k.Key.Item1 + 1) * size, (k.Key.Item2 + 1) * size).ToPolygon(crs),
                    k.Value.Count, vi >= 0 ? k.Value.Sum : (object)null
                }).ToList();
                return OperatorResult.Single("output", new RowSet(OutputSchema("output", null, c.Parameters), rows));
            }
        }

        /// <summary>The k nearest features of a second table for each feature of the first.</summary>
        private sealed class Nearest : SlicedOperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "nearest", Domain = "spatial", Cost = CostHint.Quadratic, Description = "For each row of 'input', the k nearest rows of 'targets' with their distance.",
                Inputs = new[] { TableIn(), TableIn("targets") }, Outputs = new[] { TableOut() },
                Parameters = new[] { P("geometry", DataType.String, "Geometry field of input", true), P("target_geometry", DataType.String, "Geometry field of targets", true),
                    P("target_key", DataType.String, "Key of targets to report", true), P("k", DataType.Int32, "Neighbours", false, 1) }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "input", ParamFields(p, "geometry")).Concat(MissingFields(i, "targets", ParamFields(p, "target_geometry", "target_key")));
            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
                => Rebuild(s["input"], null, new Field("nearest_" + (string)p["target_key"], s["targets"][(string)p["target_key"]].Type), new Field("distance", DataType.Float64), new Field("rank", DataType.Int32));
            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var s = c.Slicer;
                var t = c.Table("input"); var targets = c.Table("targets");
                int gi = t.Index(c.Param<string>("geometry")), tg = targets.Index(c.Param<string>("target_geometry")), tk = targets.Index(c.Param<string>("target_key"));
                int k = Math.Max(1, c.Param<int>("k"));
                var rows = new List<object[]>();
                // Targets with a geometry, in row order (Geo is a pure conversion, so once is enough).
                var candidates = new List<(object[] Row, Geometry G)>(targets.Count);
                foreach (var x in targets.Rows)
                {
                    var gx = Geo(x[tg]);
                    if (gx != null) candidates.Add((x, gx));
                    if (s.Tick()) yield return null;
                }
                var best = new List<(object[] Row, double D)>(k + 1);
                foreach (var r in t.Rows)
                {
                    if (s.Due) yield return null;
                    var g = Geo(r[gi]);
                    if (g == null) continue;
                    ct.ThrowIfCancellationRequested();
                    // = candidates.OrderBy(distance).Take(k), a stable sort: the k smallest, ties in row order.
                    best.Clear();
                    foreach (var x in candidates)
                    {
                        double dist = SpatialOps.Distance(g, x.G);
                        int at = best.Count;
                        while (at > 0 && best[at - 1].D.CompareTo(dist) > 0) at--;
                        if (at < k)
                        {
                            best.Insert(at, (x.Row, dist));
                            if (best.Count > k) best.RemoveAt(k);
                        }
                        if (s.Tick()) yield return null;
                    }
                    for (int i = 0; i < best.Count; i++) rows.Add(r.Concat(new object[] { best[i].Row[tk], best[i].D, i + 1 }).ToArray());
                }
                yield return OperatorResult.Single("output", new RowSet(OutputSchema("output", new Dictionary<string, Schema> { ["input"] = t.Schema, ["targets"] = targets.Schema }, c.Parameters), rows));
            }
        }

        // ── Documents and cross-model (SPEC §7.1 文档、跨模型) ──

        private sealed class FlattenJson : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "flatten_json", Domain = "document", Description = "Turns a JSON object field into columns ('a.b.c' paths up to a depth); arrays stay JSON text (use explode).",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { P("field", DataType.String, "JSON text field", true), P("depth", DataType.Int32, "Maximum nesting depth", false, 3), P("prefix", DataType.String, "Column prefix", false, "") }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p) => MissingFields(i, "input", ParamFields(p, "field"));
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int fi = t.Index(c.Param<string>("field")); int depth = c.Param<int>("depth"); string prefix = c.Param<string>("prefix") ?? "";
                var flat = t.Rows.Select(r => Flatten(r[fi] as string, depth)).ToList();
                var names = flat.SelectMany(d => d.Keys).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
                var types = names.ToDictionary(n => n, n => Connectivity.Infer.TypeOfValues(flat.Select(d => d.TryGetValue(n, out var v) ? v : null)));
                var b = Schema.Builder();
                foreach (var f in t.Schema.Fields.Where((_, i) => i != fi)) b.Add(f);
                var taken = new HashSet<string>(t.Schema.Fields.Where((_, i) => i != fi).Select(f => f.Name), StringComparer.Ordinal);
                foreach (var n in names)
                    if (!taken.Add(prefix + n)) throw new OperatorException($"flatten_json: the column '{prefix + n}' already exists; set a 'prefix'.");
                foreach (var n in names) b.Add(prefix + n, types[n]);
                var schema = b.Build();
                var rows = t.Rows.Select((r, i) => r.Where((_, j) => j != fi).Concat(names.Select(n => flat[i].TryGetValue(n, out var v) ? DataValues.Normalize(v is long l && types[n].Equals(DataType.Float64) ? (double)l : v, types[n]) : null)).ToArray()).ToList();
                return OperatorResult.Single("output", new RowSet(schema, rows));
            }

            private static Dictionary<string, object> Flatten(string json, int depth)
            {
                var d = new Dictionary<string, object>(StringComparer.Ordinal);
                if (string.IsNullOrWhiteSpace(json)) return d;
                Serialization.JsonNode n;
                try { n = Serialization.JsonNode.Parse(json); } catch (FormatException) { return d; }
                void Walk(Serialization.JsonNode x, string path, int level)
                {
                    if (x.Kind == Serialization.JsonKind.Object && level < depth) { foreach (var m in x.Members) Walk(m.Value, path == null ? m.Key : path + "." + m.Key, level + 1); return; }
                    if (path == null) return;
                    var v = Connectivity.Infer.Untyped(x);
                    d[path] = v is string s && x.Kind != Serialization.JsonKind.String ? s : v;
                }
                Walk(n, null, 0);
                return d;
            }
        }

        /// <summary>Table → graph: edges from a table with from/to fields (SPEC §7.1 Table-to-Graph); materializes a graph dataset.</summary>
        private sealed class TableToGraph : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "table_to_graph", Domain = "cross-model", HasSideEffects = false,
                Description = "Builds node and edge tables of a graph from an edge list (from, to and properties); materialize them with Graph tools or as datasets.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut("nodes"), TableOut("edges") },
                Parameters = new[] { P("from", DataType.String, "Source node field", true), P("to", DataType.String, "Target node field", true) }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p) => MissingFields(i, "input", ParamFields(p, "from", "to"));
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int f = t.Index(c.Param<string>("from")), to = t.Index(c.Param<string>("to"));
                var nodes = t.Rows.SelectMany(r => new[] { r[f], r[to] }).Where(v => v != null).Select(DataValues.ToCanonicalString).Distinct().OrderBy(x => x, StringComparer.Ordinal)
                    .Select(id => new object[] { id }).ToList();
                var eb = Schema.Builder().Add("from", DataType.String).Add("to", DataType.String);
                var props = Enumerable.Range(0, t.Schema.Fields.Count).Where(i => i != f && i != to).ToList();
                foreach (var i in props) eb.Add(t.Schema.Fields[i]);
                var edges = t.Rows.Where(r => r[f] != null && r[to] != null).Select(r => new object[] { DataValues.ToCanonicalString(r[f]), DataValues.ToCanonicalString(r[to]) }.Concat(props.Select(i => r[i])).ToArray()).ToList();
                return new OperatorResult(new Dictionary<string, OperatorValue>
                {
                    ["nodes"] = OperatorValue.Of(new RowSet(Schema.Builder().Key("node_id", DataType.String).Build(), nodes)),
                    ["edges"] = OperatorValue.Of(new RowSet(eb.Build(), edges))
                }, new Dictionary<string, object> { ["nodes"] = (long)nodes.Count, ["edges"] = (long)edges.Count });
            }
        }

        /// <summary>Graph → table: the edge list with both endpoints' properties (SPEC §7.1 Graph-to-Table).</summary>
        private sealed class GraphToTable : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "graph_to_table", Domain = "cross-model", Description = "One row per edge with the edge's and both nodes' properties (from_*, to_*).",
                Inputs = new[] { GraphIn() }, Outputs = new[] { TableOut() }
            };
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var g = c.Graph("graph");
                int key = g.Nodes.Index(g.NodeKey);
                var nodeProps = Enumerable.Range(0, g.Nodes.Schema.Fields.Count).Where(i => i != key).ToList();
                var byId = g.Nodes.Rows.ToDictionary(r => DataValues.ToCanonicalString(r[key]), StringComparer.Ordinal);
                var b = Schema.Builder();
                foreach (var f in g.Edges.Schema.Fields) b.Add(f.Name, f.Type);
                foreach (var i in nodeProps) b.Add("from_" + g.Nodes.Schema.Fields[i].Name, g.Nodes.Schema.Fields[i].Type);
                foreach (var i in nodeProps) b.Add("to_" + g.Nodes.Schema.Fields[i].Name, g.Nodes.Schema.Fields[i].Type);
                var rows = g.EdgeList.Select(e =>
                {
                    byId.TryGetValue(e.From, out var from); byId.TryGetValue(e.To, out var to);
                    return e.Row.Concat(nodeProps.Select(i => from?[i])).Concat(nodeProps.Select(i => to?[i])).ToArray();
                }).ToList();
                return OperatorResult.Single("output", new RowSet(b.Build(), rows));
            }
        }

        // ── Machine learning (SPEC §7.3: 分类、聚类、模型推理、Embedding) ──

        private sealed class KMeans : SlicedOperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "kmeans", Domain = "machine-learning", Deterministic = true, Description = "k-means clustering on numeric features (k-means++ seeding with the run's seed); adds 'cluster'. Metrics: inertia, iterations.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut(), TableOut("centroids") },
                Parameters = new[] { Fields("features", "Numeric features"), P("k", DataType.Int32, "Clusters", true), P("iterations", DataType.Int32, "Maximum iterations", false, 100) }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "input", ParamFields(p, "features")).Concat(NonNumeric(i, "input", ParamFields(p, "features")));
            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
            {
                if (port == "output") return Rebuild(s["input"], null, new Field("cluster", DataType.Int32));
                var b = Schema.Builder().Add("cluster", DataType.Int32);
                foreach (var f in ParamFields(p, "features")) b.Add(f, DataType.Float64);
                return b.Build();
            }
            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var s = c.Slicer;
                var t = c.Table("input");
                var feats = List(c, "features"); var idx = feats.Select(t.Index).ToArray();
                int k = c.Param<int>("k");
                var X = t.Rows.Select(r => idx.All(i => r[i] != null) ? idx.Select(i => TypeRules.ToDouble(r[i])).ToArray() : null).ToList();
                var pts = X.Where(x => x != null).ToList();
                if (pts.Count < k) throw new OperatorException($"k-means needs at least {k} complete rows.");
                double D2(double[] a, double[] b) => a.Zip(b, (x, y) => (x - y) * (x - y)).Sum();
                // k-means++ seeding (reproducible with ExecutionOptions.Seed).
                var cents = new List<double[]> { pts[c.Random.Next(pts.Count)] };
                while (cents.Count < k)
                {
                    var d = new double[pts.Count];
                    for (int i = 0; i < d.Length; i++)
                    {
                        d[i] = cents.Min(ce => D2(pts[i], ce));
                        if (s.Tick()) yield return null;
                    }
                    double r = c.Random.NextDouble() * d.Sum(), acc = 0; int pick = 0;
                    for (; pick < d.Length - 1; pick++) { acc += d[pick]; if (acc >= r) break; }
                    cents.Add(pts[pick]);
                }
                var assign = new int[pts.Count];
                int iter = 0;
                for (; iter < c.Param<int>("iterations"); iter++)
                {
                    ct.ThrowIfCancellationRequested();
                    bool moved = false;
                    for (int i = 0; i < pts.Count; i++)
                    {
                        int best = Enumerable.Range(0, k).OrderBy(j => D2(pts[i], cents[j])).First(); if (best != assign[i] || iter == 0) { moved |= best != assign[i]; assign[i] = best; }
                        if (s.Tick()) yield return null;
                    }
                    for (int j = 0; j < k; j++)
                    {
                        var m = pts.Where((_, i) => assign[i] == j).ToList(); if (m.Count > 0) cents[j] = Enumerable.Range(0, idx.Length).Select(f => m.Average(p => p[f])).ToArray();
                        if (s.Due) yield return null;
                    }
                    c.Report((double)(iter + 1) / c.Param<int>("iterations"));
                    if (!moved && iter > 0) break;
                }
                int pi = 0;
                var labels = X.Select(x => x == null ? (int?)null : assign[pi++]).ToList();
                var rows = new List<object[]>(t.Count);
                for (int i = 0; i < t.Count; i++)
                {
                    rows.Add(t.Rows[i].Concat(new object[] { labels[i] }).ToArray());
                    if (s.Tick()) yield return null;
                }
                var cRows = cents.Select((ce, j) => new object[] { j }.Concat(ce.Cast<object>()).ToArray()).ToList();
                double inertia = 0;   // = pts.Select(…).Sum(): the same additions in the same order
                for (int i = 0; i < pts.Count; i++)
                {
                    inertia += D2(pts[i], cents[assign[i]]);
                    if (s.Tick()) yield return null;
                }
                var input = new Dictionary<string, Schema> { ["input"] = t.Schema };
                yield return new OperatorResult(new Dictionary<string, OperatorValue>
                {
                    ["output"] = OperatorValue.Of(new RowSet(OutputSchema("output", input, c.Parameters), rows)),
                    ["centroids"] = OperatorValue.Of(new RowSet(OutputSchema("centroids", input, c.Parameters), cRows))
                }, new Dictionary<string, object> { ["inertia"] = inertia, ["iterations"] = (long)iter });
            }
        }

        /// <summary>Binary logistic regression (gradient descent on standardized features); outputs coefficients and training accuracy.</summary>
        private sealed class LogisticRegression : SlicedOperatorBase
        {
            private static readonly Schema Out = Schema.Builder().Add("term", DataType.String).Add("coefficient", DataType.Float64).Add("mean", DataType.Float64).Add("scale", DataType.Float64).Build();
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "logistic_regression", Domain = "machine-learning", Description = "Binary classifier: P(target) = σ(b0 + Σ bi·zi) on standardized features. Use 'predict' with the coefficients.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut("model", Out) },
                Parameters = new[] { P("target", DataType.String, "Boolean (or 0/1) field", true), Fields("features", "Numeric features"),
                    P("iterations", DataType.Int32, "Gradient steps", false, 2000), P("learning_rate", DataType.Float64, "Step size", false, 0.5) }
            };
            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "input", ParamFields(p, "target", "features")).Concat(NonNumeric(i, "input", ParamFields(p, "features")));
            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var s = c.Slicer;
                var t = c.Table("input");
                var feats = List(c, "features"); var idx = feats.Select(t.Index).ToArray(); int yi = t.Index(c.Param<string>("target"));
                var data = new List<(double[] X, double Y)>();
                foreach (var r in t.Rows)
                {
                    if (r[yi] != null && idx.All(i => r[i] != null)) data.Add((idx.Select(i => TypeRules.ToDouble(r[i])).ToArray(), r[yi] is bool b ? (b ? 1.0 : 0.0) : TypeRules.ToDouble(r[yi])));
                    if (s.Tick()) yield return null;
                }
                if (data.Count < 2 || data.Select(d => d.Y).Distinct().Count() < 2) throw new OperatorException("Need rows of both classes.");
                var mu = Enumerable.Range(0, idx.Length).Select(j => data.Average(d => d.X[j])).ToArray();
                if (s.Due) yield return null;
                var sd = Enumerable.Range(0, idx.Length).Select(j => Math.Sqrt(data.Average(d => (d.X[j] - mu[j]) * (d.X[j] - mu[j]))) is double sv && sv > 0 ? sv : 1).ToArray();
                if (s.Due) yield return null;
                var w = new double[idx.Length + 1];
                double lr = c.Param<double>("learning_rate");
                for (int it = 0; it < c.Param<int>("iterations"); it++)
                {
                    if ((it & 63) == 0) ct.ThrowIfCancellationRequested();
                    var g = new double[w.Length];
                    foreach (var (x, y) in data)
                    {
                        double z = w[0]; for (int j = 0; j < x.Length; j++) z += w[j + 1] * (x[j] - mu[j]) / sd[j];
                        double err = 1 / (1 + Math.Exp(-z)) - y;
                        g[0] += err; for (int j = 0; j < x.Length; j++) g[j + 1] += err * (x[j] - mu[j]) / sd[j];
                        if (s.Tick()) yield return null;
                    }
                    for (int j = 0; j < w.Length; j++) w[j] -= lr * g[j] / data.Count;
                    if ((it & 15) == 0) c.Report((double)(it + 1) / c.Param<int>("iterations"));
                }
                double acc = data.Count(d => (Sigmoid(w, mu, sd, d.X) >= 0.5) == (d.Y >= 0.5)) / (double)data.Count;
                var rows = new List<object[]> { new object[] { "intercept", w[0], 0.0, 1.0 } };
                for (int j = 0; j < feats.Count; j++) rows.Add(new object[] { feats[j], w[j + 1], mu[j], sd[j] });
                yield return OperatorResult.Single("model", RowSet.Build(Out, rows), new Dictionary<string, object> { ["accuracy"] = acc, ["n"] = (long)data.Count });
            }

            internal static double Sigmoid(double[] w, double[] mu, double[] sd, double[] x)
            {
                double z = w[0]; for (int j = 0; j < x.Length; j++) z += w[j + 1] * (x[j] - mu[j]) / sd[j];
                return 1 / (1 + Math.Exp(-z));
            }
        }

        /// <summary>
        /// Model inference (SPEC §7.3 模型推理): applies a logistic model table, or any registered
        /// <see cref="IInferenceModel"/> (external models plug in), and adds the predictions.
        /// </summary>
        private sealed class Predict : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "predict", Domain = "machine-learning",
                Description = "Adds 'prediction' (and 'probability') using a coefficients table from logistic_regression ('model' input) or a registered inference model ('model_name').",
                Inputs = new[] { TableIn(), new PortDescriptor("model", PortKind.Table, "Coefficients (logistic_regression output)", optional: true) },
                Outputs = new[] { TableOut() },
                Parameters = new[] { P("model_name", DataType.String, "Registered inference model") }
            };
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                string name = c.Param<string>("model_name");
                if (name != null)
                {
                    var m = InferenceModels.Get(c.Context, name);
                    var preds = m.Predict(t, ct);
                    if (preds.Count != t.Count) throw new OperatorException($"Model '{name}' returned {preds.Count} predictions for {t.Count} rows.");
                    var schema = Rebuild(t.Schema, null, new Field("prediction", m.OutputType));
                    return OperatorResult.Single("output", new RowSet(schema, t.Rows.Select((r, i) => r.Concat(new[] { preds[i] }).ToArray()).ToList()));
                }
                if (!c.Inputs.TryGetValue("model", out var mv)) throw new OperatorException("Give a 'model' table or a 'model_name'.");
                var coef = mv.Table;
                var terms = coef.Rows.ToDictionary(r => (string)r[0]);
                var feats = terms.Keys.Where(k => k != "intercept").ToList();
                foreach (var f in feats) if (!t.Schema.Contains(f)) throw new OperatorException($"The input lacks feature '{f}'.");
                var w = new[] { (double)terms["intercept"][1] }.Concat(feats.Select(f => (double)terms[f][1])).ToArray();
                var mu = feats.Select(f => (double)terms[f][2]).ToArray(); var sd = feats.Select(f => (double)terms[f][3]).ToArray();
                var idx = feats.Select(t.Index).ToArray();
                var outSchema = Rebuild(t.Schema, null, new Field("probability", DataType.Float64), new Field("prediction", DataType.Bool));
                var rows = t.Rows.Select(r =>
                {
                    if (idx.Any(i => r[i] == null)) return r.Concat(new object[] { null, null }).ToArray();
                    double p = LogisticRegression.Sigmoid(w, mu, sd, idx.Select(i => TypeRules.ToDouble(r[i])).ToArray());
                    return r.Concat(new object[] { p, p >= 0.5 }).ToArray();
                }).ToList();
                return OperatorResult.Single("output", new RowSet(outSchema, rows));
            }
        }

        /// <summary>Embeddings (SPEC §7.3 Embedding) from a registered <see cref="IEmbeddingProvider"/> (external models, local or remote).</summary>
        private sealed class Embed : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "embed", Domain = "machine-learning", Deterministic = false,
                Description = "Adds an 'embedding' vector for a text field using a registered embedding provider.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { P("field", DataType.String, "Text field", true), P("provider", DataType.String, "Embedding provider name", true) }
            };
            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
                => Rebuild(s["input"], null, new Field("embedding", DataType.ListOf(DataType.Float64)));
            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int fi = t.Index(c.Param<string>("field"));
                var provider = InferenceModels.Embeddings(c.Context, c.Param<string>("provider"));
                var texts = t.Rows.Select(r => r[fi] as string).ToList();
                var vectors = provider.Embed(texts.Select(x => x ?? "").ToList(), ct);
                if (vectors == null || vectors.Count != texts.Count)
                    throw new OperatorException($"Embedding provider '{provider.Name}' returned {vectors?.Count ?? 0} vectors for {texts.Count} texts.");
                var rows = t.Rows.Select((r, i) => r.Concat(new object[] { texts[i] == null ? null : vectors[i].Select(v => (object)(double)v).ToList().AsReadOnly() }).ToArray()).ToList();
                return OperatorResult.Single("output", new RowSet(OutputSchema("output", new Dictionary<string, Schema> { ["input"] = t.Schema }, c.Parameters), rows));
            }
        }

        // ── Optimization (SPEC §7.3: 目标函数与约束、求解器) ──

        private sealed class LinearProgramOperator : SlicedOperatorBase
        {
            private static readonly Schema Out = Schema.Builder().Add("variable", DataType.String).Add("value", DataType.Float64).Build();
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "linear_program", Domain = "optimization",
                Description = "Solves a linear program given as tables: 'objective' (variable, coefficient) and 'constraints' (constraint, variable, coefficient, op, rhs). Variables are ≥ 0.",
                Inputs = new[] { TableIn("objective"), TableIn("constraints") }, Outputs = new[] { TableOut("solution", Out) },
                Parameters = new[] { P("sense", DataType.String, "maximize | minimize", false, "maximize", "maximize", "minimize"), P("solver", DataType.String, "Registered solver (default: built-in simplex)") }
            };
            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var lp = new LinearProgram { Maximize = c.Param<string>("sense") == "maximize" };
                foreach (var r in c.Table("objective").Rows) lp.Objective[(string)r[0]] = TypeRules.ToDouble(r[1]);
                foreach (var g in c.Table("constraints").Rows.GroupBy(r => DataValues.ToCanonicalString(r[0])))
                {
                    // One row per term; the operator and right-hand side must agree across a constraint's rows; repeated variables add up.
                    var first = g.First();
                    if (g.Any(r => (string)r[3] != (string)first[3] || TypeRules.ToDouble(r[4]) != TypeRules.ToDouble(first[4])))
                        throw new OperatorException($"Constraint '{g.Key}' has rows with different operators or right-hand sides.");
                    if ((string)first[3] != "<=" && (string)first[3] != ">=" && (string)first[3] != "=")
                        throw new OperatorException($"Constraint '{g.Key}': unknown operator '{first[3]}' (use <=, >= or =).");
                    var coef = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var r in g) { var v = (string)r[1]; coef[v] = (coef.TryGetValue(v, out var x) ? x : 0) + TypeRules.ToDouble(r[2]); }
                    lp.Constraints.Add(new LinearConstraint(coef, (string)first[3], TypeRules.ToDouble(first[4])));
                }
                LinearSolution sol = null;
                if (c.Param<string>("solver") is string s) sol = InferenceModels.Solver(c.Context, s).Solve(lp, ct);
                else foreach (var step in new SimplexSolver().Slices(lp, ct, c.Slicer)) if (step == null) yield return null; else sol = step;
                if (sol.Status != "optimal") throw new OperatorException($"The linear program is {sol.Status}.");
                yield return OperatorResult.Single("solution", RowSet.Build(Out, sol.Values.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv => new object[] { kv.Key, kv.Value })),
                    new Dictionary<string, object> { ["objective"] = sol.Objective, ["status"] = sol.Status });
            }
        }
    }

    /// <summary>An external or custom model that predicts one value per row (SPEC §7.3 模型可外部接入).</summary>
    public interface IInferenceModel
    {
        string Name { get; }
        DataType OutputType { get; }
        IReadOnlyList<object> Predict(RowSet rows, CancellationToken ct);
    }

    /// <summary>Turns texts into vectors (local or remote model).</summary>
    public interface IEmbeddingProvider
    {
        string Name { get; }
        IReadOnlyList<float[]> Embed(IReadOnlyList<string> texts, CancellationToken ct);
    }

    /// <summary>A solver for linear programs (built-in simplex, or external solvers).</summary>
    public interface ILinearSolver
    {
        string Name { get; }
        LinearSolution Solve(LinearProgram problem, CancellationToken ct);
    }

    public sealed class LinearConstraint
    {
        public LinearConstraint(IReadOnlyDictionary<string, double> coefficients, string op, double rhs)
        {
            if (op != "<=" && op != ">=" && op != "=") throw new ArgumentException("Constraint operator is <=, >= or =.");
            Coefficients = coefficients; Op = op; Rhs = rhs;
        }
        public IReadOnlyDictionary<string, double> Coefficients { get; }
        public string Op { get; }
        public double Rhs { get; }
    }

    /// <summary>Maximize or minimize c·x subject to linear constraints, x ≥ 0 (SPEC §7.3 Optimization).</summary>
    public sealed class LinearProgram
    {
        public bool Maximize { get; set; } = true;
        public Dictionary<string, double> Objective { get; } = new Dictionary<string, double>(StringComparer.Ordinal);
        public List<LinearConstraint> Constraints { get; } = new List<LinearConstraint>();
    }

    public sealed class LinearSolution
    {
        public LinearSolution(string status, double objective, IReadOnlyDictionary<string, double> values) { Status = status; Objective = objective; Values = values; }
        /// <summary><c>optimal</c>, <c>infeasible</c> or <c>unbounded</c>.</summary>
        public string Status { get; }
        public double Objective { get; }
        public IReadOnlyDictionary<string, double> Values { get; }
    }

    /// <summary>Two-phase simplex with Bland's rule (dense; for small and medium problems).</summary>
    public sealed class SimplexSolver : ILinearSolver
    {
        public string Name => "simplex";

        public LinearSolution Solve(LinearProgram p, CancellationToken ct)
        {
            foreach (var r in Slices(p, ct, OperatorSlicer.Never)) if (r != null) return r;
            throw new InvalidOperationException("The simplex produced no solution.");
        }

        /// <summary>The same solve, yielding <c>null</c> between pivots when <paramref name="slicer"/> is due; the solution last.</summary>
        public IEnumerable<LinearSolution> Slices(LinearProgram p, CancellationToken ct, OperatorSlicer slicer)
        {
            var vars = p.Objective.Keys.Concat(p.Constraints.SelectMany(c => c.Coefficients.Keys)).Distinct().ToList();
            int n = vars.Count, m = p.Constraints.Count;
            // Normalize to rhs ≥ 0, then add slack (≤), surplus + artificial (≥), artificial (=).
            var rows = p.Constraints.Select(c =>
            {
                var a = vars.Select(v => c.Coefficients.TryGetValue(v, out var x) ? x : 0).ToArray();
                string op = c.Op; double b = c.Rhs;
                if (b < 0) { a = a.Select(x => -x).ToArray(); b = -b; op = op == "<=" ? ">=" : op == ">=" ? "<=" : "="; }
                return (A: a, Op: op, B: b);
            }).ToList();
            int slack = rows.Count(r => r.Op != "="), art = rows.Count(r => r.Op != "<=");
            int cols = n + slack + art;
            var T = new double[m + 1, cols + 1];
            var basis = new int[m];
            int si = n, ai = n + slack;
            var artificial = new List<int>();
            for (int i = 0; i < m; i++)
            {
                for (int j = 0; j < n; j++) T[i, j] = rows[i].A[j];
                T[i, cols] = rows[i].B;
                if (rows[i].Op == "<=") { T[i, si] = 1; basis[i] = si++; }
                else if (rows[i].Op == ">=") { T[i, si++] = -1; T[i, ai] = 1; basis[i] = ai; artificial.Add(ai++); }
                else { T[i, ai] = 1; basis[i] = ai; artificial.Add(ai++); }
            }
            // Phase 1: minimize the sum of artificials.
            if (artificial.Count > 0)
            {
                for (int j = 0; j <= cols; j++) T[m, j] = 0;
                foreach (var a in artificial) T[m, a] = 1;
                for (int i = 0; i < m; i++) if (artificial.Contains(basis[i])) for (int j = 0; j <= cols; j++) T[m, j] -= T[i, j];
                var ok = new bool[1];
                foreach (var _ in Run(T, basis, m, cols, ct, slicer, ok)) yield return null;
                if (!ok[0]) { yield return new LinearSolution("unbounded", double.NaN, new Dictionary<string, double>()); yield break; }
                if (-T[m, cols] > 1e-9) { yield return new LinearSolution("infeasible", double.NaN, new Dictionary<string, double>()); yield break; }
                // Artificials still basic (at zero, degenerate) are pivoted out on any real column; a row with
                // none is redundant and stays inert. Left in, Phase 2 would relax their constraints.
                int firstArt = n + slack;
                for (int i = 0; i < m; i++)
                {
                    if (basis[i] < firstArt) continue;
                    for (int j = 0; j < firstArt; j++)
                    {
                        if (Math.Abs(T[i, j]) <= 1e-9) continue;
                        Pivot(T, basis, m, cols, i, j);
                        break;
                    }
                    if (basis[i] >= firstArt) T[i, cols] = 0;
                }
                foreach (var a in artificial) for (int i = 0; i <= m; i++) T[i, a] = 0;
            }
            // Phase 2: the objective (as minimization).
            for (int j = 0; j <= cols; j++) T[m, j] = 0;
            for (int j = 0; j < n; j++) T[m, j] = (p.Maximize ? -1 : 1) * (p.Objective.TryGetValue(vars[j], out var cj) ? cj : 0);
            for (int i = 0; i < m; i++) { double f = T[m, basis[i]]; if (f != 0) for (int j = 0; j <= cols; j++) T[m, j] -= f * T[i, j]; }
            var ok2 = new bool[1];
            foreach (var _ in Run(T, basis, m, cols, ct, slicer, ok2, n + slack)) yield return null;   // artificials never re-enter
            if (!ok2[0]) { yield return new LinearSolution("unbounded", double.NaN, new Dictionary<string, double>()); yield break; }
            var values = vars.ToDictionary(v => v, v => 0.0, StringComparer.Ordinal);
            for (int i = 0; i < m; i++) if (basis[i] < n) values[vars[basis[i]]] = T[i, cols];
            double obj = p.Objective.Sum(kv => kv.Value * values[kv.Key]);
            yield return new LinearSolution("optimal", obj, values);
        }

        private static void Pivot(double[,] T, int[] basis, int m, int cols, int pr, int pc)
        {
            double piv = T[pr, pc];
            for (int j = 0; j <= cols; j++) T[pr, j] /= piv;
            for (int i = 0; i <= m; i++) if (i != pr && T[i, pc] != 0) { double f = T[i, pc]; for (int j = 0; j <= cols; j++) T[i, j] -= f * T[pr, j]; }
            basis[pr] = pc;
        }

        /// <summary>Simplex iterations; yields between pivots when due; <paramref name="ok"/>[0] is false if unbounded.</summary>
        private static IEnumerable<object> Run(double[,] T, int[] basis, int m, int cols, CancellationToken ct, OperatorSlicer slicer, bool[] ok, int enter = -1)
        {
            if (enter < 0) enter = cols;
            for (int iter = 0; iter < 10_000; iter++)
            {
                ct.ThrowIfCancellationRequested();
                int pc = -1;
                for (int j = 0; j < enter; j++) if (T[m, j] < -1e-12) { pc = j; break; }   // Bland: smallest index
                if (pc < 0) { ok[0] = true; yield break; }
                int pr = -1; double best = double.MaxValue;
                for (int i = 0; i < m; i++) if (T[i, pc] > 1e-12) { double r = T[i, cols] / T[i, pc]; if (r < best - 1e-12 || (Math.Abs(r - best) <= 1e-12 && basis[i] < basis[pr])) { best = r; pr = i; } }
                if (pr < 0) { ok[0] = false; yield break; }
                Pivot(T, basis, m, cols, pr, pc);
                if (slicer.Due) yield return null;
            }
            throw new OperatorException("The simplex did not converge.");
        }
    }

    /// <summary>Registered models, embedding providers and solvers of a context (extension point <c>operator</c>, capability tags).</summary>
    public static class InferenceModels
    {
        public static void Register(DataContext context, IInferenceModel model)
            => context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Operator, "model:" + model.Name, "1.0.0", capabilities: new[] { "inference" }), model);

        public static void Register(DataContext context, IEmbeddingProvider provider)
            => context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Operator, "embedding:" + provider.Name, "1.0.0", capabilities: new[] { "embedding" }), provider);

        public static void Register(DataContext context, ILinearSolver solver)
            => context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Operator, "solver:" + solver.Name, "1.0.0", capabilities: new[] { "solver" }), solver);

        internal static IInferenceModel Get(DataContext c, string name)
            => c.Extensions.For(ExtensionPoints.Operator).Select(e => e.Instance).OfType<IInferenceModel>().FirstOrDefault(m => m.Name == name) ?? throw new ResourceNotFoundException("model", name);

        internal static IEmbeddingProvider Embeddings(DataContext c, string name)
            => c.Extensions.For(ExtensionPoints.Operator).Select(e => e.Instance).OfType<IEmbeddingProvider>().FirstOrDefault(m => m.Name == name) ?? throw new ResourceNotFoundException("embedding provider", name);

        internal static ILinearSolver Solver(DataContext c, string name)
            => c.Extensions.For(ExtensionPoints.Operator).Select(e => e.Instance).OfType<ILinearSolver>().FirstOrDefault(m => m.Name == name) ?? throw new ResourceNotFoundException("solver", name);
    }
}
