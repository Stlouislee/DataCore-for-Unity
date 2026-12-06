#if UNITY_2023_2_OR_NEWER && DATACORE_UITOOLKIT
using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using Unity.Properties;
using UnityEngine.UIElements;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// A view as a UI Toolkit runtime data source (SPEC §14.3 UI Toolkit 适配). It uses Unity's own
    /// binding system: properties are <c>[CreateProperty]</c>, the view's output version is the
    /// view hash (<see cref="IDataSourceViewHashProvider"/>) so UI updates only when the data
    /// changed, and changes are announced through <see cref="INotifyBindablePropertyChanged"/>.
    /// DataCore does not run a binding engine of its own.
    /// </summary>
    public sealed class DataViewSource : IDataSourceViewHashProvider, INotifyBindablePropertyChanged, IDisposable
    {
        private readonly DataView _view;
        private readonly IDisposable _subscription;
        private QueryResult _result;

        public DataViewSource(DataView view)
        {
            _view = view ?? throw new ArgumentNullException(nameof(view));
            _result = view.Computation.Result;
            _subscription = view.SubscribeUpdates(u => { _result = u.Result; Version = u.OutputVersion; State = u.State.ToString(); Raise(); }, onMainThread: true);
        }

        public event EventHandler<BindablePropertyChangedEventArgs> propertyChanged;

        [CreateProperty] public long Version { get; private set; }
        [CreateProperty] public string State { get; private set; } = "Unloaded";
        [CreateProperty] public int Count => _result?.Count ?? 0;

        /// <summary>Rows as field → value dictionaries (for ListView/MultiColumnListView itemsSource).</summary>
        [CreateProperty] public List<Dictionary<string, object>> Rows => _result?.ToDictionaries().ToList() ?? new List<Dictionary<string, object>>();

        /// <summary>A field of the first row (handy for single-value views such as a KPI).</summary>
        public object Scalar(string field) => _result != null && _result.Count > 0 ? _result[0, field] : null;

        public long GetViewHashCode() => Version;

        private void Raise()
        {
            foreach (var p in new[] { nameof(Version), nameof(State), nameof(Count), nameof(Rows) })
                propertyChanged?.Invoke(this, new BindablePropertyChangedEventArgs(p));
        }

        public void Dispose() => _subscription.Dispose();
    }

    /// <summary>A parameter as a two-way UI Toolkit data source: bind a field's value to <see cref="Value"/>.</summary>
    public sealed class DataParameterSource : IDataSourceViewHashProvider, INotifyBindablePropertyChanged, IDisposable
    {
        private readonly DataParameter _parameter;

        public DataParameterSource(DataParameter parameter)
        {
            _parameter = parameter ?? throw new ArgumentNullException(nameof(parameter));
            _parameter.Changed += OnChanged;
        }

        public event EventHandler<BindablePropertyChangedEventArgs> propertyChanged;

        /// <summary>The value as text; setting it parses with the parameter's type.</summary>
        [CreateProperty]
        public string Value
        {
            get => DataValues.ToCanonicalString(_parameter.Value) ?? "";
            set => _parameter.Set(string.IsNullOrEmpty(value) && _parameter.Nullable ? null : DataValues.Cast(value, _parameter.Type), "ui-toolkit");
        }

        [CreateProperty]
        public float Number
        {
            get => _parameter.Value == null ? 0f : (float)TypeRules.ToDouble(_parameter.Value);
            set => _parameter.Set(_parameter.Type.IsInteger ? (object)(long)Math.Round(value) : (double)value, "ui-toolkit");
        }

        public long GetViewHashCode() => _parameter.Version;

        private void OnChanged(DataParameter p, ParameterChange c)
            => DataCoreFrameLoop.Post(() => { propertyChanged?.Invoke(this, new BindablePropertyChangedEventArgs(nameof(Value))); propertyChanged?.Invoke(this, new BindablePropertyChangedEventArgs(nameof(Number))); });

        public void Dispose() => _parameter.Changed -= OnChanged;
    }
}
#endif
