using System;
using System.Collections.Generic;

namespace AroAro.DataCore.Query
{
    /// <summary>Aggregate functions a measure can be reduced with.</summary>
    public enum AggregateFunc
    {
        /// <summary>Number of rows in the group. The only function that needs no column.</summary>
        Count = 0,

        Sum = 1,
        Average = 2,
        Min = 3,
        Max = 4,

        /// <summary>Sample standard deviation, using Bessel's correction.</summary>
        StdDev = 5,

        Median = 6,

        /// <summary>Number of distinct non-missing values.</summary>
        CountDistinct = 7
    }

    /// <summary>Calendar granularity a temporal grouping key is truncated to.</summary>
    public enum DatePart
    {
        None = 0,
        Year = 1,
        Quarter = 2,
        Month = 3,
        Week = 4,
        Day = 5,
        Hour = 6,
        Minute = 7
    }

    /// <summary>
    /// One column of the grouping key.
    /// </summary>
    /// <remarks>
    /// A key is usually just a column, but a domain expert asking for "sales by month" wants the
    /// date truncated, and "distribution of order size" wants the measure binned. Expressing both
    /// as key kinds means the caller never has to precompute a derived column.
    /// </remarks>
    public readonly struct GroupKey : IEquatable<GroupKey>
    {
        public string Column { get; }

        /// <summary>Truncation applied before grouping, for temporal columns.</summary>
        public DatePart Part { get; }

        /// <summary>Bin width for numeric columns. Zero means no binning.</summary>
        public double BinSize { get; }

        /// <summary>Name of the resulting column. Defaults to <see cref="Column"/>.</summary>
        public string Alias { get; }

        GroupKey(string column, DatePart part, double binSize, string alias)
        {
            if (string.IsNullOrWhiteSpace(column))
            {
                throw new ArgumentException("A group key needs a column name.", nameof(column));
            }

            Column = column;
            Part = part;
            BinSize = binSize;
            Alias = string.IsNullOrWhiteSpace(alias) ? column : alias;
        }

        public static GroupKey Of(string column, string alias = null)
            => new GroupKey(column, DatePart.None, 0d, alias);

        public static GroupKey ByDate(string column, DatePart part, string alias = null)
            => new GroupKey(column, part, 0d, alias);

        public static GroupKey Binned(string column, double binSize, string alias = null)
            => binSize > 0d
                ? new GroupKey(column, DatePart.None, binSize, alias)
                : throw new ArgumentOutOfRangeException(nameof(binSize), "Bin size must be positive.");

        public bool Equals(GroupKey other)
            => Column == other.Column && Part == other.Part
               && BinSize.Equals(other.BinSize) && Alias == other.Alias;

        public override bool Equals(object obj) => obj is GroupKey other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(Column, (int)Part, BinSize, Alias);

        public override string ToString() => Part != DatePart.None
            ? $"{Part}({Column}) as {Alias}"
            : BinSize > 0d
                ? $"bin({Column}, {BinSize}) as {Alias}"
                : Alias == Column ? Column : $"{Column} as {Alias}";
    }

    /// <summary>One aggregated measure in the result.</summary>
    public readonly struct AggregateSpec : IEquatable<AggregateSpec>
    {
        public AggregateFunc Func { get; }

        /// <summary>Column being aggregated. Null for <see cref="AggregateFunc.Count"/>.</summary>
        public string Column { get; }

        /// <summary>Name of the resulting column.</summary>
        public string Alias { get; }

        public AggregateSpec(AggregateFunc func, string column, string alias = null)
        {
            if (func != AggregateFunc.Count && string.IsNullOrWhiteSpace(column))
            {
                throw new ArgumentException($"{func} needs a column.", nameof(column));
            }

            Func = func;
            Column = column;
            Alias = string.IsNullOrWhiteSpace(alias)
                ? (func == AggregateFunc.Count && string.IsNullOrWhiteSpace(column)
                    ? "count"
                    : $"{func.ToString().ToLowerInvariant()}_{column}")
                : alias;
        }

        public static AggregateSpec Count(string alias = null) => new AggregateSpec(AggregateFunc.Count, null, alias);
        public static AggregateSpec Sum(string column, string alias = null) => new AggregateSpec(AggregateFunc.Sum, column, alias);
        public static AggregateSpec Average(string column, string alias = null) => new AggregateSpec(AggregateFunc.Average, column, alias);
        public static AggregateSpec Min(string column, string alias = null) => new AggregateSpec(AggregateFunc.Min, column, alias);
        public static AggregateSpec Max(string column, string alias = null) => new AggregateSpec(AggregateFunc.Max, column, alias);

        public bool Equals(AggregateSpec other)
            => Func == other.Func && Column == other.Column && Alias == other.Alias;

        public override bool Equals(object obj) => obj is AggregateSpec other && Equals(other);

        public override int GetHashCode() => HashCode.Combine((int)Func, Column, Alias);

        public override string ToString() => $"{Func}({Column ?? "*"}) as {Alias}";
    }

    /// <summary>
    /// A grouped aggregation over a dataset.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the shape every chart actually needs: a handful of grouping keys, a handful of
    /// measures, and a result small enough to draw. Expressing it explicitly is what allows a
    /// backend to compute it near the data instead of shipping every row to the caller — the
    /// difference between a dataset that renders and one that exhausts memory.
    /// </para>
    /// <para>
    /// Deliberately separate from <see cref="ITabularQuery"/>: grouping changes the shape of the
    /// result, so continuing to offer row-level operations afterwards would be misleading.
    /// </para>
    /// </remarks>
    public interface IAggregateQuery
    {
        /// <summary>Restricts the rows entering the aggregation.</summary>
        IAggregateQuery Where(Predicate predicate);

        /// <summary>Restricts the groups leaving it, by a condition on the aggregated values.</summary>
        IAggregateQuery Having(Predicate predicate);

        /// <summary>Orders by a key alias or a measure alias.</summary>
        IAggregateQuery OrderBy(string alias, SortDirection direction = SortDirection.Ascending);

        /// <summary>
        /// Keeps only the first <paramref name="count"/> groups after ordering — the "top N"
        /// that keeps a categorical axis readable.
        /// </summary>
        IAggregateQuery Limit(int count);

        /// <summary>Executes and returns one row per group.</summary>
        List<Dictionary<string, object>> ToDictionaries();

        /// <summary>Number of groups the query would return.</summary>
        int CountGroups();
    }
}
