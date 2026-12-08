using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.UnityIntegration;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>
    /// Edits to tables made in the editor, with Undo and Redo (Edit menu, Ctrl+Z) and an explicit write-back to a
    /// <see cref="DataAsset"/>'s file (DX §5 E12, story D1–D2). The Data Inspector edits through this; scripts can too.
    /// Each edit is one undo step. Undo restores the table as it was before the edit, and only when nothing else has
    /// changed the table since (otherwise it is skipped with a warning, so changes made elsewhere are never lost). The
    /// file changes only when <see cref="WriteBack"/> is called.
    /// </summary>
    [InitializeOnLoad]
    public static class DataEdits
    {
        private sealed class Step
        {
            public DataTable Table;
            public List<DataRecord> Before, After;
        }

        private static DataEditJournal _journal;
        private static readonly Dictionary<int, Step> Steps = new Dictionary<int, Step>();
        private static int _applied;

        /// <summary>The version each table had after the last change made through DataEdits.</summary>
        private static readonly Dictionary<DataTable, long> Known = new Dictionary<DataTable, long>();

        static DataEdits() { Undo.undoRedoPerformed += OnUndoRedo; }

        private static DataEditJournal J
        {
            get
            {
                if (_journal == null)
                {
                    _journal = Resources.FindObjectsOfTypeAll<DataEditJournal>().FirstOrDefault() ?? ScriptableObject.CreateInstance<DataEditJournal>();
                    _journal.hideFlags = HideFlags.HideAndDontSave;
                    _applied = _journal.step;
                }
                return _journal;
            }
        }

        /// <summary>Changes fields of the record with <paramref name="key"/> (see <see cref="DataTable.Patch"/>), as one undo step.</summary>
        public static DataRecord Patch(DataTable table, object key, IDictionary<string, object> changes)
        {
            DataRecord r = null;
            Edit(table, "Edit record", () => r = table.Patch(key, changes));
            return r;
        }

        public static DataRecord Insert(DataTable table, IDictionary<string, object> record)
        {
            DataRecord r = null;
            Edit(table, "Insert record", () => r = table.Insert(record));
            return r;
        }

        public static bool Delete(DataTable table, params object[] key)
        {
            bool removed = false;
            Edit(table, "Delete record", () => removed = table.Delete(key));
            return removed;
        }

        /// <summary>
        /// Runs <paramref name="edit"/> on <paramref name="table"/> as one undo step named <paramref name="label"/>. If it
        /// throws, nothing is recorded (the table's own writes are atomic).
        /// </summary>
        public static void Edit(DataTable table, string label, Action edit)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            if (edit == null) throw new ArgumentNullException(nameof(edit));
            var before = table.Records.ToList();
            long version = table.Version;
            edit();
            if (table.Version == version) return;                     // nothing changed: no undo step
            var j = J;
            foreach (var stale in Steps.Keys.Where(k => k > _applied).ToList()) Steps.Remove(stale);   // a new edit ends the redo history
            Undo.IncrementCurrentGroup();                             // its own undo step, not merged with what came before
            Undo.RegisterCompleteObjectUndo(j, $"{label} ({table.Name})");
            j.step = ++_applied;
            Steps[_applied] = new Step { Table = table, Before = before, After = table.Records.ToList() };
            Known[table] = table.Version;
            Undo.FlushUndoRecordObjects();
            Undo.IncrementCurrentGroup();
        }

        /// <summary>Data edit steps that can be undone now.</summary>
        public static int UndoableSteps => Steps.Keys.Count(k => k <= _applied);

        private static void OnUndoRedo()
        {
            int target = J.step;
            try
            {
                while (_applied > target) { Restore(_applied, undo: true); _applied--; }
                while (_applied < target) { _applied++; Restore(_applied, undo: false); }
            }
            finally { _applied = target; }
        }

        private static void Restore(int step, bool undo)
        {
            // After a domain reload the steps are gone (and the contexts are new objects): such undo steps change nothing.
            if (!Steps.TryGetValue(step, out var s)) return;
            var verb = undo ? "undo" : "redo";
            if (!DataContext.Live.Contains(s.Table.Context) || !s.Table.Context.Datasets.TryGet(s.Table.Name, out var current) || !ReferenceEquals(current, s.Table))
            {
                Debug.LogWarning($"[DataCore] {verb} skipped: table '{s.Table.Name}' is no longer open.");
                return;
            }
            if (!Known.TryGetValue(s.Table, out var known) || known != s.Table.Version)
            {
                // Restoring the whole table would wipe out what changed it since; refuse instead.
                Debug.LogWarning($"[DataCore] {verb} skipped: table '{s.Table.Name}' was changed outside the Data Inspector since this edit, and restoring it would lose that change.");
                return;
            }
            var records = undo ? s.Before : s.After;
            var schema = s.Table.Schema;
            try
            {
                s.Table.Replace(records.Select(r => (IDictionary<string, object>)schema.Fields.ToDictionary(f => f.Name, f => r[f.Name])));
                Known[s.Table] = s.Table.Version;
            }
            catch (Exception ex) { Debug.LogWarning($"[DataCore] {verb} of an edit to '{s.Table.Name}' failed: {ex.Message}"); }
        }

        // ── Write-back ─────────────────────────────────────────────

        /// <summary>
        /// Writes <paramref name="table"/> back into the source file of <paramref name="asset"/> (default: the asset the table
        /// was loaded from, <see cref="DataAssets.SourceOf"/>), losslessly or not at all (<see cref="DataFileWriteBack"/>):
        /// only edited cells and rows change, in the file's encoding, and formats that cannot be rewritten without changing
        /// other content are refused (<see cref="WriteBackRefusedException"/>). It is refused too when the file changed on
        /// disk since the table was opened, or cannot be made writable (version control, read-only). The file is replaced
        /// atomically (written beside it, then swapped in) and reimported. Never called automatically.
        /// </summary>
        /// <returns>The project-relative path; the file is untouched when nothing changed.</returns>
        public static string WriteBack(DataTable table, DataAsset asset = null)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            asset ??= DataAssets.SourceOf(table) ?? throw new InvalidOperationException($"'{table.Name}' was not loaded from a DataAsset; pass the asset to write to.");
            var path = AssetDatabase.GetAssetPath(asset);
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException($"'{asset.name}' is not an asset in the project.");
            if (asset.Format == null) throw new InvalidOperationException($"'{path}' has no readable format.");
            var full = Path.GetFullPath(path);
            var original = File.ReadAllBytes(full);
            var hash = DataFileImporter.Sha256(original);
            if (table.Metadata.TryGetValue(DataAssets.AssetHashKey, out var opened) && opened != hash)
                throw new WriteBackRefusedException($"'{path}' changed on disk since '{table.Name}' was opened; writing back would overwrite that change. Open it again (Open in Studio) and redo the edit.");

            var schema = table.Schema;
            var rows = table.Records.Select(r => schema.Fields.Select(f => r[f.Name]).ToArray()).ToList();
            var bytes = DataFileWriteBack.Write(original, asset.FileName, schema, rows, schema.PrimaryKey, asset.Options, DataFileImporter.Formats(), asset.Format);
            if (ReferenceEquals(bytes, original)) return path;                  // nothing to write

            if (!AssetDatabase.MakeEditable(path))
                throw new WriteBackRefusedException($"'{path}' could not be made editable (version control checkout); nothing was written.");
            if (new FileInfo(full).IsReadOnly)
                throw new WriteBackRefusedException($"'{path}' is read-only; nothing was written.");
            var temp = full + ".datacore~";                                     // '~' names are ignored by the asset database
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Replace(temp, full, null);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new WriteBackRefusedException($"'{path}' could not be replaced ({ex.Message}); it is unchanged.");
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            bool tracked = Known.TryGetValue(table, out var k) && k == table.Version;
            table.Describe(table.Description, new Dictionary<string, string> { [DataAssets.AssetHashKey] = DataFileImporter.Sha256(bytes) });
            if (tracked) Known[table] = table.Version;                          // recording the hash is not an outside change
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            return path;
        }
    }
}
