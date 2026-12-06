using System;
using System.Collections.Generic;
using System.Globalization;

namespace AroAro.DataCore.Expressions
{
    /// <summary>Supplies a row's cell values to an expression.</summary>
    /// <remarks>
    /// An interface rather than a concrete row so the evaluator can run over a stored dataset, a
    /// preview buffer, or a single hand-built row in a test, without any of them converting first.
    /// </remarks>
    public interface IRowContext
    {
        /// <summary>The value of a column in the current row.</summary>
        ExprValue Get(string column);
    }

    /// <summary>
    /// One node of a calculated-field expression.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the whole reason calculated fields can ship on a headset. Data Formulator answers
    /// "compute profit margin" by having a language model write pandas and executing it in a Python
    /// sandbox — an approach with no equivalent on IL2CPP, and one that cannot be checked before it
    /// runs. A closed grammar can be: the set of operations is fixed, every expression is validated
    /// against the schema up front, and nothing outside the grammar is expressible, so there is no
    /// sandbox to escape because there is no interpreter for arbitrary code.
    /// </para>
    /// <para>
    /// Row-level only, on purpose. Aggregation belongs to the query layer, which knows how to push
    /// it down; allowing <c>SUM()</c> here would produce an expression whose meaning depends on a
    /// grouping the expression cannot see. This mirrors the row-level vs aggregate calculation split
    /// that Tableau draws for the same reason.
    /// </para>
    /// </remarks>
    public abstract class Expr
    {
        /// <summary>Computes the value for one row.</summary>
        public abstract ExprValue Evaluate(IRowContext row);

        /// <summary>
        /// The type this produces, given the schema, or an error explaining why it cannot.
        /// </summary>
        /// <param name="schema">Column name to storage type.</param>
        /// <param name="error">Set when validation fails.</param>
        public abstract bool TryResolveType(
            IReadOnlyDictionary<string, ColumnType> schema, out ExprType type, out string error);

        /// <summary>Adds every column this expression reads to <paramref name="into"/>.</summary>
        public abstract void CollectColumns(ICollection<string> into);

        /// <summary>Renders the expression back to source text.</summary>
        public abstract override string ToString();

        /// <summary>Maps a storage type to the expression type it yields.</summary>
        internal static ExprType FromColumnType(ColumnType t) => t switch
        {
            ColumnType.Numeric => ExprType.Number,
            ColumnType.Boolean => ExprType.Boolean,
            ColumnType.DateTime => ExprType.Date,
            ColumnType.String => ExprType.Text,
            _ => ExprType.Any
        };
    }

    /// <summary>A constant.</summary>
    public sealed class LiteralExpr : Expr
    {
        public ExprValue Value { get; }

        public LiteralExpr(ExprValue value) => Value = value;

        public override ExprValue Evaluate(IRowContext row) => Value;

        public override bool TryResolveType(
            IReadOnlyDictionary<string, ColumnType> schema, out ExprType type, out string error)
        {
            error = null;
            type = Value.Kind switch
            {
                ExprKind.Number => ExprType.Number,
                ExprKind.Text => ExprType.Text,
                ExprKind.Boolean => ExprType.Boolean,
                ExprKind.Date => ExprType.Date,
                _ => ExprType.Any
            };
            return true;
        }

        public override void CollectColumns(ICollection<string> into) { }

        public override string ToString() => Value.Kind == ExprKind.Text
            ? $"'{Value.AsText.Replace("'", "''")}'"
            : Value.ToString();
    }

    /// <summary>A reference to a column of the row being evaluated.</summary>
    public sealed class ColumnExpr : Expr
    {
        public string Column { get; }

        public ColumnExpr(string column) => Column = column;

        public override ExprValue Evaluate(IRowContext row) => row.Get(Column);

        public override bool TryResolveType(
            IReadOnlyDictionary<string, ColumnType> schema, out ExprType type, out string error)
        {
            if (schema != null && schema.TryGetValue(Column, out ColumnType ct))
            {
                type = FromColumnType(ct);
                error = null;
                return true;
            }

            // Naming a column that does not exist is the most common mistake in a formula, so the
            // message says what was asked for rather than only that something was wrong.
            type = ExprType.Any;
            error = $"Unknown column '{Column}'.";
            return false;
        }

        public override void CollectColumns(ICollection<string> into) => into.Add(Column);

