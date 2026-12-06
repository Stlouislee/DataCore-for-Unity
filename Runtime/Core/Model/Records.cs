using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// Stable identity of a record within a dataset (SPEC §5.4): the primary-key values, or a
    /// generated sequence number when the schema declares no key. Never a position.
    /// </summary>
    public readonly struct RowKey : IEquatable<RowKey>, IComparable<RowKey>
    {
        private readonly object[] _parts;

        public RowKey(params object[] parts)
        {
            if (parts == null || parts.Length == 0) throw new ArgumentException("A row key needs at least one part.", nameof(parts));
            if (parts.Any(p => p == null)) throw new ArgumentException("Row key parts cannot be missing.", nameof(parts));
            _parts = parts;
        }

        public IReadOnlyList<object> Parts => _parts ?? Array.Empty<object>();

        public bool IsEmpty => _parts == null;

        /// <summary>The single part of a one-field key.</summary>
        public object Value => _parts != null && _parts.Length == 1 ? _parts[0] : throw new InvalidOperationException("Not a single-part key.");

        public bool Equals(RowKey other)
        {
            if (_parts == null || other._parts == null) return _parts == other._parts;
            if (_parts.Length != other._parts.Length) return false;
            for (int i = 0; i < _parts.Length; i++)
                if (!ValueEqualityComparer.Instance.Equals(_parts[i], other._parts[i])) return false;
            return true;
        }

        public override bool Equals(object obj) => obj is RowKey k && Equals(k);

        public override int GetHashCode()
        {
            if (_parts == null) return 0;
            unchecked
            {
                int h = 17;
                foreach (var p in _parts) h = h * 31 + ValueEqualityComparer.Instance.GetHashCode(p);
                return h;
            }
        }

        public int CompareTo(RowKey other)
        {
            var a = Parts; var b = other.Parts;
            for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
            {
                int c = DataValues.Compare(a[i], b[i]);
                if (c != 0) return c;
            }
            return a.Count.CompareTo(b.Count);
        }

        /// <summary>Deterministic text form, used as the storage identity of the record.</summary>
        public string ToStorageString()
            => _parts.Length == 1 && _parts[0] is string s0 ? "s:" + s0
             : _parts.Length == 1 && _parts[0] is long l0 ? "n:" + l0.ToString(System.Globalization.CultureInfo.InvariantCulture)
             : "j:" + JsonNode.Array(_parts.Select(p => JsonNode.From(DataValues.ToCanonicalString(p)))).ToString();

        public override string ToString() => _parts == null ? "(none)" : string.Join("|", _parts.Select(DataValues.ToCanonicalString));

        public static bool operator ==(RowKey a, RowKey b) => a.Equals(b);
        public static bool operator !=(RowKey a, RowKey b) => !a.Equals(b);
    }

    /// <summary>
    /// An immutable record: normalized values laid out by a <see cref="Schema"/>, readable by
    /// field name. Records handed out by DataCore never change; writes create new records.
    /// </summary>
    public sealed class DataRecord : IReadOnlyDictionary<string, object>
    {
        private readonly object[] _values;

        internal DataRecord(Schema schema, RowKey key, object[] values)
        {
            Schema = schema;
            Key = key;
            _values = values;
        }

        public Schema Schema { get; }

        /// <summary>The record's stable identity.</summary>
        public RowKey Key { get; }

        public object this[string field]
        {
            get
            {
                int i = Schema.IndexOf(field);
                if (i < 0) throw new KeyNotFoundException($"No field '{field}'.");
                return _values[i];
            }
        }

        public object this[int index] => _values[index];

        public T Get<T>(string field) => (T)this[field];

        public IEnumerable<string> Keys => Schema.Fields.Select(f => f.Name);
        public IEnumerable<object> Values => _values;
        public int Count => _values.Length;
        public bool ContainsKey(string key) => Schema.Contains(key);

        public bool TryGetValue(string key, out object value)
        {
            int i = Schema.IndexOf(key);
            value = i >= 0 ? _values[i] : null;
            return i >= 0;
        }

        public IEnumerator<KeyValuePair<string, object>> GetEnumerator()
        {
            for (int i = 0; i < _values.Length; i++)
                yield return new KeyValuePair<string, object>(Schema.Fields[i].Name, _values[i]);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        internal object[] CopyValues() => (object[])_values.Clone();

        /// <summary>Values as a plain dictionary (a copy).</summary>
        public Dictionary<string, object> ToDictionary() => this.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

        public bool ContentEquals(DataRecord other)
        {
            if (other == null || other._values.Length != _values.Length) return false;
            for (int i = 0; i < _values.Length; i++)
                if (!ValueEqualityComparer.Instance.Equals(_values[i], other._values[i])) return false;
            return true;
        }

        public override string ToString() => "{" + string.Join(", ", this.Select(p => $"{p.Key}={DataValues.ToCanonicalString(p.Value) ?? "null"}")) + "}";
    }
}
