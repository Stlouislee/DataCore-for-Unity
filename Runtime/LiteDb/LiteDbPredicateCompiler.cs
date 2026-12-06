using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AroAro.DataCore.Query;
using LiteDB;

namespace AroAro.DataCore.LiteDb
{
    /// <summary>
    /// What a backend has verified about the values a column actually holds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// LiteDB compares values of different BSON types by <i>type order</i> (null &lt; numbers &lt;
    /// string &lt; … &lt; boolean &lt; date), while <see cref="ValueComparison"/> compares them by
    /// value with an invariant-string fallback. The two only agree when a column holds a single
    /// kind of value, so the compiler asks these questions before it emits an ordering or a text
    /// comparison, and declines when the answer is no.
    /// </para>
    /// <para>
    /// Answering must be exact: a "true" that is not backed by the stored data turns a decline into
    /// a wrong answer. Implementations are expected to verify against storage rather than trust a
    /// declared column type, and to cache the verdict until the data changes.
    /// </para>
    /// </remarks>
    public interface ILiteDbColumnFacts
    {
        /// <summary>
        /// True when every value in the column is either a <see cref="double"/> — finite or not —
        /// or missing (BSON null or absent). No integers, strings, dates or booleans.
        /// </summary>
        /// <remarks>
        /// Doubles are called out rather than "numbers" because comparing two <i>different</i>
        /// numeric BSON types routes through <see cref="decimal"/>, which rounds to 15 significant
        /// digits and throws on NaN. A column that is all doubles compares as plain doubles.
        /// </remarks>
        bool IsDoubleOrMissing(string column);

        /// <summary>
        /// True when every value in the column is either missing (BSON null or absent) or a string.
        /// </summary>
        bool IsTextOrMissing(string column);
    }

    /// <summary>
    /// Compiles a <see cref="Predicate"/> into a LiteDB <see cref="BsonExpression"/> that selects
    /// exactly the rows <see cref="PredicateEvaluator"/> would select — or declines.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Rows are stored as <c>{ _id, RowIndex, Data }</c>, so every column reference compiles to
    /// <c>$.Data.&lt;column&gt;</c> — the same expression <c>CreateIndex</c> passes to
    /// <c>EnsureIndex</c>, which is what lets the optimiser turn a filter into an index seek
    /// instead of a full scan.
    /// </para>
    /// <para><b>Declining is the point.</b> LiteDB's expression semantics differ from
    /// <see cref="ValueComparison"/> in ways that are invisible until they produce a subtly wrong
    /// answer, so every node either compiles to something provably identical or returns
    /// <c>null</c> and the caller falls back to the in-memory evaluator. The known differences,
    /// and how each is handled:</para>
    /// <list type="bullet">
    /// <item><description><b>Mixed types.</b> <c>$.Data.x &gt; 5</c> is <i>true</i> in LiteDB for
    /// every string, boolean and date in the column, because those types sort above numbers.
    /// Ordering comparisons therefore compile only for a column verified to hold nothing but
    /// doubles (see <see cref="ILiteDbColumnFacts"/>); equality compiles for any column by testing
    /// the type explicitly.</description></item>
    /// <item><description><b>String comparison.</b> LiteDB compares strings with the database
    /// collation, which is culture-aware and case-insensitive by default — <c>= 'abc'</c> matches
    /// <c>'ABC'</c>. <see cref="ValueComparison"/> is ordinal. Every string test therefore goes
    /// through <c>IS_MATCH</c> with an anchored, escaped regular expression, which is ordinal and
    /// case-sensitive. Where an index can still help, the collation comparison is kept as a cheap
    /// pre-filter <i>in front of</i> the regex: it can only ever match more rows than the ordinal
    /// test, never fewer.</description></item>
    /// <item><description><b>Missing values.</b> A BSON null sorts below every number, so
    /// <c>$.Data.x &lt; 5</c> matches rows with no measurement at all; NaN sorts below that again.
    /// Both are excluded explicitly, because <see cref="ValueComparison"/> answers false for every
    /// comparison against a missing cell.</description></item>
    /// <item><description><b>Numeric width.</b> Comparing two different numeric BSON types routes
    /// through <see cref="decimal"/>, which rounds to 15 significant digits and throws
    /// <see cref="OverflowException"/> on NaN or ±Infinity. Operands are therefore always bound as
    /// doubles and ordering comparisons are restricted to all-double columns, so both sides are
    /// the same type and the comparison is a plain <c>double</c> comparison.</description></item>
    /// <item><description><b>Dates.</b> LiteDB stores dates in UTC and materialises them as local
    /// time inside an expression, so a date operand cannot be bound without knowing which one the
    /// engine will compare against. Date operands decline.</description></item>
    /// </list>
    /// </remarks>
    public sealed class LiteDbPredicateCompiler : IPredicateVisitor<BsonExpression>
    {
        /// <summary>A predicate LiteDB accepts that selects every row.</summary>
        const string MatchAll = "1 = 1";

