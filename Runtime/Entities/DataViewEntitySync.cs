using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace AroAro.DataCore.Ecs
{
    /// <summary>How an <see cref="DataViewEntitySync{TComponent}.Update"/> brought the entities up to date.</summary>
    public enum EntitySyncMode
    {
        /// <summary>Nothing to do (or waiting for a result at least as new as what is applied).</summary>
        None,
        /// <summary>The whole view result was compared by key with the entities (first sync, or a change the change sets cannot describe).</summary>
        Full,
        /// <summary>Only the records in the dataset's change sets were evaluated.</summary>
        ChangeSet
    }

    /// <summary>What one update did.</summary>
    public readonly struct EntitySyncStats
    {
        public EntitySyncStats(EntitySyncMode mode, int created, int updated, int destroyed, int rowsExamined, TimeSpan elapsed)
        {
            Mode = mode; Created = created; Updated = updated; Destroyed = destroyed; RowsExamined = rowsExamined; Elapsed = elapsed;
        }

        public EntitySyncMode Mode { get; }
        /// <summary>Entities created (new rows, and rows whose entity was destroyed or lost its component outside the sync).</summary>
        public int Created { get; }
        /// <summary>Existing entities whose component value changed (unchanged rows are not written).</summary>
        public int Updated { get; }
        public int Destroyed { get; }
        /// <summary>Result rows looked at: the whole result for a full sync, the changed records' rows otherwise.</summary>
        public int RowsExamined { get; }
        public TimeSpan Elapsed { get; }

        public override string ToString() => $"{Mode}: +{Created} ~{Updated} -{Destroyed} ({RowsExamined} rows, {Elapsed.TotalMilliseconds:0.##} ms)";
    }

    /// <summary>Options of a <see cref="DataViewEntitySync{TComponent}"/>.</summary>
    public sealed class EntitySyncOptions
    {
        /// <summary>
        /// More components every synced entity gets, with default values (e.g. tags your systems query).
        /// Components whose default is not usable — <c>LocalTransform</c> has scale 0 — must be set by your systems.
        /// </summary>
        public ComponentType[] ExtraComponents { get; set; } = Array.Empty<ComponentType>();

        /// <summary>
        /// Follow the dataset's change sets when the view is a row-by-row view of one table (see
        /// <see cref="DataViewEntitySync{TComponent}.FollowsChangeSets"/>): an update then evaluates only the
        /// changed records. Otherwise every new view result is compared by key.
        /// </summary>
        public bool UseChangeSets { get; set; } = true;

        /// <summary>
        /// Change sets kept between updates. Past this (an update loop that stopped running) they are
        /// dropped and the next update compares the whole result instead. Default 1024.
        /// </summary>
        public int MaxPendingChangeSets { get; set; } = 1024;

        /// <summary>Destroy the synced entities when the sync is disposed.</summary>
        public bool DestroyEntitiesOnDispose { get; set; } = true;
    }

    /// <summary>Key ↔ entity lookup shared by the syncs (see <see cref="EntitySelectionSync{TTag}"/>).</summary>
    public interface IEntityKeyMap
    {
        World World { get; }
        DataContext Context { get; }
        DataView View { get; }
        string KeyField { get; }
        int Count { get; }
        /// <summary>Changes whenever entities are created or destroyed.</summary>
        long MembershipVersion { get; }
        /// <summary>Changes whenever entities are created, written or destroyed.</summary>
        long ContentVersion { get; }
        bool TryGetEntity(object key, out Entity entity);
        bool TryGetKey(Entity entity, out object key);
    }

    /// <summary>Something a <see cref="DataCoreEntitySyncSystem"/> updates every frame.</summary>
    public interface IEntitySync : IDisposable
    {
        World World { get; }
        bool IsDisposed { get; }
        void Update();
    }

    /// <summary>
    /// Keeps one entity per row of a <see cref="DataView"/> (SPEC §14.3 ECS): the row's key identifies
    /// the entity for as long as the row exists, mapped fields are written into
    /// <typeparamref name="TComponent"/>, and each <see cref="Update"/> creates entities for new rows,
    /// writes only the rows whose value changed and destroys the entities of removed rows.
    /// <para>
    /// For a row-by-row view of one table keyed by its unique key, the sync follows the table's change
    /// sets and evaluates only the changed records; for any other view it compares each new result with
    /// the entities by key (a duplicate key: the last row wins). Entities are created and destroyed in
    /// batches; component values are written through an <see cref="EntityCommandBuffer"/> played back
    /// once per full comparison or per change set.
    /// </para>
    /// <para>
    /// An entity destroyed outside the sync, or stripped of <typeparamref name="TComponent"/>, is
    /// re-created when its row is next written or compared (every full comparison checks all of them).
    /// </para>
    /// Call <see cref="Update"/> on the main thread (or register it with <see cref="DataCoreEntitySyncSystem"/>).
    /// </summary>
    public sealed class DataViewEntitySync<TComponent> : IEntityKeyMap, IEntitySync where TComponent : unmanaged, IComponentData
    {
        private struct Entry
        {
            public Entity Entity;
            public TComponent Value;
            public int Generation;
        }

        private readonly EntityFieldMap<TComponent> _map;
        private readonly EntitySyncOptions _options;
        private readonly EntityArchetype _archetype;
        private readonly Dictionary<object, Entry> _entries = new Dictionary<object, Entry>(ValueEqualityComparer.Instance);
        private readonly Dictionary<Entity, object> _keys = new Dictionary<Entity, object>();
        private readonly int _size = UnsafeUtility.SizeOf<TComponent>();

        // change-set mode
        private readonly string _dataset;
        private readonly Func<PlanNode, PlanNode> _rebuild;
        private readonly IDisposable _feed;
        private readonly List<DataChangeSet> _pending = new List<DataChangeSet>();
        private long _appliedVersion = -1;
        private long _latestSeen = -1;
        private bool _needFull = true;

        private QueryResult _lastResult;
        private bool _forceWrite;
        private int _generation;

        public DataViewEntitySync(World world, DataContext context, DataView view, string keyField, EntityFieldMap<TComponent> map, EntitySyncOptions options = null)
        {
            World = world ?? throw new ArgumentNullException(nameof(world));
            Context = context ?? throw new ArgumentNullException(nameof(context));
            View = view ?? throw new ArgumentNullException(nameof(view));
            KeyField = string.IsNullOrEmpty(keyField) ? throw new ArgumentException("A sync needs the field that identifies rows.", nameof(keyField)) : keyField;
            _map = map ?? throw new ArgumentNullException(nameof(map));
            _options = options ?? new EntitySyncOptions();
            if (ComponentType.ReadWrite<TComponent>().IsZeroSized)
                throw new ArgumentException($"{typeof(TComponent).Name} has no fields to map; put tag components in EntitySyncOptions.ExtraComponents.");

            var types = new List<ComponentType> { ComponentType.ReadWrite<TComponent>() };
            foreach (var t in _options.ExtraComponents ?? Array.Empty<ComponentType>())
                if (!types.Any(x => x.TypeIndex == t.TypeIndex)) types.Add(ComponentType.FromTypeIndex(t.TypeIndex));
            _archetype = world.EntityManager.CreateArchetype(types.ToArray());

            if (_options.UseChangeSets && TryRowLocal(context, view.Definition, keyField, out _dataset, out _rebuild))
                _feed = context.Changes.Subscribe(OnChange, _dataset);   // before the first read, so no change is missed
        }

        public World World { get; }
        public DataContext Context { get; }
        public DataView View { get; }
        public string KeyField { get; }
        public EntityFieldMap<TComponent> Map => _map;
        public bool IsDisposed { get; private set; }

        /// <summary>
        /// True when updates follow the table's change sets: the view is a scan of one table (not a view,
        /// named query, source or graph) under filters, projections and computed fields that use only the
        /// row (no parameters, selections, subqueries, non-deterministic functions or qualified columns),
        /// and the key field is the table's single primary key or a unique field, passed through unchanged.
        /// </summary>
        public bool FollowsChangeSets => _rebuild != null;

        public int Count => _entries.Count;
        public long MembershipVersion { get; private set; }
        public long ContentVersion { get; private set; }
        public EntitySyncStats LastUpdate { get; private set; }

        public bool TryGetEntity(object key, out Entity entity)
        {
            if (key != null && _entries.TryGetValue(key, out var e)) { entity = e.Entity; return true; }
            entity = Entity.Null;
            return false;
        }

        public bool TryGetKey(Entity entity, out object key) => _keys.TryGetValue(entity, out key);

        /// <summary>Keys and entities of every synced row.</summary>
        public IEnumerable<KeyValuePair<object, Entity>> Entities => _entries.Select(e => new KeyValuePair<object, Entity>(e.Key, e.Value.Entity));

        /// <summary>The next update compares the whole result with the entities and writes every value.</summary>
        public void Resync() { lock (_pending) { _needFull = true; _pending.Clear(); } _lastResult = null; _forceWrite = true; }

        void IEntitySync.Update() => Update();

        /// <summary>Brings the entities up to date with the view. Main thread.</summary>
        public EntitySyncStats Update()
        {
            if (IsDisposed) throw new ObjectDisposedException(nameof(DataViewEntitySync<TComponent>));
            if (!World.IsCreated) return LastUpdate = default;
            var sw = Stopwatch.StartNew();
            Counts n = default;
            var mode = EntitySyncMode.None;
            bool ok = false;
            try
            {
                if (_rebuild != null) mode = UpdateFromChangeSets(ref n);
                else
                {
                    var r = View.Result;
                    if (r != null && !ReferenceEquals(r, _lastResult)) { ApplyFull(r, ref n); _lastResult = r; mode = EntitySyncMode.Full; }
                }
                ok = true;
            }
            finally
            {
                if (!ok)
                {
                    // values cached for comparison may not match the entities now: compare and write everything next time
                    lock (_pending) { _needFull = true; _pending.Clear(); }
                    _lastResult = null;
                    _forceWrite = true;
                }
            }
            return LastUpdate = new EntitySyncStats(mode, n.Created, n.Updated, n.Destroyed, n.Rows, sw.Elapsed);
        }

        private EntitySyncMode UpdateFromChangeSets(ref Counts n)
        {
            List<DataChangeSet> sets;
            bool full;
            long latest;
            lock (_pending) { sets = new List<DataChangeSet>(_pending); _pending.Clear(); full = _needFull; _needFull = false; latest = _latestSeen; }
            var mode = EntitySyncMode.None;
            foreach (var cs in sets)
            {
                if (full) break;
                if (cs.NewVersion <= _appliedVersion) continue;
                if (cs.BaseVersion != _appliedVersion || !Describable(cs)) { full = true; break; }
                try { ApplyChangeSet(cs, ref n); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { full = true; _forceWrite = true; break; }
                _appliedVersion = cs.NewVersion;
                mode = EntitySyncMode.ChangeSet;
            }
            if (!full) return mode;

            var r = View.Result;
            long v = r != null && r.DatasetVersions.TryGetValue(_dataset, out var x) ? x : -1;
            if (r == null || v < _appliedVersion)
            {
                // e.g. a subscribed view still showing its previous result: never go back to older data
                lock (_pending) _needFull = true;
                return mode;
            }
            ApplyFull(r, ref n);
            _appliedVersion = v;
            if (latest > v) lock (_pending) _needFull = true;   // the result predates a change already received
            return EntitySyncMode.Full;
        }

        private struct Counts { public int Created, Updated, Destroyed, Rows; }

        private bool Alive(EntityManager em, Entity e) => e != Entity.Null && em.Exists(e) && em.HasComponent<TComponent>(e);

        /// <summary>Forgets an entry whose entity is gone (or lost the component); the caller re-creates it.</summary>
        private void Forget(object key, Entity e)
        {
            _entries.Remove(key);
            _keys.Remove(e);
        }

        // ── full comparison ─────────────────────────────────────────

        private void ApplyFull(QueryResult result, ref Counts n)
        {
            var writers = _map.Bind(result.Schema);
            int k = KeyIndex(result.Schema);
            int gen = ++_generation;
            bool force = _forceWrite;
            var em = World.EntityManager;
            var fresh = new Dictionary<object, TComponent>(ValueEqualityComparer.Instance);
            var order = new List<object>();
            var ecb = new EntityCommandBuffer(Allocator.TempJob);
            try
            {
                var rows = result.Rows;
                for (int i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    var key = row[k];
                    if (key == null) continue;
                    var value = _map.Build(writers, row);
                    if (fresh.ContainsKey(key)) { fresh[key] = value; continue; }   // a duplicate key: the last row wins
                    if (_entries.TryGetValue(key, out var e))
                    {
                        if (e.Generation != gen && !Alive(em, e.Entity)) { Forget(key, e.Entity); Add(fresh, order, key, value); continue; }
                        bool first = e.Generation != gen;
                        e.Generation = gen;
                        if ((force && first) || !SameValue(ref e.Value, ref value)) { ecb.SetComponent(e.Entity, value); e.Value = value; n.Updated++; }
                        _entries[key] = e;
                    }
                    else Add(fresh, order, key, value);
                }
                n.Rows += rows.Count;

                List<object> gone = null;
                foreach (var kv in _entries) if (kv.Value.Generation != gen) (gone ??= new List<object>()).Add(kv.Key);
                if (gone != null) Destroy(em, gone, ref n);
                Create(em, order, fresh, gen, ecb, ref n);
                ecb.Playback(em);
                _forceWrite = false;
                if (n.Updated > 0) ContentVersion++;
            }
            finally { ecb.Dispose(); }
        }

        private static void Add(Dictionary<object, TComponent> fresh, List<object> order, object key, TComponent value)
        {
            fresh[key] = value;
            order.Add(key);
        }

        // ── change sets ─────────────────────────────────────────────

        private void OnChange(DataChangeSet cs)
        {
            lock (_pending)
            {
                _latestSeen = Math.Max(_latestSeen, cs.NewVersion);
                if (_needFull) return;   // the full comparison covers it
                if (_pending.Count >= Math.Max(1, _options.MaxPendingChangeSets)) { _pending.Clear(); _needFull = true; return; }
                _pending.Add(cs);
            }
        }

        /// <summary>Change sets whose records fully describe the change (no replace or schema change, table records only).</summary>
        private static bool Describable(DataChangeSet cs)
        {
            if (cs.Schema != null || cs.Operation == ChangeOperation.Replace || cs.Operation == ChangeOperation.SchemaChange) return false;
            foreach (var c in cs.Changes) if (c.Collection != null) return false;
            return true;
        }

        /// <summary>
        /// Runs the view's row-by-row operators over the changed records only. The key passes through
        /// unchanged and is unique, so an old record's key is its own value: keys the old records had
        /// and the new rows do not lose their entities; the new rows are upserted.
        /// </summary>
        private void ApplyChangeSet(DataChangeSet cs, ref Counts n)
        {
            var after = new List<object[]>();
            Schema afterSchema = null;
            var removed = new HashSet<object>(ValueEqualityComparer.Instance);
            foreach (var c in cs.Changes)
            {
                if (c.Before != null && c.Before.TryGetValue(KeyField, out var oldKey) && oldKey != null) removed.Add(oldKey);
                if (c.After != null) { after.Add(c.After.Values.ToArray()); afterSchema ??= c.After.Schema; }
            }

            // evaluate first (may throw: the caller falls back to a full comparison), then change entities
            var now = after.Count > 0 ? Context.Queries.Execute(_rebuild(new ValuesNode(afterSchema, after))) : null;
            var writers = now != null ? _map.Bind(now.Schema) : null;
            int k = now != null ? KeyIndex(now.Schema) : -1;

            var em = World.EntityManager;
            var fresh = new Dictionary<object, TComponent>(ValueEqualityComparer.Instance);
            var order = new List<object>();
            var ecb = new EntityCommandBuffer(Allocator.TempJob);
            try
            {
                int updated = 0;
                if (now != null)
                {
                    foreach (var row in now.Rows)
                    {
                        var key = row[k];
                        if (key == null) continue;
                        removed.Remove(key);
                        var value = _map.Build(writers, row);
                        if (fresh.ContainsKey(key)) { fresh[key] = value; continue; }
                        if (_entries.TryGetValue(key, out var e))
                        {
                            if (!Alive(em, e.Entity)) { Forget(key, e.Entity); Add(fresh, order, key, value); continue; }
                            if (!SameValue(ref e.Value, ref value)) { ecb.SetComponent(e.Entity, value); e.Value = value; _entries[key] = e; updated++; }
                        }
                        else Add(fresh, order, key, value);
                    }
                    n.Rows += now.Count;
                }
                if (removed.Count > 0) Destroy(em, removed.Where(_entries.ContainsKey).ToList(), ref n);
                Create(em, order, fresh, _generation, ecb, ref n);
                ecb.Playback(em);
                n.Updated += updated;
                if (updated > 0) ContentVersion++;
            }
            finally { ecb.Dispose(); }
        }

        // ── batched structural changes ──────────────────────────────

        /// <summary>Creates the entities of new keys in one batch; only then are the keys added to the map.</summary>
        private void Create(EntityManager em, List<object> order, Dictionary<object, TComponent> values, int gen, EntityCommandBuffer ecb, ref Counts n)
        {
            if (order.Count == 0) return;
            var made = new NativeArray<Entity>(order.Count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            try
            {
                em.CreateEntity(_archetype, made);
                for (int i = 0; i < order.Count; i++)
                {
                    var key = order[i];
                    var value = values[key];
                    _entries[key] = new Entry { Entity = made[i], Value = value, Generation = gen };
                    _keys[made[i]] = key;
                    ecb.SetComponent(made[i], value);
                }
            }
            finally { made.Dispose(); }
            n.Created += order.Count;
            MembershipVersion++;
            ContentVersion++;
        }

        private void Destroy(EntityManager em, List<object> keys, ref Counts n)
        {
            if (keys.Count == 0) return;
            var doomed = new NativeArray<Entity>(keys.Count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            try
            {
                int c = 0;
                foreach (var key in keys)
                {
                    var e = _entries[key].Entity;
                    _entries.Remove(key);
                    _keys.Remove(e);
                    if (em.Exists(e)) doomed[c++] = e;
                }
                if (c > 0) em.DestroyEntity(doomed.GetSubArray(0, c));
                n.Destroyed += keys.Count;
            }
            finally { doomed.Dispose(); }
            MembershipVersion++;
            ContentVersion++;
        }

        private unsafe bool SameValue(ref TComponent a, ref TComponent b)
            => UnsafeUtility.MemCmp(UnsafeUtility.AddressOf(ref a), UnsafeUtility.AddressOf(ref b), _size) == 0;

        private int KeyIndex(Schema schema)
        {
            int k = schema.IndexOf(KeyField);
            return k >= 0 ? k : throw new KeyNotFoundException($"The view has no key field '{KeyField}'.");
        }

        // ── plan analysis ───────────────────────────────────────────

        /// <summary>
        /// The view computes each row from one record of one table, so it can be evaluated over changed
        /// records alone, and the key field is the table's unique key passed through unchanged.
        /// <paramref name="rebuild"/> puts other input under the same operators.
        /// </summary>
        internal static bool TryRowLocal(DataContext context, PlanNode plan, string keyField, out string dataset, out Func<PlanNode, PlanNode> rebuild)
        {
            dataset = null; rebuild = null;
            var chain = new List<PlanNode>();
            var node = plan;
            while (node is FilterNode || node is ProjectNode || node is ExtendNode)
            {
                chain.Add(node);
                node = node.Inputs[0];
            }
            // a scan may name a view, a named query, a source or a graph: only tables emit row change sets
            if (!(node is ScanNode scan) || scan.Alias != null || scan.Collection != null) return false;
            if (!context.Datasets.TryGet(scan.Dataset, out var ds) || !(ds is DataTable table)) return false;
            var schema = table.Schema;
            foreach (var n in chain)
                foreach (var e in n.Expressions)
                    if (!RowLocal(context, schema, e)) return false;
            if (!KeyPassesThrough(chain, keyField)) return false;
            int k = schema.IndexOf(keyField);
            if (k < 0) return false;
            bool unique = (schema.PrimaryKey.Count == 1 && schema.PrimaryKey[0] == keyField) || schema.Fields[k].Unique;
            if (!unique) return false;

            dataset = table.Name;
            rebuild = input =>
            {
                var p = input;
                for (int i = chain.Count - 1; i >= 0; i--) p = chain[i].WithInputs(new[] { p });
                return p;
            };
            return true;
        }

        /// <summary>Every operator keeps the key field's value as it is in the record.</summary>
        private static bool KeyPassesThrough(List<PlanNode> chain, string keyField)
        {
            foreach (var node in chain)
            {
                if (node is ProjectNode p)
                {
                    bool kept = false;
                    foreach (var f in p.Fields)
                        if (f.Name == keyField) kept = f.Expr is ColumnExpr c && c.Name == keyField;
                    if (!kept) return false;
                }
                else if (node is ExtendNode x)
                {
                    foreach (var f in x.Fields) if (f.Name == keyField) return false;
                }
            }
            return true;
        }

        private static bool RowLocal(DataContext context, Schema table, ScalarExpr e)
        {
            switch (e)
            {
                case ParameterExpr _: case SelectionExpr _: case InSubqueryExpr _: case ExistsExpr _: return false;
                case InExpr i when i.ListParameter != null: return false;
                // qualified names resolve against the scan's dataset name, not against inline rows
                case ColumnExpr c when c.Name.IndexOf('.') >= 0 && !table.Contains(c.Name): return false;
                case CallExpr call:
                    if (!context.Queries.Functions.TryGetScalar(call.Function, out var fn) || !fn.IsDeterministic) return false;
                    break;
            }
            foreach (var child in e.Children) if (!RowLocal(context, table, child)) return false;
            return true;
        }

        // ── lifetime ────────────────────────────────────────────────

        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            DataCoreEntitySyncSystem.Unregister(this);
            _feed?.Dispose();
            if (_options.DestroyEntitiesOnDispose && World.IsCreated && _keys.Count > 0)
            {
                var em = World.EntityManager;
                var alive = _keys.Keys.Where(e => em.Exists(e)).ToArray();
                if (alive.Length > 0)
                    using (var all = new NativeArray<Entity>(alive, Allocator.Temp))
                        em.DestroyEntity(all);
            }
            _entries.Clear();
            _keys.Clear();
            lock (_pending) _pending.Clear();
            MembershipVersion++;
            ContentVersion++;
        }
    }
}
