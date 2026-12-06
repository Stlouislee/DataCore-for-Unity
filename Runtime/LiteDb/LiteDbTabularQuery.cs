using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Query;
using LiteDB;

namespace AroAro.DataCore.LiteDb
{
    /// <summary>
    /// LiteDB 表格查询实现
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every filter is recorded twice: as the delegate that has always evaluated it in memory, and
    /// — where the two are provably the same test — as a <see cref="Predicate"/> the storage
    /// engine can run. When every filter on the query has a predicate and the compiler accepts the
    /// whole tree, execution happens inside LiteDB, which can use the indexes
    /// <c>CreateIndex</c> creates and never deserialises a row that does not match. Otherwise the
    /// query runs exactly as it did before: read every row, then filter.
    /// </para>
    /// <para>
    /// A filter whose delegate and predicate would disagree is recorded as <i>not</i> pushable
    /// rather than approximated, so turning pushdown on cannot change an answer.
    /// </para>
    /// </remarks>
    public sealed class LiteDbTabularQuery : ITabularQuery
    {
        private readonly LiteDbTabularDataset _dataset;
        private readonly List<Func<TabularRow, bool>> _filters;
        private readonly List<Predicate> _predicates;
        private bool _pushdownEligible = true;

        /// <summary>
        /// Whether the last execution ran the filters in the engine rather than in memory.
        /// </summary>
        /// <remarks>
        /// Exists so the equivalence tests can tell "both paths agree" from "only one path ever
        /// ran". Not part of the query contract.
        /// </remarks>
        internal bool LastRunUsedEngine { get; private set; }

        private string _orderByColumn;
        private bool _orderDescending;
        private int _skip;
        private int _limit = int.MaxValue;
        private List<string> _selectColumns;

        internal LiteDbTabularQuery(LiteDbTabularDataset dataset)
        {
            _dataset = dataset ?? throw new ArgumentNullException(nameof(dataset));
            _filters = new List<Func<TabularRow, bool>>();
            _predicates = new List<Predicate>();
            _selectColumns = new List<string>();
        }

        #region ITabularQuery 实现

        public ITabularQuery Select(params string[] columns)
        {
            _selectColumns.AddRange(columns);
            return this;
        }

        /// <summary>
        /// 使用 <see cref="QueryOp"/> 添加条件。不支持的操作符会抛出
        /// <see cref="NotSupportedException"/>，不会静默变成"零匹配"。
        /// </summary>
        public ITabularQuery Where(string column, QueryOp op, object value)
        {
            _filters.Add(row =>
            {
                // An absent key is the same thing as a null cell — that way QueryOp.IsNull
                // finds rows that never had the column at all.
                if (!row.Data.TryGetValue(column, out var bsonValue))
                    bsonValue = BsonValue.Null;

                return BsonValueComparer.Evaluate(bsonValue, op, value);
            });
            Record(PredicateFor(column, op, value));
            return this;
        }

        public ITabularQuery WhereEquals(string column, object value)
            => Where(column, QueryOp.Eq, value);

        public ITabularQuery WhereNotEquals(string column, object value)
            => Where(column, QueryOp.Ne, value);

        public ITabularQuery WhereGreaterThan(string column, double value)
            => Where(column, QueryOp.Gt, value);

        public ITabularQuery WhereGreaterThanOrEqual(string column, double value)
            => Where(column, QueryOp.Ge, value);

        public ITabularQuery WhereLessThan(string column, double value)
            => Where(column, QueryOp.Lt, value);

        public ITabularQuery WhereLessThanOrEqual(string column, double value)
            => Where(column, QueryOp.Le, value);

        public ITabularQuery WhereBetween(string column, double min, double max)
        {
            _filters.Add(row =>
            {
                if (!row.Data.TryGetValue(column, out var bsonValue) || !bsonValue.IsNumber)
                    return false;
                var val = bsonValue.AsDouble;
                return val >= min && val <= max;
            });
            // Identical to the delegate on a column of finite numbers, which is the only case the
            // compiler will accept the range for.
            Record(Predicate.Between(column, min, max));
            return this;
        }

