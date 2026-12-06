using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AroAro.DataCore
{
    /// <summary>
    /// ITabularQuery 扩展方法 — 提供 LINQ-like lambda 语法。
    /// </summary>
    /// <example>
    /// <code>
    /// var result = dataset.Query()
    ///     .Where(row => row.Get&lt;float&gt;("Revenue") > 1000f)
    ///     .Where(row => row.Get&lt;string&gt;("Region") == "APAC")
    ///     .OrderBy("Revenue", SortDirection.Descending)
    ///     .Limit(100)
    ///     .Execute();
    /// </code>
    /// </example>
    public static class TabularQueryExtensions
    {
        /// <summary>
        /// 使用 lambda 表达式过滤行。
        /// <code>
        /// .Where(row => row.Get&lt;double&gt;("Revenue") > 1000)
        /// </code>
        /// </summary>
        /// <remarks>
        /// lambda 过滤在底层查询执行 <b>之后</b> 应用，随后才轮到本次链式调用上的
        /// <c>OrderBy</c> / <c>Skip</c> / <c>Limit</c> / <c>Page</c> / <c>Select</c> ——
        /// 所以"先筛选再分页"的直觉是成立的。
        /// </remarks>
        public static ITabularQuery Where(this ITabularQuery query, Func<QueryRow, bool> predicate)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));

            // 包装为字典级别的谓词，委托给 WhereCustom
            return query.WhereCustom(dict => predicate(new QueryRow(dict)));
        }

        /// <summary>
        /// 使用自定义字典谓词过滤行（内部使用）。
        /// 各 ITabularQuery 实现可以 override 此方法以获得更好性能。
        /// </summary>
        internal static ITabularQuery WhereCustom(this ITabularQuery query, Func<Dictionary<string, object>, bool> predicate)
        {
            // 已经是包装查询时直接追加谓词，避免层层嵌套后丢失排序/分页状态
            if (query is LambdaFilteredQuery lambdaQuery)
            {
                lambdaQuery.AddPredicate(predicate);
                return lambdaQuery;
            }

            return new LambdaFilteredQuery(query, predicate);
        }

        /// <summary>
        /// 结尾匹配条件（字符串）—— <see cref="ITabularQuery.WhereContains"/> /
        /// <c>WhereStartsWith</c> 的对称补齐。
        /// </summary>
        public static ITabularQuery WhereEndsWith(this ITabularQuery query, string column, string value)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            return query.Where(column, QueryOp.EndsWith, value);
        }

        /// <summary>
        /// 容差相等条件 —— 数值比较的容差是 <b>显式选择</b> 的，默认的
        /// <see cref="ITabularQuery.WhereEquals"/> 永远是精确比较。
        /// </summary>
        /// <param name="query">查询</param>
        /// <param name="column">列名</param>
        /// <param name="value">目标值</param>
        /// <param name="epsilon">容差（必须为正）；匹配条件为 <c>|stored - value| &lt;= epsilon</c></param>
        /// <example>
        /// <code>
        /// // 浮点测量值：允许 1e-6 的漂移
        /// ds.Query().WhereApproxEquals("temperature", 36.6, 1e-6).Execute();
        /// </code>
        /// </example>
        public static ITabularQuery WhereApproxEquals(this ITabularQuery query, string column, double value, double epsilon)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (!(epsilon > 0.0))
                throw new ArgumentOutOfRangeException(nameof(epsilon), epsilon, "Epsilon must be positive; use WhereEquals for exact matching.");

            return query.WhereBetween(column, value - epsilon, value + epsilon);
        }

        /// <summary>
        /// 终结方法：执行查询并返回结果列表。
        /// 语义等价于 ToDictionaries()，但名称更符合 LINQ 风格。
        /// </summary>
        public static List<Dictionary<string, object>> Execute(this ITabularQuery query)
            => query.ToDictionaries();

        /// <summary>
        /// 终结方法：返回匹配行的 QueryRow 列表（类型安全）。
        /// </summary>
        public static List<QueryRow> ToRows(this ITabularQuery query)
        {
            var dicts = query.ToDictionaries();
            var rows = new List<QueryRow>(dicts.Count);
            foreach (var d in dicts)
                rows.Add(new QueryRow(d));
            return rows;
        }

        /// <summary>
        /// 终结方法：异步返回匹配行的 QueryRow 列表（类型安全）。
        /// </summary>
        public static async Task<List<QueryRow>> ToRowsAsync(this ITabularQuery query, CancellationToken ct = default)
        {
            var dicts = await query.ExecuteAsync(ct).ConfigureAwait(false);
            var rows = new List<QueryRow>(dicts.Count);
            foreach (var d in dicts)
                rows.Add(new QueryRow(d));
            return rows;
        }
    }

    /// <summary>
    /// 包装查询 — 在现有查询之上叠加 lambda 过滤器。
    /// </summary>
    /// <remarks>
    /// <para>执行管线：<c>inner 执行</c> → <c>lambda 过滤</c> → <c>排序</c> → <c>分页</c> → <c>列投影</c>。
    /// 排序/分页/投影由 <b>本包装器</b> 承担，因此它们作用在"已经被 lambda 过滤过"的行上。</para>
    /// <para>⚠️ 0.5.0 之前 <c>OrderBy</c> / <c>Skip</c> / <c>Limit</c> / <c>Page</c> / <c>Select</c>
    /// 直接 <c>return _inner</c>，包装器连同它的 lambda 谓词一起被丢弃 —— 也就是说类型说明里
    /// 那段示例代码（<c>.Where(lambda).OrderBy(...).Limit(...)</c>）本身就是失效路径，
    /// 过滤条件被静默忽略、查询返回未过滤的数据。</para>
    /// <para>若 inner 查询上已经设置了 <c>Select</c>，lambda 只能看到被投影后的列。</para>
    /// </remarks>
    internal sealed class LambdaFilteredQuery : ITabularQuery
    {
        private readonly ITabularQuery _inner;
        private readonly List<Func<Dictionary<string, object>, bool>> _predicates = new List<Func<Dictionary<string, object>, bool>>();

        private string _orderByColumn;
        private bool _orderDescending;
        private int _skip;
        private int _limit = int.MaxValue;
        private List<string> _selectColumns;

        public LambdaFilteredQuery(ITabularQuery inner, Func<Dictionary<string, object>, bool> predicate)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            _predicates.Add(predicate);
        }

        internal void AddPredicate(Func<Dictionary<string, object>, bool> predicate)
        {
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            _predicates.Add(predicate);
        }

        // ── 过滤：转发给 inner，保留本包装器（含已累积的 lambda 与排序/分页状态） ──

        public ITabularQuery WhereEquals(string column, object value)
        {
            _inner.WhereEquals(column, value);
            return this;
        }

        public ITabularQuery WhereNotEquals(string column, object value)
        {
            _inner.WhereNotEquals(column, value);
            return this;
        }

        public ITabularQuery WhereGreaterThan(string column, double value)
        {
            _inner.WhereGreaterThan(column, value);
            return this;
        }

        public ITabularQuery WhereGreaterThanOrEqual(string column, double value)
        {
            _inner.WhereGreaterThanOrEqual(column, value);
            return this;
        }

        public ITabularQuery WhereLessThan(string column, double value)
        {
            _inner.WhereLessThan(column, value);
            return this;
        }

        public ITabularQuery WhereLessThanOrEqual(string column, double value)
        {
            _inner.WhereLessThanOrEqual(column, value);
            return this;
        }

        public ITabularQuery WhereBetween(string column, double min, double max)
        {
            _inner.WhereBetween(column, min, max);
            return this;
        }

        public ITabularQuery WhereContains(string column, string value)
        {
            _inner.WhereContains(column, value);
            return this;
        }

        public ITabularQuery WhereStartsWith(string column, string value)
        {
            _inner.WhereStartsWith(column, value);
            return this;
        }

        public ITabularQuery WhereIn<T>(string column, IEnumerable<T> values)
        {
            _inner.WhereIn(column, values);
            return this;
        }

        public ITabularQuery WhereIsNull(string column)
        {
            _inner.WhereIsNull(column);
            return this;
        }

        public ITabularQuery WhereIsNotNull(string column)
        {
            _inner.WhereIsNotNull(column);
            return this;
        }

        public ITabularQuery Where(string column, QueryOp op, object value)
        {
            _inner.Where(column, op, value);
            return this;
        }

        // ── 排序/分页/选择：由包装器自己承担，作用于 lambda 过滤 *之后* 的行 ──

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

        public ITabularQuery OrderBy(string column, SortDirection direction)
            => direction == SortDirection.Descending ? OrderByDescending(column) : OrderBy(column);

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
        /// 分页。页码 <b>从 1 开始</b> —— 见 <see cref="ITabularQuery.Page"/>。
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

        public ITabularQuery Select(params string[] columns)
        {
            _selectColumns = columns?.ToList();
            return this;
        }

        // ── 执行：inner 执行后再过滤 ──

        /// <summary>
        /// 返回 <b>数据集行索引</b>（与其他实现一致），并应用相同的过滤、排序与分页。
        /// </summary>
        /// <remarks>
        /// ⚠️ 0.5.0 之前这里返回的是"在过滤结果中的序号"（0,1,2…），而所有其他实现返回的都是
        /// 数据集行索引 —— 把它交给 <c>GetRow</c> 会读到完全不相干的行。
        /// </remarks>
        public int[] ToRowIndices()
        {
            var page = BuildPage(withIndices: true);
            var indices = new int[page.Count];
            for (int i = 0; i < page.Count; i++) indices[i] = page[i].Key;
            return indices;
        }

        public List<Dictionary<string, object>> ToDictionaries()
        {
            var page = BuildPage(withIndices: false);
            var result = new List<Dictionary<string, object>>(page.Count);
            for (int i = 0; i < page.Count; i++) result.Add(Project(page[i].Value));
            return result;
        }

        public int Count()
        {
            int count = 0;
            foreach (var d in _inner.ToDictionaries())
            {
                if (Matches(d)) count++;
            }
            return count;
        }

        public bool Any()
        {
            foreach (var d in _inner.ToDictionaries())
            {
                if (Matches(d)) return true;
            }
            return false;
        }

        public Dictionary<string, object> FirstOrDefault()
        {
            var page = BuildPage(withIndices: false);
            return page.Count == 0 ? null : Project(page[0].Value);
        }

        // ── 聚合：过滤后的全部行（不受 Skip/Limit 影响），并跳过缺失值 ──

        public double Sum(string column) => MissingValue.Sum(NumericValues(column));

        public double Average(string column) => MissingValue.Mean(NumericValues(column));

        public double Max(string column) => MissingValue.Max(NumericValues(column));

        public double Min(string column) => MissingValue.Min(NumericValues(column));

        // ── 异步执行 ──

        public async Task<List<Dictionary<string, object>>> ExecuteAsync(CancellationToken ct = default)
        {
            var all = await _inner.ExecuteAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return ApplyOrderAndPage(all).ConvertAll(Project);
        }

        public async Task<int> CountAsync(CancellationToken ct = default)
        {
            var all = await _inner.ExecuteAsync(ct).ConfigureAwait(false);
            int count = 0;
            foreach (var d in all)
            {
                ct.ThrowIfCancellationRequested();
                if (Matches(d)) count++;
            }
            return count;
        }

        public async Task<Dictionary<string, object>> FirstOrDefaultAsync(CancellationToken ct = default)
        {
            var all = await _inner.ExecuteAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var page = ApplyOrderAndPage(all);
            return page.Count == 0 ? null : Project(page[0]);
        }

        // ── 内部 ──

        private bool Matches(Dictionary<string, object> row)
        {
            for (int i = 0; i < _predicates.Count; i++)
            {
                if (!_predicates[i](row)) return false;
            }
            return true;
        }

        private IEnumerable<double> NumericValues(string column)
        {
            foreach (var d in _inner.ToDictionaries())
            {
                if (!Matches(d) || !d.TryGetValue(column, out var v)) continue;
                yield return ValueComparison.TryToDouble(v, out var value) ? value : MissingValue.Numeric;
            }
        }

        /// <summary>
        /// 过滤 → 排序 → 分页，结果保留 inner 给出的数据集行索引，
        /// 使 ToRowIndices 与 ToDictionaries 逐项对齐。
        /// </summary>
        private List<KeyValuePair<int, Dictionary<string, object>>> BuildPage(bool withIndices)
        {
            var rows = _inner.ToDictionaries();
            // Executing the inner query a second time is only worth it when the caller actually
            // asked for dataset indices.
            var indices = withIndices ? _inner.ToRowIndices() : null;

            var matched = new List<KeyValuePair<int, Dictionary<string, object>>>();
            for (int i = 0; i < rows.Count; i++)
            {
                if (!Matches(rows[i])) continue;
                // ITabularQuery contract: ToRowIndices()[i] is the dataset index of ToDictionaries()[i].
                var datasetIndex = indices != null && i < indices.Length ? indices[i] : -1;
                matched.Add(new KeyValuePair<int, Dictionary<string, object>>(datasetIndex, rows[i]));
            }

            IEnumerable<KeyValuePair<int, Dictionary<string, object>>> ordered = matched;
            if (!string.IsNullOrEmpty(_orderByColumn))
            {
                ordered = _orderDescending
                    ? matched.OrderByDescending(x => SortKey(x.Value), ValueComparison.Comparer)
                    : matched.OrderBy(x => SortKey(x.Value), ValueComparison.Comparer);
            }

            return ordered.Skip(_skip).Take(_limit).ToList();
        }

        private List<Dictionary<string, object>> ApplyOrderAndPage(List<Dictionary<string, object>> rows)
        {
            var matched = rows.FindAll(Matches);

            IEnumerable<Dictionary<string, object>> ordered = matched;
            if (!string.IsNullOrEmpty(_orderByColumn))
            {
                ordered = _orderDescending
                    ? matched.OrderByDescending(SortKey, ValueComparison.Comparer)
                    : matched.OrderBy(SortKey, ValueComparison.Comparer);
            }

            return ordered.Skip(_skip).Take(_limit).ToList();
        }

        private object SortKey(Dictionary<string, object> row)
            => row.TryGetValue(_orderByColumn, out var v) ? v : null;

        private Dictionary<string, object> Project(Dictionary<string, object> row)
        {
            if (_selectColumns == null || _selectColumns.Count == 0) return row;

            var projected = new Dictionary<string, object>(_selectColumns.Count);
            foreach (var column in _selectColumns)
            {
                projected[column] = row.TryGetValue(column, out var v) ? v : null;
            }
            return projected;
        }
    }
}
