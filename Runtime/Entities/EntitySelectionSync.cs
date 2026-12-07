using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <see cref="DataSelection"/> in agreement (SPEC §14.3 ECS).
    /// <list type="bullet">
    /// <item>Selection → entities: the entities of the selected rows get <typeparamref name="TTag"/>, the
    /// others lose it. Point and graph selections select by id (graph: node ids); predicate, range and
    /// composite selections are evaluated over the view's current result rows.</item>
    /// <item>Entities → selection: when systems add or remove <typeparamref name="TTag"/>, a point (or
    /// empty) selection becomes the tagged keys and a graph selection gets them as its node ids (edge
    /// ids kept); ids the selection holds for rows without an entity are kept. Predicate, range and
    /// composite selections are not turned into id lists: they stay authoritative and the tags are put
    /// back to match them.</item>
    /// </list>
    /// Each side remembers what it last wrote (tags per entity), so a change made by this sync is never
    /// read back as a new one (no feedback loop), and an entity re-created for the same row is tagged
    /// again rather than read as un-selected. If both sides changed since the last update, the selection
    /// wins. Call <see cref="Update"/> on the main thread after the view sync's update.
    /// </summary>
    public sealed class EntitySelectionSync<TTag> : IEntitySync where TTag : unmanaged, IComponentData
    {
        private readonly IEntityKeyMap _map;
        private readonly EntityQuery _tagged;
        private readonly Dictionary<object, Entity> _lastTagged = new Dictionary<object, Entity>(ValueEqualityComparer.Instance);
        private long _seenSelection = -1;
        private long _seenMembership = -1;
        private long _seenContent = -1;

        public EntitySelectionSync(IEntityKeyMap map, DataSelection selection, string source = null)
        {
            _map = map ?? throw new ArgumentNullException(nameof(map));
            Selection = selection ?? throw new ArgumentNullException(nameof(selection));
            Source = source ?? "ecs:" + map.View.Name;
            _tagged = map.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<TTag>());
        }

        public World World => _map.World;
        public DataSelection Selection { get; }
        public bool IsDisposed { get; private set; }

        /// <summary>Source recorded on selection changes made by this sync.</summary>
        public string Source { get; }

        /// <summary>Selection changes this sync made (entities → selection).</summary>
        public int SelectionWrites { get; private set; }

        /// <summary>Times this sync re-tagged entities (selection → entities).</summary>
        public int TagWrites { get; private set; }

        /// <summary>Times a predicate, range or composite selection was evaluated over the view's rows.</summary>
        public int Evaluations { get; private set; }

        private bool ById(SelectionKind k) => k == SelectionKind.Empty || k == SelectionKind.Point || k == SelectionKind.Graph;

        /// <summary>Exchanges changes between the tags and the selection. Main thread.</summary>
        public void Update()
        {
            if (IsDisposed) throw new ObjectDisposedException(nameof(EntitySelectionSync<TTag>));
            if (!World.IsCreated) return;
            var em = World.EntityManager;

            long version = Selection.Version;
            var kind = Selection.Kind;
            bool selectionChanged = version != _seenSelection;
            bool membershipChanged = _map.MembershipVersion != _seenMembership;
            bool contentChanged = _map.ContentVersion != _seenContent;

            var current = TaggedKeys(em);
            bool tagsChanged = false;
            if (!selectionChanged)
            {
                foreach (var k in current.Keys) if (!_lastTagged.ContainsKey(k)) { tagsChanged = true; break; }
                if (!tagsChanged)
                    foreach (var kv in _lastTagged)
                        // un-tagged by a system: the same entity still exists without the tag (a destroyed or re-created entity is not an un-selection)
                        if (!current.ContainsKey(kv.Key) && _map.TryGetEntity(kv.Key, out var e) && e == kv.Value && em.Exists(e)) { tagsChanged = true; break; }
            }

            if (tagsChanged && ById(kind))
            {
                // entities → selection, keeping the kind
                var ids = new List<object>(current.Keys);
                foreach (var id in Selection.NodeIds) if (!_map.TryGetEntity(id, out _) && !current.ContainsKey(id)) ids.Add(id);
                if (kind == SelectionKind.Graph) Selection.SetGraph(ids, Selection.EdgeIds, Source);
                else Selection.SetIds(ids, Source);
                SelectionWrites++;
                _seenSelection = Selection.Version;
                Remember(current);
            }
            else if (tagsChanged || selectionChanged || membershipChanged || (contentChanged && !ById(kind)))
            {
                // selection → entities (also puts back tags changed on a predicate, range or composite selection)
                var wanted = SelectedKeys(kind);
                var add = new List<Entity>();
                var remove = new List<Entity>();
                var tagged = new Dictionary<object, Entity>(ValueEqualityComparer.Instance);
                foreach (var k in wanted)
                {
                    if (!_map.TryGetEntity(k, out var e) || !em.Exists(e)) continue;
                    tagged[k] = e;
                    if (!current.ContainsKey(k)) add.Add(e);
                }
                foreach (var kv in current) if (!wanted.Contains(kv.Key)) remove.Add(kv.Value);
                if (add.Count > 0) using (var a = new NativeArray<Entity>(add.ToArray(), Allocator.Temp)) em.AddComponent<TTag>(a);
                if (remove.Count > 0) using (var r = new NativeArray<Entity>(remove.ToArray(), Allocator.Temp)) em.RemoveComponent<TTag>(r);
                if (add.Count > 0 || remove.Count > 0) TagWrites++;
                _seenSelection = version;
                Remember(tagged);
            }
            _seenMembership = _map.MembershipVersion;
            _seenContent = _map.ContentVersion;
        }

        private void Remember(Dictionary<object, Entity> tagged)
        {
            _lastTagged.Clear();
            foreach (var kv in tagged) _lastTagged[kv.Key] = kv.Value;
        }

        /// <summary>Keys of the synced entities that carry the tag (other entities, or stale ones of a key, are ignored).</summary>
        private Dictionary<object, Entity> TaggedKeys(EntityManager em)
        {
            var keys = new Dictionary<object, Entity>(ValueEqualityComparer.Instance);
            using (var entities = _tagged.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++)
                    if (_map.TryGetKey(entities[i], out var k) && _map.TryGetEntity(k, out var e) && e == entities[i]) keys[k] = e;
            return keys;
        }

        /// <summary>Keys the selection selects among the view's rows.</summary>
        private HashSet<object> SelectedKeys(SelectionKind kind)
        {
            var keys = new HashSet<object>(ValueEqualityComparer.Instance);
            switch (kind)
            {
                case SelectionKind.Empty:
                    return keys;
                case SelectionKind.Point:
                case SelectionKind.Graph:
                    foreach (var id in Selection.NodeIds) keys.Add(id);   // edge ids are not rows of the view
                    return keys;
                default:
                    var predicate = Selection.ToPredicate(_map.KeyField);
                    if (predicate == null) return keys;   // no constraint: nothing is singled out
                    var result = _map.View.Result;
                    if (result == null || result.Count == 0) return keys;
                    // filter the rows the view already has instead of running its plan again
                    var r = _map.Context.Queries.Execute(new FilterNode(new ValuesNode(result.Schema, result.Rows), predicate));
                    Evaluations++;
                    int k = r.Schema.IndexOf(_map.KeyField);
                    if (k >= 0) foreach (var row in r.Rows) if (row[k] != null) keys.Add(row[k]);
                    return keys;
            }
        }

        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            DataCoreEntitySyncSystem.Unregister(this);
            if (World.IsCreated) _tagged.Dispose();
        }
    }
}
