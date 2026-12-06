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
