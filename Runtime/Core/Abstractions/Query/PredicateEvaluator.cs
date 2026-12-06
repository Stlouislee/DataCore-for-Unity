using System;
using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Query
{
    /// <summary>
    /// Evaluates a <see cref="Predicate"/> against in-memory rows.
    /// </summary>
    /// <remarks>
    /// This is the reference implementation of predicate semantics. Backends that compile a
    /// predicate into their own query language must agree with it exactly; where a backend cannot
    /// express something, it should fall back here rather than approximate.
    /// </remarks>
    public sealed class PredicateEvaluator : IPredicateVisitor<Func<IReadOnlyDictionary<string, object>, bool>>
    {
        static readonly PredicateEvaluator s_Instance = new PredicateEvaluator();

        /// <summary>Compiles a predicate into a row test.</summary>
        public static Func<IReadOnlyDictionary<string, object>, bool> Compile(Predicate predicate)
            => predicate == null
                ? _ => true
                : predicate.Accept(s_Instance);

        /// <summary>Evaluates a predicate against a single row.</summary>
        public static bool Matches(Predicate predicate, IReadOnlyDictionary<string, object> row)
            => Compile(predicate)(row);

        public Func<IReadOnlyDictionary<string, object>, bool> VisitAlways(bool value)
            => _ => value;

        public Func<IReadOnlyDictionary<string, object>, bool> VisitComparison(string column, QueryOp op, object value)
            => row => ValueComparison.Matches(ReadCell(row, column), op, value);

        public Func<IReadOnlyDictionary<string, object>, bool> VisitIn(string column, IReadOnlyList<object> values)
        {
            // Built once and captured, so a large "in" set costs one hash build per query
            // rather than a linear scan per row.
            var matchSet = new ValueMatchSet(values);
            return row => matchSet.Contains(ReadCell(row, column));
        }

        public Func<IReadOnlyDictionary<string, object>, bool> VisitBoolean(
            BooleanOperator op,
            IReadOnlyList<Predicate> operands)
        {
            var compiled = operands.Select(Compile).ToArray();

            if (op == BooleanOperator.And)
            {
                return row =>
                {
                    for (int i = 0; i < compiled.Length; i++)
                    {
                        if (!compiled[i](row))
                        {
                            return false;
                        }
                    }

                    return true;
                };
            }

            return row =>
            {
                for (int i = 0; i < compiled.Length; i++)
                {
                    if (compiled[i](row))
                    {
                        return true;
                    }
                }

                return false;
            };
        }

        public Func<IReadOnlyDictionary<string, object>, bool> VisitNot(Predicate operand)
        {
            var compiled = Compile(operand);
            return row => !compiled(row);
        }

        /// <summary>
        /// An absent key and a present-but-null key mean the same thing: the value is missing.
        /// Treating them differently would make results depend on how a row happened to be built.
        /// </summary>
        static object ReadCell(IReadOnlyDictionary<string, object> row, string column)
            => row != null && row.TryGetValue(column, out object value) ? value : null;
    }
}
