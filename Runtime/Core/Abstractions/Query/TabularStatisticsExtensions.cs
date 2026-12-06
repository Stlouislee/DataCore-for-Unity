#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;

namespace AroAro.DataCore.Query
{
    /// <summary>
    /// Computes <see cref="ColumnStatistics"/> for any dataset, using the engine when it can.
    /// </summary>
    public static class TabularStatisticsExtensions
    {
        /// <summary>
        /// Describes a column: how much is missing, how many distinct values it holds, its range,
        /// and what it appears to mean.
        /// </summary>
        /// <param name="dataset">The dataset to read.</param>
        /// <param name="column">The column to describe.</param>
        /// <param name="maxLevels">
        /// Distinct values to list before giving up on listing them. Defaults to
        /// <see cref="DataCoreLimits.MaxLevels"/>.
        /// </param>
        /// <remarks>
        /// One pass over the column, not one per question. Offered as an extension rather than an
        /// interface member so that every existing <see cref="ITabularDataset"/> implementation —
        /// including ones outside this package — gains it without being edited, while a backend that
        /// can do better still gets first refusal through <see cref="IColumnStatisticsSource"/>.
        /// </remarks>
        public static ColumnStatistics DescribeColumn(
            this ITabularDataset dataset, string column, int maxLevels = DataCoreLimits.MaxLevels)
        {
            if (dataset == null) throw new ArgumentNullException(nameof(dataset));
            if (string.IsNullOrEmpty(column)) throw new ArgumentException("Column required", nameof(column));

            if (!dataset.HasColumn(column))
            {
                throw new ArgumentException($"No such column: '{column}'", nameof(column));
            }

            if (maxLevels <= 0)
            {
                maxLevels = DataCoreLimits.MaxLevels;
            }

            // Let the engine answer if it can — it may have an index, and it certainly has the data
            // closer to hand than this loop does.
            if (dataset is IColumnStatisticsSource pushdown)
            {
                ColumnStatistics pushed = pushdown.TryDescribeColumn(column, maxLevels);
                if (pushed != null)
                {
                    return pushed;
                }
            }

            ColumnType type = dataset.GetColumnType(column);
            ColumnStatistics stats = type == ColumnType.Numeric
                ? DescribeNumeric(dataset, column, maxLevels)
                : DescribeNonNumeric(dataset, column, type, maxLevels);

            return ApplySemanticOverride(dataset, column, stats);
        }

        /// <summary>
        /// Replaces a detected meaning with one a user assigned, where there is one.
        /// </summary>
        /// <remarks>
        /// Applied after the statistics rather than before, because the counts and the range are
        /// facts about the data that no override changes — only the interpretation of them does. The
        /// resulting basis is <see cref="DetectionBasis.UserAssigned"/>, which is how a UI knows to
        /// present it as settled rather than as a guess.
        /// </remarks>
        static ColumnStatistics ApplySemanticOverride(
            ITabularDataset dataset, string column, ColumnStatistics stats)
        {
            if (dataset is not ISemanticTypeStore store
                || !store.TryGetColumnSemantic(column, out SemanticType assigned)
                || assigned == SemanticType.Unknown
                || assigned == stats.Semantics.Type)
            {
                return stats;
            }

            return new ColumnStatistics(
                stats.Column, stats.Type, stats.RowCount, stats.MissingCount,
                stats.DistinctCount, stats.Levels, stats.LevelsComplete,
                stats.Min, stats.Max, stats.Mean, stats.IsExact,
                new SemanticDetection(assigned, DetectionBasis.UserAssigned));
        }

        /// <summary>
        /// Describes every column in one call.
        /// </summary>
        /// <remarks>
        /// What a field list, a data grid header row, or a prompt-context builder actually needs.
        /// </remarks>
        public static List<ColumnStatistics> DescribeColumns(
            this ITabularDataset dataset, int maxLevels = DataCoreLimits.MaxLevels)
        {
            if (dataset == null) throw new ArgumentNullException(nameof(dataset));

            var all = new List<ColumnStatistics>();
            foreach (string column in dataset.ColumnNames)
            {
                all.Add(dataset.DescribeColumn(column, maxLevels));
            }

            return all;
        }

        // ------------------------------------------------------------------ numeric

        static ColumnStatistics DescribeNumeric(
            ITabularDataset dataset, string column, int maxLevels)
        {
            // A double[] rather than boxed cells, which is the whole reason to special-case numbers.
            double[] values = dataset.GetNumericColumnRaw(column);
            int rowCount = values?.Length ?? 0;

            int missing = 0;
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            double sum = 0;
            int present = 0;

            // Distinct tracking abandons itself once the column is clearly high-cardinality: past
            // the ceiling the exact figure changes no decision, and the dictionary is pure cost.
            var counts = new Dictionary<double, int>();
            bool trackingLevels = true;

            var indices = SampleOrAll(rowCount, out bool isExact);
            foreach (int i in indices)
            {
                double v = values[i];
                if (MissingValue.IsMissing(v))
                {
                    missing++;
                    continue;
                }

                present++;
                if (v < min) min = v;
                if (v > max) max = v;
                sum += v;

                if (trackingLevels)
                {
                    counts.TryGetValue(v, out int c);
                    counts[v] = c + 1;
                    if (counts.Count > maxLevels)
                    {
                        trackingLevels = false;
                        counts.Clear();
                    }
                }
            }

            int examined = missing + present;
            IReadOnlyList<ColumnLevel> levels = trackingLevels
                ? TopLevels(counts, maxLevels)
                : (IReadOnlyList<ColumnLevel>)Array.Empty<ColumnLevel>();

            double? minOut = present > 0 ? min : (double?)null;
            double? maxOut = present > 0 ? max : (double?)null;
            double? meanOut = present > 0 ? sum / present : (double?)null;

            SemanticDetection semantics = SemanticTypeRegistry.Detect(
                column, ColumnType.Numeric, minOut, maxOut,
                trackingLevels ? counts.Count : (int?)null);

            return new ColumnStatistics(
                column, ColumnType.Numeric, examined, missing,
                trackingLevels ? levels.Count : -1, levels, trackingLevels,
                minOut, maxOut, meanOut, isExact, semantics);
        }

