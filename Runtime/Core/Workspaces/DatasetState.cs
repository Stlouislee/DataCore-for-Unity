using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>
    /// An immutable picture of one dataset: its definition and, per collection, a copy-on-write
    /// fork of the committed records. Taking one costs no record copies (SPEC §11.2 快照).
    /// </summary>
    internal sealed class DatasetState
    {
        public DatasetState(StoredDataset stored, IReadOnlyDictionary<string, RecordCollection> collections)
        {
            Stored = stored;
            Collections = collections;
        }

        public StoredDataset Stored { get; }
        public string Id => Stored.Id;
        public string Name => Stored.Name;
        public long Version => Stored.Version;
        public IReadOnlyDictionary<string, RecordCollection> Collections { get; }

        public Schema SchemaOf(string collection) => Collections[collection].Schema;

        /// <summary>Snapshot of a dataset's committed state.</summary>
        public static DatasetState Capture(Dataset d)
            => d.Context.ReadCommitted(() => new DatasetState(d.ToStored(d.Version),
                d.Collections.Keys.ToDictionary(c => c, c => d.Collection(c).Fork(), StringComparer.Ordinal)));

        /// <summary>Snapshot of every dataset in a context, keyed by dataset id.</summary>
        public static Dictionary<string, DatasetState> CaptureAll(DataContext context, Func<Dataset, bool> include = null)
            => context.Datasets.All.Where(d => include == null || include(d)).ToDictionary(d => d.Id, Capture, StringComparer.Ordinal);

        /// <summary>A further fork, so the original stays untouched when the copy is installed somewhere and written.</summary>
        public DatasetState Fork() => new DatasetState(Stored, Collections.ToDictionary(kv => kv.Key, kv => kv.Value.Fork(), StringComparer.Ordinal));

        public static bool SameSchemas(DatasetState a, DatasetState b)
            => a.Collections.Keys.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(b.Collections.Keys.OrderBy(k => k, StringComparer.Ordinal))
               && a.Collections.All(kv => b.Collections[kv.Key].Schema.ToJson().ToJson() == kv.Value.Schema.ToJson().ToJson());
    }

    /// <summary>Installing states into a context: new datasets share records copy-on-write; existing ones get a diff.</summary>
    internal static class StateWriter
    {
        /// <summary>Creates a dataset in <paramref name="target"/> from a state without copying its records.</summary>
        public static Dataset Install(DataContext target, DatasetState state, string newId = null, string newName = null)
        {
            var stored = state.Stored;
            if (newId != null || newName != null)
                stored = new StoredDataset(newId ?? stored.Id, newName ?? stored.Name, stored.Kind, stored.Version, stored.Definition);
            var d = DatasetFactory.Restore(target, stored);
            foreach (var kv in state.Collections) d.ReplaceCollection(kv.Key, kv.Value.Fork());
            target.Register(d);
            return d;
        }

        /// <summary>
        /// Makes datasets in <paramref name="target"/> equal to <paramref name="states"/> in one
        /// transaction (missing datasets are created first; those in <paramref name="drop"/> are
        /// dropped after). Writes go through the normal commit path, so versions advance, unique
        /// constraints are checked and change sets reach views.
        /// </summary>
        /// <param name="expected">Dataset versions the change was planned against (by id); a different version means someone wrote meanwhile → <see cref="DataConflictException"/>, nothing applied.</param>
        public static void Apply(DataContext target, IReadOnlyCollection<DatasetState> states, IReadOnlyCollection<string> drop = null, string source = null,
            IReadOnlyDictionary<string, long> expected = null)
        {
            if (expected != null)
                foreach (var kv in expected)
                    if (target.TryGetDatasetById(kv.Key, out var cur) && cur.Version != kv.Value) throw new DataConflictException(cur.Name, kv.Value, cur.Version);
            // Drops first: a dataset recreated under a dropped one's name must not clash.
            foreach (var id in drop ?? Array.Empty<string>())
                if (target.TryGetDatasetById(id, out var dd)) target.Datasets.Drop(dd.Name);
            var created = new List<Dataset>();
            try
            {
                var existing = new List<(Dataset, DatasetState)>();
                foreach (var s in states)
                {
                    if (target.TryGetDatasetById(s.Id, out var d)) existing.Add((d, s));
                    else created.Add(Install(target, s));
                }
                if (existing.Count > 0)
                    target.Transact(() =>
                    {
                        foreach (var (d, s) in existing)
                        {
                            if (expected != null && expected.TryGetValue(d.Id, out var v) && d.Version != v) throw new DataConflictException(d.Name, v, d.Version);
                            Write(d, s, source);
                        }
                    });
                foreach (var (d, s) in existing)
                    if (d.Name != s.Name) target.UpdateDefinition(d, () => d.Name = s.Name);
            }
            catch
            {
                foreach (var d in created) target.Datasets.Drop(d.Name);
                throw;
            }
        }

        private static void Write(Dataset d, DatasetState s, string source)
        {
            d.Context.Write(d, ChangeOperation.Mixed, new WriteOptions { Source = source }, scope =>
            {
                foreach (var kv in s.Collections)
                {
                    var view = scope.View(kv.Key);
                    var wanted = kv.Value;
                    bool schemaChanged = view.Schema.ToJson().ToJson() != wanted.Schema.ToJson().ToJson();
                    if (schemaChanged)
                    {
                        view.SetPendingSchema(wanted.Schema);
                        view.Truncate();
                        foreach (var r in wanted.Records) view.Put(r);
                        continue;
                    }
                    var current = view.All().ToDictionary(r => r.Key);
                    foreach (var key in current.Keys.Where(k => !wanted.TryGet(k, out _)).ToList()) view.Delete(key);
                    foreach (var r in wanted.Records)
                        if (!current.TryGetValue(r.Key, out var c) || !c.ContentEquals(r)) view.Put(r);
                    foreach (var r in wanted.Records) RecordFactory.CheckUnique(view, r);
                }
            });
        }
    }
}
