using System;
using System.Collections.Generic;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using Unity.Collections;
using Unity.Entities;

namespace AroAro.DataCore.Ecs
{
    /// <summary>Tag of entities whose row is in the synced <see cref="DataSelection"/> (the default tag of <see cref="EntitySelectionSync{TTag}"/>).</summary>
    public struct DataSelected : IComponentData { }

    /// <summary>
    /// Keeps a selection tag on the synced entities of an <see cref="IEntityKeyMap"/> and a
    /// <see cref="DataSelection"/> in agreement, both ways (SPEC §14.3 ECS):
    /// <list type="bullet">
    /// <item>the selection changed (UI, agent, another view) → the entities of the selected keys get
    /// <typeparamref name="TTag"/>, the others lose it;</item>
    /// <item>systems added or removed <typeparamref name="TTag"/> → the selection becomes the tagged
    /// entities' keys (ids the selection holds for rows without an entity are kept).</item>
    /// </list>
    /// Each side remembers what it last wrote, so a change made by this sync is never read back as a
    /// new change (no feedback loop). If both sides changed since the last update, the selection wins.
    /// Point and graph selections map their ids; predicate, range and composite selections are
    /// evaluated over the view. Call <see cref="Update"/> on the main thread after the view sync's update.
    /// </summary>
    public sealed class EntitySelectionSync<TTag> : IEntitySync where TTag : unmanaged, IComponentData
    {
        private readonly IEntityKeyMap _map;
        private readonly EntityQuery _tagged;
        private readonly HashSet<object> _lastTagged = new HashSet<object>(ValueEqualityComparer.Instance);
        private long _seenSelection = -1;
        private long _seenMembership = -1;
        private bool _disposed;

        public EntitySelectionSync(IEntityKeyMap map, DataSelection selection, string source = null)
        {
            _map = map ?? throw new ArgumentNullException(nameof(map));
            Selection = selection ?? throw new ArgumentNullException(nameof(selection));
            Source = source ?? "ecs:" + map.View.Name;
            _tagged = map.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<TTag>());
        }

        public World World => _map.World;
        public DataSelection Selection { get; }

        /// <summary>Source recorded on selection changes made by this sync.</summary>
        public string Source { get; }

        /// <summary>Selection changes this sync made (entities → selection).</summary>
        public int SelectionWrites { get; private set; }

        /// <summary>Times this sync re-tagged entities (selection → entities).</summary>
        public int TagWrites { get; private set; }

        /// <summary>Exchanges changes between the tags and the selection. Main thread.</summary>
        public void Update()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(EntitySelectionSync<TTag>));
            if (!World.IsCreated) return;
            var em = World.EntityManager;

            long version = Selection.Version;
            bool selectionChanged = version != _seenSelection;
            bool membershipChanged = _map.MembershipVersion != _seenMembership;

            var current = TaggedKeys();
            bool tagsChanged = false;
            if (!selectionChanged)
            {
                foreach (var k in current) if (!_lastTagged.Contains(k)) { tagsChanged = true; break; }
                if (!tagsChanged)
                    foreach (var k in _lastTagged)
                        if (!current.Contains(k) && _map.TryGetEntity(k, out _)) { tagsChanged = true; break; }   // untagged, not destroyed
            }

            if (tagsChanged)
            {
                // entities → selection
                var ids = new List<object>(current);
                if (Selection.Kind == SelectionKind.Point || Selection.Kind == SelectionKind.Graph)
                    foreach (var id in Selection.NodeIds) if (!_map.TryGetEntity(id, out _) && !current.Contains(id)) ids.Add(id);
                Selection.SetIds(ids, Source);
                SelectionWrites++;
                _seenSelection = Selection.Version;
                Remember(current);
            }
            else if (selectionChanged || membershipChanged)
            {
                // selection → entities
                var wanted = SelectedKeys();
                var add = new List<Entity>();
                var remove = new List<Entity>();
                foreach (var k in wanted) if (!current.Contains(k) && _map.TryGetEntity(k, out var e)) add.Add(e);
                foreach (var k in current) if (!wanted.Contains(k) && _map.TryGetEntity(k, out var e)) remove.Add(e);
                if (add.Count > 0) using (var a = new NativeArray<Entity>(add.ToArray(), Allocator.Temp)) em.AddComponent<TTag>(a);
                if (remove.Count > 0) using (var r = new NativeArray<Entity>(remove.ToArray(), Allocator.Temp)) em.RemoveComponent<TTag>(r);
                if (add.Count > 0 || remove.Count > 0) TagWrites++;
                _seenSelection = version;
                var tagged = new HashSet<object>(ValueEqualityComparer.Instance);
                foreach (var k in wanted) if (_map.TryGetEntity(k, out _)) tagged.Add(k);
                Remember(tagged);
            }
            _seenMembership = _map.MembershipVersion;
        }

        private void Remember(HashSet<object> keys)
        {
            _lastTagged.Clear();
            _lastTagged.UnionWith(keys);
        }

        /// <summary>Keys of the synced entities that carry the tag (entities this sync does not know are ignored).</summary>
        private HashSet<object> TaggedKeys()
        {
            var keys = new HashSet<object>(ValueEqualityComparer.Instance);
            using (var entities = _tagged.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++)
                    if (_map.TryGetKey(entities[i], out var k)) keys.Add(k);
            return keys;
        }

        /// <summary>Keys the selection selects among the view's rows.</summary>
        private HashSet<object> SelectedKeys()
        {
            var keys = new HashSet<object>(ValueEqualityComparer.Instance);
            switch (Selection.Kind)
            {
                case SelectionKind.Empty:
                    return keys;
                case SelectionKind.Point:
                case SelectionKind.Graph:
                    foreach (var id in Selection.Ids) keys.Add(id);
                    return keys;
                default:
                    var predicate = Selection.ToPredicate(_map.KeyField);
                    if (predicate == null) return keys;   // no constraint: nothing is singled out
                    var r = _map.Context.Queries.Execute(new FilterNode(_map.View.Definition, predicate));
                    int k = r.Schema.IndexOf(_map.KeyField);
                    if (k >= 0) foreach (var row in r.Rows) if (row[k] != null) keys.Add(row[k]);
                    return keys;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DataCoreEntitySyncSystem.Unregister(this);
            if (World.IsCreated) _tagged.Dispose();
        }
    }
}
