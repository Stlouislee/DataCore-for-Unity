using System;
using System.Collections.Generic;

namespace AroAro.DataCore.Query
{
    /// <summary>
    /// The ceilings that keep a query from consuming more memory than the device has.
    /// </summary>
    /// <remarks>
    /// <para>
    /// DataCore had no limits of any kind: nothing capped an import, nothing refused to materialise
    /// a result, and nothing estimated a cost before paying it. On a desktop that is merely
    /// wasteful. On a headset sharing a few gigabytes with the renderer it is a crash, and the
    /// trigger can be something as innocent as sorting a column — which drops a query to the
    /// full-scan path and pulls the whole table into memory as boxed rows.
    /// </para>
    /// <para>
    /// A cap that silently truncates is its own kind of lie, so every result that was cut says so:
    /// see <see cref="ColumnStatistics.IsExact"/>. "Showing the first 100,000 of 4.2 million" is a
    /// usable answer; a number that is quietly wrong is not.
    /// </para>
    /// </remarks>
    public static class DataCoreLimits
    {
        /// <summary>
        /// Rows accepted from a single import. Beyond this the import truncates and reports it.
        /// </summary>
        public const int MaxImportRows = 2_000_000;

        /// <summary>
        /// Rows handed to a consumer for display or drawing.
        /// </summary>
        /// <remarks>
        /// Sized for what a mobile GPU can draw as individual marks rather than for what the store
        /// can hold. Aggregate or sample beyond it — the honest options — rather than trying to put
        /// a million marks in front of someone's eyes.
        /// </remarks>
        public const int MaxDisplayRows = 100_000;

        /// <summary>
        /// Rows returned by an exploratory peek at data, as opposed to a chart's query.
        /// </summary>
        /// <remarks>
        /// Small because a peek's results usually end up in a language-model prompt, where every
        /// row is input tokens on the next turn.
        /// </remarks>
        public const int MaxProbeRows = 500;

        /// <summary>
        /// Distinct values listed for a column before the list is cut short.
        /// </summary>
        /// <remarks>
        /// This is the number a filter picker can present as checkboxes and a band scale can label.
        /// Past it, a list is not a usable control and the right answer is a search box.
        /// </remarks>
        public const int MaxLevels = 200;

        /// <summary>
        /// Rows scanned when computing statistics before switching to a spread sample.
        /// </summary>
        /// <remarks>
        /// Statistics exist to make a UI decision — which filter control to show, what an axis
        /// should span — and a decision does not need an exact distinct count over ten million rows.
        /// Results computed from a sample are flagged, so nothing presents an estimate as a fact.
        /// </remarks>
        public const int MaxStatisticsScanRows = 200_000;

        /// <summary>Clamps a requested row count into a sane range.</summary>
        public static int ClampDisplayRows(int requested)
            => requested <= 0 ? MaxDisplayRows : Math.Min(requested, MaxDisplayRows);
    }

    /// <summary>One distinct value of a column and how often it occurs.</summary>
    public readonly struct ColumnLevel
    {
        /// <summary>The value, rendered as text for display and comparison.</summary>
        public string Value { get; }

        /// <summary>How many rows carry it.</summary>
        public int Count { get; }

        public ColumnLevel(string value, int count)
        {
            Value = value;
            Count = count;
        }

        public override string ToString() => $"{Value} ({Count})";
    }

    /// <summary>
    /// What is known about one column's contents.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Gathered in a single pass so that opening a filter panel costs one scan rather than one per
    /// question. The previous arrangement asked separately for a minimum, a maximum, a distinct set
    /// and a null count, which meant four full column scans every time a user tapped a field — on a
    /// headset, four visible stalls.
    /// </para>
    /// <para>
    /// This is also what lets a filter control choose itself. A column with eleven distinct values
    /// wants a checklist; one with forty thousand wants a search box; a numeric one wants two
    /// bounds. Guessing without the cardinality is how a user gets handed a list of forty thousand
    /// checkboxes.
    /// </para>
    /// </remarks>
    public sealed class ColumnStatistics
    {
        /// <summary>The column described.</summary>
        public string Column { get; }

        /// <summary>How the column is stored.</summary>
        public ColumnType Type { get; }

        /// <summary>Rows examined.</summary>
        public int RowCount { get; }

        /// <summary>Rows whose value is missing.</summary>
        public int MissingCount { get; }

        /// <summary>Rows with a value.</summary>
        public int PresentCount => RowCount - MissingCount;

        /// <summary>
        /// Distinct present values, or -1 when not counted because the column exceeded
        /// <see cref="DataCoreLimits.MaxLevels"/> and counting further served no purpose.
        /// </summary>
        public int DistinctCount { get; }

        /// <summary>
        /// The distinct values and their frequencies, most frequent first, empty when the column
        /// has too many to be worth listing.
        /// </summary>
        public IReadOnlyList<ColumnLevel> Levels { get; }

        /// <summary>
        /// Whether <see cref="DistinctCount"/> and <see cref="Levels"/> are complete rather than
        /// cut off at the ceiling.
        /// </summary>
        public bool LevelsComplete { get; }

        /// <summary>Smallest numeric value, or <c>null</c> for a non-numeric column.</summary>
        public double? Min { get; }

