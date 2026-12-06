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
            Changes = new ChangeFeed(this);
            Catalog = new DataCatalog(this);
            Extensions = new ExtensionRegistry();
            Datasets = new DatasetCollection(this);
            _storage = options.Storage ?? new InMemoryStorageProvider();
            Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Storage, _storage.Info.Name, _storage.Info.Version,
                capabilities: _storage.Info.Capabilities.ToString().Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries),
                platforms: _storage.Info.Platforms, description: _storage.Info.Description), _storage);
            foreach (var p in options.TypeProviders)
                Extensions.Register(new ExtensionDescriptor(ExtensionPoints.DataType, p.Name, p.Version), p);
        }

        /// <summary>Creates and opens a context, loading the catalog from its storage.</summary>
        public static DataContext Create(DataContextOptions options = null)
        {
            var ctx = new DataContext(options ?? new DataContextOptions());
            try
            {
                ctx.Open();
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

        /// <summary>Stages a write in the current transaction (or a new single-operation one) and commits if implicit.</summary>
        internal void Write(Dataset dataset, ChangeOperation operation, WriteOptions options, Action<WriteScope> stage)
        {
            dataset.ThrowIfDropped();
            var tx = CurrentTransaction;
            bool implicitTx = tx == null;
            if (implicitTx) tx = new DataTransaction(this, implicitScope: true);
            try
            {
                var s = tx.Stage(dataset);
                var scope = new WriteScope(s);
                stage(scope);
                scope.Flush();
                s.Operations.Add(operation);
                options ??= WriteOptions.Default;
                if (options.EventTime.HasValue) s.EventTime = options.EventTime;
                if (options.Source != null) s.Source = options.Source;
                if (implicitTx) tx.Commit();
            }
            catch
            {
                if (implicitTx && tx.State == TransactionState.Active) tx.Rollback();
                throw;
            }
        }

        /// <summary>A read view of a collection: the transaction's view if one has touched the dataset, else committed data.</summary>
        internal CollectionView ReadView(Dataset dataset, string collection)
        {
            dataset.ThrowIfDropped();
            var tx = CurrentTransaction;
            if (tx != null && tx.TryGetStage(dataset, out var stage))
                return new CollectionView(stage.Overlay(collection), dataset.Name);
            lock (_commitLock)
            {
                var committed = dataset.Collection(collection);
                return new CollectionView(new CollectionOverlay(committed), dataset.Name);
            }
        }

        /// <summary>Runs a short read against committed state under the commit lock.</summary>
        internal T ReadCommitted<T>(Func<T> read)
        {
            lock (_commitLock) return read();
        }

        /// <summary>Record count as the caller sees it (transaction view if the dataset is staged).</summary>
        internal int ReadCommittedOrView(Dataset dataset, string collection)
        {
            var tx = CurrentTransaction;
            if (tx != null && tx.TryGetStage(dataset, out _)) return ReadView(dataset, collection).All().Count();
            lock (_commitLock) return dataset.Collection(collection).Count;
        }

        internal long ReadVersion(Dataset dataset)
        {
            lock (_commitLock) return dataset.Version;
        }

        internal void Commit(DataTransaction tx)
        {
            ThrowIfDisposed();
            var changeSets = new List<DataChangeSet>();
            lock (_commitLock)
            {
                var stages = tx.Stages.Where(s => s.HasChanges).ToList();
                foreach (var s in stages)
                {
                    if (s.Dataset.IsDropped) throw new ResourceNotFoundException("dataset", s.Dataset.Name);
                    if (s.Dataset.Version != s.BaseVersion) throw new DataConflictException(s.Dataset.Name, s.BaseVersion, s.Dataset.Version);
                }
                if (stages.Count == 0) return;

                var commit = new StorageCommit(tx.Id);
                foreach (var s in stages)
                {
                    var schemaChanges = s.Overlays.Where(o => o.Value.NewSchema != null).ToDictionary(o => o.Key, o => o.Value.NewSchema);
                    commit.CatalogUpserts.Add(s.Dataset.ToStored(s.BaseVersion + 1, schemaChanges));
                    foreach (var kv in s.Overlays.Where(o => !o.Value.IsEmpty))
                    {
                        var o = kv.Value;
                        var w = new CollectionWrite(s.Dataset.Id, kv.Key, o.Schema) { Truncate = o.Truncated || o.NewSchema != null };
                        if (w.Truncate)
                        {
                            // Rewrite the full visible content: the layout (or everything) changed.
                            foreach (var r in new CollectionView(o, s.Dataset.Name).All()) w.Upserts.Add(r);
                        }
                        else
                        {
                            foreach (var c in o.Changes)
                                if (c.Value == null) w.Deletes.Add(c.Key); else w.Upserts.Add(c.Value);
                        }
                        commit.Writes.Add(w);
                    }
                }

                try
                {
                    _storage.Commit(commit);
                }
                catch (Exception ex) when (!(ex is DataCoreException))
                {
                    throw new StorageException($"Storage '{_storage.Info.Name}' failed to commit; nothing was changed. {ex.Message}", ex);
                }

                var now = DateTimeOffset.UtcNow;
                foreach (var s in stages)
                {
                    var changes = new List<RecordChange>();
                    Schema newSchema = null;
                    foreach (var kv in s.Overlays)
                    {
                        var o = kv.Value;
                        if (o.IsEmpty) continue;
                        var target = o.Committed;
                        if (o.NewSchema != null) { target.SetSchema(o.NewSchema); newSchema = o.NewSchema; }
                        if (o.Truncated) target.Clear();
                        foreach (var key in o.Order)
                        {
                            var after = o.Changes[key];
                            o.Before.TryGetValue(key, out var before);
                            if (after == null) target.Remove(key); else target.Put(after);
                            if (before != null || after != null)
                                changes.Add(new RecordChange(s.Dataset.Kind == DatasetKind.Table ? null : kv.Key, key, before, after));
                        }
                        if (o.NewSchema != null && o.Order.Count == 0)
                        {
                            // Schema change rewrote records in place (migration); reload them from the view.
                        }
                    }
                    s.Dataset.Version = s.BaseVersion + 1;
                    var op = s.Operations.Count == 1 ? s.Operations.First() : ChangeOperation.Mixed;
                    changeSets.Add(new DataChangeSet(s.Dataset.Id, s.Dataset.Name, s.BaseVersion, s.Dataset.Version, op, changes,
                        s.EventTime ?? now, now, s.Source, newSchema, tx.Id));
                }
            }
            Changes.Publish(changeSets);
        }

        // ── Datasets ───────────────────────────────────────────────

        internal void Register(Dataset dataset)
        {
            lock (_commitLock)
            {
                if (_byName.ContainsKey(dataset.Name)) throw new InvalidOperationException($"A dataset named '{dataset.Name}' already exists.");
                var commit = new StorageCommit(Guid.NewGuid().ToString("N"));
                commit.CatalogUpserts.Add(dataset.ToStored(dataset.Version));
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
            _disposed = true;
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
        private readonly Dictionary<string, CollectionView> _views = new Dictionary<string, CollectionView>(StringComparer.Ordinal);

        public WriteScope(DatasetStage stage) { _stage = stage; }

        public DatasetStage Stage => _stage;

        public CollectionView View(string collection)
        {
            if (!_views.TryGetValue(collection, out var v))
            {
                v = new CollectionView(_stage.Overlay(collection), _stage.Dataset.Name);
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
            ds.Description = def.GetString("description");
            if (def.Has("metadata"))
                foreach (var kv in def["metadata"].Members) ds._metadata[kv.Key] = kv.Value.AsString();
            return ds;
        }
    }
}
