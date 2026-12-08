using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>
    /// Inspector of <see cref="DataContextBehaviour"/> (DX §3.2, E14, 10D-03): storage and what it resolves to per platform, the
    /// Content list (a <see cref="DataContentPlan"/>), its state in Play mode, the checks for a build target
    /// (<see cref="PlatformChecks"/>: the context's and the content's issues together), and "Open in Studio". Every button calls
    /// a public API (<see cref="DataContextBehaviour.Plan"/>, <see cref="ComponentContent.OpenInStudioAsync"/>, <see cref="PlatformChecks.Run"/>).
    /// </summary>
    [CustomEditor(typeof(DataContextBehaviour))]
    public sealed class DataContextBehaviourEditor : UnityEditor.Editor
    {
        private const string TargetPref = "DataCore.ContextInspector.Target";
        private static readonly string[] TargetNames = PlatformChecks.Targets.Select(t => t.Name).ToArray();
        private static readonly HashSet<string> DataExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "csv", "tsv", "json", "jsonl", "ndjson", "geojson", "graphml" };

        private IReadOnlyList<PlatformCheck> _checks;
        private string _checkedPlan;
        private int _checkedTarget = -1;
        private string _checkError;
        private bool _opening;
        private string _openResult;

        /// <summary>The checks shown, for the target last validated (<c>null</c> before).</summary>
        public IReadOnlyList<PlatformCheck> Checks => _checks;

        private static int TargetIndex
        {
            get
            {
                int i = EditorPrefs.GetInt(TargetPref, -1);
                if (i >= 0 && i < TargetNames.Length) return i;
                var active = EditorUserBuildSettings.activeBuildTarget;
                for (int t = 0; t < PlatformChecks.Targets.Count; t++) if (PlatformChecks.Targets[t].Target == active) return t;
                return Array.IndexOf(TargetNames, "Desktop");
            }
            set => EditorPrefs.SetInt(TargetPref, value);
        }

        public override void OnInspectorGUI()
        {
            var b = (DataContextBehaviour)target;
            serializedObject.Update();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("scope"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("contextName"));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Storage", EditorStyles.boldLabel);
            var storage = serializedObject.FindProperty("storage");
            var file = serializedObject.FindProperty("storageFile");
            EditorGUILayout.PropertyField(storage);
            EditorGUILayout.PropertyField(file);
            var mode = (DataStorageMode)storage.enumValueIndex;
            var desktop = DataContextBehaviour.ResolveStorage(mode, file.stringValue, PlatformValidator.Desktop);
            var web = DataContextBehaviour.ResolveStorage(mode, file.stringValue, PlatformValidator.WebGL);
            EditorGUILayout.HelpBox($"Desktop, Android, iOS: {Describe(desktop)}.   WebGL: {Describe(web)}.", MessageType.None);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Content", EditorStyles.boldLabel);
            var content = serializedObject.FindProperty("content");
            EditorGUI.BeginChangeCheck();
            EditorGUILayout.PropertyField(content, new GUIContent("Content", "Loaded in order when the component wakes up; definitions run first. DataAsset, TextAsset or a location (shipped:/…)."), true);
            if (EditorGUI.EndChangeCheck()) FillFormats(content);     // only as part of an edit: drawing never changes the component
            EditorGUILayout.PropertyField(serializedObject.FindProperty("seedPolicy"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("contentVersion"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("connectSources"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("onReady"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("onContentFailed"));
            serializedObject.ApplyModifiedProperties();

            DrawStatus(b);
            DrawButtons(b);
            DrawChecks(b);
        }

        private int _planKey = int.MinValue;
        private string _planJson;
        private int _planSteps;

        /// <summary>
        /// The plan's JSON and step count, rebuilt only when the component changed (its dirty count), not on every repaint:
        /// building the plan reads TextAssets to detect their kind.
        /// </summary>
        private (string Json, int Steps) CachedPlan(DataContextBehaviour b)
        {
            int key = EditorUtility.GetDirtyCount(b) * 31 + b.Content.Count;
            if (key != _planKey || _planJson == null)
            {
                try { var plan = b.Plan; _planJson = plan.ToString(); _planSteps = plan.Steps.Count; }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { _planJson = ex.Message; _planSteps = 0; }
                _planKey = key;
            }
            return (_planJson, _planSteps);
        }

        private static string Describe(DataStorageMode m)
            => m == DataStorageMode.LiteDb ? "LiteDB file" : m == DataStorageMode.Browser ? "browser storage" : "memory";

        /// <summary>A TextAsset data file keeps its format (the extension is gone at run time).</summary>
        private static void FillFormats(SerializedProperty content)
        {
            for (int i = 0; i < content.arraySize; i++)
            {
                var e = content.GetArrayElementAtIndex(i);
                if (!(e.FindPropertyRelative("asset").objectReferenceValue is TextAsset ta)) continue;
                var format = e.FindPropertyRelative("format");
                if (!string.IsNullOrEmpty(format.stringValue)) continue;
                var ext = Path.GetExtension(AssetDatabase.GetAssetPath(ta)).TrimStart('.').ToLowerInvariant();
                if (DataExtensions.Contains(ext)) format.stringValue = ext;
            }
        }

        private void DrawStatus(DataContextBehaviour b)
        {
            EditorGUILayout.Space();
            int steps = b.HasContent ? CachedPlan(b).Steps : 0;
            if (!Application.isPlaying)
            {
                EditorGUILayout.HelpBox(steps == 0
                    ? "No content: the context starts empty (or with what its storage holds)."
                    : $"{steps} step(s) run when the component wakes up (Play mode, players). Components that show data wait until they have run.", MessageType.None);
                return;
            }
            var status = b.ContentStatus;
            EditorGUILayout.LabelField("Content status", status.ToString());
            if (b.StorageNote != null) EditorGUILayout.HelpBox(b.StorageNote, MessageType.Warning);
            if (b.ContentReport != null)
                foreach (var s in b.ContentReport.Steps)
                    EditorGUILayout.LabelField($"  {s.Step?.Location}", s.Status + (s.Note != null ? " — " + s.Note : ""));
            foreach (var p in b.ContentProblems) EditorGUILayout.HelpBox(p, MessageType.Error);
            using (new EditorGUI.DisabledScope(!b.HasContent))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(new GUIContent("Reload content", "Runs the Content list again with its own seed policies: the user's data is kept; unchanged content writes nothing.")))
                    _ = b.ReloadContentAsync(ContentReload.KeepUserData);
                if (GUILayout.Button(new GUIContent("Reload, replacing user data…", "Destructive: the content replaces the data it delivered and re-creates datasets that were removed; edits made in the app are lost."))
                    && EditorUtility.DisplayDialog("Replace user data?", "The content replaces the data it delivered, and datasets that were removed come back. Edits made in the app (and kept in its storage) are lost.", "Replace", "Cancel"))
                    _ = b.ReloadContentAsync(ContentReload.Replace);
            }
            if (status == DataContentStatus.Loading) Repaint();
        }

        private void DrawButtons(DataContextBehaviour b)
        {
            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(_opening))
                    if (GUILayout.Button(new GUIContent("Open in Studio", "Runs this plan in a persistent editor context and opens it in the Studio.")))
                        OpenInStudio(b);
                if (GUILayout.Button(new GUIContent("Export plan…", "Saves the Content list as a content plan JSON file that code and CI can run (DataContentPlan.Parse).")))
                {
                    var path = EditorUtility.SaveFilePanel("Export content plan", Application.dataPath, b.name + ".plan", "json");
                    if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, b.Plan.ToString());
                }
                if (GUILayout.Button(new GUIContent("Import plan…", "Replaces the Content list with a content plan JSON file.")))
                {
                    var path = EditorUtility.OpenFilePanel("Import content plan", Application.dataPath, "json");
                    if (!string.IsNullOrEmpty(path)) ImportPlan(b, File.ReadAllText(path));
                }
            }
            if (_openResult != null) EditorGUILayout.HelpBox(_openResult, MessageType.None);
        }

        /// <summary>Replaces the component's Content list with a plan's JSON (undoable).</summary>
        public static void ImportPlan(DataContextBehaviour b, string json)
        {
            DataContentPlan plan;
            try { plan = DataContentPlan.Parse(json); }
            catch (FormatException ex) { Debug.LogError("[DataCore] Not a content plan: " + ex.Message, b); return; }
            Undo.RecordObject(b, "Import content plan");
            b.Plan = plan;
            EditorUtility.SetDirty(b);
        }

        private async void OpenInStudio(DataContextBehaviour b)
        {
            _opening = true;
            try
            {
                var (ctx, report) = await ComponentContent.OpenInStudioAsync(b);
                _openResult = $"Opened '{ctx.Name}' in the Studio: {report}.";
            }
            catch (Exception ex) { Debug.LogException(ex, b); _openResult = "Could not open: " + ex.Message; }
            finally { _opening = false; if (this) Repaint(); }
        }

        private void DrawChecks(DataContextBehaviour b)
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Checks for a build target", EditorStyles.boldLabel);
            int t = EditorGUILayout.Popup("Target", TargetIndex, TargetNames);
            if (t != TargetIndex) TargetIndex = t;
            var planJson = CachedPlan(b).Json;
            bool stale = _checkedTarget != t || _checkedPlan != planJson;
            // Checks read the content's files: they run when asked, never by themselves.
            if (GUILayout.Button(new GUIContent("Validate for target", "Checks the context (in Play mode) and this component's content for the target.")))
                Validate(b, t, planJson);
            else if (_checks == null) EditorGUILayout.HelpBox("Press Validate to check this content for the target.", MessageType.None);
            else if (stale) EditorGUILayout.HelpBox("The content or the target changed since the last check.", MessageType.None);
            if (_checkError != null) EditorGUILayout.HelpBox(_checkError, MessageType.Error);
            if (_checks != null) PlatformChecks.Draw(_checks, TargetNames[_checkedTarget]);
        }

        /// <summary>Runs the checks for <see cref="PlatformChecks.Targets"/>[<paramref name="targetIndex"/>] (the Inspector's Validate button).</summary>
        public IReadOnlyList<PlatformCheck> Validate(DataContextBehaviour b, int targetIndex, string planJson = null)
        {
            _checkError = null;
            try
            {
                var ctx = Application.isPlaying ? b.Context : null;      // outside Play mode the component has no context; none is created
                _checks = PlatformChecks.Run(PlatformChecks.Targets[targetIndex].Target, ctx, new[] { b.ToContentSet() });
                AddAssetIssues(b);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _checks = Array.Empty<PlatformCheck>();
                _checkError = "The checks could not run: " + ex.Message;
            }
            _checkedTarget = targetIndex;
            _checkedPlan = planJson ?? b.Plan.ToString();
            return _checks;
        }

        /// <summary>Assets the component carries are not checked by location; their import issues are shown instead.</summary>
        private void AddAssetIssues(DataContextBehaviour b)
        {
            var extra = new List<PlatformCheck>();
            foreach (var e in b.Content.Where(e => e != null))
            {
                if (e.asset is DataAsset da)
                {
                    foreach (var i in da.Issues)
                        extra.Add(new PlatformCheck(PlatformChecks.Content, new PlatformIssue("format", da.name, PlatformIssueSeverity.Warning, i)));
                    if (da.Format == null)
                        extra.Add(new PlatformCheck(PlatformChecks.Content, new PlatformIssue("format", da.name, PlatformIssueSeverity.Error, "could not be read when imported.")));
                    if (da.Ship == ShipMode.None)
                        extra.Add(new PlatformCheck(PlatformChecks.Content, new PlatformIssue("location", da.name, PlatformIssueSeverity.Error, "ships as None (editor only): players cannot load it.", "set 'Ship as' to Embedded or StreamingAssets in its import settings")));
                }
                else if (e.asset is TextAsset ta)
                    extra.AddRange(ContentValidator.ScanText(ta.name, ta.text ?? "").Select(i => new PlatformCheck(PlatformChecks.Content, i)));
                else if (e.asset != null)
                    extra.Add(new PlatformCheck(PlatformChecks.Content, new PlatformIssue("format", e.asset.name, PlatformIssueSeverity.Error, $"is a {e.asset.GetType().Name}; content takes a DataAsset or a TextAsset.")));
            }
            if (extra.Count > 0) _checks = _checks.Concat(extra).OrderByDescending(c => c.Issue.Severity).ToList();
        }
    }
}
