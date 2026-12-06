using System;
using System.Collections.Generic;

namespace AroAro.DataCore
{
    /// <summary>
    /// What a column <em>means</em>, as opposed to how it is stored.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ColumnType"/> answers "can this hold a number?". This answers "is that number
    /// something you may add up?" — and those are different questions with different consequences.
    /// A price, a latitude, a rank and a year are all stored identically and behave nothing alike:
    /// summing any of them produces a figure that is arithmetically valid and analytically
    /// meaningless, which is the most dangerous kind of wrong answer a tool can hand someone.
    /// </para>
    /// <para>
    /// Storage type alone cannot prevent that, so the knowledge has to live somewhere. Keeping it
    /// here — as data, in a lookup table — means every consumer gets it for free, and none of them
    /// has to re-derive it from column names with its own private heuristics.
    /// </para>
    /// <para>
    /// Note what is deliberately absent: nothing here names a chart type, a scale, or an encoding
    /// channel. Those belong to whatever renders the data. This type states facts about the values
    /// — summable, bounded, cyclic, ordered — and leaves the visual conclusions to the renderer, so
    /// that a project using DataCore without UVis still benefits and neither package has to know
    /// the other exists.
    /// </para>
    /// </remarks>
    public enum SemanticType
    {
        /// <summary>Nothing more specific could be established.</summary>
        Unknown = 0,

        // ---------------------------------------------------------------- temporal instants

        /// <summary>A point in time with a date and a time.</summary>
        DateTime = 100,

        /// <summary>A calendar day.</summary>
        Date = 101,

        /// <summary>A time of day, with no date.</summary>
        TimeOfDay = 102,

        // ----------------------------------------------- temporal parts (ordered, most cyclic)

        /// <summary>A calendar year. Ordered, unbounded, and never summed.</summary>
        Year = 110,

        /// <summary>A quarter within a year. Cycles 1..4.</summary>
        Quarter = 111,

        /// <summary>A month within a year. Cycles 1..12.</summary>
        Month = 112,

        /// <summary>A week within a year. Cycles 1..53.</summary>
        Week = 113,

        /// <summary>A day within a month. Cycles 1..31.</summary>
        DayOfMonth = 114,

        /// <summary>A day within a week. Cycles, and has a natural non-alphabetical order.</summary>
        DayOfWeek = 115,

        /// <summary>An hour within a day. Cycles 0..23.</summary>
        Hour = 116,

        /// <summary>A year-and-month pairing such as 2024-03. Ordered, not cyclic.</summary>
        YearMonth = 117,

        /// <summary>An elapsed span rather than an instant. Summable.</summary>
        Duration = 120,

        // ---------------------------------------------------------------- monetary measures

        /// <summary>Money in the general case. Summable.</summary>
        Amount = 200,

        /// <summary>A unit price. Summing prices across rows is meaningless; averaging is not.</summary>
        Price = 201,

        /// <summary>A cost. Summable.</summary>
        Cost = 202,

        /// <summary>Money taken. Summable.</summary>
        Revenue = 203,

        /// <summary>Money kept. Summable, and meaningfully negative.</summary>
        Profit = 204,

        // ---------------------------------------------------------------- physical measures

        /// <summary>A count of things, in physical units. Summable.</summary>
        Quantity = 210,

        /// <summary>A temperature. Not summable, and diverges around a meaningful centre.</summary>
        Temperature = 211,

        /// <summary>A distance or length. Summable.</summary>
        Distance = 212,

        /// <summary>A mass. Summable.</summary>
        Weight = 213,

        /// <summary>A rate of travel. Not summable.</summary>
        Speed = 214,

        /// <summary>An area. Summable.</summary>
        Area = 215,

        // ---------------------------------------------------------------- proportions

        /// <summary>A proportion expressed per hundred. Bounded, and not summable.</summary>
        Percentage = 220,

        /// <summary>A dimensionless quotient. Not summable.</summary>
        Ratio = 221,

        /// <summary>A per-unit-of-something figure. Not summable.</summary>
        Rate = 222,

