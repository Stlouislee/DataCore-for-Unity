using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Reactive
{
    /// <summary>
    /// Writes a data value to a property of an engine object (SPEC §20 <c>IDataBindingAdapter</c>,
    /// §14.2). Adapters only set properties; they never render (SPEC §14.2 只提供身份与绑定).
    /// Register them with <c>context.Extensions</c> at <see cref="ExtensionPoints.Binding"/>.
    /// </summary>
    public interface IDataBindingAdapter
    {
        /// <summary>Property paths this adapter handles, e.g. <c>transform.position.y</c>.</summary>
        IReadOnlyList<string> Properties { get; }

        bool CanBind(object target, string property);

        /// <summary>Sets the property. <paramref name="value"/> is already mapped (number, color, bool, …).</summary>
        void Apply(object target, string property, object value);
    }

    /// <summary>Finds the adapter for a target and property among a context's registered adapters.</summary>
    public static class BindingAdapters
    {
        public static void Register(DataContext context, string name, IDataBindingAdapter adapter, string version = "1.0.0")
        {
            if (context.Extensions.For(ExtensionPoints.Binding).Any(e => e.Instance == adapter)) return;
            context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Binding, name, version, "Binding adapter for " + string.Join(", ", adapter.Properties),
                capabilities: adapter.Properties), adapter);
        }

        public static IDataBindingAdapter Resolve(DataContext context, object target, string property)
            => context.Extensions.For(ExtensionPoints.Binding).Select(e => e.Instance).OfType<IDataBindingAdapter>()
                .LastOrDefault(a => a.CanBind(target, property)); // later registrations override built-ins
    }

    /// <summary>How a field value becomes a property value (SPEC §14.2 数据字段映射).</summary>
    public enum MappingKind
    {
        /// <summary>The value unchanged.</summary>
        Direct,
        /// <summary>Linear from [InputMin, InputMax] to [OutputMin, OutputMax], clamped.</summary>
        Linear,
        /// <summary>A gradient between <see cref="ValueMapping.ColorLow"/> and <see cref="ValueMapping.ColorHigh"/>; the value is an RGBA float[4].</summary>
        Gradient,
        /// <summary>Category → output value via <see cref="ValueMapping.Categories"/>.</summary>
        Categorical,
        /// <summary>True when the value is present and truthy (non-zero, non-empty, true).</summary>
        Presence
    }

    /// <summary>Maps a data value to what a binding target expects. Pure and engine-free.</summary>
    [Serializable]
    public sealed class ValueMapping
    {
        public MappingKind Kind = MappingKind.Direct;
        public double InputMin;
        public double InputMax = 1;
        public double OutputMin;
        public double OutputMax = 1;
        public float[] ColorLow = { 0, 0, 1, 1 };
        public float[] ColorHigh = { 1, 0, 0, 1 };

        /// <summary>For <see cref="MappingKind.Categorical"/>: category (canonical string) → value.</summary>
        public Dictionary<string, object> Categories = new Dictionary<string, object>(StringComparer.Ordinal);

        /// <summary>Returned for missing values and unknown categories.</summary>
        public object Fallback;

        public object Map(object value)
        {
            if (Kind == MappingKind.Presence) return Truthy(value);
            if (value == null) return Fallback;
            switch (Kind)
            {
                case MappingKind.Linear: return OutputMin + Fraction(value) * (OutputMax - OutputMin);
                case MappingKind.Gradient:
                    float t = (float)Fraction(value);
                    return Enumerable.Range(0, 4).Select(i => ColorLow[i] + t * (ColorHigh[i] - ColorLow[i])).ToArray();
                case MappingKind.Categorical:
                    return Categories.TryGetValue(DataValues.ToCanonicalString(value), out var v) ? v : Fallback;
                default: return value;
            }
        }

        private double Fraction(object value)
        {
            double x = TypeRules.ToDouble(value);
            if (InputMax == InputMin) return 0;
            double f = (x - InputMin) / (InputMax - InputMin);
            return f < 0 ? 0 : f > 1 ? 1 : f;
        }

        private static bool Truthy(object v)
        {
            switch (v)
            {
                case null: return false;
                case bool b: return b;
                case string s: return s.Length > 0;
                case sbyte _: case byte _: case short _: case ushort _: case int _: case uint _: case long _: case ulong _: case float _: case double _: case decimal _:
                    return TypeRules.ToDouble(v) != 0;
                default: return true;
            }
        }
    }

    /// <summary>
    /// Fast lookup of the row for an entity id in a query result, cached per result. Many
    /// bindings over one shared view each find their row without scanning (SPEC §18).
    /// </summary>
    public static class EntityRowIndex
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<QueryResult, Dictionary<string, Dictionary<string, object[]>>> Cache
            = new System.Runtime.CompilerServices.ConditionalWeakTable<QueryResult, Dictionary<string, Dictionary<string, object[]>>>();

        /// <summary>The row whose <paramref name="field"/> equals <paramref name="id"/> (compared by canonical string), or null.</summary>
        public static object[] Find(QueryResult result, string field, object id)
        {
            if (result == null || id == null) return null;
            var byField = Cache.GetOrCreateValue(result);
            Dictionary<string, object[]> index;
            lock (byField)
            {
                if (!byField.TryGetValue(field, out index))
                {
                    int f = result.Schema.IndexOf(field);
                    if (f < 0) throw new KeyNotFoundException($"No field '{field}'.");
                    index = new Dictionary<string, object[]>(StringComparer.Ordinal);
                    foreach (var row in result.Rows)
                    {
                        var key = DataValues.ToCanonicalString(row[f]);
                        if (key != null && !index.ContainsKey(key)) index[key] = row;
                    }
                    byField[field] = index;
                }
            }
            return index.TryGetValue(DataValues.ToCanonicalString(id), out var r) ? r : null;
        }
    }
}