        public ITabularQuery WhereContains(string column, string value)
        {
            _filters.Add(row =>
            {
                if (!row.Data.TryGetValue(column, out var bsonValue) || !bsonValue.IsString)
                    return false;
                return bsonValue.AsString?.Contains(value) ?? false;
            });
            Record(value == null ? null : Predicate.Compare(column, QueryOp.Contains, value));
            return this;
        }

        public ITabularQuery WhereStartsWith(string column, string value)
        {
            _filters.Add(row =>
            {
                if (!row.Data.TryGetValue(column, out var bsonValue) || !bsonValue.IsString)
                    return false;
                return bsonValue.AsString?.StartsWith(value) ?? false;
            });
            Record(value == null ? null : Predicate.Compare(column, QueryOp.StartsWith, value));
            return this;
        }

        /// <summary>
        /// IN 条件。候选值按 <see cref="ValueComparison"/> 的规则匹配，因此装箱的
        /// <c>int 30</c> 能匹配存储的 <c>double 30.0</c>。
        /// </summary>
        public ITabularQuery WhereIn<T>(string column, IEnumerable<T> values)
        {
            var candidates = values?.Cast<object>().ToList();
            var valueSet = new ValueMatchSet(candidates);
            _filters.Add(row =>
            {
                if (!row.Data.TryGetValue(column, out var bsonValue))
                    return false;
                var val = BsonValueConverter.FromBsonValue(bsonValue);
                return valueSet.Contains(val);
            });

            // The delegate answers false for a row that never had the column, while the predicate
            // treats an absent key as null — a difference only a null candidate can expose.
            Record(candidates != null && candidates.Any(v => v == null)
                ? null
                : Predicate.In(column, candidates));
            return this;
        }

        /// <summary>
        /// 匹配缺失值 — 缺列、BSON null，或非有限数值（NaN / ±Infinity）。见 <see cref="MissingValue"/>。
        /// </summary>
        public ITabularQuery WhereIsNull(string column)
        {
            _filters.Add(row => IsMissing(row, column));
            Record(Predicate.IsNull(column));
            return this;
        }

        /// <summary>
        /// 匹配非缺失值 — <see cref="WhereIsNull"/> 的补集。
        /// </summary>
        public ITabularQuery WhereIsNotNull(string column)
        {
            _filters.Add(row => !IsMissing(row, column));
            Record(Predicate.IsNotNull(column));
            return this;
        }

        private static bool IsMissing(TabularRow row, string column)
        {
            if (!row.Data.TryGetValue(column, out var bsonValue) || bsonValue.IsNull)
                return true;
            return bsonValue.IsNumber && MissingValue.IsMissing(bsonValue.AsDouble);
        }

        public ITabularQuery OrderBy(string column)
        {
            _orderByColumn = column;
            _orderDescending = false;
            return this;
        }

        public ITabularQuery OrderByDescending(string column)
        {
            _orderByColumn = column;
            _orderDescending = true;
            return this;
        }

        public ITabularQuery Skip(int count)
        {
            _skip = Math.Max(0, count);
            return this;
        }

        public ITabularQuery Limit(int count)
        {
            _limit = Math.Max(0, count);
            return this;
        }

        /// <summary>
        /// 分页。<paramref name="pageNumber"/> 从 <b>1</b> 开始 —— 见 <see cref="ITabularQuery.Page"/>。
        /// </summary>
        public ITabularQuery Page(int pageNumber, int pageSize)
        {
            if (pageNumber < 1)
                throw new ArgumentOutOfRangeException(nameof(pageNumber), pageNumber, "Page numbers are 1-based; the first page is 1.");
            if (pageSize < 1)
                throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Page size must be at least 1.");

            _skip = (pageNumber - 1) * pageSize;
            _limit = pageSize;
            return this;
        }

