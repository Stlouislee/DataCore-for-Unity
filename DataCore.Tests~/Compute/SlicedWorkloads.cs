using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Models;
using AroAro.DataCore.Plan;

namespace DataCore.Tests.Compute
{

/// <summary>
/// Deterministic inputs for the heavy built-in operators (9D-01), and a bit-exact fingerprint of
/// their results: doubles by their IEEE bits, so "the same result" means the same floating-point
/// operations in the same order.
/// </summary>
internal static class SlicedWorkloads
{
    internal sealed class Workload
    {
        public Workload(string op, Dictionary<string, OperatorInput> inputs, Dictionary<string, object> parameters, int? seed = null) { Operator = op; Inputs = inputs; Parameters = parameters; Seed = seed; }
        public string Operator { get; }
        public Dictionary<string, OperatorInput> Inputs { get; }
        public Dictionary<string, object> Parameters { get; }
        public int? Seed { get; }
    }

    private static Dictionary<string, object> R(params (string, object)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    /// <param name="scale">1 for the fingerprint run; larger for the frame-budget runs.</param>
    public static List<Workload> Build(DataContext ctx, int scale = 1)
    {
        var rnd = new Random(20261207);

        // A random directed graph with a few hubs and dangling nodes.
        int n = 1500 * scale;
        var g = ctx.Datasets.CreateGraph("g1");
        g.AddNodes(Enumerable.Range(0, n).Select(i => ((object)("n" + i.ToString("D5")), (IDictionary<string, object>)null)));
        var edges = new List<(object, object, string, IDictionary<string, object>)>();
        for (int i = 0; i < n * 4; i++)
        {
            int a = rnd.Next(n), b = rnd.Next(10) == 0 ? rnd.Next(20) : rnd.Next(n);
            if (a % 97 == 0) continue;   // dangling
            edges.Add(("n" + a.ToString("D5"), "n" + b.ToString("D5"), null, null));
        }
        g.AddEdges(edges);

        int m = 200;
        var g2 = ctx.Datasets.CreateGraph("g2");
        g2.AddNodes(Enumerable.Range(0, m).Select(i => ((object)("v" + i.ToString("D4")), (IDictionary<string, object>)null)));
        g2.AddEdges(Enumerable.Range(0, m * 4).Select(_ => ((object)("v" + rnd.Next(m).ToString("D4")), (object)("v" + rnd.Next(m).ToString("D4")), (string)null, (IDictionary<string, object>)null)).ToList());

        // Clustered numeric table.
        var t = ctx.Datasets.CreateTable("t1", Schema.Builder().Key("id", DataType.Int32).Add("x", DataType.Float64).Add("y", DataType.Float64).Add("z", DataType.Float64).Add("label", DataType.Bool).Build());
        var centres = new[] { (0.0, 0.0), (5.0, 1.0), (1.0, 6.0), (7.0, 7.0), (-4.0, 3.0) };
        t.InsertMany(Enumerable.Range(0, 2000 * scale).Select(i =>
        {
            var (cx, cy) = centres[i % centres.Length];
            double x = cx + rnd.NextDouble() * 2 - 1, y = cy + rnd.NextDouble() * 2 - 1, z = 0.3 * x - 1.7 * y + rnd.NextDouble();
            return (IDictionary<string, object>)R(("id", i), ("x", i % 53 == 0 ? null : (object)x), ("y", y), ("z", z), ("label", x + y + rnd.NextDouble() * 3 > 5));
        }));

        // Time series, three groups, with gaps.
        var ts = ctx.Datasets.CreateTable("ts", Schema.Builder().Key("id", DataType.Int32).Add("road", DataType.String).Add("at", DataType.Timestamp).Add("speed", DataType.Float64).Add("count", DataType.Int64).Build());
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        ts.InsertMany(Enumerable.Range(0, 6000 * scale).Where(i => i % 41 >= 5).Select(i => (IDictionary<string, object>)R(("id", i), ("road", "r" + (i % 3)),
            ("at", t0.AddSeconds(i * 17 + rnd.Next(10))), ("speed", 30 + 20 * (Math.Abs(i % 200 - 100) / 50.0 - 1) + rnd.NextDouble()), ("count", (long)rnd.Next(100)))));

        // Points for spatial operators.
        var pts = ctx.Datasets.CreateTable("pts", Schema.Builder().Key("id", DataType.Int32).Add("g", DataType.Geometry).Build());
        pts.InsertMany(Enumerable.Range(0, 700 * scale).Select(i =>
        {
            var (cx, cy) = centres[i % centres.Length];
            return (IDictionary<string, object>)R(("id", i), ("g", i % 29 == 0 ? Geometry.Point(rnd.NextDouble() * 40 - 20, rnd.NextDouble() * 40 - 20) : Geometry.Point(cx * 3 + rnd.NextDouble(), cy * 3 + rnd.NextDouble())));
        }));
        var sites = ctx.Datasets.CreateTable("sites", Schema.Builder().Key("site", DataType.String).Add("loc", DataType.Geometry).Build());
        sites.InsertMany(Enumerable.Range(0, 150).Select(i => (IDictionary<string, object>)R(("site", "s" + i.ToString("D3")), ("loc", Geometry.Point(rnd.NextDouble() * 30 - 10, rnd.NextDouble() * 30 - 5)))));

        // A bounded, feasible linear program: maximize c·x subject to A x <= b, A >= 0, plus a few >= rows.
        int vars = 30 * scale, rows = 25 * scale;
        var obj = ctx.Datasets.CreateTable("lp_obj", Schema.Builder().Add("variable", DataType.String).Add("coefficient", DataType.Float64).Build());
        obj.InsertMany(Enumerable.Range(0, vars).Select(j => (IDictionary<string, object>)R(("variable", "x" + j.ToString("D3")), ("coefficient", 1 + rnd.Next(20)))));
        var cons = ctx.Datasets.CreateTable("lp_cons", Schema.Builder().Add("constraint", DataType.String).Add("variable", DataType.String).Add("coefficient", DataType.Float64).Add("op", DataType.String).Add("rhs", DataType.Float64).Build());
        var crow = new List<IDictionary<string, object>>();
        for (int i = 0; i < rows; i++)
        {
            bool ge = i % 7 == 6;
            double rhs = ge ? 1 + rnd.Next(5) : 50 + rnd.Next(100);
            for (int j = 0; j < vars; j++)
                if (rnd.Next(3) == 0 || j == i % vars)
                    crow.Add(R(("constraint", "c" + i.ToString("D3")), ("variable", "x" + j.ToString("D3")), ("coefficient", (double)(1 + rnd.Next(9))), ("op", ge ? ">=" : "<="), ("rhs", rhs)));
        }
        for (int j = 0; j < vars; j++) crow.Add(R(("constraint", "cap" + j.ToString("D3")), ("variable", "x" + j.ToString("D3")), ("coefficient", 1.0), ("op", "<="), ("rhs", 40.0)));
        cons.InsertMany(crow);

        static Dictionary<string, OperatorInput> In(params (string, string)[] i) => i.ToDictionary(x => x.Item1, x => (OperatorInput)x.Item2);
        static Dictionary<string, object> P(params (string, object)[] p) => p.ToDictionary(x => x.Item1, x => x.Item2);
        return new List<Workload>
        {
            new Workload("pagerank", In(("graph", "g1")), P(("iterations", 60), ("tolerance", 1e-14))),
            new Workload("label_propagation", In(("graph", "g1")), P(("iterations", 20)), seed: 7),
            new Workload("betweenness_centrality", In(("graph", "g2")), P(("undirected", true))),
            new Workload("connected_components", In(("graph", "g1")), P()),
            new Workload("kmeans", In(("input", "t1")), P(("features", new[] { "x", "y" }), ("k", 5), ("iterations", 50)), seed: 3),
            new Workload("linear_regression", In(("input", "t1")), P(("target", "z"), ("features", new[] { "x", "y" }))),
            new Workload("logistic_regression", In(("input", "t1")), P(("target", "label"), ("features", new[] { "x", "y", "z" }), ("iterations", 150))),
            new Workload("linear_program", In(("objective", "lp_obj"), ("constraints", "lp_cons")), P()),
            new Workload("resample", In(("input", "ts")), P(("time", "at"), ("interval_seconds", 60.0), ("fields", new[] { "speed", "count" }), ("group", "road"), ("fill", "linear"))),
            new Workload("spatial_cluster", In(("input", "pts")), P(("geometry", "g"), ("eps", 0.6), ("min_points", 4))),
            new Workload("nearest", In(("input", "pts"), ("targets", "sites")), P(("geometry", "g"), ("target_geometry", "loc"), ("target_key", "site"), ("k", 3))),
        };
    }

    public static string Fingerprint(OperatorResult r)
    {
        var sb = new StringBuilder();
        foreach (var port in r.Outputs.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var v = r.Outputs[port];
            sb.Append('#').Append(port).Append(':').Append(v.Kind).Append('\n');
            if (v.Kind == PortKind.Table)
            {
                sb.Append(string.Join(",", v.Table.Schema.Fields.Select(f => f.Name + ":" + f.Type))).Append('\n');
                foreach (var row in v.Table.Rows) sb.Append(string.Join("|", row.Select(Cell))).Append('\n');
            }
            else sb.Append(Cell(v.Scalar)).Append('\n');
        }
        foreach (var kv in r.Metrics.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.Append('@').Append(kv.Key).Append('=').Append(Cell(kv.Value)).Append('\n');
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()))).Replace("-", "").Substring(0, 24);
    }

    private static string Cell(object v) => v switch
    {
        null => "~",
        double d => "d" + BitConverter.DoubleToInt64Bits(d).ToString("X16"),
        float f => "f" + BitConverter.SingleToInt32Bits(f).ToString("X8"),
        Geometry g => "g" + g.ToString(),
        _ => v.GetType().Name + ":" + DataValues.ToCanonicalString(v)
    };
}
}
