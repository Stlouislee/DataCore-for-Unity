using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>Data model of a dataset (SPEC §5.1).</summary>
    public enum DatasetKind
    {
        Table,
        Graph,
        TimeSeries,
        Spatial,
        Document,
        Tensor,
        Asset
    }

    /// <summary>
    /// A data object with its own identity, structure and lifecycle (SPEC §4). Every dataset
    /// belongs to one <see cref="DataContext"/> and has a version that increases with each commit.
    /// </summary>
    public abstract class Dataset
    {
        private readonly Dictionary<string, RecordCollection> _collections = new Dictionary<string, RecordCollection>(StringComparer.Ordinal);

        internal Dataset(DataContext context, string id, string name, long version)
        {
            Context = context;
            Id = id;
            Name = name;
            Version = version;
        }

        public DataContext Context { get; }

        /// <summary>Stable identity; survives renames and reloads.</summary>
        public string Id { get; }

        public string Name { get; internal set; }

        public abstract DatasetKind Kind { get; }

        /// <summary>Committed version. Starts at 0 when created and increases by one per commit that changes it.</summary>
        public long Version { get; internal set; }

        /// <summary>Global stamp of the last committed change (see <see cref="DataStamp"/>).</summary>
        public long Stamp { get; internal set; } = DataStamp.Next();

        /// <summary>When the last change was committed (or the dataset was opened/created) in this process.</summary>
        public DateTimeOffset LastModified { get; internal set; } = DateTimeOffset.UtcNow;

        public string Description { get; internal set; }

        /// <summary>Free-form metadata, persisted with the dataset.</summary>
        public IReadOnlyDictionary<string, string> Metadata => _metadata;
        internal Dictionary<string, string> _metadata = new Dictionary<string, string>(StringComparer.Ordinal);

        internal IReadOnlyDictionary<string, RecordCollection> Collections => _collections;

        internal RecordCollection AddCollection(string name, Schema schema)
        {
            var c = new RecordCollection(name, schema);
            _collections[name] = c;
            return c;
        }

        /// <summary>Swaps in a fully prepared collection (schema change or replace), after storage committed.</summary>
        internal void ReplaceCollection(string name, RecordCollection replacement) => _collections[name] = replacement;

        /// <summary>Loads persisted records the first time a collection is used (lazy loading, SPEC §18).</summary>
        internal RecordCollection Collection(string name)
        {
            var c = _collections[name];
            if (!c.Loaded) Context.LoadCollection(this, c);
            return c;
        }

        internal bool IsDropped { get; set; }

        internal void ThrowIfDropped()
        {
            if (IsDropped) throw new ResourceNotFoundException("dataset", Name);
            Context.ThrowIfDisposed();
        }

        /// <summary>Kind-specific definition stored in the catalog.</summary>
        internal virtual JsonNode Definition()
        {
            var o = JsonNode.Object();
            o.SetIf("description", Description);
            if (_metadata.Count > 0)
            {
                var m = JsonNode.Object();
                foreach (var kv in _metadata) m.Set(kv.Key, kv.Value);
                o.Set("metadata", m);
            }
            var cols = JsonNode.Object();
            foreach (var c in _collections) cols.Set(c.Key, c.Value.Schema.ToJson(Context.Types));
            o.Set("collections", cols);
            var seq = JsonNode.Object();
            foreach (var c in _collections) if (c.Value.Sequence > 0) seq.Set(c.Key, c.Value.Sequence);
            o.Set("sequences", seq);
            return o;
        }

        internal static string KindName(DatasetKind kind) => kind.ToString().ToLowerInvariant();

        internal StoredDataset ToStored(long version, IReadOnlyDictionary<string, Schema> schemaOverrides = null)
        {
            var def = Definition();
            if (schemaOverrides != null)
            {
                var cols = def["collections"];
                foreach (var kv in schemaOverrides) cols.Set(kv.Key, kv.Value.ToJson(Context.Types));
            }
            return new StoredDataset(Id, Name, KindName(Kind), version, def);
        }

        public override string ToString() => $"{Kind} '{Name}' v{Version}";
    }
}
