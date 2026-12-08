using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>Settings for <see cref="DataContext.Create"/>.</summary>
    public sealed class DataContextOptions
    {
        /// <summary>Human-readable name (diagnostics, editor).</summary>
        public string Name { get; set; }

        /// <summary>Where data is persisted. Default: a fresh <see cref="InMemoryStorageProvider"/>.</summary>
        public IStorageProvider Storage { get; set; }

        /// <summary>Platform services. Default: <see cref="DataPlatform.Current"/>.</summary>
        public IDataPlatform Platform { get; set; }

        /// <summary>Custom logical types available to this context.</summary>
        public IList<IDataTypeProvider> TypeProviders { get; } = new List<IDataTypeProvider>();
    }

    /// <summary>
    /// An isolated DataCore environment (SPEC §4, §14.1): it owns its datasets, catalog, change
    /// feed, transactions and storage. Several contexts can run side by side in one process and
    /// share nothing; disposing a context releases everything it owns.
    /// </summary>
    public sealed class DataContext : IDisposable
    {
        private readonly object _commitLock = new object();
        private readonly Dictionary<string, Dataset> _byName = new Dictionary<string, Dataset>(StringComparer.Ordinal);
        private readonly Dictionary<string, Dataset> _byId = new Dictionary<string, Dataset>(StringComparer.Ordinal);
        private readonly AsyncLocal<DataTransaction> _current = new AsyncLocal<DataTransaction>();
        private readonly IStorageProvider _storage;
        private volatile bool _disposed;

        private DataContext(DataContextOptions options)
        {
            Id = Guid.NewGuid().ToString("N");
            Name = options.Name ?? "context-" + Id.Substring(0, 8);
            Platform = options.Platform ?? DataPlatform.Current;
            Types = new TypeResolver();
            foreach (var p in options.TypeProviders) Types.Register(p);
            if (!options.TypeProviders.Any(p => p.Name == "tensor")) Types.Register(new AroAro.DataCore.Models.TensorTypeProvider());   // built in (SPEC §5.1 Tensor)
            Changes = new ChangeFeed(this);
            Catalog = new DataCatalog(this);
            Extensions = new ExtensionRegistry();
            Datasets = new DatasetCollection(this);
            Diagnostics = new AroAro.DataCore.Reactive.DataDiagnostics(this);
            Parameters = new AroAro.DataCore.Reactive.ParameterCollection(this);
            Selections = new AroAro.DataCore.Reactive.SelectionCollection(this);
            Identity = new AroAro.DataCore.Reactive.EntityIdentity(this);
            _storage = options.Storage ?? new InMemoryStorageProvider();
            Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Storage, _storage.Info.Name, _storage.Info.Version,
                capabilities: _storage.Info.Capabilities.ToString().Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries),
                platforms: _storage.Info.Platforms, description: _storage.Info.Description), _storage);
            foreach (var p in options.TypeProviders)
                Extensions.Register(new ExtensionDescriptor(ExtensionPoints.DataType, p.Name, p.Version), p);
        }

        /// <summary>Creates and opens a context, loading the catalog from its storage.</summary>
        private static readonly List<DataContext> _live = new List<DataContext>();

        /// <summary>Contexts created and not yet disposed — what monitors and editor tools can attach to (SPEC §3 可观测性, §16 Runtime Monitor).</summary>
        public static IReadOnlyList<DataContext> Live { get { lock (_live) return _live.ToList(); } }

        public static DataContext Create(DataContextOptions options = null)
        {
            var ctx = new DataContext(options ?? new DataContextOptions());
            try
            {
                ctx.Open();
                _ = ctx.Operators; // built-in operators and samples are discoverable from the start
                _ = ctx.Samples;
                lock (_live) _live.Add(ctx);
                return ctx;
            }
            catch
            {
                ctx.Dispose();
                throw;
            }
        }

        public string Id { get; }
        public string Name { get; }
        public IDataPlatform Platform { get; }

        /// <summary>Logical types (built-in and registered) used to validate and serialize values.</summary>
        public TypeResolver Types { get; }

        public DatasetCollection Datasets { get; }
        public DataCatalog Catalog { get; }
        public ChangeFeed Changes { get; }
        public ExtensionRegistry Extensions { get; }

        private AroAro.DataCore.Plan.QueryEngine _queries;
        private AroAro.DataCore.Reactive.ViewCollection _views;
        private readonly object _lazy = new object();

        /// <summary>Reactive parameters (SPEC §8).</summary>
        public AroAro.DataCore.Reactive.ParameterCollection Parameters { get; private set; }

        /// <summary>Shared selections (SPEC §9).</summary>
        public AroAro.DataCore.Reactive.SelectionCollection Selections { get; private set; }

        /// <summary>Entity identity mappings across datasets (SPEC §5.4).</summary>
        public AroAro.DataCore.Reactive.EntityIdentity Identity { get; private set; }

        private AroAro.DataCore.Compute.OperatorRegistry _operators;
        private AroAro.DataCore.Compute.JobManager _jobs;

        /// <summary>Registered data operators (SPEC §7.3).</summary>
        public AroAro.DataCore.Compute.OperatorRegistry Operators
        {
            get { ThrowIfDisposed(); if (_operators == null) lock (_lazy) _operators ??= new AroAro.DataCore.Compute.OperatorRegistry(this); return _operators; }
        }

        private AroAro.DataCore.Compute.ComputeFacade _compute;

        /// <summary>One-call operator execution (SPEC §17.2 <c>context.Compute.ExecuteAsync</c>).</summary>
        public AroAro.DataCore.Compute.ComputeFacade Compute
        {
            get { ThrowIfDisposed(); if (_compute == null) lock (_lazy) _compute ??= new AroAro.DataCore.Compute.ComputeFacade(this); return _compute; }
        }

        private AroAro.DataCore.Workspaces.WorkspaceManager _workspaces;
        private AroAro.DataCore.Workspaces.SessionCollection _sessions;

        /// <summary>Workspaces forked from this context (SPEC §11.2).</summary>
        public AroAro.DataCore.Workspaces.WorkspaceManager Workspaces
        {
            get { ThrowIfDisposed(); if (_workspaces == null) lock (_lazy) _workspaces ??= new AroAro.DataCore.Workspaces.WorkspaceManager(this); return _workspaces; }
        }

        /// <summary>Live sessions (users, app instances, agents) working with this context (SPEC §11.1).</summary>
        public AroAro.DataCore.Workspaces.SessionCollection Sessions
        {
            get { ThrowIfDisposed(); if (_sessions == null) lock (_lazy) _sessions ??= new AroAro.DataCore.Workspaces.SessionCollection(this); return _sessions; }
        }

        private AroAro.DataCore.Provenance.LineageStore _lineage;
        private AroAro.DataCore.Provenance.VersionStore _versions;
        private AroAro.DataCore.Provenance.ArtifactStore _artifacts;

        /// <summary>How results were produced (SPEC §13.3).</summary>
        public AroAro.DataCore.Provenance.LineageStore Lineage
        {
            get { ThrowIfDisposed(); if (_lineage == null) lock (_lazy) _lineage ??= new AroAro.DataCore.Provenance.LineageStore(this); return _lineage; }
        }

        /// <summary>Pinned dataset versions (SPEC §12.3 Version Pinning).</summary>
        public AroAro.DataCore.Provenance.VersionStore Versions
        {
            get { ThrowIfDisposed(); if (_versions == null) lock (_lazy) _versions ??= new AroAro.DataCore.Provenance.VersionStore(this); return _versions; }
        }

        /// <summary>Computed outcomes kept for later (SPEC §4 DataArtifact, §12 Artifact Store).</summary>
        public AroAro.DataCore.Provenance.ArtifactStore Artifacts
        {
            get { ThrowIfDisposed(); if (_artifacts == null) lock (_lazy) _artifacts ??= new AroAro.DataCore.Provenance.ArtifactStore(this); return _artifacts; }
        }

        private AroAro.DataCore.Connectivity.ConnectorRegistry _connectors;
        private AroAro.DataCore.Connectivity.FormatRegistry _formats;
        private AroAro.DataCore.Connectivity.SourceCollection _sources;

        /// <summary>Connector types (SPEC §6 Connector Registry).</summary>
        public AroAro.DataCore.Connectivity.ConnectorRegistry Connectors
        {
            get { ThrowIfDisposed(); if (_connectors == null) lock (_lazy) _connectors ??= new AroAro.DataCore.Connectivity.ConnectorRegistry(this); return _connectors; }
        }

        /// <summary>File formats (SPEC §20 IDataFormatProvider).</summary>
        public AroAro.DataCore.Connectivity.FormatRegistry Formats
        {
            get { ThrowIfDisposed(); if (_formats == null) lock (_lazy) _formats ??= new AroAro.DataCore.Connectivity.FormatRegistry(this); return _formats; }
        }

        private AroAro.DataCore.Streaming.StreamCollection _streams;
        private AroAro.DataCore.Connectivity.TransportRegistry _transports;

        /// <summary>Streaming transports (SPEC §20 IDataTransport).</summary>
        public AroAro.DataCore.Connectivity.TransportRegistry Transports
        {
            get { ThrowIfDisposed(); if (_transports == null) lock (_lazy) _transports ??= new AroAro.DataCore.Connectivity.TransportRegistry(this); return _transports; }
        }

        /// <summary>Live data streams (SPEC §10).</summary>
        public AroAro.DataCore.Streaming.StreamCollection Streams
        {
            get { ThrowIfDisposed(); if (_streams == null) lock (_lazy) _streams ??= new AroAro.DataCore.Streaming.StreamCollection(this); return _streams; }
        }

        /// <summary>Registered external sources (SPEC §4 DataSource, §6 接入模式).</summary>
        public AroAro.DataCore.Connectivity.SourceCollection Sources
        {
            get { ThrowIfDisposed(); if (_sources == null) lock (_lazy) _sources ??= new AroAro.DataCore.Connectivity.SourceCollection(this); return _sources; }
        }

        /// <summary>Where this context's project was last saved or opened from (<c>DataProject</c>).</summary>
        public string ProjectPath { get; internal set; }
        internal AroAro.DataCore.Platform.IFileSystem ProjectFileSystem { get; set; }

        /// <summary>Saved sources a project open could not register (kept as saved, so the next save does not drop them).</summary>
        internal Dictionary<string, AroAro.DataCore.Serialization.JsonNode> UnrestoredConnections { get; } = new Dictionary<string, AroAro.DataCore.Serialization.JsonNode>(StringComparer.Ordinal);

        /// <summary>Saved views waiting for a source to connect, or that failed to restore (kept as saved).</summary>
        internal Dictionary<string, AroAro.DataCore.Serialization.JsonNode> UnrestoredViews { get; } = new Dictionary<string, AroAro.DataCore.Serialization.JsonNode>(StringComparer.Ordinal);

        /// <summary>Saved named queries waiting for a source to connect, or that failed to restore (kept as saved).</summary>
        internal Dictionary<string, AroAro.DataCore.Serialization.JsonNode> UnrestoredQueries { get; } = new Dictionary<string, AroAro.DataCore.Serialization.JsonNode>(StringComparer.Ordinal);

        private AroAro.DataCore.Models.DataModelRegistry _models;
        private AroAro.DataCore.Models.AssetStore _assets;

        /// <summary>Data models (time series, spatial, document, tensor, asset) over tables and graphs (SPEC §5.1, §20).</summary>
        public AroAro.DataCore.Models.DataModelRegistry Models
        {
            get { ThrowIfDisposed(); if (_models == null) lock (_lazy) _models ??= new AroAro.DataCore.Models.DataModelRegistry(this); return _models; }
        }

        /// <summary>Binary assets by reference (SPEC §5.1 Binary/Asset).</summary>
        public AroAro.DataCore.Models.AssetStore Assets
        {
            get { ThrowIfDisposed(); if (_assets == null) lock (_lazy) _assets ??= new AroAro.DataCore.Models.AssetStore(this); return _assets; }
        }

        private AroAro.DataCore.Quality.ProfileStore _profiles;
        private AroAro.DataCore.Quality.ValidationService _validation;

        /// <summary>Data profiles (SPEC §13.1), per dataset version.</summary>
        public AroAro.DataCore.Quality.ProfileStore Profiles
        {
            get { ThrowIfDisposed(); if (_profiles == null) lock (_lazy) _profiles ??= new AroAro.DataCore.Quality.ProfileStore(this); return _profiles; }
        }

        /// <summary>Data validation (SPEC §13.2); results are a queryable dataset.</summary>
        public AroAro.DataCore.Quality.ValidationService Validation
        {
            get { ThrowIfDisposed(); if (_validation == null) lock (_lazy) _validation ??= new AroAro.DataCore.Quality.ValidationService(this); return _validation; }
        }

        private AroAro.DataCore.Sync.DataSync _sync;

        /// <summary>Cross-device synchronization through <see cref="AroAro.DataCore.Sync.ISyncProvider"/>s (SPEC §12.3).</summary>
        public AroAro.DataCore.Sync.DataSync Sync
        {
            get { ThrowIfDisposed(); if (_sync == null) lock (_lazy) _sync ??= new AroAro.DataCore.Sync.DataSync(this); return _sync; }
        }

        private AroAro.DataCore.Security.DataSecurity _security;

        /// <summary>Principals, policies, sensitive-field masking and the audit log (SPEC §19).</summary>
        public AroAro.DataCore.Security.DataSecurity Security
        {
            get { if (_security == null) lock (_lazy) _security ??= new AroAro.DataCore.Security.DataSecurity(this); return _security; }
        }

        private SampleDatasetCatalog _samples;

        /// <summary>Sample datasets, built-in and registered (SPEC §20 extension through the same registry).</summary>
        public SampleDatasetCatalog Samples
        {
            get { ThrowIfDisposed(); if (_samples == null) lock (_lazy) _samples ??= new SampleDatasetCatalog(this); return _samples; }
        }

        /// <summary>Operator runs (SPEC §4 DataJob).</summary>
        public AroAro.DataCore.Compute.JobManager Jobs
        {
            get { ThrowIfDisposed(); if (_jobs == null) lock (_lazy) _jobs ??= new AroAro.DataCore.Compute.JobManager(this); return _jobs; }
        }

        /// <summary>Counters, view states and structured events (SPEC §3 Observability).</summary>
        public AroAro.DataCore.Reactive.DataDiagnostics Diagnostics { get; private set; }

        /// <summary>What stores this context's data (SPEC §12.1): name, capabilities, platforms.</summary>
        public StorageProviderInfo StorageInfo => _storage.Info;

        /// <summary>Continuously updated query results and their dataflow (SPEC §8).</summary>
        public AroAro.DataCore.Reactive.ViewCollection Views
        {
            get
            {
                ThrowIfDisposed();
                if (_views == null) lock (_lazy) _views ??= new AroAro.DataCore.Reactive.ViewCollection(this);
                return _views;
            }
        }

        /// <summary>Compiles and runs portable query plans over this context's datasets and sources (SPEC §7).</summary>
        public AroAro.DataCore.Plan.QueryEngine Queries
        {
            get
            {
                ThrowIfDisposed();
                if (_queries == null) Interlocked.CompareExchange(ref _queries, new AroAro.DataCore.Plan.QueryEngine(this), null);
                return _queries;
            }
        }
        public StorageProviderInfo Storage => _storage.Info;

        public bool IsDisposed => _disposed;

        // ── Transactions ───────────────────────────────────────────

        /// <summary>The transaction active on this logical call flow, if any.</summary>
        public DataTransaction CurrentTransaction
        {
            get
            {
                var tx = _current.Value;
                return tx != null && tx.State == TransactionState.Active ? tx : null;
            }
        }

        /// <summary>Starts a transaction for the current call flow (including awaited continuations).</summary>
        public DataTransaction BeginTransaction()
        {
            ThrowIfDisposed();
            if (CurrentTransaction != null) throw new InvalidOperationException("A transaction is already active; nested transactions are not supported.");
            var tx = new DataTransaction(this, implicitScope: false);
            _current.Value = tx;
            return tx;
        }

        /// <summary>Runs <paramref name="work"/> in a transaction and commits it; rolls back if it throws.</summary>
        public void Transact(Action work)
        {
            using (var tx = BeginTransaction())
            {
                work();
                tx.Commit();
            }
        }

        internal void EndTransaction(DataTransaction tx)
        {
            if (_current.Value == tx) _current.Value = null;
        }

        /// <summary>
        /// Stages a write in the current transaction, or — outside a transaction — validates and
        /// commits it as one operation under the commit lock (so independent single writes never
        /// conflict with each other).
        /// </summary>
        internal void Write(Dataset dataset, ChangeOperation operation, WriteOptions options, Action<WriteScope> stage)
        {
            dataset.ThrowIfDropped();
            InternalDatasets.Check(dataset.Name, "written");
            Security.Demand(AroAro.DataCore.Security.DataAction.Write, "dataset", dataset.Name, audit: true);
            var tx = CurrentTransaction;
            if (tx != null)
            {
                Stage(tx, dataset, operation, options, stage);
                return;
            }
            // Optimistic: stage outside the commit lock (user callbacks — predicates, input
            // dictionaries — never run while other threads are blocked), then commit under it. If
            // another commit got in between, stage again. After a few attempts, stage under the lock
            // so a busy dataset cannot starve the writer. Callbacks may therefore run more than once.
            for (int attempt = 0; ; attempt++)
            {
                bool locked = attempt >= MaxOptimisticAttempts;
                if (locked) Monitor.Enter(_commitLock);
                try
                {
                    var single = new DataTransaction(this, implicitScope: true);
                    Stage(single, dataset, operation, options, stage);
                    single.CommitInternal();
                    break;
                }
                catch (DataConflictException) when (!locked)
                {
                    // Someone committed this dataset while we staged; try again on fresh data.
                }
                finally
                {
                    if (locked) Monitor.Exit(_commitLock);
                }
            }
            Changes.Drain();
        }

        private const int MaxOptimisticAttempts = 8;

        private static void Stage(DataTransaction tx, Dataset dataset, ChangeOperation operation, WriteOptions options, Action<WriteScope> stage)
        {
            var s = tx.Stage(dataset);
            var scope = new WriteScope(s, dataset.Context._commitLock);
            stage(scope);            // a throw here discards the pending batch: the transaction is unchanged
            scope.Flush();
            s.Operations.Add(operation);
            options ??= WriteOptions.Default;
            if (options.EventTime.HasValue) s.EventTime = options.EventTime;
            if (options.Source != null) s.Source = options.Source;
        }

        /// <summary>
        /// A read view of a collection. Inside a transaction the view includes its own writes, and
        /// the first read records the dataset's version so a later write detects lost updates.
        /// </summary>
        internal CollectionView ReadView(Dataset dataset, string collection)
        {
            dataset.ThrowIfDropped();
            var tx = CurrentTransaction;
            lock (_commitLock)
            {
                if (tx != null) return new CollectionView(tx.Stage(dataset).Overlay(collection), dataset.Name, _commitLock);
                return new CollectionView(new CollectionOverlay(dataset.Collection(collection)), dataset.Name, _commitLock);
            }
        }

        /// <summary>True when the caller runs inside a transaction (reads then go through its view).</summary>
        internal bool InTransaction => CurrentTransaction != null;

        /// <summary>Runs a short read against committed state under the commit lock.</summary>
        internal T ReadCommitted<T>(Func<T> read)
        {
            lock (_commitLock) return read();
        }

        /// <summary>Record count as the caller sees it.</summary>
        internal int ReadCommittedOrView(Dataset dataset, string collection)
        {
            if (InTransaction) return ReadView(dataset, collection).All().Count();
            lock (_commitLock) return dataset.Collection(collection).Count;
        }

        internal long ReadVersion(Dataset dataset)
        {
            lock (_commitLock) return dataset.Version;
        }

        /// <summary>
        /// Commits a transaction. Everything that can fail — conflict checks, migrations, index
        /// builds, encoding — happens before storage is asked to persist; after storage succeeds,
        /// only reference swaps and in-place updates that cannot fail remain. Change sets are
        /// queued in commit order and delivered by <see cref="ChangeFeed.Drain"/>.
        /// </summary>
        internal void CommitCore(DataTransaction tx)
        {
            ThrowIfDisposed();
            var schemaChanged = new List<Dataset>();
            lock (_commitLock)
            {
                var stages = tx.Stages.Where(s => s.HasChanges).ToList();
                foreach (var s in stages)
                {
                    if (s.Dataset.IsDropped) throw new ResourceNotFoundException("dataset", s.Dataset.Name);
                    if (s.Dataset.Version != s.BaseVersion) throw new DataConflictException(s.Dataset.Name, s.BaseVersion, s.Dataset.Version);
                }
                if (stages.Count == 0) return;

                // 1. Prepare: replacement collections, record changes, the storage commit.
                var prepared = new List<(DatasetStage Stage, string Name, CollectionOverlay Overlay, RecordCollection Replacement, List<RecordChange> Changes)>();
                var commit = new StorageCommit(tx.Id);
                foreach (var s in stages)
                {
                    foreach (var kv in s.Overlays.Where(o => !o.Value.IsEmpty))
                    {
                        var o = kv.Value;
                        RecordCollection replacement = null;
                        var w = new CollectionWrite(s.Dataset.Id, kv.Key, o.Schema);
                        if (o.NewSchema != null || o.Truncated)
                        {
                            replacement = new RecordCollection(kv.Key, o.Schema);
                            replacement.InheritSequence(o.Committed);
                            replacement.Load(new CollectionView(o, s.Dataset.Name, _commitLock).All());
                            w.Truncate = true;
                            w.Upserts.AddRange(replacement.Snapshot());
                        }
                        else
                        {
                            foreach (var c in o.Changes)
                                if (c.Value == null) w.Deletes.Add(c.Key); else w.Upserts.Add(c.Value);
                        }
                        commit.Writes.Add(w);
                        var changes = new List<RecordChange>();
                        foreach (var key in o.Order)
                        {
                            var after = o.Changes[key];
                            o.Before.TryGetValue(key, out var before);
                            if (before != null || after != null)
                                changes.Add(new RecordChange(s.Dataset.Kind == DatasetKind.Table ? null : kv.Key, key, before, after));
                        }
                        prepared.Add((s, kv.Key, o, replacement, changes));
                    }
                    var schemas = s.Overlays.Where(o => o.Value.NewSchema != null).ToDictionary(o => o.Key, o => o.Value.NewSchema);
                    commit.CatalogUpserts.Add(s.Dataset.ToStored(s.BaseVersion + 1, schemas));
                }

                // 2. Persist. If this throws, nothing in memory has changed.
                try
                {
                    _storage.Commit(commit);
                }
                catch (Exception ex) when (!(ex is DataCoreException))
                {
                    throw new StorageException($"Storage '{_storage.Info.Name}' failed to commit; nothing was changed. {ex.Message}", ex);
                }

                // 3. Apply (cannot fail) and queue change sets in commit order.
                var now = DateTimeOffset.UtcNow;
                var changeSets = new List<DataChangeSet>();
                foreach (var s in stages)
                {
                    var changes = new List<RecordChange>();
                    Schema newSchema = null;
                    foreach (var p in prepared.Where(x => x.Stage == s))
                    {
                        if (p.Replacement != null) s.Dataset.ReplaceCollection(p.Name, p.Replacement);
                        else
                            foreach (var key in p.Overlay.Order)
                            {
                                var after = p.Overlay.Changes[key];
                                if (after == null) p.Overlay.Committed.Remove(key); else p.Overlay.Committed.Put(after);
                            }
                        if (p.Overlay.NewSchema != null) newSchema = p.Overlay.NewSchema;
                        changes.AddRange(p.Changes);
                    }
                    if (newSchema != null) schemaChanged.Add(s.Dataset);
                    s.Dataset.Version = s.BaseVersion + 1;
                    s.Dataset.Stamp = DataStamp.Next();
                    s.Dataset.LastModified = now;
                    var op = s.Operations.Count == 1 ? s.Operations.First() : ChangeOperation.Mixed;
                    changeSets.Add(new DataChangeSet(s.Dataset.Id, s.Dataset.Name, s.BaseVersion, s.Dataset.Version, op, changes,
                        s.EventTime ?? now, now, s.Source, newSchema, tx.Id));
                }
                Changes.Enqueue(changeSets);
                Diagnostics.Committed(changeSets);
            }
            foreach (var d in schemaChanged) Catalog.OnDatasetChanged(d);
        }

        // ── Datasets ───────────────────────────────────────────────

        internal void Register(Dataset dataset)
        {
            lock (_commitLock)
            {
                if (_byName.ContainsKey(dataset.Name)) throw new InvalidOperationException($"A dataset named '{dataset.Name}' already exists.");
                var commit = new StorageCommit(Guid.NewGuid().ToString("N"));
                commit.CatalogUpserts.Add(dataset.ToStored(dataset.Version));
                // A dataset installed with records (workspaces, projects) persists them in the same commit.
                foreach (var kv in dataset.Collections.Where(c => c.Value.Count > 0))
                {
                    var w = new CollectionWrite(dataset.Id, kv.Key, kv.Value.Schema) { Truncate = true };
                    w.Upserts.AddRange(kv.Value.Records);
                    commit.Writes.Add(w);
                }
                try { _storage.Commit(commit); }
                catch (Exception ex) when (!(ex is DataCoreException)) { throw new StorageException($"Could not create '{dataset.Name}': {ex.Message}", ex); }
                foreach (var c in dataset.Collections.Values) c.Loaded = true;
                _byName[dataset.Name] = dataset;
                _byId[dataset.Id] = dataset;
            }
            Catalog.OnDatasetAdded(dataset);
        }

        internal bool Drop(string name)
        {
            Dataset dataset;
            lock (_commitLock)
            {
                if (!_byName.TryGetValue(name, out dataset)) return false;
                var commit = new StorageCommit(Guid.NewGuid().ToString("N"));
                commit.DroppedDatasetIds.Add(dataset.Id);
                try { _storage.Commit(commit); }
                catch (Exception ex) when (!(ex is DataCoreException)) { throw new StorageException($"Could not drop '{name}': {ex.Message}", ex); }
                _byName.Remove(name);
                _byId.Remove(dataset.Id);
                dataset.IsDropped = true;
            }
            Catalog.OnDatasetRemoved(dataset);
            return true;
        }

        internal void UpdateDefinition(Dataset dataset, Action apply)
        {
            lock (_commitLock)
            {
                dataset.ThrowIfDropped();
                string oldName = dataset.Name;
                var oldDescription = dataset.Description;
                var oldMetadata = new Dictionary<string, string>(dataset._metadata);
                apply();
                if (dataset.Name != oldName && _byName.ContainsKey(dataset.Name))
                {
                    var clash = dataset.Name;
                    dataset.Name = oldName;
                    throw new InvalidOperationException($"A dataset named '{clash}' already exists.");
                }
                var commit = new StorageCommit(Guid.NewGuid().ToString("N"));
                commit.CatalogUpserts.Add(dataset.ToStored(dataset.Version));
                try { _storage.Commit(commit); }
                catch (Exception ex) when (!(ex is DataCoreException))
                {
                    dataset.Name = oldName;
                    dataset.Description = oldDescription;
                    dataset._metadata = oldMetadata;
                    throw new StorageException($"Could not update '{oldName}': {ex.Message}", ex);
                }
                if (dataset.Name != oldName)
                {
                    _byName.Remove(oldName);
                    _byName[dataset.Name] = dataset;
                }
            }
            Catalog.OnDatasetChanged(dataset);
        }

        internal bool TryGetDataset(string name, out Dataset dataset)
        {
            lock (_commitLock) return _byName.TryGetValue(name ?? "", out dataset);
        }

        internal bool TryGetDatasetById(string id, out Dataset dataset)
        {
            lock (_commitLock) return _byId.TryGetValue(id ?? "", out dataset);
        }

        internal IReadOnlyList<Dataset> AllDatasets()
        {
            lock (_commitLock) return _byName.Values.OrderBy(d => d.Name, StringComparer.Ordinal).ToList();
        }

        internal void LoadCollection(Dataset dataset, RecordCollection collection)
        {
            lock (_commitLock)
            {
                if (collection.Loaded) return;
                var schema = collection.Schema;
                var records = _storage.LoadRecords(dataset.Id, collection.Name, schema)
                    .Select(r => new DataRecord(schema, RecordFactory.KeyFor(schema, r.Key, r.Values), r.Values));
                collection.Load(records);
            }
        }

        private void Open()
        {
            _storage.Open(Types);
            foreach (var stored in _storage.LoadCatalog())
            {
                var ds = DatasetFactory.Restore(this, stored);
                _byName[ds.Name] = ds;
                _byId[ds.Id] = ds;
                Catalog.OnDatasetAdded(ds);
            }
        }

        internal void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(DataContext), $"DataContext '{Name}' has been disposed.");
        }

        /// <summary>Releases subscriptions, datasets and storage. Safe to call more than once.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            lock (_live) _live.Remove(this);
            _sync?.Dispose();
            _sources?.Dispose();
            _streams?.Dispose();
            _sessions?.EndAll();
            _workspaces?.Dispose();
            _disposed = true;
            _views?.Dispose();
            Changes.Dispose();
            lock (_commitLock)
            {
                foreach (var d in _byName.Values) d.IsDropped = true;
                _byName.Clear();
                _byId.Clear();
            }
            try { _storage.Dispose(); }
            catch (Exception ex) { DataCoreLog.Exception(ex); }
        }

        public override string ToString() => $"DataContext '{Name}' ({_byName.Count} datasets, storage: {_storage.Info.Name})";
    }

    /// <summary>Staging access to a dataset's collections within one write.</summary>
    internal sealed class WriteScope
    {
        private readonly DatasetStage _stage;
        private readonly object _lock;
        private readonly Dictionary<string, CollectionView> _views = new Dictionary<string, CollectionView>(StringComparer.Ordinal);

        public WriteScope(DatasetStage stage, object commitLock) { _stage = stage; _lock = commitLock; }

        public DatasetStage Stage => _stage;

        public CollectionView View(string collection)
        {
            if (!_views.TryGetValue(collection, out var v))
            {
                lock (_lock) v = new CollectionView(_stage.Overlay(collection), _stage.Dataset.Name, _lock);
                _views[collection] = v;
            }
            return v;
        }

        public void Flush()
        {
            foreach (var v in _views.Values) v.Flush();
        }
    }

    /// <summary>The datasets of a context.</summary>
    public sealed class DatasetCollection
    {
        private readonly DataContext _context;

        internal DatasetCollection(DataContext context) { _context = context; }

        /// <summary>Creates a table. Committed immediately (not part of any open transaction).</summary>
        public DataTable CreateTable(string name, Schema schema, string description = null)
        {
            ValidateCreate(name);
            var t = new DataTable(_context, Guid.NewGuid().ToString("N"), name, 0, schema ?? throw new ArgumentNullException(nameof(schema)))
            {
                Description = description
            };
            _context.Register(t);
            return t;
        }

        /// <summary>
        /// Creates a graph. Node records are keyed by the node schema's primary key (default: a
        /// string field <c>id</c>); edges always have their own <c>id</c>, <c>from</c>, <c>to</c> and
        /// <c>type</c> fields plus any fields of <paramref name="edgeProperties"/>.
        /// </summary>
        public DataGraph CreateGraph(string name, Schema nodeSchema = null, Schema edgeProperties = null, string description = null)
        {
            ValidateCreate(name);
            var g = new DataGraph(_context, Guid.NewGuid().ToString("N"), name, 0,
                DataGraph.NormalizeNodeSchema(nodeSchema), DataGraph.BuildEdgeSchema(edgeProperties)) { Description = description };
            _context.Register(g);
            return g;
        }

        private void ValidateCreate(string name)
        {
            _context.ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A dataset needs a name.", nameof(name));
            if (_context.CurrentTransaction != null)
                throw new InvalidOperationException("Datasets cannot be created inside a transaction; create them first.");
            if (_context.TryGetDataset(name, out _)) throw new InvalidOperationException($"A dataset named '{name}' already exists.");
            InternalDatasets.Check(name, "created");
            _context.Security.Demand(AroAro.DataCore.Security.DataAction.Create, "dataset", name, audit: true);
        }

        public Dataset this[string name] => TryGet(name, out var d) ? d : throw new ResourceNotFoundException("dataset", name);

        public bool TryGet(string name, out Dataset dataset)
        {
            _context.ThrowIfDisposed();
            return _context.TryGetDataset(name, out dataset);
        }

        public bool Contains(string name) => TryGet(name, out _);

        public DataTable GetTable(string name) => this[name] as DataTable ?? throw new InvalidOperationException($"'{name}' is not a table.");

        public DataGraph GetGraph(string name) => this[name] as DataGraph ?? throw new InvalidOperationException($"'{name}' is not a graph.");

        public Dataset GetById(string id) => _context.TryGetDatasetById(id, out var d) ? d : throw new ResourceNotFoundException("dataset id", id);

        public IReadOnlyList<Dataset> All => _context.AllDatasets();

        public IEnumerable<string> Names => All.Select(d => d.Name);

        /// <summary>Deletes a dataset and its data. Committed immediately.</summary>
        public bool Drop(string name)
        {
            _context.ThrowIfDisposed();
            InternalDatasets.Check(name, "dropped");
            if (_context.TryGetDataset(name, out _)) _context.Security.Demand(AroAro.DataCore.Security.DataAction.Drop, "dataset", name, audit: true);
            if (_context.CurrentTransaction != null)
                throw new InvalidOperationException("Datasets cannot be dropped inside a transaction.");
            return _context.Drop(name);
        }
    }

    /// <summary>Rebuilds dataset objects from catalog entries.</summary>
    internal static class DatasetFactory
    {
        public static Dataset Restore(DataContext context, StoredDataset stored)
        {
            var def = stored.Definition;
            var cols = def.Required("collections");
            Dataset ds;
            switch (stored.Kind)
            {
                case "table":
                    ds = new DataTable(context, stored.Id, stored.Name, stored.Version, Schema.FromJson(cols.Required(DataTable.RowsCollection), context.Types));
                    break;
                case "graph":
                    ds = new DataGraph(context, stored.Id, stored.Name, stored.Version,
                        Schema.FromJson(cols.Required(DataGraph.NodesCollection), context.Types),
                        Schema.FromJson(cols.Required(DataGraph.EdgesCollection), context.Types));
                    break;
                default:
                    throw new CapabilityNotSupportedException("dataset-kind:" + stored.Kind, "this version of DataCore cannot open it.");
            }
            if (def.Has("sequences"))
                foreach (var kv in def["sequences"].Members)
                    if (ds.Collections.TryGetValue(kv.Key, out var c)) c.SetSequence(kv.Value.AsInt64());
            ds.Description = def.GetString("description");
            if (def.Has("metadata"))
                foreach (var kv in def["metadata"].Members) ds._metadata[kv.Key] = kv.Value.AsString();
            return ds;
        }
    }
}