        // ---------------------------------------------------------------- signed measures

        /// <summary>A change expressed as a percentage. Diverges around zero.</summary>
        PercentageChange = 230,

        /// <summary>A signed difference. Summable, diverges around zero.</summary>
        Delta = 231,

        /// <summary>A polarity score. Bounded and diverging.</summary>
        Sentiment = 232,

        /// <summary>A correlation coefficient. Bounded to -1..1 and diverging.</summary>
        Correlation = 233,

        // ---------------------------------------------------------------- generic measures

        /// <summary>A tally. Summable.</summary>
        Count = 240,

        /// <summary>A number with no further meaning established. Summable by default.</summary>
        Number = 241,

        // ---------------------------------------------------- numeric but not measures

        /// <summary>A position in an ordering. Ordered, never summed.</summary>
        Rank = 250,

        /// <summary>A graded score. Averaged, not summed.</summary>
        Score = 251,

        /// <summary>An age. Averaged, not summed.</summary>
        Age = 252,

        /// <summary>A year-like or numeric key that identifies rather than measures.</summary>
        Identifier = 260,

        // ---------------------------------------------------------------- geography

        /// <summary>A latitude in degrees. Bounded -90..90. A coordinate, not a measure.</summary>
        Latitude = 270,

        /// <summary>A longitude in degrees. Bounded -180..180. A coordinate, not a measure.</summary>
        Longitude = 271,

        /// <summary>A country.</summary>
        Country = 280,

        /// <summary>A first-level subdivision: state, province, prefecture.</summary>
        State = 281,

        /// <summary>A city or town.</summary>
        City = 282,

        /// <summary>A named region that is not a country or a state.</summary>
        Region = 283,

        /// <summary>A street address.</summary>
        Address = 284,

        /// <summary>A postal or ZIP code. Text-like even when it looks numeric.</summary>
        PostalCode = 285,

        // ---------------------------------------------------------------- categorical

        /// <summary>An unordered category.</summary>
        Category = 290,

        /// <summary>A proper name of a person or thing.</summary>
        Name = 291,

        /// <summary>A state drawn from a small closed set.</summary>
        Status = 292,

        /// <summary>A two-valued flag.</summary>
        Flag = 293,

        /// <summary>A compass or trend direction. Cyclic when compass-valued.</summary>
        Direction = 294,

        /// <summary>An email address.</summary>
        Email = 295,

        /// <summary>A URL.</summary>
        Url = 296,

        /// <summary>A pre-binned interval such as "20-29".</summary>
        Range = 297,

        /// <summary>Free-form prose rather than a category.</summary>
        Text = 298
    }

    /// <summary>
    /// Whether, and how, a column may be aggregated.
    /// </summary>
    /// <remarks>
    /// The single most valuable fact in this file. It is what lets a tool refuse to offer SUM on a
    /// unit price or a latitude — an offer that produces a number looking exactly as authoritative
    /// as a correct one.
    /// </remarks>
    public enum AggregationRole
    {
        /// <summary>Nothing established; treat conservatively.</summary>
        Unknown = 0,

        /// <summary>Adding across rows is meaningful. Revenue, quantity, duration.</summary>
        Additive = 1,

        /// <summary>
        /// Adding across rows is meaningless; a centre-measure is what was wanted. Price per unit,
        /// temperature, percentage, ratio, score.
        /// </summary>
        /// <remarks>
        /// "Intensive" is the physical-sciences term for a quantity that does not scale with the
        /// size of the sample, as against an extensive one that does. It is the right distinction
        /// here and there is no better short word for it.
        /// </remarks>
        Intensive = 2,

        /// <summary>
        /// Adding is meaningful and the sign carries meaning, so a zero baseline and a diverging
        /// colour treatment are appropriate. Profit, variance against target.
        /// </summary>
        SignedAdditive = 3,

        /// <summary>
        /// Carves the data into groups rather than being aggregated within them. Category, month,
        /// country.
        /// </summary>
        Dimension = 4,

