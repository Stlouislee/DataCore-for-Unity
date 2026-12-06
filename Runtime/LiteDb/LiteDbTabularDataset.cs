#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Events;
using AroAro.DataCore.Query;
using LiteDB;

namespace AroAro.DataCore.LiteDb
{
    /// <summary>
    /// LiteDB 表格数据集实现
    /// </summary>
    public sealed class LiteDbTabularDataset
        : ITabularDataset, IFlushable, IAggregatePushdown, ITypedColumnWriter, ISemanticTypeStore,
          AroAro.DataCore.Query.IColumnStatisticsSource
    {
        private readonly LiteDatabase _database;
        private readonly TabularMetadata _metadata;
        private readonly ILiteCollection<TabularRow> _rows;
        private readonly string _collectionName;
        private readonly object _lock = new object();
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private bool _disposed;
        private bool _needsCompaction;
        private int _pendingMetadataUpdates;
        private const int MetadataUpdateBatchSize = 10; // Reduced from 100 to minimize crash-time data loss (fix #77)
        private AroAro.DataCore.Platform.IDataTimer _idleFlushTimer;
        private const int IdleFlushDelayMs = 2000; // Auto-flush after 2 seconds of inactivity

        internal LiteDbTabularDataset(LiteDatabase database, TabularMetadata metadata)
        {
            _database = database ?? throw new ArgumentNullException(nameof(database));
            _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
            _collectionName = $"tabular_{metadata.Id}";
            _rows = _database.GetCollection<TabularRow>(_collectionName);
            _rows.EnsureIndex(r => r.RowIndex, true);
            _idleFlushTimer = AroAro.DataCore.Platform.DataCoreScheduler.CreateTimer(FlushMetadata);
            RegisterLifecycleCallbacks();
        }

        /// <summary>
        /// Check if the database is still accessible
        /// </summary>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(LiteDbTabularDataset), $"Tabular dataset '{_metadata.Name}' has been disposed");
        }

        /// <summary>
        /// Mark this dataset as disposed (called by parent store)
        /// </summary>
        internal void MarkDisposed()
        {
            _disposed = true;
            _idleFlushTimer?.Dispose();
            _idleFlushTimer = null;
            UnregisterLifecycleCallbacks();
        }

        /// <summary>
        /// Force flush any pending metadata updates
        /// </summary>
        public void FlushMetadata()
        {
            lock (_lock)
            {
                if (_pendingMetadataUpdates > 0)
                {
                    ForceUpdateMetadata();
                    _pendingMetadataUpdates = 0;
                }
            }
        }

        #region IDataSet 实现

        public string Name => _metadata.Name;
        public DataSetKind Kind => DataSetKind.Tabular;
        public string Id => _metadata.DatasetId;

        public IDataSet WithName(string name)
        {
            throw new NotSupportedException("Use IDataStore.CreateTabular and copy data instead");
        }

        #endregion

        #region ITabularDataset 实现

        public int RowCount
        {
            get
            {
                ThrowIfDisposed();
                return _metadata.RowCount;
            }
        }
        
        public int ColumnCount
        {
            get
            {
                ThrowIfDisposed();
                return _metadata.Columns.Count;
            }
        }
        
        public IReadOnlyCollection<string> ColumnNames
        {
            get
            {
                ThrowIfDisposed();
                return _metadata.Columns.Select(c => c.Name).ToList().AsReadOnly();
            }
        }

        #endregion

        #region 列操作

        public void AddNumericColumn(string name, double[] data)
        {
            ThrowIfDisposed();
            
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Column name is required", nameof(name));
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            lock (_lock)
            {
                ValidateColumnLength(data.Length);
                EnsureColumn(name, "Numeric");

                if (_metadata.RowCount == 0)
                {
                    // 批量创建行 - 使用 InsertBulk 提速并保证事务安全性
                    var newRows = new List<TabularRow>(data.Length);
                    for (int i = 0; i < data.Length; i++)
                    {
                        var row = new TabularRow 
                        { 
                            RowIndex = i, 
                            Data = new BsonDocument { { name, new BsonValue(data[i]) } } 
                        };
                        newRows.Add(row);
                    }
                    _rows.InsertBulk(newRows);
                    _metadata.RowCount = data.Length;
                }
                else
                {
                    // 更新现有行
                    var existingRows = _rows.FindAll().OrderBy(r => r.RowIndex).ToList();
                    int touched = Math.Min(existingRows.Count, data.Length);
                    for (int i = 0; i < touched; i++)
                    {
                        existingRows[i].Data[name] = new BsonValue(data[i]);
                    }

                    UpdateRowsBatched(existingRows, touched);
                }

                ForceUpdateMetadata(); // Force update after bulk operation
            }
            DataCoreEventManager.RaiseDatasetModified(this, "AddNumericColumn", name);
        }

        public void AddStringColumn(string name, string[] data)
        {
            ThrowIfDisposed();
            
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Column name is required", nameof(name));
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            lock (_lock)
            {
                ValidateColumnLength(data.Length);
                EnsureColumn(name, "String");

                if (_metadata.RowCount == 0)
                {
                    // 批量创建行 - 使用 InsertBulk
                    var newRows = new List<TabularRow>(data.Length);
                    for (int i = 0; i < data.Length; i++)
                    {
                        var row = new TabularRow 
                        { 
                            RowIndex = i, 
                            Data = new BsonDocument { { name, new BsonValue(data[i]) } } 
                        };
                        newRows.Add(row);
                    }
                    _rows.InsertBulk(newRows);
                    _metadata.RowCount = data.Length;
                }
                else
                {
                    var existingRows = _rows.FindAll().OrderBy(r => r.RowIndex).ToList();
                    int touched = Math.Min(existingRows.Count, data.Length);
                    for (int i = 0; i < touched; i++)
                    {
                        existingRows[i].Data[name] = new BsonValue(data[i]);
                    }

                    UpdateRowsBatched(existingRows, touched);
                }

                ForceUpdateMetadata(); // Force update after bulk operation
            }
            DataCoreEventManager.RaiseDatasetModified(this, "AddStringColumn", name);
        }

        /// <summary>
        /// Stores a column of any supported type. See <see cref="ITypedColumnWriter"/>.
        /// </summary>
        /// <remarks>
        /// Mirrors <see cref="AddStringColumn"/>, differing only in the BSON kind written per cell.
        /// A missing value is stored as null for booleans and dates — there is no in-band sentinel
        /// for those the way NaN serves numbers — and defaulting to <c>false</c> or a zero date
        /// would be a value the data never claimed.
        /// </remarks>
        public bool TryAddTypedColumn(string name, ColumnType type, IReadOnlyList<object> values)
        {
            ThrowIfDisposed();

            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Column name is required", nameof(name));
            if (values == null)
                throw new ArgumentNullException(nameof(values));

            if (type != ColumnType.Numeric && type != ColumnType.String
                && type != ColumnType.Boolean && type != ColumnType.DateTime)
            {
                return false;
            }

            lock (_lock)
            {
                ValidateColumnLength(values.Count);
                EnsureColumn(name, type.ToString());

                if (_metadata.RowCount == 0)
                {
                    var newRows = new List<TabularRow>(values.Count);
                    for (int i = 0; i < values.Count; i++)
                    {
                        newRows.Add(new TabularRow
                        {
                            RowIndex = i,
                            Data = new BsonDocument { { name, ToTypedBson(values[i], type) } }
                        });
                    }
                    _rows.InsertBulk(newRows);
                    _metadata.RowCount = values.Count;
                }
                else
                {
                    var existingRows = _rows.FindAll().OrderBy(r => r.RowIndex).ToList();
                    int touched = Math.Min(existingRows.Count, values.Count);
                    for (int i = 0; i < touched; i++)
                    {
                        existingRows[i].Data[name] = ToTypedBson(values[i], type);
                    }

                    UpdateRowsBatched(existingRows, touched);
                }

                ForceUpdateMetadata();
            }

            DataCoreEventManager.RaiseDatasetModified(this, "AddTypedColumn", name);
            return true;
        }