        /// <summary>
        /// Bracketed when the name is not a bare identifier, so the output always re-parses.
        /// </summary>
        public override string ToString()
        {
            bool simple = Column.Length > 0 && (char.IsLetter(Column[0]) || Column[0] == '_');
            if (simple)
            {
                foreach (char c in Column)
                {
                    if (!char.IsLetterOrDigit(c) && c != '_')
                    {
                        simple = false;
                        break;
                    }
                }
            }

            return simple && !ExprLexer.IsReservedWord(Column) ? Column : $"[{Column}]";
        }
    }

    /// <summary>The operators a <see cref="BinaryExpr"/> can apply.</summary>
    public enum BinaryOp
    {
        Add, Subtract, Multiply, Divide, Modulo,
        Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
        And, Or
    }

    /// <summary>An operator applied to two operands.</summary>
    public sealed class BinaryExpr : Expr
    {
        public BinaryOp Op { get; }
        public Expr Left { get; }
        public Expr Right { get; }

        public BinaryExpr(BinaryOp op, Expr left, Expr right)
        {
            Op = op;
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Right = right ?? throw new ArgumentNullException(nameof(right));
        }

        public override ExprValue Evaluate(IRowContext row)
        {
            // Short-circuit before evaluating the right side. Beyond speed this makes
            // `qty > 0 and revenue / qty > 5` safe to write, which is the idiom people reach for.
            if (Op == BinaryOp.And || Op == BinaryOp.Or)
            {
                ExprValue l = Left.Evaluate(row);
                if (l.IsMissing) return ExprValue.Missing;

                bool lb = l.AsBool;
                if (Op == BinaryOp.And && !lb) return ExprValue.False;
                if (Op == BinaryOp.Or && lb) return ExprValue.True;

                ExprValue r = Right.Evaluate(row);
                return r.IsMissing ? ExprValue.Missing : ExprValue.Bool(r.AsBool);
            }

            ExprValue a = Left.Evaluate(row);
            ExprValue b = Right.Evaluate(row);

            if (a.IsMissing || b.IsMissing)
            {
                return ExprValue.Missing;
            }

            switch (Op)
            {
                case BinaryOp.Add:
                    // Text + text concatenates, which is what everyone tries first.
                    if (a.Kind == ExprKind.Text || b.Kind == ExprKind.Text)
                    {
                        return ExprValue.Text(a.ToString() + b.ToString());
                    }
                    return ExprValue.Number(a.AsNumber + b.AsNumber);

                case BinaryOp.Subtract:
                    // Two dates subtract to a span in days, which is the only useful reading.
                    if (a.Kind == ExprKind.Date && b.Kind == ExprKind.Date)
                    {
                        return ExprValue.Number((a.AsDate - b.AsDate).TotalDays);
                    }
                    return ExprValue.Number(a.AsNumber - b.AsNumber);

                case BinaryOp.Multiply: return ExprValue.Number(a.AsNumber * b.AsNumber);

                case BinaryOp.Divide:
                    // Division by zero yields missing, not infinity. A ratio with a zero
                    // denominator is undefined, and Infinity would poison every total it reached.
                    return b.AsNumber == 0
                        ? ExprValue.Missing
                        : ExprValue.Number(a.AsNumber / b.AsNumber);

                case BinaryOp.Modulo:
                    return b.AsNumber == 0
                        ? ExprValue.Missing
                        : ExprValue.Number(a.AsNumber % b.AsNumber);

                case BinaryOp.Equal: return ExprValue.Bool(Compare(a, b) == 0);
                case BinaryOp.NotEqual: return ExprValue.Bool(Compare(a, b) != 0);
                case BinaryOp.Less: return ExprValue.Bool(Compare(a, b) < 0);
                case BinaryOp.LessOrEqual: return ExprValue.Bool(Compare(a, b) <= 0);
                case BinaryOp.Greater: return ExprValue.Bool(Compare(a, b) > 0);
                case BinaryOp.GreaterOrEqual: return ExprValue.Bool(Compare(a, b) >= 0);

                default: return ExprValue.Missing;
            }
        }

        /// <summary>
        /// Orders two values, comparing text ordinally and everything else numerically.
        /// </summary>
        /// <remarks>
        /// Ordinal rather than culture-aware: a formula must give the same answer on every device,
        /// and culture-aware collation makes <c>'a' &lt; 'B'</c> depend on the headset's locale.
        /// </remarks>
        static int Compare(ExprValue a, ExprValue b)
        {
            if (a.Kind == ExprKind.Text || b.Kind == ExprKind.Text)
            {
                return string.Compare(a.ToString(), b.ToString(), StringComparison.Ordinal);
            }

            return a.AsNumber.CompareTo(b.AsNumber);
        }

