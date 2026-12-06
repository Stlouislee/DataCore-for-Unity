using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AroAro.DataCore.Model
{
    /// <summary>Builds validated records from caller input.</summary>
    internal static class RecordFactory
    {
        /// <summary>
        /// Normalizes <paramref name="input"/> against <paramref name="schema"/>: fills defaults,
        /// converts values losslessly, and enforces nullability. Unknown fields are rejected.
        /// When <paramref name="existing"/> is given, omitted fields keep their current values (patch).
        /// </summary>
        public static object[] BuildValues(string dataset, Schema schema, IReadOnlyDictionary<string, object> input,
            DataRecord existing, TypeResolver types)
        {
            foreach (var name in input.Keys)
                if (!schema.Contains(name))
                    throw new ConstraintViolationException(dataset, name, "is not a field of the schema.");

            var values = existing?.CopyValues() ?? new object[schema.Fields.Count];
            for (int i = 0; i < schema.Fields.Count; i++)
            {
                var f = schema.Fields[i];
                if (input.TryGetValue(f.Name, out var raw))
                {
                    if (!DataValues.TryNormalize(raw, f.Type, out var v, out var error, types))
                        throw new ConstraintViolationException(dataset, f.Name, error);
                    values[i] = v;
                }
                else if (existing == null && f.HasDefault)
                {
                    values[i] = f.DefaultValue;
                }
                if (values[i] == null && !f.Nullable)
                    throw new ConstraintViolationException(dataset, f.Name, "is required (not nullable).");
            }
            return values;
        }

        /// <summary>Key of a record: its primary-key values, or the generated key it was stored under.</summary>
        public static RowKey KeyFor(Schema schema, string storedKey, object[] values)
        {
            if (schema.HasPrimaryKey) return KeyFromValues(schema, values);
            if (storedKey != null && storedKey.StartsWith("n:", StringComparison.Ordinal)
                && long.TryParse(storedKey.Substring(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n))
                return new RowKey(n);
            throw new FormatException($"Stored record key '{storedKey}' is not a generated key.");
        }

        public static RowKey KeyFromValues(Schema schema, object[] values)
        {
            var parts = new object[schema.PrimaryKey.Count];
            for (int i = 0; i < parts.Length; i++) parts[i] = values[schema.IndexOf(schema.PrimaryKey[i])];
            return new RowKey(parts);
        }

        /// <summary>Normalizes caller-supplied key parts to the key fields' types.</summary>
        public static RowKey NormalizeKey(Schema schema, object[] parts, TypeResolver types)
        {
            if (!schema.HasPrimaryKey)
            {
                if (parts.Length == 1 && parts[0] is RowKey rk) return rk;
                if (parts.Length == 1 && DataValues.TryNormalize(parts[0], DataType.Int64, out var n, out _) && n != null) return new RowKey(n);
                throw new ArgumentException("This dataset has no primary key; address records by their generated key (RowKey or long).");
            }
            if (parts.Length == 1 && parts[0] is RowKey key) return key;
            if (parts.Length != schema.PrimaryKey.Count)
                throw new ArgumentException($"The key has {schema.PrimaryKey.Count} part(s): {string.Join(", ", schema.PrimaryKey)}.");
            var normalized = new object[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                var f = schema[schema.PrimaryKey[i]];
                if (!DataValues.TryNormalize(parts[i], f.Type, out var v, out var error, types) || v == null)
                    throw new ArgumentException($"Key part '{f.Name}': {error ?? "cannot be missing"}");
                normalized[i] = v;
            }
            return new RowKey(normalized);
        }

        /// <summary>Accepts dictionaries and anonymous/plain objects with public properties.</summary>
        public static IReadOnlyDictionary<string, object> ToFields(object input)
        {
            switch (input)
            {
                case null: throw new ArgumentNullException(nameof(input));
                case IReadOnlyDictionary<string, object> ro: return ro;
                case IDictionary<string, object> rw: return new Dictionary<string, object>(rw, StringComparer.Ordinal);
                default:
                    throw new ArgumentException(
                        "Records are given as IDictionary<string, object> (or DataRecord). " +
                        "Anonymous objects are not accepted because reading them needs reflection, which IL2CPP strips.");
            }
        }

        /// <summary>Checks unique fields of <paramref name="record"/> against the visible records.</summary>
        public static void CheckUnique(CollectionView view, DataRecord record)
        {
            foreach (var f in view.Schema.Fields)
            {
                if (!f.Unique) continue;
                var v = record[f.Name];
                if (v == null) continue;
                if (view.TryFindUnique(f.Name, v, record.Key, out var owner))
                    throw new ConstraintViolationException(view.DatasetName, f.Name, f.HasRole(FieldRoles.Sensitive)
                        ? $"the value is already used by record {owner}."      // sensitive values never go into messages (SPEC §19)
                        : $"value '{DataValues.ToCanonicalString(v)}' is already used by record {owner}.");
            }
        }
    }
}
