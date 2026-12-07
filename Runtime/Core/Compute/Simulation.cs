using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Compute
{
    /// <summary>
    /// Base for simulations (SPEC §7.3 Simulation: 场景输入、执行、状态轨迹). Parameters give the
    /// default scenario; an optional <c>scenarios</c> table runs several at once (one row each, a
    /// <c>scenario</c> column plus columns overriding parameters). The output <c>trajectory</c>
    /// table holds the state after every step: scenario, step, time and the state fields.
    /// </summary>
    public abstract class SimulationOperator : OperatorBase
    {
        protected SimulationOperator(string name, string description, IReadOnlyList<Field> state, params OperatorParameter[] parameters)
        {
            StateFields = state;
            var b = Schema.Builder().Add("scenario", DataType.String).Add("step", DataType.Int32).Add("time", DataType.Float64);
            foreach (var f in state) b.Add(f);
            TrajectorySchema = b.Build();
            Descriptor = new OperatorDescriptor
            {
                Name = name, Domain = "simulation", Description = description, Cost = CostHint.Linear,
                Inputs = new[] { new PortDescriptor("scenarios", PortKind.Table, "One row per scenario: 'scenario' and parameter overrides", optional: true) },
                Outputs = new[] { new PortDescriptor("trajectory", PortKind.Table, "State after each step", schema: TrajectorySchema) },
                Parameters = new[]
                {
                    new OperatorParameter("steps", DataType.Int32, "Number of steps", false, 100),
                    new OperatorParameter("dt", DataType.Float64, "Time per step", false, 1.0)
                }.Concat(parameters).ToArray()
            };
        }

        public override OperatorDescriptor Descriptor { get; }
        public IReadOnlyList<Field> StateFields { get; }
        public Schema TrajectorySchema { get; }

        /// <summary>The state at time 0 for a scenario.</summary>
        protected abstract double[] Initial(IReadOnlyDictionary<string, object> scenario);

        /// <summary>The state after one step of length <paramref name="dt"/>.</summary>
        protected abstract double[] Step(double[] state, double time, double dt, IReadOnlyDictionary<string, object> scenario);

        protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> inputs, IReadOnlyDictionary<string, object> p)
        {
            if (p.TryGetValue("steps", out var s) && s is int n && (n < 0 || n > 10_000_000)) yield return "steps must be between 0 and 10,000,000.";
            if (p.TryGetValue("dt", out var d) && d is double dt && !(dt > 0)) yield return "dt must be positive.";
            if (inputs.TryGetValue("scenarios", out var v) && v.Kind == PortKind.Table)
                foreach (var f in v.Table.Schema.Fields.Where(f => f.Name != "scenario" && Descriptor.Parameters.All(x => x.Name != f.Name)))
                    yield return $"Scenario column '{f.Name}' is not a parameter of '{Descriptor.Name}'.";
        }

        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            var scenarios = new List<(string Name, Dictionary<string, object> Values)>();
            if (c.Inputs.TryGetValue("scenarios", out var input) && input.Kind == PortKind.Table)
                foreach (var row in input.Table.Rows)
                {
                    var values = new Dictionary<string, object>(c.Parameters.ToDictionary(k => k.Key, k => k.Value), StringComparer.Ordinal);
                    string name = null;
                    for (int i = 0; i < input.Table.Schema.Fields.Count; i++)
                    {
                        var f = input.Table.Schema.Fields[i];
                        if (f.Name == "scenario") name = DataValues.ToCanonicalString(row[i]);
                        else if (row[i] != null) values[f.Name] = row[i];
                    }
                    scenarios.Add((name ?? "scenario" + (scenarios.Count + 1), values));
                }
            else scenarios.Add(("default", c.Parameters.ToDictionary(k => k.Key, k => k.Value)));

            var rows = new List<object[]>();
            int total = scenarios.Count * Math.Max(1, c.Param<int>("steps"));
            int done = 0;
            foreach (var (name, values) in scenarios)
            {
                int steps = values.TryGetValue("steps", out var st) ? Convert.ToInt32(st) : c.Param<int>("steps");
                double dt = values.TryGetValue("dt", out var dv) ? TypeRules.ToDouble(dv) : c.Param<double>("dt");
                var state = Initial(values);
                rows.Add(Row(name, 0, 0, state));
                for (int k = 1; k <= steps; k++)
                {
                    if ((k & 255) == 0) { ct.ThrowIfCancellationRequested(); c.Report((double)(done + k) / total); }
                    state = Step(state, (k - 1) * dt, dt, values);
                    rows.Add(Row(name, k, k * dt, state));
                }
                done += steps;
            }
            return OperatorResult.Single("trajectory", new RowSet(TrajectorySchema, rows), new Dictionary<string, object> { ["scenarios"] = (long)scenarios.Count });
        }

        private static object[] Row(string scenario, int step, double time, double[] state)
        {
            var r = new object[3 + state.Length];
            r[0] = scenario; r[1] = step; r[2] = time;
            for (int i = 0; i < state.Length; i++) r[3 + i] = state[i];
            return r;
        }

        protected static double P(IReadOnlyDictionary<string, object> s, string name) => TypeRules.ToDouble(s[name]);
    }

    /// <summary>The SIR epidemic model (Kermack–McKendrick), integrated with fourth-order Runge–Kutta.</summary>
    internal sealed class SirSimulation : SimulationOperator
    {
        public SirSimulation() : base("sir_epidemic",
            "SIR epidemic: susceptible, infected, recovered over time for transmission rate beta and recovery rate gamma (per unit time).",
            new[] { new Field("susceptible", DataType.Float64), new Field("infected", DataType.Float64), new Field("recovered", DataType.Float64) },
            new OperatorParameter("beta", DataType.Float64, "Transmission rate", false, 0.3),
            new OperatorParameter("gamma", DataType.Float64, "Recovery rate", false, 0.1),
            new OperatorParameter("population", DataType.Float64, "Population size", false, 1000.0),
            new OperatorParameter("initial_infected", DataType.Float64, "Infected at time 0", false, 1.0))
        { }

        protected override double[] Initial(IReadOnlyDictionary<string, object> s)
            => new[] { P(s, "population") - P(s, "initial_infected"), P(s, "initial_infected"), 0.0 };

        protected override double[] Step(double[] y, double t, double dt, IReadOnlyDictionary<string, object> s)
        {
            double beta = P(s, "beta"), gamma = P(s, "gamma"), n = P(s, "population");
            double[] F(double[] v) => new[] { -beta * v[0] * v[1] / n, beta * v[0] * v[1] / n - gamma * v[1], gamma * v[1] };
            double[] Add(double[] a, double[] b, double h) => a.Select((x, i) => x + h * b[i]).ToArray();
            var k1 = F(y); var k2 = F(Add(y, k1, dt / 2)); var k3 = F(Add(y, k2, dt / 2)); var k4 = F(Add(y, k3, dt));
            return y.Select((x, i) => x + dt / 6 * (k1[i] + 2 * k2[i] + 2 * k3[i] + k4[i])).ToArray();
        }
    }
}

