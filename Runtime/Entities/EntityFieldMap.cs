using System;
using System.Collections.Generic;
using System.Globalization;
using AroAro.DataCore.Model;
using Unity.Entities;

namespace AroAro.DataCore.Ecs
{
    /// <summary>Writes one value into a component (a typed setter: no reflection when rows are applied).</summary>
    public delegate void ComponentSetter<TComponent, in TValue>(ref TComponent component, TValue value) where TComponent : unmanaged;

    /// <summary>
    /// How the fields of a view's rows become the fields of an <see cref="IComponentData"/> (SPEC §14.3 ECS):
    /// one typed setter per field, applied to a copy of <see cref="Template"/>.
    /// <code>
    /// var map = new EntityFieldMap&lt;Machine&gt;()
    ///     .Float("temperature", (ref Machine m, float v) => m.Temperature = v)
    ///     .Int("line", (ref Machine m, int v) => m.Line = v);
    /// </code>
    /// A null value leaves the template's value. Numbers convert between numeric types; booleans read
    /// non-zero numbers as true.
    /// </summary>
    public sealed class EntityFieldMap<TComponent> where TComponent : unmanaged, IComponentData
    {
        internal delegate void RowWriter(ref TComponent component, object[] row);

        private readonly List<(string Field, Func<int, RowWriter> Make)> _fields = new List<(string, Func<int, RowWriter>)>();

        /// <summary>Starting value of every component before the mapped fields are written.</summary>
        public TComponent Template { get; set; }

        /// <summary>Mapped field names, in mapping order.</summary>
        public IReadOnlyList<string> Fields
        {
            get { var a = new string[_fields.Count]; for (int i = 0; i < a.Length; i++) a[i] = _fields[i].Field; return a; }
        }

        public EntityFieldMap<TComponent> Float(string field, ComponentSetter<TComponent, float> set)
            => Add(field, set, i => (ref TComponent c, object[] r) => { var v = r[i]; if (v != null) set(ref c, (float)ToDouble(v)); });

        public EntityFieldMap<TComponent> Double(string field, ComponentSetter<TComponent, double> set)
            => Add(field, set, i => (ref TComponent c, object[] r) => { var v = r[i]; if (v != null) set(ref c, ToDouble(v)); });

        public EntityFieldMap<TComponent> Int(string field, ComponentSetter<TComponent, int> set)
            => Add(field, set, i => (ref TComponent c, object[] r) => { var v = r[i]; if (v != null) set(ref c, (int)ToLong(v)); });

        public EntityFieldMap<TComponent> Long(string field, ComponentSetter<TComponent, long> set)
            => Add(field, set, i => (ref TComponent c, object[] r) => { var v = r[i]; if (v != null) set(ref c, ToLong(v)); });

        public EntityFieldMap<TComponent> Bool(string field, ComponentSetter<TComponent, bool> set)
            => Add(field, set, i => (ref TComponent c, object[] r) => { var v = r[i]; if (v != null) set(ref c, ToBool(v)); });

        private EntityFieldMap<TComponent> Add(string field, Delegate set, Func<int, RowWriter> make)
        {
            if (string.IsNullOrEmpty(field)) throw new ArgumentException("A mapping needs a field name.", nameof(field));
            if (set == null) throw new ArgumentNullException(nameof(set));
            _fields.Add((field, make));
            return this;
        }

        /// <summary>Resolves field positions once per schema; the writers index the row directly.</summary>
        internal RowWriter[] Bind(Schema schema)
        {
            var writers = new RowWriter[_fields.Count];
            for (int f = 0; f < writers.Length; f++)
            {
                int i = schema.IndexOf(_fields[f].Field);
                if (i < 0) throw new KeyNotFoundException($"The view has no field '{_fields[f].Field}' to map into {typeof(TComponent).Name}.");
                writers[f] = _fields[f].Make(i);
            }
            return writers;
        }

        internal TComponent Build(RowWriter[] writers, object[] row)
        {
            var c = Template;
            for (int f = 0; f < writers.Length; f++) writers[f](ref c, row);
            return c;
        }

        private static double ToDouble(object v)
        {
            switch (v)
            {
                case double d: return d;
                case float f: return f;
                case long l: return l;
                case int i: return i;
                case decimal m: return (double)m;
                case bool b: return b ? 1 : 0;
                case string s: return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 0;
                default: try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException) { return 0; }
            }
        }

        private static long ToLong(object v)
        {
            switch (v)
            {
                case long l: return l;
                case int i: return i;
                case double d: return (long)d;
                case float f: return (long)f;
                case decimal m: return (long)m;
                case bool b: return b ? 1 : 0;
                case string s: return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0;
                default: try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException) { return 0; }
            }
        }

        private static bool ToBool(object v)
        {
            switch (v)
            {
                case bool b: return b;
                case string s: return bool.TryParse(s, out var p) && p;
                default: return ToDouble(v) != 0;
            }
        }
    }
}
