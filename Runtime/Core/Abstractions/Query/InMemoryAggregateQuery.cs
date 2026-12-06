using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AroAro.DataCore.Query
{
    /// <summary>
    /// Grouped aggregation over rows already in memory.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the reference implementation of <see cref="IAggregateQuery"/>. A backend that can
    /// push grouping down to its storage engine should do so, but it must produce the same answers
    /// as this class — including for the awkward cases: missing values, mixed types in a key,
    /// empty groups, and ties in ordering.
    /// </para>
    /// <para>
    /// It is also the fallback for anything a backend cannot express. LiteDB, for instance, has no
    /// <c>COUNT(DISTINCT)</c> and only one group expression, so those queries land here.
    /// </para>
    /// </remarks>
    public sealed class InMemoryAggregateQuery : IAggregateQuery
    {
        readonly Func<IEnumerable<IReadOnlyDictionary<string, object>>> _rows;
        readonly List<GroupKey> _keys;
        readonly List<AggregateSpec> _measures;

        Predicate _where = Predicate.True;
        Predicate _having = Predicate.True;
        readonly List<(string Alias, SortDirection Direction)> _ordering = new();
        int _limit = -1;

        public InMemoryAggregateQuery(
            Func<IEnumerable<IReadOnlyDictionary<string, object>>> rows,
            IEnumerable<GroupKey> keys,
            IEnumerable<AggregateSpec> measures)
        {
            _rows = rows ?? throw new ArgumentNullException(nameof(rows));
            _keys = (keys ?? Enumerable.Empty<GroupKey>()).ToList();
            _measures = (measures ?? Enumerable.Empty<AggregateSpec>()).ToList();

            if (_measures.Count == 0)
            {
                // A grouping with no measures is almost always a mistake; counting the rows is
                // the only sensible reading of it.
                _measures.Add(AggregateSpec.Count());
            }
        }

        public IAggregateQuery Where(Predicate predicate)
        {
            _where = Predicate.And(_where, predicate);
            return this;
        }

        public IAggregateQuery Having(Predicate predicate)
        {
            _having = Predicate.And(_having, predicate);
            return this;
        }

        public IAggregateQuery OrderBy(string alias, SortDirection direction = SortDirection.Ascending)
        {
            if (!string.IsNullOrWhiteSpace(alias))
            {
                _ordering.Add((alias, direction));
            }

            return this;
        }

        public IAggregateQuery Limit(int count)
        {
            _limit = count;
            return this;
        }

        public int CountGroups() => Execute().Count;

        public List<Dictionary<string, object>> ToDictionaries()
        {
            List<Dictionary<string, object>> groups = Execute();

            if (_ordering.Count > 0)
            {
                groups.Sort(CompareGroups);
            }

            if (_limit >= 0 && groups.Count > _limit)
            {
                groups.RemoveRange(_limit, groups.Count - _limit);
            }

            return groups;
        }

        // ---------------------------------------------------------------- execution

        List<Dictionary<string, object>> Execute()
        {
            var matches = PredicateEvaluator.Compile(_where);

            // One pass, accumulating per group. Only the median needs to retain values; every
            // other measure folds incrementally, so group size costs a few doubles not a buffer.
            var groups = new Dictionary<string, GroupAccumulator>(StringComparer.Ordinal);

            foreach (IReadOnlyDictionary<string, object> row in _rows() ?? Enumerable.Empty<IReadOnlyDictionary<string, object>>())
            {
                if (row == null || !matches(row))
                {
                    continue;
                }

                object[] keyValues = new object[_keys.Count];
                for (int i = 0; i < _keys.Count; i++)
                {
                    keyValues[i] = ResolveKey(row, _keys[i]);
                }

                string signature = BuildSignature(keyValues);
                if (!groups.TryGetValue(signature, out GroupAccumulator accumulator))
                {
                    accumulator = new GroupAccumulator(keyValues, _measures);
                    groups.Add(signature, accumulator);
                }

                accumulator.Add(row);
            }

            var having = PredicateEvaluator.Compile(_having);
            var result = new List<Dictionary<string, object>>(groups.Count);

            foreach (GroupAccumulator accumulator in groups.Values)
            {
                Dictionary<string, object> emitted = accumulator.Emit(_keys, _measures);
                if (having(emitted))
                {
                    result.Add(emitted);
                }
            }

            return result;
        }

        /// <summary>
        /// Reduces a cell to its grouping value, applying date truncation or binning.
        /// </summary>
        static object ResolveKey(IReadOnlyDictionary<string, object> row, GroupKey key)
        {
            row.TryGetValue(key.Column, out object raw);

            if (MissingValue.IsMissing(raw))
            {
                // Missing keys form their own group rather than being dropped: "unknown region"
                // is information, and silently discarding those rows would change the totals.
                return null;
            }

            if (key.Part != DatePart.None)
            {
                return TryToDateTime(raw, out DateTime date) ? Truncate(date, key.Part) : (object)null;
            }

            if (key.BinSize > 0d && ValueComparison.TryToDouble(raw, out double number))
            {
                // Label a bin by its lower bound, so bins sort naturally and read as "0–10".
                return Math.Floor(number / key.BinSize) * key.BinSize;
            }

            return raw;
        }

        static bool TryToDateTime(object value, out DateTime dateTime)
        {
            switch (value)
            {
                case DateTime typed:
                    dateTime = typed;
                    return true;

                case DateTimeOffset offset:
                    dateTime = offset.UtcDateTime;
                    return true;

                case string text:
                    return DateTime.TryParse(text, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dateTime);

                default:
                    dateTime = default;
                    return false;
            }
        }

        static DateTime Truncate(DateTime value, DatePart part)
        {
            switch (part)
            {
                case DatePart.Year:
                    return new DateTime(value.Year, 1, 1, 0, 0, 0, value.Kind);

                case DatePart.Quarter:
                    return new DateTime(value.Year, (value.Month - 1) / 3 * 3 + 1, 1, 0, 0, 0, value.Kind);

                case DatePart.Month:
                    return new DateTime(value.Year, value.Month, 1, 0, 0, 0, value.Kind);

                case DatePart.Week:
                {
                    // ISO-style weeks starting Monday, so week boundaries do not shift with locale.
                    int offset = ((int)value.DayOfWeek + 6) % 7;
                    return value.Date.AddDays(-offset);
                }

                case DatePart.Day:
                    return value.Date;

                case DatePart.Hour:
                    return new DateTime(value.Year, value.Month, value.Day, value.Hour, 0, 0, value.Kind);

                case DatePart.Minute:
                    return new DateTime(value.Year, value.Month, value.Day, value.Hour, value.Minute, 0, value.Kind);

                default:
                    return value;
            }
        }

        /// <summary>
        /// Builds a collision-resistant group signature. Values are typed-tagged and
        /// invariant-formatted so <c>1</c> and <c>"1"</c> do not collapse into one group.
        /// </summary>
        /// <remarks>
        /// The two control characters below are written as escapes, not as raw bytes. They were raw
        /// bytes, which made this file read as binary to git, grep and diff — and left the separator
        /// one encoding-normalising editor away from vanishing. Losing it would not throw: it would
        /// merge <c>{"a","bc"}</c> with <c>{"ab","c"}</c> into one group and return an aggregate over
        /// both, which looks like a number rather than like a fault.
        /// </remarks>
        static string BuildSignature(object[] keyValues)
        {
            if (keyValues.Length == 0)
            {
                return string.Empty;
            }

            var text = new System.Text.StringBuilder();
            for (int i = 0; i < keyValues.Length; i++)
            {
                if (i > 0)
                {
                    // Unit Separator - a byte no key value can contain.
                    text.Append('\u001F');
                }

                object value = keyValues[i];
                if (value == null)
                {
                    // Prefixed, so a genuine "null" string cannot pose as an absent value.
                    text.Append("\0null");
                    continue;
                }

                text.Append(value.GetType().Name).Append(':').Append(ValueComparison.ToInvariantString(value));
            }

            return text.ToString();
        }

        int CompareGroups(Dictionary<string, object> left, Dictionary<string, object> right)
        {
            foreach ((string alias, SortDirection direction) in _ordering)
            {
                left.TryGetValue(alias, out object a);
                right.TryGetValue(alias, out object b);

                int comparison = ValueComparison.Compare(a, b);
                if (comparison != 0)
                {
                    return direction == SortDirection.Descending ? -comparison : comparison;
                }
            }

            return 0;
        }

        /// <summary>
        /// Accumulates one group's measures.
        /// </summary>
        /// <remarks>
        /// Everything except the median is computed incrementally, so a group of a million rows
        /// costs a handful of doubles rather than a million buffered values. Standard deviation
        /// uses Welford's method, which is both allocation-free and numerically stable — the naive
        /// sum-of-squares form loses precision badly on large values with small variance, which is
        /// exactly what monetary measures look like.
        /// </remarks>
        sealed class GroupAccumulator
        {
            readonly object[] _keyValues;
            readonly MeasureState[] _measures;
            int _rowCount;

            public GroupAccumulator(object[] keyValues, List<AggregateSpec> measures)
            {
                _keyValues = keyValues;
                _measures = new MeasureState[measures.Count];

                for (int i = 0; i < measures.Count; i++)
                {
                    _measures[i] = new MeasureState(measures[i]);
                }
            }

            public void Add(IReadOnlyDictionary<string, object> row)
            {
                _rowCount++;

                for (int i = 0; i < _measures.Length; i++)
                {
                    _measures[i].Add(row);
                }
            }

            public Dictionary<string, object> Emit(List<GroupKey> keys, List<AggregateSpec> measures)
            {
                var result = new Dictionary<string, object>(keys.Count + measures.Count, StringComparer.Ordinal);

                for (int i = 0; i < keys.Count; i++)
                {
                    result[keys[i].Alias] = _keyValues[i];
                }

                for (int i = 0; i < measures.Count; i++)
                {
                    result[measures[i].Alias] = _measures[i].Result(_rowCount);
                }

                return result;
            }
        }

        /// <summary>Running state for a single measure within a group.</summary>
        sealed class MeasureState
        {
            readonly AggregateSpec _spec;
            readonly HashSet<string> _distinct;
            readonly List<double> _buffered;

            int _count;
            double _sum;
            double _min = double.PositiveInfinity;
            double _max = double.NegativeInfinity;

            // Welford accumulators.
            double _mean;
            double _m2;

            public MeasureState(AggregateSpec spec)
            {
                _spec = spec;

                if (spec.Func == AggregateFunc.CountDistinct)
                {
                    _distinct = new HashSet<string>(StringComparer.Ordinal);
                }
                else if (spec.Func == AggregateFunc.Median)
                {
                    _buffered = new List<double>();
                }
            }

            public void Add(IReadOnlyDictionary<string, object> row)
            {
                if (_spec.Func == AggregateFunc.Count)
                {
                    return;
                }

                row.TryGetValue(_spec.Column, out object cell);

                if (_spec.Func == AggregateFunc.CountDistinct)
                {
                    if (!MissingValue.IsMissing(cell))
                    {
                        _distinct.Add(ValueComparison.ToInvariantString(cell));
                    }

                    return;
                }

                if (!ValueComparison.TryToDouble(cell, out double value) || MissingValue.IsMissing(value))
                {
                    return;
                }

                _count++;
                _sum += value;

                if (value < _min) _min = value;
                if (value > _max) _max = value;

                double delta = value - _mean;
                _mean += delta / _count;
                _m2 += delta * (value - _mean);

                _buffered?.Add(value);
            }

            public object Result(int groupRowCount)
            {
                switch (_spec.Func)
                {
                    case AggregateFunc.Count:
                        return groupRowCount;

                    case AggregateFunc.CountDistinct:
                        return _distinct.Count;
                }

                if (_count == 0)
                {
                    // No usable measurements is not zero. Reporting a sum of 0 for a group that
                    // measured nothing would put a fabricated number on the chart.
                    return MissingValue.Numeric;
                }

                switch (_spec.Func)
                {
                    case AggregateFunc.Sum:
                        return _sum;

                    case AggregateFunc.Average:
                        return _mean;

                    case AggregateFunc.Min:
                        return _min;

                    case AggregateFunc.Max:
                        return _max;

                    case AggregateFunc.StdDev:
                        // Sample standard deviation, matching the rest of the package.
                        return _count > 1 ? Math.Sqrt(_m2 / (_count - 1)) : 0d;

                    case AggregateFunc.Median:
                        _buffered.Sort();
                        int middle = _buffered.Count / 2;
                        return _buffered.Count % 2 == 1
                            ? _buffered[middle]
                            : (_buffered[middle - 1] + _buffered[middle]) / 2d;

                    default:
                        throw new NotSupportedException($"AggregateFunc.{_spec.Func} is not implemented.");
                }
            }
        }
    }
}
