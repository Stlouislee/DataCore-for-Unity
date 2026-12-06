#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AroAro.DataCore.Tabular
{
    /// <summary>
    /// 内存中的表格数据类 - 用于Session内部的DataFrame操作转换
    /// 这是一个轻量级的内存实现，不支持持久化
    /// </summary>
    public class TabularData : ITabularDataset
    {
        private readonly string _name;
        private readonly string _id;
        private readonly List<string> _columnNames = new();
        private readonly Dictionary<string, ColumnType> _columnTypes = new();
        private readonly Dictionary<string, double[]> _numericData = new();
        private readonly Dictionary<string, string[]> _stringData = new();
        private int _rowCount = 0;

        public TabularData(string name)
        {
            _name = name ?? throw new ArgumentNullException(nameof(name));
            _id = Guid.NewGuid().ToString("N");
        }

        #region IDataSet Implementation

        public string Name => _name;
        public DataSetKind Kind => DataSetKind.Tabular;
        public string Id => _id;

        public IDataSet WithName(string newName)
        {
            var copy = new TabularData(newName);
            foreach (var colName in _columnNames)
            {
                var colType = _columnTypes[colName];
                if (colType == ColumnType.Numeric && _numericData.TryGetValue(colName, out var numData))
                {
                    copy.AddNumericColumn(colName, (double[])numData.Clone());
                }
                else if (colType == ColumnType.String && _stringData.TryGetValue(colName, out var strData))
                {
                    copy.AddStringColumn(colName, (string[])strData.Clone());
                }
            }
            return copy;
        }

        #endregion

        #region ITabularDataset Implementation

        public int RowCount => _rowCount;
        public int ColumnCount => _columnNames.Count;
        public IReadOnlyCollection<string> ColumnNames => _columnNames.AsReadOnly();

        /// <summary>
        /// 添加数值列。
        /// </summary>
        /// <remarks>
        /// ⚠️ <b>Ownership:</b> 本实现直接持有传入的数组（不拷贝）。调用方在此之后不应再修改它，
        /// 否则会绕过数据集写入。若数组还要另作他用，请传入 <c>(double[])data.Clone()</c>。
        /// 缺失单元格请填 <see cref="double.NaN"/>（见 <see cref="MissingValue"/>），不要填 0。
        /// </remarks>
        public void AddNumericColumn(string name, double[] data)
        {
            if (string.IsNullOrEmpty(name))
                throw new ArgumentNullException(nameof(name));
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            if (_numericData.ContainsKey(name) || _stringData.ContainsKey(name))
                throw new ArgumentException($"Column '{name}' already exists");

            if (_columnNames.Count > 0 && data.Length != _rowCount)
                throw new ArgumentException($"Row count mismatch: expected {_rowCount}, got {data.Length}");

            _columnNames.Add(name);
            _columnTypes[name] = ColumnType.Numeric;
            _numericData[name] = data;
            _rowCount = data.Length;
        }

        public void AddStringColumn(string name, string[] data)
        {
            if (string.IsNullOrEmpty(name))
                throw new ArgumentNullException(nameof(name));
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            if (_numericData.ContainsKey(name) || _stringData.ContainsKey(name))
                throw new ArgumentException($"Column '{name}' already exists");

            if (_columnNames.Count > 0 && data.Length != _rowCount)
                throw new ArgumentException($"Row count mismatch: expected {_rowCount}, got {data.Length}");

            _columnNames.Add(name);
            _columnTypes[name] = ColumnType.String;
            _stringData[name] = data;
            _rowCount = data.Length;
        }

        public bool RemoveColumn(string name)
        {
            if (!_columnNames.Contains(name))
                return false;

            _columnNames.Remove(name);
            _columnTypes.Remove(name);
            _numericData.Remove(name);
            _stringData.Remove(name);

            if (_columnNames.Count == 0)
                _rowCount = 0;

            return true;
        }

        public bool HasColumn(string name) => _columnNames.Contains(name);

        /// <summary>
        /// 获取数值列的快照数组。调用方拥有返回的数组 —— 修改它 <b>不会</b> 影响本数据集。
        /// </summary>
        /// <remarks>
        /// <para>见 <see cref="ITabularDataset.GetNumericColumnRaw"/> 的 ownership contract。
        /// 需要避免拷贝的高频路径请用 <see cref="GetNumericColumnBuffer"/>（并自行承担别名风险）。</para>
        /// <para>⚠️ 0.5.0 之前此方法返回的是内部数组本身，调用方无意中的写入会直接改掉源数据集，
        /// 而 LiteDB 后端的同名方法返回的是新数组 —— 两个后端行为相反且都不报错。</para>
        /// </remarks>
        public double[] GetNumericColumnRaw(string name)
        {
            return (double[])GetNumericColumnBuffer(name).Clone();
        }

        /// <summary>
        /// 获取数值列的 <b>内部缓冲区</b>（零拷贝）—— 仅供只读、且明确知道自己在做什么的调用方使用。
        /// </summary>
        /// <remarks>
        /// <para>⚠️ <b>Aliasing hazard.</b> 返回的就是本数据集持有的那个数组：</para>
        /// <list type="bullet">
        /// <item><description>写入返回值会 <b>直接修改</b> 本数据集，且不触发任何事件；</description></item>
        /// <item><description>把返回值交给 <c>AddNumericColumn</c> 会让两个数据集共享同一段存储，
        /// 从此一方的修改会渗透到另一方。若要转交所有权，请先 <c>Clone()</c>，或直接改用
        /// <see cref="GetNumericColumnRaw"/>。</description></item>
        /// <item><description>后续对本数据集的 <c>AddRow</c> / <c>DeleteRow</c> 会重新分配数组，
        /// 之前拿到的引用会变成过期快照。</description></item>
        /// </list>
        /// <para>此方法只存在于内存实现上；<see cref="ITabularDataset"/> 不承诺零拷贝访问。</para>
        /// </remarks>
        public double[] GetNumericColumnBuffer(string name)
        {
            if (!_numericData.TryGetValue(name, out var data))
                throw new KeyNotFoundException($"Numeric column '{name}' not found");
            return data;
        }

        public string[] GetStringColumn(string name)
        {
            if (!_stringData.TryGetValue(name, out var data))
                throw new KeyNotFoundException($"String column '{name}' not found");
            return (string[])data.Clone();
        }

        public ColumnType GetColumnType(string name)
        {
            if (!_columnTypes.TryGetValue(name, out var type))
                throw new KeyNotFoundException($"Column '{name}' not found");
            return type;
        }

        /// <summary>
        /// 添加一行。行中出现的新键会被登记为新列，历史行以缺失值回填
        /// （数值列 <see cref="double.NaN"/>，字符串列 <c>null</c>）。
        /// </summary>
        /// <remarks>
        /// 行里没有提供的已有列同样写入缺失值 —— 不再用 <c>0</c> / <c>""</c> 冒充数据，
        /// 因为那会静默污染 <see cref="Sum"/> / <see cref="Average"/>。见 <see cref="MissingValue"/>。
        /// </remarks>
        public void AddRow(IDictionary<string, object> values)
        {
            if (values == null)
                throw new ArgumentNullException(nameof(values));

            // 先登记本行带来的新列（历史行回填缺失值），否则这些键会被静默丢弃。
            foreach (var kvp in values)
            {
                if (string.IsNullOrEmpty(kvp.Key) || _columnTypes.ContainsKey(kvp.Key))
                    continue;
                RegisterColumn(kvp.Key, kvp.Value);
            }

            // Append to every column — O(1) amortized per column
            foreach (var colName in _columnNames)
            {
                values.TryGetValue(colName, out var value);
                var type = _columnTypes[colName];

                if (type == ColumnType.Numeric)
                {
                    var data = _numericData[colName];
                    Array.Resize(ref data, data.Length + 1);
                    data[data.Length - 1] = ToNumericCell(value);
                    _numericData[colName] = data;
                }
                else
                {
                    var data = _stringData[colName];
                    Array.Resize(ref data, data.Length + 1);
                    data[data.Length - 1] = ValueComparison.ToInvariantString(value);
                    _stringData[colName] = data;
                }
            }
            _rowCount++;
        }

        /// <summary>
        /// 批量添加行（语义同 <see cref="AddRow"/>，包括新列登记）。
        /// </summary>
        public int AddRows(IEnumerable<IDictionary<string, object>> rows)
        {
            if (rows == null)
                throw new ArgumentNullException(nameof(rows));

            int count = 0;
            foreach (var row in rows)
            {
                AddRow(row);
                count++;
            }
            return count;
        }

        /// <summary>
        /// 更新行。值里出现的新键会被登记为新列（其余行回填缺失值）。
        /// </summary>
        public bool UpdateRow(int rowIndex, IDictionary<string, object> values)
        {
            if (rowIndex < 0 || rowIndex >= _rowCount)
                return false;
            if (values == null)
                throw new ArgumentNullException(nameof(values));

            foreach (var kvp in values)
            {
                if (string.IsNullOrEmpty(kvp.Key))
                    continue;

                if (!_columnTypes.ContainsKey(kvp.Key))
                {
                    // A value written under an unseen key used to vanish without a trace.
                    RegisterColumn(kvp.Key, kvp.Value);
                    GrowColumnTo(kvp.Key, _rowCount);
                }

                var type = _columnTypes[kvp.Key];
                if (type == ColumnType.Numeric)
                    _numericData[kvp.Key][rowIndex] = ToNumericCell(kvp.Value);
                else
                    _stringData[kvp.Key][rowIndex] = ValueComparison.ToInvariantString(kvp.Value);
            }
            return true;
        }

        /// <summary>
        /// 登记一个新列，并以缺失值回填已有的 <see cref="_rowCount"/> 行。
        /// </summary>
        private void RegisterColumn(string name, object sampleValue)
        {
            _columnNames.Add(name);

            if (sampleValue != null && ValueComparison.IsNumeric(sampleValue))
            {
                _columnTypes[name] = ColumnType.Numeric;
                var data = new double[_rowCount];
                for (int i = 0; i < data.Length; i++) data[i] = MissingValue.Numeric;
                _numericData[name] = data;
            }
            else
            {
                _columnTypes[name] = ColumnType.String;
                _stringData[name] = new string[_rowCount]; // null = missing
            }
        }

        private void GrowColumnTo(string name, int length)
        {
            if (_columnTypes[name] == ColumnType.Numeric)
            {
                var data = _numericData[name];
                int oldLength = data.Length;
                if (oldLength >= length) return;
                Array.Resize(ref data, length);
                for (int i = oldLength; i < length; i++) data[i] = MissingValue.Numeric;
                _numericData[name] = data;
            }
            else
            {
                var data = _stringData[name];
                if (data.Length >= length) return;
                Array.Resize(ref data, length);
                _stringData[name] = data;
            }
        }

        /// <summary>
        /// 把装箱值转换为数值单元格。无法转换的值（含 <c>null</c>）成为
        /// <see cref="double.NaN"/> 缺失标记，而不是抛异常或伪装成 0。
        /// </summary>
        private static double ToNumericCell(object value)
        {
            if (value == null) return MissingValue.Numeric;
            if (ValueComparison.TryToDouble(value, out var d)) return d;
            if (value is bool b) return b ? 1.0 : 0.0;
            if (value is string s &&
                double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return MissingValue.Numeric;
        }

        public bool DeleteRow(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= _rowCount)
                return false;

            int newLen = _rowCount - 1;
            foreach (var colName in _columnNames)
            {
                var type = _columnTypes[colName];
                if (type == ColumnType.Numeric)
                {
                    var data = _numericData[colName];
                    if (rowIndex < newLen)
                        Array.Copy(data, rowIndex + 1, data, rowIndex, newLen - rowIndex);
                    Array.Resize(ref data, newLen);
                    _numericData[colName] = data;
                }
                else
                {
                    var data = _stringData[colName];
                    if (rowIndex < newLen)
                        Array.Copy(data, rowIndex + 1, data, rowIndex, newLen - rowIndex);
                    Array.Resize(ref data, newLen);
                    _stringData[colName] = data;
                }
            }
            _rowCount--;
            return true;
        }

        public Dictionary<string, object> GetRow(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= _rowCount)
                throw new ArgumentOutOfRangeException(nameof(rowIndex));

            var row = new Dictionary<string, object>();
            foreach (var colName in _columnNames)
            {
                var type = _columnTypes[colName];
                if (type == ColumnType.Numeric)
                    row[colName] = _numericData[colName][rowIndex];
                else
                    row[colName] = _stringData[colName][rowIndex];
            }
            return row;
        }

        public IEnumerable<Dictionary<string, object>> GetRows(int startIndex, int count)
        {
            return Enumerable.Range(startIndex, Math.Min(count, _rowCount - startIndex))
                .Select(GetRow);
        }

        public int Clear()
        {
            var count = _rowCount;
            foreach (var colName in _columnNames.ToList())
            {
                if (_numericData.ContainsKey(colName))
                    _numericData[colName] = Array.Empty<double>();
                if (_stringData.ContainsKey(colName))
                    _stringData[colName] = Array.Empty<string>();
            }
            _rowCount = 0;
            return count;
        }

        public ITabularQuery Query()
        {
            return new InMemoryTabularQuery(this);
        }

        public RawResult ExecuteRaw(string sql, params object[] args)
        {
            throw new NotSupportedException("ExecuteRaw is only supported on LiteDB-backed datasets");
        }

        /// <inheritdoc/>
        public double Sum(string columnName) => MissingValue.Sum(GetNumericColumnBuffer(columnName));

        /// <inheritdoc cref="ITabularDataset.Mean"/>
        public double Average(string columnName) => MissingValue.Mean(GetNumericColumnBuffer(columnName));

        /// <inheritdoc/>
        public double Min(string columnName) => MissingValue.Min(GetNumericColumnBuffer(columnName));

        /// <inheritdoc/>
        public double Max(string columnName) => MissingValue.Max(GetNumericColumnBuffer(columnName));

        /// <inheritdoc/>
        public int CountMissing(string columnName)
        {
            if (!_columnTypes.TryGetValue(columnName, out var type))
                throw new KeyNotFoundException($"Column '{columnName}' not found");

            if (type == ColumnType.Numeric)
                return MissingValue.Count(_numericData[columnName]);

            int missing = 0;
            var data = _stringData[columnName];
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] == null) missing++;
            }
            return missing;
        }

        /// <summary>
        /// 从 CSV 字符串导入数据。数值列中空白或无法解析的单元格写入 <see cref="double.NaN"/>
        /// （见 <see cref="MissingValue"/>），并被所有聚合函数跳过。
        /// </summary>
        /// <remarks>
        /// ⚠️ 0.5.0 之前这里把空白单元格写成 <c>0</c>，会静默压低 <see cref="Average"/> 并伪造
        /// <see cref="Min"/> —— 而 LiteDB 后端对同一份 CSV 写的是 NaN。现已统一。
        /// </remarks>
        public void ImportFromCsv(string csvContent, bool hasHeader = true, char delimiter = ',')
        {
            var parsed = AroAro.DataCore.Import.CsvParser.ParseAll(csvContent, delimiter);
            if (parsed.Count == 0) return;

            string[] headers;
            int dataStartIndex;

            if (hasHeader)
            {
                headers = parsed[0].ToArray();
                dataStartIndex = 1;
            }
            else
            {
                headers = Enumerable.Range(0, parsed[0].Count).Select(i => $"Column{i}").ToArray();
                dataStartIndex = 0;
            }

            // Types come from the package-wide policy (see ColumnTypeInference), which replaced a
            // local 70%-of-the-first-100-rows vote that silently turned the dissenting 30% of a
            // column into NaN and sampled only the head, so a trailing totals row or a late "n/a"
            // was invisible to it.
            //
            // This backend is columnar over double[]/string[], so it can only *store* a number or
            // text. A column inferred as Boolean or DateTime is therefore kept as text here rather
            // than reported as a type it cannot round-trip — GetColumnType stays true to storage.
            // The LiteDB backend, which is the persistent one, stores all four natively.
            var isNumeric = new bool[headers.Length];

            for (int i = 0; i < headers.Length; i++)
            {
                ColumnTypeVote vote = ColumnTypeInference.Analyse(
                    new ColumnView(parsed, i, firstRow: dataStartIndex));
                isNumeric[i] = vote.Type == ColumnType.Numeric;

                string note = vote.IsLossy
                    ? vote.DescribeLoss(headers[i])
                    : vote.DescribeSuggestion(headers[i]);
                if (note != null)
                {
                    AroAro.DataCore.Platform.DataCoreLog.Warning($"[DataCore] {note}");
                }
            }

            // Parse all data
            var numericCols = new Dictionary<int, List<double>>();
            var stringCols = new Dictionary<int, List<string>>();

            for (int i = 0; i < headers.Length; i++)
            {
                if (isNumeric[i])
                    numericCols[i] = new List<double>();
                else
                    stringCols[i] = new List<string>();
            }

            for (int row = dataStartIndex; row < parsed.Count; row++)
            {
                var values = parsed[row];
                for (int col = 0; col < headers.Length && col < values.Count; col++)
                {
                    if (isNumeric[col])
                    {
                        // Blank / unparseable numeric cells are missing, not zero.
                        numericCols[col].Add(
                            double.TryParse(values[col], NumberStyles.Any, CultureInfo.InvariantCulture, out var d)
                                ? d
                                : MissingValue.Numeric);
                    }
                    else
                    {
                        stringCols[col].Add(values[col]);
                    }
                }
            }

            // Add columns
            for (int i = 0; i < headers.Length; i++)
            {
                if (isNumeric[i])
                    AddNumericColumn(headers[i], numericCols[i].ToArray());
                else
                    AddStringColumn(headers[i], stringCols[i].ToArray());
            }
        }

        public string ExportToCsv(char delimiter = ',')
        {
            var header = string.Join(delimiter.ToString(), _columnNames.Select(n => EscapeCsvField(n, delimiter)));
            var rows = Enumerable.Range(0, _rowCount).Select(i =>
                string.Join(delimiter.ToString(), _columnNames.Select(colName =>
                    _columnTypes[colName] == ColumnType.Numeric
                        ? _numericData[colName][i].ToString()
                        : EscapeCsvField(_stringData[colName][i], delimiter))));
            return header + Environment.NewLine + string.Join(Environment.NewLine, rows) + Environment.NewLine;
        }

        public string ExportToCsv(char delimiter, bool includeHeader)
        {
            var lines = new List<string>();

            if (includeHeader)
                lines.Add(string.Join(delimiter.ToString(), _columnNames.Select(n => EscapeCsvField(n, delimiter))));

            lines.AddRange(Enumerable.Range(0, _rowCount).Select(i =>
                string.Join(delimiter.ToString(), _columnNames.Select(colName =>
                    _columnTypes[colName] == ColumnType.Numeric
                        ? _numericData[colName][i].ToString()
                        : EscapeCsvField(_stringData[colName][i], delimiter)))));

            return string.Join(Environment.NewLine, lines) + Environment.NewLine;
        }

        private static string EscapeCsvField(string field, char delimiter)
        {
            if (string.IsNullOrEmpty(field)) return "";
            if (field.Contains(delimiter) || field.Contains('"') || field.Contains('\n') || field.Contains('\r'))
                return $"\"{field.Replace("\"", "\"\"")}\"";
            return field;
        }

        /// <inheritdoc/>
        public double Mean(string columnName) => Average(columnName);

        /// <inheritdoc/>
        public double Std(string columnName) => MissingValue.Std(GetNumericColumnBuffer(columnName));

        /// <summary>
        /// 简单过滤查询，返回匹配的行索引。
        /// </summary>
        /// <remarks>
        /// 支持 <see cref="QueryOp"/> 的全部成员；对某个列类型没有意义的组合
        /// （例如在数值列上做 <see cref="QueryOp.Contains"/>）会抛出
        /// <see cref="NotSupportedException"/>，而不是静默返回空数组。
        /// </remarks>
        public int[] Where(string column, QueryOp op, object value)
        {
            if (!_columnNames.Contains(column))
                return Array.Empty<int>();

            var type = _columnTypes[column];

            if (type == ColumnType.Numeric)
            {
                var data = _numericData[column];
                return Enumerable.Range(0, _rowCount)
                    .Where(i => MatchesNumericOp(data[i], op, value, column))
                    .ToArray();
            }
            else
            {
                var data = _stringData[column];
                return Enumerable.Range(0, _rowCount)
                    .Where(i => MatchesStringOp(data[i], op, value, column))
                    .ToArray();
            }
        }

        private static bool MatchesNumericOp(double val, QueryOp op, object value, string column)
        {
            switch (op)
            {
                case QueryOp.IsNull:
                    return MissingValue.IsMissing(val);
                case QueryOp.IsNotNull:
                    return !MissingValue.IsMissing(val);
                case QueryOp.Eq:
                    return ValueComparison.AreEqual(val, value);
                case QueryOp.Ne:
                    return !ValueComparison.AreEqual(val, value);
            }

            switch (op)
            {
                case QueryOp.Gt:
                case QueryOp.Ge:
                case QueryOp.Lt:
                case QueryOp.Le:
                    if (!ValueComparison.TryToDouble(value, out var target))
                        throw new NotSupportedException(
                            $"QueryOp.{op} on numeric column '{column}' requires a numeric value, got '{value ?? "null"}'.");
                    // A missing measurement is neither greater nor smaller than anything.
                    if (MissingValue.IsMissing(val) || MissingValue.IsMissing(target)) return false;
                    return op switch
                    {
                        QueryOp.Gt => val > target,
                        QueryOp.Ge => val >= target,
                        QueryOp.Lt => val < target,
                        _ => val <= target
                    };

                case QueryOp.Contains:
                case QueryOp.StartsWith:
                case QueryOp.EndsWith:
                    throw new NotSupportedException(
                        $"QueryOp.{op} is a string operator and cannot be applied to numeric column '{column}'.");

                default:
                    throw new NotSupportedException($"QueryOp.{op} is not supported by TabularData.Where.");
            }
        }

        private static bool MatchesStringOp(string val, QueryOp op, object value, string column)
        {
            switch (op)
            {
                case QueryOp.IsNull:
                    return val == null;
                case QueryOp.IsNotNull:
                    return val != null;
                case QueryOp.Eq:
                    return ValueComparison.AreEqual(val, value);
                case QueryOp.Ne:
                    return !ValueComparison.AreEqual(val, value);
            }

            var target = ValueComparison.ToInvariantString(value);

            switch (op)
            {
                case QueryOp.Contains:
                    return val != null && target != null && val.Contains(target);
                case QueryOp.StartsWith:
                    return val != null && target != null && val.StartsWith(target, StringComparison.Ordinal);
                case QueryOp.EndsWith:
                    return val != null && target != null && val.EndsWith(target, StringComparison.Ordinal);

                case QueryOp.Gt:
                case QueryOp.Ge:
                case QueryOp.Lt:
                case QueryOp.Le:
                    if (val == null || target == null) return false;
                    int cmp = string.CompareOrdinal(val, target);
                    return op switch
                    {
                        QueryOp.Gt => cmp > 0,
                        QueryOp.Ge => cmp >= 0,
                        QueryOp.Lt => cmp < 0,
                        _ => cmp <= 0
                    };

                default:
                    throw new NotSupportedException($"QueryOp.{op} is not supported by TabularData.Where on string column '{column}'.");
            }
        }

        public void CreateIndex(string columnName)
        {
            // 内存实现中索引不必要，但为了接口兼容提供空实现
            // No-op for in-memory implementation
        }

        public void Compact()
        {
            // In-memory implementation has no gaps — DeleteRow already shifts elements.
            // No-op for interface compatibility.
        }

        #endregion

        #region 异步操作

        public Task AddRowAsync(IDictionary<string, object> values, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            AddRow(values);
            return Task.CompletedTask;
        }

        public Task<int> AddRowsAsync(IEnumerable<IDictionary<string, object>> rows, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(AddRows(rows));
        }

        public Task AddNumericColumnAsync(string name, double[] data, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            AddNumericColumn(name, data);
            return Task.CompletedTask;
        }

        public Task AddStringColumnAsync(string name, string[] data, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            AddStringColumn(name, data);
            return Task.CompletedTask;
        }

        public Task<int> ClearAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Clear());
        }

        /// <summary>
        /// 异步执行原生查询（内存实现，直接委托同步方法）
        /// </summary>
        public Task<RawResult> ExecuteRawAsync(string sql, object[] args, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(ExecuteRaw(sql, args));
        }

        /// <summary>
        /// 异步导出为 CSV（内存实现，直接委托同步方法）
        /// </summary>
        public Task<string> ExportToCsvAsync(char delimiter = ',', bool includeHeader = true, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(ExportToCsv(delimiter, includeHeader));
        }

        /// <summary>
        /// 异步从 CSV 导入（内存实现，直接委托同步方法）
        /// </summary>
        public Task ImportFromCsvAsync(string csvContent, bool hasHeader = true, char delimiter = ',', CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            ImportFromCsv(csvContent, hasHeader, delimiter);
            return Task.CompletedTask;
        }

        #endregion

        /// <summary>
        /// 简单的内存查询实现。
        /// </summary>
        /// <remarks>
        /// 过滤 → 排序 → 分页 → 列投影，与 LiteDB 后端保持完全一致的顺序与语义，
        /// 包括 <c>Page</c> 的 1-based 页码与 <c>ToRowIndices</c> 返回数据集行索引。
        /// </remarks>
        private class InMemoryTabularQuery : ITabularQuery
        {
            private readonly TabularData _source;
            private readonly List<Func<Dictionary<string, object>, bool>> _filters = new();
            private string _orderByColumn;
            private bool _orderDescending;
            private int _skip;
            private int _take = int.MaxValue;
            private List<string> _selectedColumns;

            public InMemoryTabularQuery(TabularData source)
            {
                _source = source;
            }

            // ── 过滤 ──────────────────────────────────────────────

            /// <summary>
            /// 相等条件。数值两侧强制转 <see cref="double"/> 后 <b>精确</b> 比较，
            /// 因此存储的 <c>30.0</c> 能匹配查询值 <c>30</c>（int）。见 <see cref="ValueComparison"/>。
            /// </summary>
            public ITabularQuery WhereEquals(string column, object value)
            {
                _filters.Add(row => row.TryGetValue(column, out var v) && ValueComparison.AreEqual(v, value));
                return this;
            }

            public ITabularQuery WhereNotEquals(string column, object value)
            {
                _filters.Add(row => row.TryGetValue(column, out var v) && !ValueComparison.AreEqual(v, value));
                return this;
            }

            public ITabularQuery WhereGreaterThan(string column, double value)
            {
                _filters.Add(row => TryGetNumber(row, column, out var v) && v > value);
                return this;
            }

            public ITabularQuery WhereGreaterThanOrEqual(string column, double value)
            {
                _filters.Add(row => TryGetNumber(row, column, out var v) && v >= value);
                return this;
            }

            public ITabularQuery WhereLessThan(string column, double value)
            {
                _filters.Add(row => TryGetNumber(row, column, out var v) && v < value);
                return this;
            }

            public ITabularQuery WhereLessThanOrEqual(string column, double value)
            {
                _filters.Add(row => TryGetNumber(row, column, out var v) && v <= value);
                return this;
            }

            public ITabularQuery WhereBetween(string column, double min, double max)
            {
                _filters.Add(row => TryGetNumber(row, column, out var v) && v >= min && v <= max);
                return this;
            }

            public ITabularQuery WhereContains(string column, string value)
            {
                _filters.Add(row => TryGetText(row, column, out var text) && value != null && text.Contains(value));
                return this;
            }

            public ITabularQuery WhereStartsWith(string column, string value)
            {
                _filters.Add(row => TryGetText(row, column, out var text) && value != null
                                    && text.StartsWith(value, StringComparison.Ordinal));
                return this;
            }

            /// <summary>
            /// IN 条件。候选值按 <see cref="ValueComparison"/> 的规则匹配（跨数值类型可比）。
            /// </summary>
            public ITabularQuery WhereIn<T>(string column, IEnumerable<T> values)
            {
                var set = new ValueMatchSet(values?.Cast<object>());
                _filters.Add(row => row.TryGetValue(column, out var v) && set.Contains(v));
                return this;
            }

            /// <summary>
            /// 缺失值条件 — 缺列、<c>null</c>，或非有限数值。见 <see cref="MissingValue"/>。
            /// </summary>
            public ITabularQuery WhereIsNull(string column)
            {
                _filters.Add(row => !row.TryGetValue(column, out var v) || MissingValue.IsMissing(v));
                return this;
            }

            public ITabularQuery WhereIsNotNull(string column)
            {
                _filters.Add(row => row.TryGetValue(column, out var v) && !MissingValue.IsMissing(v));
                return this;
            }

            /// <summary>
            /// 使用 <see cref="QueryOp"/> 添加条件 —— 覆盖枚举的 <b>全部</b> 成员。
            /// </summary>
            /// <remarks>
            /// ⚠️ 0.5.0 之前 <see cref="QueryOp.EndsWith"/> 落到 <c>_ =&gt; this</c> 分支，
            /// 也就是"不加任何过滤"——查询会 <b>返回全表</b> 且不报错。
            /// </remarks>
            public ITabularQuery Where(string column, QueryOp op, object value)
            {
                switch (op)
                {
                    case QueryOp.Eq: return WhereEquals(column, value);
                    case QueryOp.Ne: return WhereNotEquals(column, value);
                    case QueryOp.Gt: return WhereGreaterThan(column, ToComparand(op, value));
                    case QueryOp.Ge: return WhereGreaterThanOrEqual(column, ToComparand(op, value));
                    case QueryOp.Lt: return WhereLessThan(column, ToComparand(op, value));
                    case QueryOp.Le: return WhereLessThanOrEqual(column, ToComparand(op, value));
                    case QueryOp.Contains: return WhereContains(column, ValueComparison.ToInvariantString(value));
                    case QueryOp.StartsWith: return WhereStartsWith(column, ValueComparison.ToInvariantString(value));
                    case QueryOp.EndsWith: return WhereEndsWithInternal(column, ValueComparison.ToInvariantString(value));
                    case QueryOp.IsNull: return WhereIsNull(column);
                    case QueryOp.IsNotNull: return WhereIsNotNull(column);
                    default:
                        throw new NotSupportedException($"QueryOp.{op} is not supported by the in-memory tabular query.");
                }
            }

            private ITabularQuery WhereEndsWithInternal(string column, string value)
            {
                _filters.Add(row => TryGetText(row, column, out var text) && value != null
                                    && text.EndsWith(value, StringComparison.Ordinal));
                return this;
            }

            private static double ToComparand(QueryOp op, object value)
            {
                if (ValueComparison.TryToDouble(value, out var d)) return d;
                throw new NotSupportedException(
                    $"QueryOp.{op} requires a numeric value, got '{value ?? "null"}'.");
            }

            private static bool TryGetNumber(Dictionary<string, object> row, string column, out double result)
            {
                result = 0.0;
                if (!row.TryGetValue(column, out var v)) return false;
                if (!ValueComparison.TryToDouble(v, out result)) return false;
                // Missing measurements never satisfy a relational comparison.
                return !MissingValue.IsMissing(result);
            }

            private static bool TryGetText(Dictionary<string, object> row, string column, out string text)
            {
                text = null;
                if (!row.TryGetValue(column, out var v) || v == null) return false;
                text = ValueComparison.ToInvariantString(v);
                return text != null;
            }

            // ── 排序 / 分页 / 投影 ───────────────────────────────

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
                _take = Math.Max(0, count);
                return this;
            }

            /// <summary>
            /// 分页。<paramref name="pageNumber"/> 从 <b>1</b> 开始 —— 见 <see cref="ITabularQuery.Page"/>。
            /// </summary>
            /// <remarks>
            /// ⚠️ 0.5.0 之前这里是 0-based（<c>skip = pageNumber * pageSize</c>），
            /// 而 LiteDB 后端是 1-based，同一份调用代码在两个后端上错开一整页。
            /// </remarks>
            public ITabularQuery Page(int pageNumber, int pageSize)
            {
                if (pageNumber < 1)
                    throw new ArgumentOutOfRangeException(nameof(pageNumber), pageNumber, "Page numbers are 1-based; the first page is 1.");
                if (pageSize < 1)
                    throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, "Page size must be at least 1.");

                _skip = (pageNumber - 1) * pageSize;
                _take = pageSize;
                return this;
            }

            public ITabularQuery Select(params string[] columns)
            {
                _selectedColumns = columns?.ToList();
                return this;
            }

            // ── 执行 ──────────────────────────────────────────────

            /// <summary>
            /// 返回 <b>数据集行索引</b>，并应用与 <see cref="ToDictionaries"/> 相同的排序与分页。
            /// </summary>
            /// <remarks>
            /// ⚠️ 0.5.0 之前此方法忽略 OrderBy/Skip/Limit，与 <see cref="ToDictionaries"/> 不对齐，
            /// 也与 LiteDB 后端不一致。
            /// </remarks>
            public int[] ToRowIndices()
            {
                var page = BuildPage();
                var indices = new int[page.Count];
                for (int i = 0; i < page.Count; i++) indices[i] = page[i].Index;
                return indices;
            }

            public List<Dictionary<string, object>> ToDictionaries()
            {
                var page = BuildPage();
                var result = new List<Dictionary<string, object>>(page.Count);
                for (int i = 0; i < page.Count; i++) result.Add(Project(page[i].Row));
                return result;
            }

            public int Count() => MatchingRows().Count();

            public bool Any() => MatchingRows().Any();

            public Dictionary<string, object> FirstOrDefault()
            {
                var page = BuildPage();
                return page.Count == 0 ? null : Project(page[0].Row);
            }

            // ── 聚合 ──────────────────────────────────────────────
            // 与两个后端一致：聚合作用于"过滤后"的全部行，不受 Skip/Limit 影响，
            // 并跳过缺失值（见 MissingValue）。

            public double Sum(string column) => MissingValue.Sum(NumericValues(column));

            public double Average(string column) => MissingValue.Mean(NumericValues(column));

            public double Max(string column) => MissingValue.Max(NumericValues(column));

            public double Min(string column) => MissingValue.Min(NumericValues(column));

            // ── 内部 ──────────────────────────────────────────────

            private readonly struct IndexedRow
            {
                public readonly int Index;
                public readonly Dictionary<string, object> Row;

                public IndexedRow(int index, Dictionary<string, object> row)
                {
                    Index = index;
                    Row = row;
                }
            }

            private IEnumerable<Dictionary<string, object>> MatchingRows()
            {
                for (int i = 0; i < _source.RowCount; i++)
                {
                    var row = _source.GetRow(i);
                    if (Matches(row)) yield return row;
                }
            }

            private IEnumerable<double> NumericValues(string column)
            {
                foreach (var row in MatchingRows())
                {
                    if (!row.TryGetValue(column, out var v)) continue;
                    yield return ValueComparison.TryToDouble(v, out var d) ? d : MissingValue.Numeric;
                }
            }

            private bool Matches(Dictionary<string, object> row)
            {
                for (int i = 0; i < _filters.Count; i++)
                {
                    if (!_filters[i](row)) return false;
                }
                return true;
            }

            /// <summary>
            /// 过滤 → 排序 → 分页，返回带数据集索引的行，供 ToRowIndices / ToDictionaries 共用，
            /// 保证两者逐项对齐。
            /// </summary>
            private List<IndexedRow> BuildPage()
            {
                var matched = new List<IndexedRow>();
                for (int i = 0; i < _source.RowCount; i++)
                {
                    var row = _source.GetRow(i);
                    if (Matches(row)) matched.Add(new IndexedRow(i, row));
                }

                IEnumerable<IndexedRow> ordered = matched;
                if (!string.IsNullOrEmpty(_orderByColumn))
                {
                    ordered = _orderDescending
                        ? matched.OrderByDescending(x => SortKey(x.Row), ValueComparison.Comparer)
                        : matched.OrderBy(x => SortKey(x.Row), ValueComparison.Comparer);
                }

                return ordered.Skip(_skip).Take(_take).ToList();
            }

            private object SortKey(Dictionary<string, object> row)
                => row.TryGetValue(_orderByColumn, out var v) ? v : null;

            private Dictionary<string, object> Project(Dictionary<string, object> row)
            {
                if (_selectedColumns == null || _selectedColumns.Count == 0) return row;

                var projected = new Dictionary<string, object>(_selectedColumns.Count);
                foreach (var column in _selectedColumns)
                {
                    projected[column] = row.TryGetValue(column, out var v) ? v : null;
                }
                return projected;
            }
        }
    }
}
