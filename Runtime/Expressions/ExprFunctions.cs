using System;
using System.Collections.Generic;
using System.Globalization;

namespace AroAro.DataCore.Expressions
{
    /// <summary>
    /// Every function a calculated field may call.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The list is closed, and that is the security model. There is no reflection, no dynamic
    /// dispatch to arbitrary methods, and no escape hatch: a name that is not in this table is a
    /// parse error, so the worst a malicious or confused formula can do is compute a wrong number.
    /// That is what makes calculated fields shippable on a device where executing generated code is
    /// not an option.
    /// </para>
    /// <para>
    /// Two deliberate omissions. There is no <c>now()</c> or <c>today()</c>: a formula that depends
    /// on the clock produces different results on re-evaluation, which would make a saved analysis
    /// unreproducible and a provenance trail a lie. Pass the date in as a literal or a column
    /// instead. And there are no aggregates — no <c>sum()</c>, no <c>avg()</c> — because those
    /// depend on a grouping this expression cannot see; aggregation is the query layer's job, where
    /// it can also be pushed down to the engine.
    /// </para>
    /// </remarks>
    public static class ExprFunctions
    {
        /// <summary>How many arguments a function takes, and what it returns.</summary>
        readonly struct Signature
        {
            public readonly int MinArgs;
            public readonly int MaxArgs;
            public readonly ExprType Returns;
            public readonly ExprType ArgType;
            public readonly string Summary;

            public Signature(
                int minArgs, int maxArgs, ExprType returns, ExprType argType, string summary)
            {
                MinArgs = minArgs;
                MaxArgs = maxArgs;
                Returns = returns;
                ArgType = argType;
                Summary = summary;
            }
        }

        static readonly Dictionary<string, Signature> s_Signatures =
            new(StringComparer.OrdinalIgnoreCase)
        {
            // ---- numbers
            ["abs"] = new(1, 1, ExprType.Number, ExprType.Number, "Distance from zero."),
            ["round"] = new(1, 2, ExprType.Number, ExprType.Any, "Round, optionally to N decimals."),
            ["floor"] = new(1, 1, ExprType.Number, ExprType.Number, "Round down."),
            ["ceil"] = new(1, 1, ExprType.Number, ExprType.Number, "Round up."),
            ["sqrt"] = new(1, 1, ExprType.Number, ExprType.Number, "Square root."),
            ["power"] = new(2, 2, ExprType.Number, ExprType.Number, "Raise to a power."),
            ["ln"] = new(1, 1, ExprType.Number, ExprType.Number, "Natural logarithm."),
            ["log10"] = new(1, 1, ExprType.Number, ExprType.Number, "Base-10 logarithm."),
            ["exp"] = new(1, 1, ExprType.Number, ExprType.Number, "e to the power."),
            ["sign"] = new(1, 1, ExprType.Number, ExprType.Number, "-1, 0 or 1."),
            ["min"] = new(2, 8, ExprType.Number, ExprType.Number, "Smallest of its arguments."),
            ["max"] = new(2, 8, ExprType.Number, ExprType.Number, "Largest of its arguments."),
            ["clamp"] = new(3, 3, ExprType.Number, ExprType.Number, "Confine to a range."),

            // ---- text
            ["upper"] = new(1, 1, ExprType.Text, ExprType.Any, "Upper case."),
            ["lower"] = new(1, 1, ExprType.Text, ExprType.Any, "Lower case."),
            ["trim"] = new(1, 1, ExprType.Text, ExprType.Any, "Remove surrounding spaces."),
            ["length"] = new(1, 1, ExprType.Number, ExprType.Any, "Number of characters."),
            ["concat"] = new(2, 8, ExprType.Text, ExprType.Any, "Join values into text."),
            ["contains"] = new(2, 2, ExprType.Boolean, ExprType.Any, "Whether text contains a part."),
            ["startswith"] = new(2, 2, ExprType.Boolean, ExprType.Any, "Whether text begins with a part."),
            ["endswith"] = new(2, 2, ExprType.Boolean, ExprType.Any, "Whether text ends with a part."),
            ["replace"] = new(3, 3, ExprType.Text, ExprType.Any, "Replace every occurrence."),
            ["substring"] = new(2, 3, ExprType.Text, ExprType.Any, "Part of text by position."),
            ["split"] = new(3, 3, ExprType.Text, ExprType.Any, "Nth piece after splitting."),

            // ---- dates. Parts are numbers so they can be compared and grouped.
            ["year"] = new(1, 1, ExprType.Number, ExprType.Date, "Calendar year."),
            ["quarter"] = new(1, 1, ExprType.Number, ExprType.Date, "Quarter, 1-4."),
            ["month"] = new(1, 1, ExprType.Number, ExprType.Date, "Month, 1-12."),
            ["day"] = new(1, 1, ExprType.Number, ExprType.Date, "Day of month."),
            ["weekday"] = new(1, 1, ExprType.Number, ExprType.Date, "Day of week, 1=Monday."),
            ["hour"] = new(1, 1, ExprType.Number, ExprType.Date, "Hour, 0-23."),
            ["minute"] = new(1, 1, ExprType.Number, ExprType.Date, "Minute, 0-59."),
            ["datetrunc"] = new(2, 2, ExprType.Date, ExprType.Any, "Round a date down to a unit."),
            ["dateadd"] = new(3, 3, ExprType.Date, ExprType.Any, "Shift a date by N units."),
            ["datediff"] = new(3, 3, ExprType.Number, ExprType.Any, "Whole units between two dates."),
            ["date"] = new(3, 3, ExprType.Date, ExprType.Number, "Build a date from y, m, d."),

            // ---- missing values and conversion
            ["isnull"] = new(1, 1, ExprType.Boolean, ExprType.Any, "Whether a value is absent."),
            ["ifnull"] = new(2, 2, ExprType.Any, ExprType.Any, "Substitute when absent."),
            ["coalesce"] = new(2, 8, ExprType.Any, ExprType.Any, "First present value."),
            ["tonumber"] = new(1, 1, ExprType.Number, ExprType.Any, "Read text as a number."),
            ["totext"] = new(1, 1, ExprType.Text, ExprType.Any, "Render as text."),
            ["todate"] = new(1, 1, ExprType.Date, ExprType.Any, "Read text as a date.")
        };