        #endregion

        #region 执行查询

        /// <summary>
        /// 返回匹配的行数（忽略 <see cref="Skip"/> / <see cref="Limit"/>）。
        /// </summary>
        public int Count()
        {
            int? counted = _pushdownEligible ? _dataset.TryCountRows(CombinedPredicate()) : null;
            if (counted != null)
            {
                LastRunUsedEngine = true;
                return counted.Value;
            }

            return ExecuteFilters().Count();
        }

        /// <summary>
        /// 是否存在匹配的行。下推时在引擎内命中第一行即返回。
        /// </summary>
        public bool Any()
        {
            bool? exists = _pushdownEligible ? _dataset.TryAnyRow(CombinedPredicate()) : null;
            if (exists != null)
            {
                LastRunUsedEngine = true;
                return exists.Value;
            }

            return ExecuteFilters().Any();
        }

        public List<Dictionary<string, object>> ToDictionaries()
        {
            var rows = OrderedRows();

            var columns = _selectColumns.Count > 0 ? _selectColumns : _dataset.ColumnNames.ToList();

            var result = new List<Dictionary<string, object>>();
            foreach (var row in rows)
            {
                var dict = new Dictionary<string, object>();
                foreach (var col in columns)
                {
                    if (row.Data.TryGetValue(col, out var bsonValue))
                    {
                        dict[col] = BsonValueConverter.FromBsonValue(bsonValue);
                    }
                    else
                    {
                        dict[col] = null;
                    }
                }
                result.Add(dict);
            }
            return result;
        }

        public int[] ToRowIndices()
        {
            return OrderedRows().Select(r => r.RowIndex).ToArray();
        }

        public Dictionary<string, object> FirstOrDefault()
        {
            var rows = Sorted(ExecuteFilters());

            var row = rows.FirstOrDefault();
            if (row == null) return null;

            var columns = _selectColumns.Count > 0 ? _selectColumns : _dataset.ColumnNames.ToList();
            var dict = new Dictionary<string, object>();
            foreach (var col in columns)
            {
                if (row.Data.TryGetValue(col, out var bsonValue))
                {
                    dict[col] = BsonValueConverter.FromBsonValue(bsonValue);
                }
                else
                {
                    dict[col] = null;
                }
            }
            return dict;
        }

        #endregion

        #region 聚合函数

        /// <summary>求和。跳过缺失值（非数值单元格与 NaN / ±Infinity），见 <see cref="MissingValue"/>。</summary>
        public double Sum(string column) => MissingValue.Sum(NumericValues(column));

        /// <summary>求平均。跳过缺失值；无有限值时返回 0。</summary>
        public double Average(string column) => MissingValue.Mean(NumericValues(column));

        /// <summary>求最大值。跳过缺失值；无有限值时返回 0。</summary>
        public double Max(string column) => MissingValue.Max(NumericValues(column));

        /// <summary>求最小值。跳过缺失值；无有限值时返回 0。</summary>
        public double Min(string column) => MissingValue.Min(NumericValues(column));

        private IEnumerable<double> NumericValues(string column)
        {
            return ExecuteFilters()
                .Select(r => r.Data.TryGetValue(column, out var v) && v.IsNumber ? v.AsDouble : MissingValue.Numeric);
        }

        #endregion

        #region 内部方法

        /// <summary>
        /// Records the data-level form of the filter just added, or marks the query unpushable.
        /// </summary>
        private void Record(Predicate predicate)
        {
            if (!_pushdownEligible)
            {
                return;
            }

            if (predicate == null)
            {
                _pushdownEligible = false;
                return;
            }

            _predicates.Add(predicate);
        }

        private Predicate CombinedPredicate() => Predicate.And(_predicates.ToArray());

