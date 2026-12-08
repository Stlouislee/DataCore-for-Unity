using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace AroAro.DataCore.Editor.Studio
{
    /// <summary>
    /// A connection operation running without blocking the editor (DX §5 E3): the task runs on its own; the
    /// editor polls it once per update, shows progress, and applies the result on the main thread. Nothing here
    /// waits for a task, so transports that complete on the main thread (UnityWebRequest) keep working.
    /// </summary>
    internal sealed class EditorOperation
    {
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Action<Task> _done;
        private readonly Action _repaint;
        private Task _task;

        private EditorOperation(string label, Action<Task> done, Action repaint) { Label = label; _done = done; _repaint = repaint; }

        public string Label { get; }
        public bool IsRunning { get; private set; } = true;
        public TimeSpan Elapsed => _clock.Elapsed;
        public Exception Error { get; private set; }
        public bool Cancelled { get; private set; }

        /// <summary>Starts <paramref name="work"/>; <paramref name="done"/> runs on the main thread when it ends (also when it failed).</summary>
        public static EditorOperation Start(string label, Func<CancellationToken, Task> work, Action<Task> done, Action repaint = null)
        {
            var op = new EditorOperation(label, done, repaint);
            try { op._task = work(op._cts.Token) ?? Task.CompletedTask; }
            catch (Exception ex) { op._task = Task.FromException(ex); }
            EditorApplication.update += op.Poll;
            lock (Running) Running.Add(op);
            return op;
        }

        private static readonly System.Collections.Generic.HashSet<EditorOperation> Running = new System.Collections.Generic.HashSet<EditorOperation>();

        /// <summary>The operations still running.</summary>
        internal static int RunningCount { get { lock (Running) return Running.Count; } }

        /// <summary>Cancels every running operation (before a domain reload disposes the contexts they work on). Does not wait.</summary>
        internal static void CancelAll()
        {
            EditorOperation[] all;
            lock (Running) all = new System.Collections.Generic.List<EditorOperation>(Running).ToArray();
            foreach (var op in all) op.Cancel();
        }

        public void Cancel() { if (IsRunning) try { _cts.Cancel(); } catch (ObjectDisposedException) { } }

        private int _ticks;

        private void Poll()
        {
            if (!_task.IsCompleted)
            {
                if (++_ticks % 15 == 0) _repaint?.Invoke();      // the elapsed time moves
                return;
            }
            EditorApplication.update -= Poll;
            lock (Running) Running.Remove(this);
            IsRunning = false;
            _clock.Stop();
            Cancelled = _task.IsCanceled;
            Error = _task.IsFaulted ? Unwrap(_task.Exception) : null;
            try { _done?.Invoke(_task); }
            finally { _cts.Dispose(); _repaint?.Invoke(); }
        }

        private static Exception Unwrap(AggregateException ex) => ex?.InnerExceptions.Count == 1 ? ex.InnerException : ex;
    }
}