        /// <summary>A predicate LiteDB accepts that selects no row.</summary>
        /// <remarks>
        /// Used wherever the reference semantics can be shown to match nothing — an empty
        /// <c>in</c> set, a comparison against null, a NaN operand — so those queries cost an
        /// empty index seek rather than a scan.
        /// </remarks>
        const string MatchNone = "1 = 0";

        /// <summary>
        /// Largest <c>in</c> set worth pushing down, since it compiles to a chain of alternatives.
        /// </summary>
        const int MaxInSetSize = 256;

        readonly ILiteDbColumnFacts _facts;
        readonly BsonDocument _parameters = new BsonDocument();
        int _nextParameter;

        LiteDbPredicateCompiler(ILiteDbColumnFacts facts)
        {
            _facts = facts ?? UnverifiedColumns.Instance;
        }

        /// <summary>
        /// Compiles a predicate, or reports that it cannot be expressed faithfully.
        /// </summary>
        /// <param name="predicate">Filter to compile. Null means "match everything".</param>
        /// <param name="facts">
        /// What has been verified about the columns. Null means nothing has, which restricts the
        /// compiler to tests that hold for any column contents.
        /// </param>
        /// <param name="expression">The compiled expression, or null when declined.</param>
        /// <returns>True when <paramref name="expression"/> is exactly equivalent to
        /// <see cref="PredicateEvaluator"/> on the same rows.</returns>
        public static bool TryCompile(Predicate predicate, ILiteDbColumnFacts facts, out BsonExpression expression)
        {
            var compiler = new LiteDbPredicateCompiler(facts);

            BsonExpression compiled = predicate == null
                ? Source(MatchAll)
                : predicate.Accept(compiler);

            if (compiled == null)
            {
                expression = null;
                return false;
            }

            expression = Source(compiled.Source);
            foreach (KeyValuePair<string, BsonValue> parameter in compiler._parameters)
            {
                expression.Parameters[parameter.Key] = parameter.Value;
            }

            return true;
        }

        // ---------------------------------------------------------------- visitor

        /// <inheritdoc/>
        public BsonExpression VisitAlways(bool value) => Source(value ? MatchAll : MatchNone);

        /// <inheritdoc/>
        public BsonExpression VisitComparison(string column, QueryOp op, object value)
        {
            string path = ColumnPath(column);
            if (path == null)
            {
                return null;
            }

            switch (op)
            {
                case QueryOp.IsNull:
                    return Source(Missing(path));

                case QueryOp.IsNotNull:
                    return Source(NotMissing(path));

                case QueryOp.Eq:
                    return Wrap(Equality(path, column, value));

                case QueryOp.Ne:
                {
                    string equality = Equality(path, column, value);
                    return equality == null
                        ? null
                        // A missing cell is not "not equal" — it is unanswerable, and
                        // ValueComparison answers false. Spelling that out is what keeps the
                        // negation from quietly picking up every empty row.
                        : Source($"({NotMissing(path)} AND ({equality}) = false)");
                }

                case QueryOp.Gt:
                case QueryOp.Ge:
                case QueryOp.Lt:
                case QueryOp.Le:
                    return Wrap(Ordering(path, column, op, value));

                case QueryOp.Contains:
                case QueryOp.StartsWith:
                case QueryOp.EndsWith:
                    return Wrap(Text(path, column, op, value));

                default:
                    return null;
            }
        }

