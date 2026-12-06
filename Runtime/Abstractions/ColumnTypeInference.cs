using System;
using System.Collections.Generic;
using System.Globalization;

namespace AroAro.DataCore
{
    /// <summary>
    /// The single policy for deciding a column's <see cref="ColumnType"/> from raw text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every import path routes through here. There used to be three separate rules — a strict
    /// all-or-nothing one in the CSV importer and two different 70%-of-the-first-100-rows votes —
    /// which meant the same file could type differently depending on which door it came through,
    /// and a column that was 71% numeric silently turned 29% of its cells into NaN.
    /// </para>
    /// <para>
    /// Three things are deliberate here:
    /// </para>
    /// <para>
    /// <b>Missing is not the same as unparseable.</b> A blank cell, or one of the textual null
    /// markers real exports are full of ("NA", "-", "null"), is absent from the vote entirely. It
    /// is not evidence that the column is text.
    /// </para>
    /// <para>
    /// <b>Dissent is reported, never swallowed.</b> A tolerance exists because one typo in three
    /// thousand rows should not demote a numeric column to text and destroy every calculation over
    /// it — that is what pandas and DuckDB do, and what an analyst expects. But the cells that
    /// lost the vote are counted and sampled in <see cref="ColumnTypeVote"/> so a caller can say
    /// "4 cells could not be read as numbers" instead of quietly producing NaN.
    /// </para>
    /// <para>
    /// <b>The sample is spread, not the first N rows.</b> Files whose first hundred rows are clean
    /// and whose later rows carry a footer, a total, or an "n/a" are the common case, and head-only
    /// sampling is blind to exactly that.
    /// </para>
    /// </remarks>
    public static class ColumnTypeInference
    {
        /// <summary>Cells examined per column when the caller does not say otherwise.</summary>
        public const int DefaultSampleSize = 500;

        /// <summary>
        /// Share of non-missing cells that must parse as a type for the column to take it.
        /// </summary>
        /// <remarks>
        /// Unanimity, deliberately. Any fraction below 1.0 is a threshold nobody can predict from
        /// the outside: at 0.95 a column of five values with one bad cell becomes text while the
        /// same defect in a hundred values stays numeric, which is arbitrary from the user's seat.
        /// Worse, tolerance means a total can silently omit rows — the failure this whole class
        /// exists to prevent.
        /// <para>
        /// So the rule is "every value fits, or the column is text", and the tolerant reading is
        /// offered rather than taken: see <see cref="ColumnTypeVote.Suggested"/>, which reports the
        /// more specific type that nearly fits and exactly what taking it would cost. Losing data
        /// then requires someone to say so.
        /// </para>
        /// </remarks>
        public const double DefaultAgreement = 1.0;

        /// <summary>Unparseable examples retained for the caller's diagnostics.</summary>
        const int k_MaxDissentExamples = 3;

        /// <summary>
        /// Textual stand-ins for "no value". Matched case-insensitively after trimming.
        /// </summary>
        /// <remarks>
        /// Deliberately does not include <c>"0"</c>, <c>"false"</c> or <c>"unknown"</c>: those are
        /// values a domain expert may well have meant, and silently dropping them would change
        /// counts and averages.
        /// </remarks>
        static readonly HashSet<string> s_MissingTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "", "-", "--", "---", "na", "n/a", "#n/a", "null", "(null)", "nil", "none",
            "nan", "?", ".."
        };