        /// <summary>The units <c>datetrunc</c>, <c>dateadd</c> and <c>datediff</c> accept.</summary>
        static readonly HashSet<string> s_DateUnits = new(StringComparer.OrdinalIgnoreCase)
        {
            "year", "quarter", "month", "week", "day", "hour", "minute", "second"
        };

        /// <summary>Whether a name is a known function.</summary>
        public static bool Exists(string name) => s_Signatures.ContainsKey(name);

        /// <summary>Every function name, for completion and documentation.</summary>
        public static IEnumerable<string> Names => s_Signatures.Keys;

        /// <summary>A one-line description of a function, or <c>null</c>.</summary>
        public static string Describe(string name)
            => s_Signatures.TryGetValue(name, out Signature s) ? s.Summary : null;

        // ------------------------------------------------------------------ validation

        /// <summary>
        /// Checks a call's arity and argument types, and reports what it returns.
        /// </summary>
        public static bool TryResolve(
            string name, IReadOnlyList<Expr> args,
            IReadOnlyDictionary<string, ColumnType> schema,
            out ExprType type, out string error)
        {
            type = ExprType.Any;

            if (!s_Signatures.TryGetValue(name, out Signature sig))
            {
                error = $"Unknown function '{name}'.";
                return false;
            }

            if (args.Count < sig.MinArgs || args.Count > sig.MaxArgs)
            {
                error = sig.MinArgs == sig.MaxArgs
                    ? $"{name}() takes {sig.MinArgs} argument{(sig.MinArgs == 1 ? "" : "s")}, "
                      + $"but got {args.Count}."
                    : $"{name}() takes between {sig.MinArgs} and {sig.MaxArgs} arguments, "
                      + $"but got {args.Count}.";
                return false;
            }

            var argTypes = new ExprType[args.Count];
            for (int i = 0; i < args.Count; i++)
            {
                if (!args[i].TryResolveType(schema, out argTypes[i], out error))
                {
                    return false;
                }
            }

            // Where a signature declares a uniform argument type, enforce it. Functions taking
            // mixed arguments (datetrunc's unit-plus-date, round's optional precision) declare
            // Any and are checked individually below.
            if (sig.ArgType != ExprType.Any)
            {
                for (int i = 0; i < argTypes.Length; i++)
                {
                    if (!BinaryExpr.Accepts(argTypes[i], sig.ArgType))
                    {
                        error = $"{name}() expects {BinaryExpr.Describe(sig.ArgType)} "
                              + $"but argument {i + 1} is {BinaryExpr.Describe(argTypes[i])}.";
                        return false;
                    }
                }
            }

            // A misspelled unit is a mistake worth catching before the query runs rather than
            // returning missing for every row and leaving the user to wonder why.
            if (IsDateUnitFunction(name) && !CheckDateUnit(name, args, out error))
            {
                return false;
            }

            // These forward their operands' type rather than having one of their own.
            if (string.Equals(name, "ifnull", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "coalesce", StringComparison.OrdinalIgnoreCase))
            {
                ExprType first = argTypes[0];
                bool uniform = true;
                for (int i = 1; i < argTypes.Length; i++)
                {
                    if (argTypes[i] != first) { uniform = false; break; }
                }

                type = uniform ? first : ExprType.Any;
                error = null;
                return true;
            }

            type = sig.Returns;
            error = null;
            return true;
        }

