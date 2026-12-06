#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Concurrent;
using System.Threading;
using AroAro.DataCore.Session;

namespace AroAro.DataCore.Events
{
    /// <summary>
    /// DataCore事件管理器（线程安全）
    /// </summary>
    /// <remarks>
    /// <para><b>Threading contract.</b> 事件在 <b>执行修改的那个线程</b> 上触发。
    /// 由于 <c>AddRowsAsync</c> / <c>ImportFromCsvAsync</c> 等异步 API 在 <c>Task.Run</c>
    /// 的线程池线程上写数据，订阅者 <b>必须假设自己可能运行在后台线程上</b>。
    /// 在后台线程调用 Unity API 在 Android / IL2CPP（Meta Quest）上会直接崩溃。</para>
    ///
    /// <para><b>Opt-in main-thread delivery.</b> 每个 <c>Subscribe*</c> 方法都接受可选参数
    /// <c>onMainThread</c>。传 <c>true</c> 后，回调经 <see cref="DataCoreMainThread"/> 投递：</para>
    /// <code>
    /// // 回调里可以安全地创建 GameObject / 更新 UI
    /// DataCoreEventManager.SubscribeDatasetModified(OnModified, onMainThread: true);
    /// ...
    /// DataCoreEventManager.UnsubscribeDatasetModified(OnModified); // 无需重复传参
    /// </code>
    ///
    /// <para><b>Guarantee.</b> 已在主线程上触发时回调 <b>同步</b> 执行（无一帧延迟）；
    /// 在后台线程触发时排队到主线程。若根本不存在 Unity player loop（编辑器脚本、单元测试、
    /// headless），<see cref="DataCoreMainThread"/> 未捕获主线程，回调 <b>同步原地</b> 执行 ——
    /// 因此 <c>onMainThread: true</c> 在任何宿主下都不会丢事件。详见 <see cref="DataCoreMainThread"/>。</para>
    ///
    /// <para>同一个 handler 对同一个事件只应订阅一次（主线程投递依赖 handler → wrapper 的一一映射）。</para>
    /// </remarks>
    [System.Obsolete("Use context.Changes.Subscribe (scoped per context/workspace, disposable) instead. See CHANGELOG 0.12.0 migration notes.")]
    public static class DataCoreEventManager
    {
        // ── 事件字段（Interlocked 保护） ──────────────────────────────

        private static EventHandler<DatasetCreatedEventArgs> _datasetCreated;
        private static EventHandler<DatasetDeletedEventArgs> _datasetDeleted;
        private static EventHandler<DatasetLoadedEventArgs> _datasetLoaded;
        private static EventHandler<DatasetSavedEventArgs> _datasetSaved;
        private static EventHandler<DatasetModifiedEventArgs> _datasetModified;
        private static EventHandler<DatasetQueriedEventArgs> _datasetQueried;
        private static EventHandler<DatasetImportCompletedEventArgs> _datasetImportCompleted;

        private static EventHandler<SessionDatasetAddedEventArgs> _sessionDatasetAdded;
        private static EventHandler<SessionDatasetCreatedEventArgs> _sessionDatasetCreated;
        private static EventHandler<SessionDatasetRemovedEventArgs> _sessionDatasetRemoved;
        private static EventHandler<SessionQueryResultSavedEventArgs> _sessionQueryResultSaved;

        private static EventHandler<DataFrameCreatedEventArgs> _dataFrameCreated;
        private static EventHandler<DataFrameRemovedEventArgs> _dataFrameRemoved;
        private static EventHandler<DataFrameQueriedEventArgs> _dataFrameQueried;

        private static EventHandler<AlgorithmStartedEventArgs> _algorithmStarted;
        private static EventHandler<AlgorithmCompletedEventArgs> _algorithmCompleted;
        private static EventHandler<PipelineCompletedEventArgs> _pipelineCompleted;