        public override bool TryResolveType(
            IReadOnlyDictionary<string, ColumnType> schema, out ExprType type, out string error)
        {
            type = ExprType.Any;
            if (!Left.TryResolveType(schema, out ExprType lt, out error)) return false;
            if (!Right.TryResolveType(schema, out ExprType rt, out error)) return false;

            switch (Op)
            {
                case BinaryOp.And:
                case BinaryOp.Or:
                    if (!Accepts(lt, ExprType.Boolean) || !Accepts(rt, ExprType.Boolean))
                    {
                        error = $"'{Symbol(Op)}' needs true/false on both sides, "
                              + $"but got {Describe(lt)} and {Describe(rt)}.";
                        return false;
                    }
                    type = ExprType.Boolean;
                    return true;

                case BinaryOp.Equal:
                case BinaryOp.NotEqual:
                case BinaryOp.Less:
                case BinaryOp.LessOrEqual:
                case BinaryOp.Greater:
                case BinaryOp.GreaterOrEqual:
                    type = ExprType.Boolean;
                    return true;

                case BinaryOp.Add:
                    // Concatenation is legal, so addition only fails when a side cannot be either.
                    if (lt == ExprType.Boolean || rt == ExprType.Boolean)
                    {
                        error = "'+' cannot be applied to true/false.";
                        return false;
                    }
                    type = lt == ExprType.Text || rt == ExprType.Text
                        ? ExprType.Text
                        : ExprType.Number;
                    return true;

                case BinaryOp.Subtract:
                    if (lt == ExprType.Date && rt == ExprType.Date)
                    {
                        type = ExprType.Number;  // days between
                        return true;
                    }
                    goto case BinaryOp.Multiply;

                case BinaryOp.Multiply:
                case BinaryOp.Divide:
                case BinaryOp.Modulo:
                    if (!Accepts(lt, ExprType.Number) || !Accepts(rt, ExprType.Number))
                    {
                        error = $"'{Symbol(Op)}' needs numbers, "
                              + $"but got {Describe(lt)} and {Describe(rt)}.";
                        return false;
                    }
                    type = ExprType.Number;
                    return true;

                default:
                    error = $"Unsupported operator '{Op}'.";
                    return false;
            }
        }

        /// <summary>
        /// Whether an operand of type <paramref name="actual"/> is acceptable where
        /// <paramref name="wanted"/> is required.
        /// </summary>
        /// <remarks>
        /// <see cref="ExprType.Any"/> passes because it means "not statically knowable" — a column
        /// of unestablished type, for instance — and refusing it would block formulas that are
        /// perfectly correct at runtime.
        /// </remarks>
        internal static bool Accepts(ExprType actual, ExprType wanted)
            => actual == ExprType.Any || actual == wanted;

        internal static string Describe(ExprType t) => t switch
        {
            ExprType.Number => "a number",
            ExprType.Text => "text",
            ExprType.Boolean => "true/false",
            ExprType.Date => "a date",
            _ => "an unknown type"
        };

        internal static string Symbol(BinaryOp op) => op switch
        {
            BinaryOp.Add => "+", BinaryOp.Subtract => "-",
            BinaryOp.Multiply => "*", BinaryOp.Divide => "/", BinaryOp.Modulo => "%",
            BinaryOp.Equal => "=", BinaryOp.NotEqual => "!=",
            BinaryOp.Less => "<", BinaryOp.LessOrEqual => "<=",
            BinaryOp.Greater => ">", BinaryOp.GreaterOrEqual => ">=",
            BinaryOp.And => "and", BinaryOp.Or => "or",
            _ => op.ToString()
        };

        public override void CollectColumns(ICollection<string> into)
        {
            Left.CollectColumns(into);
            Right.CollectColumns(into);
        }

        public override string ToString() => $"({Left} {Symbol(Op)} {Right})";
    }

    /// <summary>Negation, arithmetic or logical.</summary>
    public sealed class UnaryExpr : Expr
    {
        public bool IsNot { get; }
        public Expr Operand { get; }

        public UnaryExpr(bool isNot, Expr operand)
        {
            IsNot = isNot;
            Operand = operand ?? throw new ArgumentNullException(nameof(operand));
        }

