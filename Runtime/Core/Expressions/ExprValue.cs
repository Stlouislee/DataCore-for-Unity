using System;
using System.Globalization;

namespace AroAro.DataCore.Expressions
{
    /// <summary>The kinds a calculated value can take.</summary>
    public enum ExprKind
    {
        /// <summary>No value. Propagates through every operator.</summary>
        Missing = 0,
        Number = 1,
        Text = 2,
        Boolean = 3,
        Date = 4
    }

    /// <summary>
    /// A value flowing through an expression.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A tagged union rather than <c>object</c>, so that evaluating a row's worth of arithmetic
    /// costs no allocations. Calculated fields are evaluated once per row per column, which on a
    /// large table means millions of times, and boxing every intermediate would put the cost
    /// somewhere a user would feel it.
    /// </para>
    /// <para>
    /// Missing propagates. If a row's cost is absent then <c>revenue - cost</c> is absent too, not
    /// zero — the same rule SQL applies to NULL, and the only one that does not invent data. This
    /// differs deliberately from how DataCore's <em>aggregates</em> treat missing values, which skip
    /// them: skipping is right when reducing a column to one number, and wrong when computing one
    /// row's value from another's, where there is nothing to skip to.
    /// </para>
    /// </remarks>
    public readonly struct ExprValue : IEquatable<ExprValue>
    {
        readonly double _number;
        readonly string _text;

        /// <summary>Which kind of value this is.</summary>
        public ExprKind Kind { get; }

        ExprValue(ExprKind kind, double number, string text)
        {
            Kind = kind;
            _number = number;
            _text = text;
        }

        /// <summary>The absent value.</summary>
        public static readonly ExprValue Missing = new(ExprKind.Missing, 0, null);

        /// <summary>True.</summary>
        public static readonly ExprValue True = new(ExprKind.Boolean, 1, null);

        /// <summary>False.</summary>
        public static readonly ExprValue False = new(ExprKind.Boolean, 0, null);

        /// <summary>A number, or <see cref="Missing"/> if it is not finite.</summary>
        public static ExprValue Number(double value)
            => double.IsNaN(value) || double.IsInfinity(value)
                ? Missing
                : new ExprValue(ExprKind.Number, value, null);

        /// <summary>Text, or <see cref="Missing"/> if null.</summary>
        public static ExprValue Text(string value)
            => value == null ? Missing : new ExprValue(ExprKind.Text, 0, value);

        /// <summary>A boolean.</summary>
        public static ExprValue Bool(bool value) => value ? True : False;

        /// <summary>A date, stored as ticks so that comparison and arithmetic stay cheap.</summary>
        public static ExprValue Date(DateTime value)
            => new(ExprKind.Date, value.Ticks, null);

        /// <summary>Whether this carries no value.</summary>
        public bool IsMissing => Kind == ExprKind.Missing;

        /// <summary>The numeric value. Valid for <see cref="ExprKind.Number"/>.</summary>
        public double AsNumber => _number;

        /// <summary>The text value. Valid for <see cref="ExprKind.Text"/>.</summary>
        public string AsText => _text;

        /// <summary>The truth value. Valid for <see cref="ExprKind.Boolean"/>.</summary>
        public bool AsBool => _number != 0;

        /// <summary>The date value. Valid for <see cref="ExprKind.Date"/>.</summary>
        public DateTime AsDate => new((long)_number);

        /// <summary>
        /// Reads a stored cell into a value, using the column's type to decide how.
        /// </summary>
        public static ExprValue FromCell(object cell, ColumnType type)
        {
            if (cell == null)
            {
                return Missing;
            }

            switch (type)
            {
                case ColumnType.Numeric:
                    return cell is double d
                        ? Number(d)
                        : (ColumnTypeInference.TryParseNumber(
                               Convert.ToString(cell, CultureInfo.InvariantCulture), out double p)
                            ? Number(p) : Missing);

                case ColumnType.Boolean:
                    return cell is bool b ? Bool(b) : Missing;

                case ColumnType.DateTime:
                    return cell is DateTime dt ? Date(dt) : Missing;

                default:
                    string s = Convert.ToString(cell, CultureInfo.InvariantCulture);
                    return ColumnTypeInference.IsMissing(s) ? Missing : Text(s);
            }
        }

        /// <summary>
        /// The value as it should be stored back into a column, or <c>null</c> when missing.
        /// </summary>
        public object ToCell() => Kind switch
        {
            ExprKind.Number => _number,
            ExprKind.Text => _text,
            ExprKind.Boolean => AsBool,
            ExprKind.Date => AsDate,
            _ => null
        };

        /// <summary>The storage type a column of these values needs.</summary>
        public ColumnType StorageType => Kind switch
        {
            ExprKind.Number => ColumnType.Numeric,
            ExprKind.Boolean => ColumnType.Boolean,
            ExprKind.Date => ColumnType.DateTime,
            ExprKind.Text => ColumnType.String,
            _ => ColumnType.Unknown
        };

        /// <summary>
        /// Renders the value invariantly, so a calculated column reads the same on every device.
        /// </summary>
        public override string ToString() => Kind switch
        {
            ExprKind.Missing => string.Empty,
            ExprKind.Number => _number.ToString("R", CultureInfo.InvariantCulture),
            ExprKind.Text => _text,
            ExprKind.Boolean => AsBool ? "true" : "false",
            ExprKind.Date => AsDate.TimeOfDay == TimeSpan.Zero
                ? AsDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : AsDate.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            _ => string.Empty
        };

        public bool Equals(ExprValue other)
        {
            if (Kind != other.Kind)
            {
                return false;
            }

            return Kind == ExprKind.Text
                ? string.Equals(_text, other._text, StringComparison.Ordinal)
                : _number.Equals(other._number);
        }

        public override bool Equals(object obj) => obj is ExprValue v && Equals(v);

        public override int GetHashCode()
            => Kind == ExprKind.Text
                ? (_text?.GetHashCode() ?? 0)
                : _number.GetHashCode();
    }

    /// <summary>
    /// The static type an expression will produce, known before it runs.
    /// </summary>
    /// <remarks>
    /// The reason to have a grammar rather than generated code: an expression can be checked
    /// against a schema and rejected with a precise message <em>before</em> touching data. Generated
    /// Python cannot be — its errors surface at row 40,000 of a run the user is already waiting on.
    /// </remarks>
    public enum ExprType
    {
        /// <summary>Not yet determined, or genuinely polymorphic.</summary>
        Any = 0,
        Number = 1,
        Text = 2,
        Boolean = 3,
        Date = 4
    }
}
