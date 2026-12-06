using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AroAro.DataCore.Query
{
    /// <summary>
    /// A filter expressed as data rather than as code.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Filters used to be <c>Func&lt;row, bool&gt;</c> delegates. A delegate cannot be translated
    /// into a storage engine's query language, cannot be serialised into a URL or a tool call,
    /// and cannot be inspected or optimised — so every query degraded into "materialise every
    /// row, then filter in memory", which is the wrong shape for a dataset of any size.
    /// </para>
    /// <para>
    /// Describing the filter as a tree instead lets each backend compile it to whatever it can
    /// execute: a LiteDB expression, a mask over columnar arrays, or — as a last resort — a
    /// delegate. The same tree is also safe to accept from an untrusted author such as a language
    /// model, because it can only express filtering; unlike raw SQL there is nothing to inject.
    /// </para>
    /// </remarks>
    public abstract class Predicate
    {
        /// <summary>Matches every row. Used as the identity when combining.</summary>
        public static Predicate True { get; } = new AlwaysPredicate(true);

        /// <summary>Matches no rows.</summary>
        public static Predicate False { get; } = new AlwaysPredicate(false);

        public static Predicate Compare(string column, QueryOp op, object value)
            => new ComparisonPredicate(column, op, value);

        public static Predicate Equal(string column, object value) => Compare(column, QueryOp.Eq, value);
        public static Predicate NotEqual(string column, object value) => Compare(column, QueryOp.Ne, value);
        public static Predicate GreaterThan(string column, object value) => Compare(column, QueryOp.Gt, value);
        public static Predicate GreaterOrEqual(string column, object value) => Compare(column, QueryOp.Ge, value);
        public static Predicate LessThan(string column, object value) => Compare(column, QueryOp.Lt, value);
        public static Predicate LessOrEqual(string column, object value) => Compare(column, QueryOp.Le, value);
        public static Predicate IsNull(string column) => Compare(column, QueryOp.IsNull, null);
        public static Predicate IsNotNull(string column) => Compare(column, QueryOp.IsNotNull, null);

        /// <summary>Inclusive range, the common case for a brushed interval.</summary>
        public static Predicate Between(string column, object min, object max)
            => And(GreaterOrEqual(column, min), LessOrEqual(column, max));

        public static Predicate In(string column, IEnumerable<object> values)
            => new InPredicate(column, values);

        public static Predicate And(params Predicate[] operands) => Combine(BooleanOperator.And, operands);

        public static Predicate Or(params Predicate[] operands) => Combine(BooleanOperator.Or, operands);

        public static Predicate Not(Predicate operand)
            => operand == null ? True : new NotPredicate(operand);

        static Predicate Combine(BooleanOperator op, IReadOnlyList<Predicate> operands)
        {
            List<Predicate> kept = (operands ?? Array.Empty<Predicate>())
                .Where(p => p != null)
                .ToList();

            // Fold the identity away so callers can build predicates in a loop without
            // special-casing the first one.
            Predicate identity = op == BooleanOperator.And ? True : False;
            kept.RemoveAll(p => ReferenceEquals(p, identity));

            if (kept.Count == 0)
            {
                return identity;
            }

            return kept.Count == 1 ? kept[0] : new BooleanPredicate(op, kept);
        }

        /// <summary>Dispatches to a backend-specific compiler.</summary>
        public abstract T Accept<T>(IPredicateVisitor<T> visitor);

        /// <summary>Every column this predicate reads, for validation and index selection.</summary>
        public abstract void CollectColumns(ISet<string> columns);

        public IReadOnlyCollection<string> ReferencedColumns()
        {
            var columns = new HashSet<string>(StringComparer.Ordinal);
            CollectColumns(columns);
            return columns;
        }
    }

    public enum BooleanOperator
    {
        And,
        Or
    }

    /// <summary>Compiles a <see cref="Predicate"/> into a backend's own representation.</summary>
    public interface IPredicateVisitor<out T>
    {
        T VisitAlways(bool value);
        T VisitComparison(string column, QueryOp op, object value);
        T VisitIn(string column, IReadOnlyList<object> values);
        T VisitBoolean(BooleanOperator op, IReadOnlyList<Predicate> operands);
        T VisitNot(Predicate operand);
    }

    sealed class AlwaysPredicate : Predicate
    {
        readonly bool _value;

        public AlwaysPredicate(bool value) => _value = value;

        public override T Accept<T>(IPredicateVisitor<T> visitor) => visitor.VisitAlways(_value);

        public override void CollectColumns(ISet<string> columns) { }

        public override string ToString() => _value ? "true" : "false";
    }

    sealed class ComparisonPredicate : Predicate
    {
        public string Column { get; }
        public QueryOp Op { get; }
        public object Value { get; }

        public ComparisonPredicate(string column, QueryOp op, object value)
        {
            if (string.IsNullOrWhiteSpace(column))
            {
                throw new ArgumentException("A comparison needs a column name.", nameof(column));
            }

            Column = column;
            Op = op;
            Value = value;
        }

        public override T Accept<T>(IPredicateVisitor<T> visitor) => visitor.VisitComparison(Column, Op, Value);

        public override void CollectColumns(ISet<string> columns) => columns.Add(Column);

        public override string ToString() => $"{Column} {Op} {Value}";
    }

    sealed class InPredicate : Predicate
    {
        public string Column { get; }
        public IReadOnlyList<object> Values { get; }

        public InPredicate(string column, IEnumerable<object> values)
        {
            if (string.IsNullOrWhiteSpace(column))
            {
                throw new ArgumentException("An 'in' test needs a column name.", nameof(column));
            }

            Column = column;
            Values = (values ?? Enumerable.Empty<object>()).ToList();
        }

        public override T Accept<T>(IPredicateVisitor<T> visitor) => visitor.VisitIn(Column, Values);

        public override void CollectColumns(ISet<string> columns) => columns.Add(Column);

        public override string ToString()
            => $"{Column} in ({string.Join(", ", Values.Select(v => v?.ToString() ?? "null"))})";
    }

    sealed class BooleanPredicate : Predicate
    {
        public BooleanOperator Op { get; }
        public IReadOnlyList<Predicate> Operands { get; }

        public BooleanPredicate(BooleanOperator op, IReadOnlyList<Predicate> operands)
        {
            Op = op;
            Operands = operands;
        }

        public override T Accept<T>(IPredicateVisitor<T> visitor) => visitor.VisitBoolean(Op, Operands);

        public override void CollectColumns(ISet<string> columns)
        {
            foreach (Predicate operand in Operands)
            {
                operand.CollectColumns(columns);
            }
        }

        public override string ToString()
        {
            string separator = Op == BooleanOperator.And ? " and " : " or ";
            var text = new StringBuilder("(");
            text.Append(string.Join(separator, Operands.Select(o => o.ToString())));
            text.Append(")");
            return text.ToString();
        }
    }

    sealed class NotPredicate : Predicate
    {
        public Predicate Operand { get; }

        public NotPredicate(Predicate operand) => Operand = operand;

        public override T Accept<T>(IPredicateVisitor<T> visitor) => visitor.VisitNot(Operand);

        public override void CollectColumns(ISet<string> columns) => Operand.CollectColumns(columns);

        public override string ToString() => $"not {Operand}";
    }
}