        // ── 订阅（CAS loop） ──────────────────────────────────────────
        // 每个 Subscribe 都接受 onMainThread；传 true 时回调经 DataCoreMainThread 投递，
        // 订阅者因而可以安全调用 Unity API。Unsubscribe 不需要重复传参。

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDatasetCreated(EventHandler<DatasetCreatedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _datasetCreated, handler, onMainThread, nameof(_datasetCreated));
        public static void UnsubscribeDatasetCreated(EventHandler<DatasetCreatedEventArgs> handler)
            => Unsubscribe(ref _datasetCreated, handler, nameof(_datasetCreated));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDatasetDeleted(EventHandler<DatasetDeletedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _datasetDeleted, handler, onMainThread, nameof(_datasetDeleted));
        public static void UnsubscribeDatasetDeleted(EventHandler<DatasetDeletedEventArgs> handler)
            => Unsubscribe(ref _datasetDeleted, handler, nameof(_datasetDeleted));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDatasetLoaded(EventHandler<DatasetLoadedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _datasetLoaded, handler, onMainThread, nameof(_datasetLoaded));
        public static void UnsubscribeDatasetLoaded(EventHandler<DatasetLoadedEventArgs> handler)
            => Unsubscribe(ref _datasetLoaded, handler, nameof(_datasetLoaded));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDatasetSaved(EventHandler<DatasetSavedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _datasetSaved, handler, onMainThread, nameof(_datasetSaved));
        public static void UnsubscribeDatasetSaved(EventHandler<DatasetSavedEventArgs> handler)
            => Unsubscribe(ref _datasetSaved, handler, nameof(_datasetSaved));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDatasetModified(EventHandler<DatasetModifiedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _datasetModified, handler, onMainThread, nameof(_datasetModified));
        public static void UnsubscribeDatasetModified(EventHandler<DatasetModifiedEventArgs> handler)
            => Unsubscribe(ref _datasetModified, handler, nameof(_datasetModified));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDatasetQueried(EventHandler<DatasetQueriedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _datasetQueried, handler, onMainThread, nameof(_datasetQueried));
        public static void UnsubscribeDatasetQueried(EventHandler<DatasetQueriedEventArgs> handler)
            => Unsubscribe(ref _datasetQueried, handler, nameof(_datasetQueried));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDatasetImportCompleted(EventHandler<DatasetImportCompletedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _datasetImportCompleted, handler, onMainThread, nameof(_datasetImportCompleted));
        public static void UnsubscribeDatasetImportCompleted(EventHandler<DatasetImportCompletedEventArgs> handler)
            => Unsubscribe(ref _datasetImportCompleted, handler, nameof(_datasetImportCompleted));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeSessionDatasetAdded(EventHandler<SessionDatasetAddedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _sessionDatasetAdded, handler, onMainThread, nameof(_sessionDatasetAdded));
        public static void UnsubscribeSessionDatasetAdded(EventHandler<SessionDatasetAddedEventArgs> handler)
            => Unsubscribe(ref _sessionDatasetAdded, handler, nameof(_sessionDatasetAdded));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeSessionDatasetCreated(EventHandler<SessionDatasetCreatedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _sessionDatasetCreated, handler, onMainThread, nameof(_sessionDatasetCreated));
        public static void UnsubscribeSessionDatasetCreated(EventHandler<SessionDatasetCreatedEventArgs> handler)
            => Unsubscribe(ref _sessionDatasetCreated, handler, nameof(_sessionDatasetCreated));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeSessionDatasetRemoved(EventHandler<SessionDatasetRemovedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _sessionDatasetRemoved, handler, onMainThread, nameof(_sessionDatasetRemoved));
        public static void UnsubscribeSessionDatasetRemoved(EventHandler<SessionDatasetRemovedEventArgs> handler)
            => Unsubscribe(ref _sessionDatasetRemoved, handler, nameof(_sessionDatasetRemoved));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeSessionQueryResultSaved(EventHandler<SessionQueryResultSavedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _sessionQueryResultSaved, handler, onMainThread, nameof(_sessionQueryResultSaved));
        public static void UnsubscribeSessionQueryResultSaved(EventHandler<SessionQueryResultSavedEventArgs> handler)
            => Unsubscribe(ref _sessionQueryResultSaved, handler, nameof(_sessionQueryResultSaved));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDataFrameCreated(EventHandler<DataFrameCreatedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _dataFrameCreated, handler, onMainThread, nameof(_dataFrameCreated));
        public static void UnsubscribeDataFrameCreated(EventHandler<DataFrameCreatedEventArgs> handler)
            => Unsubscribe(ref _dataFrameCreated, handler, nameof(_dataFrameCreated));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDataFrameRemoved(EventHandler<DataFrameRemovedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _dataFrameRemoved, handler, onMainThread, nameof(_dataFrameRemoved));
        public static void UnsubscribeDataFrameRemoved(EventHandler<DataFrameRemovedEventArgs> handler)
            => Unsubscribe(ref _dataFrameRemoved, handler, nameof(_dataFrameRemoved));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeDataFrameQueried(EventHandler<DataFrameQueriedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _dataFrameQueried, handler, onMainThread, nameof(_dataFrameQueried));
        public static void UnsubscribeDataFrameQueried(EventHandler<DataFrameQueriedEventArgs> handler)
            => Unsubscribe(ref _dataFrameQueried, handler, nameof(_dataFrameQueried));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeAlgorithmStarted(EventHandler<AlgorithmStartedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _algorithmStarted, handler, onMainThread, nameof(_algorithmStarted));
        public static void UnsubscribeAlgorithmStarted(EventHandler<AlgorithmStartedEventArgs> handler)
            => Unsubscribe(ref _algorithmStarted, handler, nameof(_algorithmStarted));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribeAlgorithmCompleted(EventHandler<AlgorithmCompletedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _algorithmCompleted, handler, onMainThread, nameof(_algorithmCompleted));
        public static void UnsubscribeAlgorithmCompleted(EventHandler<AlgorithmCompletedEventArgs> handler)
            => Unsubscribe(ref _algorithmCompleted, handler, nameof(_algorithmCompleted));

