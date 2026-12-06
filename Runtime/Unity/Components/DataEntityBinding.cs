using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Reactive;
using UnityEngine;
using UnityEngine.Events;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Gives a GameObject a stable data identity (SPEC §14.3 <c>DataEntityBinding</c>, §9.2): an
    /// entity type and id. Picking the object can drive a shared selection (scene → data,
    /// SPEC §14.2 反向映射), and the object learns when the selection includes it (data → scene).
    /// DataCore only provides identity and state; how a selected object looks is the app's choice.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("DataCore/Data Entity Binding")]
    public sealed class DataEntityBinding : DataCoreBehaviour
    {
        [Serializable] public sealed class SelectedEvent : UnityEvent<bool> { }

        private static readonly Dictionary<(string, string), List<DataEntityBinding>> Registry = new Dictionary<(string, string), List<DataEntityBinding>>();

        [SerializeField, Tooltip("Entity type, e.g. machine (SPEC §9.2).")] private string entityType;
        [SerializeField, Tooltip("Stable id of the entity.")] private string entityId;
        [SerializeField, Tooltip("Selection this object follows and drives; empty for none.")] private string selectionName;

        public SelectedEvent onSelectedChanged = new SelectedEvent();

        private DataSelection _selection;
        private bool _selected;
        private bool _registered;

        public string EntityType => entityType;
        public string EntityId => entityId;
        public string SelectionName => selectionName;
        public bool IsSelected => _selected;

        public void Bind(string type, string id, string selection = null)
        {
            Unfollow();
            Unregister();
            _selected = false;
            entityType = type;
            entityId = id;
            if (selection != null) selectionName = selection;
            if (isActiveAndEnabled) { RegisterSelf(); Follow(); }
        }

        /// <summary>All live bindings of an entity (several objects may show one entity).</summary>
        public static IReadOnlyList<DataEntityBinding> Find(string entityType, object id)
            => Registry.TryGetValue((entityType ?? "", DataValues.ToCanonicalString(id) ?? ""), out var l) ? l.ToList() : (IReadOnlyList<DataEntityBinding>)Array.Empty<DataEntityBinding>();

        /// <summary>The binding of a picked object (e.g. a raycast hit on a child collider), or null.</summary>
        public static DataEntityBinding Of(GameObject picked) => picked ? picked.GetComponentInParent<DataEntityBinding>() : null;

        /// <summary>Scene → data: makes this entity the selection (or toggles it when additive).</summary>
        public void Select(bool additive = false)
        {
            var s = SelectionOrThrow();
            if (additive) s.Toggle(entityId, "scene:" + name);
            else s.SetIds(new object[] { entityId }, "scene:" + name);
        }

        public void Deselect() => SelectionOrThrow().Remove(entityId, "scene:" + name);

        private DataSelection SelectionOrThrow()
        {
            if (string.IsNullOrEmpty(selectionName)) throw new InvalidOperationException($"'{name}' has no selection to drive.");
            var ctx = RequireContext();
            return ctx.Selections.TryGet(selectionName, out var s) ? s : ctx.Selections.Create(selectionName, entityType);
        }

        private void OnEnable() { RegisterSelf(); Follow(); }
        private void OnDisable() { Unfollow(); Unregister(); }
        protected override void OnContextChanged() { Unfollow(); if (isActiveAndEnabled) Follow(); }

        private void RegisterSelf()
        {
            if (_registered || string.IsNullOrEmpty(entityId)) return;
            var key = (entityType ?? "", entityId);
            if (!Registry.TryGetValue(key, out var l)) Registry[key] = l = new List<DataEntityBinding>();
            l.Add(this);
            _registered = true;
        }

        private void Unregister()
        {
            if (!_registered) return;
            var key = (entityType ?? "", entityId);
            if (Registry.TryGetValue(key, out var l)) { l.Remove(this); if (l.Count == 0) Registry.Remove(key); }
            _registered = false;
        }

        private void Follow()
        {
            if (_selection != null || string.IsNullOrEmpty(selectionName)) return;
            var ctx = Context;
            if (ctx == null) return;
            _selection = ctx.Selections.TryGet(selectionName, out var s) ? s : ctx.Selections.Create(selectionName, entityType);
            _selection.Changed += OnSelectionChanged;
            Apply();
        }

        private void Unfollow()
        {
            if (_selection != null) _selection.Changed -= OnSelectionChanged;
            _selection = null;
        }

        // Selections change on any thread; the scene is updated on the main thread.
        private void OnSelectionChanged(DataSelection s, SelectionChange c) => DataCoreFrameLoop.Post(Apply);

        private void Apply()
        {
            if (!this || _selection == null) return;
            bool now = _selection.Ids.Any(i => DataValues.ToCanonicalString(i) == entityId);
            if (now == _selected) return;
            _selected = now;
            onSelectedChanged.Invoke(now);
        }
    }
}