        /// <summary>
        /// Textual booleans. <c>1</c>/<c>0</c> are pointedly absent — a binary numeric flag is far
        /// more useful as a number you can sum than as a bool you cannot.
        /// </summary>
        static readonly Dictionary<string, bool> s_BooleanTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            ["true"] = true, ["false"] = false,
            ["yes"] = true, ["no"] = false,
            ["y"] = true, ["n"] = false,
            ["t"] = true, ["f"] = false
        };

        /// <summary>
        /// Date and time layouts accepted without guessing.
        /// </summary>
        /// <remarks>
        /// ISO forms come first because they are unambiguous. Slash forms are resolved as
        /// month-first, matching <see cref="CultureInfo.InvariantCulture"/> — a stated assumption
        /// rather than a per-cell guess, because inferring day-first from one row and month-first
        /// from the next would type the column from whichever ordering happened to appear.
        /// </remarks>
        static readonly string[] s_DateFormats =
        {
            "yyyy-MM-dd",
            "yyyy-MM-ddTHH:mm:ss",
            "yyyy-MM-ddTHH:mm:ssK",
            "yyyy-MM-ddTHH:mm:ss.fffK",
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm",
            "yyyy/MM/dd",
            "yyyy-MM",
            "MM/dd/yyyy",
            "MM/dd/yyyy HH:mm:ss",
            "M/d/yyyy",
            "dd-MMM-yyyy",
            "MMM d, yyyy",
            "MMMM d, yyyy"
        };

        /// <summary>
        /// Decides a column's type, reporting how the vote went.
        /// </summary>
        /// <param name="values">Raw cell text. Nulls are treated as missing.</param>
        /// <param name="sampleSize">
        /// Cells to examine, spread across the column. Pass a non-positive value to examine all.
        /// </param>
        /// <param name="agreement">
        /// Share of non-missing cells that must parse. 1.0 demands unanimity.
        /// </param>
        public static ColumnTypeVote Analyse(
            IReadOnlyList<string> values,
            int sampleSize = DefaultSampleSize,
            double agreement = DefaultAgreement)
        {
            if (values == null || values.Count == 0)
            {
                return ColumnTypeVote.Empty;
            }

            agreement = Math.Clamp(agreement, 0.0, 1.0);

            // The sample is bounded, so holding it is cheap — and it lets the dissent examples be
            // collected against the type actually chosen. Counting them during the tally instead
            // would only ever catch cells that parsed as *nothing*, so a numeric column containing
            // a stray date would report a loss it could not illustrate.
            var sampled = new List<string>();
            int missing = 0;

            foreach (int index in SampleIndices(values.Count, sampleSize))
            {
                string raw = values[index];
                if (IsMissing(raw))
                {
                    missing++;
                }
                else
                {
                    sampled.Add(raw);
                }
            }

            int considered = sampled.Count;
            if (considered == 0)
            {
                // Every sampled cell was missing. Text is the honest answer: nothing here says
                // otherwise, and claiming Numeric would invent an aggregatable column out of blanks.
                return new ColumnTypeVote(ColumnType.String, considered: 0, missing, 0, null);
            }

            int boolCount = 0, numberCount = 0, dateCount = 0;
            foreach (string raw in sampled)
            {
                if (TryParseBoolean(raw, out _)) boolCount++;
                if (TryParseNumber(raw, out _)) numberCount++;
                if (TryParseDateTime(raw, out _)) dateCount++;
            }

            double needed = considered * agreement;

            // Most specific first. Number precedes DateTime so that a bare year ("2024") or a
            // packed key ("20240115") stays a number rather than becoming a date, which is both
            // what an analyst expects and what keeps such columns groupable.
            ColumnType decided;
            int agreeing;
            if (boolCount >= needed) { decided = ColumnType.Boolean; agreeing = boolCount; }
            else if (numberCount >= needed) { decided = ColumnType.Numeric; agreeing = numberCount; }
            else if (dateCount >= needed) { decided = ColumnType.DateTime; agreeing = dateCount; }
            else { decided = ColumnType.String; agreeing = considered; }

            // When the column lands on text, name the specific type most of it *would* fit and
            // what taking that would cost. A measure with one typo in it is the common case, and
            // "revenue is text" with no further explanation gives the user nothing to act on.
            ColumnType suggested = decided;
            int suggestedLoss = 0;
            if (decided == ColumnType.String)
            {
                if (boolCount > numberCount && boolCount > dateCount && boolCount > 0)
                {
                    suggested = ColumnType.Boolean; suggestedLoss = considered - boolCount;
                }
                else if (numberCount >= dateCount && numberCount > 0)
                {
                    suggested = ColumnType.Numeric; suggestedLoss = considered - numberCount;
                }
                else if (dateCount > 0)
                {
                    suggested = ColumnType.DateTime; suggestedLoss = considered - dateCount;
                }
            }

            return new ColumnTypeVote(
                decided, considered, missing, considered - agreeing,
                CollectRejects(sampled, decided),
                suggested, suggestedLoss,
                suggested == decided ? null : CollectRejects(sampled, suggested));
        }

        /// <summary>
        /// Decides a column's type, discarding the diagnostics.
        /// </summary>
        public static ColumnType Infer(
            IReadOnlyList<string> values,
            int sampleSize = DefaultSampleSize,
            double agreement = DefaultAgreement)
            => Analyse(values, sampleSize, agreement).Type;

        /// <summary>
        /// Indices to examine: the whole column when it is small, otherwise the head, the tail,
        /// and an even spread between them.
        /// </summary>
        /// <remarks>
        /// The tail is included on purpose. Totals rows, "n/a" runs and format changes cluster at
        /// the end of hand-maintained exports, and a head-only sample cannot see them.
        /// </remarks>
        public static IEnumerable<int> SampleIndices(int rowCount, int sampleSize)
        {
            if (rowCount <= 0)
            {
                yield break;
            }

            if (sampleSize <= 0 || rowCount <= sampleSize)
            {
                for (int i = 0; i < rowCount; i++)
                {
                    yield return i;
                }
                yield break;
            }

            // Stride the column so the sample spans it, then always finish on the last row.
            double stride = (double)(rowCount - 1) / (sampleSize - 1);
            int previous = -1;
            for (int s = 0; s < sampleSize; s++)
            {
                int index = (int)Math.Round(s * stride);
                if (index <= previous)
                {
                    index = previous + 1;
                }

                if (index >= rowCount)
                {
                    break;
                }

                previous = index;
                yield return index;
            }
        }

        /// <summary>
        /// A few sampled cells that <paramref name="type"/> cannot represent, for diagnostics.
        /// </summary>
        static List<string> CollectRejects(List<string> sampled, ColumnType type)
        {
            List<string> rejects = null;
            foreach (string raw in sampled)
            {
                if (Accepts(type, raw))
                {
                    continue;
                }

                rejects ??= new List<string>(k_MaxDissentExamples);
                rejects.Add(raw);
                if (rejects.Count == k_MaxDissentExamples)
                {
                    break;
                }
            }

            return rejects;
        }

        /// <summary>
        /// Whether a column of <paramref name="type"/> can hold <paramref name="raw"/> without
        /// losing it.
        /// </summary>
        /// <remarks>
        /// Missing cells are representable by every type — absence is storable. <see
        /// cref="ColumnType.String"/> accepts anything, and <see cref="ColumnType.Unknown"/>
        /// accepts nothing, since a column whose type was never established cannot promise to
        /// round-trip a value.
        /// </remarks>
        public static bool Accepts(ColumnType type, string raw)
        {
            if (IsMissing(raw))
            {
                return true;
            }

            return type switch
            {
                ColumnType.String => true,
                ColumnType.Boolean => TryParseBoolean(raw, out _),
                ColumnType.Numeric => TryParseNumber(raw, out _),
                ColumnType.DateTime => TryParseDateTime(raw, out _),
                _ => false
            };
        }

        /// <summary>Whether a cell carries no value, including the textual null markers.</summary>
        public static bool IsMissing(string raw)
            => string.IsNullOrWhiteSpace(raw) || s_MissingTokens.Contains(raw.Trim());

        /// <summary>Parses the textual booleans. Does not accept <c>1</c>/<c>0</c>.</summary>
        public static bool TryParseBoolean(string raw, out bool value)
        {
            value = false;
            return !string.IsNullOrWhiteSpace(raw)
                && s_BooleanTokens.TryGetValue(raw.Trim(), out value);
        }

        /// <summary>
        /// Parses a number culture-invariantly, rejecting the non-finite spellings.
        /// </summary>
        /// <remarks>
        /// <c>double.TryParse</c> accepts "NaN" and "Infinity", which would type a column of error
        /// markers as numeric and then store values that DataCore treats as missing anyway. Both
        /// are refused here so they fall through to the missing-token path or to text.
        /// </remarks>
        public static bool TryParseNumber(string raw, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            if (!double.TryParse(
                    raw, NumberStyles.Any, CultureInfo.InvariantCulture, out double parsed))
            {
                return false;
            }

            if (double.IsNaN(parsed) || double.IsInfinity(parsed))
            {
                return false;
            }

            value = parsed;
            return true;
        }

        /// <summary>
        /// Parses a date or timestamp against the accepted layouts.
        /// </summary>
        /// <remarks>
        /// Requires a date-like separator or a letter before trying, because
        /// <c>DateTime.TryParse("5")</c> succeeds — it reads as the fifth of the current month —
        /// and would turn a column of small integers into dates that change meaning by the month
        /// the file was opened.
        /// </remarks>
        public static bool TryParseDateTime(string raw, out DateTime value)
        {
            value = default;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            string trimmed = raw.Trim();
            if (!LooksDateLike(trimmed))
            {
                return false;
            }

            if (DateTime.TryParseExact(
                    trimmed, s_DateFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out value))
            {
                return true;
            }

            return DateTime.TryParse(
                trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
        }

        /// <summary>
        /// Whether the text has the shape of a date at all: a separator, or a month name.
        /// </summary>
        static bool LooksDateLike(string trimmed)
        {
            bool hasSeparator = false, hasLetter = false;
            foreach (char c in trimmed)
            {
                if (c == '-' || c == '/' || c == ':')
                {
                    hasSeparator = true;
                }
                else if (char.IsLetter(c))
                {
                    hasLetter = true;
                }
            }

            // A leading sign is a separator by character but not by meaning, so "-5" must not
            // qualify on its own.
            if (hasSeparator && trimmed.Length > 0 && (trimmed[0] == '-' || trimmed[0] == '+'))
            {
                hasSeparator = trimmed.IndexOfAny(new[] { '-', '/', ':' }, 1) >= 0;
            }

            return hasSeparator || hasLetter;
        }
    }

    /// <summary>
    /// Reads one column out of row-major parsed text without copying it.
    /// </summary>
    /// <remarks>
    /// Importers hold CSV as a list of rows, but inference is a per-column question. Materialising
    /// each column to ask it would allocate a second copy of the whole file, so this presents a
    /// column as a list instead. Rows too short to reach <see cref="ColumnIndex"/> — ragged CSV is
    /// ordinary — read as <c>null</c>, which inference already treats as missing.
    /// </remarks>
    public readonly struct ColumnView : IReadOnlyList<string>
    {
        readonly IReadOnlyList<IReadOnlyList<string>> _rows;
        readonly int _firstRow;
        readonly int _count;

        /// <summary>The column this view reads.</summary>
        public int ColumnIndex { get; }

        /// <param name="rows">Parsed rows, including any header row.</param>
        /// <param name="columnIndex">The column to present.</param>
        /// <param name="firstRow">
        /// First row to include. Lets a caller skip a header without copying the list — which for a
        /// large file would otherwise cost a reference per row for nothing.
        /// </param>
        /// <param name="count">Rows to include, or -1 for all remaining.</param>
        public ColumnView(
            IReadOnlyList<IReadOnlyList<string>> rows,
            int columnIndex,
            int firstRow = 0,
            int count = -1)
        {
            _rows = rows ?? throw new ArgumentNullException(nameof(rows));
            ColumnIndex = columnIndex;
            _firstRow = Math.Max(0, firstRow);
            int remaining = Math.Max(0, _rows.Count - _firstRow);
            _count = count < 0 ? remaining : Math.Min(count, remaining);
        }

        public int Count => _count;

        public string this[int index]
        {
            get
            {
                if (index < 0 || index >= _count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                IReadOnlyList<string> row = _rows[_firstRow + index];
                return row != null && ColumnIndex < row.Count ? row[ColumnIndex] : null;
            }
        }

        public IEnumerator<string> GetEnumerator()
        {
            for (int i = 0; i < Count; i++)
            {
                yield return this[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
            => GetEnumerator();
    }

    /// <summary>
    /// The outcome of typing one column, including what did not fit.
    /// </summary>
    /// <remarks>
    /// The counts exist so an importer can tell the user that cells were unreadable. Producing
    /// NaN without saying so is the failure this type is here to prevent.
    /// </remarks>
    public readonly struct ColumnTypeVote
    {
        /// <summary>The type the column takes.</summary>
        public ColumnType Type { get; }

        /// <summary>Non-missing cells examined.</summary>
        public int Considered { get; }

        /// <summary>Cells that were blank or a textual null marker.</summary>
        public int Missing { get; }

        /// <summary>
        /// Non-missing cells that <see cref="Type"/> cannot represent, and which will therefore
        /// read as missing once stored.
        /// </summary>
        public int Unparseable { get; }

        /// <summary>A few unparseable cells, verbatim, for a diagnostic message.</summary>
        public IReadOnlyList<string> Examples { get; }

        /// <summary>
        /// A more specific type that most of the column would fit, when <see cref="Type"/> had to
        /// fall back to text. Equal to <see cref="Type"/> when there is nothing to offer.
        /// </summary>
        /// <remarks>
        /// This is the recoverable half of a strict decision. A revenue column with one typo is
        /// text — correctly, because reading it as numeric would drop a row out of every total —
        /// but the user still needs to be told it is *nearly* numeric and offered the conversion.
        /// </remarks>
        public ColumnType Suggested { get; }

        /// <summary>Non-missing cells that would be lost by taking <see cref="Suggested"/>.</summary>
        public int SuggestedLoss { get; }

        /// <summary>A few cells <see cref="Suggested"/> would reject.</summary>
        public IReadOnlyList<string> SuggestedRejects { get; }

        /// <summary>Whether a more specific reading is available at a cost.</summary>
        public bool HasSuggestion => Suggested != Type;

        /// <summary>Whether any cell will be lost by storing the column as <see cref="Type"/>.</summary>
        public bool IsLossy => Unparseable > 0;

        public ColumnTypeVote(
            ColumnType type, int considered, int missing, int unparseable,
            IReadOnlyList<string> examples,
            ColumnType suggested = ColumnType.Unknown, int suggestedLoss = 0,
            IReadOnlyList<string> suggestedRejects = null)
        {
            Type = type;
            Considered = considered;
            Missing = missing;
            Unparseable = unparseable;
            Examples = examples ?? Array.Empty<string>();
            Suggested = suggested == ColumnType.Unknown ? type : suggested;
            SuggestedLoss = suggestedLoss;
            SuggestedRejects = suggestedRejects ?? Array.Empty<string>();
        }

        /// <summary>A column with no cells at all.</summary>
        public static ColumnTypeVote Empty
            => new(ColumnType.String, 0, 0, 0, null);

        /// <summary>
        /// A one-line account of the more specific reading on offer, or <c>null</c> when there is
        /// none.
        /// </summary>
        public string DescribeSuggestion(string columnName)
        {
            if (!HasSuggestion)
            {
                return null;
            }

            int fitting = Considered - SuggestedLoss;
            string sample = SuggestedRejects.Count > 0
                ? $" ({string.Join(", ", Quote(SuggestedRejects))})"
                : string.Empty;

            return $"Column '{columnName}' is stored as text, but {fitting} of {Considered} values "
                 + $"read as {Suggested}. Converting would discard {SuggestedLoss}{sample}.";
        }

        /// <summary>
        /// A one-line account of the loss, or <c>null</c> when nothing was lost.
        /// </summary>
        public string DescribeLoss(string columnName)
        {
            if (!IsLossy)
            {
                return null;
            }

            string sample = Examples.Count > 0
                ? $" (e.g. {string.Join(", ", Quote(Examples))})"
                : string.Empty;

            return $"Column '{columnName}' read as {Type}: "
                 + $"{Unparseable} of {Considered} values could not be interpreted "
                 + $"and will be treated as missing{sample}.";
        }

        static IEnumerable<string> Quote(IReadOnlyList<string> values)
        {
            foreach (string v in values)
            {
                yield return $"'{v}'";
            }
        }
    }
}
