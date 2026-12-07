using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore.Compute
{
    /// <summary>
    /// Tells a sliced operator when its current slice has used its time (SPEC §18 Cooperative
    /// Scheduling). On platforms with threads it is never due, so the same code runs straight through.
    /// </summary>
    public sealed class OperatorSlicer
    {
        /// <summary>A slicer that is never due: the operator runs to the end in one go.</summary>
        public static readonly OperatorSlicer Never = new OperatorSlicer(TimeSpan.Zero);

        private readonly long _quantum;
        private long _start;
        private int _ticks;

        /// <param name="quantum">Time per slice; zero for never.</param>
        public OperatorSlicer(TimeSpan quantum)
        {
            _quantum = quantum <= TimeSpan.Zero ? 0 : Math.Max(1, (long)(quantum.TotalSeconds * Stopwatch.Frequency));
            _start = Stopwatch.GetTimestamp();
        }

        /// <summary>True when slices are cut (the operator runs cooperatively on the main thread).</summary>
        public bool IsCooperative => _quantum > 0;

        /// <summary>Time per slice.</summary>
        public TimeSpan Quantum => TimeSpan.FromSeconds((double)_quantum / Stopwatch.Frequency);

        /// <summary>True when the slice's time is used up. Reads the clock: call it after units of work of a microsecond or more.</summary>
        public bool Due => _quantum > 0 && Stopwatch.GetTimestamp() - _start >= _quantum;

        /// <summary>Like <see cref="Due"/>, but reads the clock only every 64th call: for tight loops.</summary>
        public bool Tick()
        {
            if (_quantum == 0 || ++_ticks < 64) return false;
            _ticks = 0;
            return Stopwatch.GetTimestamp() - _start >= _quantum;
        }

        /// <summary>Starts a new slice (called by the driver before each step).</summary>
        public void BeginSlice()
        {
            _start = Stopwatch.GetTimestamp();
            _ticks = 0;
        }
    }

    /// <summary>
    /// An operator whose work is a sequence of short steps (SPEC §18): <see cref="Slices"/> yields
    /// <c>null</c> between steps and the result last. Where there are no threads (WebGL) jobs of
    /// such operators run on the frame loop a step at a time within <see cref="Reactive.DataCoreFrameLoop.Budget"/>,
    /// with progress and cancellation as usual; elsewhere the steps run straight through.
    /// </summary>
    public interface ISlicedOperator : IDataOperator
    {
        /// <summary>Steps of the run: <c>null</c> to yield, the result last. Check <see cref="OperatorContext.Slicer"/> to know when to yield.</summary>
        IEnumerable<OperatorResult> Slices(OperatorContext context, CancellationToken ct);
    }

    /// <summary>Base for operators written as slices; <see cref="OperatorBase.ExecuteAsync"/> runs the slices to the end.</summary>
    public abstract class SlicedOperatorBase : OperatorBase, ISlicedOperator
    {
        public IEnumerable<OperatorResult> Slices(OperatorContext context, CancellationToken ct) => Run(context, ct);

        /// <summary>The operator's work: yield <c>null</c> when <c>context.Slicer</c> is due, and the result last.</summary>
        protected abstract IEnumerable<OperatorResult> Run(OperatorContext context, CancellationToken ct);

        protected sealed override OperatorResult Execute(OperatorContext context, CancellationToken ct)
        {
            foreach (var r in Run(context, ct))
                if (r != null) return r;
            throw new OperatorException($"Operator '{Descriptor.Name}' produced no result.");
        }
    }

    /// <summary>Drives a sliced job on the frame loop: one step per <see cref="MoveNext"/>.</summary>
    internal sealed class CooperativeJob : IEnumerator
    {
        private readonly ISlicedOperator _op;
        private readonly OperatorContext _ctx;
        private readonly DataJob _job;
        private readonly CancellationToken _ct;
        private readonly Func<OperatorResult, OperatorResult> _succeeded;
        private readonly Action<Exception, bool> _failed;
        private readonly TaskCompletionSource<OperatorResult> _done = new TaskCompletionSource<OperatorResult>();
        private IEnumerator<OperatorResult> _steps;
        private bool _finished;

        public CooperativeJob(ISlicedOperator op, OperatorContext ctx, DataJob job, CancellationToken ct,
            Func<OperatorResult, OperatorResult> succeeded, Action<Exception, bool> failed)
        {
            _op = op; _ctx = ctx; _job = job; _ct = ct; _succeeded = succeeded; _failed = failed;
        }

        public Task<OperatorResult> Task => _done.Task;

        private long _longest;

        /// <summary>Steps taken so far (diagnostics).</summary>
        public int Steps { get; private set; }

        /// <summary>The longest step so far (diagnostics: how well the operator slices).</summary>
        public TimeSpan LongestStep => TimeSpan.FromSeconds((double)_longest / Stopwatch.Frequency);

        public int LongestStepIndex { get; private set; }

        public object Current => null;
        public void Reset() => throw new NotSupportedException();

        /// <summary>One step; false when the job has finished.</summary>
        public bool MoveNext()
        {
            lock (this)
            {
                if (_finished) return false;
                OperatorResult result = null;
                Exception error = null;
                bool cancelled = false;
                try
                {
                    if (_steps == null)
                    {
                        _job.Started();
                        _steps = _op.Slices(_ctx, _ct).GetEnumerator();
                    }
                    _ct.ThrowIfCancellationRequested();
                    _ctx.Slicer.BeginSlice();
                    Steps++;
                    long t0 = Stopwatch.GetTimestamp();
                    bool more = _steps.MoveNext();
                    long dt = Stopwatch.GetTimestamp() - t0;
                    if (dt > _longest) { _longest = dt; LongestStepIndex = Steps; }
                    if (!more) throw new OperatorException($"Operator '{_op.Descriptor.Name}' produced no result.");
                    if (_steps.Current == null) return true;
                    _ct.ThrowIfCancellationRequested();
                    result = _succeeded(_steps.Current);
                }
                catch (OperationCanceledException ex) { error = ex; cancelled = true; }
                catch (Exception ex) { error = ex; }
                _finished = true;
                try { _steps?.Dispose(); } catch (Exception ex) { DataCoreLog.Exception(ex); }
                if (error != null) _failed(error, cancelled);
                // Complete with no synchronization context, so continuations that do not capture one
                // (ConfigureAwait(false)) run inline: under the host's context they would be queued to a
                // thread pool, which a platform without threads does not run.
                var context = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(null);
                try
                {
                    if (error == null) _done.TrySetResult(result);
                    else if (cancelled) _done.TrySetCanceled(_ct.IsCancellationRequested ? _ct : new CancellationToken(true));
                    else _done.TrySetException(error);
                }
                finally { SynchronizationContext.SetSynchronizationContext(context); }
                return false;
            }
        }

        /// <summary>Runs the remaining steps now (blocking waits on hosts without threads).</summary>
        public void RunToEnd()
        {
            while (MoveNext()) { }
        }
    }

    /// <summary>Small helpers for sliced operators.</summary>
    internal static class Sliced
    {
        /// <summary>
        /// A stable merge sort in slices: the same order as <c>OrderBy</c> with the same comparison
        /// (a stable sort's result is fully determined), without one long step for a large list.
        /// </summary>
        public static IEnumerable<OperatorResult> Sort<T>(List<T> items, Comparison<T> compare, OperatorSlicer s)
        {
            int n = items.Count;
            if (n < 2) yield break;
            var a = items.ToArray();
            var b = new T[n];
            for (int width = 1; width < n; width *= 2)
            {
                for (int lo = 0; lo < n; lo += 2 * width)
                {
                    int mid = Math.Min(lo + width, n), hi = Math.Min(lo + 2 * width, n), i = lo, j = mid, k = lo;
                    while (i < mid && j < hi)
                    {
                        b[k++] = compare(a[j], a[i]) < 0 ? a[j++] : a[i++];   // ties take the left (earlier) element: stable
                        if (s.Tick()) yield return null;
                    }
                    while (i < mid) b[k++] = a[i++];
                    while (j < hi) b[k++] = a[j++];
                }
                var t = a; a = b; b = t;
            }
            items.Clear();
            items.AddRange(a);
        }

        /// <summary>Like <see cref="RowSet.Build"/>, normalizing in slices; <paramref name="done"/> receives the set.</summary>
        public static IEnumerable<OperatorResult> Build(Schema schema, IEnumerable<object[]> rows, OperatorSlicer s, Action<RowSet> done)
        {
            var list = new List<object[]>();
            foreach (var r in rows)
            {
                list.Add(schema.Fields.Select((f, i) => DataValues.Normalize(r[i], f.Type)).ToArray());
                if (s.Tick()) yield return null;
            }
            done(new RowSet(schema, list));
        }
    }
}
