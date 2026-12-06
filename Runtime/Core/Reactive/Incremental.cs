using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Reactive
{
    /// <summary>
    /// Incremental evaluation (SPEC §8.2): a view that aggregates (count, sum, min, max) one dataset,
    /// optionally filtered, is updated from appended rows alone — the new rows are aggregated and
    /// merged into the previous result — instead of being recomputed from all rows.
    /// </summary>
    internal sealed class IncrementalPlan
    {
        private static readonly HashSet<string> Mergeable = new HashSet<string>(StringComparer.Ordinal) { "count", "sum", "min", "max" };

        private IncrementalPlan(string dataset, AggregateNode aggregate, Func<PlanNode, PlanNode> rebuild)
        {
            Dataset = dataset; Aggregate = aggregate; _rebuild = rebuild;
        }

        private readonly Func<PlanNode, PlanNode> _rebuild;
        public string Dataset { get; }
        public AggregateNode Aggregate { get; }

        public static IncrementalPlan TryCreate(PlanNode plan)
        {
            if (!(plan is AggregateNode agg)) return null;
            if (agg.Aggregates.Any(a => a.Distinct || !Mergeable.Contains(a.Function))) return null;
            if (agg.Expressions.Any(Local)) return null;
            // Below the aggregate: filters (pure, no parameters or selections — those changes are not appends) over one scan.
            var filters = new List<ScalarExpr>();
            var node = agg.Input;
            while (node is FilterNode f) { if (Local(f.Predicate)) return null; filters.Add(f.Predicate); node = f.Input; }
            if (!(node is ScanNode scan) || scan.Alias != null) return null;
            return new IncrementalPlan(scan.Dataset, agg, values =>
            {
                PlanNode p = values;
                for (int i = filters.Count - 1; i >= 0; i--) p = new FilterNode(p, filters[i]);
                return new AggregateNode(p, agg.GroupBy, agg.Aggregates);
            });
        }

        /// <summary>Expressions whose value depends on more than the row (parameters, selections, subqueries, non-deterministic calls).</summary>
        private static bool Local(ScalarExpr e)
            => e is ParameterExpr || e is SelectionExpr || e is InSubqueryExpr || e is ExistsExpr || (e is InExpr i && i.ListParameter != null)
               || (e is CallExpr c && (c.Function == "now" || c.Function == "in_time_range" || c.Function == "random")) || e.Children.Any(Local);

        /// <summary>The aggregate over just these rows.</summary>
        public PlanNode Delta(Schema schema, IReadOnlyList<object[]> rows) => _rebuild(new ValuesNode(schema, rows));

        /// <summary>Old result plus the delta's groups.</summary>
        public List<object[]> Merge(QueryResult old, QueryResult delta)
        {
            int groups = Aggregate.GroupBy.Count;
            var rows = old.Rows.Select(r => (object[])r.Clone()).ToList();
            var index = new Dictionary<ValuesKey, object[]>();
            foreach (var r in rows) index[new ValuesKey(r.Take(groups).ToArray())] = r;
            foreach (var d in delta.Rows)
            {
                var key = new ValuesKey(d.Take(groups).ToArray());
                if (!index.TryGetValue(key, out var target))
                {
                    // A global aggregate (no groups) over no rows has one row; a new group is a new row.
                    target = (object[])d.Clone();
                    index[key] = target;
                    rows.Add(target);
                    continue;
                }
                for (int a = 0; a < Aggregate.Aggregates.Count; a++)
                {
                    int i = groups + a;
                    target[i] = Combine(Aggregate.Aggregates[a].Function, target[i], d[i], old.Schema.Fields[i].Type);
                }
            }
            return rows;
        }

        private static object Combine(string fn, object a, object b, DataType type)
        {
            if (b == null) return a;
            if (a == null) return b;
            switch (fn)
            {
                case "count": return (long)a + (long)b;
                case "sum":
                    if (type.Kind == DataTypeKind.Decimal) return (decimal)a + (decimal)b;
                    if (type.IsFloatingPoint) return TypeRules.ToDouble(a) + TypeRules.ToDouble(b);
                    return checked((long)a + (long)b);
                case "min": return DataValues.Compare(a, b) <= 0 ? a : b;
                case "max": return DataValues.Compare(a, b) >= 0 ? a : b;
                default: throw new InvalidOperationException(fn);
            }
        }
    }
}