        /// <summary>
        /// Translates one <see cref="QueryOp"/> filter into the predicate that means exactly what
        /// the delegate above it means — or null when nothing does.
        /// </summary>
        /// <remarks>
        /// The two are not interchangeable everywhere. <see cref="BsonValueComparer"/> reads
        /// <c>Eq null</c> as an is-null test and answers <c>Ne</c> with true for a missing cell,
        /// while <see cref="PredicateEvaluator"/> answers false to every comparison involving a
        /// missing value or a null operand. Where the difference bites, the filter is recorded as
        /// unpushable so the query keeps its existing answer.
        /// </remarks>
        private static Predicate PredicateFor(string column, QueryOp op, object value)
        {
            switch (op)
            {
                case QueryOp.IsNull:
                    return Predicate.IsNull(column);

                case QueryOp.IsNotNull:
                    return Predicate.IsNotNull(column);

                case QueryOp.Eq:
                    return IsPlainOperand(value) ? Predicate.Equal(column, value) : null;

                case QueryOp.Ne:
                    // The delegate counts a missing cell as "not equal"; saying so explicitly is
                    // what keeps the pushed-down form from dropping those rows.
                    return IsPlainOperand(value)
                        ? Predicate.Or(Predicate.IsNull(column), Predicate.NotEqual(column, value))
                        : null;

                case QueryOp.Gt:
                case QueryOp.Ge:
                case QueryOp.Lt:
                case QueryOp.Le:
                case QueryOp.Contains:
                case QueryOp.StartsWith:
                case QueryOp.EndsWith:
                    return value == null ? null : Predicate.Compare(column, op, value);

                default:
                    return null;
            }
        }

        /// <summary>
        /// An operand both comparison rules agree on: present, and not a missing-value marker.
        /// </summary>
        private static bool IsPlainOperand(object value)
            => value != null
               && !(ValueComparison.TryToDouble(value, out double number) && MissingValue.IsMissing(number));

        /// <summary>
        /// Filtered rows, in row order, with paging applied by the engine when nothing else has to
        /// happen in between.
        /// </summary>
        private IEnumerable<TabularRow> OrderedRows()
        {
            if (string.IsNullOrEmpty(_orderByColumn))
            {
                return ExecuteFilters(_skip, _limit);
            }

            // An explicit ordering is applied with ValueComparison's rules, which are not the
            // engine's, so the page has to be taken after sorting here.
            return Sorted(ExecuteFilters()).Skip(_skip).Take(_limit);
        }

        private IEnumerable<TabularRow> Sorted(IEnumerable<TabularRow> rows)
        {
            if (string.IsNullOrEmpty(_orderByColumn))
            {
                return rows;
            }

            return _orderDescending
                ? rows.OrderByDescending(r => GetSortValue(r, _orderByColumn), ValueComparison.Comparer)
                : rows.OrderBy(r => GetSortValue(r, _orderByColumn), ValueComparison.Comparer);
        }

        private IEnumerable<TabularRow> ExecuteFilters() => ExecuteFilters(0, int.MaxValue);

        private IEnumerable<TabularRow> ExecuteFilters(int skip, int limit)
        {
            if (_pushdownEligible)
            {
                List<TabularRow> pushed = _dataset.TryFindRows(CombinedPredicate(), skip, limit);
                if (pushed != null)
                {
                    LastRunUsedEngine = true;
                    return pushed;
                }
            }

            LastRunUsedEngine = false;
            var rows = _dataset.GetAllRowsInternal();

            foreach (var filter in _filters)
            {
                rows = rows.Where(filter);
            }

            return skip == 0 && limit == int.MaxValue ? rows : rows.Skip(skip).Take(limit);
        }

        private object GetSortValue(TabularRow row, string column)
        {
            if (!row.Data.TryGetValue(column, out var bsonValue))
                return null;

            return BsonValueConverter.FromBsonValue(bsonValue);
        }

        #endregion
    }
}