        static bool IsDateUnitFunction(string name)
            => string.Equals(name, "datetrunc", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "dateadd", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "datediff", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Verifies that a date function's unit argument is a literal from the accepted set.
        /// </summary>
        /// <remarks>
        /// Required to be a literal on purpose. A unit computed at runtime could not be checked
        /// here, and the whole value of this grammar is that mistakes surface before the data is
        /// touched.
        /// </remarks>
        static bool CheckDateUnit(string name, IReadOnlyList<Expr> args, out string error)
        {
            error = null;
            if (args.Count == 0)
            {
                return true;
            }

            if (args[0] is LiteralExpr lit && lit.Value.Kind == ExprKind.Text)
            {
                if (s_DateUnits.Contains(lit.Value.AsText))
                {
                    return true;
                }

                error = $"{name}() does not know the unit '{lit.Value.AsText}'. "
                      + $"Use one of: {string.Join(", ", s_DateUnits)}.";
                return false;
            }

            error = $"The first argument of {name}() must be a literal unit "
                  + $"such as 'month', not a computed value.";
            return false;
        }

        // ------------------------------------------------------------------ evaluation

        /// <summary>Calls a function for one row.</summary>
        public static ExprValue Invoke(string name, IReadOnlyList<Expr> args, IRowContext row)
        {
            // coalesce and isnull must see missing operands, so they are handled before the
            // blanket missing-propagation rule that every other function wants.
            switch (name.ToLowerInvariant())
            {
                case "isnull":
                    return ExprValue.Bool(args[0].Evaluate(row).IsMissing);

                case "ifnull":
                {
                    ExprValue v = args[0].Evaluate(row);
                    return v.IsMissing ? args[1].Evaluate(row) : v;
                }

                case "coalesce":
                    for (int i = 0; i < args.Count; i++)
                    {
                        ExprValue v = args[i].Evaluate(row);
                        if (!v.IsMissing) return v;
                    }
                    return ExprValue.Missing;
            }

            var values = new ExprValue[args.Count];
            for (int i = 0; i < args.Count; i++)
            {
                values[i] = args[i].Evaluate(row);
            }

            return Apply(name.ToLowerInvariant(), values);
        }

        static ExprValue Apply(string name, ExprValue[] a)
        {
            // Anything reached here propagates missing: a function of an unknown value is unknown.
            // The exceptions were dealt with above.
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i].IsMissing) return ExprValue.Missing;
            }

