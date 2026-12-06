using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Plan
{
    /// <summary>
    /// Rule-based logical rewrites that never change results (SPEC §7.2 查询优化). Each rule is
    /// applied bottom-up until the plan stops changing. Physical choices (index lookups, pushdown
    /// to sources, hash joins) are made by <see cref="QueryEngine"/> when compiling.
    /// </summary>
    internal static class Optimizer
    {
        public static PlanNode Optimize(PlanNode plan)
        {
            for (int pass = 0; pass < 8; pass++)
            {
                var next = Rewrite(plan);
                if (next.ToJsonText() == plan.ToJsonText()) return next;
                plan = next;
            }
            return plan;
        }

        private static PlanNode Rewrite(PlanNode node)
        {
            var inputs = node.Inputs;
            if (inputs.Count > 0)
            {
                var rewritten = inputs.Select(Rewrite).ToList();
                if (!rewritten.SequenceEqual(inputs, ReferenceEqualityComparer.Instance)) node = node.WithInputs(rewritten);
            }
            switch (node)
            {
                // Filter(Filter(x, a), b) → Filter(x, a AND b)
                case FilterNode f when f.Input is FilterNode inner:
                    return new FilterNode(inner.Input, new BinaryExpr(BinaryOperator.And, inner.Predicate, f.Predicate));

                // Filter(Sort(x)) → Sort(Filter(x)): sort fewer rows.
                case FilterNode f when f.Input is SortNode s:
                    return new SortNode(new FilterNode(s.Input, f.Predicate), s.Keys);

                // Filter(Project(x)) → Project(Filter(x)) when the predicate only uses fields the
                // projection passes through unchanged (renames are mapped back).
                case FilterNode f when f.Input is ProjectNode p && TryMapThrough(f.Predicate, p, out var mapped):
                    return new ProjectNode(new FilterNode(p.Input, mapped), p.Fields);

                // Filter(Distinct(x)) → Distinct(Filter(x))
                case FilterNode f when f.Input is DistinctNode d:
                    return new DistinctNode(new FilterNode(d.Input, f.Predicate));

                // Limit(Project(x)) → Project(Limit(x)): projection is per row.
                case LimitNode l when l.Input is ProjectNode p:
                    return new ProjectNode(new LimitNode(p.Input, l.Limit, l.Offset), p.Fields);

                // Limit(Limit(x)) → one limit.
                case LimitNode outer when outer.Input is LimitNode inner2:
                    {
                        long offset = inner2.Offset + outer.Offset;
                        long? innerRemaining = inner2.Limit.HasValue ? System.Math.Max(0, inner2.Limit.Value - outer.Offset) : (long?)null;
                        long? limit = outer.Limit.HasValue && innerRemaining.HasValue ? System.Math.Min(outer.Limit.Value, innerRemaining.Value)
                                    : outer.Limit ?? innerRemaining;
                        return new LimitNode(inner2.Input, limit, offset);
                    }

                // Filter(Join) → push conjuncts that use only fields qualified by one inner-join side.
                case FilterNode f when f.Input is JoinNode j && j.Kind == JoinKind.Inner:
                    {
                        string lq = Alias(j.Left), rq = Alias(j.Right);
                        if (lq == null || rq == null) return node;
                        var left = new List<ScalarExpr>(); var right = new List<ScalarExpr>(); var keep = new List<ScalarExpr>();
                        foreach (var c in BinaryExpr.Conjuncts(f.Predicate))
                        {
                            var cols = c.ReferencedColumns().ToList();
                            if (cols.Count > 0 && cols.All(n => n.StartsWith(lq + ".", System.StringComparison.Ordinal)) && !HasSubquery(c)) left.Add(c);
                            else if (cols.Count > 0 && cols.All(n => n.StartsWith(rq + ".", System.StringComparison.Ordinal)) && !HasSubquery(c)) right.Add(c);
                            else keep.Add(c);
                        }
                        if (left.Count == 0 && right.Count == 0) return node;
                        PlanNode l2 = left.Count > 0 ? new FilterNode(j.Left, BinaryExpr.AndAll(left)) : j.Left;
                        PlanNode r2 = right.Count > 0 ? new FilterNode(j.Right, BinaryExpr.AndAll(right)) : j.Right;
                        PlanNode joined = new JoinNode(j.Kind, l2, r2, j.On, j.Using);
                        return keep.Count > 0 ? new FilterNode(joined, BinaryExpr.AndAll(keep)) : joined;
                    }
            }
            return node;
        }

        private static bool HasSubquery(ScalarExpr e) => e.Descendants().Any(d => d.Subqueries.Any());

        /// <summary>The qualifier the join compiler gives a side: its scan alias or dataset.</summary>
        private static string Alias(PlanNode n) => n switch
        {
            ScanNode s => s.Alias ?? s.Dataset,
            AliasNode a => a.Alias,
            FilterNode f => Alias(f.Input),
            _ => null
        };

        private static bool TryMapThrough(ScalarExpr predicate, ProjectNode p, out ScalarExpr mapped)
        {
            mapped = null;
            if (HasSubquery(predicate)) return false;
            var map = new Dictionary<string, string>();
            foreach (var f in p.Fields)
                if (f.Expr is ColumnExpr c) map[f.Name] = c.Name;
            foreach (var col in predicate.ReferencedColumns())
                if (!map.ContainsKey(col)) return false;
            mapped = Replace(predicate, map);
            return true;
        }

        private static ScalarExpr Replace(ScalarExpr e, Dictionary<string, string> map)
        {
            if (e is ColumnExpr c) return map.TryGetValue(c.Name, out var to) ? new ColumnExpr(to) : c;
            var children = e.Children.ToList();
            return children.Count == 0 ? e : e.WithChildren(children.Select(x => Replace(x, map)).ToList());
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<PlanNode>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
            public bool Equals(PlanNode a, PlanNode b) => ReferenceEquals(a, b);
            public int GetHashCode(PlanNode n) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(n);
        }
    }
}
