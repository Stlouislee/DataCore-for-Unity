using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>How conflicting changes are settled (SPEC §11.2 Conflict Resolution Policy).</summary>
    public enum ConflictPolicy
    {
        /// <summary>Apply nothing and report the conflicts.</summary>
        Fail,
        /// <summary>The workspace being merged wins.</summary>
        PreferSource,
        /// <summary>The base (merge target) wins.</summary>
        PreferTarget,
        /// <summary>Ask <see cref="MergeOptions.Resolver"/> for each conflict.</summary>
        Custom
    }

    public enum ConflictKind
    {
        /// <summary>Both sides changed the same field to different values.</summary>
        Field,
        /// <summary>One side deleted a record the other changed.</summary>
        DeleteModify,
        /// <summary>Both sides inserted a record with the same key and different content.</summary>
        InsertInsert,
        /// <summary>Both sides changed the schema differently, or one dropped a dataset the other changed, or both created one with the same name.</summary>
        Dataset,
        /// <summary>The merged data would break a constraint (unique field, edge without its node).</summary>
        Constraint
    }

    public sealed class MergeConflict
    {
        internal MergeConflict(ConflictKind kind, string dataset, string collection, RowKey? key, string field, object baseValue, object targetValue, object sourceValue)
        {
            Kind = kind; Dataset = dataset; Collection = collection; Key = key; Field = field;
            BaseValue = baseValue; TargetValue = targetValue; SourceValue = sourceValue;
        }

        public ConflictKind Kind { get; }
        public string Dataset { get; }
        public string Collection { get; }
        public RowKey? Key { get; }
        public string Field { get; }
        public object BaseValue { get; }
        public object TargetValue { get; }
        public object SourceValue { get; }
        public bool Resolved { get; internal set; }

        /// <summary>The value chosen when resolved (for record-level conflicts: the whole record or null for deletion).</summary>
        public object Resolution { get; internal set; }

        public override string ToString() => $"{Kind} {Dataset}{(Key.HasValue ? "[" + Key + "]" : "")}{(Field != null ? "." + Field : "")}: base={BaseValue ?? "∅"} target={TargetValue ?? "∅"} source={SourceValue ?? "∅"}";
    }

    public sealed class MergeOptions
    {
        public ConflictPolicy Policy { get; set; } = ConflictPolicy.Fail;

        /// <summary>For <see cref="ConflictPolicy.Custom"/>: returns the value to keep (for a field conflict) or the record (or null to delete) otherwise.</summary>
        public Func<MergeConflict, object> Resolver { get; set; }
    }

    public sealed class MergeResult
    {
        internal MergeResult(bool applied, IReadOnlyList<MergeConflict> conflicts, WorkspaceDiff diff, IReadOnlyDictionary<string, long> versions, string message = null)
        {
            Applied = applied; Conflicts = conflicts; Diff = diff; Versions = versions ?? new Dictionary<string, long>(); Message = message;
        }

        internal static MergeResult Rejected(WorkspaceDiff diff, string message) => new MergeResult(false, Array.Empty<MergeConflict>(), diff, null, message);

        public bool Applied { get; }
        public IReadOnlyList<MergeConflict> Conflicts { get; }

        /// <summary>The workspace's changes that were merged (relative to the common ancestor).</summary>
        public WorkspaceDiff Diff { get; }

        /// <summary>Dataset versions in the target after the merge.</summary>
        public IReadOnlyDictionary<string, long> Versions { get; }
        public string Message { get; }
    }

    internal static class ThreeWayMerge
    {
        internal sealed class MergePlan
        {
            public List<DatasetState> Writes = new List<DatasetState>();
            public List<string> Drops = new List<string>();
            public List<MergeConflict> Conflicts = new List<MergeConflict>();
            public WorkspaceDiff Diff;
        }

        public static bool Differs(DatasetState a, DatasetState b)
        {
            if (a.Name != b.Name || Definition(a) != Definition(b)) return true;   // renames, descriptions, metadata
            if (!DatasetState.SameSchemas(a, b)) return true;
            foreach (var kv in a.Collections)
            {
                var other = b.Collections[kv.Key];
                if (kv.Value.Count != other.Count) return true;
                foreach (var r in kv.Value.Records)
                    if (!other.TryGet(r.Key, out var o) || !o.ContentEquals(r)) return true;
            }
            return false;
        }

        private static string Definition(DatasetState s)
            => (s.Stored.Definition.GetString("description") ?? "") + "|" + (s.Stored.Definition["metadata"]?.ToJson() ?? "");

        public static MergePlan Plan(Dictionary<string, DatasetState> baseState, Dictionary<string, DatasetState> target, Dictionary<string, DatasetState> source, MergeOptions options)
        {
            var plan = new MergePlan { Diff = WorkspaceDiff.Between(baseState, source) };
            foreach (var id in baseState.Keys.Union(source.Keys).Distinct())
            {
                baseState.TryGetValue(id, out var b);
                source.TryGetValue(id, out var s);
                target.TryGetValue(id, out var t);
                bool sourceChanged = b == null || s == null || Differs(b, s);
                if (!sourceChanged) continue;                                    // nothing to bring over
                if (b == null)
                {
                    // Created in the source.
                    var sameName = target.Values.FirstOrDefault(x => x.Name == s.Name && x.Id != s.Id);
                    if (t == null && sameName != null)
                    {
                        Conflict(plan, options, new MergeConflict(ConflictKind.Dataset, s.Name, null, null, null, null, "created", "created"),
                            resolved: r => { if (r is DatasetState chosen && chosen == s) { plan.Drops.Add(sameName.Id); plan.Writes.Add(s.Fork()); } }, s, sameName);
                        continue;
                    }
                    if (t == null) plan.Writes.Add(s.Fork());
                    else if (Differs(t, s)) Conflict(plan, options, new MergeConflict(ConflictKind.Dataset, s.Name, null, null, null, null, "exists", "created"), resolved: r => { if (r is DatasetState chosen) plan.Writes.Add(chosen.Fork()); }, s, t);
                    continue;
                }
                if (s == null)
                {
                    // Dropped in the source.
                    if (t == null) continue;
                    if (!Differs(b, t)) plan.Drops.Add(id);
                    else Conflict(plan, options, new MergeConflict(ConflictKind.Dataset, b.Name, null, null, null, null, "changed", "dropped"), resolved: r => { if (r == null) plan.Drops.Add(id); }, null, t);
                    continue;
                }
                if (t == null)
                {
                    // Dropped in the target, changed in the source.
                    Conflict(plan, options, new MergeConflict(ConflictKind.Dataset, s.Name, null, null, null, null, "dropped", "changed"), resolved: r => { if (r is DatasetState chosen) plan.Writes.Add(chosen.Fork()); }, s, null);
                    continue;
                }
                MergeDataset(plan, options, b, t, s);
            }
            return plan;
        }

        private static void Conflict(MergePlan plan, MergeOptions options, MergeConflict c, Action<object> resolved, object sourceChoice, object targetChoice)
        {
            plan.Conflicts.Add(c);
            switch (options.Policy)
            {
                case ConflictPolicy.PreferSource: c.Resolution = sourceChoice; c.Resolved = true; break;
                case ConflictPolicy.PreferTarget: c.Resolution = targetChoice; c.Resolved = true; break;
                case ConflictPolicy.Custom:
                    if (options.Resolver == null) throw new InvalidOperationException("ConflictPolicy.Custom needs a Resolver.");
                    c.Resolution = options.Resolver(c); c.Resolved = true; break;
            }
            if (c.Resolved && !(options.Policy == ConflictPolicy.PreferTarget && targetChoice is DatasetState)) resolved(c.Resolution);
        }

        private static void MergeDataset(MergePlan plan, MergeOptions options, DatasetState b, DatasetState t, DatasetState s)
        {
            bool schemaSource = !DatasetState.SameSchemas(b, s), schemaTarget = !DatasetState.SameSchemas(b, t);
            if (schemaSource && schemaTarget && DatasetState.SameSchemas(s, t)) { schemaSource = false; }   // the same change on both sides
            if (schemaSource && schemaTarget && !DatasetState.SameSchemas(s, t))
            {
                Conflict(plan, options, new MergeConflict(ConflictKind.Dataset, s.Name, null, null, "(schema)", "base", "target schema", "source schema"),
                    resolved: r => { if (r is DatasetState chosen && chosen == s) plan.Writes.Add(s.Fork()); }, s, t);
                return;
            }
            if (schemaSource && !schemaTarget && !Differs(b, t)) { plan.Writes.Add(s.Fork()); return; } // target untouched: take the source as is
            if (schemaSource || schemaTarget)
            {
                // Different schemas on the two sides with data changes on both: records cannot be combined safely.
                if (schemaSource && Differs(b, t) || schemaTarget && Differs(b, s))
                {
                    Conflict(plan, options, new MergeConflict(ConflictKind.Dataset, s.Name, null, null, "(schema)", "base", "target", "source"),
                        resolved: r => { if (r is DatasetState chosen && chosen == s) plan.Writes.Add(s.Fork()); }, s, t);
                    return;
                }
            }

            var merged = new Dictionary<string, RecordCollection>(StringComparer.Ordinal);
            bool changed = false;
            foreach (var name in t.Collections.Keys)
            {
                var tc = t.Collections[name];
                var bc = b.Collections.TryGetValue(name, out var x) ? x : new RecordCollection(name, tc.Schema);
                var sc = s.Collections.TryGetValue(name, out var y) ? y : new RecordCollection(name, tc.Schema);
                var result = tc.Fork();
                var keys = new HashSet<RowKey>(bc.Records.Select(r => r.Key).Concat(sc.Records.Select(r => r.Key)));
                foreach (var key in keys)
                {
                    bc.TryGet(key, out var br);
                    sc.TryGet(key, out var sr);
                    tc.TryGet(key, out var tr);
                    if (Same(br, sr)) continue;                       // the source did not touch it
                    if (Same(br, tr) || Same(sr, tr))                 // only the source changed it (or both the same way)
                    {
                        if (!Same(sr, tr)) { Set(result, key, sr); changed = true; }
                        continue;
                    }
                    // Both changed it, differently.
                    if (sr == null || tr == null)
                    {
                        var c = new MergeConflict(ConflictKind.DeleteModify, s.Name, Coll(s, name), key, null, br, tr, sr);
                        Conflict(plan, options, c, r => { Set(result, key, (DataRecord)r); changed = true; }, sr, tr);
                        continue;
                    }
                    if (br == null && !sr.Schema.Fields.SequenceEqual(tr.Schema.Fields)) continue;
                    var values = tr.CopyValues();
                    bool recordChanged = false;
                    for (int i = 0; i < sr.Schema.Fields.Count; i++)
                    {
                        object bv = br?[i], sv = sr[i], tv = tr[i];
                        bool sChanged = br == null ? !Equal(sv, tv) : !Equal(bv, sv);
                        bool tChanged = br == null ? !Equal(sv, tv) : !Equal(bv, tv);
                        if (!sChanged || Equal(sv, tv)) continue;
                        if (!tChanged) { values[i] = sv; recordChanged = true; continue; }
                        var field = sr.Schema.Fields[i].Name;
                        var c = new MergeConflict(br == null ? ConflictKind.InsertInsert : ConflictKind.Field, s.Name, Coll(s, name), key, field, bv, tv, sv);
                        int idx = i;
                        Conflict(plan, options, c, r => { values[idx] = r; recordChanged = true; }, sv, tv);
                    }
                    if (recordChanged) { Set(result, key, new DataRecord(tr.Schema, key, values)); changed = true; }
                }
                merged[name] = result;
            }
            if (t.Stored.Kind == "graph") changed |= CheckEdges(plan, options, s, merged);
            bool renamed = s.Name != b.Name && t.Name == b.Name;
            bool redefined = Definition(s) != Definition(b) && Definition(t) == Definition(b);
            if (changed || schemaSource || renamed || redefined)
            {
                var stored = new StoredDataset(t.Id, renamed ? s.Name : t.Name, t.Stored.Kind, t.Version, redefined ? s.Stored.Definition : t.Stored.Definition);
                plan.Writes.Add(new DatasetState(stored, merged));
            }
        }

        /// <summary>Edges whose endpoint node is gone after merging (e.g. one side deleted a node, the other added an edge to it).</summary>
        private static bool CheckEdges(MergePlan plan, MergeOptions options, DatasetState s, Dictionary<string, RecordCollection> merged)
        {
            if (!merged.TryGetValue("nodes", out var nodes) || !merged.TryGetValue("edges", out var edges)) return false;
            var keyField = nodes.Schema.PrimaryKey[0];
            var ids = new HashSet<string>(nodes.Records.Select(n => DataValues.ToCanonicalString(n[keyField])), StringComparer.Ordinal);
            bool changed = false;
            foreach (var e in edges.Records.ToList())
            {
                foreach (var end in new[] { DataGraph.EdgeFromField, DataGraph.EdgeToField })
                {
                    var node = DataValues.ToCanonicalString(e[end]);
                    if (ids.Contains(node)) continue;
                    DataRecord sourceNode = s.Collections["nodes"].Records.FirstOrDefault(n => DataValues.ToCanonicalString(n[keyField]) == node);
                    var c = new MergeConflict(ConflictKind.Constraint, s.Name, "edges", e.Key, end, null, "node deleted", node);
                    Conflict(plan, options, c, r =>
                    {
                        // Keeping the edge needs its node back; otherwise the edge goes.
                        if (r != null && sourceNode != null && !(r is string)) { nodes.Put(sourceNode); ids.Add(node); }
                        else edges.Remove(e.Key);
                        changed = true;
                    }, sourceNode, null);
                    break;
                }
            }
            return changed;
        }

        private static string Coll(DatasetState d, string c) => d.Stored.Kind == "table" ? null : c;

        private static void Set(RecordCollection c, RowKey key, DataRecord r)
        {
            if (r == null) c.Remove(key); else c.Put(r);
        }

        private static bool Same(DataRecord a, DataRecord b) => a == null ? b == null : b != null && a.ContentEquals(b);
        private static bool Equal(object a, object b) => ValueEqualityComparer.Instance.Equals(a, b);
    }
}
