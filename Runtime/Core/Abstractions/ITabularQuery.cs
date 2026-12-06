#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AroAro.DataCore
{
    /// <summary>
    /// 表格查询接口 - 提供流式查询 API
    /// </summary>
    public interface ITabularQuery
    {
        #region 过滤条件

        /// <summary>
        /// 添加相等条件。
        /// </summary>
        /// <remarks>
        /// 数值两侧均被强制转换为 <see cref="double"/> 后 <b>精确</b> 比较：存储的 <c>30.0</c>
        /// 匹配查询值 <c>30</c>（int），而 <c>1000</c> <b>不</b> 匹配 <c>1000.00005</c>。
        /// 需要容差匹配请使用 <c>WhereApproxEquals</c>（见 <c>TabularQueryExtensions</c>）。
        /// 完整规则见 <see cref="ValueComparison"/>。
        /// </remarks>
        ITabularQuery WhereEquals(string column, object value);

        /// <summary>
        /// 添加不等条件（<see cref="WhereEquals"/> 的补集，规则相同）。
        /// </summary>
        ITabularQuery WhereNotEquals(string column, object value);

        /// <summary>
        /// 添加大于条件
        /// </summary>
        ITabularQuery WhereGreaterThan(string column, double value);

        /// <summary>
        /// 添加大于等于条件
        /// </summary>
        ITabularQuery WhereGreaterThanOrEqual(string column, double value);

        /// <summary>
        /// 添加小于条件
        /// </summary>
        ITabularQuery WhereLessThan(string column, double value);

        /// <summary>
        /// 添加小于等于条件
        /// </summary>
        ITabularQuery WhereLessThanOrEqual(string column, double value);

        /// <summary>
        /// 添加范围条件
        /// </summary>
        ITabularQuery WhereBetween(string column, double min, double max);

        /// <summary>
        /// 添加包含条件（字符串）
        /// </summary>
        ITabularQuery WhereContains(string column, string value);

        /// <summary>
        /// 添加开头匹配条件（字符串）
        /// </summary>
        ITabularQuery WhereStartsWith(string column, string value);

        /// <summary>
        /// 添加 IN 条件。候选值按 <see cref="WhereEquals"/> 的规则匹配（数值跨类型精确比较）。
        /// </summary>
        ITabularQuery WhereIn<T>(string column, IEnumerable<T> values);

        /// <summary>
        /// 添加缺失值条件 — 匹配缺列、<c>null</c>，以及非有限数值（NaN / ±Infinity）。
        /// 见 <see cref="MissingValue"/>。
        /// </summary>
        ITabularQuery WhereIsNull(string column);

        /// <summary>
        /// 添加非缺失值条件（<see cref="WhereIsNull"/> 的补集）。
        /// </summary>
        ITabularQuery WhereIsNotNull(string column);

        /// <summary>
        /// 使用 <see cref="QueryOp"/> 枚举添加条件。
        /// </summary>
        /// <remarks>
        /// 实现必须处理 <see cref="QueryOp"/> 的 <b>每一个</b> 成员，或者对不支持的成员
        /// 显式抛出 <see cref="NotSupportedException"/> —— 绝不允许静默退化为"不过滤"
        /// 或"零匹配"，那会让调用方拿到一个看不出错的错误答案。
        /// </remarks>
        ITabularQuery Where(string column, QueryOp op, object value);

        #endregion

        #region 排序

        /// <summary>
        /// 按列升序排列
        /// </summary>
        ITabularQuery OrderBy(string column);

        /// <summary>
        /// 按列降序排列
        /// </summary>
        ITabularQuery OrderByDescending(string column);

        /// <summary>
        /// 按列排序（指定方向）
        /// </summary>
        ITabularQuery OrderBy(string column, SortDirection direction)
            => direction == SortDirection.Descending ? OrderByDescending(column) : OrderBy(column);

        #endregion

        #region 分页

        /// <summary>
        /// 跳过指定数量的行
        /// </summary>
        ITabularQuery Skip(int count);

        /// <summary>
        /// 限制返回的行数
        /// </summary>
        ITabularQuery Limit(int count);

        /// <summary>
        /// 分页 — 等价于 <c>Skip((pageNumber - 1) * pageSize).Limit(pageSize)</c>。
        /// </summary>
        /// <param name="pageNumber">
        /// 页码，<b>从 1 开始</b>（1 = 第一页）。传入 &lt; 1 的值会抛出
        /// <see cref="ArgumentOutOfRangeException"/>，而不是静默返回错误的一页。
        /// </param>
        /// <param name="pageSize">每页行数，必须 ≥ 1。</param>
        /// <remarks>
        /// ⚠️ 0.5.0 之前内存后端把页码当作 0-based，LiteDB 后端当作 1-based，
        /// 同一段代码在两个后端上返回不同的数据。现已统一为 <b>1-based</b>。
        /// </remarks>
        ITabularQuery Page(int pageNumber, int pageSize);

        #endregion

        #region 列选择

        /// <summary>
        /// 选择特定列
        /// </summary>
        ITabularQuery Select(params string[] columns);

        #endregion

        #region 执行查询

        /// <summary>
        /// 执行查询并返回 <b>数据集中的行索引</b>（可直接传给 <c>ITabularDataset.GetRow</c>）。
        /// </summary>
        /// <remarks>
        /// 语义与 <see cref="ToDictionaries"/> 完全对齐：应用相同的过滤、排序与分页，
        /// 且 <c>ToRowIndices()[i]</c> 一定是 <c>ToDictionaries()[i]</c> 那一行的数据集索引。
        /// 返回的 <b>不是</b> 结果集内的序号。
        /// </remarks>
        int[] ToRowIndices();

        /// <summary>
        /// 执行查询并返回字典列表（应用过滤、排序、分页与列投影）。
        /// </summary>
        List<Dictionary<string, object>> ToDictionaries();

        /// <summary>
        /// 返回匹配的行数
        /// </summary>
        int Count();

        /// <summary>
        /// 检查是否存在匹配的行
        /// </summary>
        bool Any();

        /// <summary>
        /// 返回第一行或 null
        /// </summary>
        Dictionary<string, object> FirstOrDefault();

        #endregion

        #region 异步执行

        /// <summary>
        /// 异步执行查询并返回字典列表
        /// </summary>
        Task<List<Dictionary<string, object>>> ExecuteAsync(CancellationToken ct = default)
            => AroAro.DataCore.Platform.DataCoreScheduler.Run(() => ToDictionaries(), ct);

        /// <summary>
        /// 异步返回匹配的行数
        /// </summary>
        Task<int> CountAsync(CancellationToken ct = default)
            => AroAro.DataCore.Platform.DataCoreScheduler.Run(() => Count(), ct);

        /// <summary>
        /// 异步返回第一行或 null
        /// </summary>
        Task<Dictionary<string, object>> FirstOrDefaultAsync(CancellationToken ct = default)
            => AroAro.DataCore.Platform.DataCoreScheduler.Run(() => FirstOrDefault(), ct);

        #endregion

        #region 聚合函数

        /// <summary>
        /// 计算数值列的和。缺失值（NaN / ±Infinity / 非数值单元格）被跳过而 <b>不会</b> 传染结果；
        /// 无有限值时返回 0。见 <see cref="MissingValue"/>。
        /// </summary>
        double Sum(string column);

        /// <summary>
        /// 计算数值列的平均值。跳过缺失值；无有限值时返回 0。
        /// </summary>
        double Average(string column);

        /// <summary>
        /// 获取数值列的最大值。跳过缺失值；无有限值时返回 0。
        /// </summary>
        double Max(string column);

        /// <summary>
        /// 获取数值列的最小值。跳过缺失值；无有限值时返回 0。
        /// </summary>
        double Min(string column);

        #endregion
    }

    /// <summary>
    /// 查询操作符。
    /// </summary>
    /// <remarks>
    /// 每个 <see cref="ITabularQuery"/> 实现都必须处理这里的 <b>全部</b> 成员，
    /// 或对不支持的成员显式抛出 <see cref="NotSupportedException"/>。
    /// </remarks>
    public enum QueryOp
    {
        /// <summary>
        /// 等于
        /// </summary>
        Eq = 1,

        /// <summary>
        /// 不等于
        /// </summary>
        Ne = 2,

        /// <summary>
        /// 大于
        /// </summary>
        Gt = 3,

        /// <summary>
        /// 大于等于
        /// </summary>
        Ge = 4,

        /// <summary>
        /// 小于
        /// </summary>
        Lt = 5,

        /// <summary>
        /// 小于等于
        /// </summary>
        Le = 6,

        /// <summary>
        /// 包含（字符串）
        /// </summary>
        Contains = 7,

        /// <summary>
        /// 开头匹配（字符串）
        /// </summary>
        StartsWith = 8,

        /// <summary>
        /// 结尾匹配（字符串）
        /// </summary>
        EndsWith = 9,

        /// <summary>
        /// 缺失值 — <c>null</c> 或非有限数值（NaN / ±Infinity）。忽略 <c>value</c> 参数。
        /// </summary>
        IsNull = 10,

        /// <summary>
        /// 非缺失值。忽略 <c>value</c> 参数。
        /// </summary>
        IsNotNull = 11
    }
}
