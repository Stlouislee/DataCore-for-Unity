#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Query
{
    /// <summary>
    /// Implemented by datasets that can compute a grouped aggregation near their storage rather
    /// than by materialising every row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Optional on purpose. A backend that cannot push grouping down simply does not implement it
    /// and still answers aggregate queries correctly through the in-memory reference path — so a
    /// new backend is useful on day one and gets faster later, instead of having to implement a
    /// query compiler before it works at all.
    /// </para>
    /// <para>
    /// An implementation may also decline a specific query it cannot express (returning null),
    /// which lets a backend push down the common shapes and fall back for the rest.
    /// </para>
    /// </remarks>
    public interface IAggregatePushdown
    {
        /// <summary>
        /// Returns a query that computes this aggregation in the storage engine, or null when
        /// this particular combination of keys and measures cannot be expressed there.
        /// </summary>
        IAggregateQuery TryAggregate(IReadOnlyList<GroupKey> keys, IReadOnlyList<AggregateSpec> measures);
    }

    /// <summary>Aggregation entry points for any tabular dataset.</summary>
    public static class TabularAggregateExtensions
    {
        /// <summary>
        /// Groups the dataset and computes measures over each group.
        /// </summary>
        /// <remarks>
        /// This is the query shape a chart needs: a few keys, a few measures, and a result small
        /// enough to draw. Prefer it over filtering rows client-side — a backend that supports
        /// pushdown will compute it without ever materialising the underlying rows.
        /// </remarks>
        /// <param name="keys">Grouping keys. Empty produces a single group over the whole dataset.</param>
        /// <param name="measures">Aggregated columns. Empty is treated as a row count.</param>
        public static IAggregateQuery Aggregate(
            this ITabularDataset dataset,
            IEnumerable<GroupKey> keys,
            IEnumerable<AggregateSpec> measures)
        {
            if (dataset == null)
            {
                throw new ArgumentNullException(nameof(dataset));
            }

            List<GroupKey> keyList = (keys ?? Enumerable.Empty<GroupKey>()).ToList();
            List<AggregateSpec> measureList = (measures ?? Enumerable.Empty<AggregateSpec>()).ToList();

            ValidateColumns(dataset, keyList, measureList);

            if (dataset is IAggregatePushdown pushdown)
            {
                IAggregateQuery pushed = pushdown.TryAggregate(keyList, measureList);
                if (pushed != null)
                {
                    return pushed;
                }
            }

            return new InMemoryAggregateQuery(() => EnumerateRows(dataset), keyList, measureList);
        }

        /// <summary>Convenience overload for the common "one key, one measure" chart.</summary>
        public static IAggregateQuery Aggregate(this ITabularDataset dataset, GroupKey key, AggregateSpec measure)
            => dataset.Aggregate(new[] { key }, new[] { measure });

        /// <summary>
        /// Streams every row. Kept lazy so the in-memory path does not build a second copy of the
        /// dataset before grouping it.
        /// </summary>
        public static IEnumerable<IReadOnlyDictionary<string, object>> EnumerateRows(this ITabularDataset dataset)
        {
            if (dataset == null)
            {
                yield break;
            }

            // Paged so a backend that reads from storage is not asked for everything at once.
            const int pageSize = 4096;

            int total = dataset.RowCount;
            for (int start = 0; start < total; start += pageSize)
            {
                foreach (Dictionary<string, object> row in dataset.GetRows(start, Math.Min(pageSize, total - start)))
                {
                    yield return row;
                }
            }
        }

        /// <summary>
        /// Fails fast on a column that does not exist, naming the ones that do.
        /// </summary>
        /// <remarks>
        /// The caller is often a chart editor or a language model, and "no column 'reginon';
        /// available: region, quarter, revenue" is something either can act on. An empty result
        /// with no explanation is not.
        /// </remarks>
        static void ValidateColumns(ITabularDataset dataset, List<GroupKey> keys, List<AggregateSpec> measures)
        {
            foreach (GroupKey key in keys)
            {
                RequireColumn(dataset, key.Column);
            }

            foreach (AggregateSpec measure in measures)
            {
                if (measure.Func != AggregateFunc.Count || !string.IsNullOrEmpty(measure.Column))
                {
                    RequireColumn(dataset, measure.Column);
                }
            }
        }

        static void RequireColumn(ITabularDataset dataset, string column)
        {
            if (string.IsNullOrWhiteSpace(column) || dataset.HasColumn(column))
            {
                return;
            }

            throw new ArgumentException(
                $"'{dataset.Name}' has no column '{column}'. Available: {string.Join(", ", dataset.ColumnNames)}.");
        }
    }
}