        /// <summary>Largest numeric value, or <c>null</c>.</summary>
        public double? Max { get; }

        /// <summary>Arithmetic mean of present numeric values, or <c>null</c>.</summary>
        public double? Mean { get; }

        /// <summary>
        /// Whether every row was examined. False when a spread sample was used, in which case the
        /// counts are estimates and must be presented as such.
        /// </summary>
        public bool IsExact { get; }

        /// <summary>What the column appears to mean, and how confidently.</summary>
        public SemanticDetection Semantics { get; }

        public ColumnStatistics(
            string column, ColumnType type, int rowCount, int missingCount,
            int distinctCount, IReadOnlyList<ColumnLevel> levels, bool levelsComplete,
            double? min, double? max, double? mean, bool isExact,
            SemanticDetection semantics)
        {
            Column = column;
            Type = type;
            RowCount = rowCount;
            MissingCount = missingCount;
            DistinctCount = distinctCount;
            Levels = levels ?? Array.Empty<ColumnLevel>();
            LevelsComplete = levelsComplete;
            Min = min;
            Max = max;
            Mean = mean;
            IsExact = isExact;
            Semantics = semantics;
        }

        /// <summary>
        /// The filter control this column's shape calls for.
        /// </summary>
        /// <remarks>
        /// Lives here rather than in a UI because it is a conclusion about the data, and every
        /// front end would otherwise re-derive it — differently.
        /// </remarks>
        public ColumnFilterStyle SuggestedFilterStyle
        {
            get
            {
                if (Type == ColumnType.Boolean)
                {
                    return ColumnFilterStyle.Toggle;
                }

                // A continuous measure wants bounds. A numeric column that identifies or orders —
                // a year, a rank, an id — wants its values listed, because picking "2019" from a
                // list beats typing a range around it.
                if (Type == ColumnType.Numeric || Type == ColumnType.DateTime)
                {
                    bool discrete = !Semantics.Info.IsContinuous;
                    if (!discrete)
                    {
                        return ColumnFilterStyle.Range;
                    }
                }

                if (LevelsComplete && DistinctCount >= 0 && DistinctCount <= DataCoreLimits.MaxLevels)
                {
                    return ColumnFilterStyle.Checklist;
                }

                return ColumnFilterStyle.Search;
            }
        }

        /// <summary>
        /// The domain an axis should span: the meaning's own bounds where it has them, otherwise
        /// what the data shows.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A percentage column holding 12..14 still spans 0..100. Fitting the axis to the observed
        /// range instead would turn a two-point difference into a full-height chart, which is a
        /// misleading picture drawn from correct numbers.
        /// </para>
        /// <para>
        /// But that argument only holds for <em>measures</em>. An intrinsic domain serves two
        /// unrelated purposes and they must not be confused: for a percentage or a correlation it is
        /// the range worth showing, while for a latitude it is merely the range that is
        /// <em>valid</em>. Spanning an axis -90..90 for a city's worth of coordinates squeezes every
        /// point into a sliver — the whole globe to show three streets. So a measure gets its
        /// meaningful range and a coordinate or ordered dimension gets the data's own extent.
        /// </para>
        /// </remarks>
        public (double Min, double Max)? SuggestedAxisDomain
        {
            get
            {
                var intrinsic = Semantics.Info.IntrinsicDomain;
                if (intrinsic.HasValue && Semantics.Info.IsMeasure)
                {
                    return intrinsic;
                }

                if (!Min.HasValue || !Max.HasValue)
                {
                    return null;
                }

                // A zero baseline is honest for something being added up, since bar length then
                // encodes magnitude. For an intensive quantity — a temperature, a score — forcing
                // zero in wastes the axis and flattens the variation that was the point.
                double lo = Semantics.IsSummable && Min.Value > 0 ? 0 : Min.Value;
                return (lo, Max.Value);
            }
        }

        public override string ToString()
            => $"{Column} [{Type}] rows={RowCount} missing={MissingCount} "
             + $"distinct={DistinctCount}{(LevelsComplete ? "" : "+")} "
             + $"semantic={Semantics.Type}{(IsExact ? "" : " (sampled)")}";
    }

    /// <summary>The kind of control a column's shape calls for when filtering it.</summary>
    public enum ColumnFilterStyle
    {
        /// <summary>Two bounds.</summary>
        Range = 0,

        /// <summary>A list of every value, each selectable.</summary>
        Checklist = 1,

        /// <summary>A search box, because the values are too many to list.</summary>
        Search = 2,

        /// <summary>True, false, or either.</summary>
        Toggle = 3
    }

    /// <summary>
    /// Implemented by a dataset whose storage engine can compute statistics itself.
    /// </summary>
    /// <remarks>
    /// Mirrors the arrangement already used for aggregate pushdown: a backend that can answer in
    /// the engine does, and one that cannot declines and lets the caller fall back. A backend must
    /// return <c>null</c> rather than a partial answer, because a caller cannot tell a real zero
    /// from an unimplemented one.
    /// </remarks>
    public interface IColumnStatisticsSource
    {
        /// <summary>
        /// Computes statistics in the engine, or returns <c>null</c> to decline.
        /// </summary>
        ColumnStatistics TryDescribeColumn(string column, int maxLevels);
    }
}
