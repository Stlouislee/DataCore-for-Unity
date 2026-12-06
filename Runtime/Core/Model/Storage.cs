using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>What a storage provider can do.</summary>
    [Flags]
    public enum StorageCapabilities
    {
        None = 0,
        /// <summary>Data survives the process.</summary>
        Persistent = 1,
        /// <summary>A commit touching several datasets is atomic.</summary>
        AtomicMultiDataset = 2,
        /// <summary>Works without threads (WebGL).</summary>
        SingleThreaded = 4,
        /// <summary>Several processes may open the same store.</summary>
        SharedAccess = 8
    }

    /// <summary>Self-description of a storage provider (SPEC §20: name, version, capabilities, platforms).</summary>
    public sealed class StorageProviderInfo
    {
        public StorageProviderInfo(string name, string version, StorageCapabilities capabilities, IReadOnlyList<string> platforms = null, string description = null)
        {
            Name = name;
            Version = version;
            Capabilities = capabilities;
            Platforms = platforms ?? new[] { "any" };
            Description = description;
        }

        public string Name { get; }
        public string Version { get; }
        public StorageCapabilities Capabilities { get; }
        public IReadOnlyList<string> Platforms { get; }
        public string Description { get; }

        public bool Has(StorageCapabilities capability) => (Capabilities & capability) == capability;
    }

    /// <summary>A dataset as the catalog stores it.</summary>
    public sealed class StoredDataset
    {
        public StoredDataset(string id, string name, string kind, long version, JsonNode definition)
        {
            Id = id;
            Name = name;
            Kind = kind;
            Version = version;
            Definition = definition;
        }

        public string Id { get; }
        public string Name { get; }

        /// <summary>Dataset kind name, e.g. <c>table</c> or <c>graph</c>.</summary>
        public string Kind { get; }

        public long Version { get; }

        /// <summary>Kind-specific definition: schemas, description, metadata.</summary>
        public JsonNode Definition { get; }
    }

    /// <summary>A record as storage returns it: its identity text and its values in schema order.</summary>
    public sealed class StoredRecord
    {
        public StoredRecord(string key, object[] values)
        {
            Key = key;
            Values = values;
        }

        public string Key { get; }
        public object[] Values { get; }
    }

    /// <summary>Changes to one collection of one dataset within a <see cref="StorageCommit"/>.</summary>
    public sealed class CollectionWrite
    {
        public CollectionWrite(string datasetId, string collection, Schema schema)
        {
            DatasetId = datasetId;
            Collection = collection;
            Schema = schema;
        }

        public string DatasetId { get; }

        /// <summary><c>"rows"</c> for tables; <c>"nodes"</c>/<c>"edges"</c> for graphs.</summary>
        public string Collection { get; }

        public Schema Schema { get; }

        /// <summary>Remove every existing record before applying the upserts.</summary>
        public bool Truncate { get; set; }

        public List<DataRecord> Upserts { get; } = new List<DataRecord>();
        public List<RowKey> Deletes { get; } = new List<RowKey>();
    }

    /// <summary>Everything one transaction persists. A provider applies it atomically or not at all.</summary>
    public sealed class StorageCommit
    {
        public StorageCommit(string transactionId) { TransactionId = transactionId; }

        public string TransactionId { get; }
        public List<StoredDataset> CatalogUpserts { get; } = new List<StoredDataset>();
        public List<string> DroppedDatasetIds { get; } = new List<string>();
        public List<CollectionWrite> Writes { get; } = new List<CollectionWrite>();

        public bool IsEmpty => CatalogUpserts.Count == 0 && DroppedDatasetIds.Count == 0 && Writes.Count == 0;
    }

    /// <summary>
    /// Persistence back end for a <see cref="DataContext"/> (SPEC §12, extension point
    /// <c>IStorageProvider</c>). The context owns the in-memory state and decides what a commit
    /// contains; the provider only stores and reloads it.
    /// </summary>
    /// <remarks>
    /// Contract: <see cref="Commit"/> is all-or-nothing — if it throws, nothing it was given may be
    /// visible on the next <see cref="LoadCatalog"/>/<see cref="LoadRecords"/>. Values handed to the
    /// provider are normalized (<see cref="DataValues"/>); values it returns must be too, so that
    /// a round trip through storage is lossless.
    /// </remarks>
    public interface IStorageProvider : IDisposable
    {
        StorageProviderInfo Info { get; }

        /// <summary>Called once by the owning context before any other member.</summary>
        void Open(TypeResolver types);

        IReadOnlyList<StoredDataset> LoadCatalog();

        IEnumerable<StoredRecord> LoadRecords(string datasetId, string collection, Schema schema);

        void Commit(StorageCommit commit);
    }

    /// <summary>
    /// The shared memory behind <see cref="InMemoryStorageProvider"/>. Several providers (and so
    /// several contexts, one after another) can use one store, which lets tests "reopen" data.
    /// Content is kept serialized, so it goes through the same lossless round trip as disk.
    /// </summary>
    public sealed class InMemoryStore
    {
        internal readonly object Sync = new object();
        internal Dictionary<string, StoredDataset> Catalog = new Dictionary<string, StoredDataset>(StringComparer.Ordinal);
        internal Dictionary<string, Dictionary<string, string>> Collections = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        /// <summary>Test hook: make the next commit fail after validation, to exercise recovery.</summary>
        public bool FailNextCommit { get; set; }
    }

    /// <summary>
    /// Keeps data in process memory (SPEC §12.1 InMemory): for temporary computation, tests and
    /// short-lived data. The reference implementation of <see cref="IStorageProvider"/>.
    /// </summary>
    public sealed class InMemoryStorageProvider : IStorageProvider
    {
        private readonly InMemoryStore _store;
        private TypeResolver _types;

        public InMemoryStorageProvider(InMemoryStore store = null) { _store = store ?? new InMemoryStore(); }

        public StorageProviderInfo Info { get; } = new StorageProviderInfo("in-memory", "1.0.0",
            StorageCapabilities.AtomicMultiDataset | StorageCapabilities.SingleThreaded, description: "Process memory; nothing survives the process.");

        public void Open(TypeResolver types) { _types = types; }

        public IReadOnlyList<StoredDataset> LoadCatalog()
        {
            lock (_store.Sync) return _store.Catalog.Values.ToList();
        }

        public IEnumerable<StoredRecord> LoadRecords(string datasetId, string collection, Schema schema)
        {
            List<KeyValuePair<string, string>> rows;
            lock (_store.Sync)
            {
                if (!_store.Collections.TryGetValue(datasetId + "/" + collection, out var c)) return Array.Empty<StoredRecord>();
                rows = c.ToList();
            }
            return rows.Select(r =>
            {
                var node = JsonNode.Parse(r.Value);
                var values = new object[schema.Fields.Count];
                for (int i = 0; i < values.Length; i++)
                    values[i] = DataValues.FromJson(node[schema.Fields[i].Name], schema.Fields[i].Type, _types);
                return new StoredRecord(r.Key, values);
            }).ToList();
        }

        public void Commit(StorageCommit commit)
        {
            // Serialize everything first: a value that cannot be stored aborts before anything changes.
            var encoded = commit.Writes.Select(w => (w, w.Upserts.Select(r => (r.Key.ToStorageString(), Encode(r))).ToList())).ToList();
            lock (_store.Sync)
            {
                if (_store.FailNextCommit)
                {
                    _store.FailNextCommit = false;
                    throw new StorageException("Simulated storage failure.");
                }
                // Build the new state on copies, then swap: all or nothing.
                var catalog = new Dictionary<string, StoredDataset>(_store.Catalog, StringComparer.Ordinal);
                var collections = new Dictionary<string, Dictionary<string, string>>(_store.Collections, StringComparer.Ordinal);
                foreach (var id in commit.DroppedDatasetIds)
                {
                    catalog.Remove(id);
                    foreach (var k in collections.Keys.Where(k => k.StartsWith(id + "/", StringComparison.Ordinal)).ToList()) collections.Remove(k);
                }
                foreach (var d in commit.CatalogUpserts) catalog[d.Id] = d;
                foreach (var (write, rows) in encoded)
                {
                    string key = write.DatasetId + "/" + write.Collection;
                    var c = write.Truncate || !collections.TryGetValue(key, out var existing)
                        ? new Dictionary<string, string>(StringComparer.Ordinal)
                        : new Dictionary<string, string>(existing, StringComparer.Ordinal);
                    foreach (var k in write.Deletes) c.Remove(k.ToStorageString());
                    foreach (var (k, v) in rows) c[k] = v;
                    collections[key] = c;
                }
                _store.Catalog = catalog;
                _store.Collections = collections;
            }
        }

        private string Encode(DataRecord record)
        {
            var o = JsonNode.Object();
            foreach (var f in record.Schema.Fields) o.Set(f.Name, DataValues.ToJson(record[f.Name], f.Type, _types));
            return o.ToString();
        }

        public void Dispose() { }
    }
}