        /// <param name="handler">事件处理程序</param>
        /// <param name="onMainThread">是否把回调投递到 Unity 主线程（详见类型说明）</param>
        public static void SubscribePipelineCompleted(EventHandler<PipelineCompletedEventArgs> handler, bool onMainThread = false)
            => Subscribe(ref _pipelineCompleted, handler, onMainThread, nameof(_pipelineCompleted));
        public static void UnsubscribePipelineCompleted(EventHandler<PipelineCompletedEventArgs> handler)
            => Unsubscribe(ref _pipelineCompleted, handler, nameof(_pipelineCompleted));

        // ── 触发事件（原子快照） ──────────────────────────────────────

        public static void RaiseDatasetCreated(IDataSet dataset)
        {
            var handler = Volatile.Read(ref _datasetCreated);
            handler?.Invoke(null, new DatasetCreatedEventArgs(dataset));
        }

        public static void RaiseDatasetDeleted(string datasetName, DataSetKind datasetKind)
        {
            var handler = Volatile.Read(ref _datasetDeleted);
            handler?.Invoke(null, new DatasetDeletedEventArgs(datasetName, datasetKind));
        }

        public static void RaiseDatasetLoaded(IDataSet dataset)
        {
            var handler = Volatile.Read(ref _datasetLoaded);
            handler?.Invoke(null, new DatasetLoadedEventArgs(dataset));
        }

        public static void RaiseDatasetSaved(IDataSet dataset, string filePath)
        {
            var handler = Volatile.Read(ref _datasetSaved);
            handler?.Invoke(null, new DatasetSavedEventArgs(dataset, filePath));
        }

        public static void RaiseDatasetModified(IDataSet dataset, string operation, object additionalData = null)
        {
            var handler = Volatile.Read(ref _datasetModified);
            handler?.Invoke(null, new DatasetModifiedEventArgs(dataset, operation, additionalData));
        }

