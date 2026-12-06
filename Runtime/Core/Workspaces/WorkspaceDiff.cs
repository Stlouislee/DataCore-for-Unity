using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>One changed field of a record.</summary>
    public sealed class FieldChange
    {
        internal FieldChange(string field, object before, object after) { Field = field; Before = before; After = after; }
        public string Field { get; }
        public object Before { get; }
        public object After { get; }
        public override string ToString() => $"{Field}: {DataValues.ToCanonicalString(Before) ?? "null"} → {DataValues.ToCanonicalString(After) ?? "null"}";
    }

    public sealed class RecordDiff
    {
        internal RecordDiff(string collection, RowKey key, DataRecord before, DataRecord after, IReadOnlyList<FieldChange> fields)
        {
            Collection = collection; Key = key; Before = before; After = after; Fields = fields;
        }

        /// <summary>Graph collection (<c>nodes</c>/<c>edges</c>); null for tables.</summary>
        public string Collection { get; }
        public RowKey Key { get; }
        public DataRecord Before { get; }
        public DataRecord After { get; }
        public bool IsInsert => Before == null;
        public bool IsDelete => After == null;

        /// <summary>Changed fields of an update (empty for inserts and deletes).</summary>
        public IReadOnlyList<FieldChange> Fields { get; }
    }

    public sealed class DatasetDiff
    {
        internal DatasetDiff(string name, string kind, bool added, bool removed, bool schemaChanged, long? versionBefore, long? versionAfter, IReadOnlyList<RecordDiff> records)
        {
            Name = name; Kind = kind; Added = added; Removed = removed; SchemaChanged = schemaChanged;
            VersionBefore = versionBefore; VersionAfter = versionAfter; Records = records;
        }

        public string Name { get; }
        public string Kind { get; }
        public bool Added { get; }
        public bool Removed { get; }
        public bool SchemaChanged { get; }
        public long? VersionBefore { get; }
        public long? VersionAfter { get; }
        public IReadOnlyList<RecordDiff> Records { get; }
        public int Inserted => Records.Count(r => r.IsInsert);
        public int Deleted => Records.Count(r => r.IsDelete);
        public int Updated => Records.Count(r => !r.IsInsert && !r.IsDelete);
    }

    /// <summary>Differences between two states of a set of datasets (SPEC §11.2 版本对比), matched by dataset identity.</summary>
    public sealed class WorkspaceDiff
    {
        private WorkspaceDiff(IReadOnlyList<DatasetDiff> datasets) { Datasets = datasets; }

        public IReadOnlyList<DatasetDiff> Datasets { get; }
        public bool IsEmpty => Datasets.Count == 0;
        public DatasetDiff this[string name] => Datasets.FirstOrDefault(d => d.Name == name);

        public string Summary => IsEmpty ? "no changes" : string.Join("; ", Datasets.Select(d =>
            d.Added ? $"+{d.Name}" : d.Removed ? $"-{d.Name}" : $"{d.Name}: +{d.Inserted} ~{d.Updated} -{d.Deleted}{(d.SchemaChanged ? " (schema)" : "")}"));

        internal static WorkspaceDiff Between(IReadOnlyDictionary<string, DatasetState> before, IReadOnlyDictionary<string, DatasetState> after)
        {
            var result = new List<DatasetDiff>();
            foreach (var id in before.Keys.Union(after.Keys).Distinct())
            {
                before.TryGetValue(id, out var b);
                after.TryGetValue(id, out var a);
                if (b == null) { result.Add(new DatasetDiff(a.Name, a.Stored.Kind, true, false, false, null, a.Version, AllRecords(a, insert: true))); continue; }
                if (a == null) { result.Add(new DatasetDiff(b.Name, b.Stored.Kind, false, true, false, b.Version, null, AllRecords(b, insert: false))); continue; }
                bool schema = !DatasetState.SameSchemas(b, a);
                var records = new List<RecordDiff>();
                foreach (var c in a.Collections.Keys.Union(b.Collections.Keys))
                {
                    a.Collections.TryGetValue(c, out var ac);
                    b.Collections.TryGetValue(c, out var bc);
                    string label = a.Stored.Kind == "table" ? null : c;
                    var aRows = ac?.Records ?? Enumerable.Empty<DataRecord>();
                    var bRows = bc?.Records ?? Enumerable.Empty<DataRecord>();
                    foreach (var r in aRows)
                    {
                        DataRecord old = null;
                        if (bc != null && bc.TryGet(r.Key, out old) && old.ContentEquals(r)) continue;
                        records.Add(new RecordDiff(label, r.Key, old, r, old == null ? Array.Empty<FieldChange>() : Fields(old, r)));
                    }
                    foreach (var r in bRows)
                        if (ac == null || !ac.TryGet(r.Key, out _)) records.Add(new RecordDiff(label, r.Key, r, null, Array.Empty<FieldChange>()));
                }
                if (schema || records.Count > 0 || a.Name != b.Name)
                    result.Add(new DatasetDiff(a.Name, a.Stored.Kind, false, false, schema, b.Version, a.Version, records));
            }
            return new WorkspaceDiff(result.OrderBy(d => d.Name, StringComparer.Ordinal).ToList());
        }

        private static IReadOnlyList<RecordDiff> AllRecords(DatasetState s, bool insert)
            => s.Collections.SelectMany(c => c.Value.Records.Select(r => new RecordDiff(s.Stored.Kind == "table" ? null : c.Key, r.Key, insert ? null : r, insert ? r : null, Array.Empty<FieldChange>()))).ToList();

        private static IReadOnlyList<FieldChange> Fields(DataRecord before, DataRecord after)
        {
            var changes = new List<FieldChange>();
            foreach (var f in after.Schema.Fields)
            {
                before.TryGetValue(f.Name, out var bv);
                var av = after[f.Name];
                if (!ValueEqualityComparer.Instance.Equals(bv, av)) changes.Add(new FieldChange(f.Name, bv, av));
            }
            foreach (var f in before.Schema.Fields.Where(f => !after.Schema.Contains(f.Name)))
                changes.Add(new FieldChange(f.Name, before[f.Name], null));
            return changes;
        }
    }
}