        /// <inheritdoc/>
        public BsonExpression VisitIn(string column, IReadOnlyList<object> values)
        {
            string path = ColumnPath(column);
            if (path == null)
            {
                return null;
            }

            if (values == null || values.Count == 0)
            {
                return Source(MatchNone);
            }

            if (values.Count > MaxInSetSize)
            {
                // The engine has to test the alternatives one by one, while ValueMatchSet hashes
                // them — past a certain size pushing this down would be slower than not.
                return null;
            }

            var alternatives = new List<string>(values.Count);
            foreach (object value in values)
            {
                string alternative = InCandidate(path, column, value);
                if (alternative == null)
                {
                    return null;
                }

                alternatives.Add($"({alternative})");
            }

            return Source($"({string.Join(" OR ", alternatives)})");
        }

        /// <inheritdoc/>
        public BsonExpression VisitBoolean(BooleanOperator op, IReadOnlyList<Predicate> operands)
        {
            if (operands == null || operands.Count == 0)
            {
                return Source(op == BooleanOperator.And ? MatchAll : MatchNone);
            }

            var parts = new List<string>(operands.Count);
            foreach (Predicate operand in operands)
            {
                BsonExpression compiled = operand.Accept(this);
                if (compiled == null)
                {
                    // One unexpressible branch makes the whole tree unexpressible: an AND could in
                    // principle still narrow the scan, but an OR could not, and a filter that is
                    // "mostly" pushed down is exactly the kind of half-correct behaviour this
                    // compiler exists to avoid.
                    return null;
                }

                parts.Add($"({compiled.Source})");
            }

            string separator = op == BooleanOperator.And ? " AND " : " OR ";
            return Source($"({string.Join(separator, parts)})");
        }

        /// <inheritdoc/>
        public BsonExpression VisitNot(Predicate operand)
        {
            BsonExpression compiled = operand?.Accept(this);
            return compiled == null ? null : Source($"(({compiled.Source}) = false)");
        }

        // ---------------------------------------------------------------- comparisons

        /// <summary>
        /// Equality, exactly as <see cref="ValueComparison.AreEqual"/> defines it — including its
        /// cross-type rule that a stored <c>30</c> equals the queried string <c>"30"</c>.
        /// </summary>
        string Equality(string path, string column, object value)
        {
            if (value == null)
            {
                // ValueComparison.Matches answers false for a null operand rather than treating it
                // as an is-null test, so this genuinely matches nothing.
                return MatchNone;
            }

            if (ValueComparison.TryToDouble(value, out double number))
            {
                if (MissingValue.IsMissing(number))
                {
                    // A missing cell answers false to everything and a stored number can never
                    // equal NaN — but ValueComparison's last-resort rule still matches a cell that
                    // literally spells "NaN", so that one case has to be kept.
                    return OrdinalEquals(path, ValueComparison.ToInvariantString(number));
                }

                if (_facts.IsDoubleOrMissing(column))
                {
                    // Both sides are doubles, so this is a plain double comparison — and it is the
                    // one shape the optimiser can turn into an index seek.
                    return $"{path} = {Parameter(number)}";
                }

                return $"((IS_NUMBER({path}) = true AND DOUBLE({path}) = {Parameter(number)})"
                       + $" OR {OrdinalEquals(path, ValueComparison.ToInvariantString(number))})";
            }

            if (value is bool flag)
            {
                return $"((IS_BOOL({path}) = true AND {path} = {Parameter(flag)})"
                       + $" OR {OrdinalEquals(path, flag ? "True" : "False")})";
            }

            if (value is string text)
            {
                // A number, boolean or date whose invariant text is this operand would also match
                // under ValueComparison's last-resort string comparison; rather than reproduce
                // every type's formatting inside the engine, decline operands that could name one.
                return LooksLikeAnotherType(text) ? null : OrdinalEquals(path, text);
            }

            // DateTime (stored UTC, materialised local inside expressions) and anything reached
            // through object.ToString() are left to the in-memory evaluator.
            return null;
        }

