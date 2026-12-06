using System;
using System.Collections.Generic;

namespace AroAro.DataCore
{
    /// <summary>
    /// The facts about every <see cref="SemanticType"/>, and a best-effort reading of which one a
    /// real column carries.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Detection is deliberately not a model call. It runs on a headset, per column, while someone
    /// waits — and more importantly, a wrong answer from a lookup table is inspectable and fixable,
    /// whereas a wrong answer from a language model is neither. The evidence used is the column
    /// name, its storage type, and where available its observed range, which between them settle the
    /// cases that matter: that <c>price</c> must not be summed, that <c>latitude</c> is a coordinate
    /// rather than a measure, that <c>fiscal_year</c> identifies rather than measures, and that
    /// <c>month</c> sorts as months.
    /// </para>
    /// <para>
    /// It will sometimes be wrong, so <see cref="Detect"/> reports how it decided and every
    /// consumer is expected to let the user override. Guessing silently and being unchallengeable
    /// is the failure mode to avoid; guessing openly is useful.
    /// </para>
    /// <para>
    /// Matching is case- and separator-insensitive: <c>UnitPrice</c>, <c>unit_price</c> and
    /// <c>Unit Price</c> are the same word to this code.
    /// </para>
    /// </remarks>
    public static class SemanticTypeRegistry
    {
        // ------------------------------------------------------------------ the table

        static readonly Dictionary<SemanticType, SemanticTypeInfo> s_Table = BuildTable();

