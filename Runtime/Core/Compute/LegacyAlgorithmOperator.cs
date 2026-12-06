using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Algorithms;
using AroAro.DataCore.Graph;
using AroAro.DataCore.Model;
using AroAro.DataCore.Tabular;

namespace AroAro.DataCore.Compute
{
    /// <summary>
    /// Runs an existing <see cref="IAlgorithm"/> as an operator (SPEC §7.3: existing algorithms join
    /// the operator system). Input tables and graphs are converted to the legacy in-memory
    /// datasets; a tabular output comes back as the <c>output</c> table and metrics as job metrics.
    /// </summary>
    public sealed class LegacyAlgorithmOperator : OperatorBase
    {
        private readonly IAlgorithm _algorithm;

        public LegacyAlgorithmOperator(IAlgorithm algorithm, string name = null)
        {
            _algorithm = algorithm ?? throw new ArgumentNullException(nameof(algorithm));
            bool graph = algorithm is IGraphAlgorithm;
            Descriptor = new OperatorDescriptor
            {
                Name = name ?? "legacy." + algorithm.Name,
                Description = algorithm.Description,
                Domain = graph ? "graph" : "data-processing",
                Inputs = new[] { graph ? BuiltInOperators.GraphIn("input") : BuiltInOperators.TableIn("input") },
                Outputs = new[] { new PortDescriptor("output", PortKind.Table, "Algorithm output", optional: true) },
                Parameters = algorithm.Parameters.Select(p => new OperatorParameter(p.Name, TypeOf(p.ValueType), p.Description, p.Required, p.DefaultValue)).ToArray()
            };
        }

        public override OperatorDescriptor Descriptor { get; }

        private static DataType TypeOf(Type t)
        {
            if (t == typeof(int)) return DataType.Int32;
            if (t == typeof(long)) return DataType.Int64;
            if (t == typeof(float) || t == typeof(double)) return DataType.Float64;
            if (t == typeof(bool)) return DataType.Bool;
            if (t == typeof(decimal)) return DataType.Decimal;
            if (t == typeof(string[]) || t == typeof(List<string>) || t == typeof(IReadOnlyList<string>)) return DataType.ListOf(DataType.String);
            return DataType.String;
        }

        protected override OperatorResult Execute(OperatorContext c, CancellationToken ct)
        {
            var input = c.Inputs["input"];
            IDataSet legacy = input.Kind == PortKind.Graph ? (IDataSet)ToGraph(input.Graph) : ToTable(input.Table);
            var parameters = c.Parameters.Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => FromValue(kv.Value, _algorithm.Parameters.First(p => p.Name == kv.Key).ValueType));
            var ctx = AlgorithmContext.Create().WithParameters(parameters).WithCancellation(ct).WithProgress(f => c.Report(f)).Build();
            var result = _algorithm.Execute(legacy, ctx);
            if (!result.Success) throw new OperatorException($"{_algorithm.Name}: {result.Error}", result.Exception);
            var outputs = new Dictionary<string, OperatorValue>();
            if (result.OutputDataset is TabularData t) outputs["output"] = OperatorValue.Of(FromTable(t));
            return new OperatorResult(outputs, result.Metrics?.ToDictionary(kv => kv.Key, kv => kv.Value));
        }

        private static object FromValue(object v, Type target)
        {
            if (v is IReadOnlyList<object> list && target == typeof(string[])) return list.Select(x => (string)x).ToArray();
            if (target == typeof(float) && v is double d) return (float)d;
            if (target == typeof(double) && v != null && !(v is double)) return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
            return v;
        }

        private static TabularData ToTable(RowSet r)
        {
            var t = new TabularData("input");
            foreach (var f in r.Schema.Fields)
            {
                int i = r.Index(f.Name);
                if (f.Type.IsNumeric) t.AddNumericColumn(f.Name, r.Rows.Select(row => row[i] == null ? double.NaN : AroAro.DataCore.Plan.TypeRules.ToDouble(row[i])).ToArray());
                else t.AddStringColumn(f.Name, r.Rows.Select(row => DataValues.ToCanonicalString(row[i])).ToArray());
            }
            return t;
        }

        private static GraphData ToGraph(GraphInput g)
        {
            var graph = new GraphData("input");
            int key = g.Nodes.Index(g.NodeKey);
            foreach (var row in g.Nodes.Rows) graph.AddNode(DataValues.ToCanonicalString(row[key]));
            foreach (var e in g.EdgeList) if (!graph.HasEdge(e.From, e.To)) graph.AddEdge(e.From, e.To);
            return graph;
        }

        private static RowSet FromTable(TabularData t)
        {
            var b = Schema.Builder();
            var cols = t.ColumnNames.ToList();
            foreach (var c in cols) b.Add(c, t.GetColumnType(c) == ColumnType.Numeric ? DataType.Float64 : DataType.String);
            var schema = b.Build();
            var data = cols.Select(c => t.GetColumnType(c) == ColumnType.Numeric ? t.GetNumericColumnRaw(c).Cast<object>().ToArray() : t.GetStringColumn(c).Cast<object>().ToArray()).ToList();
            return RowSet.Build(schema, Enumerable.Range(0, t.RowCount).Select(r => data.Select(col => col[r]).ToArray()));
        }
    }
}
