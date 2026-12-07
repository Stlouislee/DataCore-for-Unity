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

        internal string Key
        {
            get
            {
                var o = QueryOptions;
                string q = o == null ? "-" : $"{o.MaxResultRows}|{o.MaxScannedRows}|{o.Timeout?.Ticks}|{o.AllowPushdown}|{o.AllowRemoteExecution}";
                return $"{Mode}|{Debounce.Ticks}|{MinInterval.Ticks}|{Interval.Ticks}|{TimeToLive?.Ticks}|{q}";
            }
        }
    }

    /// <summary>What subscribers receive (SPEC §8.3: result, versions, status, freshness).</summary>
    public sealed class ViewUpdate
    {
        internal ViewUpdate(DataView view, QueryResult result, long outputVersion, ViewState state, Exception error,
            IReadOnlyDictionary<string, long> inputVersions, bool isStale, long sequence)
        {
            Sequence = sequence;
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

        /// <summary>Global stamp (<see cref="DataStamp"/>) of every input the result was computed from (<c>dataset:…</c>, <c>parameter:…</c>, <c>selection:…</c>, <c>view:…</c>, <c>identity</c>).</summary>
        public IReadOnlyDictionary<string, long> InputVersions { get; }

        public bool IsStale { get; }

        /// <summary>Increases with every update of the view; later updates have larger numbers.</summary>
        public long Sequence { get; }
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
        private IDataTimer _throttle;
        private IDataTimer _ttl;
        private TaskCompletionSource<bool> _throttled;   // a request waiting for the throttle window
        private DateTime _lastStart = DateTime.MinValue;
        private DateTime _lastAccess = DateTime.UtcNow;
        private bool _stale;
        private bool _disposed;
        private long _invalidations;          // bumped by every Invalidate
        private long _invalidationsAtRequest; // value when the newest request started
        private long _sequence;               // orders snapshots for subscribers

        /// <summary>Who defined the view: its computations run with this principal's rights.</summary>
        public AroAro.DataCore.Security.DataPrincipal Principal { get; set; }

        public Computation(ViewCollection owner, string key, PlanNode plan, RefreshPolicy policy, string displayName)
        {
            Principal = owner.Context.Security.Current;
            _owner = owner;
            Key = key;
            DisplayName = displayName;
            Plan = plan;
            Policy = policy;
            if (policy.Mode == RefreshMode.Interval && policy.Interval <= TimeSpan.Zero) throw new ArgumentException("An interval policy needs a positive interval.");
        }

        /// <summary>Starts timers; called once the view is fully registered.</summary>
        public void Start()
        {
            if (Policy.Mode != RefreshMode.Interval) return;
            lock (_sync)
            {
                if (_disposed || _interval != null) return;
                _interval = _owner.Context.Platform.Scheduler.CreateTimer(OnInterval);
            }
            _interval.Schedule((int)Policy.Interval.TotalMilliseconds);
        }

        public string Key { get; }

        /// <summary>Name of the first view that defined it (diagnostics subject).</summary>
        public string DisplayName { get; }
        public PlanNode Plan { get; }
        public RefreshPolicy Policy { get; }
        public int Handles { get; set; }
        public bool IsDisposed { get { lock (_sync) return _disposed; } }

        public ViewState State { get; private set; } = ViewState.Unloaded;
        public QueryResult Result { get; private set; }
        public Exception Error { get; private set; }
        public long OutputVersion { get; private set; }

        /// <summary>Global stamp of <see cref="Result"/> (see <see cref="DataStamp"/>); what downstream views record.</summary>
        public long ResultStamp { get; private set; }
        public DateTimeOffset? LastUpdated { get; private set; }
        public TimeSpan LastDuration { get; private set; }
        public long ComputeCount { get; private set; }

        /// <summary>Global stamps of the inputs the current result was computed from.</summary>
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

        /// <summary>The current result and its stamp, read together; computes first if there is none or it is stale and nobody keeps it fresh.</summary>
        public (QueryResult Result, long Stamp) Capture(DataView handle)
        {
            Touch();
            bool compute;
            lock (_sync) compute = NeedsComputeOnRead();
            if (compute) ComputeNow();
            lock (_sync)
            {
                if (Result == null) throw new QueryExecutionException($"View '{handle.Name}' has no result: {Error?.Message ?? State.ToString()}");
                return (Result, ResultStamp);
            }
        }

        /// <summary>Whether a read should compute now (SPEC §8.2 Lazy Evaluation).</summary>
        internal bool NeedsComputeOnRead()
        {
            if (_disposed) return false;
            if (Result == null) return true;
            bool stale = _stale || (Policy.TimeToLive.HasValue && LastUpdated.HasValue && DateTimeOffset.UtcNow - LastUpdated.Value > Policy.TimeToLive.Value);
            if (!stale) return false;
            switch (Policy.Mode)
            {
                case RefreshMode.OnDemand: return true;
                case RefreshMode.Auto: return _subscribers.Count == 0; // subscribed: the last result while recomputation runs
                case RefreshMode.Interval: return _subscribers.Count == 0;
                default: return false; // manual: the last result until Refresh
            }
        }

        // ── Subscriptions ──────────────────────────────────────────

        public IDisposable Subscribe(DataView handle, Action<ViewUpdate> callback, bool onMainThread)
        {
            var s = new Subscriber(this, handle, callback, onMainThread);
            bool compute;
            ViewUpdate current = null;
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException("view '" + handle.Name + "'");
                _subscribers.Add(s);
                compute = (Policy.Mode == RefreshMode.Auto || Policy.Mode == RefreshMode.Interval) && (State == ViewState.Unloaded || _stale) && State != ViewState.Computing;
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
            bool schedule, notify;
            lock (_sync)
            {
                if (_disposed) return;
                _invalidations++;
                notify = State == ViewState.Ready;
                _stale = true;
                if (State == ViewState.Ready) State = ViewState.Stale;
                schedule = Policy.Mode == RefreshMode.Auto && _subscribers.Count > 0;
            }
            _owner.Diagnostics.Record("view", $"invalidated: {reason}", DisplayName);
            if (notify) Notify();
            _owner.InvalidateDownstream(this, reason); // views reading this one are stale too, subscribed or not
            if (!schedule) return;
            if (_owner.Batching) { _owner.Defer(this); return; }
            Schedule();
        }

        public void Schedule()
        {
            if (Policy.Debounce > TimeSpan.Zero)
            {
                IDataTimer t;
                lock (_sync)
                {
                    if (_disposed) return;
                    t = _debounce ??= _owner.Context.Platform.Scheduler.CreateTimer(() => Request("debounced change"));
                }
                t.Schedule((int)Math.Max(1, Policy.Debounce.TotalMilliseconds));
                return;
            }
            Request("input changed");
        }

        private void OnInterval()
        {
            bool run;
            lock (_sync)
            {
                if (_disposed) return;
                _stale = true;
                run = _subscribers.Count > 0; // lazy: without subscribers the next read computes
            }
            _interval?.Schedule((int)Policy.Interval.TotalMilliseconds);
            if (run) Request("interval");
        }

        /// <summary>
        /// Starts a computation, cancelling any running one (SPEC §8.2 Cancellation). Each request
        /// has a sequence number; only the newest request's result is ever applied, so an older
        /// computation that finishes late cannot overwrite a newer result (Version Consistency).
        /// With <see cref="RefreshPolicy.MinInterval"/>, requests inside the window coalesce into one
        /// that starts when the window ends (trailing throttle).
        /// </summary>
        public Task Request(string reason)
        {
            TaskCompletionSource<bool> waiting = null;
            IDataTimer timer = null;
            int due = 0;
            lock (_sync)
            {
                if (_disposed) return Task.CompletedTask;
                if (Policy.MinInterval > TimeSpan.Zero)
                {
                    var since = DateTime.UtcNow - _lastStart;
                    if (_throttled != null) return _throttled.Task;               // already waiting for the window
                    if (since < Policy.MinInterval)
                    {
                        waiting = _throttled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        timer = _throttle ??= _owner.Context.Platform.Scheduler.CreateTimer(OnThrottleWindow);
                        due = (int)Math.Max(1, Math.Ceiling((Policy.MinInterval - since).TotalMilliseconds));
                    }
                }
            }
            if (waiting != null)
            {
                timer.Schedule(due);
                return waiting.Task;
            }
            return Start(reason);
        }

        private void OnThrottleWindow()
        {
            TaskCompletionSource<bool> waiting;
            lock (_sync) { waiting = _throttled; _throttled = null; }
            if (waiting == null) return;
            Start("throttled change").ContinueWith(t => waiting.TrySetResult(true), TaskScheduler.Default);
        }

        private Task Start(string reason)
        {
            long id;
            CancellationTokenSource cts;
            lock (_sync)
            {
                if (_disposed) return Task.CompletedTask;
                id = ++_requested;
                _invalidationsAtRequest = _invalidations;
                _running?.Cancel();
                _running = cts = new CancellationTokenSource();
                _lastStart = DateTime.UtcNow;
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
            return scheduler.Run(() => { Execute(id, cts.Token); return true; }, CancellationToken.None);
        }

        /// <summary>Computes now on the calling thread (on-demand reads).</summary>
        public void ComputeNow()
        {
            long id;
            CancellationTokenSource cts;
            lock (_sync)
            {
                if (_disposed) return;
                id = ++_requested;
                _invalidationsAtRequest = _invalidations;
                _running?.Cancel();
                _running = cts = new CancellationTokenSource();
                _lastStart = DateTime.UtcNow;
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
                // A view computes as the principal that defined it, whoever's change triggered it (SPEC §19).
                try { using (_owner.Context.Security.As(Principal)) result = _owner.Context.Queries.Execute(Plan, null, WithCancellation(ct)); }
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
            bool ttl = false;
            lock (_sync)
            {
                if (_disposed) return;
                if (id != _requested || id < _applied) return; // superseded by a newer request: discard
                _applied = id;
                ComputeCount++;
                LastDuration = elapsed;
                if (cancelled) { State = ViewState.Cancelled; }
                else if (error != null) { State = ViewState.Failed; Error = error; _stale = true; }
                else
                {
                    Result = result;
                    Error = null;
                    OutputVersion++;
                    ResultStamp = DataStamp.Next();
                    LastUpdated = DateTimeOffset.UtcNow;
                    InputVersions = result.InputStamps;
                    EstimatedBytes = Estimate(result);
                    // Stale again if anything was invalidated after this computation started, or an input
                    // moved past the stamp the computation read (it will compute again).
                    _stale = _invalidations != _invalidationsAtRequest || _owner.HasChangedSince(InputVersions);
                    State = _stale ? ViewState.Stale : ViewState.Ready;
                    ttl = Policy.TimeToLive.HasValue && _subscribers.Count > 0 && Policy.Mode == RefreshMode.Auto;
                }
            }
            _owner.Diagnostics.Record("view", cancelled ? "cancelled" : error != null ? "failed: " + error.Message : $"ready ({result.Count} rows, {elapsed.TotalMilliseconds:0.#} ms)", DisplayName);
            _owner.OnComputed(this, result != null);
            Notify();
            if (ttl) ScheduleTtl();
            bool again;
            lock (_sync) again = _stale && !_disposed && Policy.Mode == RefreshMode.Auto && _subscribers.Count > 0 && !cancelled && error == null;
            if (again) Schedule();
        }

        private IncrementalPlan _incremental;
        private bool _incrementalChecked;

        /// <summary>Incremental updates applied (instead of recomputations).</summary>
        public long IncrementalCount { get; private set; }

        /// <summary>
        /// Brings the result up to date from appended rows alone, when the plan allows it and the
        /// result reflects exactly the dataset version before the change. Otherwise does nothing
        /// (the normal invalidation recomputes).
        /// </summary>
        internal void TryApplyIncremental(DataChangeSet cs)
        {
            QueryResult old;
            long outputVersion;
            lock (_sync)
            {
                if (_disposed || _owner.Batching || Policy.Mode != RefreshMode.Auto || State != ViewState.Ready || _stale || Result == null) return;   // batches coalesce updates
                if (!_incrementalChecked) { _incremental = IncrementalPlan.TryCreate(Plan); _incrementalChecked = true; }
                if (_incremental == null || _incremental.Dataset != cs.DatasetName) return;
                if (!Result.DatasetVersions.TryGetValue(cs.DatasetName, out var v) || v != cs.BaseVersion) return;
                if (cs.Schema != null || cs.Changes.Count == 0 || cs.Changes.Any(c => c.Before != null || c.After == null)) return;
                old = Result;
                outputVersion = OutputVersion;
            }
            var sw = Stopwatch.StartNew();
            List<object[]> merged;
            try
            {
                if (!_owner.Context.Datasets.TryGet(cs.DatasetName, out var ds) || !(ds is DataTable table)) return;
                var schema = cs.Changes[0].After.Schema;
                var delta = _owner.Context.Queries.Execute(_incremental.Delta(schema, cs.Changes.Select(c => c.After.Values.ToArray()).ToList()));
                merged = _incremental.Merge(old, delta);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _owner.Diagnostics.Record("view", "incremental update not possible, recomputing: " + ex.Message, DisplayName);
                return;
            }
            lock (_sync)
            {
                if (_disposed || OutputVersion != outputVersion || _stale || !_owner.Context.Datasets.TryGet(cs.DatasetName, out var now) || now.Version != cs.NewVersion) return;
                var versions = new Dictionary<string, long>(old.DatasetVersions) { [cs.DatasetName] = cs.NewVersion };
                var stamps = new Dictionary<string, long>(old.InputStamps) { ["dataset:" + cs.DatasetName] = now.Stamp };
                Result = old.With(merged, versions, stamps, sw.Elapsed);
                OutputVersion++;
                ResultStamp = DataStamp.Next();
                LastUpdated = DateTimeOffset.UtcNow;
                InputVersions = stamps;
                EstimatedBytes = Estimate(Result);
                IncrementalCount++;
            }
            _owner.Diagnostics.Record("view", $"incremental update (+{cs.Changes.Count} rows, {sw.Elapsed.TotalMilliseconds:0.#} ms)", DisplayName);
            _owner.OnComputed(this, true);
            Notify();
        }

        /// <summary>Subscribed auto views recompute when their result outlives the TTL.</summary>
        private void ScheduleTtl()
        {
            IDataTimer t;
            lock (_sync)
            {
                if (_disposed) return;
                t = _ttl ??= _owner.Context.Platform.Scheduler.CreateTimer(() => Invalidate("time to live expired"));
            }
            t.Schedule((int)Math.Max(1, Policy.TimeToLive.Value.TotalMilliseconds));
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
            => new ViewUpdate(handle, Result, OutputVersion, State, Error, InputVersions, _stale || State != ViewState.Ready, ++_sequence);

        private void Notify()
        {
            List<Subscriber> subs;
            lock (_sync) subs = _subscribers.ToList();
            foreach (var s in subs)
            {
                ViewUpdate u;
                lock (_sync) { if (_disposed) return; u = Snapshot(s.Handle); }
                s.Deliver(u);
            }
        }

        public void Dispose()
        {
            List<Subscriber> subs;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _running?.Cancel();
                subs = _subscribers.ToList();
                _subscribers.Clear();
                _throttled?.TrySetResult(false);
                _throttled = null;
            }
            foreach (var s in subs) s.Close(); // updates already queued for the main thread are dropped
            _debounce?.Dispose();
            _interval?.Dispose();
            _throttle?.Dispose();
            _ttl?.Dispose();
        }

        private sealed class Subscriber : IDisposable
        {
            private readonly Computation _owner;
            private readonly Action<ViewUpdate> _callback;
            private readonly bool _mainThread;
            private long _lastSequence = -1;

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
                    // Snapshots are numbered when taken: an older one arriving late is dropped.
                    if (u.Sequence <= _lastSequence) return;
                    _lastSequence = u.Sequence;
                }
                try { _callback(u); }
                catch (Exception ex) { DataCoreLog.Exception(ex); }
            }

            public void Close() => _closed = true;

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

        /// <summary>Unique identity of this view handle (the name is the stable, user-facing identity).</summary>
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
                if (Computation.IsDisposed) return Computation.Result;
                try { return Computation.Capture(this).Result; }
                catch (QueryExecutionException) { return Computation.Result; } // failed: Error says why
            }
        }

        /// <summary>Receives every new result (SPEC §8.1: <c>view.Subscribe(result => …)</c>). Dispose to unsubscribe.</summary>
        public IDisposable Subscribe(Action<QueryResult> onResult, bool onMainThread = false)
        {
            if (onResult == null) throw new ArgumentNullException(nameof(onResult));
            long last = -1;
            // Every new result once, including one that is already stale again when it lands.
            return SubscribeUpdates(u =>
            {
                if (u.Result == null) return;
                if (u.OutputVersion <= Interlocked.Read(ref last)) return;
                Interlocked.Exchange(ref last, u.OutputVersion);
                onResult(u.Result);
            }, onMainThread);
        }

        /// <summary>Receives every state change (computing, stale, failed, …) with the current result and versions.</summary>
        public IDisposable SubscribeUpdates(Action<ViewUpdate> onUpdate, bool onMainThread = false)
            => Computation.Subscribe(this, onUpdate ?? throw new ArgumentNullException(nameof(onUpdate)), onMainThread);

        /// <summary>
        /// A plan that runs an operator over this view's result (SPEC §22 <c>trafficView.Compute("CongestionIndex")</c>);
        /// define it as another view to keep the computation live.
        /// </summary>
        public PlanNode Compute(string operatorName, IReadOnlyDictionary<string, object> parameters = null, string output = null)
        {
            var op = _owner.Context.Operators[operatorName];
            var port = op.Descriptor.Inputs.FirstOrDefault(p => p.Kind == AroAro.DataCore.Compute.PortKind.Table)
                ?? throw new AroAro.DataCore.Compute.OperatorException($"Operator '{operatorName}' takes no table input.");
            var json = Serialization.JsonNode.Object();
            foreach (var kv in parameters ?? new Dictionary<string, object>()) json.Set(kv.Key, Provenance.LineageStore.ValueJson(kv.Value));
            return new ComputeNode(op.Descriptor.Name, new Dictionary<string, PlanNode> { [port.Name] = new ScanNode(Name) }, json, output);
        }

        /// <summary>Recomputes now (all policies), cancelling a running computation.</summary>
        public Task Refresh()
        {
            if (Computation.IsDisposed) throw new ObjectDisposedException($"view '{Name}'");
            return Computation.Request("manual refresh");
        }

        /// <summary>Marks the view stale (e.g. an external source changed).</summary>
        public void Invalidate(string reason = "invalidated") => Computation.Invalidate(reason);

        /// <summary>Drops the cached result to free memory; it is recomputed when needed.</summary>
        public void Release() => Computation.Release();

        public void Dispose() => _owner.Remove(this);

        public override string ToString() => $"view '{Name}' {State} v{OutputVersion}";
    }
}
