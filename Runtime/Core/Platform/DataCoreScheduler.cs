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

        /// <summary>Offload to the thread pool (the default).</summary>
        public static void UseThreadPool()
        {
            _offload = ThreadPoolOffload;
            UsesBackgroundThreads = true;
        }

        /// <summary>Run work on the calling thread, for platforms without threads.</summary>
        public static void UseInline()
        {
            _offload = InlineOffload;
            UsesBackgroundThreads = false;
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
