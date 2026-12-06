#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using UnityEngine;
using System;
using System.Collections.Generic;
using AroAro.DataCore.Events;

namespace AroAro.DataCore.Examples
{
    /// <summary>
    /// 事件监听示例
    /// </summary>
    public class EventListenerExample
    {
        /// <summary>
        /// 使用 ClearAllSubscriptions 的传统方式（全局清除）
        /// </summary>
        public static void RunExample()
        {
            Debug.Log("=== 事件监听示例 ===");

            // 订阅事件
            DataCoreEventManager.SubscribeDatasetCreated(OnDatasetCreated);
            DataCoreEventManager.SubscribeDatasetModified(OnDatasetModified);
            DataCoreEventManager.SubscribeSessionDatasetAdded(OnSessionDatasetAdded);
            DataCoreEventManager.SubscribeSessionDatasetCreated(OnSessionDatasetCreated);
            DataCoreEventManager.SubscribeSessionQueryResultSaved(OnSessionQueryResultSaved);

            try
            {
                // 创建数据存储和会话
                using var store = new DataCoreStore();
                var session = store.SessionManager.CreateSession("EventTestSession");

                // 触发数据集创建事件
                Debug.Log("创建数据集...");
                var dataset = store.CreateTabular("TestDataset");

                // 触发会话数据集创建事件
                Debug.Log("在会话中创建数据集...");
                var sessionDataset = session.CreateDataset("SessionDataset", DataSetKind.Tabular);

                // 触发会话数据集添加事件
                Debug.Log("在会话中打开数据集副本...");
                var copy = session.OpenDataset("TestDataset", "TestCopy");

                // 触发数据集修改事件
                Debug.Log("修改数据集...");
                // 这里可以添加实际的数据修改操作

                // 触发会话查询结果保存事件
                Debug.Log("保存查询结果...");
                var queryResult = session.SaveQueryResult("TestCopy", ds => ds.WithName("QueryResult"), "QueryResult");

                Debug.Log("事件监听完成");
            }
            finally
            {
                // 清理事件订阅（保留 ClearAllSubscriptions 以保持向后兼容）
                DataCoreEventManager.ClearAllSubscriptions();
            }
        }

        private static void OnDatasetCreated(object sender, DatasetCreatedEventArgs e)
        {
            Debug.Log($"[事件] 数据集创建: {e.Dataset.Name} ({e.Dataset.Kind})");
        }

        private static void OnDatasetModified(object sender, DatasetModifiedEventArgs e)
        {
            Debug.Log($"[事件] 数据集修改: {e.DatasetName} - {e.Operation}");
        }

        private static void OnSessionDatasetAdded(object sender, SessionDatasetAddedEventArgs e)
        {
            Debug.Log($"[事件] 会话数据集添加: 会话={e.Session.Name}, 数据集={e.Dataset.Name}");
        }

        private static void OnSessionDatasetCreated(object sender, SessionDatasetCreatedEventArgs e)
        {
            Debug.Log($"[事件] 会话数据集创建: 会话={e.Session.Name}, 数据集={e.Dataset.Name}");
        }

        private static void OnSessionQueryResultSaved(object sender, SessionQueryResultSavedEventArgs e)
        {
            Debug.Log($"[事件] 会话查询结果保存: 会话={e.Session.Name}, 源={e.Source.Name}, 结果={e.Result.Name}");
        }

        /// <summary>
        /// 使用 EventSubscriptionScope 的作用域订阅方式（不影响全局事件系统）
        /// </summary>
        public static void RunScopedExample()
        {
            Debug.Log("=== 作用域事件订阅示例 ===");

            using (var scope = new EventSubscriptionScope())
            {
                scope.Subscribe<DatasetCreatedEventArgs>(
                    handler => DataCoreEventManager.SubscribeDatasetCreated(handler),
                    handler => DataCoreEventManager.UnsubscribeDatasetCreated(handler),
                    OnDatasetCreated);

                scope.Subscribe<DatasetModifiedEventArgs>(
                    handler => DataCoreEventManager.SubscribeDatasetModified(handler),
                    handler => DataCoreEventManager.UnsubscribeDatasetModified(handler),
                    OnDatasetModified);

                using var store = new DataCoreStore();
                var dataset = store.CreateTabular("ScopedTest");

                // scope.Dispose() 时自动取消以上所有订阅，不会影响其他模块的事件监听
            }
        }

        /// <summary>
        /// 主线程投递示例 —— 回调里要调用 Unity API 时必须这样订阅。
        /// </summary>
        /// <remarks>
        /// 异步写入（<c>AddRowsAsync</c> / <c>ImportFromCsvAsync</c> …）会在线程池线程上触发事件。
        /// 在后台线程调用 Unity API 在 Android / IL2CPP（Meta Quest）上是 <b>直接崩溃</b>，
        /// 既不抛异常也不打日志。传 <c>onMainThread: true</c> 即可让 DataCore 负责搬运。
        /// </remarks>
        public static async System.Threading.Tasks.Task RunMainThreadExampleAsync()
        {
            Debug.Log("=== 主线程事件投递示例 ===");

            DataCoreEventManager.SubscribeDatasetModified(OnModifiedTouchesUnityApi, onMainThread: true);
            try
            {
                using var store = new DataCoreStore();
                var dataset = store.CreateTabular("MainThreadTest");

                // 这次写入发生在后台线程上，但下面的回调会在主线程上执行
                await dataset.AddRowsAsync(new IDictionary<string, object>[]
                {
                    new Dictionary<string, object> { ["id"] = 1, ["name"] = "a" },
                    new Dictionary<string, object> { ["id"] = 2, ["name"] = "b" },
                });
            }
            finally
            {
                // 取消订阅时无需重复传 onMainThread —— 管理器记得当初注册的包装器
                DataCoreEventManager.UnsubscribeDatasetModified(OnModifiedTouchesUnityApi);
            }
        }

        private static void OnModifiedTouchesUnityApi(object sender, DatasetModifiedEventArgs e)
        {
            // 安全：本回调保证运行在 Unity 主线程上（存在 player loop 时）
            var go = new GameObject($"Row-{e.Operation}");
            UnityEngine.Object.Destroy(go);
            Debug.Log($"[事件/主线程] {e.DatasetName} - {e.Operation}");
        }
    }
}