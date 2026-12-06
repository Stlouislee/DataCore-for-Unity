#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AroAro.DataCore
{
    /// <summary>
    /// 表格数据集接口 - 提供类似 DataFrame 的操作
    /// </summary>
    /// <remarks>
    /// <para>⚠️ Performance note: All synchronous operations execute on the calling thread. For large
    /// datasets (&gt;10000 rows), prefer the async variants (e.g. <see cref="AddRowsAsync"/>,
    /// <see cref="ExecuteRawAsync"/>, <see cref="ExportToCsvAsync"/>, <see cref="ImportFromCsvAsync"/>)
    /// to avoid blocking the Unity main thread:</para>
    /// <code>
    /// var csv = await dataset.ExportToCsvAsync();
    /// var result = await dataset.ExecuteRawAsync("SELECT * FROM data", Array.Empty&lt;object&gt;());
    /// </code>
    /// </remarks>
    [System.Obsolete("Use DataTable (context.Datasets.CreateTable) and Query instead. See CHANGELOG 0.12.0 migration notes.")]
    public interface ITabularDataset : IDataSet
    {
        #region 属性

        /// <summary>
        /// 行数
        /// </summary>
        int RowCount { get; }

        /// <summary>
        /// 列数
        /// </summary>
        int ColumnCount { get; }

        /// <summary>
        /// 列名集合
        /// </summary>
        IReadOnlyCollection<string> ColumnNames { get; }

        #endregion

        #region 列操作

        /// <summary>
        /// 添加数值列
        /// </summary>
        void AddNumericColumn(string name, double[] data);

        /// <summary>
        /// 添加字符串列
        /// </summary>
        void AddStringColumn(string name, string[] data);

        /// <summary>
        /// 移除列
        /// </summary>
        bool RemoveColumn(string name);

        /// <summary>
        /// 检查列是否存在
        /// </summary>
        bool HasColumn(string name);

        /// <summary>
        /// 获取数值列的 <b>快照</b> 数组。
        /// </summary>
        /// <remarks>
        /// <para><b>Ownership contract:</b> 调用方拥有返回的数组。实现 <b>必须</b> 返回一份拷贝
        /// （或本来就是新构造的数组），修改返回值 <b>不会</b> 影响数据集，反之亦然。
        /// 因此下面这种写法是安全的：</para>
        /// <code>
        /// var v = input.GetNumericColumnRaw("x");
        /// v[0] = 0;                       // 不会写穿到 input
        /// output.AddNumericColumn("x", v); // 也不会与 input 共享存储
        /// </code>
        /// <para>⚠️ 0.5.0 之前内存后端 (<c>TabularData</c>) 返回内部数组本身，而 LiteDB 后端返回新数组 ——
        /// 同一段代码在两个后端上一个会写穿源数据集、一个不会。需要零拷贝的高频路径请改用
        /// <c>TabularData.GetNumericColumnBuffer</c>（仅内存实现提供，且明确标注了别名风险）。</para>
        /// </remarks>
        double[] GetNumericColumnRaw(string name);

        /// <summary>
        /// 获取字符串列数据（快照；缺失单元格为 <c>null</c>）。
        /// </summary>
        string[] GetStringColumn(string name);

        /// <summary>
        /// 获取列类型
        /// </summary>
        ColumnType GetColumnType(string name);

        #endregion

        #region 行操作

        /// <summary>
        /// 添加行。行里出现的新键 <b>必须</b> 被登记为列。
        /// </summary>
        /// <remarks>
        /// ⚠️ 0.5.0 之前 LiteDB 后端不做登记，导致 <see cref="ColumnNames"/> 为空、
        /// <c>Query().ToDictionaries()</c> 返回一串没有任何键的空字典 —— 全程不报错。
        /// </remarks>
        void AddRow(IDictionary<string, object> values);

        /// <summary>
        /// 批量添加行。所有行里出现的新键 <b>必须</b> 被登记为列（同 <see cref="AddRow"/>）。
        /// </summary>
        int AddRows(IEnumerable<IDictionary<string, object>> rows);

        /// <summary>
        /// 更新行
        /// </summary>
        bool UpdateRow(int rowIndex, IDictionary<string, object> values);

        /// <summary>
        /// 删除行
        /// </summary>
        bool DeleteRow(int rowIndex);

        /// <summary>
        /// 获取行数据
        /// </summary>
        Dictionary<string, object> GetRow(int rowIndex);

        /// <summary>
        /// 获取多行数据
        /// </summary>
        IEnumerable<Dictionary<string, object>> GetRows(int startIndex, int count);

        /// <summary>
        /// 清空所有行数据
        /// </summary>
        int Clear();

        /// <summary>
        /// Compact the dataset by removing gaps left by deleted rows and re-indexing.
        /// </summary>
        void Compact();

        #endregion

        #region 查询

        /// <summary>
        /// 创建查询构建器
        /// </summary>
        ITabularQuery Query();

        /// <summary>
        /// 简单过滤查询，返回匹配的数据集行索引。
        /// </summary>
        /// <remarks>
        /// 实现必须支持 <see cref="QueryOp"/> 的全部成员，或显式抛出
        /// <see cref="NotSupportedException"/>；不允许静默返回"全部行"或"零行"。
        /// </remarks>
        int[] Where(string column, QueryOp op, object value);

        #endregion

        #region CSV 导入导出

        /// <summary>
        /// 从 CSV 字符串导入数据。
        /// </summary>
        /// <remarks>
        /// 数值列中空白或无法解析的单元格统一写入 <see cref="double.NaN"/>（不是 0），
        /// 并被所有聚合函数跳过。见 <see cref="MissingValue"/>。
        /// </remarks>
        void ImportFromCsv(string csvContent, bool hasHeader = true, char delimiter = ',');

        /// <summary>
        /// 导出为 CSV 字符串
        /// </summary>
        string ExportToCsv(char delimiter = ',', bool includeHeader = true);

        #endregion

        #region 统计函数

        /// <summary>
        /// 计算数值列的和。
        /// </summary>
        /// <remarks>
        /// 缺失值（<see cref="double.NaN"/> / ±Infinity）被 <b>跳过</b>，不会把整列结果污染成 NaN；
        /// 全列缺失时返回 0。被排除的数量可用 <see cref="CountMissing"/> 查询。
        /// 完整策略见 <see cref="MissingValue"/>。
        /// </remarks>
        double Sum(string column);

        /// <summary>
        /// 计算数值列的平均值（跳过缺失值；无有限值时返回 0）。
        /// </summary>
        double Mean(string column);

        /// <summary>
        /// 获取数值列的最大值（跳过缺失值；无有限值时返回 0）。
        /// </summary>
        double Max(string column);

        /// <summary>
        /// 获取数值列的最小值（跳过缺失值；无有限值时返回 0）。
        /// </summary>
        double Min(string column);

        /// <summary>
        /// 计算数值列的样本标准差（Bessel 校正，跳过缺失值；有限值少于 2 个时返回 0）。
        /// </summary>
        double Std(string column);

        /// <summary>
        /// 统计某列中缺失值的数量 —— 即被上面各聚合函数排除的单元格数量。
        /// </summary>
        /// <remarks>
        /// 数值列统计非有限值（NaN / ±Infinity），字符串列统计 <c>null</c>（空字符串不算缺失）。
        /// 这是"聚合静默跳过缺失值"这一策略的可观测出口：
        /// <code>
        /// var mean = ds.Mean("price");
        /// if (ds.CountMissing("price") > 0)
        ///     Debug.LogWarning($"price 有 {ds.CountMissing("price")} 个空值被排除在均值之外");
        /// </code>
        /// </remarks>
        /// <exception cref="KeyNotFoundException">列不存在</exception>
        int CountMissing(string column);

        #endregion

        #region 索引

        /// <summary>
        /// 为列创建索引以加速查询
        /// </summary>
        void CreateIndex(string columnName);

        #endregion

        #region 原生查询

        /// <summary>
        /// 执行原生 LiteDB SQL-like 命令
        /// </summary>
        /// <param name="sql">SQL-like 查询语句</param>
        /// <param name="args">参数值（@0, @1...）</param>
        /// <returns>执行结果</returns>
        RawResult ExecuteRaw(string sql, params object[] args);

        #endregion

        #region 异步操作

        /// <summary>
        /// 异步添加行
        /// </summary>
        Task AddRowAsync(IDictionary<string, object> values, CancellationToken ct = default);

        /// <summary>
        /// 异步批量添加行
        /// </summary>
        Task<int> AddRowsAsync(IEnumerable<IDictionary<string, object>> rows, CancellationToken ct = default);

        /// <summary>
        /// 异步添加数值列
        /// </summary>
        Task AddNumericColumnAsync(string name, double[] data, CancellationToken ct = default);

        /// <summary>
        /// 异步添加字符串列
        /// </summary>
        Task AddStringColumnAsync(string name, string[] data, CancellationToken ct = default);

        /// <summary>
        /// 异步清空所有行数据
        /// </summary>
        Task<int> ClearAsync(CancellationToken ct = default);

        /// <summary>
        /// 异步执行原生 LiteDB SQL-like 命令（在后台线程运行）
        /// </summary>
        /// <remarks>
        /// <para>⚠️ Performance note: This operation runs on a background thread via Task.Run to avoid
        /// blocking the Unity main thread. Recommended for large datasets where query execution
        /// may take significant time.</para>
        /// </remarks>
        /// <param name="sql">SQL-like 查询语句</param>
        /// <param name="args">参数值（@0, @1...）</param>
        /// <param name="ct">取消令牌</param>
        /// <returns>执行结果</returns>
        Task<RawResult> ExecuteRawAsync(string sql, object[] args, CancellationToken ct = default);

        /// <summary>
        /// 异步导出为 CSV 字符串（在后台线程运行）
        /// </summary>
        /// <remarks>
        /// <para>⚠️ Performance note: This operation runs on a background thread via Task.Run to avoid
        /// blocking the Unity main thread. Recommended for large datasets (&gt;10000 rows) where
        /// CSV serialization may be slow.</para>
        /// </remarks>
        /// <param name="delimiter">分隔符</param>
        /// <param name="includeHeader">是否包含表头</param>
        /// <param name="ct">取消令牌</param>
        /// <returns>CSV 字符串</returns>
        Task<string> ExportToCsvAsync(char delimiter = ',', bool includeHeader = true, CancellationToken ct = default);

        /// <summary>
        /// 异步从 CSV 字符串导入数据（在后台线程运行）
        /// </summary>
        /// <remarks>
        /// <para>⚠️ Performance note: This operation runs on a background thread via Task.Run to avoid
        /// blocking the Unity main thread. Recommended for large CSV files where parsing
        /// may take significant time.</para>
        /// </remarks>
        /// <param name="csvContent">CSV 内容</param>
        /// <param name="hasHeader">是否包含表头</param>
        /// <param name="delimiter">分隔符</param>
        /// <param name="ct">取消令牌</param>
        Task ImportFromCsvAsync(string csvContent, bool hasHeader = true, char delimiter = ',', CancellationToken ct = default);

        #endregion
    }

    /// <summary>
    /// 列类型
    /// </summary>
    public enum ColumnType
    {
        /// <summary>
        /// 数值类型
        /// </summary>
        Numeric = 1,

        /// <summary>
        /// 字符串类型
        /// </summary>
        String = 2,

        /// <summary>
        /// 布尔类型
        /// </summary>
        Boolean = 3,

        /// <summary>
        /// 日期时间类型
        /// </summary>
        DateTime = 4,

        /// <summary>
        /// 未知类型
        /// </summary>
        Unknown = 0
    }
}
