using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore.Reactive
{
    /// <summary>Lifecycle state of a <see cref="DataView"/> (SPEC §8.3).</summary>
    public enum ViewState
    {
        /// <summary>Never computed (or its result was released).</summary>
        Unloaded,
        Computing,
        Ready,
        /// <summary>An input changed; the result shown is the previous one.</summary>
        Stale,
        Failed,
        Cancelled
    }

    public enum RefreshMode
    {
        /// <summary>Recompute when an input changes (if someone is subscribed; otherwise on next read).</summary>
        Auto,
        /// <summary>Only on <see cref="DataView.Refresh"/>.</summary>
        Manual,
        /// <summary>On a fixed interval (for inputs DataCore cannot observe, e.g. remote sources).</summary>
        Interval,
        /// <summary>Only when the result is read while stale.</summary>
        OnDemand
    }

    /// <summary>When and how a view recomputes (SPEC §8.2, §8.3).</summary>
    public sealed class RefreshPolicy
    {
        public RefreshMode Mode { get; set; } = RefreshMode.Auto;

        /// <summary>Wait this long after the last input change before recomputing (coalesces bursts).</summary>
        public TimeSpan Debounce { get; set; }

        /// <summary>At least this long between the starts of two computations (throttle).</summary>
        public TimeSpan MinInterval { get; set; }

        /// <summary>For <see cref="RefreshMode.Interval"/>.</summary>
        public TimeSpan Interval { get; set; }

        /// <summary>A result older than this counts as stale even if no input changed (cache TTL).</summary>
        public TimeSpan? TimeToLive { get; set; }

        /// <summary>Query options (limits, timeout, pushdown) for each computation.</summary>
        public QueryOptions QueryOptions { get; set; }

        public static RefreshPolicy Auto => new RefreshPolicy();
        public static RefreshPolicy Manual => new RefreshPolicy { Mode = RefreshMode.Manual };
        public static RefreshPolicy OnDemand => new RefreshPolicy { Mode = RefreshMode.OnDemand };
        public static RefreshPolicy Every(TimeSpan interval) => new RefreshPolicy { Mode = RefreshMode.Interval, Interval = interval };

        internal string Key => $"{Mode}|{Debounce.Ticks}|{MinInterval.Ticks}|{Interval.Ticks}|{TimeToLive?.Ticks}";
    }

    /// <summary>What subscribers receive (SPEC §8.3: result, versions, status, freshness).</summary>
    public sealed class ViewUpdate
    {
        internal ViewUpdate(DataView view, QueryResult result, long outputVersion, ViewState state, Exception error,
            IReadOnlyDictionary<string, long> inputVersions, bool isStale)
        {
            View = view;
            Result = result;
            OutputVersion = outputVersion;
            State = state;
            Error = error;
            InputVersions = inputVersions;
            IsStale = isStale;
        }

        public DataView View { get; }

        /// <summary>The latest good result (kept when a recomputation fails or is pending).</summary>
        public QueryResult Result { get; }
        public long OutputVersion { get; }
        public ViewState State { get; }
        public Exception Error { get; }

        /// <summary>Version of every input the result was computed from (<c>dataset:…</c>, <c>parameter:…</c>, <c>selection:…</c>, <c>view:…</c>).</summary>
        public IReadOnlyDictionary<string, long> InputVersions { get; }

        public bool IsStale { get; }
    }

    /// <summary>
    /// The shared engine behind one or more <see cref="DataView"/> handles with the same
    /// definition (SPEC §8.2 Shared Computation): one result, one schedule, many consumers.
    /// </summary>
    internal sealed class Computation
    {
        private readonly object _sync = new object();
        private readonly ViewCollection _owner;
        private readonly List<Subscriber> _subscribers = new List<Subscriber>();
        private CancellationTokenSource _running;
        private long _requested;
        private long _applied;
        private IDataTimer _debounce;
        private IDataTimer _interval;
        private DateTime _lastStart = DateTime.MinValue;
        private DateTime _lastAccess = DateTime.UtcNow;
        private bool _stale;

        public Computation(ViewCollection owner, string key, PlanNode plan, RefreshPolicy policy, string displayName)
        {
            _owner = owner;
            Key = key;
            DisplayName = displayName;
            Plan = plan;
            Policy = policy;
            if (policy.Mode == RefreshMode.Interval)
            {
                if (policy.Interval <= TimeSpan.Zero) throw new ArgumentException("An interval policy needs a positive interval.");
                _interval = owner.Context.Platform.Scheduler.CreateTimer(OnInterval);
                _interval.Schedule((int)policy.Interval.TotalMilliseconds);
            }
        }

        public string Key { get; }

        /// <summary>Name of the first view that defined it (diagnostics subject).</summary>
        public string DisplayName { get; }
        public PlanNode Plan { get; }
        public RefreshPolicy Policy { get; }
        public int Handles { get; set; }

        public ViewState State { get; private set; } = ViewState.Unloaded;
        public QueryResult Result { get; private set; }
        public Exception Error { get; private set; }
        public long OutputVersion { get; private set; }
        public DateTimeOffset? LastUpdated { get; private set; }
        public TimeSpan LastDuration { get; private set; }
        public long ComputeCount { get; private set; }
        public IReadOnlyDictionary<string, long> InputVersions { get; private set; } = new Dictionary<string, long>();
        public IReadOnlyCollection<string> Dependencies => InputVersions.Keys.ToList();
        public long EstimatedBytes { get; private set; }
        public DateTime LastAccess { get { lock (_sync) return _lastAccess; } }
        public int SubscriberCount { get { lock (_sync) return _subscribers.Count; } }

        public bool IsStale
        {
            get
            {
                lock (_sync)
                {
                    if (_stale || State == ViewState.Unloaded) return true;
                    return Policy.TimeToLive.HasValue && LastUpdated.HasValue && DateTimeOffset.UtcNow - LastUpdated.Value > Policy.TimeToLive.Value;
                }
            }
        }

        public void Touch() { lock (_sync) _lastAccess = DateTime.UtcNow; }

        // ── Subscriptions ──────────────────────────────────────────

        public IDisposable Subscribe(DataView handle, Action<ViewUpdate> callback, bool onMainThread)
        {
            var s = new Subscriber(this, handle, callback, onMainThread);
            bool compute;
            ViewUpdate current = null;
            lock (_sync)
            {
                _subscribers.Add(s);
                compute = Policy.Mode == RefreshMode.Auto && (State == ViewState.Unloaded || _stale);
                if (Result != null) current = Snapshot(handle);
            }
            if (current != null) s.Deliver(current);   // a late subscriber gets the current result at once
            if (compute) Request("subscribe");
            return s;
        }

        private void Unsubscribe(Subscriber s) { lock (_sync) _subscribers.Remove(s); }

        // ── Invalidation and scheduling ────────────────────────────

        /// <summary>An input changed: mark stale and schedule per policy (SPEC §8.2 Invalidation, Lazy Evaluation).</summary>
        public void Invalidate(string reason)
        {
            bool schedule;
            ViewState before;
            lock (_sync)
            {
                before = State;
                _stale = true;
                if (State == ViewState.Ready) State = ViewState.Stale;
                schedule = Policy.Mode == RefreshMode.Auto && _subscribers.Count > 0;
            }
            _owner.Diagnostics.Record("view", $"invalidated: {reason}", DisplayName);
            if (before == ViewState.Ready) Notify();
            if (!schedule) return;
            if (_owner.Batching) { _owner.Defer(this); return; }
            Schedule();
        }

        public void Schedule()
        {
            if (Policy.Debounce > TimeSpan.Zero)
            {
                lock (_sync) _debounce ??= _owner.Context.Platform.Scheduler.CreateTimer(() => Request("debounced change"));
                _debounce.Schedule((int)Math.Max(1, Policy.Debounce.TotalMilliseconds));
                return;
            }
            Request("input changed");
        }

        private void OnInterval()
        {
            _interval?.Schedule((int)Policy.Interval.TotalMilliseconds);
            lock (_sync) _stale = true;
            Request("interval");
        }

        /// <summary>
        /// Starts a computation, cancelling any running one (SPEC §8.2 Cancellation). Each request
        /// has a sequence number; only the newest request's result is ever applied, so an older
        /// computation that finishes late cannot overwrite a newer result (Version Consistency).
        /// </summary>
        public Task Request(string reason)
        {
            long id;
            CancellationTokenSource cts;
            TimeSpan wait = TimeSpan.Zero;
            lock (_sync)
            {
                if (Policy.MinInterval > TimeSpan.Zero)
                {
                    var since = DateTime.UtcNow - _lastStart;
                    if (since < Policy.MinInterval) wait = Policy.MinInterval - since;
                }
                id = ++_requested;
                _running?.Cancel();
                _running = cts = new CancellationTokenSource();
                _lastStart = DateTime.UtcNow + wait;
                State = ViewState.Computing;
            }
            _owner.Diagnostics.Record("view", $"compute requested ({reason})", DisplayName);
            Notify();
            var scheduler = _owner.Context.Platform.Scheduler;
            if (!scheduler.UsesBackgroundThreads)
            {
                // No threads: compute cooperatively, a batch of rows per frame slice (SPEC §18 Cooperative Scheduling).
                var done = new TaskCompletionSource<bool>();
                DataCoreFrameLoop.Run(Cooperative(id, cts.Token, done));
                return done.Task;
            }
            return scheduler.Run(() =>
            {
                if (wait > TimeSpan.Zero) cts.Token.WaitHandle.WaitOne(wait);
                Execute(id, cts.Token);
                return true;
            }, CancellationToken.None);
        }

        /// <summary>Computes now on the calling thread (on-demand reads).</summary>
        public void ComputeNow()
        {
            long id;
            CancellationTokenSource cts;
            lock (_sync)
            {
                id = ++_requested;
                _running?.Cancel();
                _running = cts = new CancellationTokenSource();
                State = ViewState.Computing;
            }
            Execute(id, cts.Token);
        }

        private void Execute(long id, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            QueryResult result = null;
            Exception error = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                ViewGuard.Enter(DisplayName);
                try { result = _owner.Context.Queries.Execute(Plan, null, WithCancellation(ct)); }
                finally { ViewGuard.Exit(DisplayName); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { Complete(id, null, null, cancelled: true, sw.Elapsed); return; }
            catch (Exception ex) { error = ex; }
            Complete(id, result, error, cancelled: false, sw.Elapsed);
        }

        private IEnumerator Cooperative(long id, CancellationToken ct, TaskCompletionSource<bool> done)
        {
            var sw = Stopwatch.StartNew();
            QueryStream stream = null;
            Exception error = null;
            try { stream = _owner.Context.Queries.Stream(Plan, null, WithCancellation(ct), batchSize: 256); }
            catch (Exception ex) { error = ex; }
            if (error != null) { Complete(id, null, error, false, sw.Elapsed); done.TrySetResult(true); yield break; }
            var rows = new List<object[]>();
            var batches = stream.Batches().GetEnumerator();
            while (true)
            {
                bool more;
                try
                {
                    if (ct.IsCancellationRequested) { Complete(id, null, null, true, sw.Elapsed); done.TrySetResult(true); yield break; }
                    more = batches.MoveNext();
                    if (more) rows.AddRange(batches.Current);
                }
                catch (Exception ex) { Complete(id, null, ex, false, sw.Elapsed); done.TrySetResult(true); yield break; }
                if (!more) break;
                yield return null; // next slice
            }
            // Re-run materialized through Execute semantics for versions and explain: use the stream's rows.
            Complete(id, QueryResultFactory.From(stream, rows, sw.Elapsed), null, false, sw.Elapsed);
            done.TrySetResult(true);
        }

        private QueryOptions WithCancellation(CancellationToken ct)
        {
            var o = Policy.QueryOptions ?? new QueryOptions();
            return new QueryOptions
            {
                MaxResultRows = o.MaxResultRows,
                MaxScannedRows = o.MaxScannedRows,
                Timeout = o.Timeout,
                AllowPushdown = o.AllowPushdown,
                AllowRemoteExecution = o.AllowRemoteExecution,
                Cancellation = ct
            };
        }

        private void Complete(long id, QueryResult result, Exception error, bool cancelled, TimeSpan elapsed)
        {
            lock (_sync)
            {
                if (id != _requested || id < _applied) return; // superseded by a newer request: discard
                _applied = id;
                ComputeCount++;
                LastDuration = elapsed;
                if (cancelled) { State = ViewState.Cancelled; }
                else if (error != null) { State = ViewState.Failed; Error = error; }
                else
                {
                    Result = result;
                    Error = null;
                    OutputVersion++;
                    LastUpdated = DateTimeOffset.UtcNow;
                    InputVersions = Versions(result);
                    EstimatedBytes = Estimate(result);
                    _stale = false;
                    State = ViewState.Ready;
                    // An input may have changed while we computed; if so, stay stale and compute again.
                    if (_owner.HasChangedSince(InputVersions)) { _stale = true; State = ViewState.Stale; }
                }
            }
            _owner.Diagnostics.Record("view", cancelled ? "cancelled" : error != null ? "failed: " + error.Message : $"ready ({result.Count} rows, {elapsed.TotalMilliseconds:0.#} ms)", DisplayName);
            _owner.OnComputed(this, result != null);
            Notify();
            bool again;
            lock (_sync) again = _stale && Policy.Mode == RefreshMode.Auto && _subscribers.Count > 0 && !cancelled && error == null;
            if (again) Schedule();
        }

        private IReadOnlyDictionary<string, long> Versions(QueryResult r)
        {
            var d = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var kv in r.DatasetVersions) d["dataset:" + kv.Key] = kv.Value;
            foreach (var kv in r.ParameterVersions) d["parameter:" + kv.Key] = kv.Value;
            foreach (var kv in r.SelectionVersions) d["selection:" + kv.Key] = kv.Value;
            foreach (var name in r.SourcesRead) if (_owner.TryGetComputation(name, out var upstream)) d["view:" + name] = upstream.OutputVersion;
            return d;
        }

        private static long Estimate(QueryResult r)
        {
            long bytes = 64;
            foreach (var row in r.Rows)
            {
                bytes += 24 + row.Length * 8;
                foreach (var v in row) bytes += v is string s ? 24 + s.Length * 2 : v == null ? 0 : 24;
            }
            return bytes;
        }

        /// <summary>Drops the cached result (memory budget / explicit release). It is recomputed when needed.</summary>
        public void Release()
        {
            lock (_sync)
            {
                if (Result == null) return;
                Result = null;
                EstimatedBytes = 0;
                State = ViewState.Unloaded;
                _stale = true;
            }
            _owner.Diagnostics.Record("view", "result released", DisplayName);
        }

        private ViewUpdate Snapshot(DataView handle)
            => new ViewUpdate(handle, Result, OutputVersion, State, Error, InputVersions, _stale || State != ViewState.Ready);

        private void Notify()
        {
            List<Subscriber> subs;
            lock (_sync) subs = _subscribers.ToList();
            foreach (var s in subs)
            {
                ViewUpdate u;
                lock (_sync) u = Snapshot(s.Handle);
                s.Deliver(u);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _running?.Cancel();
                _subscribers.Clear();
            }
            _debounce?.Dispose();
            _interval?.Dispose();
        }

        private sealed class Subscriber : IDisposable
        {
            private readonly Computation _owner;
            private readonly Action<ViewUpdate> _callback;
            private readonly bool _mainThread;
            private long _lastDelivered = -1;
            private ViewState _lastState = (ViewState)(-1);

            public Subscriber(Computation owner, DataView handle, Action<ViewUpdate> callback, bool mainThread)
            {
                _owner = owner;
                Handle = handle;
                _callback = callback;
                _mainThread = mainThread;
            }

            public DataView Handle { get; }
            private volatile bool _closed;

            public void Deliver(ViewUpdate u)
            {
                if (_closed) return;
                if (_mainThread) DataCoreFrameLoop.Post(() => Invoke(u));
                else Invoke(u);
            }

            private void Invoke(ViewUpdate u)
            {
                lock (this)
                {
                    if (_closed) return;
                    // Never go backwards (a queued older update after a newer one) and skip exact repeats.
                    if (u.OutputVersion < _lastDelivered || (u.OutputVersion == _lastDelivered && u.State == _lastState)) return;
                    _lastDelivered = u.OutputVersion;
                    _lastState = u.State;
                }
                try { _callback(u); }
                catch (Exception ex) { DataCoreLog.Exception(ex); }
            }

            public void Dispose()
            {
                _closed = true;
                _owner.Unsubscribe(this);
            }
        }
    }

    /// <summary>Builds a <see cref="QueryResult"/> from rows produced by a stream.</summary>
    internal static class QueryResultFactory
    {
        public static QueryResult From(QueryStream stream, List<object[]> rows, TimeSpan elapsed) => stream.ToResult(rows, elapsed);
    }

    /// <summary>Detects a view that (indirectly) reads itself (SPEC §8.2: the dependency graph is acyclic).</summary>
    internal static class ViewGuard
    {
        [ThreadStatic] private static HashSet<string> _active;

        public static void Enter(string key)
        {
            _active ??= new HashSet<string>(StringComparer.Ordinal);
            if (!_active.Add(key))
                throw new QueryValidationException($"Views form a cycle through '{key}'. Feedback must be an explicit iteration (Dataflow.Iterate), not a cyclic dependency.");
        }

        public static void Exit(string key) => _active?.Remove(key);
    }

    /// <summary>
    /// A long-lived, continuously updated query result with a stable identity (SPEC §4 DataView,
    /// §8.3). Several views with the same definition share one computation.
    /// </summary>
    public sealed class DataView : IDisposable
    {
        private readonly ViewCollection _owner;

        internal DataView(ViewCollection owner, string name, Computation computation)
        {
            _owner = owner;
            Name = name;
            Id = Guid.NewGuid().ToString("N");
            Computation = computation;
        }

        internal Computation Computation { get; }

        /// <summary>Stable identity of this view handle.</summary>
        public string Id { get; }
        public string Name { get; }
        public PlanNode Definition => Computation.Plan;
        public RefreshPolicy Policy => Computation.Policy;
        public ViewState State => Computation.State;
        public long OutputVersion => Computation.OutputVersion;
        public IReadOnlyDictionary<string, long> InputVersions => Computation.InputVersions;

        /// <summary>Inputs discovered from the last computation (<c>dataset:…</c>, <c>parameter:…</c>, …).</summary>
        public IReadOnlyCollection<string> Dependencies => Computation.Dependencies;
        public Exception Error => Computation.Error;
        public DateTimeOffset? LastUpdated => Computation.LastUpdated;
        public bool IsStale => Computation.IsStale;
        public int SubscriberCount => Computation.SubscriberCount;

        /// <summary>
        /// The current result. For on-demand (and unsubscribed auto) views a stale or missing result
        /// is computed now; otherwise the last good result is returned while recomputation runs.
        /// </summary>
        public QueryResult Result
        {
            get
            {
                Computation.Touch();
                bool computeNow = Computation.Result == null
                    || (Computation.IsStale && (Policy.Mode == RefreshMode.OnDemand || (Policy.Mode == RefreshMode.Auto && Computation.SubscriberCount == 0)));
                if (computeNow && Policy.Mode != RefreshMode.Manual) Computation.ComputeNow();
                else if (computeNow && Computation.Result == null) Computation.ComputeNow();
                return Computation.Result;
            }
        }

        /// <summary>Receives every new result (SPEC §8.1: <c>view.Subscribe(result => …)</c>). Dispose to unsubscribe.</summary>
        public IDisposable Subscribe(Action<QueryResult> onResult, bool onMainThread = false)
        {
            if (onResult == null) throw new ArgumentNullException(nameof(onResult));
            return SubscribeUpdates(u => { if (u.State == ViewState.Ready && u.Result != null) onResult(u.Result); }, onMainThread);
        }

        /// <summary>Receives every state change (computing, stale, failed, …) with the current result and versions.</summary>
        public IDisposable SubscribeUpdates(Action<ViewUpdate> onUpdate, bool onMainThread = false)
            => Computation.Subscribe(this, onUpdate ?? throw new ArgumentNullException(nameof(onUpdate)), onMainThread);

        /// <summary>Recomputes now (all policies), cancelling a running computation.</summary>
        public Task Refresh() => Computation.Request("manual refresh");

        /// <summary>Marks the view stale (e.g. an external source changed).</summary>
        public void Invalidate(string reason = "invalidated") => Computation.Invalidate(reason);

        /// <summary>Drops the cached result to free memory; it is recomputed when needed.</summary>
        public void Release() => Computation.Release();

        public void Dispose() => _owner.Remove(this);

        public override string ToString() => $"view '{Name}' {State} v{OutputVersion}";
    }
}
