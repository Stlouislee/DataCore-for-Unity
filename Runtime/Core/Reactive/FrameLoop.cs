using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore.Reactive
{
    /// <summary>
    /// Work that must run on the application's main thread within a per-frame time budget
    /// (SPEC §18: "每帧可用于数据结果应用的时间预算", e.g. 2 ms at 60 FPS): delivering view updates to
    /// subscribers that asked for the main thread, and cooperative computation on platforms without
    /// threads. The Unity integration calls <see cref="Pump()"/> once per frame; other hosts call it
    /// from their own loop.
    /// </summary>
    /// <remarks>The budget is a target, not a guarantee: one item that runs long is not interrupted.</remarks>
    public static class DataCoreFrameLoop
    {
        private static readonly object Sync = new object();
        private static readonly Queue<Action> Actions = new Queue<Action>();
        private static readonly List<IEnumerator> Work = new List<IEnumerator>();
        private static long _budgetTicks = TimeSpan.FromMilliseconds(2).Ticks;

        /// <summary>Main-thread time per frame for DataCore work. Default 2 ms.</summary>
        public static TimeSpan Budget
        {
            get => TimeSpan.FromTicks(System.Threading.Interlocked.Read(ref _budgetTicks));
            set => System.Threading.Interlocked.Exchange(ref _budgetTicks, Math.Max(0, value.Ticks));
        }

        /// <summary>Time the last <see cref="Pump()"/> used (diagnostics).</summary>
        public static TimeSpan LastFrameTime { get; private set; }

        public static int Pending { get { lock (Sync) return Actions.Count + Work.Count; } }

        /// <summary>True while <paramref name="work"/> is queued (tests: other work may share the loop, so counts do not tell).</summary>
        internal static bool IsQueued(IEnumerator work) { lock (Sync) return Work.Contains(work); }

        /// <summary>Queues an action for the next frames.</summary>
        public static void Post(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            lock (Sync) Actions.Enqueue(action);
        }

        /// <summary>Queues a cooperative task: each <c>MoveNext</c> is one slice of work.</summary>
        public static void Run(IEnumerator work)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            lock (Sync) Work.Add(work);
        }

        /// <summary>Runs queued work for at most <see cref="Budget"/>.</summary>
        public static void Pump() => Pump(Budget);

        public static void Pump(TimeSpan budget)
        {
            var sw = Stopwatch.StartNew();
            do
            {
                Action a = null;
                IEnumerator w = null;
                lock (Sync)
                {
                    if (Actions.Count > 0) a = Actions.Dequeue();
                    else if (Work.Count > 0) { w = Work[0]; Work.RemoveAt(0); }
                    else break;
                }
                try
                {
                    if (a != null) a();
                    else if (w.MoveNext()) lock (Sync) Work.Add(w); // more slices: back of the line
                }
                catch (Exception ex) { DataCoreLog.Exception(ex); }
            } while (sw.Elapsed < budget);
            LastFrameTime = sw.Elapsed;
        }

        /// <summary>Runs everything queued, ignoring the budget (tests, headless hosts, shutdown).</summary>
        public static void Drain(int maxSlices = 1_000_000)
        {
            for (int i = 0; i < maxSlices && Pending > 0; i++) Pump(TimeSpan.FromTicks(1));
        }
    }
}
