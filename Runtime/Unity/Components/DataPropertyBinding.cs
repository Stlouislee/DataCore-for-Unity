using System;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Maps one field of an entity's row to a Unity property (SPEC §14.3 <c>DataPropertyBinding</c>,
    /// §14.2): position, scale, rotation, material color or float, visibility. The row is found by
    /// the entity id of the <see cref="DataEntityBinding"/> on the same object. All bindings over
    /// one source share one view (SPEC §8.2 Shared Computation).
    /// </summary>
    [RequireComponent(typeof(DataEntityBinding))]
    [AddComponentMenu("DataCore/Data Property Binding")]
    public sealed class DataPropertyBinding : DataCoreBehaviour
    {
        [SerializeField, Tooltip("Dataset or view the value comes from.")] private string source;
        [SerializeField, Tooltip("Field holding the entity id; empty: the source's entity mapping for the entity type.")] private string idField;
        [SerializeField, Tooltip("Field whose value is bound.")] private string valueField;
        [SerializeField, Tooltip("transform.position.y, transform.localScale, renderer.material.color, renderer.material:_Glossiness, gameObject.active, …")] private string targetProperty = "transform.localScale";
        [SerializeField, Tooltip("Object whose property is set; empty: this GameObject.")] private UnityEngine.Object target;
        [SerializeField] private ValueMapping mapping = new ValueMapping();

        private DataView _view;
        private IDisposable _subscription;
        private DataEntityBinding _entity;

        public ValueMapping Mapping => mapping;

        /// <summary>The last value written to the target (after mapping).</summary>
        public object LastApplied { get; private set; }

        public void Configure(string sourceName, string field, string property, ValueMapping valueMapping = null, string entityIdField = null, UnityEngine.Object targetObject = null)
        {
            Detach();
            source = sourceName;
            valueField = field;
            targetProperty = property;
            if (valueMapping != null) mapping = valueMapping;
            idField = entityIdField;
            target = targetObject;
            if (isActiveAndEnabled) Attach();
        }

        private void OnEnable() => Attach();

        // A binding that switches its own GameObject off must keep listening, or it could never switch it on again.
        private void OnDisable() { if (!ControlsOwnActivity) Detach(); }
        private void OnDestroy() => Detach();

        private bool ControlsOwnActivity => targetProperty == "gameObject.active" && (!target || target == gameObject || (target is Component c && c.gameObject == gameObject));
        protected override void OnContextChanged() { Detach(); if (isActiveAndEnabled) Attach(); }

        private void Attach()
        {
            if (_view != null || string.IsNullOrEmpty(source) || string.IsNullOrEmpty(valueField)) return;
            if (WaitForContent(Attach)) return;      // the context's content is loading: bind to complete data, not half of it
            var ctx = Context;
            if (ctx == null) return;
            _entity = GetComponent<DataEntityBinding>();
            _view = SharedView(ctx, source);
            _subscription = _view.Subscribe(Apply, onMainThread: true);
        }

        private void Detach()
        {
            _subscription?.Dispose();
            _subscription = null;
            // The shared view goes away with its last binding (no leak across scenes in an application context).
            if (_view != null && _view.Name.StartsWith("binding:", StringComparison.Ordinal) && _view.SubscriberCount == 0) _view.Dispose();
            _view = null;
        }

        /// <summary>The view all bindings over <paramref name="source"/> share.</summary>
        internal static DataView SharedView(DataContext ctx, string source)
        {
            if (ctx.Views.TryGet(source, out var v)) return v;
            string name = "binding:" + source;
            if (ctx.Views.TryGet(name, out v)) return v;
            try { return ctx.Views.Define(name, AroAro.DataCore.Plan.Query.From(source).Plan); }
            catch (InvalidOperationException) { return ctx.Views[name]; } // defined concurrently
        }

        /// <summary>Applies the current value now (also called on every view update).</summary>
        public void Apply(QueryResult result)
        {
            if (!this || result == null || _entity == null) return;
            var ctx = Context;
            string idf = string.IsNullOrEmpty(idField) ? ctx?.Identity.FieldFor(source, _entity.EntityType) ?? "id" : idField;
            var row = EntityRowIndex.Find(result, idf, _entity.EntityId);
            int f = result.Schema.IndexOf(valueField);
            if (f < 0) { Debug.LogWarning($"[DataCore] '{source}' has no field '{valueField}'.", this); return; }
            var value = mapping.Map(row?[f]);
            var t = target ? target : gameObject;
            var adapter = BindingAdapters.Resolve(ctx, t, targetProperty);
            if (adapter == null) { Debug.LogWarning($"[DataCore] No binding adapter for '{targetProperty}' on {t}.", this); return; }
            adapter.Apply(t, targetProperty, value);
            LastApplied = value;
        }

        /// <summary>Applies the view's current result immediately (e.g. after configuring in code).</summary>
        public void ApplyNow() { if (_view != null) Apply(_view.Result); }
    }
}