            switch (name)
            {
                // ---- numbers
                case "abs": return ExprValue.Number(Math.Abs(a[0].AsNumber));
                case "round":
                    int digits = a.Length > 1 ? (int)Math.Round(a[1].AsNumber) : 0;
                    digits = Math.Clamp(digits, 0, 15);
                    return ExprValue.Number(
                        Math.Round(a[0].AsNumber, digits, MidpointRounding.AwayFromZero));
                case "floor": return ExprValue.Number(Math.Floor(a[0].AsNumber));
                case "ceil": return ExprValue.Number(Math.Ceiling(a[0].AsNumber));
                case "sqrt":
                    // Missing rather than NaN: the root of a negative is undefined, and NaN would
                    // travel silently into whatever consumed it.
                    return a[0].AsNumber < 0
                        ? ExprValue.Missing
                        : ExprValue.Number(Math.Sqrt(a[0].AsNumber));
                case "power": return ExprValue.Number(Math.Pow(a[0].AsNumber, a[1].AsNumber));
                case "ln":
                    return a[0].AsNumber <= 0
                        ? ExprValue.Missing
                        : ExprValue.Number(Math.Log(a[0].AsNumber));
                case "log10":
                    return a[0].AsNumber <= 0
                        ? ExprValue.Missing
                        : ExprValue.Number(Math.Log10(a[0].AsNumber));
                case "exp": return ExprValue.Number(Math.Exp(a[0].AsNumber));
                case "sign": return ExprValue.Number(Math.Sign(a[0].AsNumber));
                case "min":
                {
                    double m = a[0].AsNumber;
                    for (int i = 1; i < a.Length; i++) m = Math.Min(m, a[i].AsNumber);
                    return ExprValue.Number(m);
                }
                case "max":
                {
                    double m = a[0].AsNumber;
                    for (int i = 1; i < a.Length; i++) m = Math.Max(m, a[i].AsNumber);
                    return ExprValue.Number(m);
                }
                case "clamp":
                    return ExprValue.Number(
                        Math.Clamp(a[0].AsNumber, a[1].AsNumber, a[2].AsNumber));

                // ---- text
                case "upper": return ExprValue.Text(a[0].ToString().ToUpperInvariant());
                case "lower": return ExprValue.Text(a[0].ToString().ToLowerInvariant());
                case "trim": return ExprValue.Text(a[0].ToString().Trim());
                case "length": return ExprValue.Number(a[0].ToString().Length);
                case "concat":
                {
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < a.Length; i++) sb.Append(a[i].ToString());
                    return ExprValue.Text(sb.ToString());
                }
                case "contains":
                    return ExprValue.Bool(
                        a[0].ToString().Contains(a[1].ToString(), StringComparison.Ordinal));
                case "startswith":
                    return ExprValue.Bool(
                        a[0].ToString().StartsWith(a[1].ToString(), StringComparison.Ordinal));
                case "endswith":
                    return ExprValue.Bool(
                        a[0].ToString().EndsWith(a[1].ToString(), StringComparison.Ordinal));
                case "replace":
                    return ExprValue.Text(
                        a[0].ToString().Replace(a[1].ToString(), a[2].ToString()));
                case "substring":
                {
                    string s = a[0].ToString();
                    // 1-based, as every spreadsheet and BI tool does it. Out-of-range clamps to
                    // empty rather than throwing, because a formula must not fail on one odd row.
                    int start = (int)Math.Round(a[1].AsNumber) - 1;
                    if (start < 0) start = 0;
                    if (start >= s.Length) return ExprValue.Text(string.Empty);
                    int len = a.Length > 2 ? (int)Math.Round(a[2].AsNumber) : s.Length - start;
                    if (len < 0) len = 0;
                    len = Math.Min(len, s.Length - start);
                    return ExprValue.Text(s.Substring(start, len));
                }
                case "split":
                {
                    string[] parts = a[0].ToString().Split(a[1].ToString());
                    int index = (int)Math.Round(a[2].AsNumber) - 1;
                    return index < 0 || index >= parts.Length
                        ? ExprValue.Missing
                        : ExprValue.Text(parts[index]);
                }

                // ---- dates
                case "year": return DatePart(a[0], d => d.Year);
                case "quarter": return DatePart(a[0], d => (d.Month - 1) / 3 + 1);
                case "month": return DatePart(a[0], d => d.Month);
                case "day": return DatePart(a[0], d => d.Day);
                // 1 = Monday, so that a week reads Mon..Sun rather than starting mid-week as
                // DayOfWeek's Sunday-is-zero would give.
                case "weekday": return DatePart(a[0], d => ((int)d.DayOfWeek + 6) % 7 + 1);
                case "hour": return DatePart(a[0], d => d.Hour);
                case "minute": return DatePart(a[0], d => d.Minute);