        static Dictionary<SemanticType, SemanticTypeInfo> BuildTable()
        {
            var t = new Dictionary<SemanticType, SemanticTypeInfo>();

            void Add(
                SemanticType type, AggregationRole role, DomainShape shape,
                bool ordered, bool continuous,
                (double, double)? domain = null, double? centre = null, string unit = null)
                => t[type] = new SemanticTypeInfo(
                    type, role, shape, ordered, continuous, domain, centre, unit);

            Add(SemanticType.Unknown, AggregationRole.Unknown, DomainShape.Unknown, false, false);

            // Temporal instants are continuous and ordered: they belong on an axis, not in headers.
            Add(SemanticType.DateTime, AggregationRole.Dimension, DomainShape.Open, true, true);
            Add(SemanticType.Date, AggregationRole.Dimension, DomainShape.Open, true, true);
            Add(SemanticType.TimeOfDay, AggregationRole.Dimension, DomainShape.Cyclic, true, true);

            // Temporal parts are ordered but discrete, and the cyclic ones wrap — which is why
            // December must sit beside January on a colour scale rather than at the opposite end.
            Add(SemanticType.Year, AggregationRole.Dimension, DomainShape.Open, true, false);
            Add(SemanticType.Quarter, AggregationRole.Dimension, DomainShape.Cyclic, true, false, (1, 4));
            Add(SemanticType.Month, AggregationRole.Dimension, DomainShape.Cyclic, true, false, (1, 12));
            Add(SemanticType.Week, AggregationRole.Dimension, DomainShape.Cyclic, true, false, (1, 53));
            Add(SemanticType.DayOfMonth, AggregationRole.Dimension, DomainShape.Cyclic, true, false, (1, 31));
            Add(SemanticType.DayOfWeek, AggregationRole.Dimension, DomainShape.Cyclic, true, false, (1, 7));
            Add(SemanticType.Hour, AggregationRole.Dimension, DomainShape.Cyclic, true, false, (0, 23));
            Add(SemanticType.YearMonth, AggregationRole.Dimension, DomainShape.Open, true, false);

            // A span is a measure; an instant is not. Adding two durations means something.
            Add(SemanticType.Duration, AggregationRole.Additive, DomainShape.Open, true, true);

            // Money. Price is the one that catches people out: summing a unit-price column across
            // rows yields a number with no referent, so it averages instead.
            Add(SemanticType.Amount, AggregationRole.Additive, DomainShape.Open, true, true);
            Add(SemanticType.Price, AggregationRole.Intensive, DomainShape.Open, true, true);
            Add(SemanticType.Cost, AggregationRole.Additive, DomainShape.Open, true, true);
            Add(SemanticType.Revenue, AggregationRole.Additive, DomainShape.Open, true, true);
            Add(SemanticType.Profit, AggregationRole.SignedAdditive, DomainShape.Open, true, true, null, 0d);

            Add(SemanticType.Quantity, AggregationRole.Additive, DomainShape.Open, true, true);
            Add(SemanticType.Temperature, AggregationRole.Intensive, DomainShape.Open, true, true, null, 0d, "°");
            Add(SemanticType.Distance, AggregationRole.Additive, DomainShape.Open, true, true);
            Add(SemanticType.Weight, AggregationRole.Additive, DomainShape.Open, true, true);
            Add(SemanticType.Speed, AggregationRole.Intensive, DomainShape.Open, true, true);
            Add(SemanticType.Area, AggregationRole.Additive, DomainShape.Open, true, true);

            // Proportions are bounded, so an axis should show 0..100 rather than the observed
            // 12..14 — narrowing to the data would dramatise a difference that is barely there.
            Add(SemanticType.Percentage, AggregationRole.Intensive, DomainShape.Bounded, true, true, (0, 100), null, "%");
            Add(SemanticType.Ratio, AggregationRole.Intensive, DomainShape.Open, true, true);
            Add(SemanticType.Rate, AggregationRole.Intensive, DomainShape.Open, true, true);

            Add(SemanticType.PercentageChange, AggregationRole.Intensive, DomainShape.Open, true, true, null, 0d, "%");
            Add(SemanticType.Delta, AggregationRole.SignedAdditive, DomainShape.Open, true, true, null, 0d);
            Add(SemanticType.Sentiment, AggregationRole.Intensive, DomainShape.Bounded, true, true, (-1, 1), 0d);
            Add(SemanticType.Correlation, AggregationRole.Intensive, DomainShape.Bounded, true, true, (-1, 1), 0d);

            Add(SemanticType.Count, AggregationRole.Additive, DomainShape.Open, true, true);
            Add(SemanticType.Number, AggregationRole.Additive, DomainShape.Open, true, true);

            // Numeric, yet not measures. Averaging a rank is dubious and summing it is nonsense.
            Add(SemanticType.Rank, AggregationRole.Dimension, DomainShape.Open, true, false);
            Add(SemanticType.Score, AggregationRole.Intensive, DomainShape.Open, true, true);
            Add(SemanticType.Age, AggregationRole.Intensive, DomainShape.Open, true, true);
            Add(SemanticType.Identifier, AggregationRole.Identifier, DomainShape.Open, false, false);

            // Coordinates are numeric and continuous but must never be aggregated: the mean of two
            // latitudes is a place neither observation was.
            Add(SemanticType.Latitude, AggregationRole.Dimension, DomainShape.Bounded, true, true, (-90, 90), null, "°");
            Add(SemanticType.Longitude, AggregationRole.Dimension, DomainShape.Bounded, true, true, (-180, 180), null, "°");

            Add(SemanticType.Country, AggregationRole.Dimension, DomainShape.Fixed, false, false);
            Add(SemanticType.State, AggregationRole.Dimension, DomainShape.Fixed, false, false);
            Add(SemanticType.City, AggregationRole.Dimension, DomainShape.Open, false, false);
            Add(SemanticType.Region, AggregationRole.Dimension, DomainShape.Fixed, false, false);
            Add(SemanticType.Address, AggregationRole.Identifier, DomainShape.Open, false, false);
            Add(SemanticType.PostalCode, AggregationRole.Dimension, DomainShape.Open, false, false);

            Add(SemanticType.Category, AggregationRole.Dimension, DomainShape.Open, false, false);
            Add(SemanticType.Name, AggregationRole.Identifier, DomainShape.Open, false, false);
            Add(SemanticType.Status, AggregationRole.Dimension, DomainShape.Fixed, false, false);
            Add(SemanticType.Flag, AggregationRole.Dimension, DomainShape.Fixed, false, false);
            Add(SemanticType.Direction, AggregationRole.Dimension, DomainShape.Cyclic, true, false);
            Add(SemanticType.Email, AggregationRole.Identifier, DomainShape.Open, false, false);
            Add(SemanticType.Url, AggregationRole.Identifier, DomainShape.Open, false, false);
            Add(SemanticType.Range, AggregationRole.Dimension, DomainShape.Open, true, false);
            Add(SemanticType.Text, AggregationRole.Identifier, DomainShape.Open, false, false);

            return t;
        }

        /// <summary>The facts about a semantic type.</summary>
        public static SemanticTypeInfo Describe(SemanticType type)
            => s_Table.TryGetValue(type, out SemanticTypeInfo info)
                ? info
                : s_Table[SemanticType.Unknown];

