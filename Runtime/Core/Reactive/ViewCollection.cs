using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Reactive
{
    /// <summary>
    /// The views of a context and the dataflow between them (SPEC §8): tracks what each view read,
    /// invalidates dependents when data, parameters, selections or upstream views change, shares
    /// identical computations, batches updates and keeps cached results within a memory budget.
    /// </summary>
    public sealed class ViewCollection : IDisposable
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, DataView> _views = new Dictionary<string, DataView>(StringComparer.Ordinal);
        private readonly Dictionary<string, Computation> _computations = new Dictionary<string, Computation>(StringComparer.Ordinal);
        private readonly HashSet<Computation> _deferred = new HashSet<Computation>();
        private readonly IDisposable _changeSub;
        private readonly Action<DataParameter> _onParameter;
        private readonly Action<string> _onParameterRemoved;
        private readonly Action<DataSelection> _onSelection;
        private readonly Action _onIdentity;
        private int _batchDepth;

        internal ViewCollection(DataContext context)
        {
            Context = context;
            Diagnostics = context.Diagnostics;
            _changeSub = context.Changes.SubscribeRaw(OnDataChange);
            context.Parameters.AnyChanged += _onParameter = p => InvalidateWhere("parameter:" + p.Name, "parameter change");
            context.Parameters.Removed += _onParameterRemoved = n => InvalidateWhere("parameter:" + n, "parameter removed");
            context.Selections.AnyChanged += _onSelection = s => InvalidateWhere("selection:" + s.Name, "selection change");
            context.Identity.Changed += _onIdentity = () => InvalidateWhere("identity", "entity mapping change");
        }

        internal DataContext Context { get; }
        internal DataDiagnostics Diagnostics { get; }

        /// <summary>Cached results above this size are released, least recently used first, unless subscribed (SPEC §18 Memory Budget). Default 64 MiB.</summary>
        public long MemoryBudgetBytes { get; set; } = 64L * 1024 * 1024;

        public long CachedBytes { get { lock (_sync) return _computations.Values.Sum(c => c.EstimatedBytes); } }

        /// <summary>Defines a view. A view with the same plan and policy shares its computation.</summary>
        public DataView Define(string name, PlanNode plan, RefreshPolicy policy = null)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A view needs a name.", nameof(name));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            policy ??= RefreshPolicy.Auto;
            if (Context.Datasets.Contains(name)) throw new InvalidOperationException($"'{name}' is already a dataset.");
            Context.Queries.Validate(plan, null); // fail early, with the context's parameters
            DataView view;
            bool created = false;
            lock (_sync)
            {
                if (_views.ContainsKey(name)) throw new InvalidOperationException($"A view named '{name}' already exists.");
                var cycle = CyclePath(name, plan);
                if (cycle != null) throw new QueryValidationException($"Views would form a cycle: {string.Join(" → ", cycle)}. Feedback must be an explicit iteration (Dataflow.Iterate), not a cyclic dependency.");
                string key = plan.ToJsonText() + "\n" + policy.Key;
                if (!_computations.TryGetValue(key, out var comp))
                {
                    comp = new Computation(this, key, plan, policy, name);
                    _computations[key] = comp;
                    created = true;
                }
                comp.Handles++;
                view = new DataView(this, name, comp);
                _views[name] = view;
            }
            try
            {
                Context.Queries.RegisterSource(new ViewSource(view), listInCatalog: false); // reading the schema would compute the view
            }
            catch
            {
                // Atomic: no half-defined view is left behind.
                lock (_sync)
                {
                    _views.Remove(name);
                    if (--view.Computation.Handles == 0) _computations.Remove(view.Computation.Key);
                }
                if (created) view.Computation.Dispose();
                throw;
            }
            view.Computation.Start();
            InvalidateWhere("view:" + name, "view defined"); // a view that read an earlier view of this name
            Context.Catalog.Register(new CatalogEntry(ResourceKinds.View, "view:" + name, name, view,
                metadata: new Dictionary<string, string> { ["plan"] = plan.ToJsonText(), ["refresh"] = policy.Mode.ToString() }));
            Diagnostics.Record("view", "defined", name);
            return view;
        }

        /// <summary>Same as <see cref="Define"/> (the spelling used in SPEC §4).</summary>
        public DataView Create(string name, PlanNode plan, RefreshPolicy policy = null) => Define(name, plan, policy);

        public bool TryGet(string name, out DataView view) { lock (_sync) return _views.TryGetValue(name ?? "", out view); }

        public DataView this[string name] => TryGet(name, out var v) ? v : throw new ResourceNotFoundException("view", name);

        public IReadOnlyList<DataView> All { get { lock (_sync) return _views.Values.OrderBy(v => v.Name, StringComparer.Ordinal).ToList(); } }

        /// <summary>
        /// Defers recomputation until the returned scope ends, then updates each affected view once
        /// (SPEC §8.3: "在一组数据变化提交后统一更新").
        /// </summary>
        public IDisposable Batch()
        {
            Interlocked.Increment(ref _batchDepth);
            return new BatchScope(this);
        }

        internal bool Batching => Volatile.Read(ref _batchDepth) > 0;

        internal void Defer(Computation c) { lock (_deferred) _deferred.Add(c); }

        private void EndBatch()
        {
            if (Interlocked.Decrement(ref _batchDepth) > 0) return;
            List<Computation> run;
            lock (_deferred) { run = _deferred.ToList(); _deferred.Clear(); }
            foreach (var c in run) if (!c.IsDisposed) c.Schedule();
        }

        internal bool TryGetComputation(string viewName, out Computation c)
        {
            lock (_sync)
            {
                if (_views.TryGetValue(viewName, out var v)) { c = v.Computation; return true; }
            }
            c = null;
            return false;
        }

        /// <summary>True if any input recorded in <paramref name="stamps"/> has a different stamp now.</summary>
        internal bool HasChangedSince(IReadOnlyDictionary<string, long> stamps)
        {
            foreach (var kv in stamps)
                if (CurrentStamp(kv.Key) is long now && now != kv.Value) return true;
            return false;
        }

        /// <summary>Current global stamp of an input; -1 when it no longer exists.</summary>
        private long? CurrentStamp(string key)
        {
            if (key == "identity") return Context.Identity.Stamp;
            int colon = key.IndexOf(':');
            if (colon < 0) return null;
            string kind = key.Substring(0, colon), name = key.Substring(colon + 1);
            switch (kind)
            {
                case "dataset": return Context.Datasets.TryGet(name, out var d) ? d.Stamp : -1;
                case "parameter": return Context.Parameters.TryGet(name, out var p) ? p.Stamp : -1;
                case "selection": return Context.Selections.TryGet(name, out var s) ? s.Stamp : -1;
                case "view": return TryGetComputation(name, out var c) ? c.ResultStamp : -1;
                default: return null;
            }
        }

        /// <summary>
        /// Invalidates every view that read <paramref name="key"/> at a different stamp than it has
        /// now, and every failed view (its dependencies are unknown, so any change may fix it).
        /// </summary>
        private void InvalidateWhere(string key, string reason)
        {
            long? now = CurrentStamp(key);
            List<Computation> hit;
            lock (_sync) hit = _computations.Values.Where(c =>
                c.State == ViewState.Failed || (c.InputVersions.TryGetValue(key, out var seen) && seen != now)).ToList();
            foreach (var c in hit) c.Invalidate($"{reason} ({key})");
        }

        /// <summary>Data changed: views that can absorb appended rows incrementally do; the rest are invalidated.</summary>
        private void OnDataChange(DataChangeSet cs)
        {
            string key = "dataset:" + cs.DatasetName;
            List<Computation> candidates;
            lock (_sync) candidates = _computations.Values.Where(c => c.InputVersions.ContainsKey(key)).ToList();
            foreach (var c in candidates) c.TryApplyIncremental(cs);
            InvalidateWhere(key, "data change");   // skips computations already brought up to date
        }

        /// <summary>A view went stale: so does everything that reads it, so subscribed downstream views recompute (SPEC §8 Dataflow).</summary>
        internal void InvalidateDownstream(Computation upstream, string reason)
        {
            List<Computation> hit;
            lock (_sync)
            {
                var keys = new HashSet<string>(_views.Values.Where(v => v.Computation == upstream).Select(v => "view:" + v.Name), StringComparer.Ordinal);
                if (keys.Count == 0) return;
                hit = _computations.Values.Where(c => c != upstream && c.InputVersions.Keys.Any(keys.Contains)).ToList();
            }
            foreach (var c in hit) c.Invalidate("upstream view: " + reason);
        }

        internal void OnComputed(Computation c, bool hasResult)
        {
            if (hasResult)
            {
                List<string> names;
                lock (_sync) names = _views.Values.Where(v => v.Computation == c).Select(v => v.Name).ToList();
                foreach (var n in names) InvalidateWhere("view:" + n, "upstream view");
            }
            EnforceBudget(c);
        }

        /// <summary>The views a plan scans by name (statically, from the plan tree).</summary>
        private static IEnumerable<string> Scans(PlanNode plan)
        {
            if (plan is ScanNode s) yield return s.Dataset;
            foreach (var i in plan.Inputs)
                foreach (var n in Scans(i)) yield return n;
        }

        /// <summary>A path name → … → name if defining <paramref name="name"/> with <paramref name="plan"/> closes a cycle; otherwise null.</summary>
        private List<string> CyclePath(string name, PlanNode plan)
        {
            var path = new List<string> { name };
            var visiting = new HashSet<string>(StringComparer.Ordinal);
            bool Dfs(IEnumerable<string> reads)
            {
                foreach (var r in reads.Distinct())
                {
                    path.Add(r);
                    if (r == name) return true;
                    if (visiting.Add(r) && _views.TryGetValue(r, out var v) && Dfs(Scans(v.Definition))) return true;
                    path.RemoveAt(path.Count - 1);
                }
                return false;
            }
            return Dfs(Scans(plan)) ? path : null;
        }

        private void EnforceBudget(Computation keep)
        {
            List<Computation> candidates;
            long total;
            lock (_sync)
            {
                total = _computations.Values.Sum(x => x.EstimatedBytes);
                if (total <= MemoryBudgetBytes) return;
                candidates = _computations.Values.Where(x => x != keep && x.SubscriberCount == 0 && x.EstimatedBytes > 0)
                    .OrderBy(x => x.LastAccess).ToList();
            }
            foreach (var c in candidates)
            {
                if (total <= MemoryBudgetBytes) break;
                total -= c.EstimatedBytes;
                c.Release();
            }
        }

        internal void Remove(DataView view)
        {
            Computation dispose = null;
            lock (_sync)
            {
                if (!_views.Remove(view.Name)) return;
                if (--view.Computation.Handles == 0)
                {
                    _computations.Remove(view.Computation.Key);
                    dispose = view.Computation;
                }
            }
            dispose?.Dispose();
            Context.Catalog.Unregister(ResourceKinds.View, "view:" + view.Name);
            Context.Queries.UnregisterSource(view.Name);
            InvalidateWhere("view:" + view.Name, "upstream view removed");
        }

        public void Dispose()
        {
            _changeSub.Dispose();
            Context.Parameters.AnyChanged -= _onParameter;
            Context.Parameters.Removed -= _onParameterRemoved;
            Context.Selections.AnyChanged -= _onSelection;
            Context.Identity.Changed -= _onIdentity;
            List<Computation> all;
            lock (_sync) { all = _computations.Values.ToList(); _computations.Clear(); _views.Clear(); }
            foreach (var c in all) c.Dispose();
        }

        private sealed class BatchScope : IDisposable
        {
            private ViewCollection _owner;
            public BatchScope(ViewCollection owner) { _owner = owner; }
            public void Dispose() { Interlocked.Exchange(ref _owner, null)?.EndBatch(); }
        }

        /// <summary>Lets plans read a view by name, like a dataset (views over views).</summary>
        private sealed class ViewSource : IStampedSource
        {
            private readonly DataView _view;
            public ViewSource(DataView view) { _view = view; }
            public string Name => _view.Name;
            public bool IsRemote => false;
            public (QueryResult Result, long Stamp) Capture() => _view.Computation.Capture(_view);
            public Schema Schema => Capture().Result.Schema;
            public IEnumerable<object[]> Scan(CancellationToken ct) => Capture().Result.Rows;
        }
    }
}