        /// <summary>
        /// Ordering comparison. Only compiles for a column verified to hold nothing but doubles,
        /// because for anything else LiteDB's answer is a type-order comparison and
        /// <see cref="ValueComparison"/>'s is an ordinal comparison of the two values' text.
        /// </summary>
        /// <remarks>
        /// The extra bound on each form is what keeps missing values out. In BSON order a null
        /// sorts below every number and NaN below that, so <c>x &lt; 5</c> would otherwise return
        /// every row with no measurement, and <c>x &gt; 5</c> would return every +∞. Both bounds
        /// stay index-friendly: the optimiser seeks on the first comparison and applies the second
        /// as a filter.
        /// </remarks>
        string Ordering(string path, string column, QueryOp op, object value)
        {
            if (!ValueComparison.TryToDouble(value, out double number) || MissingValue.IsMissing(number))
            {
                return null;
            }

            if (!_facts.IsDoubleOrMissing(column))
            {
                return null;
            }

            string operand = Parameter(number);

            switch (op)
            {
                case QueryOp.Gt:
                    return $"({path} > {operand} AND {path} < {Parameter(double.PositiveInfinity)})";

                case QueryOp.Ge:
                    return $"({path} >= {operand} AND {path} < {Parameter(double.PositiveInfinity)})";

                case QueryOp.Lt:
                    return $"({path} < {operand} AND {path} > {Parameter(double.NegativeInfinity)})";

                case QueryOp.Le:
                    return $"({path} <= {operand} AND {path} > {Parameter(double.NegativeInfinity)})";

                default:
                    return null;
            }
        }

        /// <summary>
        /// Substring tests. <see cref="ValueComparison"/> applies them to the invariant text of
        /// <i>any</i> cell, so this compiles only for a column verified to hold nothing but
        /// strings; formatting a number or a date inside the engine would be culture-dependent.
        /// </summary>
        string Text(string path, string column, QueryOp op, object value)
        {
            if (value == null || !_facts.IsTextOrMissing(column))
            {
                return null;
            }

            string needle = Regex.Escape(ValueComparison.ToInvariantString(value));

            string pattern;
            switch (op)
            {
                case QueryOp.Contains:
                    pattern = needle;
                    break;

                case QueryOp.StartsWith:
                    pattern = @"\A" + needle;
                    break;

                case QueryOp.EndsWith:
                    pattern = needle + @"\z";
                    break;

                default:
                    return null;
            }

            return $"(IS_STRING({path}) = true AND IS_MATCH({path}, {Parameter(pattern)}) = true)";
        }

        /// <summary>
        /// One candidate of an <c>in</c> set.
        /// </summary>
        /// <remarks>
        /// <see cref="ValueMatchSet"/> is deliberately not the same as a chain of equality tests:
        /// a null candidate matches a missing cell (equality never does), NaN matches NaN, and the
        /// lenient number/string cross-match only runs in one direction. Each case is spelled out
        /// here rather than delegated to <see cref="Equality"/>.
        /// </remarks>
        string InCandidate(string path, string column, object value)
        {
            if (value == null)
            {
                // ValueMatchSet compares the cell as a CLR value, where an absent key and a stored
                // null are both null — but a NaN is a number, not a null.
                return $"IS_NULL({path}) = true";
            }

            if (ValueComparison.TryToDouble(value, out double number))
            {
                if (MissingValue.IsMissing(number))
                {
                    // NaN equals NaN under BsonValue comparison, and the type guard keeps the
                    // comparison double-to-double so it cannot overflow through decimal.
                    return $"(IS_DOUBLE({path}) = true AND {path} = {Parameter(number)})";
                }

                return _facts.IsDoubleOrMissing(column)
                    ? $"{path} = {Parameter(number)}"
                    : $"(IS_NUMBER({path}) = true AND DOUBLE({path}) = {Parameter(number)})";
            }

            if (value is bool flag)
            {
                return $"((IS_BOOL({path}) = true AND {path} = {Parameter(flag)})"
                       + $" OR {OrdinalEquals(path, flag ? "True" : "False")})";
            }

            if (value is string text)
            {
                return LooksLikeAnotherType(text) ? null : OrdinalEquals(path, text);
            }

            return null;
        }

        // ---------------------------------------------------------------- building blocks

        /// <summary>
        /// Ordinal, case-sensitive string equality.
        /// </summary>
        /// <remarks>
        /// The collation comparison in front is redundant for correctness and there for speed: it
        /// is index-seekable, and because two ordinally equal strings are always collation-equal
        /// it can only widen the candidate set, never narrow it. The regex then cuts it back to
        /// exactly the ordinal matches.
        /// </remarks>
        string OrdinalEquals(string path, string text)
            => $"(IS_STRING({path}) = true AND {path} = {Parameter(text)}"
               + $" AND IS_MATCH({path}, {Parameter(@"\A" + Regex.Escape(text) + @"\z")}) = true)";