namespace AroAro.DataCore.Compute
{
    /// <summary>
    /// Resampling of a time series to a fixed interval (SPEC §10 重采样): buckets by time (per group,
    /// if given), aggregates each value field (mean, sum, min, max, last, count) and fills empty buckets
    /// (none, previous, linear).
    /// </summary>
    internal sealed class Resample : SlicedOperatorBase
    {
        public override OperatorDescriptor Descriptor { get; } = new OperatorDescriptor
        {
            Name = "resample", Domain = "time-series", Cost = CostHint.NLogN,
            Description = "Resamples a time series to fixed intervals: aggregate per bucket, fill gaps.",
            Inputs = new[] { new PortDescriptor("input", PortKind.Table) },
            Outputs = new[] { new PortDescriptor("output", PortKind.Table) },
            Parameters = new[]
            {
                new OperatorParameter("time", DataType.String, "Timestamp field", true),
                new OperatorParameter("interval_seconds", DataType.Float64, "Bucket size in seconds", true),
                new OperatorParameter("fields", DataType.ListOf(DataType.String), "Numeric fields to aggregate", true),
                new OperatorParameter("group", DataType.String, "Optional series key (one series per value)", false),
                new OperatorParameter("aggregate", DataType.String, "mean | sum | min | max | last | count", false, "mean", new object[] { "mean", "sum", "min", "max", "last", "count" }),
                new OperatorParameter("fill", DataType.String, "none | previous | linear", false, "none", new object[] { "none", "previous", "linear" })
            }
        };

        protected override IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> i, IReadOnlyDictionary<string, object> p)
        {
            foreach (var e in BuiltInOperators.MissingFields(i, "input", BuiltInOperators.ParamFields(p, "time", "fields", "group"))) yield return e;
            foreach (var e in BuiltInOperators.NonNumeric(i, "input", BuiltInOperators.ParamFields(p, "fields"))) yield return e;
            if (p.TryGetValue("interval_seconds", out var s) && s is double d && !(d > 0)) yield return "interval_seconds must be positive.";
        }

