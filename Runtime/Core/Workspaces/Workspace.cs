using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>
    /// An isolated, forkable copy of data for analysis (SPEC §11.2): its own <see cref="DataContext"/>
    /// (so queries, views, operators, bindings and agent tools work unchanged), seeded from its base
    /// copy-on-write. Changes stay in the workspace until merged or published; the base is never
    /// touched (SPEC §11.2 不污染原始数据). Checkpoints, rollback, compare, three-way merge with
    /// field-level conflict detection, and an operation history are built in.
    /// </summary>
    public sealed class Workspace : IDisposable
    {
        private readonly object _sync = new object();
        private readonly List<WorkspaceEvent> _history = new List<WorkspaceEvent>();
        private readonly List<Checkpoint> _checkpoints = new List<Checkpoint>();
        private readonly IDisposable _changeSub;
        internal Dictionary<string, DatasetState> ForkPoint;   // base state at fork / last merge, by dataset id

        internal Workspace(WorkspaceManager manager, string name, DataContext baseContext, Workspace parent, DataContext context)
        {
            Manager = manager;
            Id = Guid.NewGuid().ToString("N");
            Name = name;
            BaseContext = baseContext;
            Parent = parent;
            Context = context;
            Created = DateTimeOffset.UtcNow;
            _changeSub = context.Changes.SubscribeRaw(cs => Record("change", $"{cs.Operation} {cs.Changes.Count} record(s) → v{cs.NewVersion}", cs.DatasetName, cs.Source));
        }

        internal WorkspaceManager Manager { get; }
        public string Id { get; internal set; }
        public string Name { get; internal set; }
        public DateTimeOffset Created { get; internal set; }

        /// <summary>The data of this workspace. Use it like any context.</summary>
        public DataContext Context { get; }

        /// <summary>What it was forked from: the root context or <see cref="Parent"/>'s context.</summary>
        public DataContext BaseContext { get; }
        public Workspace Parent { get; }

        /// <summary>Version of each base dataset when it was forked (or last merged), by dataset name.</summary>
        public IReadOnlyDictionary<string, long> BaseVersions
        {
            get { lock (_sync) return ForkPoint.Values.ToDictionary(s => s.Name, s => s.Version, StringComparer.Ordinal); }
        }

        /// <summary>Everything that happened: changes, checkpoints, rollbacks, merges (SPEC §11.1 操作历史).</summary>
        public IReadOnlyList<WorkspaceEvent> History { get { lock (_sync) return _history.ToList(); } }

        public IReadOnlyList<Checkpoint> Checkpoints { get { lock (_sync) return _checkpoints.ToList(); } }

        public bool IsDisposed => Context.IsDisposed;

        internal void Record(string kind, string message, string dataset = null, string source = null)
        {
            lock (_sync)
            {
                _history.Add(new WorkspaceEvent(DateTimeOffset.UtcNow, kind, message, dataset, source));
                if (_history.Count > 10_000) _history.RemoveAt(0);
            }
        }

        // ── Datasets ───────────────────────────────────────────────

        /// <summary>Copies a dataset of any context into this workspace without copying its records (copy-on-write).</summary>
        public Dataset Import(Dataset dataset, string name = null)
        {
            var d = StateWriter.Install(Context, DatasetState.Capture(dataset), newId: Guid.NewGuid().ToString("N"), newName: name ?? dataset.Name);
            Record("import", $"imported '{dataset.Name}' v{dataset.Version}", d.Name);
            return d;
        }

        /// <summary>Copies a dataset of this workspace under a new name (copy-on-write).</summary>
        public Dataset Copy(string dataset, string newName)
        {
            var d = StateWriter.Install(Context, DatasetState.Capture(Context.Datasets[dataset]), newId: Guid.NewGuid().ToString("N"), newName: newName);
            Record("copy", $"copied '{dataset}' to '{newName}'", newName);
            return d;
        }

        // ── Checkpoints and rollback (SPEC §11.2) ──────────────────

        /// <summary>Remembers the current state of every dataset. Costs no record copies.</summary>
        public Checkpoint Checkpoint(string name, string note = null)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A checkpoint needs a name.", nameof(name));
            var cp = new Checkpoint(name, note, DateTimeOffset.UtcNow, DatasetState.CaptureAll(Context));
            lock (_sync)
            {
                if (_checkpoints.Any(c => c.Name == name)) throw new InvalidOperationException($"A checkpoint named '{name}' already exists.");
                _checkpoints.Add(cp);
            }
            Record("checkpoint", $"checkpoint '{name}'" + (note != null ? ": " + note : ""));
            return cp;
        }

        /// <summary>Returns every dataset to a checkpoint (as a new version, so views update); datasets created since are dropped.</summary>
        public void Rollback(string checkpoint)
        {
            Checkpoint cp;
            lock (_sync) cp = _checkpoints.FirstOrDefault(c => c.Name == checkpoint) ?? throw new ResourceNotFoundException("checkpoint", checkpoint);
            var drop = Context.Datasets.All.Where(d => !cp.States.ContainsKey(d.Id)).Select(d => d.Id).ToList();
            StateWriter.Apply(Context, cp.States.Values.Select(s => s.Fork()).ToList(), drop, source: "rollback:" + checkpoint);
            Record("rollback", $"rolled back to '{checkpoint}'");
        }

        // ── Compare and merge (SPEC §11.2) ─────────────────────────

        /// <summary>What changed here relative to the base since the fork (or last merge).</summary>
        public WorkspaceDiff CompareToBase()
        {
            lock (_sync) return WorkspaceDiff.Between(ForkPoint, DatasetState.CaptureAll(Context));
        }

        /// <summary>What differs between the base as it is now and this workspace.</summary>
        public WorkspaceDiff CompareWithBase() => WorkspaceDiff.Between(DatasetState.CaptureAll(BaseContext), DatasetState.CaptureAll(Context));

        /// <summary>
        /// Three-way merge of this workspace into its base: changes on either side since the fork
        /// are combined record by record and field by field; the same field changed differently on
        /// both sides is a conflict, resolved by <see cref="MergeOptions.Policy"/>. Nothing is
        /// applied unless every conflict is resolved.
        /// </summary>
        public MergeResult MergeIntoBase(MergeOptions options = null) => Manager.Merge(this, options);

        /// <summary>
        /// Controlled publication (SPEC §11.2 受控发布): merges into the base only if there are no
        /// unresolved conflicts and <paramref name="approve"/> (if given) accepts the diff.
        /// </summary>
        public MergeResult Publish(Func<WorkspaceDiff, bool> approve = null, MergeOptions options = null)
        {
            var diff = CompareToBase();
            if (approve != null && !approve(diff))
            {
                Record("publish", "rejected by approval");
                return MergeResult.Rejected(diff, "The publication was not approved.");
            }
            var r = Manager.Merge(this, options ?? new MergeOptions { Policy = ConflictPolicy.Fail });
            Record("publish", r.Applied ? "published" : $"not published: {r.Conflicts.Count} conflict(s)");
            return r;
        }

        internal void RestoreCheckpoint(Checkpoint cp) { lock (_sync) _checkpoints.Add(cp); }
        internal void RestoreEvent(WorkspaceEvent e) { lock (_sync) _history.Add(e); }

        internal Dictionary<string, DatasetState> ForkPointSnapshot { get { lock (_sync) return ForkPoint; } }

        /// <summary>Runs an operator in this workspace (SPEC §22 <c>scenario.ComputeAsync</c>); its datasets are the workspace's.</summary>
        public System.Threading.Tasks.Task<Compute.OperatorResult> ComputeAsync(string operatorName, IReadOnlyDictionary<string, object> parameters = null,
            object input = null, Compute.ExecutionOptions options = null)
            => Context.Compute.ExecuteAsync(operatorName, input, options, parameters);

        /// <summary>
        /// Saves the project this workspace belongs to (SPEC §22 <c>scenario.SaveAsync()</c>): where it was
        /// last saved or opened from, else <c>{name}.dcproject</c> under the app's data directory.
        /// </summary>
        public System.Threading.Tasks.Task SaveAsync(string path = null)
        {
            var root = BaseContext;
            for (var p = Parent; p != null; p = p.Parent) root = p.BaseContext;
            DataProject.Save(root, path ?? root.ProjectPath ?? DataProject.SafeFileName(root.Name ?? "project") + ".dcproject", fileSystem: root.ProjectFileSystem);
            return System.Threading.Tasks.Task.CompletedTask;
        }

        internal void ResetForkPoint(Dictionary<string, DatasetState> state)
        {
            lock (_sync) ForkPoint = state;
        }

        public void Dispose()
        {
            _changeSub.Dispose();
            Context.Dispose();
            Manager.Detach(this);
        }

        public override string ToString() => $"workspace '{Name}' ({Context.Datasets.All.Count} datasets)";
    }

    public sealed class WorkspaceEvent
    {
        internal WorkspaceEvent(DateTimeOffset at, string kind, string message, string dataset, string source)
        {
            At = at; Kind = kind; Message = message; Dataset = dataset; Source = source;
        }

        public DateTimeOffset At { get; }

        /// <summary><c>change</c>, <c>fork</c>, <c>import</c>, <c>copy</c>, <c>checkpoint</c>, <c>rollback</c>, <c>merge</c>, <c>publish</c>.</summary>
        public string Kind { get; }
        public string Message { get; }
        public string Dataset { get; }
        public string Source { get; }
        public override string ToString() => $"{At:u} [{Kind}] {Dataset} {Message}";
    }

    public sealed class Checkpoint
    {
        internal Checkpoint(string name, string note, DateTimeOffset at, Dictionary<string, DatasetState> states)
        {
            Name = name; Note = note; At = at; States = states;
        }

        public string Name { get; }
        public string Note { get; }
        public DateTimeOffset At { get; }
        internal Dictionary<string, DatasetState> States { get; }

        /// <summary>Version of each dataset at the checkpoint, by name.</summary>
        public IReadOnlyDictionary<string, long> Versions => States.Values.ToDictionary(s => s.Name, s => s.Version, StringComparer.Ordinal);
    }

    /// <summary>The workspaces of a root context (SPEC §11): create, fork, list, compare, merge, remove.</summary>
    public sealed class WorkspaceManager : IDisposable
    {
        private readonly DataContext _root;
        private readonly Dictionary<string, Workspace> _items = new Dictionary<string, Workspace>(StringComparer.Ordinal);

        internal WorkspaceManager(DataContext root) { _root = root; }

        public DataContext Root => _root;

        public IReadOnlyList<Workspace> All { get { lock (_items) return _items.Values.OrderBy(w => w.Name, StringComparer.Ordinal).ToList(); } }
        public bool TryGet(string name, out Workspace w) { lock (_items) return _items.TryGetValue(name ?? "", out w); }
        public Workspace this[string name] => TryGet(name, out var w) ? w : throw new ResourceNotFoundException("workspace", name);

        /// <summary>A new, empty workspace.</summary>
        public Workspace Create(string name) => Add(name, null, empty: true, null);

        /// <summary>
        /// Forks the root (or <paramref name="from"/>) into a new workspace. Records are shared
        /// copy-on-write, so forking is cheap whatever the data size. <paramref name="datasets"/>
        /// limits the fork to some datasets.
        /// </summary>
        public Workspace Fork(string name, Workspace from = null, IEnumerable<string> datasets = null)
            => Add(name, from, empty: false, datasets?.ToList());

        private Workspace Add(string name, Workspace from, bool empty, IReadOnlyList<string> only)
        {
            _root.Security.Demand(Security.DataAction.ManageWorkspace, "workspace", name, audit: true);
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A workspace needs a name.", nameof(name));
            lock (_items) if (_items.ContainsKey(name)) throw new InvalidOperationException($"A workspace named '{name}' already exists.");
            var baseCtx = from?.Context ?? _root;
            var ctx = CreateContext(baseCtx, _root.Name + "/" + name);
            var w = new Workspace(this, name, baseCtx, from, ctx);
            var state = empty ? new Dictionary<string, DatasetState>(StringComparer.Ordinal)
                : DatasetState.CaptureAll(baseCtx, only == null ? (Func<Dataset, bool>)null : d => only.Contains(d.Name));
            if (only != null && only.Any(n => !baseCtx.Datasets.Contains(n))) { w.Dispose(); throw new ResourceNotFoundException("dataset", only.First(n => !baseCtx.Datasets.Contains(n))); }
            foreach (var s in state.Values) StateWriter.Install(ctx, s);
            w.ResetForkPoint(state);
            CopyInteractionState(baseCtx, ctx);
            lock (_items)
            {
                if (_items.ContainsKey(name)) { w.Dispose(); throw new InvalidOperationException($"A workspace named '{name}' already exists."); }
                _items[name] = w;
            }
            _root.Catalog.Register(new CatalogEntry(ResourceKinds.Workspace, "workspace:" + name, name, w,
                metadata: new Dictionary<string, string> { ["base"] = from?.Name ?? "(root)" }));
            w.Record(empty ? "create" : "fork", empty ? "created empty" : $"forked from {from?.Name ?? "root"} ({state.Count} datasets)");
            return w;
        }

        /// <summary>Recreates a saved workspace (empty; the project loader fills it).</summary>
        internal Workspace Restore(string name, Workspace parent, string id, DateTimeOffset created)
        {
            var baseCtx = parent?.Context ?? _root;
            var w = new Workspace(this, name, baseCtx, parent, CreateContext(baseCtx, _root.Name + "/" + name));
            if (id != null) w.Id = id;
            w.Created = created;
            w.ResetForkPoint(new Dictionary<string, DatasetState>(StringComparer.Ordinal));
            lock (_items)
            {
                if (_items.ContainsKey(name)) { w.Dispose(); throw new InvalidOperationException($"A workspace named '{name}' already exists."); }
                _items[name] = w;
            }
            _root.Catalog.Register(new CatalogEntry(ResourceKinds.Workspace, "workspace:" + name, name, w,
                metadata: new Dictionary<string, string> { ["base"] = parent?.Name ?? "(root)" }));
            return w;
        }

        /// <summary>A context for a workspace: ephemeral storage, the base's platform, types and custom operators.</summary>
        internal static DataContext CreateContext(DataContext baseCtx, string name)
        {
            var options = new DataContextOptions { Name = name, Storage = new EphemeralStorageProvider(), Platform = baseCtx.Platform };
            foreach (var p in baseCtx.Extensions.For(ExtensionPoints.DataType).Select(e => e.Instance).OfType<IDataTypeProvider>()) options.TypeProviders.Add(p);
            var ctx = DataContext.Create(options);
            ctx.Security.InheritFrom(baseCtx.Security);
            foreach (var op in baseCtx.Operators.Custom) ctx.Operators.Register(op);
            return ctx;
        }

        /// <summary>Parameters, selections and entity mappings start as copies of the base's (the analysis scene, SPEC §11.1).</summary>
        internal static void CopyInteractionState(DataContext from, DataContext to)
        {
            // External sources read on demand are references, not data: the workspace reads them too (read-only).
            foreach (var src in from.Sources.All.Where(x => x.Mode == Connectivity.SourceMode.Reference || x.Mode == Connectivity.SourceMode.CachedReference))
                if (!to.Sources.TryGet(src.Name, out _))
                    to.Sources.Register(src.Name, src.Connector, new Connectivity.SourceOptions
                    {
                        Mode = src.Mode, Dataset = src.Options.Dataset, CacheTtl = src.Options.CacheTtl, RemoteExecution = src.Options.RemoteExecution,
                        Connection = src.Options.Connection, AllowWrite = false
                    });
            foreach (var m in from.Identity.Mappings.Where(m => m.Origin == "registered")) to.Identity.Map(m.EntityType, m.Dataset, m.Field, m.ToFieldValue);
            foreach (var p in from.Parameters.All)
                if (!to.Parameters.TryGet(p.Name, out _))
                {
                    var c = to.Parameters.Create(p.Name, p.Value, p.Type, p.Description);
                    if (p.AllowedValues.Count > 0 || p.Minimum != null || p.Maximum != null || !p.Nullable) c.Constrain(p.AllowedValues, p.Minimum, p.Maximum, p.Nullable);
                }
            foreach (var s in from.Selections.All)
                if (!to.Selections.TryGet(s.Name, out _))
                {
                    var c = to.Selections.Create(s.Name, s.EntityType, s.Description);
                    if (s.Kind != SelectionKind.Composite) c.Restore(s.ToJson(), "fork");
                }
            // Composites after all their operands exist, pointing at the copies.
            foreach (var s in from.Selections.All.Where(x => x.Kind == SelectionKind.Composite))
                to.Selections[s.Name].SetComposite(s.Operator.Value, s.Operands.Select(o => to.Selections[o.Name]).ToList(), "fork");
        }

        internal void Detach(Workspace w)
        {
            lock (_items) if (_items.TryGetValue(w.Name, out var x) && x == w) _items.Remove(w.Name);
            if (!_root.IsDisposed) _root.Catalog.Unregister(ResourceKinds.Workspace, "workspace:" + w.Name);
        }

        public bool Remove(string name)
        {
            if (TryGet(name, out _)) _root.Security.Demand(Security.DataAction.ManageWorkspace, "workspace", name, audit: true);
            Workspace w;
            lock (_items) { if (!_items.TryGetValue(name ?? "", out w)) return false; _items.Remove(name); }
            w.Dispose();
            _root.Catalog.Unregister(ResourceKinds.Workspace, "workspace:" + name);
            return true;
        }

        /// <summary>Differences between two workspaces (null means the root).</summary>
        public WorkspaceDiff Compare(Workspace a, Workspace b)
            => WorkspaceDiff.Between(DatasetState.CaptureAll(a?.Context ?? _root), DatasetState.CaptureAll(b?.Context ?? _root));

        internal MergeResult Merge(Workspace source, MergeOptions options)
        {
            _root.Security.Demand(Security.DataAction.ManageWorkspace, "workspace", source.Name, audit: true);
            // Optimistic: planned against captured versions; if either side is written meanwhile, plan again.
            for (int attempt = 0; ; attempt++)
            {
                try { return MergeOnce(source, options); }
                catch (DataConflictException) when (attempt < 8) { }
            }
        }

        private MergeResult MergeOnce(Workspace source, MergeOptions options)
        {
            options ??= new MergeOptions();
            var target = source.BaseContext;
            if (target.IsDisposed) throw new ObjectDisposedException("base of workspace '" + source.Name + "'");
            Dictionary<string, DatasetState> basePoint;
            basePoint = source.ForkPointSnapshot;
            var theirs = DatasetState.CaptureAll(source.Context);
            var ours = DatasetState.CaptureAll(target);
            var plan = ThreeWayMerge.Plan(basePoint, ours, theirs, options);
            if (plan.Conflicts.Any(c => !c.Resolved))
            {
                source.Record("merge", $"blocked: {plan.Conflicts.Count(c => !c.Resolved)} unresolved conflict(s)");
                return new MergeResult(false, plan.Conflicts, plan.Diff, null);
            }
            var expected = ours.ToDictionary(kv => kv.Key, kv => kv.Value.Version, StringComparer.Ordinal);
            try { StateWriter.Apply(target, plan.Writes, plan.Drops, source: "merge:" + source.Name, expected: expected); }
            catch (ConstraintViolationException ex)
            {
                // E.g. both sides gave different records the same unique value: report, apply nothing.
                var conflicts = plan.Conflicts.Concat(new[] { new MergeConflict(ConflictKind.Constraint, ex.Dataset, null, null, ex.Field, null, null, ex.Message) }).ToList();
                source.Record("merge", "blocked: " + ex.Message);
                return new MergeResult(false, conflicts, plan.Diff, null, ex.Message);
            }
            foreach (var w in plan.Writes)
                if (target.TryGetDatasetById(w.Id, out var written))
                    target.Lineage.Record(new Provenance.LineageRecord
                    {
                        Kind = "merge", Output = written.Name, OutputVersion = written.Version, StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow,
                        Status = "succeeded", Environment = target.Lineage.Environment(null),
                        Sources = theirs.TryGetValue(w.Id, out var t) ? new[] { new Provenance.SourceVersion("workspace:" + source.Name + "/" + t.Name, t.Version) } : Array.Empty<Provenance.SourceVersion>(),
                        Parameters = Serialization.JsonNode.Object().Set("policy", (options.Policy).ToString()).Set("conflicts", (long)plan.Conflicts.Count)
                    });
            // The merged state is the new common ancestor.
            var merged = DatasetState.CaptureAll(target, d => theirs.ContainsKey(d.Id) || basePoint.ContainsKey(d.Id));
            source.ResetForkPoint(merged);
            // Bring the workspace up to the merged state too (it may lack the base's own changes).
            var back = merged.Values.Where(m => !theirs.TryGetValue(m.Id, out var t) || ThreeWayMerge.Differs(m, t)).Select(m => m.Fork()).ToList();
            if (back.Count > 0) StateWriter.Apply(source.Context, back, null, source: "merge:" + source.Name,
                expected: theirs.ToDictionary(kv => kv.Key, kv => kv.Value.Version, StringComparer.Ordinal));
            source.Record("merge", $"merged into {(source.Parent?.Name ?? "root")}: {plan.Diff.Summary}");
            return new MergeResult(true, plan.Conflicts, plan.Diff, merged.Values.ToDictionary(s => s.Name, s => s.Version, StringComparer.Ordinal));
        }

        public void Dispose()
        {
            List<Workspace> all;
            lock (_items) { all = _items.Values.ToList(); _items.Clear(); }
            foreach (var w in all) w.Dispose();
        }
    }

    /// <summary>Keeps nothing: workspace data lives in memory (shared copy-on-write) and is saved explicitly.</summary>
    internal sealed class EphemeralStorageProvider : IStorageProvider
    {
        public StorageProviderInfo Info { get; } = new StorageProviderInfo("ephemeral", "1.0.0", StorageCapabilities.AtomicMultiDataset,
            description: "Workspace memory; persisted only by saving the workspace or project.");
        public void Open(TypeResolver types) { }
        public IReadOnlyList<StoredDataset> LoadCatalog() => Array.Empty<StoredDataset>();
        public IEnumerable<StoredRecord> LoadRecords(string datasetId, string collection, Schema schema) => Array.Empty<StoredRecord>();
        public void Commit(StorageCommit commit) { }
        public void Dispose() { }
    }
}
