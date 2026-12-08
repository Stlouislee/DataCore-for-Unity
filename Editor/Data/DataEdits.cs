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
    /// Each edit is one undo step. Undo restores the table as it was before the edit; the file changes only when
    /// <see cref="WriteBack"/> is called.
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
            if (!DataContext.Live.Contains(s.Table.Context) || !s.Table.Context.Datasets.TryGet(s.Table.Name, out var current) || !ReferenceEquals(current, s.Table))
            {
                Debug.LogWarning($"[DataCore] {(undo ? "undo" : "redo")} skipped: table '{s.Table.Name}' is no longer open.");
                return;
            }
            var records = undo ? s.Before : s.After;
            var schema = s.Table.Schema;
            try { s.Table.Replace(records.Select(r => (IDictionary<string, object>)schema.Fields.ToDictionary(f => f.Name, f => r[f.Name]))); }
            catch (Exception ex) { Debug.LogWarning($"[DataCore] {(undo ? "undo" : "redo")} of an edit to '{s.Table.Name}' failed: {ex.Message}"); }
        }

        // ── Write-back ─────────────────────────────────────────────

        /// <summary>
        /// Writes <paramref name="table"/> over the source file of <paramref name="asset"/> (default: the asset the table was
        /// loaded from, <see cref="DataAssets.SourceOf"/>) with the file's format and import settings (delimiter, header,
        /// encoding of the format), then reimports it. Rows keep the file's order: rows already in the file stay where
        /// they were (matched by key), new rows go at the end. Formats that cannot write (GeoJSON, GraphML, Excel) are
        /// refused. Never called automatically.
        /// </summary>
        /// <returns>The project-relative path written.</returns>
        public static string WriteBack(DataTable table, DataAsset asset = null)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            asset ??= DataAssets.SourceOf(table) ?? throw new InvalidOperationException($"'{table.Name}' was not loaded from a DataAsset; pass the asset to write to.");
            var path = AssetDatabase.GetAssetPath(asset);
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException($"'{asset.name}' is not an asset in the project.");
            var formats = DataFileImporter.Formats();
            var provider = formats[asset.Format ?? throw new InvalidOperationException($"'{path}' has no readable format.")];
            if (!provider.CanWrite) throw new CapabilityNotSupportedException("format-write:" + provider.Name, $"{provider.Name} files cannot be written back; export the table to another format instead.");
            var full = Path.GetFullPath(path);
            var options = asset.Options;
            var schema = table.Schema;
            var rows = Ordered(table, full, asset, formats);
            byte[] bytes;
            using (var ms = new MemoryStream())
            {
                // The file's own options: delimiter and header stay as the file has them; no schema (the writer takes the table's).
                DataFiles.Write(ms, provider, schema, rows, new FormatOptions { Encoding = options.Encoding, Delimiter = options.Delimiter, HasHeader = options.HasHeader, Sheet = options.Sheet });
                bytes = ms.ToArray();
            }
            File.WriteAllBytes(full, bytes);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            return path;
        }

        /// <summary>The table's rows in the file's order (by key), new rows last in the table's order.</summary>
        private static List<object[]> Ordered(DataTable table, string file, DataAsset asset, FormatRegistry formats)
        {
            var schema = table.Schema;
            var rows = table.Records.Select(r => schema.Fields.Select(f => r[f.Name]).ToArray()).ToList();
            var key = schema.PrimaryKey;
            if (key.Count == 0 || !File.Exists(file)) return rows;
            Dictionary<string, int> position;
            try
            {
                FormatResult old;
                using (var s = File.OpenRead(file)) old = DataFiles.Read(s, asset.FileName, asset.Options, formats, asset.Format);
                var oldIdx = key.Select(k => old.Schema.IndexOf(k)).ToArray();
                if (oldIdx.Any(i => i < 0)) return rows;
                position = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < old.Rows.Count; i++)
                {
                    var k = KeyText(oldIdx.Select(x => old.Rows[i][x]));
                    if (!position.ContainsKey(k)) position[k] = i;
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is IOException || ex is InvalidDataException || ex is DataTypeMismatchException) { return rows; }
            var idx = key.Select(k => schema.IndexOf(k)).ToArray();
            return rows.Select((r, i) => (r, i, pos: position.TryGetValue(KeyText(idx.Select(x => r[x])), out var p) ? p : int.MaxValue))
                .OrderBy(x => x.pos).ThenBy(x => x.i).Select(x => x.r).ToList();
        }

        private static string KeyText(IEnumerable<object> parts) => string.Join("\u001f", parts.Select(DataValues.ToCanonicalString));
    }
}
