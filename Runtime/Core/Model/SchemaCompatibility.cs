using System;
using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Model
{
    /// <summary>How a schema change affects existing data and consumers.</summary>
    public enum SchemaChangeImpact
    {
        /// <summary>Metadata only (description, unit, …). Data and queries unaffected.</summary>
        Metadata,
        /// <summary>Existing data stays valid and existing readers keep working (e.g. a nullable field added).</summary>
        Compatible,
        /// <summary>Existing data must be converted; conversion is lossless (e.g. int32 → int64).</summary>
        RequiresMigration,
        /// <summary>Data or consumers may break (field removed, type narrowed, key changed).</summary>
        Breaking
    }

    /// <summary>One difference between two schemas.</summary>
    public sealed class SchemaChange
    {
        public SchemaChange(SchemaChangeImpact impact, string field, string description)
        {
            Impact = impact;
            Field = field;
            Description = description;
        }

        public SchemaChangeImpact Impact { get; }

        /// <summary>Affected field, or <c>null</c> for schema-level changes.</summary>
        public string Field { get; }

        public string Description { get; }

        public override string ToString() => $"[{Impact}] {Description}";
    }

    /// <summary>Compares schema versions (SPEC §5.3 兼容性检查).</summary>
    public static class SchemaCompatibility
    {
        public static IReadOnlyList<SchemaChange> Compare(Schema from, Schema to)
        {
            if (from == null) throw new ArgumentNullException(nameof(from));
            if (to == null) throw new ArgumentNullException(nameof(to));
            var changes = new List<SchemaChange>();

            foreach (var old in from.Fields)
            {
                if (!to.TryGetField(old.Name, out var now))
                {
                    changes.Add(new SchemaChange(SchemaChangeImpact.Breaking, old.Name, $"Field '{old.Name}' removed."));
                    continue;
                }
                if (!old.Type.Equals(now.Type))
                {
                    var impact = IsLosslessWidening(old.Type, now.Type) ? SchemaChangeImpact.RequiresMigration : SchemaChangeImpact.Breaking;
                    changes.Add(new SchemaChange(impact, old.Name, $"Field '{old.Name}' type {old.Type} → {now.Type}."));
                }
                if (old.Nullable && !now.Nullable)
                    changes.Add(new SchemaChange(SchemaChangeImpact.Breaking, old.Name, $"Field '{old.Name}' became non-nullable."));
                else if (!old.Nullable && now.Nullable)
                    changes.Add(new SchemaChange(SchemaChangeImpact.Compatible, old.Name, $"Field '{old.Name}' became nullable."));
                if (!old.Unique && now.Unique)
                    changes.Add(new SchemaChange(SchemaChangeImpact.Breaking, old.Name, $"Field '{old.Name}' became unique."));
                else if (old.Unique && !now.Unique)
                    changes.Add(new SchemaChange(SchemaChangeImpact.Compatible, old.Name, $"Field '{old.Name}' is no longer unique."));
                if (old.Description != now.Description || old.Unit != now.Unit || old.SemanticType != now.SemanticType
                    || old.Crs != now.Crs || old.Source != now.Source || old.Indexed != now.Indexed
                    || !old.Roles.SequenceEqual(now.Roles) || old.HasDefault != now.HasDefault
                    || (old.HasDefault && !DataValues.Equals(old.DefaultValue, now.DefaultValue)))
                {
                    var impact = old.Unit != now.Unit || old.Crs != now.Crs ? SchemaChangeImpact.Breaking : SchemaChangeImpact.Metadata;
                    changes.Add(new SchemaChange(impact, old.Name, $"Field '{old.Name}' metadata changed."));
                }
            }

            foreach (var added in to.Fields.Where(f => !from.Contains(f.Name)))
            {
                var impact = added.Nullable || added.HasDefault ? SchemaChangeImpact.Compatible : SchemaChangeImpact.Breaking;
                changes.Add(new SchemaChange(impact, added.Name, $"Field '{added.Name}' added{(impact == SchemaChangeImpact.Breaking ? " as non-nullable without a default" : "")}."));
            }

            if (!from.PrimaryKey.SequenceEqual(to.PrimaryKey))
                changes.Add(new SchemaChange(SchemaChangeImpact.Breaking, null, "Primary key changed."));

            if (from.ForeignKeys.Count != to.ForeignKeys.Count
                || !from.ForeignKeys.Select(k => k.ToJson().ToString()).SequenceEqual(to.ForeignKeys.Select(k => k.ToJson().ToString())))
                changes.Add(new SchemaChange(SchemaChangeImpact.Compatible, null, "Foreign keys changed."));

            return changes;
        }

        /// <summary>The most severe impact of a set of changes; <see cref="SchemaChangeImpact.Metadata"/> when there are none.</summary>
        public static SchemaChangeImpact Overall(IEnumerable<SchemaChange> changes)
            => changes.Select(c => c.Impact).DefaultIfEmpty(SchemaChangeImpact.Metadata).Max();

        /// <summary>Every value of <paramref name="from"/> converts to <paramref name="to"/> without loss.</summary>
        public static bool IsLosslessWidening(DataType from, DataType to)
        {
            switch (from.Kind)
            {
                case DataTypeKind.Int32: return to.Kind == DataTypeKind.Int64 || to.Kind == DataTypeKind.Float64 || to.Kind == DataTypeKind.Decimal;
                case DataTypeKind.UInt32: return to.Kind == DataTypeKind.Int64 || to.Kind == DataTypeKind.UInt64 || to.Kind == DataTypeKind.Float64 || to.Kind == DataTypeKind.Decimal;
                case DataTypeKind.Int64: case DataTypeKind.UInt64: return to.Kind == DataTypeKind.Decimal;
                case DataTypeKind.Float32: return to.Kind == DataTypeKind.Float64;
                case DataTypeKind.Categorical: return to.Kind == DataTypeKind.String;
                case DataTypeKind.String: return to.Kind == DataTypeKind.Categorical;
                case DataTypeKind.Timestamp: return to.Kind == DataTypeKind.Timestamp; // zone is interpretation only
                default: return false;
            }
        }
    }
}
