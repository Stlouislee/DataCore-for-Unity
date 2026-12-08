using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Events;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore.Model
{
    /// <summary>Kinds of resource a catalog lists (SPEC §4 DataCatalog).</summary>
    public static class ResourceKinds
    {
        public const string Dataset = "dataset";
        public const string View = "view";
        public const string Query = "query";
        public const string Parameter = "parameter";
        public const string Selection = "selection";
        public const string Connector = "connector";
        public const string Operator = "operator";
        public const string Workspace = "workspace";
        public const string Artifact = "artifact";
    }

    /// <summary>One resource in a <see cref="DataCatalog"/>.</summary>
    public sealed class CatalogEntry
    {
        public CatalogEntry(string kind, string id, string name, object resource, string description = null,
            IEnumerable<string> tags = null, IReadOnlyDictionary<string, string> metadata = null, Schema schema = null)
        {
            Kind = kind ?? throw new ArgumentNullException(nameof(kind));
            Id = id ?? throw new ArgumentNullException(nameof(id));
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Resource = resource;
            Description = description;
            Tags = (tags ?? Enumerable.Empty<string>()).ToArray();
            Metadata = metadata ?? new Dictionary<string, string>();
            Schema = schema;
        }

        public string Kind { get; }
        public string Id { get; }
        public string Name { get; }
        public string Description { get; }
        public IReadOnlyList<string> Tags { get; }
        public IReadOnlyDictionary<string, string> Metadata { get; }

        /// <summary>Structure of the resource's data, if it has one.</summary>
        public Schema Schema { get; }

        /// <summary>The resource object itself (a <see cref="Dataset"/>, a view, a connector, …).</summary>
        public object Resource { get; }

        public override string ToString() => $"{Kind} '{Name}'";
    }

    /// <summary>Criteria for <see cref="DataCatalog.Search"/>. All given criteria must match.</summary>
    public sealed class CatalogQuery
    {
        /// <summary>Case-insensitive text matched against name, description, tags, field names, field descriptions and semantic types.</summary>
        public string Text { get; set; }
        public string Kind { get; set; }
        public string Tag { get; set; }

        /// <summary>Only resources with a field of this semantic type (e.g. <c>temperature</c>).</summary>
        public string SemanticType { get; set; }

        /// <summary>Only resources with a field carrying this role (e.g. <c>event_time</c>).</summary>
        public string FieldRole { get; set; }

        /// <summary>Only resources whose metadata has this key (and value, if <see cref="MetadataValue"/> is set).</summary>
        public string MetadataKey { get; set; }
        public string MetadataValue { get; set; }
    }

    /// <summary>
    /// The unified directory of a context's resources — datasets, views, queries, connectors,
    /// operators — with their schemas and metadata, for discovery and search by code, tools and
    /// agents (SPEC §4, §15.1 Discovery).
    /// </summary>
    public sealed class DataCatalog
    {
        private readonly DataContext _context;
        private readonly object _sync = new object();
        private readonly Dictionary<string, CatalogEntry> _entries = new Dictionary<string, CatalogEntry>(StringComparer.Ordinal);

        internal DataCatalog(DataContext context) { _context = context; }

        /// <summary>Raised after an entry is added, changed or removed.</summary>
        public event Action<CatalogEntry, CatalogChange> Changed;

        /// <summary>Registers a non-dataset resource (views, connectors, operators register themselves).</summary>
        public void Register(CatalogEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (entry.Kind == ResourceKinds.Dataset) throw new ArgumentException("Datasets are registered by DataContext.Datasets.", nameof(entry));
            lock (_sync)
            {
                if (_entries.Values.Any(e => e.Kind == entry.Kind && e.Name == entry.Name && e.Id != entry.Id))
                    throw new InvalidOperationException($"A {entry.Kind} named '{entry.Name}' is already registered.");
                _entries[Key(entry.Kind, entry.Id)] = entry;
            }
            Raise(entry, CatalogChange.Added);
        }

        public bool Unregister(string kind, string id)
        {
            CatalogEntry removed;
            lock (_sync)
            {
                if (!_entries.TryGetValue(Key(kind, id), out removed)) return false;
                _entries.Remove(Key(kind, id));
            }
            Raise(removed, CatalogChange.Removed);
            return true;
        }

        public IReadOnlyList<CatalogEntry> List(string kind = null)
        {
            lock (_sync)
                return _entries.Values.Where(e => kind == null || e.Kind == kind)
                    .OrderBy(e => e.Kind, StringComparer.Ordinal).ThenBy(e => e.Name, StringComparer.Ordinal).ToList();
        }

        public CatalogEntry Find(string kind, string name)
        {
            lock (_sync) return _entries.Values.FirstOrDefault(e => e.Kind == kind && e.Name == name);
        }

        public IReadOnlyList<CatalogEntry> Search(CatalogQuery query)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            return List(query.Kind).Where(e => Matches(e, query)).ToList();
        }

        /// <summary>Plain-text search across names, descriptions, tags and field metadata.</summary>
        public IReadOnlyList<CatalogEntry> Search(string text) => Search(new CatalogQuery { Text = text });

        private static bool Matches(CatalogEntry e, CatalogQuery q)
        {
            if (q.Tag != null && !e.Tags.Contains(q.Tag, StringComparer.OrdinalIgnoreCase)) return false;
            if (q.MetadataKey != null)
            {
                if (!e.Metadata.TryGetValue(q.MetadataKey, out var v)) return false;
                if (q.MetadataValue != null && !string.Equals(v, q.MetadataValue, StringComparison.OrdinalIgnoreCase)) return false;
            }
            var fields = e.Schema?.Fields ?? (IReadOnlyList<Field>)Array.Empty<Field>();
            if (q.SemanticType != null && !fields.Any(f => string.Equals(f.SemanticType, q.SemanticType, StringComparison.OrdinalIgnoreCase))) return false;
            if (q.FieldRole != null && !fields.Any(f => f.HasRole(q.FieldRole))) return false;
            if (!string.IsNullOrWhiteSpace(q.Text))
            {
                var haystack = new[] { e.Name, e.Description }
                    .Concat(e.Tags)
                    .Concat(e.Metadata.Values)
                    .Concat(fields.SelectMany(f => new[] { f.Name, f.Description, f.SemanticType, f.Unit }));
                foreach (var term in q.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    if (!haystack.Any(h => h != null && h.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)) return false;
            }
            return true;
        }

        // ── Dataset bookkeeping (called by DataContext) ────────────

        internal void OnDatasetAdded(Dataset d) => Upsert(d, CatalogChange.Added);
        internal void OnDatasetChanged(Dataset d) => Upsert(d, CatalogChange.Changed);

        internal void OnDatasetRemoved(Dataset d)
        {
            CatalogEntry removed;
            lock (_sync)
            {
                if (!_entries.TryGetValue(Key(ResourceKinds.Dataset, d.Id), out removed)) return;
                _entries.Remove(Key(ResourceKinds.Dataset, d.Id));
            }
            Raise(removed, CatalogChange.Removed);
        }

        private void Upsert(Dataset d, CatalogChange change)
        {
            if (DatasetNames.IsInternal(d.Name)) return;   // DataCore's own bookkeeping is not part of the catalog
            var schema = d is DataTable t ? t.Collections[DataTable.RowsCollection].Schema
                       : d is DataGraph g ? g.Collections[DataGraph.NodesCollection].Schema : null;
            var metadata = new Dictionary<string, string>(d.Metadata) { ["dataset_kind"] = Dataset.KindName(d.Kind) };
            var entry = new CatalogEntry(ResourceKinds.Dataset, d.Id, d.Name, d, d.Description, null, metadata, schema);
            lock (_sync) _entries[Key(ResourceKinds.Dataset, d.Id)] = entry;
            Raise(entry, change);
        }

        private void Raise(CatalogEntry entry, CatalogChange change)
        {
            var handler = Changed;
            if (handler == null) return;
            foreach (Action<CatalogEntry, CatalogChange> h in handler.GetInvocationList())
            {
                try { h(entry, change); }
                catch (Exception ex) { DataCoreLog.Exception(ex); }
            }
        }

        private static string Key(string kind, string id) => kind + "\u0001" + id;
    }

    public enum CatalogChange
    {
        Added,
        Changed,
        Removed
    }

    /// <summary>
    /// Change notifications of one context (SPEC §8 Data Change; §23 context-scoped events).
    /// Subscriptions are disposable and end automatically when the context is disposed.
    /// </summary>
    public sealed class ChangeFeed : IDisposable
    {
        private readonly DataContext _context;
        private readonly object _sync = new object();
        private List<Subscription> _subscriptions = new List<Subscription>();
        private bool _disposed;

        internal ChangeFeed(DataContext context) { _context = context; }

        /// <summary>
        /// Receives every committed change set (optionally of one dataset). Change sets of one
        /// commit arrive in dataset order; commits arrive in commit order.
        /// </summary>
        /// <param name="dataset">Dataset name or id to filter on; <c>null</c> for all.</param>
        /// <param name="onMainThread">Deliver through <see cref="DataCoreMainThread"/>.</param>
        /// <returns>Dispose to unsubscribe.</returns>
        public IDisposable Subscribe(Action<DataChangeSet> handler, string dataset = null, bool onMainThread = false)
            => Add(handler, dataset, onMainThread, raw: false);

        /// <summary>For DataCore's own components (views, sync, sources): unmasked values, whoever created them.</summary>
        internal IDisposable SubscribeRaw(Action<DataChangeSet> handler, string dataset = null) => Add(handler, dataset, false, raw: true);

        private IDisposable Add(Action<DataChangeSet> handler, string dataset, bool onMainThread, bool raw)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            var s = new Subscription(this, handler, dataset, onMainThread, raw);
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(ChangeFeed));
                _subscriptions = new List<Subscription>(_subscriptions) { s };
            }
            return s;
        }

        /// <summary>Number of live subscriptions (diagnostics, leak checks).</summary>
        public int SubscriberCount
        {
            get { lock (_sync) return _subscriptions.Count; }
        }

        private readonly Queue<DataChangeSet> _queue = new Queue<DataChangeSet>();
        private int _draining;

        /// <summary>Queues change sets; called under the commit lock, so the queue is in commit order.</summary>
        internal void Enqueue(IEnumerable<DataChangeSet> changeSets)
        {
            lock (_queue) foreach (var cs in changeSets) _queue.Enqueue(cs);
        }

        /// <summary>
        /// Delivers queued change sets in commit order, one deliverer at a time. A thread that finds
        /// delivery already running returns at once — the running deliverer delivers its change
        /// sets too — so a writer never waits for other subscribers' callbacks (no deadlock when a
        /// subscriber waits on another thread that writes). The flag is re-checked after release, so
        /// a change set queued at that moment is not left behind.
        /// </summary>
        internal void Drain()
        {
            while (true)
            {
                if (Interlocked.CompareExchange(ref _draining, 1, 0) != 0) return;
                try
                {
                    while (true)
                    {
                        DataChangeSet cs;
                        lock (_queue)
                        {
                            if (_queue.Count == 0) break;
                            cs = _queue.Dequeue();
                        }
                        List<Subscription> subs;
                        lock (_sync) subs = _subscriptions;
                        foreach (var s in subs) s.Deliver(cs);
                    }
                }
                finally
                {
                    Volatile.Write(ref _draining, 0);
                }
                lock (_queue) if (_queue.Count == 0) return;
            }
        }

        private void Remove(Subscription s)
        {
            lock (_sync) _subscriptions = _subscriptions.Where(x => x != s).ToList();
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                foreach (var s in _subscriptions) s.Closed = true;
                _subscriptions = new List<Subscription>();
            }
        }

        private sealed class Subscription : IDisposable
        {
            private readonly ChangeFeed _feed;
            private readonly Action<DataChangeSet> _handler;
            private readonly string _dataset;
            private readonly bool _onMainThread;

            private readonly AroAro.DataCore.Security.DataPrincipal _principal;

            private readonly bool _raw;

            public Subscription(ChangeFeed feed, Action<DataChangeSet> handler, string dataset, bool onMainThread, bool raw)
            {
                _raw = raw;
                _principal = raw ? null : feed._context.Security.Current;   // a subscriber sees changes with the rights it had when it subscribed
                _feed = feed;
                _handler = handler;
                _dataset = dataset;
                _onMainThread = onMainThread;
            }

            public volatile bool Closed;

            /// <summary>Sensitive values the subscriber may not read are delivered as null (SPEC §19).</summary>
            private DataChangeSet Masked(DataChangeSet cs)
            {
                var sec = _feed._context.Security;
                if (_raw || !sec.HasPolicies || cs.Changes.Count == 0 || !_feed._context.Datasets.TryGet(cs.DatasetName, out var ds)) return cs;
                HashSet<string> hidden;
                using (sec.As(_principal))
                    hidden = sec.MaskedFields(ds.Name, ds is DataTable t ? t.Schema : ((DataGraph)ds).NodeSchema);
                if (hidden.Count == 0) return cs;
                var changes = cs.Changes.Select(c => new RecordChange(c.Collection, c.Key,
                    c.Before == null ? null : AroAro.DataCore.Security.Masking.Mask(c.Before, hidden),
                    c.After == null ? null : AroAro.DataCore.Security.Masking.Mask(c.After, hidden))).ToList();
                return new DataChangeSet(cs.DatasetId, cs.DatasetName, cs.BaseVersion, cs.NewVersion, cs.Operation, changes, cs.EventTime, cs.ReceivedAt, cs.Source, cs.Schema, cs.TransactionId);
            }

            public void Deliver(DataChangeSet cs)
            {
                if (Closed) return;
                if (_dataset != null && _dataset != cs.DatasetName && _dataset != cs.DatasetId) return;
                if (_onMainThread) DataCoreMainThread.Post(() => Invoke(cs));
                else Invoke(cs);
            }

            private void Invoke(DataChangeSet cs)
            {
                if (Closed) return;
                try { _handler(Masked(cs)); }
                catch (Exception ex) { DataCoreLog.Exception(ex); }
            }

            public void Dispose()
            {
                Closed = true;
                _feed.Remove(this);
            }
        }
    }
}