        /// <summary>Every type the registry knows.</summary>
        public static IEnumerable<SemanticType> All => s_Table.Keys;

        // ------------------------------------------------------------------ natural orders

        /// <summary>
        /// Orderings that are correct but not alphabetical, so a band scale can place them properly.
        /// </summary>
        /// <remarks>
        /// Without this, a month axis reads April, August, December, February — which is not a
        /// mistake anybody has to be taught to see, and is the single most common way a chart of
        /// otherwise-correct data looks broken.
        /// </remarks>
        static readonly Dictionary<SemanticType, string[]> s_NaturalOrders = new()
        {
            [SemanticType.Month] = new[]
            {
                "january", "february", "march", "april", "may", "june",
                "july", "august", "september", "october", "november", "december"
            },
            [SemanticType.DayOfWeek] = new[]
            {
                "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"
            },
            [SemanticType.Quarter] = new[] { "q1", "q2", "q3", "q4" },
            [SemanticType.Direction] = new[]
            {
                "n", "ne", "e", "se", "s", "sw", "w", "nw"
            }
        };

        /// <summary>
        /// The natural order of a type's values, lower-cased, or <c>null</c> when alphabetical or
        /// numeric order is already right.
        /// </summary>
        public static IReadOnlyList<string> NaturalOrder(SemanticType type)
            => s_NaturalOrders.TryGetValue(type, out string[] order) ? order : null;

