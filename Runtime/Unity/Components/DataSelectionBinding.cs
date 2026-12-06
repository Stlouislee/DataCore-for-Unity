using System;
using AroAro.DataCore.Reactive;
using UnityEngine;
using UnityEngine.Events;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Connects a shared <see cref="DataSelection"/> to scene logic and UI (SPEC §14.3
    /// <c>DataSelectionBinding</c>): events when it changes, and methods UI can call to change it.
    /// </summary>
    [AddComponentMenu("DataCore/Data Selection Binding")]
    public sealed class DataSelectionBinding : DataCoreBehaviour
    {
        [Serializable] public sealed class CountEvent : UnityEvent<int> { }

        [SerializeField] private string selectionName;
        [SerializeField, Tooltip("Entity type when the selection is created here.")] private string entityType;

        public UnityEvent onChanged = new UnityEvent();
        public CountEvent onCount = new CountEvent();

        private DataSelection _selection;

        public DataSelection Selection => _selection;

        public void Bind(string selection, string type = null) { Unfollow(); selectionName = selection; entityType = type ?? entityType; if (isActiveAndEnabled) Follow(); }

        private void OnEnable() => Follow();
        private void OnDisable() => Unfollow();
        protected override void OnContextChanged() { Unfollow(); if (isActiveAndEnabled) Follow(); }

        private void Follow()
        {
            if (_selection != null || string.IsNullOrEmpty(selectionName)) return;
            var ctx = Context;
            if (ctx == null) return;
            _selection = ctx.Selections.TryGet(selectionName, out var s) ? s : ctx.Selections.Create(selectionName, string.IsNullOrEmpty(entityType) ? null : entityType);
            _selection.Changed += OnSelectionChanged;
        }

        private void Unfollow()
        {
            if (_selection != null) _selection.Changed -= OnSelectionChanged;
            _selection = null;
        }

        private void OnSelectionChanged(DataSelection s, SelectionChange c) => DataCoreFrameLoop.Post(Publish);

        private void Publish()
        {
            if (!this || _selection == null) return;
            onChanged.Invoke();
            onCount.Invoke(_selection.Ids.Count);
        }

        private string Source => "ui:" + name;

        public void SelectId(string id) => _selection?.SetIds(new object[] { id }, Source);
        public void ToggleId(string id) => _selection?.Toggle(id, Source);
        public void AddId(string id) => _selection?.Add(id, Source);
        public void Clear() => _selection?.Clear(Source);
    }
}
