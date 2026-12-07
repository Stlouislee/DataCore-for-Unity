using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Compute
{
    /// <summary>
    /// Operators that ship with DataCore (SPEC §7.3): data processing, statistics and graph
    /// analytics. Domain algorithms (ML, optimization, simulation, spatial) plug in through the
    /// same <see cref="IDataOperator"/> contract.
    /// </summary>
    internal static class BuiltInOperators
    {
        public static IEnumerable<IDataOperator> All() => new IDataOperator[]
        {
            new Deduplicate(), new FillMissing(), new Normalize(), new OneHot(), new CleanText(),
            new Describe(), new Correlation(), new LinearRegression(), new TTest(),
            new PageRank(), new DegreeCentrality(), new Betweenness(), new ConnectedComponents(), new LabelPropagation(), new SingleSourceDistances(),
            new SirSimulation(), new Resample(),
        }.Concat(DomainOperators.All()).ToArray();

        internal static PortDescriptor TableIn(string name = "input") => new PortDescriptor(name, PortKind.Table, "Input table");
        internal static PortDescriptor TableOut(string name = "output", Schema schema = null) => new PortDescriptor(name, PortKind.Table, "Result table", schema: schema);
        internal static PortDescriptor GraphIn(string name = "graph") => new PortDescriptor(name, PortKind.Graph, "Input graph");
        internal static OperatorParameter Fields(string name, string description, bool required = true) => new OperatorParameter(name, DataType.ListOf(DataType.String), description, required);
        internal static OperatorParameter Text(string name, string description, bool required = true, object def = null, params object[] allowed)
            => new OperatorParameter(name, DataType.String, description, required, def, allowed.Length > 0 ? allowed : null);

        internal static IReadOnlyList<string> List(OperatorContext c, string name) => (c.Param<IReadOnlyList<object>>(name) ?? Array.Empty<object>()).Select(o => (string)o).ToList();

        internal static IEnumerable<string> MissingFields(IReadOnlyDictionary<string, OperatorValue> inputs, string port, IEnumerable<string> fields)
        {
            if (!inputs.TryGetValue(port, out var v) || v.Kind != PortKind.Table) yield break;
            foreach (var f in fields ?? Enumerable.Empty<string>())
                if (!v.Table.Schema.Contains(f)) yield return $"Input '{port}' has no field '{f}'.";
        }

        internal static IEnumerable<string> NonNumeric(IReadOnlyDictionary<string, OperatorValue> inputs, string port, IEnumerable<string> fields)
        {
            if (!inputs.TryGetValue(port, out var v) || v.Kind != PortKind.Table) yield break;
            foreach (var f in fields ?? Enumerable.Empty<string>())
                if (v.Table.Schema.Contains(f) && !v.Table.Schema[f].Type.IsNumeric) yield return $"Field '{f}' is not numeric.";
        }

        internal static IEnumerable<string> ParamFields(IReadOnlyDictionary<string, object> p, params string[] names)
            => names.SelectMany(n => p.TryGetValue(n, out var v) && v != null
                ? v is IReadOnlyList<object> l ? l.Select(x => (string)x) : new[] { (string)v } : Array.Empty<string>());

        /// <summary>The input schema with some fields changed and some added; keys, roles and semantics are kept (entity identity survives, SPEC §9.2).</summary>
        internal static Schema Rebuild(Schema s, Func<Field, Field> map = null, params Field[] extra)
        {
            var b = Schema.Builder();
            foreach (var f in s.Fields) b.Add(map?.Invoke(f) ?? f);
            foreach (var e in extra) b.Add(e);
            if (s.PrimaryKey.Count > 0) b.PrimaryKey(s.PrimaryKey.ToArray());
            return b.Build();
        }

        // ── Data processing ────────────────────────────────────────

        private sealed class Deduplicate : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "deduplicate", Domain = "data-processing", Cost = CostHint.Linear,
                Description = "Keeps the first row of each group of rows equal on the key fields (all fields when none are given).",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { Fields("keys", "Fields that identify a duplicate", required: false) }
            };

            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p) => MissingFields(i, "input", ParamFields(p, "keys"));

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                var keys = List(c, "keys");
                var idx = keys.Count == 0 ? Enumerable.Range(0, t.Schema.Fields.Count).ToArray() : keys.Select(t.Index).ToArray();
                // Each kept row stands for all rows of its group (record-level lineage).
                var groups = new Dictionary<ValuesKey, List<int>>();
                var order = new List<ValuesKey>();
                for (int r = 0; r < t.Count; r++)
                {
                    var key = new ValuesKey(idx.Select(i => t.Rows[r][i]).ToArray());
                    if (!groups.TryGetValue(key, out var g)) { groups[key] = g = new List<int>(); order.Add(key); }
                    g.Add(r);
                }
                var rows = order.Select(k => t.Rows[groups[k][0]]).ToList();
                var result = OperatorResult.Single("output", new RowSet(t.Schema, rows), new Dictionary<string, object> { ["removed"] = (long)(t.Count - rows.Count) });
                result.RowLineage = new Dictionary<string, IReadOnlyList<int[]>> { ["output"] = order.Select(k => groups[k].ToArray()).ToList() };
                return result;
            }

            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p) => s["input"];
        }

        private sealed class FillMissing : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "fill_missing", Domain = "data-processing",
                Description = "Replaces missing values of a field with a constant, the mean, the median, the most frequent value, or the previous value.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[]
                {
                    Text("field", "Field to fill"),
                    Text("strategy", "value | mean | median | mode | forward", def: "value", allowed: new object[] { "value", "mean", "median", "mode", "forward" }),
                    Text("value", "Fill value for strategy 'value' (cast to the field type)", required: false)
                }
            };

            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
            {
                foreach (var e in MissingFields(i, "input", ParamFields(p, "field"))) yield return e;
                var strategy = p.TryGetValue("strategy", out var st) ? (string)st : "value";
                if (strategy == "value" && (!p.TryGetValue("value", out var v) || v == null)) yield return "Strategy 'value' needs a 'value'.";
                if (strategy == "mean" || strategy == "median") foreach (var e in NonNumeric(i, "input", ParamFields(p, "field"))) yield return e;
            }

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int f = t.Index(c.Param<string>("field"));
                var type = t.Schema.Fields[f].Type;
                string strategy = c.Param<string>("strategy");
                object fill = null;
                var present = t.Rows.Select(r => r[f]).Where(v => v != null).ToList();
                switch (strategy)
                {
                    case "value": fill = DataValues.Cast(c.Param<string>("value"), type); break;
                    case "mean":
                        if (!type.IsNumeric) throw new OperatorException("mean needs a numeric field.");
                        fill = present.Count == 0 ? null : type.Kind == DataTypeKind.Decimal ? (object)present.Average(v => (decimal)v) : present.Average(TypeRules.ToDouble);
                        break;
                    case "median":
                        if (!type.IsNumeric) throw new OperatorException("median needs a numeric field.");
                        var sorted = present.Select(TypeRules.ToDouble).OrderBy(x => x).ToList();
                        fill = sorted.Count == 0 ? null : (object)(sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2);
                        break;
                    case "mode": fill = present.GroupBy(v => v, ValueEqualityComparer.Instance).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, Comparer<object>.Create(DataValues.Compare)).Select(g => g.Key).FirstOrDefault(); break;
                }
                var outType = FilledType(type, strategy);
                var schema = outType.Equals(type) ? t.Schema : WithFieldType(t.Schema, f, outType);
                object last = null;
                long filled = 0;
                var rows = t.Rows.Select(r =>
                {
                    var o = (object[])r.Clone();
                    if (o[f] == null) { o[f] = strategy == "forward" ? last : fill; if (o[f] != null) filled++; }
                    if (!outType.Equals(type) && o[f] != null) o[f] = DataValues.Normalize(TypeRules.ToDouble(o[f]), outType);
                    last = o[f] ?? last;
                    return o;
                }).ToList();
                return OperatorResult.Single("output", new RowSet(schema, rows), new Dictionary<string, object> { ["filled"] = filled });
            }

            /// <summary>Mean and median of non-decimal numbers are float64; a decimal mean stays decimal.</summary>
            private static DataType FilledType(DataType type, string strategy)
                => strategy == "mean" ? (type.Kind == DataTypeKind.Decimal ? type : DataType.Float64)
                 : strategy == "median" ? DataType.Float64 : type;

            private static Schema WithFieldType(Schema s, int index, DataType t)
                => Rebuild(s, f => f.Name == s.Fields[index].Name ? f.WithType(t) : f);

            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
            {
                var input = s["input"];
                var f = input[(string)p["field"]];
                var strategy = (string)p["strategy"];
                var t = FilledType(f.Type, strategy);
                return t.Equals(f.Type) ? input : WithFieldType(input, input.IndexOf(f.Name), t);
            }
        }

        private sealed class Normalize : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "normalize", Domain = "data-processing",
                Description = "Rescales numeric fields: min-max to [0, 1] or z-score (mean 0, standard deviation 1). Missing values stay missing.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { Fields("fields", "Numeric fields to rescale"), Text("method", "minmax | zscore", def: "minmax", allowed: new object[] { "minmax", "zscore" }) }
            };

            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p) => MissingFields(i, "input", ParamFields(p, "fields"));

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                var fields = List(c, "fields").Distinct().ToList();   // a field listed twice is rescaled once
                var schema = OutputSchema("output", new Dictionary<string, Schema> { ["input"] = t.Schema }, c.Parameters);
                var rows = t.Rows.Select(r => (object[])r.Clone()).ToList();
                foreach (var name in fields)
                {
                    int i = t.Index(name);
                    var xs = t.Numbers(name);
                    double a, b;
                    if (c.Param<string>("method") == "zscore")
                    {
                        a = xs.Length == 0 ? 0 : xs.Average();
                        b = xs.Length < 2 ? 0 : Math.Sqrt(xs.Sum(x => (x - a) * (x - a)) / (xs.Length - 1));
                    }
                    else
                    {
                        a = xs.Length == 0 ? 0 : xs.Min();
                        b = xs.Length == 0 ? 0 : xs.Max() - a;
                    }
                    foreach (var r in rows)
                        if (r[i] != null) r[i] = b == 0 ? 0.0 : (TypeRules.ToDouble(r[i]) - a) / b; // a constant column maps to 0
                }
                return OperatorResult.Single("output", new RowSet(schema, rows));
            }

            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
            {
                var fields = ParamFields(p, "fields").ToHashSet();
                foreach (var f in s["input"].Fields)
                    if (fields.Contains(f.Name) && !f.Type.IsNumeric) throw new OperatorException($"Field '{f.Name}' is not numeric.");
                return Rebuild(s["input"], f => fields.Contains(f.Name) ? f.WithType(DataType.Float64) : f);
            }
        }

        private sealed class OneHot : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "one_hot", Domain = "data-processing",
                Description = "Encodes a categorical field as one boolean field per listed category (field_category).",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { Text("field", "Field to encode"), Fields("categories", "Categories that become fields (fixed so the output schema is known)") }
            };

            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
            {
                foreach (var e in MissingFields(i, "input", ParamFields(p, "field"))) yield return e;
                var field = ParamFields(p, "field").FirstOrDefault();
                var cats = ParamFields(p, "categories").ToList();
                foreach (var d in cats.GroupBy(x => x).Where(g => g.Count() > 1)) yield return $"Category '{d.Key}' is listed twice.";
                if (i.TryGetValue("input", out var v) && v.Kind == PortKind.Table)
                    foreach (var k in cats.Distinct())
                        if (v.Table.Schema.Contains(field + "_" + k)) yield return $"The input already has a field '{field}_{k}'.";
            }

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int f = t.Index(c.Param<string>("field"));
                var cats = List(c, "categories");
                var schema = OutputSchema("output", new Dictionary<string, Schema> { ["input"] = t.Schema }, c.Parameters);
                var rows = t.Rows.Select(r => r.Concat(cats.Select(k => (object)(r[f] != null && DataValues.ToCanonicalString(r[f]) == k))).ToArray()).ToList();
                return OperatorResult.Single("output", new RowSet(schema, rows));
            }

            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
            {
                var field = (string)p["field"];
                return Rebuild(s["input"], null, ParamFields(p, "categories").Select(k => new Field(field + "_" + k, DataType.Bool, false)).ToArray());
            }
        }

        private sealed class CleanText : OperatorBase
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "clean_text", Domain = "data-processing",
                Description = "Trims, collapses internal whitespace and optionally lower-cases text fields; empty text becomes missing.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut() },
                Parameters = new[] { Fields("fields", "Text fields"), new OperatorParameter("lower", DataType.Bool, "Lower-case (invariant culture)", false, false) }
            };

            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p) => MissingFields(i, "input", ParamFields(p, "fields"));

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                var idx = List(c, "fields").Select(t.Index).ToArray();
                bool lower = c.Param<bool>("lower");
                var rows = t.Rows.Select(r =>
                {
                    var o = (object[])r.Clone();
                    foreach (var i in idx)
                    {
                        if (!(o[i] is string s)) continue;
                        s = string.Join(" ", s.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
                        if (lower) s = s.ToLowerInvariant();
                        o[i] = s.Length == 0 ? null : s;
                    }
                    return o;
                }).ToList();
                return OperatorResult.Single("output", new RowSet(t.Schema, rows));
            }

            public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p) => s["input"];
        }

        // ── Statistics ─────────────────────────────────────────────

        private sealed class Describe : OperatorBase
        {
            private static readonly Schema Out = Schema.Builder().Add("field", DataType.String).Add("count", DataType.Int64).Add("missing", DataType.Int64)
                .Add("mean", DataType.Float64).Add("std", DataType.Float64).Add("min", DataType.Float64).Add("q1", DataType.Float64)
                .Add("median", DataType.Float64).Add("q3", DataType.Float64).Add("max", DataType.Float64).Build();

            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "describe", Domain = "statistics", Cost = CostHint.NLogN,
                Description = "Distribution summary of every numeric field: count, missing, mean, standard deviation, min, quartiles, max.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut("output", Out) }
            };

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                var rows = new List<object[]>();
                foreach (var f in t.Schema.Fields.Where(f => f.Type.IsNumeric))
                {
                    var xs = t.Numbers(f.Name).OrderBy(x => x).ToArray();
                    int n = xs.Length;
                    double? mean = n > 0 ? xs.Average() : (double?)null;
                    double? std = n > 1 ? Math.Sqrt(xs.Sum(x => (x - mean.Value) * (x - mean.Value)) / (n - 1)) : (double?)null;
                    rows.Add(new object[] { f.Name, (long)n, (long)(t.Count - n), mean, std, n > 0 ? xs[0] : (double?)null, Quantile(xs, 0.25), Quantile(xs, 0.5), Quantile(xs, 0.75), n > 0 ? xs[n - 1] : (double?)null });
                }
                return OperatorResult.Single("output", RowSet.Build(Out, rows));
            }

            /// <summary>Linear interpolation between closest ranks (type 7).</summary>
            internal static double? Quantile(double[] sorted, double q)
            {
                if (sorted.Length == 0) return null;
                double h = (sorted.Length - 1) * q;
                int lo = (int)Math.Floor(h);
                return lo + 1 < sorted.Length ? sorted[lo] + (h - lo) * (sorted[lo + 1] - sorted[lo]) : sorted[lo];
            }
        }

        private sealed class Correlation : OperatorBase
        {
            private static readonly Schema Out = Schema.Builder().Add("a", DataType.String).Add("b", DataType.String).Add("pearson", DataType.Float64).Add("n", DataType.Int64).Build();

            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "correlation", Domain = "statistics", Cost = CostHint.Quadratic,
                Description = "Pearson correlation of every pair of the given numeric fields, over rows where both are present.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut("output", Out) },
                Parameters = new[] { Fields("fields", "Numeric fields") }
            };

            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "input", ParamFields(p, "fields")).Concat(NonNumeric(i, "input", ParamFields(p, "fields")));

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                var fields = List(c, "fields");
                var rows = new List<object[]>();
                for (int x = 0; x < fields.Count; x++)
                    for (int y = x; y < fields.Count; y++)
                    {
                        int i = t.Index(fields[x]), j = t.Index(fields[y]);
                        var pairs = t.Rows.Where(r => r[i] != null && r[j] != null).Select(r => (TypeRules.ToDouble(r[i]), TypeRules.ToDouble(r[j]))).ToList();
                        rows.Add(new object[] { fields[x], fields[y], Pearson(pairs), (long)pairs.Count });
                    }
                return OperatorResult.Single("output", RowSet.Build(Out, rows));
            }

            private static double? Pearson(List<(double X, double Y)> p)
            {
                if (p.Count < 2) return null;
                double mx = p.Average(v => v.X), my = p.Average(v => v.Y);
                double sxy = p.Sum(v => (v.X - mx) * (v.Y - my)), sxx = p.Sum(v => (v.X - mx) * (v.X - mx)), syy = p.Sum(v => (v.Y - my) * (v.Y - my));
                return sxx == 0 || syy == 0 ? (double?)null : sxy / Math.Sqrt(sxx * syy);
            }
        }

        private sealed class LinearRegression : SlicedOperatorBase
        {
            private static readonly Schema Out = Schema.Builder().Add("term", DataType.String).Add("coefficient", DataType.Float64).Build();

            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "linear_regression", Domain = "statistics", Cost = CostHint.Linear,
                Description = "Ordinary least squares: target ~ intercept + features, over complete rows. Outputs coefficients; metrics r2 and n.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut("coefficients", Out) },
                Parameters = new[] { Text("target", "Numeric field to predict"), Fields("features", "Numeric predictor fields") }
            };

            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
                => MissingFields(i, "input", ParamFields(p, "target", "features")).Concat(NonNumeric(i, "input", ParamFields(p, "target", "features")));

            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var s = c.Slicer;
                var t = c.Table("input");
                var feats = List(c, "features");
                int yi = t.Index(c.Param<string>("target"));
                var xi = feats.Select(t.Index).ToArray();
                var data = new List<(double[] X, double Y)>();
                foreach (var r in t.Rows)
                {
                    if (r[yi] != null && xi.All(i => r[i] != null)) data.Add((new[] { 1.0 }.Concat(xi.Select(i => TypeRules.ToDouble(r[i]))).ToArray(), TypeRules.ToDouble(r[yi])));
                    if (s.Tick()) yield return null;
                }
                int k = feats.Count + 1;
                if (data.Count < k) throw new OperatorException($"Need at least {k} complete rows, have {data.Count}.");
                // Standardize the features (and centre the target) before solving the normal equations:
                // large offsets and tiny units are both well conditioned then.
                int m = feats.Count;
                var mu = new double[m];
                var sd = new double[m];
                for (int j = 0; j < m; j++)
                {
                    mu[j] = data.Average(d => d.X[j + 1]);
                    sd[j] = Math.Sqrt(data.Sum(d => (d.X[j + 1] - mu[j]) * (d.X[j + 1] - mu[j])) / data.Count);
                    if (sd[j] == 0) throw new OperatorException($"Feature '{feats[j]}' is constant; the regression has no unique solution.");
                    if (s.Due) yield return null;
                }
                double yMean = data.Average(d => d.Y);
                var ztz = new double[m, m];
                var zty = new double[m];
                foreach (var (x, y) in data)
                {
                    for (int a = 0; a < m; a++)
                    {
                        double za = (x[a + 1] - mu[a]) / sd[a];
                        zty[a] += za * (y - yMean);
                        for (int bb = 0; bb < m; bb++) ztz[a, bb] += za * (x[bb + 1] - mu[bb]) / sd[bb];
                    }
                    if (s.Tick()) yield return null;
                }
                var gamma = Solve(ztz, zty) ?? throw new OperatorException("The features are collinear; the regression has no unique solution.");
                var beta = new double[k];
                for (int j = 0; j < m; j++) beta[j + 1] = gamma[j] / sd[j];
                beta[0] = yMean - Enumerable.Range(0, m).Sum(j => beta[j + 1] * mu[j]);
                double mean = data.Average(d => d.Y);
                double ssTot = data.Sum(d => (d.Y - mean) * (d.Y - mean));
                if (s.Due) yield return null;
                double ssRes = data.Sum(d => { double p = 0; for (int a = 0; a < k; a++) p += beta[a] * d.X[a]; return (d.Y - p) * (d.Y - p); });
                var rows = new List<object[]> { new object[] { "intercept", beta[0] } };
                for (int a = 0; a < feats.Count; a++) rows.Add(new object[] { feats[a], beta[a + 1] });
                yield return OperatorResult.Single("coefficients", RowSet.Build(Out, rows), new Dictionary<string, object>
                {
                    ["r2"] = ssTot == 0 ? 1.0 : 1 - ssRes / ssTot,
                    ["n"] = (long)data.Count
                });
            }

            /// <summary>Gaussian elimination with partial pivoting.</summary>
            private static double[] Solve(double[,] a, double[] b)
            {
                int n = b.Length;
                var m = (double[,])a.Clone();
                var v = (double[])b.Clone();
                // Singular relative to the column's own scale, so small-unit features are not mistaken for collinear ones.
                var scale = new double[n];
                for (int c = 0; c < n; c++) for (int r = 0; r < n; r++) scale[c] = Math.Max(scale[c], Math.Abs(m[r, c]));
                for (int col = 0; col < n; col++)
                {
                    int piv = col;
                    for (int r = col + 1; r < n; r++) if (Math.Abs(m[r, col]) > Math.Abs(m[piv, col])) piv = r;
                    if (scale[col] == 0 || Math.Abs(m[piv, col]) <= 1e-12 * scale[col]) return null;
                    for (int c = 0; c < n; c++) { var tmp = m[col, c]; m[col, c] = m[piv, c]; m[piv, c] = tmp; }
                    { var tmp = v[col]; v[col] = v[piv]; v[piv] = tmp; }
                    for (int r = col + 1; r < n; r++)
                    {
                        double f = m[r, col] / m[col, col];
                        for (int c = col; c < n; c++) m[r, c] -= f * m[col, c];
                        v[r] -= f * v[col];
                    }
                }
                var x = new double[n];
                for (int r = n - 1; r >= 0; r--)
                {
                    double s = v[r];
                    for (int c = r + 1; c < n; c++) s -= m[r, c] * x[c];
                    x[r] = s / m[r, r];
                }
                return x;
            }
        }

        private sealed class TTest : OperatorBase
        {
            private static readonly Schema Out = Schema.Builder().Add("t", DataType.Float64).Add("df", DataType.Float64).Add("p_value", DataType.Float64)
                .Add("mean_a", DataType.Float64).Add("mean_b", DataType.Float64).Add("n_a", DataType.Int64).Add("n_b", DataType.Int64).Build();

            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "t_test", Domain = "statistics",
                Description = "Welch's two-sample t-test (two-sided) of a numeric field between two groups.",
                Inputs = new[] { TableIn() }, Outputs = new[] { TableOut("output", Out) },
                Parameters = new[] { Text("field", "Numeric field"), Text("group", "Field holding the group"), Text("a", "First group value"), Text("b", "Second group value") }
            };

            protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p) => MissingFields(i, "input", ParamFields(p, "field", "group"));

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var t = c.Table("input");
                int f = t.Index(c.Param<string>("field")), g = t.Index(c.Param<string>("group"));
                double[] Group(string v) => t.Rows.Where(r => r[f] != null && DataValues.ToCanonicalString(r[g]) == v).Select(r => TypeRules.ToDouble(r[f])).ToArray();
                var a = Group(c.Param<string>("a"));
                var b = Group(c.Param<string>("b"));
                if (a.Length < 2 || b.Length < 2) throw new OperatorException("Each group needs at least two values.");
                double ma = a.Average(), mb = b.Average();
                double va = a.Sum(x => (x - ma) * (x - ma)) / (a.Length - 1), vb = b.Sum(x => (x - mb) * (x - mb)) / (b.Length - 1);
                double se2 = va / a.Length + vb / b.Length;
                double tStat = (ma - mb) / Math.Sqrt(se2);
                double df = se2 * se2 / (Math.Pow(va / a.Length, 2) / (a.Length - 1) + Math.Pow(vb / b.Length, 2) / (b.Length - 1));
                double p = StudentTTwoSided(tStat, df);
                return OperatorResult.Single("output", RowSet.Build(Out, new[] { new object[] { tStat, df, p, ma, mb, (long)a.Length, (long)b.Length } }));
            }

            /// <summary>P(|T| ≥ |t|) = I_{df/(df+t²)}(df/2, 1/2).</summary>
            internal static double StudentTTwoSided(double t, double df) => IncompleteBeta(df / (df + t * t), df / 2, 0.5);

            /// <summary>Regularized incomplete beta function (continued fraction, Numerical Recipes).</summary>
            internal static double IncompleteBeta(double x, double a, double b)
            {
                if (x <= 0) return 0;
                if (x >= 1) return 1;
                double lbeta = LogGamma(a + b) - LogGamma(a) - LogGamma(b) + a * Math.Log(x) + b * Math.Log(1 - x);
                double front = Math.Exp(lbeta);
                return x < (a + 1) / (a + b + 2) ? front * BetaCf(x, a, b) / a : 1 - front * BetaCf(1 - x, b, a) / b;
            }

            private static double BetaCf(double x, double a, double b)
            {
                const double eps = 1e-14, tiny = 1e-300;
                double qab = a + b, qap = a + 1, qam = a - 1, c = 1, d = 1 - qab * x / qap;
                if (Math.Abs(d) < tiny) d = tiny;
                d = 1 / d;
                double h = d;
                for (int m = 1; m <= 300; m++)
                {
                    int m2 = 2 * m;
                    double aa = m * (b - m) * x / ((qam + m2) * (a + m2));
                    d = 1 + aa * d; if (Math.Abs(d) < tiny) d = tiny;
                    c = 1 + aa / c; if (Math.Abs(c) < tiny) c = tiny;
                    d = 1 / d; h *= d * c;
                    aa = -(a + m) * (qab + m) * x / ((a + m2) * (qap + m2));
                    d = 1 + aa * d; if (Math.Abs(d) < tiny) d = tiny;
                    c = 1 + aa / c; if (Math.Abs(c) < tiny) c = tiny;
                    d = 1 / d;
                    double del = d * c;
                    h *= del;
                    if (Math.Abs(del - 1) < eps) break;
                }
                return h;
            }

            private static double LogGamma(double x)
            {
                double[] c = { 76.18009172947146, -86.50532032941677, 24.01409824083091, -1.231739572450155, 0.1208650973866179e-2, -0.5395239384953e-5 };
                double y = x, tmp = x + 5.5;
                tmp -= (x + 0.5) * Math.Log(tmp);
                double ser = 1.000000000190015;
                foreach (var v in c) ser += v / ++y;
                return -tmp + Math.Log(2.5066282746310005 * ser / x);
            }
        }

        // ── Graph analytics ────────────────────────────────────────

        private abstract class GraphOperator : OperatorBase
        {
            internal static (List<string> Nodes, Dictionary<string, List<string>> Out, Dictionary<string, List<string>> In) Adjacency(GraphInput g, bool undirected)
            {
                var nodes = g.NodeIds.ToList();
                var outs = nodes.ToDictionary(n => n, _ => new List<string>(), StringComparer.Ordinal);
                var ins = nodes.ToDictionary(n => n, _ => new List<string>(), StringComparer.Ordinal);
                foreach (var e in g.EdgeList)
                {
                    if (!outs.ContainsKey(e.From) || !outs.ContainsKey(e.To)) continue;
                    outs[e.From].Add(e.To); ins[e.To].Add(e.From);
                    if (undirected && e.From != e.To) { outs[e.To].Add(e.From); ins[e.From].Add(e.To); }
                }
                return (nodes, outs, ins);
            }

            internal static RowSet Scores(string column, DataType type, IEnumerable<(string Node, object Value)> values)
            {
                var schema = Schema.Builder().Key("node_id", DataType.String).Add(column, type).Build();
                return RowSet.Build(schema, values.OrderBy(v => v.Node, StringComparer.Ordinal).Select(v => new object[] { v.Node, v.Value }));
            }
        }

        /// <summary>Graph operators that run in slices (9D-01); same results as the one-go form.</summary>
        private abstract class SlicedGraphOperator : SlicedOperatorBase
        {
            protected sealed class Adj
            {
                public List<string> Nodes;
                public Dictionary<string, List<string>> Out, In;
            }

            /// <summary><see cref="GraphOperator.Adjacency"/>, a slice of edges at a time.</summary>
            protected static IEnumerable<OperatorResult> Adjacency(GraphInput g, bool undirected, OperatorSlicer s, Adj a)
            {
                // = g.NodeIds.ToList() and two ToDictionary calls, a slice at a time.
                var nodes = new List<string>(g.Nodes.Count);
                int key = g.Nodes.Index(g.NodeKey);
                foreach (var row in g.Nodes.Rows)
                {
                    nodes.Add(DataValues.ToCanonicalString(row[key]));
                    if (s.Tick()) yield return null;
                }
                var outs = new Dictionary<string, List<string>>(nodes.Count, StringComparer.Ordinal);
                var ins = new Dictionary<string, List<string>>(nodes.Count, StringComparer.Ordinal);
                foreach (var n in nodes)
                {
                    outs.Add(n, new List<string>());
                    ins.Add(n, new List<string>());
                    if (s.Tick()) yield return null;
                }
                foreach (var e in g.EdgeList)
                {
                    if (s.Tick()) yield return null;
                    if (!outs.ContainsKey(e.From) || !outs.ContainsKey(e.To)) continue;
                    outs[e.From].Add(e.To); ins[e.To].Add(e.From);
                    if (undirected && e.From != e.To) { outs[e.To].Add(e.From); ins[e.From].Add(e.To); }
                }
                a.Nodes = nodes; a.Out = outs; a.In = ins;
            }

            /// <summary><see cref="GraphOperator.Scores"/>: sorted once, rows normalized in slices.</summary>
            protected static IEnumerable<OperatorResult> Scores(string column, DataType type, IEnumerable<(string Node, object Value)> values, OperatorSlicer s, Action<RowSet> done)
            {
                var schema = Schema.Builder().Key("node_id", DataType.String).Add(column, type).Build();
                var sorted = new List<(string Node, object Value)>();
                foreach (var v in values)
                {
                    sorted.Add(v);
                    if (s.Tick()) yield return null;
                }
                foreach (var step in Sliced.Sort(sorted, (x, y) => string.CompareOrdinal(x.Node, y.Node), s)) yield return step;
                foreach (var step in Sliced.Build(schema, sorted.Select(v => new object[] { v.Node, v.Value }), s, done)) yield return step;
            }
        }

        private sealed class PageRank : SlicedGraphOperator
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "pagerank", Domain = "graph", Cost = CostHint.Linear,
                Description = "PageRank by power iteration; dangling nodes spread their rank evenly. Scores sum to 1.",
                Inputs = new[] { GraphIn() }, Outputs = new[] { TableOut("scores", Schema.Builder().Key("node_id", DataType.String).Add("pagerank", DataType.Float64).Build()) },
                Parameters = new[]
                {
                    new OperatorParameter("damping", DataType.Float64, "Damping factor", false, 0.85),
                    new OperatorParameter("iterations", DataType.Int32, "Maximum iterations", false, 100),
                    new OperatorParameter("tolerance", DataType.Float64, "Stop when the L1 change is below this", false, 1e-10)
                }
            };

            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var s = c.Slicer;
                var a = new Adj();
                foreach (var step in Adjacency(c.Graph("graph"), false, s, a)) yield return step;
                var (nodes, outs) = (a.Nodes, a.Out);
                int n = nodes.Count;
                if (n == 0) { yield return OperatorResult.Single("scores", GraphOperator.Scores("pagerank", DataType.Float64, Array.Empty<(string, object)>())); yield break; }
                double d = c.Param<double>("damping");
                var rank = new Dictionary<string, double>(n, StringComparer.Ordinal);
                foreach (var x in nodes) { rank.Add(x, 1.0 / n); if (s.Tick()) yield return null; }
                int iter = 0;
                double change = 1;
                int max = c.Param<int>("iterations");
                for (; iter < max && change > c.Param<double>("tolerance"); iter++)
                {
                    ct.ThrowIfCancellationRequested();
                    // = nodes.Where(dangling).Sum(rank): from zero, in node order.
                    double dangling = 0;
                    foreach (var x in nodes) { if (outs[x].Count == 0) dangling += rank[x]; if (s.Tick()) yield return null; }
                    var next = new Dictionary<string, double>(n, StringComparer.Ordinal);
                    foreach (var x in nodes) { next.Add(x, (1 - d) / n + d * dangling / n); if (s.Tick()) yield return null; }
                    foreach (var x in nodes)
                    {
                        var targets = outs[x];
                        foreach (var y in targets) { next[y] += d * rank[x] / targets.Count; if (s.Tick()) yield return null; }
                        if (s.Tick()) yield return null;
                    }
                    // = nodes.Sum(|next - rank|): from zero, in node order.
                    change = 0;
                    foreach (var x in nodes) { change += Math.Abs(next[x] - rank[x]); if (s.Tick()) yield return null; }
                    rank = next;
                    c.Report((double)(iter + 1) / max);
                    if (s.Due) yield return null;
                }
                RowSet scores = null;
                foreach (var step in Scores("pagerank", DataType.Float64, rank.Select(kv => (kv.Key, (object)kv.Value)), s, r => scores = r)) yield return step;
                yield return OperatorResult.Single("scores", scores,
                    new Dictionary<string, object> { ["iterations"] = (long)iter, ["converged"] = change <= c.Param<double>("tolerance") });
            }
        }

        private sealed class DegreeCentrality : GraphOperator
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "degree_centrality", Domain = "graph", Cost = CostHint.Linear,
                Description = "In-, out- and total degree per node.",
                Inputs = new[] { GraphIn() },
                Outputs = new[] { TableOut("scores", Schema.Builder().Key("node_id", DataType.String).Add("in_degree", DataType.Int64).Add("out_degree", DataType.Int64).Add("degree", DataType.Int64).Build()) }
            };

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var (nodes, outs, ins) = Adjacency(c.Graph("graph"), undirected: false);
                var schema = Descriptor.Outputs[0].Schema;
                return OperatorResult.Single("scores", RowSet.Build(schema, nodes.OrderBy(x => x, StringComparer.Ordinal)
                    .Select(x => new object[] { x, (long)ins[x].Count, (long)outs[x].Count, (long)(ins[x].Count + outs[x].Count) })));
            }
        }

        private sealed class Betweenness : SlicedGraphOperator
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "betweenness_centrality", Domain = "graph", Cost = CostHint.Quadratic,
                Description = "Betweenness centrality (Brandes, unweighted). Directed unless 'undirected' is set; not normalized.",
                Inputs = new[] { GraphIn() }, Outputs = new[] { TableOut("scores", Schema.Builder().Key("node_id", DataType.String).Add("betweenness", DataType.Float64).Build()) },
                Parameters = new[] { new OperatorParameter("undirected", DataType.Bool, "Treat edges as undirected", false, false) }
            };

            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var sl = c.Slicer;
                bool und = c.Param<bool>("undirected");
                var a = new Adj();
                foreach (var step in Adjacency(c.Graph("graph"), und, sl, a)) yield return step;
                var (nodes, outs) = (a.Nodes, a.Out);
                var cb = nodes.ToDictionary(x => x, _ => 0.0, StringComparer.Ordinal);
                int done = 0;
                foreach (var s in nodes)
                {
                    ct.ThrowIfCancellationRequested();
                    var stack = new Stack<string>();
                    var pred = nodes.ToDictionary(x => x, _ => new List<string>(), StringComparer.Ordinal);
                    var sigma = nodes.ToDictionary(x => x, _ => 0.0, StringComparer.Ordinal);
                    var dist = nodes.ToDictionary(x => x, _ => -1, StringComparer.Ordinal);
                    sigma[s] = 1; dist[s] = 0;
                    var q = new Queue<string>();
                    q.Enqueue(s);
                    while (q.Count > 0)
                    {
                        var v = q.Dequeue();
                        stack.Push(v);
                        foreach (var w in outs[v].Distinct())
                        {
                            if (dist[w] < 0) { dist[w] = dist[v] + 1; q.Enqueue(w); }
                            if (dist[w] == dist[v] + 1) { sigma[w] += sigma[v]; pred[w].Add(v); }
                        }
                        if (sl.Tick()) yield return null;
                    }
                    var delta = nodes.ToDictionary(x => x, _ => 0.0, StringComparer.Ordinal);
                    while (stack.Count > 0)
                    {
                        var w = stack.Pop();
                        foreach (var v in pred[w]) delta[v] += sigma[v] / sigma[w] * (1 + delta[w]);
                        if (w != s) cb[w] += delta[w];
                        if (sl.Tick()) yield return null;
                    }
                    c.Report((double)++done / nodes.Count);
                    if (sl.Due) yield return null;
                }
                if (und) foreach (var k in cb.Keys.ToList()) cb[k] /= 2;
                RowSet scores = null;
                foreach (var step in Scores("betweenness", DataType.Float64, cb.Select(kv => (kv.Key, (object)kv.Value)), sl, r => scores = r)) yield return step;
                yield return OperatorResult.Single("scores", scores);
            }
        }

        private sealed class ConnectedComponents : SlicedGraphOperator
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "connected_components", Domain = "graph", Cost = CostHint.Linear,
                Description = "Weakly connected components; each node gets the smallest node id of its component.",
                Inputs = new[] { GraphIn() }, Outputs = new[] { TableOut("components", Schema.Builder().Key("node_id", DataType.String).Add("component", DataType.String).Build()) }
            };

            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var sl = c.Slicer;
                var a = new Adj();
                foreach (var step in Adjacency(c.Graph("graph"), true, sl, a)) yield return step;
                var (nodes, outs) = (a.Nodes, a.Out);
                var comp = new Dictionary<string, string>(StringComparer.Ordinal);
                var ordered = nodes.ToList();   // = nodes.OrderBy(ordinal), sorted in slices (ids are unique)
                foreach (var step in Sliced.Sort(ordered, string.CompareOrdinal, sl)) yield return step;
                foreach (var s in ordered)
                {
                    if (sl.Tick()) yield return null;
                    if (comp.ContainsKey(s)) continue;
                    ct.ThrowIfCancellationRequested();
                    var q = new Queue<string>(); q.Enqueue(s); comp[s] = s;
                    while (q.Count > 0)
                        foreach (var w in outs[q.Dequeue()])
                        {
                            if (!comp.ContainsKey(w)) { comp[w] = s; q.Enqueue(w); }
                            if (sl.Tick()) yield return null;
                        }
                }
                RowSet components = null;
                foreach (var step in Scores("component", DataType.String, comp.Select(kv => (kv.Key, (object)kv.Value)), sl, r => components = r)) yield return step;
                var distinct = new HashSet<string>(StringComparer.Ordinal);
                foreach (var v in comp.Values) { distinct.Add(v); if (sl.Tick()) yield return null; }
                yield return OperatorResult.Single("components", components,
                    new Dictionary<string, object> { ["count"] = (long)distinct.Count });
            }
        }

        private sealed class LabelPropagation : SlicedGraphOperator
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "label_propagation", Domain = "graph", Cost = CostHint.Linear, Deterministic = true,
                Description = "Community detection by label propagation (undirected). Ties break by smallest label and nodes update in a seeded order, so a given seed always gives the same communities.",
                Inputs = new[] { GraphIn() }, Outputs = new[] { TableOut("communities", Schema.Builder().Key("node_id", DataType.String).Add("community", DataType.String).Build()) },
                Parameters = new[] { new OperatorParameter("iterations", DataType.Int32, "Maximum rounds", false, 50) }
            };

            protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
            {
                var s = c.Slicer;
                var a = new Adj();
                foreach (var step in Adjacency(c.Graph("graph"), true, s, a)) yield return step;
                var (nodes, outs) = (a.Nodes, a.Out);
                var label = new Dictionary<string, string>(nodes.Count, StringComparer.Ordinal);
                foreach (var x in nodes) { label.Add(x, x); if (s.Tick()) yield return null; }
                var order = nodes.ToList();   // = nodes.OrderBy(ordinal), sorted in slices (ids are unique)
                foreach (var step in Sliced.Sort(order, string.CompareOrdinal, s)) yield return step;
                bool changed = true;
                int rounds = 0;
                for (; rounds < c.Param<int>("iterations") && changed; rounds++)
                {
                    ct.ThrowIfCancellationRequested();
                    changed = false;
                    // order.OrderBy(_ => c.Random.Next()): keys drawn in order, then a stable sort by key.
                    var keyed = new List<(string V, int K)>(order.Count);
                    foreach (var v in order) { keyed.Add((v, c.Random.Next())); if (s.Tick()) yield return null; }
                    foreach (var step in Sliced.Sort(keyed, (x, y) => x.K.CompareTo(y.K), s)) yield return step;
                    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var (v, _) in keyed)
                    {
                        if (s.Tick()) yield return null;
                        var neighbours = outs[v];
                        if (neighbours.Count == 0) continue;
                        // = GroupBy(label).OrderByDescending(count).ThenBy(label, ordinal).First(): the most
                        // frequent neighbour label, ties to the smallest; counted a slice at a time.
                        counts.Clear();
                        foreach (var w in neighbours)
                        {
                            var lw = label[w];
                            counts[lw] = counts.TryGetValue(lw, out var k) ? k + 1 : 1;
                            if (s.Tick()) yield return null;
                        }
                        string best = null;
                        int bestCount = 0;
                        foreach (var kv in counts)
                            if (kv.Value > bestCount || (kv.Value == bestCount && string.CompareOrdinal(kv.Key, best) < 0)) { best = kv.Key; bestCount = kv.Value; }
                        if (best != label[v]) { label[v] = best; changed = true; }
                    }
                    c.Report((double)(rounds + 1) / c.Param<int>("iterations"));
                }
                RowSet communities = null;
                foreach (var step in Scores("community", DataType.String, label.Select(kv => (kv.Key, (object)kv.Value)), s, r => communities = r)) yield return step;
                var distinct = new HashSet<string>(StringComparer.Ordinal);
                foreach (var v in label.Values) { distinct.Add(v); if (s.Tick()) yield return null; }
                yield return OperatorResult.Single("communities", communities,
                    new Dictionary<string, object> { ["rounds"] = (long)rounds, ["communities"] = (long)distinct.Count });
            }
        }

        private sealed class SingleSourceDistances : GraphOperator
        {
            public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
            {
                Name = "shortest_paths", Domain = "graph", Cost = CostHint.NLogN,
                Description = "Distance from one node to every reachable node (hops, or a non-negative numeric edge weight).",
                Inputs = new[] { GraphIn() }, Outputs = new[] { TableOut("distances", Schema.Builder().Key("node_id", DataType.String).Add("distance", DataType.Float64).Add("previous", DataType.String).Build()) },
                Parameters = new[] { Text("source", "Start node id"), Text("weight", "Numeric edge field used as length", required: false), new OperatorParameter("undirected", DataType.Bool, null, false, false) }
            };

            protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
            {
                var g = c.Graph("graph");
                string weight = c.Param<string>("weight");
                bool und = c.Param<bool>("undirected");
                var adj = g.NodeIds.ToDictionary(x => x, _ => new List<(string To, double W)>(), StringComparer.Ordinal);
                foreach (var e in g.EdgeList)
                {
                    if (!adj.ContainsKey(e.From) || !adj.ContainsKey(e.To)) continue;
                    double w = 1;
                    if (weight != null)
                    {
                        var wv = e.Row[g.Edges.Index(weight)];
                        if (wv == null) continue;
                        w = TypeRules.ToDouble(wv);
                        if (w < 0) throw new OperatorException($"Edge {e.Id} has a negative weight.");
                    }
                    adj[e.From].Add((e.To, w));
                    if (und) adj[e.To].Add((e.From, w));
                }
                string src = c.Param<string>("source");
                if (!adj.ContainsKey(src)) throw new OperatorException($"Node '{src}' does not exist.");
                var dist = new Dictionary<string, double>(StringComparer.Ordinal) { [src] = 0 };
                var prev = new Dictionary<string, string>(StringComparer.Ordinal) { [src] = null };
                var done = new HashSet<string>(StringComparer.Ordinal);
                var pq = new SortedSet<(double, string)>(Comparer<(double, string)>.Create((a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : string.CompareOrdinal(a.Item2, b.Item2))) { (0, src) };
                while (pq.Count > 0)
                {
                    var (d, v) = pq.Min; pq.Remove(pq.Min);
                    if (!done.Add(v)) continue;
                    foreach (var (to, w) in adj[v])
                        if (!dist.TryGetValue(to, out var old) || d + w < old)
                        {
                            if (dist.ContainsKey(to)) pq.Remove((old, to));
                            dist[to] = d + w; prev[to] = v; pq.Add((d + w, to));
                        }
                }
                var schema = Descriptor.Outputs[0].Schema;
                return OperatorResult.Single("distances", RowSet.Build(schema, dist.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new object[] { kv.Key, kv.Value, prev[kv.Key] })));
            }
        }
    }
}
