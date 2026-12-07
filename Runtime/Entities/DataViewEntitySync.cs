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
        /// <summary>Nothing to do.</summary>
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
        /// <summary>More components every synced entity gets (with default values), e.g. tags your systems query.</summary>
        public ComponentType[] ExtraComponents { get; set; } = Array.Empty<ComponentType>();

        /// <summary>
        /// Follow the dataset's change sets when the view is a row-by-row view of one dataset (scan with
        /// filters, projections and computed fields that use neither parameters nor selections): an
        /// update then evaluates only the changed records. Otherwise every new view result is compared by key.
        /// </summary>
        public bool UseChangeSets { get; set; } = true;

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
        bool TryGetEntity(object key, out Entity entity);
        bool TryGetKey(Entity entity, out object key);
    }

    /// <summary>Something a <see cref="DataCoreEntitySyncSystem"/> updates every frame.</summary>
    public interface IEntitySync : IDisposable
    {
        World World { get; }
        void Update();
    }

    /// <summary>
    /// Keeps one entity per row of a <see cref="DataView"/> (SPEC §14.3 ECS): the row's key identifies
    /// the entity for as long as the row exists, mapped fields are written into
    /// <typeparamref name="TComponent"/>, and each <see cref="Update"/> creates entities for new rows,
    /// writes only the rows whose value changed and destroys the entities of removed rows.
    /// <para>
    /// For a row-by-row view of one dataset the sync follows the dataset's change sets and evaluates
    /// only the changed records; for any other view (aggregates, joins, sorts with limits, parameters)
    /// it compares each new result with the entities by key. Entities are created and destroyed in
    /// batches; component values are written through one <see cref="EntityCommandBuffer"/> per update.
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
        private readonly bool _keyPassesThrough;
        private readonly IDisposable _feed;
        private readonly List<DataChangeSet> _pending = new List<DataChangeSet>();
        private long _appliedVersion = -1;
        private bool _needFull = true;

        private QueryResult _lastResult;
        private int _generation;
        private bool _disposed;

        public DataViewEntitySync(World world, DataContext context, DataView view, string keyField, EntityFieldMap<TComponent> map, EntitySyncOptions options = null)
        {
            World = world ?? throw new ArgumentNullException(nameof(world));
            Context = context ?? throw new ArgumentNullException(nameof(context));
            View = view ?? throw new ArgumentNullException(nameof(view));
            KeyField = string.IsNullOrEmpty(keyField) ? throw new ArgumentException("A sync needs the field that identifies rows.", nameof(keyField)) : keyField;
            _map = map ?? throw new ArgumentNullException(nameof(map));
            _options = options ?? new EntitySyncOptions();

            var types = new List<ComponentType> { ComponentType.ReadWrite<TComponent>() };
            foreach (var t in _options.ExtraComponents ?? Array.Empty<ComponentType>()) if (!types.Contains(t)) types.Add(t);
            _archetype = world.EntityManager.CreateArchetype(types.ToArray());

            if (_options.UseChangeSets && TryRowLocal(view.Definition, out _dataset, out _rebuild))
            {
                _keyPassesThrough = KeyPassesThrough(view.Definition, keyField);
                _feed = context.Changes.Subscribe(OnChange, _dataset);   // before the first read, so no change is missed
            }
        }

        public World World { get; }
        public DataContext Context { get; }
        public DataView View { get; }
        public string KeyField { get; }
        public EntityFieldMap<TComponent> Map => _map;

        /// <summary>True when updates follow the dataset's change sets (see <see cref="EntitySyncOptions.UseChangeSets"/>).</summary>
        public bool FollowsChangeSets => _rebuild != null;

        public int Count => _entries.Count;
        public long MembershipVersion { get; private set; }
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

        /// <summary>The next update compares the whole result with the entities.</summary>
        public void Resync() { lock (_pending) _needFull = true; _lastResult = null; }

        void IEntitySync.Update() => Update();

        /// <summary>Brings the entities up to date with the view. Main thread.</summary>
        public EntitySyncStats Update()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(DataViewEntitySync<TComponent>));
            if (!World.IsCreated) return LastUpdate = default;
            var sw = Stopwatch.StartNew();
            Counts n = default;
            EntitySyncMode mode;

            if (_rebuild != null)
            {
                List<DataChangeSet> sets;
                bool full;
                lock (_pending) { sets = new List<DataChangeSet>(_pending); _pending.Clear(); full = _needFull; _needFull = false; }
                mode = EntitySyncMode.None;
                long dropped = -1;
                foreach (var cs in sets)
                {
                    if (full) { dropped = Math.Max(dropped, cs.NewVersion); continue; }
                    if (cs.NewVersion <= _appliedVersion) continue;
                    if (cs.BaseVersion != _appliedVersion || !Describable(cs)) { full = true; dropped = cs.NewVersion; continue; }
                    try { ApplyChangeSet(cs, ref n); _appliedVersion = cs.NewVersion; mode = EntitySyncMode.ChangeSet; }
                    catch (Exception ex) when (!(ex is OutOfMemoryException))
                    {
                        full = true; dropped = cs.NewVersion;
                    }
                }
                if (full)
                {
                    var r = View.Result;
                    if (r != null)
                    {
                        ApplyFull(r, ref n);
                        mode = EntitySyncMode.Full;
                        _appliedVersion = r.DatasetVersions.TryGetValue(_dataset, out var v) ? v : -1;
                        if (dropped > _appliedVersion) lock (_pending) _needFull = true;   // the result predates a change already received
                    }
                    else lock (_pending) _needFull = true;
                }
            }
            else
            {
                var r = View.Result;
                if (r == null || ReferenceEquals(r, _lastResult)) mode = EntitySyncMode.None;
                else { ApplyFull(r, ref n); _lastResult = r; mode = EntitySyncMode.Full; }
            }

            return LastUpdate = new EntitySyncStats(mode, n.Created, n.Updated, n.Destroyed, n.Rows, sw.Elapsed);
        }

        private struct Counts { public int Created, Updated, Destroyed, Rows; }

        // ── full comparison ─────────────────────────────────────────

        private void ApplyFull(QueryResult result, ref Counts n)
        {
            var writers = _map.Bind(result.Schema);
            int k = KeyIndex(result.Schema);
            int gen = ++_generation;
            var em = World.EntityManager;
            var ecb = new EntityCommandBuffer(Allocator.TempJob);
            var creates = new List<object>();
            try
            {
                var rows = result.Rows;
                for (int i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    var key = row[k];
                    if (key == null) continue;
                    var value = _map.Build(writers, row);
                    if (_entries.TryGetValue(key, out var e))
                    {
                        // a duplicate key: the last row wins
                        e.Generation = gen;
                        if (e.Entity == Entity.Null) e.Value = value;   // created by this update
                        else if (!SameValue(ref e.Value, ref value)) { ecb.SetComponent(e.Entity, value); e.Value = value; n.Updated++; }
                        _entries[key] = e;
                    }
                    else
                    {
                        _entries[key] = new Entry { Entity = Entity.Null, Value = value, Generation = gen };
                        creates.Add(key);
                    }
                }
                n.Rows += rows.Count;

                List<object> gone = null;
                foreach (var kv in _entries) if (kv.Value.Generation != gen) (gone ??= new List<object>()).Add(kv.Key);
                if (gone != null) Destroy(em, gone, ref n);
                Create(em, creates, ecb, ref n);
                ecb.Playback(em);
            }
            finally { ecb.Dispose(); }
        }

        // ── change sets ─────────────────────────────────────────────

        private void OnChange(DataChangeSet cs) { lock (_pending) _pending.Add(cs); }

        /// <summary>Change sets whose records fully describe the change (no replace or schema change, table records only).</summary>
        private static bool Describable(DataChangeSet cs)
        {
            if (cs.Schema != null || cs.Operation == ChangeOperation.Replace || cs.Operation == ChangeOperation.SchemaChange) return false;
            foreach (var c in cs.Changes) if (c.Collection != null) return false;
            return true;
        }

        /// <summary>
        /// Runs the view's row-by-row plan over the changed records only: keys the old records produced
        /// and the new ones no longer produce lose their entities; the new records' rows are upserted.
        /// </summary>
        private void ApplyChangeSet(DataChangeSet cs, ref Counts n)
        {
            var before = new List<object[]>();
            var after = new List<object[]>();
            Schema beforeSchema = null, afterSchema = null;
            foreach (var c in cs.Changes)
            {
                if (c.Before != null) { before.Add(c.Before.Values.ToArray()); beforeSchema ??= c.Before.Schema; }
                if (c.After != null) { after.Add(c.After.Values.ToArray()); afterSchema ??= c.After.Schema; }
            }

            // Keys the old records had in the view. When the key field passes through unchanged it is the
            // record's own value (no entity → the record was not in the view); otherwise evaluate the plan.
            var removed = new HashSet<object>(ValueEqualityComparer.Instance);
            int kRecord = _keyPassesThrough && beforeSchema != null ? beforeSchema.IndexOf(KeyField) : -1;
            if (kRecord >= 0)
            {
                foreach (var r in before) if (r[kRecord] != null) removed.Add(r[kRecord]);
                before.Clear();
            }

            // evaluate first (may throw: the caller falls back to a full comparison), then change entities
            var old = before.Count > 0 ? Context.Queries.Execute(_rebuild(new ValuesNode(beforeSchema, before))) : null;
            var now = after.Count > 0 ? Context.Queries.Execute(_rebuild(new ValuesNode(afterSchema, after))) : null;
            var writers = now != null ? _map.Bind(now.Schema) : null;
            int kOld = old != null ? KeyIndex(old.Schema) : -1, kNow = now != null ? KeyIndex(now.Schema) : -1;

            var em = World.EntityManager;
            if (old != null)
            {
                foreach (var row in old.Rows) if (row[kOld] != null) removed.Add(row[kOld]);
                n.Rows += old.Count;
            }

            var ecb = new EntityCommandBuffer(Allocator.TempJob);
            try
            {
                var creates = new List<object>();
                if (now != null)
                {
                    int k = kNow;
                    foreach (var row in now.Rows)
                    {
                        var key = row[k];
                        if (key == null) continue;
                        removed.Remove(key);
                        var value = _map.Build(writers, row);
                        if (_entries.TryGetValue(key, out var e))
                        {
                            if (e.Entity == Entity.Null) { e.Value = value; _entries[key] = e; continue; }   // created by this change set already
                            if (!SameValue(ref e.Value, ref value)) { ecb.SetComponent(e.Entity, value); e.Value = value; _entries[key] = e; n.Updated++; }
                        }
                        else
                        {
                            _entries[key] = new Entry { Entity = Entity.Null, Value = value, Generation = _generation };
                            creates.Add(key);
                        }
                    }
                    n.Rows += now.Count;
                }
                if (removed.Count > 0) Destroy(em, removed.Where(_entries.ContainsKey).ToList(), ref n);
                Create(em, creates, ecb, ref n);
                ecb.Playback(em);
            }
            finally { ecb.Dispose(); }
        }

        // ── batched structural changes ──────────────────────────────

        /// <summary>Creates the entities of new keys in one batch; their values are the entries' (the last row per key).</summary>
        private void Create(EntityManager em, List<object> creates, EntityCommandBuffer ecb, ref Counts n)
        {
            if (creates.Count == 0) return;
            using (var made = new NativeArray<Entity>(creates.Count, Allocator.Temp, NativeArrayOptions.UninitializedMemory))
            {
                em.CreateEntity(_archetype, made);
                for (int i = 0; i < creates.Count; i++)
                {
                    var key = creates[i];
                    var e = _entries[key];
                    e.Entity = made[i];
                    _entries[key] = e;
                    _keys[made[i]] = key;
                    ecb.SetComponent(made[i], e.Value);
                }
            }
            n.Created += creates.Count;
            MembershipVersion++;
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
                    if (e == Entity.Null) continue;
                    _keys.Remove(e);
                    doomed[c++] = e;
                }
                if (c > 0) em.DestroyEntity(doomed.GetSubArray(0, c));
                n.Destroyed += c;
            }
            finally { doomed.Dispose(); }
            MembershipVersion++;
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
        /// A view computes each row from one record of one dataset (scan + filter/project/extend without
        /// parameters, selections, subqueries or non-deterministic calls): it can be evaluated over
        /// changed records alone. <paramref name="rebuild"/> puts other input under the same operators.
        /// </summary>
        internal static bool TryRowLocal(PlanNode plan, out string dataset, out Func<PlanNode, PlanNode> rebuild)
        {
            dataset = null; rebuild = null;
            var chain = new List<PlanNode>();
            var node = plan;
            while (node is FilterNode || node is ProjectNode || node is ExtendNode)
            {
                foreach (var e in node.Expressions) if (!RowLocal(e)) return false;
                chain.Add(node);
                node = node.Inputs[0];
            }
            if (!(node is ScanNode scan) || scan.Alias != null || scan.Collection != null) return false;
            dataset = scan.Dataset;
            rebuild = input =>
            {
                var p = input;
                for (int i = chain.Count - 1; i >= 0; i--) p = chain[i].WithInputs(new[] { p });
                return p;
            };
            return true;
        }

        /// <summary>Every operator of a row-local chain keeps the key field's value as it is in the record.</summary>
        internal static bool KeyPassesThrough(PlanNode plan, string keyField)
        {
            for (var node = plan; !(node is ScanNode); node = node.Inputs[0])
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

        private static bool RowLocal(ScalarExpr e)
        {
            if (e is ParameterExpr || e is SelectionExpr || e is InSubqueryExpr || e is ExistsExpr || (e is InExpr i && i.ListParameter != null)) return false;
            if (e is CallExpr c && (c.Function == "now" || c.Function == "in_time_range" || c.Function == "random")) return false;
            foreach (var child in e.Children) if (!RowLocal(child)) return false;
            return true;
        }

        // ── lifetime ────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DataCoreEntitySyncSystem.Unregister(this);
            _feed?.Dispose();
            if (_options.DestroyEntitiesOnDispose && World.IsCreated && _keys.Count > 0)
            {
                using (var all = new NativeArray<Entity>(_keys.Keys.ToArray(), Allocator.Temp))
                    World.EntityManager.DestroyEntity(all);
            }
            _entries.Clear();
            _keys.Clear();
            MembershipVersion++;
        }
    }
}
