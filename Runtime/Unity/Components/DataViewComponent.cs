using System;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using UnityEngine;
using UnityEngine.Events;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// A live view in the scene (SPEC §14.3 <c>DataViewComponent</c>): defines (or attaches to) a
    /// <see cref="DataView"/> and raises events on the main thread when its result changes.
    /// </summary>
    [AddComponentMenu("DataCore/Data View")]
    public sealed class DataViewComponent : DataCoreBehaviour
    {
        [Serializable] public sealed class ResultEvent : UnityEvent<QueryResult> { }
        [Serializable] public sealed class CountEvent : UnityEvent<int> { }

        [SerializeField, Tooltip("View name. An existing view of this name is reused.")] private string viewName;
        [SerializeField, TextArea(3, 12), Tooltip("Query IR (JSON plan). Leave empty to attach to an existing view or set the query from code.")] private string planJson;
        [SerializeField] private RefreshMode refresh = RefreshMode.Auto;
        [SerializeField, Min(0)] private int debounceMilliseconds;

        public ResultEvent onResult = new ResultEvent();
        public CountEvent onRowCount = new CountEvent();

        private DataView _view;
        private bool _ownsView;
        private IDisposable _subscription;

        public string ViewName => string.IsNullOrEmpty(viewName) ? name : viewName;
        public DataView View => _view;
        public QueryResult Result => _view?.Result;

        /// <summary>Raised on the main thread with every new result.</summary>
        public event Action<QueryResult> Updated;

        /// <summary>Sets (or replaces) the query; the view is redefined.</summary>
        public void SetQuery(AroAro.DataCore.Plan.Query query) => SetPlan(query.Plan);

        public void SetPlan(PlanNode plan)
        {
            planJson = plan.ToJsonText();
            Detach();
            if (isActiveAndEnabled) Attach();
        }

        private void OnEnable() => Attach();
        private void OnDisable() => Detach();
        protected override void OnContextChanged() { Detach(); if (isActiveAndEnabled) Attach(); }

        private void Attach()
        {
            if (_view != null) return;
            if (WaitForContent(Attach)) return;      // the context's content is loading: attach to complete data, not half of it
            var ctx = Context;
            if (ctx == null) return;
            if (ctx.Views.TryGet(ViewName, out var existing)) { _view = existing; _ownsView = false; }
            else if (!string.IsNullOrEmpty(planJson))
            {
                var policy = new RefreshPolicy { Mode = refresh, Debounce = TimeSpan.FromMilliseconds(debounceMilliseconds) };
                _view = ctx.Views.Define(ViewName, PlanNode.Parse(planJson), policy);
                _ownsView = true;
            }
            else return;
            _subscription = _view.Subscribe(Deliver, onMainThread: true);
        }

        private void Deliver(QueryResult r)
        {
            if (!this) return;
            onResult.Invoke(r);
            onRowCount.Invoke(r.Count);
            Updated?.Invoke(r);
        }

        private void Detach()
        {
            _subscription?.Dispose();
            _subscription = null;
            // A view others still subscribe to (e.g. another component that attached by name) stays.
            if (_ownsView && _view != null && _view.SubscriberCount == 0) _view.Dispose();
            _view = null;
        }

        /// <summary>Recomputes now.</summary>
        public void Refresh() => _view?.Refresh();
    }
}