        /// <summary>
        /// Writes back the first <paramref name="count"/> rows in one operation.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Adding a column to an existing dataset means rewriting every row, because the rows are
        /// documents and the new field lives inside each one. This used to issue one
        /// <c>Update</c> per row, and a note in the code claimed LiteDB had no bulk update — it does,
        /// via the <c>IEnumerable</c> overload, and the difference is not merely speed.
        /// </para>
        /// <para>
        /// Each individual <c>Update</c> commits its own transaction and attempts a WAL checkpoint.
        /// Several hundred of them, repeated across successive column additions, drove LiteDB into
        /// <c>ReadFull must read PAGE_SIZE bytes</c> and left the store disposed — so adding a third
        /// calculated column to a three-hundred-row table destroyed the database. One operation for
        /// the whole batch, followed by an explicit checkpoint to drain the log rather than letting
        /// pressure carry into the next column, is what keeps that from happening.
        /// </para>
        /// <para>
        /// This is a mitigation, not a cure. The underlying problem is that a row-oriented store
        /// makes add-column an O(rows) rewrite at all; in SQL it is an <c>ALTER TABLE</c> and an
        /// <c>UPDATE</c>. That remains the reason to move this backend.
        /// </para>
        /// </remarks>
        void UpdateRowsBatched(List<TabularRow> rows, int count)
        {
            if (rows == null || count <= 0)
            {
                return;
            }

            // Update(IEnumerable) is one transaction for the batch. Slicing rather than passing the
            // whole list matters when the incoming data is shorter than the table: rows past the end
            // were never touched and must not be rewritten.
            _rows.Update(count == rows.Count ? rows : rows.GetRange(0, count));

            // Fold the write-ahead log into the data file now. Without this the log keeps growing
            // across column additions, and it is that accumulation — not any single batch — that
            // corrupted the store.
            try
            {
                _database?.Checkpoint();
            }
            catch (Exception ex)
            {
                // A failed checkpoint is not a failed write: the data is committed either way, and
                // the log will be folded in on the next attempt or on open. Worth knowing about,
                // never worth losing the column over.
                AroAro.DataCore.Platform.DataCoreLog.Warning(
                    $"[DataCore] Checkpoint after writing a column failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Computes a categorical column's statistics in the engine. See
        /// <see cref="AroAro.DataCore.Query.IColumnStatisticsSource"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Answers only for non-numeric columns, and declines otherwise. That is not a shortcut —
        /// it is where the win actually is. A filter panel's checklist is a categorical control, so
        /// grouping in the engine is exactly the case that was costing a full column scan every time
        /// a field was tapped. A numeric column already has an unboxed <c>double[]</c> accessor and
        /// needs a mean, which this backend cannot push down, so the in-memory path is both cheaper
        /// and more complete for it.
        /// </para>
        /// <para>
        /// Declining returns <c>null</c> rather than a partial answer, as the interface requires: a
        /// caller cannot tell a real zero from an unimplemented one.
        /// </para>
        /// </remarks>
        public AroAro.DataCore.Query.ColumnStatistics TryDescribeColumn(string column, int maxLevels)
        {
            ThrowIfDisposed();

            if (!HasColumn(column))
            {
                return null;
            }

            ColumnType type = GetColumnType(column);
            if (type == ColumnType.Numeric || type == ColumnType.Unknown)
            {
                return null;
            }

            try
            {
                // One plain grouping key plus Count is precisely the shape CanPushDownAggregate
                // accepts, so this runs in the engine rather than materialising the column.
                var keys = new[] { AroAro.DataCore.Query.GroupKey.Of(column, column) };
                var measures = new[]
                {
                    new AroAro.DataCore.Query.AggregateSpec(AroAro.DataCore.Query.AggregateFunc.Count, null, "n")
                };

                List<Dictionary<string, object>> groups =
                    AroAro.DataCore.Query.TabularAggregateExtensions.Aggregate(this, keys, measures).ToDictionaries();

                if (groups == null)
                {
                    return null;
                }

                var levels = new List<AroAro.DataCore.Query.ColumnLevel>(groups.Count);
                int missing = 0;
                int present = 0;

                foreach (Dictionary<string, object> group in groups)
                {
                    group.TryGetValue(column, out object key);
                    group.TryGetValue("n", out object countValue);

                    int count = countValue == null
                        ? 0
                        : (int)Math.Round(Convert.ToDouble(
                            countValue, System.Globalization.CultureInfo.InvariantCulture));

                    string text = FormatGroupKey(key, type);

                    // A group of absent values is a real group to the engine and missing data to a
                    // reader. Counted as missing rather than listed as a level called "", which a
                    // checklist would otherwise offer as something to filter on.
                    if (ColumnTypeInference.IsMissing(text))
                    {
                        missing += count;
                        continue;
                    }

                    present += count;
                    levels.Add(new AroAro.DataCore.Query.ColumnLevel(text, count));
                }

                // Past the ceiling a list is not a usable control, and the exact distinct count
                // changes no decision — so it is reported as unknown rather than as a number that
                // invites a caller to draw it.
                bool complete = levels.Count <= maxLevels;
                if (!complete)
                {
                    levels.Clear();
                }
                else
                {
                    levels.Sort((a, b) =>
                    {
                        int byCount = b.Count.CompareTo(a.Count);
                        return byCount != 0
                            ? byCount
                            : string.Compare(a.Value, b.Value, StringComparison.Ordinal);
                    });
                }

                SemanticDetection semantics = SemanticTypeRegistry.Detect(
                    column, type, null, null, complete ? levels.Count : (int?)null);

                return new AroAro.DataCore.Query.ColumnStatistics(
                    column, type, missing + present, missing,
                    complete ? levels.Count : -1, levels, complete,
                    null, null, null, isExact: true, semantics);
            }
            catch (Exception ex)
            {
                // Declining on failure keeps the caller working: it falls back to the in-memory
                // path and gets a correct answer more slowly, which beats an exception from an
                // optimisation.
                AroAro.DataCore.Platform.DataCoreLog.Warning(
                    $"[DataCore] Engine-side statistics for '{column}' failed, "
                    + $"falling back to a scan: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Renders a grouping key the same way the in-memory statistics path does.
        /// </summary>
        /// <remarks>
        /// The two must agree, or the same column would produce different level labels depending on
        /// which path answered — and a filter built against one set would silently match nothing
        /// through the other.
        /// </remarks>
        static string FormatGroupKey(object key, ColumnType type)
        {
            if (key == null)
            {
                return null;
            }

            var invariant = System.Globalization.CultureInfo.InvariantCulture;

            if (type == ColumnType.DateTime && key is DateTime dt)
            {
                return dt.TimeOfDay == TimeSpan.Zero
                    ? dt.ToString("yyyy-MM-dd", invariant)
                    : dt.ToString("yyyy-MM-dd HH:mm:ss", invariant);
            }

            if (key is bool b)
            {
                return b ? "true" : "false";
            }

            return Convert.ToString(key, invariant);
        }

        /// <summary>
        /// Records what a user said a column means. See <see cref="ISemanticTypeStore"/>.
        /// </summary>
        public bool SetColumnSemantic(string column, SemanticType semantic)
        {
            ThrowIfDisposed();

            lock (_lock)
            {
                var meta = _metadata.Columns.FirstOrDefault(c => c.Name == column);
                if (meta == null)
                {
                    return false;
                }

                // Unknown clears the override rather than storing "Unknown", so a cleared column is
                // indistinguishable from one that never had an override — which is what the caller
                // means by clearing it.
                meta.Semantic = semantic == SemanticType.Unknown ? null : semantic.ToString();
                ForceUpdateMetadata();
            }

            DataCoreEventManager.RaiseDatasetModified(this, "SetColumnSemantic", column);
            return true;
        }

        /// <inheritdoc/>
        public bool TryGetColumnSemantic(string column, out SemanticType semantic)
        {
            ThrowIfDisposed();
            semantic = SemanticType.Unknown;

            lock (_lock)
            {
                var meta = _metadata.Columns.FirstOrDefault(c => c.Name == column);
                if (meta == null || string.IsNullOrEmpty(meta.Semantic))
                {
                    return false;
                }

                // An unparseable name means the document was written by a build that knew a semantic
                // type this one does not. Treated as absent so detection takes over, rather than
                // throwing — a stored value from the future should not make a dataset unopenable.
                return Enum.TryParse(meta.Semantic, out semantic);
            }
        }

        /// <summary>Converts one cell to the BSON kind its column's type calls for.</summary>
        static BsonValue ToTypedBson(object value, ColumnType type)
        {
            switch (type)
            {
                case ColumnType.Numeric:
                    return value is double d
                        ? new BsonValue(d)
                        : new BsonValue(MissingValue.Numeric);

                case ColumnType.Boolean:
                    return value is bool b ? new BsonValue(b) : BsonValue.Null;

                case ColumnType.DateTime:
                    return value is DateTime dt ? new BsonValue(dt) : BsonValue.Null;

                default:
                    return new BsonValue(value as string ?? string.Empty);
            }
        }

        public bool RemoveColumn(string name)
        {
            ThrowIfDisposed();

            bool removed;
            lock (_lock)
            {
                var col = _metadata.Columns.FirstOrDefault(c => c.Name == name);
                if (col == null) return false;

                _metadata.Columns.Remove(col);

                foreach (var row in _rows.FindAll())
                {
                    row.Data.Remove(name);
                    _rows.Update(row);
                }

                ForceUpdateMetadata();
                removed = true;
            }
            DataCoreEventManager.RaiseDatasetModified(this, "RemoveColumn", name);
            return removed;
        }

        public bool HasColumn(string name)
        {
            ThrowIfDisposed();
            return _metadata.Columns.Any(c => c.Name == name);
        }

        /// <summary>
        /// 获取数值列的快照数组。调用方拥有返回的数组，修改它不会影响数据集。
        /// 缺失/非数值单元格为 <see cref="double.NaN"/>（见 <see cref="MissingValue"/>）。
        /// </summary>
        public double[] GetNumericColumnRaw(string name)
        {
            ThrowIfDisposed();
            if (!HasColumn(name))
                throw new KeyNotFoundException($"Column '{name}' not found");

            double[] data;
            lock (_lock)
            {
                EnsureCompacted();
                data = _rows.FindAll().OrderBy(r => r.RowIndex)
                    .Select(r => r.Data.TryGetValue(name, out var v) && v.IsNumber ? v.AsDouble : MissingValue.Numeric)
                    .ToArray();
            }

            return data;
        }

        public string[] GetStringColumn(string name)
        {
            ThrowIfDisposed();
            
            if (!HasColumn(name))
                throw new KeyNotFoundException($"Column '{name}' not found");

            string[] data;
            lock (_lock)
            {
                EnsureCompacted();
                data = _rows.FindAll().OrderBy(r => r.RowIndex)
                    .Select(r => r.Data.TryGetValue(name, out var v) && !v.IsNull ? v.AsString : null)
                    .ToArray();
            }

            return data;
        }

        public ColumnType GetColumnType(string name)
        {
            ThrowIfDisposed();
            
            var col = _metadata.Columns.FirstOrDefault(c => c.Name == name);
            if (col == null) return ColumnType.Unknown;

            return col.Type switch
            {
                "Numeric" => ColumnType.Numeric,
                "String" => ColumnType.String,
                "Boolean" => ColumnType.Boolean,
                "DateTime" => ColumnType.DateTime,
                _ => ColumnType.Unknown
            };
        }

        #endregion

        #region 行操作

        /// <summary>
        /// 添加一行。行中出现的新列会自动登记到 schema 中（类型由值推断）。
        /// </summary>
        /// <remarks>
        /// 列登记是必需的：<see cref="ColumnNames"/> / <see cref="ColumnCount"/> 以及
        /// <c>ITabularQuery.ToDictionaries()</c> 的投影都基于 schema，未登记的列会导致查询
        /// 返回空字典而 <b>不报任何错</b>。
        /// </remarks>
        public void AddRow(IDictionary<string, object> values)
        {
            ThrowIfDisposed();

            if (values == null)
                throw new ArgumentNullException(nameof(values));

            lock (_lock)
            {
                EnsureColumnsFrom(values);

                var row = new TabularRow
                {
                    RowIndex = _metadata.RowCount,
                    Data = BsonValueConverter.ToBsonDocument(values)
                };

                _rows.Insert(row);
                _metadata.RowCount++;
                UpdateMetadata();
            }
            DataCoreEventManager.RaiseDatasetModified(this, "AddRow");
        }

        /// <summary>
        /// 批量添加行。所有行中出现的新列会自动登记到 schema 中（类型由值推断）。
        /// </summary>
        public int AddRows(IEnumerable<IDictionary<string, object>> rows)
        {
            ThrowIfDisposed();

            if (rows == null)
                throw new ArgumentNullException(nameof(rows));

            int count;
            lock (_lock)
            {
                count = 0;
                int startIndex = _metadata.RowCount;

                // Materialize once: the sequence is walked twice (schema registration + insert)
                // and may be a lazily-evaluated LINQ query.
                var materialized = rows as IList<IDictionary<string, object>> ?? rows.ToList();

                foreach (var values in materialized)
                    EnsureColumnsFrom(values);

                var rowDocs = new List<TabularRow>(materialized.Count);
                for (int i = 0; i < materialized.Count; i++)
                {
                    rowDocs.Add(new TabularRow
                    {
                        RowIndex = startIndex + i,
                        Data = BsonValueConverter.ToBsonDocument(materialized[i])
                    });
                }

                if (rowDocs.Count > 0)
                {
                    _rows.InsertBulk(rowDocs);
                    _metadata.RowCount += rowDocs.Count;
                    count = rowDocs.Count;
                    ForceUpdateMetadata(); // Force update after bulk operation
                }
                else
                {
                    // Columns may still have been registered by an all-empty batch.
                    ForceUpdateMetadata();
                }
            }
            if (count > 0)
                DataCoreEventManager.RaiseDatasetModified(this, "AddRows", count);
            return count;
        }

        public bool UpdateRow(int rowIndex, IDictionary<string, object> values)
        {
            ThrowIfDisposed();
            
            if (rowIndex < 0 || rowIndex >= _metadata.RowCount)
                throw new ArgumentOutOfRangeException(nameof(rowIndex));

            bool updated;
            lock (_lock)
            {
                EnsureCompacted();
                var row = _rows.FindOne(r => r.RowIndex == rowIndex);
                if (row == null) { updated = false; }
                else
                {
                    // A value written under a previously unseen key must register a column,
                    // otherwise it is invisible to ColumnNames and every query projection.
                    EnsureColumnsFrom(values);

                    foreach (var kv in values)
                    {
                        row.Data[kv.Key] = BsonValueConverter.ToBsonValue(kv.Value);
                    }
                    _rows.Update(row);
                    UpdateMetadata();
                    updated = true;
                }
            }
            if (updated)
                DataCoreEventManager.RaiseDatasetModified(this, "UpdateRow", rowIndex);
            return updated;
        }

        public bool DeleteRow(int rowIndex)
        {
            ThrowIfDisposed();
            
            if (rowIndex < 0 || rowIndex >= _metadata.RowCount)
                throw new ArgumentOutOfRangeException(nameof(rowIndex));

            bool deleted;
            lock (_lock)
            {
                // Compact first if there are gaps from previous deletes,
                // so we can find the correct row by its logical index
                if (_needsCompaction)
                    CompactInternal();

                var row = _rows.FindOne(r => r.RowIndex == rowIndex);
                if (row == null) { deleted = false; }
                else
                {
                    _rows.Delete(row.Id);
                    _metadata.RowCount--;
                    _needsCompaction = true;
                    ForceUpdateMetadata();
                    deleted = true;
                }
            }
            if (deleted)
                DataCoreEventManager.RaiseDatasetModified(this, "DeleteRow", rowIndex);
            return deleted;
        }

        public Dictionary<string, object> GetRow(int rowIndex)
        {
            ThrowIfDisposed();
            
            if (rowIndex < 0 || rowIndex >= _metadata.RowCount)
                throw new ArgumentOutOfRangeException(nameof(rowIndex));

            TabularRow row;
            lock (_lock)
            {
                EnsureCompacted();
                row = _rows.FindOne(r => r.RowIndex == rowIndex);
            }
            if (row == null) return null;

            var result = new Dictionary<string, object>();
            foreach (var kv in row.Data)
            {
                result[kv.Key] = BsonValueConverter.FromBsonValue(kv.Value);
            }
            return result;
        }

        public IEnumerable<Dictionary<string, object>> GetRows(int startIndex, int count)
        {
            ThrowIfDisposed();
            
            List<TabularRow> rows;
            lock (_lock)
            {
                EnsureCompacted();
                rows = _rows.Find(r => r.RowIndex >= startIndex && r.RowIndex < startIndex + count)
                    .OrderBy(r => r.RowIndex)
                    .ToList();
            }

            foreach (var row in rows)
            {
                var result = new Dictionary<string, object>();
                foreach (var kv in row.Data)
                {
                    result[kv.Key] = BsonValueConverter.FromBsonValue(kv.Value);
                }
                yield return result;
            }
        }

        public int Clear()
        {
            ThrowIfDisposed();
            
            int count;
            lock (_lock)
            {
                count = _metadata.RowCount;
                _rows.DeleteAll();
                _metadata.RowCount = 0;
                ForceUpdateMetadata();
            }
            DataCoreEventManager.RaiseDatasetModified(this, "Clear");
            return count;
        }

        #endregion

        #region 查询

        public ITabularQuery Query()
        {
            ThrowIfDisposed();
            return new LiteDbTabularQuery(this);
        }

        public int[] Where(string column, QueryOp op, object value)
        {
            ThrowIfDisposed();
            return Query().Where(column, op, value).ToRowIndices();
        }

        public RawResult ExecuteRaw(string sql, params object[] args)
        {
            ThrowIfDisposed();
            AroAro.DataCore.Platform.RawQueryPolicy.Demand();
            
            if (string.IsNullOrWhiteSpace(sql))
                throw new ArgumentException("SQL query cannot be null or empty", nameof(sql));
            
            // Raw SQL may insert, update or delete rows without going through the metadata path,
            // so no verdict about what a column contains survives it.
            InvalidateColumnFacts();

            try
            {
                // 转换参数为 BsonValue 数组
                var bsonArgs = args?.Select(arg => BsonValueConverter.ToBsonValue(arg)).ToArray() ?? Array.Empty<BsonValue>();
                
                // 执行原生查询
                using var reader = _database.Execute(sql, bsonArgs);
                
                // 检查是否有数据
                if (!reader.HasValues)
                {
                    return new RawResult();
                }
                
                // 读取第一行以确定结果类型
                if (reader.Read())
                {
                    var firstValue = reader.Current;
                    
                    // 如果是文档（SELECT 返回的行）
                    if (firstValue.IsDocument)
                    {
                        var rows = new List<Dictionary<string, object>>();
                        var columnNames = new HashSet<string>();
                        
                        // 收集第一行
                        var firstRow = BsonValueConverter.FromBsonDocument(firstValue.AsDocument);
                        rows.Add(firstRow);
                        foreach (var key in firstRow.Keys)
                        {
                            columnNames.Add(key);
                        }
                        
                        // 收集剩余行
                        while (reader.Read())
                        {
                            var row = BsonValueConverter.FromBsonDocument(reader.Current.AsDocument);
                            rows.Add(row);
                            foreach (var key in row.Keys)
                            {
                                columnNames.Add(key);
                            }
                        }
                        
                        // 创建内存 TabularData
                        var resultDataset = new Tabular.TabularData($"raw_query_result_{Guid.NewGuid():N}");
                        
                        // 添加列和数据
                        foreach (var columnName in columnNames)
                        {
                            var columnData = rows.Select(row => row.TryGetValue(columnName, out var value) ? value : null).ToArray();
                            
                            // 尝试推断列类型
                            if (columnData.All(v => v is double || v is int || v is long || v is float))
                            {
                                var numericData = columnData.Select(v => Convert.ToDouble(v)).ToArray();
                                resultDataset.AddNumericColumn(columnName, numericData);
                            }
                            else
                            {
                                var stringData = columnData.Select(v => v?.ToString() ?? "").ToArray();
                                resultDataset.AddStringColumn(columnName, stringData);
                            }
                        }
                        
                        return new RawResult(resultDataset);
                    }
                    else
                    {
                        // 标量结果（COUNT/UPDATE/DELETE）
                        return new RawResult(ConvertBsonToDataValue(firstValue));
                    }
                }
                
                return new RawResult();
            }
            catch (LiteException ex)
            {
                throw new DataCoreRawQueryException(sql, args, ex.Message, ex);
            }
            catch (Exception ex)
            {
                throw new DataCoreRawQueryException(sql, args, $"Unexpected error: {ex.Message}", ex);
            }
        }

        #endregion

        #region 查询下推 — pushdown into the storage engine

        /// <summary>
        /// Runs a predicate in the storage engine, or reports that it cannot be expressed there.
        /// </summary>
        /// <param name="predicate">Filter to run. Null matches every row.</param>
        /// <param name="skip">Rows to drop, in row order. Applied by the engine.</param>
        /// <param name="limit">Rows to keep after <paramref name="skip"/>. Applied by the engine.</param>
        /// <returns>
        /// Matching rows in row-index order, or <c>null</c> when the predicate could not be
        /// compiled — in which case the caller must evaluate it in memory instead.
        /// </returns>
        /// <remarks>
        /// Compiling and executing happen under the same lock as every other read, so the column
        /// facts the compiler relied on cannot change between the decision and the query.
        /// </remarks>
        internal List<TabularRow> TryFindRows(Predicate predicate, int skip, int limit)
        {
            ThrowIfDisposed();

            lock (_lock)
            {
                if (!LiteDbPredicateCompiler.TryCompile(predicate, ColumnFacts, out BsonExpression filter))
                {
                    return null;
                }

                if (limit <= 0)
                {
                    return new List<TabularRow>();
                }

                EnsureCompacted();

                try
                {
                    if (skip > 0 || limit != int.MaxValue)
                    {
                        // Ordering by row index — not by whatever order the chosen index happens
                        // to produce — is what makes an unordered page mean the same thing here as
                        // it does on the in-memory path.
                        return _rows.Query()
                            .Where(filter)
                            .OrderBy(BsonExpression.Create("$.RowIndex"))
                            .Offset(skip)
                            .Limit(limit)
                            .ToList();
                    }

                    return _rows.Find(filter).OrderBy(r => r.RowIndex).ToList();
                }
                catch (Exception ex) when (IsEngineEvaluationFailure(ex))
                {
                    return null;
                }
            }
        }

        /// <summary>
        /// Counts matching rows in the engine, or returns null when the predicate cannot be
        /// compiled.
        /// </summary>
        internal int? TryCountRows(Predicate predicate)
        {
            ThrowIfDisposed();

            lock (_lock)
            {
                if (!LiteDbPredicateCompiler.TryCompile(predicate, ColumnFacts, out BsonExpression filter))
                {
                    return null;
                }

                try
                {
                    return _rows.Count(filter);
                }
                catch (Exception ex) when (IsEngineEvaluationFailure(ex))
                {
                    return null;
                }
            }
        }

        /// <summary>
        /// Asks the engine whether any row matches, stopping at the first one, or returns null
        /// when the predicate cannot be compiled.
        /// </summary>
        internal bool? TryAnyRow(Predicate predicate)
        {
            ThrowIfDisposed();

            lock (_lock)
            {
                if (!LiteDbPredicateCompiler.TryCompile(predicate, ColumnFacts, out BsonExpression filter))
                {
                    return null;
                }

                try
                {
                    return _rows.Exists(filter);
                }
                catch (Exception ex) when (IsEngineEvaluationFailure(ex))
                {
                    return null;
                }
            }
        }

        /// <summary>
        /// Whether an exception means "the engine could not evaluate this", as opposed to a real
        /// failure that must surface.
        /// </summary>
        /// <remarks>
        /// LiteDB compares two numbers of different BSON types by converting both to
        /// <see cref="decimal"/>, which throws on NaN and ±Infinity — DataCore's missing-value
        /// markers. The compiler avoids every shape known to do this, but a row written between
        /// the column check and the query would still hit it, and falling back to the in-memory
        /// path is a better answer than an exception the caller cannot act on.
        /// </remarks>
        private static bool IsEngineEvaluationFailure(Exception ex)
            => !(ex is ObjectDisposedException)
               && (ex is LiteException || ex is OverflowException || ex is InvalidOperationException
                   || ex is InvalidCastException || ex is FormatException);

        #endregion

        #region 分组聚合下推 — IAggregatePushdown

        /// <summary>
        /// Compiles a grouped aggregation into LiteDB SQL, or declines.
        /// </summary>
        /// <remarks>
        /// <para>Pushed down: a single plain grouping key (or none) over a column verified to hold
        /// one kind of value, with <c>Count</c>, <c>Min</c> and <c>Max</c> measures. That is the
        /// "category → count" and "category → extremes" shape a chart asks for, and it is the
        /// shape LiteDB computes identically to <see cref="InMemoryAggregateQuery"/>.</para>
        /// <para>Declined, with the reason each time:</para>
        /// <list type="bullet">
        /// <item><description><b>More than one key.</b> LiteDB accepts exactly one group
        /// expression. A composite key could be synthesised as a document, but documents compare
        /// element-wise through the collation, which reintroduces the string problem below on
        /// every component at once.</description></item>
        /// <item><description><b>Date truncation and binning.</b> Date parts inside an expression
        /// are evaluated in local time (<c>DAY()</c> of a UTC midnight is yesterday west of
        /// Greenwich), and there is no <c>FLOOR</c> to bin with — <c>INT()</c> truncates towards
        /// zero, which puts negative values in the wrong bin.</description></item>
        /// <item><description><b>Sum, Average and StdDev.</b> LiteDB folds a group in storage
        /// order, not row order, so a floating-point sum differs in its last bits; its average is
        /// sum-over-count where the reference uses Welford's method; and there is no standard
        /// deviation at all.</description></item>
        /// <item><description><b>Median and CountDistinct.</b> No SQL form. <c>DISTINCT</c> exists
        /// as a function but compares through the collation, which is not the reference's notion
        /// of distinct.</description></item>
        /// <item><description><b>Mixed or non-finite key columns.</b> LiteDB groups <c>1</c> and
        /// <c>1.0</c> together where the reference keeps them apart, keeps NaN as its own key
        /// where the reference folds it into the missing group, and compares dates by tick where
        /// the reference compares them to the second.</description></item>
        /// <item><description><b>Text keys the collation would merge.</b> Checked against the
        /// data, not assumed — see <see cref="TryExecuteAggregate"/>.</description></item>
        /// </list>
        /// </remarks>
        public IAggregateQuery TryAggregate(IReadOnlyList<GroupKey> keys, IReadOnlyList<AggregateSpec> measures)
        {
            ThrowIfDisposed();

            var keyList = new List<GroupKey>(keys ?? Array.Empty<GroupKey>());
            var measureList = new List<AggregateSpec>(measures ?? Array.Empty<AggregateSpec>());

            if (measureList.Count == 0)
            {
                // Matches InMemoryAggregateQuery: a grouping with no measures counts rows.
                measureList.Add(AggregateSpec.Count());
            }

            return CanPushDownAggregate(keyList, measureList)
                ? new LiteDbAggregateQuery(this, keyList, measureList)
                : null;
        }

        private bool CanPushDownAggregate(List<GroupKey> keys, List<AggregateSpec> measures)
        {
            if (keys.Count > 1)
            {
                return false;
            }

            var aliases = new HashSet<string>(StringComparer.Ordinal) { GroupCountAlias };

            if (keys.Count == 1)
            {
                GroupKey key = keys[0];

                if (key.Part != DatePart.None || key.BinSize > 0d)
                {
                    return false;
                }

                if (LiteDbPredicateCompiler.ColumnPath(key.Column) == null
                    || !IsSafeAlias(key.Alias)
                    || !aliases.Add(key.Alias))
                {
                    return false;
                }

                // A grouping key must be one kind of value, or the engine's notion of "same key"
                // is not the reference's.
                if (!ColumnIsFiniteDoubleOrMissing(key.Column) && !ColumnIsTextOrMissing(key.Column))
                {
                    return false;
                }
            }

            foreach (AggregateSpec measure in measures)
            {
                if (!IsSafeAlias(measure.Alias) || !aliases.Add(measure.Alias))
                {
                    return false;
                }

                switch (measure.Func)
                {
                    case AggregateFunc.Count:
                        break;

                    case AggregateFunc.Min:
                    case AggregateFunc.Max:
                        if (LiteDbPredicateCompiler.ColumnPath(measure.Column) == null)
                        {
                            return false;
                        }

                        // MIN/MAX are order-independent, so unlike Sum they survive the engine's
                        // storage order — but only over a column with a value in every row: a
                        // missing cell would win MIN outright (null sorts below every number),
                        // and an integer would come back as an integer where the reference
                        // returns a double.
                        if (!ColumnIsCompleteFiniteNumber(measure.Column))
                        {
                            return false;
                        }

                        break;

                    default:
                        return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Executes the grouping in the engine. Null means the caller must fall back.
        /// </summary>
        /// <remarks>
        /// The result is verified before it is returned. Under a case-insensitive or
        /// culture-aware collation — LiteDB's default — the engine can put two ordinally different
        /// keys in one group, or split one key into two groups that are not adjacent. Both are
        /// detectable from the answer itself: a repeated key, or a row that the collation
        /// considers equal to a returned key while an ordinal comparison does not. Either one
        /// discards the pushdown rather than returning a chart with the wrong bars on it.
        /// </remarks>
        internal List<Dictionary<string, object>> TryExecuteAggregate(
            List<GroupKey> keys,
            List<AggregateSpec> measures,
            Predicate filter)
        {
            ThrowIfDisposed();

            lock (_lock)
            {
                if (!LiteDbPredicateCompiler.TryCompile(filter, ColumnFacts, out BsonExpression where))
                {
                    return null;
                }

                string keyPath = keys.Count == 1 ? LiteDbPredicateCompiler.ColumnPath(keys[0].Column) : null;
                string sql = BuildAggregateSql(keys, measures, where, keyPath);

                var parameters = new BsonDocument();
                foreach (KeyValuePair<string, BsonValue> parameter in where.Parameters)
                {
                    parameters[parameter.Key] = parameter.Value;
                }

                var groups = new List<Dictionary<string, object>>();

                try
                {
                    using (IBsonDataReader reader = _database.Execute(sql, parameters))
                    {
                        while (reader.Read())
                        {
                            if (!reader.Current.IsDocument)
                            {
                                return null;
                            }

                            BsonDocument document = reader.Current.AsDocument;

                            // An empty collection still yields one group, with a count of zero.
                            // No real group can be empty, so this is the engine's artefact, not
                            // a result.
                            if (!document.TryGetValue(GroupCountAlias, out BsonValue rowCount)
                                || !rowCount.IsNumber || rowCount.AsInt32 == 0)
                            {
                                continue;
                            }

                            document.Remove(GroupCountAlias);
                            groups.Add(BsonValueConverter.FromBsonDocument(document));
                        }
                    }
                }
                catch (Exception ex) when (IsEngineEvaluationFailure(ex))
                {
                    return null;
                }

                return keys.Count == 1 && !GroupingIsFaithful(groups, keys[0], keyPath) ? null : groups;
            }
        }

        /// <summary>Alias of the row count every pushed-down grouping carries for validation.</summary>
        /// <remarks>
        /// Dropped from the result before it is returned. A caller that happens to use this alias
        /// makes the query decline rather than silently losing a column.
        /// </remarks>
        private const string GroupCountAlias = "__datacore_rows";

        private string BuildAggregateSql(
            List<GroupKey> keys,
            List<AggregateSpec> measures,
            BsonExpression where,
            string keyPath)
        {
            var select = new StringBuilder("SELECT {");

            if (keyPath != null)
            {
                // @key is the group's key value; naming the column directly is rejected by the
                // select-list check, which only understands keys at the root of the document.
                select.Append('"').Append(keys[0].Alias).Append("\": @key, ");
            }

            foreach (AggregateSpec measure in measures)
            {
                select.Append('"').Append(measure.Alias).Append("\": ");

                switch (measure.Func)
                {
                    case AggregateFunc.Min:
                        select.Append("MIN(*.Data.").Append(MeasurePath(measure.Column)).Append(")");
                        break;

                    case AggregateFunc.Max:
                        select.Append("MAX(*.Data.").Append(MeasurePath(measure.Column)).Append(")");
                        break;

                    default:
                        select.Append("COUNT(*)");
                        break;
                }

                select.Append(", ");
            }

            select.Append('"').Append(GroupCountAlias).Append("\": COUNT(*)}");

            select.Append(" FROM ").Append(_collectionName);
            select.Append(" WHERE ").Append(where.Source);

            if (keyPath != null)
            {
                select.Append(" GROUP BY ").Append(keyPath);
            }

            return select.ToString();
        }

        /// <summary>
        /// Spells a measure column as the tail of an aggregate path (<c>*.Data.&lt;column&gt;</c>).
        /// </summary>
        private static string MeasurePath(string column)
        {
            string path = LiteDbPredicateCompiler.ColumnPath(column);
            // ColumnPath returns "$.Data.<tail>"; the aggregate form needs the same tail.
            return path.Substring("$.Data.".Length);
        }

        /// <summary>
        /// Confirms the engine grouped the way the reference implementation would.
        /// </summary>
        private bool GroupingIsFaithful(List<Dictionary<string, object>> groups, GroupKey key, string keyPath)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (Dictionary<string, object> group in groups)
            {
                group.TryGetValue(key.Alias, out object value);

                // Two groups with the same key means one key's rows were not adjacent in storage
                // order — which only happens when the collation considers something else equal to
                // it and sorted in between.
                string signature = value == null
                    ? "\0null"
                    : value.GetType().Name + ":" + ValueComparison.ToInvariantString(value);

                if (!seen.Add(signature))
                {
                    return false;
                }

                if (!(value is string text))
                {
                    continue;
                }

                var probe = BsonExpression.Create(
                    $"{keyPath} = @0 AND IS_MATCH({keyPath}, @1) = false",
                    new BsonValue(text),
                    new BsonValue(@"\A" + System.Text.RegularExpressions.Regex.Escape(text) + @"\z"));

                try
                {
                    if (_rows.Exists(probe))
                    {
                        return false;
                    }
                }
                catch (Exception ex) when (IsEngineEvaluationFailure(ex))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>An alias that can be written into a document literal without escaping.</summary>
        private static bool IsSafeAlias(string alias)
        {
            if (string.IsNullOrEmpty(alias))
            {
                return false;
            }

            foreach (char c in alias)
            {
                if (c == '"' || c == '\\' || char.IsControl(c))
                {
                    return false;
                }
            }

            return true;
        }

        #endregion

        #region 列内容事实 — verified column facts

        /// <summary>
        /// What has been verified about each column's stored values, cached until the data
        /// changes.
        /// </summary>
        /// <remarks>
        /// Answers come from the data, never from the declared column type: nothing stops a caller
        /// from writing a string into a column registered as numeric, and a pushdown that trusted
        /// the schema would then return a different set of rows than the in-memory path.
        /// </remarks>
        private sealed class ColumnFactCache
        {
            public bool? DoubleOrMissing;
            public bool? FiniteDoubleOrMissing;
            public bool? TextOrMissing;
            public bool? CompleteFiniteNumber;
        }

        private readonly Dictionary<string, ColumnFactCache> _columnFacts =
            new Dictionary<string, ColumnFactCache>(StringComparer.Ordinal);

        private ILiteDbColumnFacts _columnFactsView;

        internal ILiteDbColumnFacts ColumnFacts => _columnFactsView ??= new ColumnFactsView(this);

        /// <summary>
        /// Drops every cached verdict.
        /// </summary>
        /// <remarks>
        /// Takes the lock itself — the metadata flush timer and <c>ImportFromCsv</c> both reach
        /// here without holding it, and the lock is re-entrant for the callers that do.
        /// </remarks>
        private void InvalidateColumnFacts()
        {
            lock (_lock)
            {
                _columnFacts.Clear();
            }
        }

        /// <summary>
        /// True when the column holds nothing but doubles — finite or not — and missing values.
        /// </summary>
        /// <remarks>
        /// The everyday case for a DataCore numeric column: <c>AddNumericColumn</c> and the CSV
        /// importer both write doubles, and a blank cell becomes <see cref="double.NaN"/>. What
        /// the check rules out is an integer, a string or a date sharing the column, which is what
        /// would make LiteDB's comparison mean something else.
        /// </remarks>
        internal bool ColumnIsDoubleOrMissing(string column)
        {
            lock (_lock)
            {
                ColumnFactCache facts = FactsFor(column);
                if (facts.DoubleOrMissing == null)
                {
                    string path = LiteDbPredicateCompiler.ColumnPath(column);
                    facts.DoubleOrMissing = path != null
                        && !AnyRowMatches($"IS_NULL({path}) = false AND IS_DOUBLE({path}) = false");
                }

                return facts.DoubleOrMissing.Value;
            }
        }

        /// <summary>
        /// True when the column holds nothing but finite doubles and missing values.
        /// </summary>
        /// <remarks>
        /// Stricter than <see cref="ColumnIsDoubleOrMissing"/> by ruling out NaN and ±Infinity as
        /// well, which grouping needs: LiteDB would give NaN a group of its own, while the
        /// reference folds every missing key into the null group.
        /// </remarks>
        internal bool ColumnIsFiniteDoubleOrMissing(string column)
        {
            lock (_lock)
            {
                ColumnFactCache facts = FactsFor(column);
                if (facts.FiniteDoubleOrMissing == null)
                {
                    string path = LiteDbPredicateCompiler.ColumnPath(column);
                    facts.FiniteDoubleOrMissing = path != null && !AnyRowMatches(
                        $"IS_NULL({path}) = false AND (IS_DOUBLE({path}) = false"
                        + $" OR ({path} > @0 AND {path} < @1) = false)",
                        double.NegativeInfinity,
                        double.PositiveInfinity);
                }

                return facts.FiniteDoubleOrMissing.Value;
            }
        }

        /// <summary>True when the column holds nothing but strings and missing values.</summary>
        internal bool ColumnIsTextOrMissing(string column)
        {
            lock (_lock)
            {
                ColumnFactCache facts = FactsFor(column);
                if (facts.TextOrMissing == null)
                {
                    string path = LiteDbPredicateCompiler.ColumnPath(column);
                    facts.TextOrMissing = path != null
                        && !AnyRowMatches($"IS_NULL({path}) = false AND IS_STRING({path}) = false");
                }

                return facts.TextOrMissing.Value;
            }
        }

        /// <summary>
        /// True when every row carries a finite double in the column — no missing values at all.
        /// </summary>
        internal bool ColumnIsCompleteFiniteNumber(string column)
        {
            lock (_lock)
            {
                ColumnFactCache facts = FactsFor(column);
                if (facts.CompleteFiniteNumber == null)
                {
                    string path = LiteDbPredicateCompiler.ColumnPath(column);
                    facts.CompleteFiniteNumber = path != null && _metadata.RowCount > 0 && !AnyRowMatches(
                        $"IS_DOUBLE({path}) = false OR ({path} > @0 AND {path} < @1) = false",
                        double.NegativeInfinity,
                        double.PositiveInfinity);
                }

                return facts.CompleteFiniteNumber.Value;
            }
        }

        private ColumnFactCache FactsFor(string column)
        {
            if (!_columnFacts.TryGetValue(column, out ColumnFactCache facts))
            {
                facts = new ColumnFactCache();
                _columnFacts[column] = facts;
            }

            return facts;
        }

        /// <summary>
        /// Runs an existence probe. A probe that cannot run answers "yes, there is such a row", so
        /// an unanswerable question always costs a decline rather than a wrong assumption.
        /// </summary>
        private bool AnyRowMatches(string source, params BsonValue[] args)
        {
            try
            {
                return _rows.Exists(BsonExpression.Create(source, args));
            }
            catch (Exception ex) when (IsEngineEvaluationFailure(ex))
            {
                return true;
            }
        }

        /// <summary>Exposes the dataset's verified facts to the predicate compiler.</summary>
        private sealed class ColumnFactsView : ILiteDbColumnFacts
        {
            private readonly LiteDbTabularDataset _dataset;

            public ColumnFactsView(LiteDbTabularDataset dataset) => _dataset = dataset;

            public bool IsDoubleOrMissing(string column) => _dataset.ColumnIsDoubleOrMissing(column);

            public bool IsTextOrMissing(string column) => _dataset.ColumnIsTextOrMissing(column);
        }

        #endregion

        #region 原生查询

        /// <summary>
        /// 将 LiteDB BsonValue 转换为后端无关的 DataValue
        /// </summary>
        private static DataValue ConvertBsonToDataValue(BsonValue bv)
        {
            if (bv == null || bv.IsNull) return DataValue.Null;
            if (bv.IsDouble) return new DataValue(bv.AsDouble);
            if (bv.IsInt32) return new DataValue(bv.AsInt32);
            if (bv.IsInt64) return new DataValue(bv.AsInt64);
            if (bv.IsBoolean) return new DataValue(bv.AsBoolean);
            if (bv.IsString) return new DataValue(bv.AsString);
            if (bv.IsDateTime) return new DataValue(bv.AsDateTime);
            return new DataValue(bv.ToString());
        }

        #endregion

        #region CSV 导入导出

        /// <summary>
        /// 从 CSV 字符串导入数据（会 <b>覆盖</b> 现有行与列 schema）。
        /// 数值列中空白或无法解析的单元格按包统一策略写入 <see cref="double.NaN"/>，
        /// 并被所有聚合函数跳过 —— 详见 <see cref="MissingValue"/>。
        /// </summary>
        public void ImportFromCsv(string csvContent, bool hasHeader = true, char delimiter = ',')
        {
            if (string.IsNullOrEmpty(csvContent))
                throw new ArgumentException("CSV content cannot be null or empty", nameof(csvContent));

            // Use RFC 4180 compliant parser (supports quoted fields with delimiters/newlines)
            var parsedRows = AroAro.DataCore.Import.CsvParser.ParseAll(csvContent, delimiter);
            if (parsedRows.Count == 0) return;

            var headers = new List<string>();
            int dataStartIndex = 0;

            if (hasHeader)
            {
                headers = parsedRows[0];
                dataStartIndex = 1;
            }

            var dataRows = new List<List<string>>();
            for (int i = dataStartIndex; i < parsedRows.Count; i++)
            {
                if (parsedRows[i].Count > 0)
                    dataRows.Add(parsedRows[i]);
            }

            if (dataRows.Count == 0) return;

            // Cap the import, and say so.
            //
            // DataCoreLimits existed with none of its ceilings actually applied here, which meant a
            // file larger than the device could hold was attempted in full and failed as an
            // out-of-memory crash rather than as a dataset with a note attached. Truncating is a
            // poor answer; truncating silently would be a worse one, so the count that was dropped
            // is reported.
            if (dataRows.Count > AroAro.DataCore.Query.DataCoreLimits.MaxImportRows)
            {
                int discarded = dataRows.Count - AroAro.DataCore.Query.DataCoreLimits.MaxImportRows;
                dataRows.RemoveRange(
                    AroAro.DataCore.Query.DataCoreLimits.MaxImportRows, discarded);

                AroAro.DataCore.Platform.DataCoreLog.Warning(
                    $"[DataCore] '{Name}' was truncated to "
                    + $"{AroAro.DataCore.Query.DataCoreLimits.MaxImportRows:N0} rows; {discarded:N0} were not "
                    + "imported. Aggregates and totals describe the imported rows only.");
            }

            int columnCount = dataRows.Max(r => r.Count);
            if (!hasHeader)
            {
                for (int i = 0; i < columnCount; i++)
                    headers.Add($"Column{i}");
            }

            // Normalize header count
            for (int i = headers.Count; i < columnCount; i++)
                headers.Add($"Column{i}");

            // Overwrite existing content (rows + column schema)
            _rows.DeleteAll();
            _metadata.Columns.Clear();
            _metadata.RowCount = 0;

            var columnTypes = new ColumnType[columnCount];
            for (int col = 0; col < columnCount; col++)
            {
                ColumnTypeVote vote = DetermineColumnType(dataRows, col);
                columnTypes[col] = vote.Type;
                EnsureColumn(headers[col], vote.Type.ToString());

                // Surface both halves of a strict decision: a cell that will not survive its stored
                // type, and a column that fell back to text but is nearly a measure. Silence on
                // either is how a total comes out wrong, or a chartable column looks unchartable.
                string note = vote.IsLossy
                    ? vote.DescribeLoss(headers[col])
                    : vote.DescribeSuggestion(headers[col]);
                if (note != null)
                {
                    AroAro.DataCore.Platform.DataCoreLog.Warning($"[DataCore] {note}");
                }
            }

            // Build row documents and insert once
            var newRows = new List<TabularRow>(dataRows.Count);
            for (int rowIndex = 0; rowIndex < dataRows.Count; rowIndex++)
            {
                var rowValues = dataRows[rowIndex];
                var doc = new BsonDocument();

                for (int col = 0; col < columnCount; col++)
                {
                    var colName = headers[col];
                    var raw = col < rowValues.Count ? rowValues[col] : "";

                    // Every branch stores the column's declared type or the missing marker for it,
                    // so a column never holds a mixture of kinds. Readers already understand all
                    // four (see BsonValueConverter.FromBsonValue and ToDataValue) — until inference
                    // learned to detect them, Boolean and DateTime simply never arrived.
                    switch (columnTypes[col])
                    {
                        case ColumnType.Numeric:
                            // Blank / unparseable numeric cells become the package-wide missing
                            // marker. Aggregates skip it; they never propagate NaN. See MissingValue.
                            doc[colName] = ColumnTypeInference.TryParseNumber(raw, out double d)
                                ? new BsonValue(d)
                                : new BsonValue(MissingValue.Numeric);
                            break;

                        case ColumnType.Boolean:
                            // There is no in-band sentinel for a missing bool the way NaN serves
                            // numbers, so absence is stored as null rather than defaulting to false
                            // — which would be a value the file never claimed.
                            doc[colName] = ColumnTypeInference.TryParseBoolean(raw, out bool b)
                                ? new BsonValue(b)
                                : BsonValue.Null;
                            break;

                        case ColumnType.DateTime:
                            doc[colName] = ColumnTypeInference.TryParseDateTime(raw, out DateTime dt)
                                ? new BsonValue(dt)
                                : BsonValue.Null;
                            break;

                        default:
                            doc[colName] = new BsonValue(raw ?? string.Empty);
                            break;
                    }
                }

                newRows.Add(new TabularRow { RowIndex = rowIndex, Data = doc });
            }

            _rows.InsertBulk(newRows);
            _metadata.RowCount = dataRows.Count;
            UpdateMetadata();
            DataCoreEventManager.RaiseDatasetModified(this, "ImportFromCsv");
        }

        public string ExportToCsv(char delimiter = ',', bool includeHeader = true)
        {
            var sb = new StringBuilder();
            var columns = ColumnNames.ToList();

            if (includeHeader)
            {
                sb.AppendLine(string.Join(delimiter.ToString(), columns.Select(EscapeCsvField)));
            }

            lock (_lock)
            {
                EnsureCompacted();
            }
            foreach (var row in _rows.FindAll().OrderBy(r => r.RowIndex))
            {
                var values = columns.Select(col =>
                {
                    row.Data.TryGetValue(col, out var value);
                    return EscapeCsvField(value?.ToString() ?? "");
                });
                sb.AppendLine(string.Join(delimiter.ToString(), values));
            }

            return sb.ToString();
        }

        #endregion

        #region 统计函数

        /// <inheritdoc/>
        public double Sum(string column) => MissingValue.Sum(GetNumericColumnRaw(column));

        /// <inheritdoc/>
        public double Mean(string column) => MissingValue.Mean(GetNumericColumnRaw(column));

        /// <inheritdoc/>
        public double Max(string column) => MissingValue.Max(GetNumericColumnRaw(column));

        /// <inheritdoc/>
        public double Min(string column) => MissingValue.Min(GetNumericColumnRaw(column));

        /// <inheritdoc/>
        public double Std(string column) => MissingValue.Std(GetNumericColumnRaw(column));

        /// <inheritdoc/>
        public int CountMissing(string column)
        {
            ThrowIfDisposed();

            if (!HasColumn(column))
                throw new KeyNotFoundException($"Column '{column}' not found");

            if (GetColumnType(column) == ColumnType.Numeric)
                return MissingValue.Count(GetNumericColumnRaw(column));

            int missing = 0;
            foreach (var value in GetStringColumn(column))
            {
                if (value == null) missing++;
            }
            return missing;
        }

        #endregion

        #region 索引

        public void CreateIndex(string columnName)
        {
            _rows.EnsureIndex($"Data.{columnName}");
        }

        #endregion

        #region 内部方法

        /// <summary>
        /// Re-index all rows sequentially to fill gaps left by deletes.
        /// Must be called under _lock.
        /// </summary>
        private void CompactInternal()
        {
            if (!_needsCompaction) return;

            var allRows = _rows.FindAll().OrderBy(r => r.RowIndex).ToList();
            for (int i = 0; i < allRows.Count; i++)
            {
                if (allRows[i].RowIndex != i)
                {
                    allRows[i].RowIndex = i;
                    _rows.Update(allRows[i]);
                }
            }
            _needsCompaction = false;
        }

        /// <summary>
        /// Ensure rows are re-indexed without gaps. Called before read operations.
        /// Must be called under _lock.
        /// </summary>
        private void EnsureCompacted()
        {
            if (_needsCompaction)
                CompactInternal();
        }

        /// <summary>
        /// Re-index all rows sequentially. Call after batch deletes to restore
        /// contiguous RowIndex values before reading.
        /// </summary>
        public void Compact()
        {
            ThrowIfDisposed();
            lock (_lock)
            {
                CompactInternal();
            }
        }

        internal IEnumerable<TabularRow> GetAllRowsInternal()
        {
            ThrowIfDisposed();
            List<TabularRow> rows;
            lock (_lock)
            {
                EnsureCompacted();
                rows = _rows.FindAll().OrderBy(r => r.RowIndex).ToList();
            }
            return rows;
        }

        /// <summary>
        /// Register a column in the schema, or upgrade a previously-unknown column type.
        /// Must be called under _lock.
        /// </summary>
        private void EnsureColumn(string name, string type)
        {
            var existing = _metadata.Columns.FirstOrDefault(c => c.Name == name);
            if (existing == null)
            {
                _metadata.Columns.Add(new ColumnMeta
                {
                    Name = name,
                    Type = type,
                    Index = _metadata.Columns.Count
                });
                return;
            }

            // A column first seen through a null value has an unknown type — upgrade it as soon
            // as a typed value shows up.
            if (existing.Type == UnknownColumnType && type != UnknownColumnType)
                existing.Type = type;
        }

        private const string UnknownColumnType = "Unknown";

        /// <summary>
        /// Register every key of a row as a column, inferring the type from the value.
        /// Must be called under _lock.
        /// </summary>
        private void EnsureColumnsFrom(IDictionary<string, object> values)
        {
            if (values == null) return;

            foreach (var kv in values)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;
                EnsureColumn(kv.Key, InferColumnType(kv.Value));
            }
        }

        /// <summary>
        /// Map a boxed row value onto the schema's column-type name.
        /// A <c>null</c> yields <c>"Unknown"</c> so the column still exists but stays open to
        /// being typed by a later row.
        /// </summary>
        private static string InferColumnType(object value)
        {
            if (value == null) return UnknownColumnType;
            if (value is bool) return "Boolean";
            if (value is DateTime) return "DateTime";
            if (value is string) return "String";
            if (ValueComparison.IsNumeric(value)) return "Numeric";
            return "String";
        }

        private void ValidateColumnLength(int length)
        {
            if (_metadata.RowCount > 0 && length != _metadata.RowCount)
                throw new InvalidOperationException($"Column length {length} does not match existing row count {_metadata.RowCount}");
        }

        /// <summary>
        /// Batched metadata update - only writes to DB after threshold or on ForceUpdateMetadata
        /// </summary>
        private void UpdateMetadata()
        {
            // Every write funnels through here, so this is the one place a stale "this column
            // holds nothing but finite doubles" verdict can be dropped.
            InvalidateColumnFacts();

            _metadata.ModifiedAt = DateTime.UtcNow;
            _pendingMetadataUpdates++;
            
            if (_pendingMetadataUpdates >= MetadataUpdateBatchSize)
            {
                ForceUpdateMetadata();
                _pendingMetadataUpdates = 0;
                _idleFlushTimer?.Cancel();
            }
            else
            {
                _idleFlushTimer?.Schedule(IdleFlushDelayMs);
            }
        }

        /// <summary>
        /// Force write metadata to database immediately
        /// </summary>
        private void ForceUpdateMetadata()
        {
            InvalidateColumnFacts();

            try
            {
                _metadata.ModifiedAt = DateTime.UtcNow;
                var meta = _database.GetCollection<TabularMetadata>("tabular_meta");
                meta.Update(_metadata);
                _pendingMetadataUpdates = 0;
            }
            catch (ObjectDisposedException)
            {
                // Database was disposed, mark self as disposed
                _disposed = true;
                throw;
            }
            catch (LiteException ex) when (ex.Message.Contains("disposed"))
            {
                _disposed = true;
                throw new ObjectDisposedException(nameof(LiteDbTabularDataset), $"Database has been disposed: {ex.Message}");
            }
        }

        private void RegisterLifecycleCallbacks()
        {
            AroAro.DataCore.Platform.DataCoreHost.Suspending += OnHostSuspending;
            AroAro.DataCore.Platform.DataCoreHost.Quitting += OnHostSuspending;
        }

        private void UnregisterLifecycleCallbacks()
        {
            AroAro.DataCore.Platform.DataCoreHost.Suspending -= OnHostSuspending;
            AroAro.DataCore.Platform.DataCoreHost.Quitting -= OnHostSuspending;
        }

        private void OnHostSuspending() => FlushMetadata();

        private List<string> ParseCsvLine(string line, char delimiter)
        {
            var result = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else inQuotes = !inQuotes;
                }
                else if (c == delimiter && !inQuotes)
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                }
                else sb.Append(c);
            }
            result.Add(sb.ToString());
            return result;
        }

        /// <summary>
        /// Types one column of parsed CSV using the package-wide policy.
        /// </summary>
        /// <remarks>
        /// This used to hold its own rule — a 70% vote over the first hundred rows, which meant a
        /// column that was 71% numeric silently turned the other 29% into NaN, and which could
        /// never produce <see cref="ColumnType.Boolean"/> or <see cref="ColumnType.DateTime"/> at
        /// all. See <see cref="ColumnTypeInference"/> for what replaced it and why.
        /// </remarks>
        private ColumnTypeVote DetermineColumnType(List<List<string>> dataRows, int columnIndex)
            => ColumnTypeInference.Analyse(new ColumnView(dataRows, columnIndex));

        private string EscapeCsvField(string field)
        {
            if (string.IsNullOrEmpty(field)) return "";
            if (field.Contains(',') || field.Contains('"') || field.Contains('\n'))
                return $"\"{field.Replace("\"", "\"\"")}\"";
            return field;
        }

        #endregion

        #region 异步操作

        public async Task AddRowAsync(IDictionary<string, object> values, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await AroAro.DataCore.Platform.DataCoreScheduler.Run(() => AddRow(values), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task<int> AddRowsAsync(IEnumerable<IDictionary<string, object>> rows, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await AroAro.DataCore.Platform.DataCoreScheduler.Run(() => AddRows(rows), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task AddNumericColumnAsync(string name, double[] data, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await AroAro.DataCore.Platform.DataCoreScheduler.Run(() => AddNumericColumn(name, data), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task AddStringColumnAsync(string name, string[] data, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await AroAro.DataCore.Platform.DataCoreScheduler.Run(() => AddStringColumn(name, data), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task<int> ClearAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await AroAro.DataCore.Platform.DataCoreScheduler.Run(() => Clear(), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>
        /// 异步执行原生 LiteDB SQL-like 命令（在后台线程运行）
        /// </summary>
        /// <remarks>
        /// <para>⚠️ Performance note: Runs on a background thread via DataCoreScheduler (thread pool; inline on WebGL) to avoid blocking
        /// the Unity main thread. Use this for complex queries on large datasets.</para>
        /// </remarks>
        public async Task<RawResult> ExecuteRawAsync(string sql, object[] args, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await AroAro.DataCore.Platform.DataCoreScheduler.Run(() => ExecuteRaw(sql, args), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>
        /// 异步导出为 CSV 字符串（在后台线程运行）
        /// </summary>
        /// <remarks>
        /// <para>⚠️ Performance note: Runs on a background thread via DataCoreScheduler (thread pool; inline on WebGL) to avoid blocking
        /// the Unity main thread. Recommended for datasets with &gt;10000 rows.</para>
        /// </remarks>
        public async Task<string> ExportToCsvAsync(char delimiter = ',', bool includeHeader = true, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await AroAro.DataCore.Platform.DataCoreScheduler.Run(() => ExportToCsv(delimiter, includeHeader), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>
        /// 异步从 CSV 字符串导入数据（在后台线程运行）
        /// </summary>
        /// <remarks>
        /// <para>⚠️ Performance note: Runs on a background thread via DataCoreScheduler (thread pool; inline on WebGL) to avoid blocking
        /// the Unity main thread. Recommended for large CSV imports.</para>
        /// </remarks>
        public async Task ImportFromCsvAsync(string csvContent, bool hasHeader = true, char delimiter = ',', CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await AroAro.DataCore.Platform.DataCoreScheduler.Run(() => ImportFromCsv(csvContent, hasHeader, delimiter), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        #endregion
    }
}
