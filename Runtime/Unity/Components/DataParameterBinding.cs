using System;
using System.Globalization;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using UnityEngine;
using UnityEngine.Events;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// Connects a <see cref="DataParameter"/> to UI (SPEC §14.3 <c>DataParameterBinding</c>, uGUI /
    /// UnityEvent adaptation): wire a Slider/Toggle/InputField event to <see cref="SetFloat"/>,
    /// <see cref="SetBool"/> or <see cref="SetString"/>, and the parameter's value back to UI with
    /// the <c>onValue…</c> events. Works with any UI that speaks UnityEvent, without a hard
    /// dependency on uGUI.
    /// </summary>
    [AddComponentMenu("DataCore/Data Parameter Binding")]
    public sealed class DataParameterBinding : DataCoreBehaviour
    {
        [Serializable] public sealed class StringEvent : UnityEvent<string> { }
        [Serializable] public sealed class FloatEvent : UnityEvent<float> { }
        [Serializable] public sealed class BoolEvent : UnityEvent<bool> { }

        [SerializeField] private string parameterName;
        [SerializeField, Tooltip("Create the parameter with this initial value (as text) if it does not exist; empty: it must exist.")] private string createWithValue;

        public StringEvent onValueText = new StringEvent();
        public FloatEvent onValueNumber = new FloatEvent();
        public BoolEvent onValueBool = new BoolEvent();

        private DataParameter _parameter;

        public DataParameter Parameter => _parameter;

        public void Bind(string parameter) { Unfollow(); parameterName = parameter; if (isActiveAndEnabled) Follow(); }

        private void OnEnable() => Follow();
        private void OnDisable() => Unfollow();
        protected override void OnContextChanged() { Unfollow(); if (isActiveAndEnabled) Follow(); }

        private void Follow()
        {
            if (_parameter != null || string.IsNullOrEmpty(parameterName)) return;
            var ctx = Context;
            if (ctx == null) return;
            if (!ctx.Parameters.TryGet(parameterName, out _parameter))
            {
                if (createWithValue == null || createWithValue.Length == 0) return;
                _parameter = ctx.Parameters.Create(parameterName, createWithValue);
            }
            _parameter.Changed += OnChanged;
            Publish();
        }

        private void Unfollow()
        {
            if (_parameter != null) _parameter.Changed -= OnChanged;
            _parameter = null;
        }

        private void OnChanged(DataParameter p, ParameterChange c) => DataCoreFrameLoop.Post(Publish);

        private void Publish()
        {
            if (!this || _parameter == null) return;
            var v = _parameter.Value;
            onValueText.Invoke(DataValues.ToCanonicalString(v) ?? "");
            if (v != null && _parameter.Type.IsNumeric) onValueNumber.Invoke((float)TypeRules.ToDouble(v));
            if (v is bool b) onValueBool.Invoke(b);
        }

        private string Source => "ui:" + name;

        public void SetFloat(float value) => _parameter?.Set(_parameter.Type.IsInteger ? (object)(long)Math.Round(value) : (double)value, Source);
        public void SetInt(int value) => _parameter?.Set((long)value, Source);
        public void SetBool(bool value) => _parameter?.Set(value, Source);
        public void SetString(string value) => _parameter?.Set(value == null ? null : DataValues.Cast(value, _parameter.Type), Source);
    }
}