        public override Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> s, IReadOnlyDictionary<string, object> p)
        {
            var input = s["input"];
            var b = Schema.Builder();
            if (p.TryGetValue("group", out var g) && g != null) b.Add(input[(string)g]);
            b.Add(new Field((string)p["time"], DataType.Timestamp).WithRole(FieldRoles.EventTime));
            foreach (var f in BuiltInOperators.ParamFields(p, "fields")) b.Add(f, (string)p["aggregate"] == "count" ? DataType.Int64 : DataType.Float64);
            return b.Build();
        }

        protected override IEnumerable<OperatorResult> Run(OperatorContext c, CancellationToken ct)
        {
            var sl = c.Slicer;
            var t = c.Table("input");
            string time = c.Param<string>("time"), group = c.Param<string>("group"), agg = c.Param<string>("aggregate"), fill = c.Param<string>("fill");
            long size = (long)(c.Param<double>("interval_seconds") * TimeSpan.TicksPerSecond);
            var fields = BuiltInOperators.List(c, "fields");
            int ti = t.Index(time), gi = group == null ? -1 : t.Index(group);
            var fi = fields.Select(t.Index).ToArray();
            var rows = new List<object[]>();
            // = t.Rows.Where(time present).GroupBy(group, ValueEqualityComparer).OrderBy(key, DataValues.Compare), built in slices:
            // groups in order of first appearance, then a stable sort by key.
            var groups = new List<(object Key, List<object[]> Rows)>();
            var byKey = new Dictionary<object, int>(ValueEqualityComparer.Instance);
            int nullGroup = -1;
            foreach (var r in t.Rows)
            {
                if (sl.Tick()) yield return null;
                if (r[ti] == null) continue;
                object key = gi < 0 ? null : r[gi];
                int at;
                if (key == null) { if (nullGroup < 0) { nullGroup = groups.Count; groups.Add((null, new List<object[]>())); } at = nullGroup; }
                else if (!byKey.TryGetValue(key, out at)) { at = groups.Count; byKey[key] = at; groups.Add((key, new List<object[]>())); }
                groups[at].Rows.Add(r);
            }
            foreach (var series in groups.OrderBy(g => g.Key, Comparer<object>.Create(DataValues.Compare)))
            {
                ct.ThrowIfCancellationRequested();
                // = series.GroupBy(bucket).ToDictionary(key, g => g.OrderBy(time).ToList()), in slices.
                var buckets = new Dictionary<long, List<object[]>>();
                foreach (var r in series.Rows)
                {
                    long b = ((DateTimeOffset)r[ti]).UtcTicks / size;
                    if (!buckets.TryGetValue(b, out var list)) buckets[b] = list = new List<object[]>();
                    list.Add(r);
                    if (sl.Tick()) yield return null;
                }
                foreach (var list in buckets.Values)
                    foreach (var step in Sliced.Sort(list, (x, y) => ((DateTimeOffset)x[ti]).CompareTo((DateTimeOffset)y[ti]), sl)) yield return step;
                long first = buckets.Keys.Min(), last = buckets.Keys.Max();
                var values = new List<(long Bucket, double?[] V)>();
                for (long k = first; k <= last; k++)
                {
                    var v = new double?[fi.Length];
                    if (buckets.TryGetValue(k, out var members))
                        for (int j = 0; j < fi.Length; j++)
                        {
                            var xs = members.Select(r => r[fi[j]]).Where(x => x != null).Select(TypeRules.ToDouble).ToList();
                            v[j] = agg == "count" ? xs.Count : xs.Count == 0 ? (double?)null
                                : agg == "sum" ? xs.Sum() : agg == "min" ? xs.Min() : agg == "max" ? xs.Max() : agg == "last" ? xs.Last() : xs.Average();
                        }
                    values.Add((k, v));
                    if (sl.Tick()) yield return null;
                }
                for (int j = 0; j < fi.Length; j++)
                {
                    if (fill == "previous") { double? prev = null; foreach (var x in values) { if (x.V[j] == null) x.V[j] = prev; else prev = x.V[j]; } }
                    if (fill == "linear")
                        for (int a = 0; a < values.Count; a++)
                        {
                            if (values[a].V[j] != null) continue;
                            int lo = a - 1, hi = a + 1;
                            while (hi < values.Count && values[hi].V[j] == null) hi++;
                            if (lo < 0 || hi >= values.Count) { a = hi - 1; continue; }   // leading/trailing gaps stay empty
                            double y0 = values[lo].V[j].Value, y1 = values[hi].V[j].Value;
                            for (int m = a; m < hi; m++) values[m].V[j] = y0 + (y1 - y0) * (m - lo) / (hi - lo);
                            a = hi;
                        }
                }
                foreach (var (bucket, v) in values)
                {
                    var row = new List<object>();
                    if (gi >= 0) row.Add(series.Key);
                    row.Add(new DateTimeOffset(bucket * size, TimeSpan.Zero));
                    row.AddRange(v.Select(x => agg == "count" ? (object)(long)(x ?? 0) : x));
                    rows.Add(row.ToArray());
                }
            }
            var schema = OutputSchema("output", new Dictionary<string, Schema> { ["input"] = t.Schema }, c.Parameters);
            RowSet output = null;
            foreach (var step in Sliced.Build(schema, rows, sl, r => output = r)) yield return step;
            yield return OperatorResult.Single("output", output);
        }
    }
}
