using System;
using System.Collections.Concurrent;
using System.Threading;

namespace AroAro.DataCore.Events
{
    /// <summary>
    /// 主线程调度器 — 把回调从后台线程搬回 Unity 主线程。
    /// </summary>
    /// <remarks>
    /// <para>DataCore 的写操作可以发生在任意线程（例如 <c>AddRowsAsync</c> 内部的 <c>Task.Run</c>），
    /// 因此事件默认也在那个线程上触发。订阅者若在回调里调用 Unity API（<c>Instantiate</c>、
    /// <c>transform</c>、<c>Debug.Log</c> 之外的绝大多数 API），在 Android / IL2CPP（Meta Quest）
    /// 上会直接崩溃而不是抛异常。此类型提供可选的主线程投递。</para>
    ///
    /// <para><b>Guarantee.</b> <see cref="Post"/> 的行为完全由"是否已捕获主线程"决定：</para>
    /// <list type="bullet">
    /// <item><description><b>未捕获</b>（编辑器脚本、单元测试、headless、没有 player loop 的宿主）：
    /// 回调 <b>同步、原地</b> 执行。语义与不使用调度器时完全一致，不会有回调被丢弃或推迟。</description></item>
    /// <item><description><b>已捕获且当前就是主线程</b>：回调 <b>同步、原地</b> 执行，不引入一帧延迟。</description></item>
    /// <item><description><b>已捕获且当前是后台线程</b>：回调被 <c>Post</c> 到捕获时的
    /// <see cref="SynchronizationContext"/>，在下一次主线程 pump 时异步执行。</description></item>
    /// <item><description>已捕获线程但 <b>没有</b> <see cref="SynchronizationContext"/>（罕见的自定义宿主）：
    /// 回调进入内部队列，由宿主调用 <see cref="Pump"/> 排空。</description></item>
    /// </list>
    ///
    /// <para><b>无硬依赖。</b> 本类型只使用 BCL 的 <see cref="SynchronizationContext"/>。
    /// Unity 集成（<c>UnityHostBootstrap</c>）在运行时启动时捕获主线程；不存在时
    /// （纯 .NET 测试宿主）什么都不会发生，一切退化为同步调用。</para>
    ///
    /// <para><b>Manual hosts.</b> 编辑器工具或测试可以显式调用 <see cref="Capture()"/>
    /// 把当前线程登记为主线程，并周期性调用 <see cref="Pump"/>。</para>
    ///
    /// <para><b>Exceptions.</b> 通过本调度器投递的回调抛出的异常 <b>不会</b> 冒泡到触发事件的代码
    /// （后台线程上根本无处可冒泡），而是交给 <see cref="ExceptionHandler"/>；未设置时按 <see cref="RethrowUnhandled"/> 决定重新抛出（默认）或写入 <c>DataCoreLog</c>（Unity 宿主下即 Unity 控制台）。
    /// 未选择主线程投递的订阅者行为不变 —— 异常照常向调用方传播。</para>
    /// </remarks>
    public static class DataCoreMainThread
    {
        private static SynchronizationContext _context;
        private static int _mainThreadId = -1;
        private static readonly ConcurrentQueue<Action> _deferred = new ConcurrentQueue<Action>();

        /// <summary>
        /// 未捕获主线程时，<see cref="Post"/> 中回调抛出的异常由此委托上报。
        /// 未设置时见 <see cref="RethrowUnhandled"/>。
        /// </summary>
        public static Action<Exception> ExceptionHandler { get; set; }

        /// <summary>
        /// 是否已经登记过主线程。为 <c>false</c> 时 <see cref="Post"/> 一律同步执行。
        /// </summary>
        public static bool IsCaptured => Volatile.Read(ref _mainThreadId) != -1;

        /// <summary>
        /// 当前线程是否是已登记的主线程。未登记时恒为 <c>true</c>（"一切都是主线程"）。
        /// </summary>
        public static bool IsMainThread
        {
            get
            {
                var id = Volatile.Read(ref _mainThreadId);
                return id == -1 || Thread.CurrentThread.ManagedThreadId == id;
            }
        }

        /// <summary>
        /// 内部队列中待 <see cref="Pump"/> 的回调数量（仅在没有 SynchronizationContext 的宿主上非零）。
        /// </summary>
        public static int PendingCount => _deferred.Count;

        /// <summary>
        /// 把 <b>当前线程</b> 登记为主线程，并捕获其 <see cref="SynchronizationContext"/>。
        /// 必须在主线程上调用。Unity 运行时会自动调用一次。
        /// </summary>
        public static void Capture() => Capture(SynchronizationContext.Current);

        /// <summary>
        /// 把当前线程登记为主线程，并使用显式提供的同步上下文。
        /// </summary>
        /// <param name="context">
        /// 用于投递的同步上下文；传 <c>null</c> 表示宿主自行调用 <see cref="Pump"/>。
        /// </param>
        public static void Capture(SynchronizationContext context)
        {
            Volatile.Write(ref _context, context);
            Volatile.Write(ref _mainThreadId, Thread.CurrentThread.ManagedThreadId);
        }

        /// <summary>
        /// 撤销登记，回到"一切同步执行"的状态。测试的 teardown 应调用此方法。
        /// </summary>
        public static void Reset()
        {
            Volatile.Write(ref _mainThreadId, -1);
            Volatile.Write(ref _context, null);
            while (_deferred.TryDequeue(out _)) { }
        }

        /// <summary>
        /// 在主线程上执行回调。语义见类型说明 —— 未捕获主线程或已在主线程上时为同步调用。
        /// </summary>
        public static void Post(Action action)
        {
            if (action == null) return;

            if (IsMainThread)
            {
                Invoke(action);
                return;
            }

            var context = Volatile.Read(ref _context);
            if (context != null)
            {
                context.Post(state => Invoke((Action)state), action);
                return;
            }

            _deferred.Enqueue(action);
        }

        /// <summary>
        /// 排空内部队列。仅在登记了主线程但没有 <see cref="SynchronizationContext"/> 的宿主上需要，
        /// 必须在主线程上调用。
        /// </summary>
        /// <param name="maxActions">本次最多执行的回调数量（防止无限占用一帧）。</param>
        /// <returns>实际执行的回调数量。</returns>
        public static int Pump(int maxActions = int.MaxValue)
        {
            int executed = 0;
            while (executed < maxActions && _deferred.TryDequeue(out var action))
            {
                Invoke(action);
                executed++;
            }
            return executed;
        }

        private static void Invoke(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                var handler = ExceptionHandler;
                if (handler != null)
                {
                    handler(ex);
                    return;
                }
                if (RethrowUnhandled) throw;
                AroAro.DataCore.Platform.DataCoreLog.Exception(ex);
            }
        }

        /// <summary>
        /// When no <see cref="ExceptionHandler"/> is set: <c>true</c> rethrows a callback's exception
        /// to the caller (the default, so tests and headless hosts see failures); <c>false</c> logs it
        /// through <see cref="AroAro.DataCore.Platform.DataCoreLog"/>. The Unity integration sets
        /// <c>false</c> so a faulty subscriber cannot crash the player loop.
        /// </summary>
        public static bool RethrowUnhandled { get; set; } = true;
    }
}