        // ------------------------------------------------------------------ everything else

        static ColumnStatistics DescribeNonNumeric(
            ITabularDataset dataset, string column, ColumnType type, int maxLevels)
        {
            IReadOnlyList<string> values = ReadAsText(dataset, column, type);
            int rowCount = values.Count;

            int missing = 0, present = 0;
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            bool trackingLevels = true;

            var indices = SampleOrAll(rowCount, out bool isExact);
            foreach (int i in indices)
            {
                string v = values[i];
                if (ColumnTypeInference.IsMissing(v))
                {
                    missing++;
                    continue;
                }

                present++;
                if (trackingLevels)
                {
                    counts.TryGetValue(v, out int c);
                    counts[v] = c + 1;
                    if (counts.Count > maxLevels)
                    {
                        trackingLevels = false;
                        counts.Clear();
                    }
                }
            }

            int examined = missing + present;
            IReadOnlyList<ColumnLevel> levels = trackingLevels
                ? TopLevels(counts, maxLevels)
                : (IReadOnlyList<ColumnLevel>)Array.Empty<ColumnLevel>();

            SemanticDetection semantics = SemanticTypeRegistry.Detect(
                column, type, null, null, trackingLevels ? counts.Count : (int?)null);

            return new ColumnStatistics(
                column, type, examined, missing,
                trackingLevels ? levels.Count : -1, levels, trackingLevels,
                null, null, null, isExact, semantics);
        }

        /// <summary>
        /// Reads a column as text, using the typed accessor where one exists.
        /// </summary>
        /// <remarks>
        /// Boolean and DateTime columns have no typed bulk getter on
        /// <see cref="ITabularDataset"/> — they could not previously be produced by any import, so
        /// nothing needed one — and so they are read row-wise here. Worth revisiting if they turn
        /// out to be hot; the cost is a boxed cell per row rather than an extra pass.
        /// </remarks>
        static IReadOnlyList<string> ReadAsText(
            ITabularDataset dataset, string column, ColumnType type)
        {
            if (type == ColumnType.String)
            {
                return dataset.GetStringColumn(column) ?? Array.Empty<string>();
            }

            int rowCount = dataset.RowCount;
            var text = new List<string>(rowCount);
            foreach (Dictionary<string, object> row in dataset.GetRows(0, rowCount))
            {
                row.TryGetValue(column, out object cell);
                text.Add(FormatCell(cell, type));
            }

            return text;
        }

        /// <summary>
        /// Renders a cell for grouping and display, invariantly so that the same value always
        /// produces the same key regardless of the device's locale.
        /// </summary>
        static string FormatCell(object cell, ColumnType type)
        {
            if (cell == null)
            {
                return null;
            }

            // A date must not group by its time-of-day, or every instant becomes its own level.
            if (type == ColumnType.DateTime && cell is DateTime dt)
            {
                return dt.TimeOfDay == TimeSpan.Zero
                    ? dt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                    : dt.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            }

            if (cell is bool b)
            {
                return b ? "true" : "false";
            }

            return Convert.ToString(cell, System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Every row index when the column is small enough, otherwise a spread sample.
        /// </summary>
        static IEnumerable<int> SampleOrAll(int rowCount, out bool isExact)
        {
            if (rowCount <= DataCoreLimits.MaxStatisticsScanRows)
            {
                isExact = true;
                return Enumerate(rowCount);
            }

            isExact = false;
            return ColumnTypeInference.SampleIndices(
                rowCount, DataCoreLimits.MaxStatisticsScanRows);
        }

        static IEnumerable<int> Enumerate(int count)
        {
            for (int i = 0; i < count; i++)
            {
                yield return i;
            }
        }

        /// <summary>Distinct values ordered by frequency, then by value for a stable result.</summary>
        static List<ColumnLevel> TopLevels<T>(Dictionary<T, int> counts, int maxLevels)
        {
            var levels = new List<ColumnLevel>(counts.Count);
            foreach (KeyValuePair<T, int> kv in counts)
            {
                levels.Add(new ColumnLevel(
                    Convert.ToString(kv.Key, System.Globalization.CultureInfo.InvariantCulture),
                    kv.Value));
            }

            // Ties broken by value so the order does not shift between runs — a picker whose items
            // move when nothing changed reads as a bug.
            levels.Sort((a, b) =>
            {
                int byCount = b.Count.CompareTo(a.Count);
                return byCount != 0
                    ? byCount
                    : string.Compare(a.Value, b.Value, StringComparison.Ordinal);
            });

            if (levels.Count > maxLevels)
            {
                levels.RemoveRange(maxLevels, levels.Count - maxLevels);
            }

            return levels;
        }
    }
}