        public static void RaiseDatasetQueried(IDataSet dataset, string queryType, object queryResult)
        {
            var handler = Volatile.Read(ref _datasetQueried);
            handler?.Invoke(null, new DatasetQueriedEventArgs(dataset, queryType, queryResult));
        }

        /// <summary>
        /// 触发数据集导入完成事件（数据已填充）
        /// </summary>
        public static void RaiseDatasetImportCompleted(IDataSet dataset)
        {
            var handler = Volatile.Read(ref _datasetImportCompleted);
            handler?.Invoke(null, new DatasetImportCompletedEventArgs(dataset));
        }

        public static void RaiseSessionDatasetAdded(ISessionInfo session, IDataSet dataset)
        {
            var handler = Volatile.Read(ref _sessionDatasetAdded);
            handler?.Invoke(null, new SessionDatasetAddedEventArgs(session, dataset));
        }

        public static void RaiseSessionDatasetCreated(ISessionInfo session, IDataSet dataset)
        {
            var handler = Volatile.Read(ref _sessionDatasetCreated);
            handler?.Invoke(null, new SessionDatasetCreatedEventArgs(session, dataset));
        }

        public static void RaiseSessionDatasetRemoved(ISessionInfo session, IDataSet dataset)
        {
            var handler = Volatile.Read(ref _sessionDatasetRemoved);
            handler?.Invoke(null, new SessionDatasetRemovedEventArgs(session, dataset));
        }

        public static void RaiseSessionQueryResultSaved(ISessionInfo session, IDataSet source, IDataSet result)
        {
            var handler = Volatile.Read(ref _sessionQueryResultSaved);
            handler?.Invoke(null, new SessionQueryResultSavedEventArgs(session, source, result));
        }

        public static void RaiseSessionDataFrameCreated(ISessionInfo session, string dataFrameName)
        {
            var handler = Volatile.Read(ref _dataFrameCreated);
            handler?.Invoke(null, new DataFrameCreatedEventArgs(session, dataFrameName));
        }

        public static void RaiseSessionDataFrameRemoved(ISessionInfo session, string dataFrameName)
        {
            var handler = Volatile.Read(ref _dataFrameRemoved);
            handler?.Invoke(null, new DataFrameRemovedEventArgs(session, dataFrameName));
        }

        public static void RaiseDataFrameQueried(ISessionInfo session, string sourceDataFrame, string resultDataset, string queryDescription)
        {
            var handler = Volatile.Read(ref _dataFrameQueried);
            handler?.Invoke(null, new DataFrameQueriedEventArgs(session, sourceDataFrame, resultDataset, queryDescription));
        }

        public static void RaiseAlgorithmStarted(string algorithmName, IDataSet inputDataset)
        {
            var handler = Volatile.Read(ref _algorithmStarted);
            handler?.Invoke(null, new AlgorithmStartedEventArgs(algorithmName, inputDataset));
        }

        public static void RaiseAlgorithmCompleted(
            string algorithmName, IDataSet inputDataset, IDataSet outputDataset,
            bool success, TimeSpan duration, string error = null)
        {
            var handler = Volatile.Read(ref _algorithmCompleted);
            handler?.Invoke(null, new AlgorithmCompletedEventArgs(
                algorithmName, inputDataset, outputDataset, success, duration, error));
        }

        public static void RaisePipelineCompleted(
            string pipelineName, int stepCount, bool success,
            TimeSpan duration, int failedStepIndex = -1)
        {
            var handler = Volatile.Read(ref _pipelineCompleted);
            handler?.Invoke(null, new PipelineCompletedEventArgs(
                pipelineName, stepCount, success, duration, failedStepIndex));
        }

        // ── 清除所有订阅（原子操作） ─────────────────────────────────

