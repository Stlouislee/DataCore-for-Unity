using System;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.UnityIntegration;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>
    /// The data file importer's Inspector (DX §3.2): format options, type overrides, key, "Ship as"; then the schema,
    /// row count, the first rows, the problems found, and "Open in Studio". Everything shown comes from the
    /// <see cref="DataAsset"/> (and so from <see cref="Connectivity.DataFileProbe"/>).
    /// </summary>
    [CustomEditor(typeof(DataFileImporter))]
    public sealed class DataFileImporterEditor : ScriptedImporterEditor
    {
        private Vector2 _scroll;
        private static readonly string[] TypeNames = { "(inferred)", "string", "int32", "int64", "float32", "float64", "decimal", "bool", "date", "time", "timestamp", "duration", "uuid", "categorical" };

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var asset = assetTarget as DataAsset;
            var format = asset?.Format;

            EditorGUILayout.LabelField("Format", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(DataFileImporter.format)), new GUIContent("Format", "Empty: by extension" + (format != null ? $" ({format})" : "")));
            bool text = format == null || format == "csv" || format == "tsv" || format == "json" || format == "jsonl" || format == "geojson" || format == "graphml";
            if (text) EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(DataFileImporter.encoding)));
            if (format == null || format == "csv" || format == "tsv")
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(DataFileImporter.delimiter)), new GUIContent("Delimiter", "Empty: the format's (',' or tab); \\t for tab"));
                EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(DataFileImporter.hasHeader)), new GUIContent("Header row"));
            }
            if (format == "xlsx")
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(DataFileImporter.sheet)), new GUIContent("Sheet", "Empty: the first"));
                EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(DataFileImporter.hasHeader)), new GUIContent("Header row"));
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Fields", EditorStyles.boldLabel);
            DrawKey(asset);
            DrawTypes(asset);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Build", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(DataFileImporter.shipAs)), new GUIContent("Ship as",
                "Auto: Embedded up to 1 MB, else StreamingAssets. Embedded: bytes inside the asset. StreamingAssets: placed by the build, read through shipped:/. None: editor only."));
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(DataFileImporter.shippedPath)), new GUIContent("Shipped path", "Path under StreamingAssets/DataCore; empty: the asset path without Assets/"));
            if (asset != null)
                EditorGUILayout.LabelField(" ", asset.Ship == ShipMode.StreamingAssets ? $"→ {asset.ShippedLocation}" : asset.Ship == ShipMode.Embedded ? "→ embedded in the asset" : "→ not in builds", EditorStyles.miniLabel);

            serializedObject.ApplyModifiedProperties();
            ApplyRevertGUI();

            if (asset == null) return;
            EditorGUILayout.Space();
            DrawSummary(asset);
        }

        private void DrawKey(DataAsset asset)
        {
            var prop = serializedObject.FindProperty(nameof(DataFileImporter.key));
            var fields = asset?.Schema?.Fields.Select(f => f.Name).ToArray() ?? Array.Empty<string>();
            if (fields.Length == 0 || asset.IsGraph) { if (!asset?.IsGraph ?? true) EditorGUILayout.PropertyField(prop, new GUIContent("Key"), true); return; }
            // A single key field from a popup; a composite key in the list below.
            var current = prop.arraySize == 1 ? prop.GetArrayElementAtIndex(0).stringValue : null;
            var options = new[] { "(none)" }.Concat(fields).ToArray();
            int i = prop.arraySize > 1 ? -1 : current == null ? 0 : Array.IndexOf(fields, current) + 1;
            if (i >= 0)
            {
                int chosen = EditorGUILayout.Popup(new GUIContent("Key", "The field that identifies a row: the loaded table's primary key"), i, options.Select(o => new GUIContent(o)).ToArray());
                if (chosen != i)
                {
                    prop.arraySize = chosen == 0 ? 0 : 1;
                    if (chosen > 0) prop.GetArrayElementAtIndex(0).stringValue = fields[chosen - 1];
                }
            }
            else EditorGUILayout.PropertyField(prop, new GUIContent("Key (composite)"), true);
        }

        private void DrawTypes(DataAsset asset)
        {
            var list = serializedObject.FindProperty(nameof(DataFileImporter.typeOverrides));
            var schema = asset?.Schema;
            if (schema == null || asset.IsGraph) return;
            foreach (var f in schema.Fields)
            {
                int at = -1;
                for (int i = 0; i < list.arraySize; i++) if (list.GetArrayElementAtIndex(i).FindPropertyRelative("field").stringValue == f.Name) { at = i; break; }
                var overridden = at >= 0 ? list.GetArrayElementAtIndex(at).FindPropertyRelative("type").stringValue : null;
                int sel = overridden == null ? 0 : Math.Max(0, Array.IndexOf(TypeNames, overridden.ToLowerInvariant()));
                int chosen = EditorGUILayout.Popup(new GUIContent(f.Name, $"Type {f.Type}" + (overridden != null ? " (override)" : " (inferred)")), sel, TypeNames.Select((t, i) => new GUIContent(i == 0 ? (overridden == null ? f.Type.ToString() : "inferred") : t)).ToArray());
                if (chosen == sel) continue;
                if (chosen == 0) { if (at >= 0) list.DeleteArrayElementAtIndex(at); continue; }
                if (at < 0) { at = list.arraySize; list.InsertArrayElementAtIndex(at); list.GetArrayElementAtIndex(at).FindPropertyRelative("field").stringValue = f.Name; }
                list.GetArrayElementAtIndex(at).FindPropertyRelative("type").stringValue = TypeNames[chosen];
            }
        }

        private void DrawSummary(DataAsset asset)
        {
            var schema = asset.Schema;
            string size = asset.FileBytes >= 1 << 20 ? $"{asset.FileBytes / (1024.0 * 1024.0):0.0} MB" : $"{asset.FileBytes / 1024.0:0.0} KB";
            EditorGUILayout.LabelField(schema == null ? $"── not readable · {size}"
                : asset.IsGraph ? $"── {asset.Rows:N0} nodes · {asset.Edges:N0} edges · {size}"
                : $"── {asset.Rows:N0} rows · {schema.Fields.Count} fields · {size}", EditorStyles.boldLabel);
            if (asset.FailedValues > 0)
                EditorGUILayout.HelpBox($"{asset.FailedValues:N0} values do not convert to their field's type and load as null, in the editor and in builds. Fix the data or the type override.", MessageType.Error);
            foreach (var issue in asset.Issues) EditorGUILayout.HelpBox(issue, schema == null ? MessageType.Error : MessageType.Warning);
            if (schema != null)
            {
                _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.MaxHeight(360));
                EditorGUILayout.BeginHorizontal();
                foreach (var f in schema.Fields)
                    GUILayout.Label(new GUIContent(f.Name + (asset.Key.Contains(f.Name) ? " (key)" : ""), f.Type.ToString()), EditorStyles.boldLabel, GUILayout.Width(110));
                EditorGUILayout.EndHorizontal();
                foreach (var row in asset.Sample)
                {
                    EditorGUILayout.BeginHorizontal();
                    for (int c = 0; c < schema.Fields.Count; c++)
                        GUILayout.Label(Show(c < row.Length ? row[c] : null), GUILayout.Width(110));
                    EditorGUILayout.EndHorizontal();
                }
                if (asset.Rows > asset.Sample.Count) EditorGUILayout.LabelField($"… first {asset.Sample.Count} of {asset.Rows:N0}", EditorStyles.miniLabel);
                EditorGUILayout.EndScrollView();
            }
            using (new EditorGUI.DisabledScope(schema == null || HasModified()))
                if (GUILayout.Button(new GUIContent("Open in Studio", HasModified() ? "Apply the settings first" : "Load into the editor's 'assets' context and inspect, query or edit it")))
                {
                    try { DataAssets.OpenInStudio(asset); }
                    catch (Exception ex) when (!(ex is ExitGUIException)) { Debug.LogException(ex); }
                }
        }

        private static string Show(object v)
        {
            var s = v == null ? "∅" : DataValues.ToCanonicalString(v);
            return s.Length > 40 ? s.Substring(0, 37) + "…" : s;
        }
    }
}
