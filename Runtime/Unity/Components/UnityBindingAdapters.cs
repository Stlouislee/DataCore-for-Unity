using System;
using System.Collections.Generic;
using System.Globalization;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>The built-in Unity binding adapters (SPEC §20 <c>IDataBindingAdapter</c>): Transform, Renderer/material, GameObject.</summary>
    public static class UnityBindingAdapters
    {
        public static readonly IDataBindingAdapter Transform = new TransformAdapter();
        public static readonly IDataBindingAdapter Renderer = new RendererAdapter();
        public static readonly IDataBindingAdapter GameObjectState = new GameObjectAdapter();

        /// <summary>Registers the built-ins with a context (idempotent).</summary>
        public static void Register(DataContext context)
        {
            BindingAdapters.Register(context, "unity.transform", Transform);
            BindingAdapters.Register(context, "unity.renderer", Renderer);
            BindingAdapters.Register(context, "unity.gameobject", GameObjectState);
        }

        internal static GameObject GameObjectOf(object target) => target switch
        {
            GameObject g => g,
            Component c => c.gameObject,
            _ => null
        };

        internal static float Float(object v) => v == null ? 0f : v is bool b ? (b ? 1f : 0f) : (float)TypeRules.ToDouble(v);

        internal static Color ToColor(object v)
        {
            switch (v)
            {
                case Color c: return c;
                case float[] f when f.Length >= 3: return new Color(f[0], f[1], f[2], f.Length > 3 ? f[3] : 1f);
                case string s when ColorUtility.TryParseHtmlString(s, out var parsed): return parsed;
                case null: return Color.clear;
                default: float x = Float(v); return new Color(x, x, x, 1f);
            }
        }

        private sealed class TransformAdapter : IDataBindingAdapter
        {
            public IReadOnlyList<string> Properties { get; } = new[]
            {
                "transform.position.x", "transform.position.y", "transform.position.z",
                "transform.localPosition.x", "transform.localPosition.y", "transform.localPosition.z",
                "transform.localScale", "transform.localScale.x", "transform.localScale.y", "transform.localScale.z",
                "transform.eulerAngles.x", "transform.eulerAngles.y", "transform.eulerAngles.z"
            };

            public bool CanBind(object target, string property) => GameObjectOf(target) != null && ((IList<string>)Properties).Contains(property);

            public void Apply(object target, string property, object value)
            {
                var t = GameObjectOf(target).transform;
                float x = Float(value);
                switch (property)
                {
                    case "transform.localScale": t.localScale = new Vector3(x, x, x); return;
                    case "transform.position.x": { var p = t.position; p.x = x; t.position = p; return; }
                    case "transform.position.y": { var p = t.position; p.y = x; t.position = p; return; }
                    case "transform.position.z": { var p = t.position; p.z = x; t.position = p; return; }
                    case "transform.localPosition.x": { var p = t.localPosition; p.x = x; t.localPosition = p; return; }
                    case "transform.localPosition.y": { var p = t.localPosition; p.y = x; t.localPosition = p; return; }
                    case "transform.localPosition.z": { var p = t.localPosition; p.z = x; t.localPosition = p; return; }
                    case "transform.localScale.x": { var s = t.localScale; s.x = x; t.localScale = s; return; }
                    case "transform.localScale.y": { var s = t.localScale; s.y = x; t.localScale = s; return; }
                    case "transform.localScale.z": { var s = t.localScale; s.z = x; t.localScale = s; return; }
                    case "transform.eulerAngles.x": { var e = t.eulerAngles; e.x = x; t.eulerAngles = e; return; }
                    case "transform.eulerAngles.y": { var e = t.eulerAngles; e.y = x; t.eulerAngles = e; return; }
                    case "transform.eulerAngles.z": { var e = t.eulerAngles; e.z = x; t.eulerAngles = e; return; }
                }
            }
        }

        /// <summary>Material values go through a MaterialPropertyBlock, so shared materials are not copied.</summary>
        private sealed class RendererAdapter : IDataBindingAdapter
        {
            public IReadOnlyList<string> Properties { get; } = new[] { "renderer.enabled", "renderer.material.color", "renderer.material:<property>" };

            private static UnityEngine.Renderer RendererOf(object target) => target as UnityEngine.Renderer ?? GameObjectOf(target)?.GetComponent<UnityEngine.Renderer>();

            public bool CanBind(object target, string property)
                => RendererOf(target) != null && (property == "renderer.enabled" || property == "renderer.material.color" || property.StartsWith("renderer.material:", StringComparison.Ordinal));

            public void Apply(object target, string property, object value)
            {
                var r = RendererOf(target);
                if (property == "renderer.enabled") { r.enabled = value is bool b ? b : Float(value) != 0; return; }
                var block = new MaterialPropertyBlock();
                r.GetPropertyBlock(block);
                if (property == "renderer.material.color")
                {
                    var c = ToColor(value);
                    var m = r.sharedMaterial;
                    if (m == null || m.HasProperty("_BaseColor")) block.SetColor("_BaseColor", c);
                    if (m == null || m.HasProperty("_Color")) block.SetColor("_Color", c);
                }
                else
                {
                    string prop = property.Substring("renderer.material:".Length);
                    if (value is Color || value is float[] || value is string) block.SetColor(prop, ToColor(value));
                    else block.SetFloat(prop, Float(value));
                }
                r.SetPropertyBlock(block);
            }
        }

        private sealed class GameObjectAdapter : IDataBindingAdapter
        {
            public IReadOnlyList<string> Properties { get; } = new[] { "gameObject.active", "gameObject.name" };

            public bool CanBind(object target, string property) => GameObjectOf(target) != null && (property == "gameObject.active" || property == "gameObject.name");

            public void Apply(object target, string property, object value)
            {
                var g = GameObjectOf(target);
                if (property == "gameObject.name") g.name = Convert.ToString(value, CultureInfo.InvariantCulture);
                else g.SetActive(value is bool b ? b : Float(value) != 0);
            }
        }
    }
}