        public static void ClearAllSubscriptions()
        {
            Interlocked.Exchange(ref _datasetCreated, null);
            Interlocked.Exchange(ref _datasetDeleted, null);
            Interlocked.Exchange(ref _datasetLoaded, null);
            Interlocked.Exchange(ref _datasetSaved, null);
            Interlocked.Exchange(ref _datasetModified, null);
            Interlocked.Exchange(ref _datasetQueried, null);
            Interlocked.Exchange(ref _datasetImportCompleted, null);
            Interlocked.Exchange(ref _sessionDatasetAdded, null);
            Interlocked.Exchange(ref _sessionDatasetCreated, null);
            Interlocked.Exchange(ref _sessionDatasetRemoved, null);
            Interlocked.Exchange(ref _sessionQueryResultSaved, null);
            Interlocked.Exchange(ref _dataFrameCreated, null);
            Interlocked.Exchange(ref _dataFrameRemoved, null);
            Interlocked.Exchange(ref _dataFrameQueried, null);
            Interlocked.Exchange(ref _algorithmStarted, null);
            Interlocked.Exchange(ref _algorithmCompleted, null);
            Interlocked.Exchange(ref _pipelineCompleted, null);
            _mainThreadWrappers.Clear();
        }

        // ── 辅助方法 ─────────────────────────────────────────────────

        // 主线程包装器注册表：(事件, 原始 handler) → 实际注册进委托链的包装器。
        // Unsubscribe 必须移除同一个包装器实例，因此必须记住它。
        private static readonly ConcurrentDictionary<HandlerKey, Delegate> _mainThreadWrappers
            = new ConcurrentDictionary<HandlerKey, Delegate>();

        private static void Subscribe<T>(ref EventHandler<T> field, EventHandler<T> handler,
            bool onMainThread, string eventName) where T : EventArgs
        {
            if (handler == null) return;

            var effective = onMainThread ? GetOrCreateMainThreadWrapper(eventName, handler) : handler;

            EventHandler<T> current, updated;
            do
            {
                current = field;
                updated = (EventHandler<T>)Delegate.Combine(current, effective);
            }
            while (Interlocked.CompareExchange(ref field, updated, current) != current);
        }

        private static void Unsubscribe<T>(ref EventHandler<T> field, EventHandler<T> handler,
            string eventName) where T : EventArgs
        {
            if (handler == null) return;

            // 若该 handler 曾以主线程模式订阅，必须移除当初注册的包装器而不是 handler 本身。
            var effective = handler;
            if (_mainThreadWrappers.TryRemove(new HandlerKey(eventName, handler), out var wrapper))
                effective = (EventHandler<T>)wrapper;

            EventHandler<T> current, updated;
            do
            {
                current = field;
                updated = (EventHandler<T>)Delegate.Remove(current, effective);
            }
            while (Interlocked.CompareExchange(ref field, updated, current) != current);
        }

        private static EventHandler<T> GetOrCreateMainThreadWrapper<T>(string eventName, EventHandler<T> handler)
            where T : EventArgs
        {
            var key = new HandlerKey(eventName, handler);
            if (_mainThreadWrappers.TryGetValue(key, out var existing))
                return (EventHandler<T>)existing;

            EventHandler<T> wrapper = (sender, args) => DataCoreMainThread.Post(() => handler(sender, args));
            return (EventHandler<T>)_mainThreadWrappers.GetOrAdd(key, wrapper);
        }

        /// <summary>
        /// (事件字段名, 原始 handler) 复合键。两个指向同一 target+method 的委托实例相等，
        /// 因此 <c>Subscribe(OnFoo, true)</c> / <c>Unsubscribe(OnFoo)</c> 这种方法组用法可以正常配对。
        /// </summary>
        private readonly struct HandlerKey : IEquatable<HandlerKey>
        {
            private readonly string _eventName;
            private readonly Delegate _handler;

            public HandlerKey(string eventName, Delegate handler)
            {
                _eventName = eventName;
                _handler = handler;
            }

            public bool Equals(HandlerKey other)
                => string.Equals(_eventName, other._eventName, StringComparison.Ordinal)
                   && Equals(_handler, other._handler);

            public override bool Equals(object obj) => obj is HandlerKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = _eventName?.GetHashCode() ?? 0;
                    return (hash * 397) ^ (_handler?.GetHashCode() ?? 0);
                }
            }
        }
    }
}