                case "datetrunc":
                {
                    if (a[1].Kind != ExprKind.Date) return ExprValue.Missing;
                    return ExprValue.Date(Truncate(a[1].AsDate, a[0].ToString()));
                }
                case "dateadd":
                {
                    if (a[2].Kind != ExprKind.Date) return ExprValue.Missing;
                    return ExprValue.Date(
                        Shift(a[2].AsDate, a[0].ToString(), (int)Math.Round(a[1].AsNumber)));
                }
                case "datediff":
                {
                    if (a[1].Kind != ExprKind.Date || a[2].Kind != ExprKind.Date)
                        return ExprValue.Missing;
                    return ExprValue.Number(Difference(a[1].AsDate, a[2].AsDate, a[0].ToString()));
                }
                case "date":
                {
                    int y = (int)Math.Round(a[0].AsNumber);
                    int mo = (int)Math.Round(a[1].AsNumber);
                    int dy = (int)Math.Round(a[2].AsNumber);
                    if (y < 1 || y > 9999 || mo < 1 || mo > 12 || dy < 1
                        || dy > DateTime.DaysInMonth(y, mo))
                    {
                        return ExprValue.Missing;
                    }
                    return ExprValue.Date(new DateTime(y, mo, dy));
                }

                // ---- conversion
                case "tonumber":
                    if (a[0].Kind == ExprKind.Number) return a[0];
                    return ColumnTypeInference.TryParseNumber(a[0].ToString(), out double n)
                        ? ExprValue.Number(n)
                        : ExprValue.Missing;
                case "totext": return ExprValue.Text(a[0].ToString());
                case "todate":
                    if (a[0].Kind == ExprKind.Date) return a[0];
                    return ColumnTypeInference.TryParseDateTime(a[0].ToString(), out DateTime pd)
                        ? ExprValue.Date(pd)
                        : ExprValue.Missing;

                default:
                    return ExprValue.Missing;
            }
        }

        static ExprValue DatePart(ExprValue v, Func<DateTime, int> part)
            => v.Kind == ExprKind.Date
                ? ExprValue.Number(part(v.AsDate))
                : ExprValue.Missing;

        static DateTime Truncate(DateTime d, string unit) => unit.ToLowerInvariant() switch
        {
            "year" => new DateTime(d.Year, 1, 1),
            "quarter" => new DateTime(d.Year, (d.Month - 1) / 3 * 3 + 1, 1),
            "month" => new DateTime(d.Year, d.Month, 1),
            // Weeks start Monday, matching weekday().
            "week" => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7)),
            "day" => d.Date,
            "hour" => new DateTime(d.Year, d.Month, d.Day, d.Hour, 0, 0),
            "minute" => new DateTime(d.Year, d.Month, d.Day, d.Hour, d.Minute, 0),
            _ => d
        };

        static DateTime Shift(DateTime d, string unit, int amount) => unit.ToLowerInvariant() switch
        {
            "year" => d.AddYears(amount),
            "quarter" => d.AddMonths(amount * 3),
            "month" => d.AddMonths(amount),
            "week" => d.AddDays(amount * 7),
            "day" => d.AddDays(amount),
            "hour" => d.AddHours(amount),
            "minute" => d.AddMinutes(amount),
            "second" => d.AddSeconds(amount),
            _ => d
        };

        /// <summary>
        /// Whole units from <paramref name="from"/> to <paramref name="to"/>.
        /// </summary>
        /// <remarks>
        /// Calendar units count boundaries crossed, not elapsed time divided: the months between
        /// 31 January and 1 February is one, because a month boundary was crossed, and dividing
        /// days by 30 would say zero. This is what a spreadsheet does and what people expect.
        /// </remarks>
        static double Difference(DateTime from, DateTime to, string unit)
        {
            switch (unit.ToLowerInvariant())
            {
                case "year": return to.Year - from.Year;
                case "quarter":
                    return (to.Year - from.Year) * 4
                         + ((to.Month - 1) / 3 - (from.Month - 1) / 3);
                case "month": return (to.Year - from.Year) * 12 + (to.Month - from.Month);
                case "week":
                    return Math.Floor((Truncate(to, "week") - Truncate(from, "week")).TotalDays / 7);
                case "day": return (to.Date - from.Date).TotalDays;
                case "hour": return Math.Floor((to - from).TotalHours);
                case "minute": return Math.Floor((to - from).TotalMinutes);
                case "second": return Math.Floor((to - from).TotalSeconds);
                default: return 0;
            }
        }
    }
}