        public override ExprValue Evaluate(IRowContext row)
        {
            ExprValue v = Operand.Evaluate(row);
            if (v.IsMissing) return ExprValue.Missing;
            return IsNot ? ExprValue.Bool(!v.AsBool) : ExprValue.Number(-v.AsNumber);
        }

        public override bool TryResolveType(
            IReadOnlyDictionary<string, ColumnType> schema, out ExprType type, out string error)
        {
            type = ExprType.Any;
            if (!Operand.TryResolveType(schema, out ExprType ot, out error)) return false;

            ExprType wanted = IsNot ? ExprType.Boolean : ExprType.Number;
            if (!BinaryExpr.Accepts(ot, wanted))
            {
                error = IsNot
                    ? $"'not' needs true/false, but got {BinaryExpr.Describe(ot)}."
                    : $"'-' needs a number, but got {BinaryExpr.Describe(ot)}.";
                return false;
            }

            type = wanted;
            return true;
        }

        public override void CollectColumns(ICollection<string> into) => Operand.CollectColumns(into);

        public override string ToString() => IsNot ? $"not {Operand}" : $"-{Operand}";
    }

    /// <summary>A three-way choice: <c>if(condition, then, otherwise)</c>.</summary>
    public sealed class ConditionalExpr : Expr
    {
        public Expr Condition { get; }
        public Expr Then { get; }
        public Expr Otherwise { get; }

        public ConditionalExpr(Expr condition, Expr then, Expr otherwise)
        {
            Condition = condition ?? throw new ArgumentNullException(nameof(condition));
            Then = then ?? throw new ArgumentNullException(nameof(then));
            Otherwise = otherwise ?? throw new ArgumentNullException(nameof(otherwise));
        }

        public override ExprValue Evaluate(IRowContext row)
        {
            ExprValue c = Condition.Evaluate(row);

            // A missing condition is neither branch. Treating it as false would silently sort
            // unknown rows in with the ones that genuinely failed the test.
            if (c.IsMissing) return ExprValue.Missing;

            return c.AsBool ? Then.Evaluate(row) : Otherwise.Evaluate(row);
        }

        public override bool TryResolveType(
            IReadOnlyDictionary<string, ColumnType> schema, out ExprType type, out string error)
        {
            type = ExprType.Any;
            if (!Condition.TryResolveType(schema, out ExprType ct, out error)) return false;
            if (!BinaryExpr.Accepts(ct, ExprType.Boolean))
            {
                error = $"The first argument of if() must be true/false, "
                      + $"but got {BinaryExpr.Describe(ct)}.";
                return false;
            }

            if (!Then.TryResolveType(schema, out ExprType tt, out error)) return false;
            if (!Otherwise.TryResolveType(schema, out ExprType et, out error)) return false;

            // Mismatched branches are allowed to fall back to Any rather than being refused: a
            // formula returning a number in one case and text in another is odd but not wrong, and
            // it is stored as text.
            type = tt == et ? tt : ExprType.Any;
            return true;
        }

        public override void CollectColumns(ICollection<string> into)
        {
            Condition.CollectColumns(into);
            Then.CollectColumns(into);
            Otherwise.CollectColumns(into);
        }

        public override string ToString() => $"if({Condition}, {Then}, {Otherwise})";
    }

    /// <summary>A call to one of the built-in functions.</summary>
    public sealed class FunctionExpr : Expr
    {
        public string Name { get; }
        public IReadOnlyList<Expr> Arguments { get; }

        public FunctionExpr(string name, IReadOnlyList<Expr> arguments)
        {
            Name = name;
            Arguments = arguments ?? Array.Empty<Expr>();
        }

        public override ExprValue Evaluate(IRowContext row)
            => ExprFunctions.Invoke(Name, Arguments, row);

        public override bool TryResolveType(
            IReadOnlyDictionary<string, ColumnType> schema, out ExprType type, out string error)
            => ExprFunctions.TryResolve(Name, Arguments, schema, out type, out error);

        public override void CollectColumns(ICollection<string> into)
        {
            for (int i = 0; i < Arguments.Count; i++)
            {
                Arguments[i].CollectColumns(into);
            }
        }

        public override string ToString()
        {
            var parts = new string[Arguments.Count];
            for (int i = 0; i < Arguments.Count; i++)
            {
                parts[i] = Arguments[i].ToString();
            }

            return $"{Name}({string.Join(", ", parts)})";
        }
    }
}