        /// <summary>
        /// Names a row. Not a measure and usually not a useful grouping either — counting distinct
        /// values is about the only sensible aggregate.
        /// </summary>
        Identifier = 5
    }

    /// <summary>
    /// The shape of the value space, which is what a scale needs to know.
    /// </summary>
    public enum DomainShape
    {
        /// <summary>Nothing established.</summary>
        Unknown = 0,

        /// <summary>Unbounded above and below. Revenue, distance.</summary>
        Open = 1,

        /// <summary>
        /// Confined to known limits, so an axis should show the whole range rather than only the
        /// observed one — a percentage spanning 12%..14% in the data is still a percentage, and
        /// zooming to the observed extent exaggerates the variation.
        /// </summary>
        Bounded = 2,

        /// <summary>A closed enumeration. Flags, statuses.</summary>
        Fixed = 3,

        /// <summary>
        /// Wraps around, so the last value is adjacent to the first. December neighbours January;
        /// 23:00 neighbours 00:00; north-west neighbours north.
        /// </summary>
        Cyclic = 4
    }

    /// <summary>
    /// The facts the registry holds about one <see cref="SemanticType"/>.
    /// </summary>
    public readonly struct SemanticTypeInfo
    {
        /// <summary>The type described.</summary>
        public SemanticType Type { get; }

        /// <summary>Whether and how it may be aggregated.</summary>
        public AggregationRole Role { get; }

        /// <summary>The shape of its value space.</summary>
        public DomainShape Shape { get; }

        /// <summary>
        /// Whether values have a meaningful order. True for measures and for ordered dimensions
        /// like month; false for unordered categories like country.
        /// </summary>
        public bool IsOrdered { get; }

        /// <summary>
        /// Whether the values fall on a continuum rather than into discrete steps. Decides between
        /// an axis and a set of headers.
        /// </summary>
        public bool IsContinuous { get; }

        /// <summary>
        /// Bounds inherent to the meaning rather than observed in the data, or <c>null</c> when
        /// there are none. A latitude is -90..90 whatever the file happens to contain.
        /// </summary>
        public (double Min, double Max)? IntrinsicDomain { get; }

        /// <summary>
        /// The value a diverging treatment should centre on, or <c>null</c> when the type does not
        /// diverge. Zero for a profit or a change; absent for a revenue.
        /// </summary>
        public double? DivergingCentre { get; }

        /// <summary>A unit suffix for display, or <c>null</c>.</summary>
        public string Unit { get; }

        public SemanticTypeInfo(
            SemanticType type,
            AggregationRole role,
            DomainShape shape,
            bool isOrdered,
            bool isContinuous,
            (double Min, double Max)? intrinsicDomain = null,
            double? divergingCentre = null,
            string unit = null)
        {
            Type = type;
            Role = role;
            Shape = shape;
            IsOrdered = isOrdered;
            IsContinuous = isContinuous;
            IntrinsicDomain = intrinsicDomain;
            DivergingCentre = divergingCentre;
            Unit = unit;
        }

        /// <summary>Whether summing is meaningful.</summary>
        public bool IsSummable
            => Role == AggregationRole.Additive || Role == AggregationRole.SignedAdditive;

        /// <summary>
        /// Whether this behaves as a measure — something aggregated — rather than as a grouping.
        /// </summary>
        public bool IsMeasure
            => Role == AggregationRole.Additive
            || Role == AggregationRole.SignedAdditive
            || Role == AggregationRole.Intensive;

        /// <summary>
        /// The aggregate to offer by default. Summable types sum; intensive types average;
        /// everything else counts, because counting is the one aggregate that is always valid.
        /// </summary>
        public Query.AggregateFunc DefaultAggregate => Role switch
        {
            AggregationRole.Additive => Query.AggregateFunc.Sum,
            AggregationRole.SignedAdditive => Query.AggregateFunc.Sum,
            AggregationRole.Intensive => Query.AggregateFunc.Average,
            AggregationRole.Identifier => Query.AggregateFunc.CountDistinct,
            _ => Query.AggregateFunc.Count
        };
    }
}
