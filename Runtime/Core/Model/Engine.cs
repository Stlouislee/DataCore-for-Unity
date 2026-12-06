using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// The committed records of one collection (a table's rows, a graph's nodes or edges):
    /// ordered by key, with unique and secondary indexes. Mutated only by
    /// <see cref="DataContext"/> while it holds the commit lock.
    /// </summary>
    /// <remarks>
    /// Snapshots share the record dictionary; the first write after a snapshot copies it
    /// (copy-on-write), so a snapshot never changes underneath its reader.
    /// </remarks>
    internal sealed class RecordCollection
    {
        private SortedDictionary<RowKey, DataRecord> _rows = new SortedDictionary<RowKey, DataRecord>();
        private bool _shared;
        private bool _indexesShared;
        private long _nextGenerated;
        private Dictionary<string, Dictionary<object, RowKey>> _unique = new Dictionary<string, Dictionary<object, RowKey>>(StringComparer.Ordinal);
        private Dictionary<string, Dictionary<object, HashSet<RowKey>>> _indexes = new Dictionary<string, Dictionary<object, HashSet<RowKey>>>(StringComparer.Ordinal);

        public RecordCollection(string name, Schema schema)
        {
            Name = name;
            Schema = schema;
            RebuildIndexes();
        }

        private RecordCollection(string name, Schema schema, bool noIndexes) { Name = name; Schema = schema; }

        /// <summary>
        /// A copy that shares this collection's records and indexes until either side writes
        /// (copy-on-write; SPEC §11.2 不强制复制底层数据). Caller holds the owner's commit lock.
        /// </summary>
        public RecordCollection Fork()
        {
            var f = new RecordCollection(Name, Schema, noIndexes: true)
            {
                _rows = _rows, _unique = _unique, _indexes = _indexes,
                _shared = true, _indexesShared = true, _nextGenerated = Sequence, Loaded = true
            };
            _shared = true;
            _indexesShared = true;
            return f;
        }

        /// <summary>The records, ordered by key, without marking them shared (read under the owner's lock or on an immutable fork).</summary>
        public IEnumerable<DataRecord> Records => _rows.Values;

        public string Name { get; }
        public Schema Schema { get; private set; }
        public bool Loaded { get; set; }

        public int Count => _rows.Count;

        public bool TryGet(RowKey key, out DataRecord record) => _rows.TryGetValue(key, out record);

        /// <summary>A stable view of the current records (copy-on-write).</summary>
        public IReadOnlyCollection<DataRecord> Snapshot()
        {
            _shared = true;
            return _rows.Values;
        }

        public RowKey NextGeneratedKey() => new RowKey(Interlocked.Increment(ref _nextGenerated));

        /// <summary>Highest generated key handed out (persisted, so keys are never reused, even after deletes and reopen).</summary>
        public long Sequence => Interlocked.Read(ref _nextGenerated);

        public void SetSequence(long value)
        {
            long current;
            while ((current = Interlocked.Read(ref _nextGenerated)) < value)
                Interlocked.CompareExchange(ref _nextGenerated, value, current);
        }

        public void InheritSequence(RecordCollection from) => SetSequence(from.Sequence);

        public bool TryFindUnique(string field, object value, out RowKey key)
        {
            key = default;
            return _unique.TryGetValue(field, out var map) && map.TryGetValue(value, out key);
        }

        public IEnumerable<RowKey> FindIndexed(string field, object value)
            => _indexes.TryGetValue(field, out var map) && map.TryGetValue(value, out var keys) ? keys : Enumerable.Empty<RowKey>();

        public bool IsIndexed(string field) => _indexes.ContainsKey(field);

        // ── Mutation (commit lock held) ────────────────────────────

        private void EnsureExclusive()
        {
            if (_indexesShared)
            {
                _unique = _unique.ToDictionary(kv => kv.Key, kv => new Dictionary<object, RowKey>(kv.Value, ValueEqualityComparer.Instance), StringComparer.Ordinal);
                _indexes = _indexes.ToDictionary(kv => kv.Key, kv => kv.Value.ToDictionary(x => x.Key, x => new HashSet<RowKey>(x.Value), ValueEqualityComparer.Instance), StringComparer.Ordinal);
                _indexesShared = false;
            }
            if (!_shared) return;
            _rows = new SortedDictionary<RowKey, DataRecord>(_rows);
            _shared = false;
        }

        public void Clear()
        {
            _rows = new SortedDictionary<RowKey, DataRecord>();
            _shared = false;
            _indexesShared = false;
            RebuildIndexes();
        }

        public void Put(DataRecord record)
        {
            EnsureExclusive();
            if (_rows.TryGetValue(record.Key, out var old)) Unindex(old);
            _rows[record.Key] = record;
            Index(record);
            TrackGenerated(record.Key);
        }

        public void Remove(RowKey key)
        {
            if (!_rows.TryGetValue(key, out var old)) return;
            EnsureExclusive();
            _rows.Remove(key);
            Unindex(old);
        }

        public void SetSchema(Schema schema)
        {
            Schema = schema;
            _indexesShared = false;
            RebuildIndexes();
        }

        /// <summary>Records loaded from storage at open; generated keys continue after the largest seen.</summary>
        public void Load(IEnumerable<DataRecord> records)
        {
            foreach (var r in records) Put(r);
            Loaded = true;
        }

        private void TrackGenerated(RowKey key)
        {
            if (key.Parts.Count != 1) return;
            long n;
            switch (key.Parts[0])
            {
                case long l when !Schema.HasPrimaryKey: n = l; break;
                // Generated edge ids look like "e<n>"; keep the counter ahead of any loaded one.
                case string s when s.Length > 1 && s[0] == 'e' && long.TryParse(s.Substring(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed): n = parsed; break;
                default: return;
            }
            SetSequence(n);
        }

        private void RebuildIndexes()
        {
            _unique = new Dictionary<string, Dictionary<object, RowKey>>(StringComparer.Ordinal);
            _indexes = new Dictionary<string, Dictionary<object, HashSet<RowKey>>>(StringComparer.Ordinal);
            foreach (var f in Schema.Fields)
            {
                if (f.Unique) _unique[f.Name] = new Dictionary<object, RowKey>(ValueEqualityComparer.Instance);
                if (f.Indexed || f.HasRole(FieldRoles.EntityId)) _indexes[f.Name] = new Dictionary<object, HashSet<RowKey>>(ValueEqualityComparer.Instance);
            }
            foreach (var r in _rows.Values) Index(r);
        }

        private void Index(DataRecord r)
        {
            foreach (var u in _unique)
            {
                var v = r[u.Key];
                if (v != null) u.Value[v] = r.Key;
            }
            foreach (var ix in _indexes)
            {
                var v = r[ix.Key];
                if (v == null) continue;
                if (!ix.Value.TryGetValue(v, out var set)) ix.Value[v] = set = new HashSet<RowKey>();
                set.Add(r.Key);
            }
        }

        private void Unindex(DataRecord r)
        {
            foreach (var u in _unique)
            {
                var v = r[u.Key];
                if (v != null && u.Value.TryGetValue(v, out var k) && k.Equals(r.Key)) u.Value.Remove(v);
            }
            foreach (var ix in _indexes)
            {
                var v = r[ix.Key];
                if (v != null && ix.Value.TryGetValue(v, out var set))
                {
                    set.Remove(r.Key);
                    if (set.Count == 0) ix.Value.Remove(v);
                }
            }
        }
    }

    /// <summary>
    /// Uncommitted changes to one collection inside a transaction, layered over the committed
    /// records. <c>null</c> in <see cref="Changes"/> marks a deletion.
    /// </summary>
    internal sealed class CollectionOverlay
    {
        public CollectionOverlay(RecordCollection committed) { Committed = committed; }

        public RecordCollection Committed { get; }

        /// <summary>Set when the collection is cleared (replace); committed records are then invisible.</summary>
        public bool Truncated { get; set; }

        /// <summary>Schema to commit, if the transaction changes it.</summary>
        public Schema NewSchema { get; set; }

        public Schema Schema => NewSchema ?? Committed.Schema;

        public Dictionary<RowKey, DataRecord> Changes { get; } = new Dictionary<RowKey, DataRecord>();

        /// <summary>Original record for each changed key (as of the transaction's view), for change sets.</summary>
        public Dictionary<RowKey, DataRecord> Before { get; } = new Dictionary<RowKey, DataRecord>();

        /// <summary>Keys in the order they were first changed, so change sets list records in write order.</summary>
        public List<RowKey> Order { get; } = new List<RowKey>();

        public bool IsEmpty => !Truncated && NewSchema == null && Changes.Count == 0;
    }

    /// <summary>
    /// A read/write view of one collection: committed records, then the transaction's overlay,
    /// then the pending batch. Writes go to the pending batch and reach the overlay only when the
    /// whole batch validates, so a failed batch leaves the transaction as it was.
    /// </summary>
    internal sealed class CollectionView
    {
        private readonly CollectionOverlay _overlay;
        private readonly object _lock;
        private readonly Dictionary<RowKey, DataRecord> _pending = new Dictionary<RowKey, DataRecord>();
        private readonly List<RowKey> _pendingOrder = new List<RowKey>();
        private bool _pendingTruncate;
        private Schema _pendingSchema;

        /// <param name="commitLock">Guards reads of the committed collection, which commits update in place.</param>
        public CollectionView(CollectionOverlay overlay, string datasetName, object commitLock)
        {
            _overlay = overlay;
            DatasetName = datasetName;
            _lock = commitLock;
        }

        public string DatasetName { get; }
        public Schema Schema => _pendingSchema ?? _overlay.Schema;

        /// <summary>Schema for the pending batch; reaches the transaction only on <see cref="Flush"/>.</summary>
        public void SetPendingSchema(Schema schema) => _pendingSchema = schema;
        public RecordCollection Committed => _overlay.Committed;

        private bool Truncated => _pendingTruncate || _overlay.Truncated;

        public bool TryGet(RowKey key, out DataRecord record)
        {
            if (_pending.TryGetValue(key, out record)) return record != null;
            if (_pendingTruncate) { record = null; return false; }
            if (_overlay.Changes.TryGetValue(key, out record)) return record != null;
            if (_overlay.Truncated) { record = null; return false; }
            lock (_lock) return _overlay.Committed.TryGet(key, out record);
        }

        /// <summary>All visible records, ordered by key.</summary>
        public IEnumerable<DataRecord> All()
        {
            var merged = new SortedDictionary<RowKey, DataRecord>();
            if (!Truncated)
            {
                IReadOnlyCollection<DataRecord> committed;
                lock (_lock) committed = _overlay.Committed.Snapshot();
                foreach (var r in committed) merged[r.Key] = r;
            }
            if (!_pendingTruncate)
                foreach (var kv in _overlay.Changes)
                    if (kv.Value == null) merged.Remove(kv.Key); else merged[kv.Key] = kv.Value;
            foreach (var kv in _pending)
                if (kv.Value == null) merged.Remove(kv.Key); else merged[kv.Key] = kv.Value;
            return merged.Values;
        }

        public void Put(DataRecord record)
        {
            if (!_pending.ContainsKey(record.Key)) _pendingOrder.Add(record.Key);
            _pending[record.Key] = record;
        }

        public void Delete(RowKey key)
        {
            if (!_pending.ContainsKey(key)) _pendingOrder.Add(key);
            _pending[key] = null;
        }

        public void Truncate()
        {
            foreach (var r in All()) Delete(r.Key);
            _pendingTruncate = true;
        }

        /// <summary>Key of the visible record holding <paramref name="value"/> in a unique field, if any.</summary>
        public bool TryFindUnique(string field, object value, RowKey except, out RowKey owner)
        {
            foreach (var kv in _pending)
                if (kv.Value != null && !kv.Key.Equals(except) && ValueEqualityComparer.Instance.Equals(kv.Value[field], value)) { owner = kv.Key; return true; }
            if (!_pendingTruncate)
                foreach (var kv in _overlay.Changes)
                    if (kv.Value != null && !kv.Key.Equals(except) && !_pending.ContainsKey(kv.Key)
                        && ValueEqualityComparer.Instance.Equals(kv.Value[field], value)) { owner = kv.Key; return true; }
            bool found;
            RowKey k = default;
            lock (_lock) found = !Truncated && _overlay.Committed.TryFindUnique(field, value, out k);
            if (found && !k.Equals(except) && TryGet(k, out var current) && current.TryGetValue(field, out var cv)
                && ValueEqualityComparer.Instance.Equals(cv, value))
            {
                owner = k;
                return true;
            }
            if (!Truncated && !_overlay.Committed.Schema.Contains(field))
            {
                // The field is new in this batch: compare against every visible committed record.
                foreach (var r in All())
                    if (!r.Key.Equals(except) && r.TryGetValue(field, out var v) && ValueEqualityComparer.Instance.Equals(v, value)) { owner = r.Key; return true; }
            }
            owner = default;
            return false;
        }

        /// <summary>Moves the validated batch into the transaction overlay.</summary>
        public void Flush()
        {
            if (_pendingSchema != null) _overlay.NewSchema = _pendingSchema;
            _pendingSchema = null;
            if (_pendingTruncate)
            {
                // Remember what the transaction saw before clearing, for the change set.
                _overlay.Truncated = true;
            }
            foreach (var key in _pendingOrder)
            {
                var after = _pending[key];
                if (!_overlay.Before.ContainsKey(key))
                {
                    _overlay.Before[key] = _overlay.Changes.TryGetValue(key, out var staged) ? staged
                        : !_overlay.Truncated || _pendingTruncate ? (_overlay.Committed.TryGet(key, out var c) ? c : null) : null;
                    _overlay.Order.Add(key);
                }
                _overlay.Changes[key] = after;
            }
            _pending.Clear();
            _pendingOrder.Clear();
            _pendingTruncate = false;
        }
    }
}