        /// <summary>
        /// Where a value sits in its type's natural order, or -1 when the type has none or the
        /// value is not part of it.
        /// </summary>
        /// <remarks>
        /// Matches on prefix so that "Jan", "jan." and "January" all place together, and so an
        /// abbreviated export sorts the same as a spelled-out one.
        /// </remarks>
        public static int NaturalIndexOf(SemanticType type, string value)
        {
            IReadOnlyList<string> order = NaturalOrder(type);
            if (order == null || string.IsNullOrWhiteSpace(value))
            {
                return -1;
            }

            string v = value.Trim().TrimEnd('.').ToLowerInvariant();
            for (int i = 0; i < order.Count; i++)
            {
                string canonical = order[i];
                if (v == canonical)
                {
                    return i;
                }

                // "jan" matches "january"; require 3 characters so "ma" cannot claim March over May.
                if (v.Length >= 3 && canonical.StartsWith(v, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }

        // ------------------------------------------------------------------ detection

        /// <summary>
        /// Reads a column's likely meaning from its name, storage type and observed range.
        /// </summary>
        /// <param name="columnName">The column's name, which carries most of the signal.</param>
        /// <param name="storage">The storage type established by <see cref="ColumnTypeInference"/>.</param>
        /// <param name="observedMin">Observed minimum, when known. Used only to corroborate.</param>
        /// <param name="observedMax">Observed maximum, when known.</param>
        /// <param name="distinctCount">Distinct value count, when known.</param>
        /// <remarks>
        /// The order of checks matters and is not arbitrary. Coordinates and identifiers are tested
        /// before general measures, because a column called <c>latitude</c> or <c>customer_id</c>
        /// is numeric and would otherwise be read as something to sum.
        /// </remarks>
        public static SemanticDetection Detect(
            string columnName,
            ColumnType storage,
            double? observedMin = null,
            double? observedMax = null,
            int? distinctCount = null)
        {
            string name = Normalise(columnName);
            bool preAggregated = NamesAnAverage(name);

            // Storage type is decisive where it is specific: a stored DateTime is temporal
            // whatever it is called, and a stored bool is a flag.
            if (storage == ColumnType.Boolean)
            {
                return new SemanticDetection(SemanticType.Flag, DetectionBasis.StorageType);
            }

            if (storage == ColumnType.DateTime)
            {
                SemanticType granule = TemporalGranuleFromName(name);
                return granule != SemanticType.Unknown
                    ? new SemanticDetection(granule, DetectionBasis.ColumnName)
                    : new SemanticDetection(SemanticType.DateTime, DetectionBasis.StorageType);
            }

            if (storage == ColumnType.Numeric)
            {
                SemanticType numeric = NumericFromName(name, observedMin, observedMax);
                if (numeric != SemanticType.Unknown)
                {
                    return new SemanticDetection(numeric, DetectionBasis.ColumnName, preAggregated);
                }

                // Corroboration, not naming: a numeric column whose every value sits inside the
                // latitude band is suggestive but nowhere near conclusive, so it is not used to
                // claim a coordinate. Bounds are only consulted to *reject* a claim the name made.
                return new SemanticDetection(
                    SemanticType.Number, DetectionBasis.Fallback, preAggregated);
            }

            // Text.
            SemanticType textual = TextualFromName(name);
            if (textual != SemanticType.Unknown)
            {
                return new SemanticDetection(textual, DetectionBasis.ColumnName);
            }

            // A small closed set of strings is a category; a large one is closer to free text or an
            // identifier, and offering it as a grouping produces one band per row.
            if (distinctCount.HasValue)
            {
                return distinctCount.Value <= k_CategoryCardinalityCeiling
                    ? new SemanticDetection(SemanticType.Category, DetectionBasis.Cardinality)
                    : new SemanticDetection(SemanticType.Text, DetectionBasis.Cardinality);
            }

            return new SemanticDetection(SemanticType.Category, DetectionBasis.Fallback);
        }

        /// <summary>
        /// Distinct values at or below which a text column reads as a category rather than as free
        /// text.
        /// </summary>
        /// <remarks>
        /// Chosen to match the point at which a band scale stops being legible rather than any
        /// property of the data. Above it, a grouping produces more headers than anyone can read.
        /// </remarks>
        public const int k_CategoryCardinalityCeiling = 200;

        /// <summary>
        /// Whether the column's name says it already holds an average of something.
        /// </summary>
        /// <remarks>
        /// <c>median_house_value</c>, <c>avg_response_time</c>, <c>mean_score</c> — every one of
        /// these is a measure whose rows are already summaries, and adding them across rows produces
        /// a figure that means nothing. The name rules cannot express this on their own because the
        /// correction belongs to the column, not the type: <c>house_value</c> really is additive
        /// money, and only the <c>median_</c> makes this instance of it not.
        /// <para>
        /// <c>total_</c> and <c>sum_</c> are deliberately excluded. Those are already sums, and
        /// summing a sum is a subtotal — still meaningful, unlike an average of averages.
        /// </para>
        /// </remarks>
        static bool NamesAnAverage(string name)
            => Has(name, "median", "average", "avg", "mean")
               // "meantime" and "meaning" are not averages.
               && !Has(name, "meantime", "meaning");

        static SemanticType TemporalGranuleFromName(string name)
        {
            if (Has(name, "yearmonth")) return SemanticType.YearMonth;
            if (Has(name, "quarter")) return SemanticType.Quarter;
            if (Has(name, "weekday", "dayofweek")) return SemanticType.DayOfWeek;
            if (Has(name, "week")) return SemanticType.Week;
            if (Has(name, "month")) return SemanticType.Month;
            if (Has(name, "hour")) return SemanticType.Hour;
            if (Has(name, "time")) return SemanticType.TimeOfDay;
            if (Has(name, "date")) return SemanticType.Date;
            return SemanticType.Unknown;
        }

        static SemanticType NumericFromName(string name, double? min, double? max)
        {
            // Coordinates first: they are numeric, continuous, and must never be aggregated.
            // Whole-word matching keeps "longitude" from being claimed by a "long_" prefix rule and
            // keeps a column called "population" away from "lat".
            if (IsWord(name, "latitude", "lat")) return WithinOrUnknown(min, max, -90, 90, SemanticType.Latitude);
            if (IsWord(name, "longitude", "lon", "lng", "long")) return WithinOrUnknown(min, max, -180, 180, SemanticType.Longitude);

            // Identifiers next, for the same reason.
            if (IsWord(name, "id", "guid", "uuid", "key", "code", "sku", "isbn")
                || EndsWith(name, "id")) return SemanticType.Identifier;
            if (IsWord(name, "zip", "zipcode", "postcode", "postalcode")) return SemanticType.PostalCode;
            if (IsWord(name, "rank", "position", "place")) return SemanticType.Rank;

            // Temporal parts stored as numbers.
            if (IsWord(name, "year", "fiscalyear", "fy")) return SemanticType.Year;
            if (IsWord(name, "quarter")) return SemanticType.Quarter;
            if (IsWord(name, "month")) return SemanticType.Month;
            if (IsWord(name, "week")) return SemanticType.Week;
            if (IsWord(name, "hour")) return SemanticType.Hour;
            if (IsWord(name, "day")) return SemanticType.DayOfMonth;

            // Signed and bounded measures before the general money and count rules, since
            // "profit_change_pct" should read as a change rather than as a profit.
            if (Has(name, "correlation", "corrcoef")) return SemanticType.Correlation;
            if (Has(name, "sentiment")) return SemanticType.Sentiment;
            if (Has(name, "pctchange", "percentchange", "changepct", "growthrate", "yoy", "mom", "qoq"))
                return SemanticType.PercentageChange;
            if (Has(name, "percent", "pct", "share", "proportion") || EndsWith(name, "rate"))
                return SemanticType.Percentage;
            if (Has(name, "delta", "variance", "difference", "diff", "change"))
                return SemanticType.Delta;

            // Money.
            if (Has(name, "unitprice", "priceperunit")) return SemanticType.Price;
            if (Has(name, "price")) return SemanticType.Price;
            if (Has(name, "revenue", "sales", "turnover", "income", "gross"))
                return SemanticType.Revenue;
            if (Has(name, "profit", "margin", "netincome", "earnings")) return SemanticType.Profit;
            if (Has(name, "cost", "expense", "spend", "budget")) return SemanticType.Cost;
            if (Has(name, "amount", "total", "value", "salary", "wage", "fee", "tax", "balance"))
                return SemanticType.Amount;

            // Physical.
            if (Has(name, "temperature", "temp")) return SemanticType.Temperature;
            if (Has(name, "distance", "length", "height", "width", "depth", "radius", "altitude", "elevation"))
                return SemanticType.Distance;
            if (Has(name, "weight", "mass")) return SemanticType.Weight;
            if (Has(name, "speed", "velocity", "mph", "kph")) return SemanticType.Speed;
            if (Has(name, "area", "acres", "hectares", "sqft", "sqm")) return SemanticType.Area;
            if (Has(name, "duration", "elapsed", "latency", "runtime", "age"))
                return Has(name, "age") ? SemanticType.Age : SemanticType.Duration;

            // Generic tallies and scores.
            if (Has(name, "count", "qty", "quantity", "units", "volume", "population", "frequency", "num", "number"))
                return Has(name, "quantity", "qty", "units") ? SemanticType.Quantity : SemanticType.Count;
            if (Has(name, "score", "rating", "grade", "index")) return SemanticType.Score;
            if (Has(name, "ratio")) return SemanticType.Ratio;

            return SemanticType.Unknown;
        }

        static SemanticType TextualFromName(string name)
        {
            if (Has(name, "country", "nation")) return SemanticType.Country;
            if (Has(name, "state", "province", "prefecture")) return SemanticType.State;
            if (Has(name, "city", "town", "municipality")) return SemanticType.City;
            if (Has(name, "region", "territory", "zone", "continent")) return SemanticType.Region;
            if (Has(name, "address", "street")) return SemanticType.Address;
            if (Has(name, "zip", "postcode", "postalcode")) return SemanticType.PostalCode;
            if (Has(name, "email", "mail")) return SemanticType.Email;
            if (Has(name, "url", "link", "website", "uri")) return SemanticType.Url;
            if (Has(name, "status", "state", "stage", "phase")) return SemanticType.Status;
            if (Has(name, "direction", "bearing", "heading", "trend")) return SemanticType.Direction;
            if (Has(name, "month")) return SemanticType.Month;
            if (Has(name, "weekday", "dayofweek")) return SemanticType.DayOfWeek;
            if (Has(name, "quarter")) return SemanticType.Quarter;
            if (Has(name, "category", "type", "kind", "group", "class", "segment", "department"))
                return SemanticType.Category;
            if (Has(name, "name", "title", "label")) return SemanticType.Name;
            if (Has(name, "description", "comment", "notes", "summary", "text", "message"))
                return SemanticType.Text;
            if (Has(name, "range", "bucket", "bin", "band", "tier")) return SemanticType.Range;
            return SemanticType.Unknown;
        }

        /// <summary>
        /// Accepts a name-based claim only if the observed values are consistent with it.
        /// </summary>
        /// <remarks>
        /// A column called "lat" holding 0..5000 is not a latitude however it is named — most
        /// likely it is a lateness, a lattice index, or an abbreviation of something else. Rejecting
        /// on evidence is the one place observed bounds are allowed to overrule the name.
        /// </remarks>
        static SemanticType WithinOrUnknown(
            double? min, double? max, double low, double high, SemanticType claimed)
        {
            if (min.HasValue && min.Value < low) return SemanticType.Unknown;
            if (max.HasValue && max.Value > high) return SemanticType.Unknown;
            return claimed;
        }

        // ------------------------------------------------------------------ name matching

        /// <summary>
        /// Reduces a column name to comparable letters and digits, so that <c>UnitPrice</c>,
        /// <c>unit_price</c> and <c>Unit Price</c> all match the same rules.
        /// </summary>
        static string Normalise(string columnName)
        {
            if (string.IsNullOrWhiteSpace(columnName))
            {
                return string.Empty;
            }

            var sb = new System.Text.StringBuilder(columnName.Length);
            foreach (char c in columnName)
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
            }

            return sb.ToString();
        }

        /// <summary>Whether the normalised name contains any of the given fragments.</summary>
        static bool Has(string name, params string[] fragments)
        {
            foreach (string f in fragments)
            {
                if (name.Contains(f, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether the normalised name <em>is</em> one of the given words.
        /// </summary>
        /// <remarks>
        /// Short words need this rather than <see cref="Has"/>: "id" appears inside "video",
        /// "width" and "identifier", and a substring rule would classify all of them as keys.
        /// </remarks>
        static bool IsWord(string name, params string[] words)
        {
            foreach (string w in words)
            {
                if (name == w)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Whether the normalised name ends with the given suffix.</summary>
        static bool EndsWith(string name, string suffix)
            => name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal);
    }

    /// <summary>What the detector concluded, and what it concluded it from.</summary>
    /// <remarks>
    /// The basis travels with the answer so a UI can distinguish a confident reading from a shrug,
    /// and so a wrong guess is visibly a guess rather than an assertion.
    /// </remarks>
    public readonly struct SemanticDetection
    {
        /// <summary>The type detected.</summary>
        public SemanticType Type { get; }

        /// <summary>The evidence it rests on.</summary>
        public DetectionBasis Basis { get; }

        /// <summary>
        /// Whether the column already holds an average, so its rows are summaries rather than
        /// observations.
        /// </summary>
        public bool IsPreAggregated { get; }

        /// <summary>The facts about <see cref="Type"/>, before any per-column correction.</summary>
        public SemanticTypeInfo Info => SemanticTypeRegistry.Describe(Type);

        /// <summary>
        /// How this particular column may be aggregated, which is not always what its type says.
        /// </summary>
        /// <remarks>
        /// The registry describes a <em>type</em>; this describes a <em>column</em>. A column named
        /// <c>median_house_value</c> is money — additive by type — but its rows are already medians,
        /// so adding them is meaningless and the role is corrected to intensive here rather than by
        /// inventing a separate semantic type for every pre-aggregated variant of every measure.
        /// </remarks>
        public AggregationRole EffectiveRole
            => IsPreAggregated && (Info.Role == AggregationRole.Additive
                                   || Info.Role == AggregationRole.SignedAdditive)
                ? AggregationRole.Intensive
                : Info.Role;

        /// <summary>The aggregate to offer, honouring the per-column correction.</summary>
        public Query.AggregateFunc DefaultAggregate
            => EffectiveRole == AggregationRole.Intensive
                ? Query.AggregateFunc.Average
                : Info.DefaultAggregate;

        /// <summary>Whether summing this column is meaningful.</summary>
        public bool IsSummable
            => EffectiveRole == AggregationRole.Additive
            || EffectiveRole == AggregationRole.SignedAdditive;

        /// <summary>Whether this rests on real evidence rather than a default.</summary>
        public bool IsConfident => Basis != DetectionBasis.Fallback;

        public SemanticDetection(
            SemanticType type, DetectionBasis basis, bool isPreAggregated = false)
        {
            Type = type;
            Basis = basis;
            IsPreAggregated = isPreAggregated;
        }
    }

    /// <summary>The evidence a <see cref="SemanticDetection"/> was drawn from.</summary>
    public enum DetectionBasis
    {
        /// <summary>Nothing specific matched; a general default was used.</summary>
        Fallback = 0,

        /// <summary>The stored type was specific enough to decide.</summary>
        StorageType = 1,

        /// <summary>The column's name matched a known pattern.</summary>
        ColumnName = 2,

        /// <summary>Decided from how many distinct values the column holds.</summary>
        Cardinality = 3,

        /// <summary>Set explicitly by a user, and never to be overridden by detection.</summary>
        UserAssigned = 4
    }
}
