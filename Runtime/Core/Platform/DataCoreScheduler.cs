using System;
using System.Threading;
using System.Threading.Tasks;

namespace AroAro.DataCore.Platform
{
    /// <summary>
    /// Where Core runs work it does not want on the caller's thread.
    /// </summary>
    /// <remarks>
    /// Core never calls <see cref="Task.Run(Action)"/> directly: on platforms without threads
    /// (WebGL) the thread pool is not there to run it. The default offloads to the thread pool;
    /// a host without threads installs <see cref="InlineOffload"/>, which runs the work on the
    /// calling thread and still honours cancellation.
    /// </remarks>
    public static class DataCoreScheduler
    {
        private static volatile Func<Func<object>, CancellationToken, Task<object>> _offload = ThreadPoolOffload;

        /// <summary>True when work is offloaded to background threads.</summary>
        public static bool UsesBackgroundThreads { get; private set; } = true;

        /// <summary>Runs <paramref name="work"/> where the host says background work runs.</summary>
        /// <remarks>For asynchronous work use <see cref="RunAsync{T}"/>; passing an async lambda here yields a nested task.</remarks>
        public static async Task<T> Run<T>(Func<T> work, CancellationToken ct = default)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            object result = await _offload(() => work(), ct).ConfigureAwait(false);
            return (T)result;
        }

        /// <summary>Runs <paramref name="work"/> where the host says background work runs.</summary>
        public static Task Run(Action work, CancellationToken ct = default)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            return Run<object>(() => { work(); return null; }, ct);
        }

        /// <summary>Starts asynchronous <paramref name="work"/> where background work runs and awaits it (unwraps the inner task).</summary>
        public static async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            var inner = await Run(work, ct).ConfigureAwait(false);
            return await inner.ConfigureAwait(false);
        }

        /// <summary>Offload to the thread pool (the default).</summary>
        public static void UseThreadPool()
        {
            _offload = ThreadPoolOffload;
            UsesBackgroundThreads = true;
        }

        /// <summary>
        /// Run work on the calling thread, for platforms without threads. Timers then fire only
        /// when the host calls <see cref="PumpTimers"/> (the Unity integration does so every frame).
        /// </summary>
        public static void UseInline()
        {
            _offload = InlineOffload;
            UsesBackgroundThreads = false;
        }

        // ── Timers ─────────────────────────────────────────────────

        private static readonly object TimerSync = new object();
        private static readonly System.Collections.Generic.List<PumpedTimer> PumpedTimers = new System.Collections.Generic.List<PumpedTimer>();

        /// <summary>
        /// Creates a one-shot, re-armable timer. With background threads it is a thread-pool
        /// timer; without them it fires from <see cref="PumpTimers"/>.
        /// </summary>
        public static IDataTimer CreateTimer(Action callback)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            if (UsesBackgroundThreads) return new ThreadPoolTimer(callback);
            var t = new PumpedTimer(callback);
            lock (TimerSync) PumpedTimers.Add(t);
            return t;
        }

        /// <summary>Fires pumped timers that are due. Call regularly on hosts without threads.</summary>
        public static void PumpTimers()
        {
            PumpedTimer[] due;
            long now = Environment.TickCount;
            lock (TimerSync)
            {
                PumpedTimers.RemoveAll(t => t.Disposed);
                due = PumpedTimers.FindAll(t => t.IsDue(now)).ToArray();
            }
            foreach (var t in due) t.Fire();
        }

        private sealed class ThreadPoolTimer : IDataTimer
        {
            private readonly Timer _timer;
            public ThreadPoolTimer(Action callback) { _timer = new Timer(_ => callback(), null, Timeout.Infinite, Timeout.Infinite); }
            public void Schedule(int dueMilliseconds) => _timer.Change(dueMilliseconds, Timeout.Infinite);
            public void Cancel() => _timer.Change(Timeout.Infinite, Timeout.Infinite);
            public void Dispose() => _timer.Dispose();
        }

        private sealed class PumpedTimer : IDataTimer
        {
            private readonly Action _callback;
            private long _dueAt;
            private bool _armed;
            public PumpedTimer(Action callback) { _callback = callback; }
            public bool Disposed { get; private set; }
            public bool IsDue(long now) { lock (this) return _armed && !Disposed && unchecked(now - _dueAt) >= 0; }
            public void Schedule(int dueMilliseconds) { lock (this) { _dueAt = unchecked(Environment.TickCount + dueMilliseconds); _armed = true; } }
            public void Cancel() { lock (this) _armed = false; }
            public void Dispose() { lock (this) { Disposed = true; _armed = false; } }

            public void Fire()
            {
                lock (this) { if (!_armed || Disposed) return; _armed = false; }
                try { _callback(); }
                catch (Exception ex) { DataCoreLog.Exception(ex); }
            }
        }

        private static Task<object> ThreadPoolOffload(Func<object> work, CancellationToken ct)
            => Task.Run(work, ct);

        /// <summary>Runs the work synchronously on the calling thread.</summary>
        public static Task<object> InlineOffload(Func<object> work, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<object>(ct);
            try { return Task.FromResult(work()); }
            catch (OperationCanceledException oce) when (oce.CancellationToken == ct) { return Task.FromCanceled<object>(ct); }
            catch (Exception ex) { return Task.FromException<object>(ex); }
        }
    }
}

namespace AroAro.DataCore.Platform
{
    /// <summary>A one-shot timer that can be re-armed; see <see cref="DataCoreScheduler.CreateTimer"/>.</summary>
    public interface IDataTimer : IDisposable
    {
        /// <summary>Fires once after <paramref name="dueMilliseconds"/>, replacing any pending schedule.</summary>
        void Schedule(int dueMilliseconds);

        /// <summary>Cancels a pending firing.</summary>
        void Cancel();
    }
}
