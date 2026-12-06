using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Reactive
{
    /// <summary>
    /// A named, typed value that queries and views depend on (SPEC §4 DataParameter, §8
    /// Parameter Change). Setting it invalidates every view that uses it.
    /// </summary>
    public sealed class DataParameter
    {
        private readonly object _sync = new object();
        private object _value;
        private long _version;
        private readonly List<ParameterChange> _history = new List<ParameterChange>();

        internal DataParameter(DataContext context, string name, DataType type, object initial, string description)
        {
            Context = context;
            Name = name;
            Type = type;
            Description = description;
            _value = Validate(initial);
        }

        public DataContext Context { get; }
        public string Name { get; }
        public DataType Type { get; }
        public string Description { get; }

        /// <summary>Allowed values (empty: any value of <see cref="Type"/>).</summary>
        public IReadOnlyList<object> AllowedValues { get; private set; } = Array.Empty<object>();

        /// <summary>Inclusive bounds for orderable types (<c>null</c>: unbounded).</summary>
        public object Minimum { get; private set; }
        public object Maximum { get; private set; }

        public bool Nullable { get; private set; } = true;

        /// <summary>Increases by one on every change.</summary>
        public long Version { get { lock (_sync) return _version; } }

        private long _stamp = DataStamp.Next();

        /// <summary>Global stamp of the current value (never reused, see <see cref="DataStamp"/>).</summary>
        public long Stamp { get { lock (_sync) return _stamp; } }

        /// <summary>Value, type and stamp read together.</summary>
        internal (object Value, DataType Type, long Stamp) Read() { lock (_sync) return (_value, Type, _stamp); }

        public object Value
        {
            get { lock (_sync) return _value; }
            set => Set(value);
        }

        public T Get<T>() => (T)Value;

        /// <summary>Raised after the value changes (old value, new value).</summary>
        public event Action<DataParameter, ParameterChange> Changed;

        /// <summary>Recent changes with their source, newest last (bounded).</summary>
        public IReadOnlyList<ParameterChange> History { get { lock (_sync) return _history.ToList(); } }

        /// <summary>Sets the value. Equal values are ignored (no version bump, no notification).</summary>
        /// <param name="source">Who changed it (<c>user</c>, <c>agent:…</c>, a component name).</param>
        /// <returns>True if the value changed.</returns>
        public bool Set(object value, string source = null)
        {
            if (value is Streaming.TimeRange tr) value = tr.ToString();
            var normalized = Validate(value);
            ParameterChange change;
            lock (_sync)
            {
                if (ValueEqualityComparer.Instance.Equals(_value, normalized) || (_value == null && normalized == null)) return false;
                var old = _value;
                _value = normalized;
                _version++;
                _stamp = DataStamp.Next();
                change = new ParameterChange(old, normalized, _version, source, DateTimeOffset.UtcNow);
                _history.Add(change);
                if (_history.Count > 64) _history.RemoveAt(0);
            }
            var h = Changed;
            if (h != null)
                foreach (Action<DataParameter, ParameterChange> d in h.GetInvocationList())
                {
                    try { d(this, change); }
                    catch (Exception ex) { DataCoreLog.Exception(ex); }
                }
            return true;
        }

        /// <summary>Restricts the values the parameter accepts (SPEC §7.2 参数验证).</summary>
        /// <remarks>Atomic: if the current value violates the new constraints, nothing changes.</remarks>
        public DataParameter Constrain(IEnumerable<object> allowed = null, object minimum = null, object maximum = null, bool nullable = true)
        {
            if ((minimum != null || maximum != null) && !Type.IsOrderable) throw new ArgumentException($"{Type} values have no order.");
            var newAllowed = allowed?.Select(v => DataValues.Normalize(v, Type, Context.Types)).ToArray() ?? Array.Empty<object>();
            var newMin = minimum == null ? null : DataValues.Normalize(minimum, Type, Context.Types);
            var newMax = maximum == null ? null : DataValues.Normalize(maximum, Type, Context.Types);
            var old = (AllowedValues, Minimum, Maximum, Nullable);
            (AllowedValues, Minimum, Maximum, Nullable) = (newAllowed, newMin, newMax, nullable);
            try { Validate(Value); }
            catch { (AllowedValues, Minimum, Maximum, Nullable) = old; throw; }
            return this;
        }

        private object Validate(object value)
        {
            if (!DataValues.TryNormalize(value, Type, out var v, out var error, Context.Types))
                throw new QueryValidationException($"Parameter '{Name}': {error}");
            if (v == null)
            {
                if (!Nullable) throw new QueryValidationException($"Parameter '{Name}' cannot be empty.");
                return null;
            }
            if (AllowedValues.Count > 0 && !AllowedValues.Contains(v, ValueEqualityComparer.Instance))
                throw new QueryValidationException($"Parameter '{Name}': {DataValues.ToCanonicalString(v)} is not one of the allowed values.");
            if (Minimum != null && DataValues.Compare(v, Minimum) < 0) throw new QueryValidationException($"Parameter '{Name}': below the minimum {DataValues.ToCanonicalString(Minimum)}.");
            if (Maximum != null && DataValues.Compare(v, Maximum) > 0) throw new QueryValidationException($"Parameter '{Name}': above the maximum {DataValues.ToCanonicalString(Maximum)}.");
            return v;
        }

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("name", Name).Set("type", Type.ToJson()).Set("value", DataValues.ToJson(Value, Type, Context.Types));
            o.SetIf("description", Description);
            if (AllowedValues.Count > 0) o.Set("allowed", JsonNode.Array(AllowedValues.Select(a => DataValues.ToJson(a, Type, Context.Types))));
            if (Minimum != null) o.Set("min", DataValues.ToJson(Minimum, Type, Context.Types));
            if (Maximum != null) o.Set("max", DataValues.ToJson(Maximum, Type, Context.Types));
            if (!Nullable) o.Set("nullable", false);
            return o;
        }

        public override string ToString() => $"{Name} = {DataValues.ToCanonicalString(Value) ?? "null"} (v{Version})";
    }

    /// <summary>One change of a <see cref="DataParameter"/>.</summary>
    public sealed class ParameterChange
    {
        internal ParameterChange(object oldValue, object newValue, long version, string source, DateTimeOffset at)
        {
            OldValue = oldValue;
            NewValue = newValue;
            Version = version;
            Source = source;
            At = at;
        }

        public object OldValue { get; }
        public object NewValue { get; }
        public long Version { get; }
        public string Source { get; }
        public DateTimeOffset At { get; }
    }

    /// <summary>The parameters of a context.</summary>
    public sealed class ParameterCollection
    {
        private readonly DataContext _context;
        private readonly Dictionary<string, DataParameter> _items = new Dictionary<string, DataParameter>(StringComparer.Ordinal);

        internal ParameterCollection(DataContext context) { _context = context; }

        /// <summary>Raised after any parameter of the context changes.</summary>
        public event Action<DataParameter> AnyChanged;

        /// <summary>Creates a parameter; its type is inferred from <paramref name="initial"/> unless given.</summary>
        public DataParameter Create(string name, object initial, DataType type = null, string description = null)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A parameter needs a name.", nameof(name));
            if (_context.Selections.TryGet(name, out _)) throw new InvalidOperationException($"'{name}' is already a selection; parameters and selections share one namespace in queries.");
            if (initial is Streaming.TimeRange tr) initial = tr.ToString();   // time ranges are stored as their ISO text
            type ??= initial != null ? LiteralExpr.InferType(initial) : throw new ArgumentException("Give a type for a parameter that starts empty.", nameof(type));
            var p = new DataParameter(_context, name, type, initial, description);
            p.Changed += (x, _) => AnyChanged?.Invoke(x);
            lock (_items)
            {
                if (_items.ContainsKey(name)) throw new InvalidOperationException($"A parameter named '{name}' already exists.");
                _items[name] = p;
            }
            _context.Catalog.Register(new CatalogEntry(ResourceKinds.Parameter, "parameter:" + name, name, p, description,
                metadata: new Dictionary<string, string> { ["type"] = type.ToString() }));
            AnyChanged?.Invoke(p); // a view that referenced a removed parameter of this name must recompute
            return p;
        }

        public bool TryGet(string name, out DataParameter p) { lock (_items) return _items.TryGetValue(name ?? "", out p); }

        public DataParameter this[string name] => TryGet(name, out var p) ? p : throw new ResourceNotFoundException("parameter", name);

        public IReadOnlyList<DataParameter> All { get { lock (_items) return _items.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ToList(); } }

        public bool Remove(string name)
        {
            DataParameter p;
            lock (_items) { if (!_items.TryGetValue(name, out p)) return false; _items.Remove(name); }
            _context.Catalog.Unregister(ResourceKinds.Parameter, "parameter:" + name);
            Removed?.Invoke(name);
            return true;
        }

        /// <summary>Raised after a parameter is removed (dependent views are invalidated).</summary>
        public event Action<string> Removed;
    }
}