        /// <summary>
        /// Tests a cell for DataCore's notion of missing: absent, BSON null, or a non-finite
        /// number. See <see cref="MissingValue"/>.
        /// </summary>
        /// <remarks>
        /// The finite test is bounded rather than a NaN check because LiteDB has no NaN predicate:
        /// only a double can be non-finite, and a double that is neither greater than -∞ nor less
        /// than +∞ is NaN or an infinity. The <c>IS_DOUBLE</c> guard in front matters — LiteDB's
        /// <c>AND</c> is lazy, and comparing an integer cell against an infinite operand would
        /// throw while converting to decimal.
        /// </remarks>
        string Missing(string path)
            => $"(IS_NULL({path}) = true OR (IS_DOUBLE({path}) = true AND {Finite(path)} = false))";

        /// <summary>The complement of <see cref="Missing"/>.</summary>
        string NotMissing(string path)
            => $"(IS_NULL({path}) = false AND (IS_DOUBLE({path}) = false OR {Finite(path)}))";

        string Finite(string path)
            => $"({path} > {Parameter(double.NegativeInfinity)} AND {path} < {Parameter(double.PositiveInfinity)})";

        /// <summary>
        /// Whether a string operand could also be the invariant text of a non-string cell, which
        /// <see cref="ValueComparison.AreEqual"/> would treat as equal.
        /// </summary>
        static bool LooksLikeAnotherType(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            if (double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture, out _))
            {
                return true;
            }

            if (string.Equals(text, "True", StringComparison.Ordinal)
                || string.Equals(text, "False", StringComparison.Ordinal))
            {
                return true;
            }

            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                return true;
            }

            // An ObjectId's text is 24 hexadecimal characters; a cell holding one would compare
            // equal to that text under ValueComparison's last-resort rule.
            if (text.Length == 24)
            {
                bool hexadecimal = true;
                for (int i = 0; i < text.Length && hexadecimal; i++)
                {
                    hexadecimal = Uri.IsHexDigit(text[i]);
                }

                if (hexadecimal)
                {
                    return true;
                }
            }

            return Guid.TryParse(text, out _);
        }

        /// <summary>
        /// Builds the path to a column inside the row document.
        /// </summary>
        /// <remarks>
        /// A plain name is emitted unquoted so that the source matches the expression
        /// <c>CreateIndex</c> registered (<c>$.Data.&lt;column&gt;</c>) — the optimiser matches
        /// indexes by expression source, so the quoted form would silently forfeit the index.
        /// Names that cannot be spelled either way decline.
        /// </remarks>
        internal static string ColumnPath(string column)
        {
            if (string.IsNullOrEmpty(column))
            {
                return null;
            }

            if (IsPlainName(column))
            {
                return "$.Data." + column;
            }

            for (int i = 0; i < column.Length; i++)
            {
                char c = column[i];
                if (c == '"' || c == '\\' || char.IsControl(c))
                {
                    return null;
                }
            }

            return "$.Data.[\"" + column + "\"]";
        }

        static bool IsPlainName(string column)
        {
            char first = column[0];
            if (!(char.IsLetter(first) || first == '_'))
            {
                return false;
            }

            for (int i = 1; i < column.Length; i++)
            {
                char c = column[i];
                if (!(char.IsLetterOrDigit(c) || c == '_'))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Binds a value and returns the placeholder that refers to it.</summary>
        /// <remarks>
        /// Values are always bound, never formatted into the expression text: it keeps operand
        /// types exact (a double stays a double instead of becoming an integer literal) and there
        /// is no quoting to get wrong.
        /// </remarks>
        string Parameter(BsonValue value)
        {
            string name = "p" + _nextParameter++.ToString(CultureInfo.InvariantCulture);
            _parameters[name] = value;
            return "@" + name;
        }

        static BsonExpression Source(string source) => BsonExpression.Create(source);

        static BsonExpression Wrap(string source) => source == null ? null : Source(source);

        /// <summary>Knows nothing about any column, so every column-dependent test declines.</summary>
        sealed class UnverifiedColumns : ILiteDbColumnFacts
        {
            public static readonly ILiteDbColumnFacts Instance = new UnverifiedColumns();

            public bool IsDoubleOrMissing(string column) => false;

            public bool IsTextOrMissing(string column) => false;
        }
    }
}
