using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Editor.Studio
{
    /// <summary>Binding Inspector (SPEC §16): every DataCore component in the open scenes, with its mapping editable in place.</summary>
    internal sealed class BindingsTool : IStudioTool
    {
        public string Title => "Bindings";
        private readonly Dictionary<int, bool> _open = new Dictionary<int, bool>();
        private readonly Dictionary<int, UnityEditor.Editor> _editors = new Dictionary<int, UnityEditor.Editor>();

        /// <summary>The DataCore components of the loaded scenes (contexts and everything bound to one).</summary>
        public static IReadOnlyList<MonoBehaviour> Find()
            => Resources.FindObjectsOfTypeAll<MonoBehaviour>()
                .Where(b => (b is DataCoreBehaviour || b is DataContextBehaviour) && b.gameObject.scene.IsValid() && (b.hideFlags & HideFlags.HideInHierarchy) == 0)
                .OrderBy(b => b.gameObject.name).ToList();

        public void Draw(StudioState s)
        {
            var all = Find();
            if (all.Count == 0) { EditorGUILayout.HelpBox("No DataCore components in the open scenes.", MessageType.Info); return; }
            foreach (var b in all)
            {
                int id = b.GetInstanceID();
                _open.TryGetValue(id, out bool open);
                EditorGUILayout.BeginHorizontal();
                _open[id] = EditorGUILayout.Foldout(open, $"{b.gameObject.name} · {b.GetType().Name}", true);
                if (GUILayout.Button("Select", GUILayout.Width(60))) Selection.activeObject = b;
                EditorGUILayout.EndHorizontal();
                if (!_open[id]) continue;
                _editors.TryGetValue(id, out var ed);
                UnityEditor.Editor.CreateCachedEditor(b, null, ref ed);
                _editors[id] = ed;
                EditorGUI.indentLevel++;
                ed.OnInspectorGUI();
                EditorGUI.indentLevel--;
            }
        }
    }

    /// <summary>Runtime Monitor (SPEC §16, §3 可观测性): subscriptions, jobs, updates, resources, query timings, events.</summary>
    internal sealed class MonitorTool : IStudioTool
    {
        public string Title => "Monitor";
        public void Draw(StudioState s)
        {
            var r = s.Context.Diagnostics.Snapshot();
            EditorGUILayout.LabelField("Datasets", r.Datasets.ToString());
            EditorGUILayout.LabelField("Change subscribers", r.ChangeSubscribers.ToString());
            EditorGUILayout.LabelField("Memory (estimate)", $"data ~{r.EstimatedDataBytes / 1024} KB · cached results {r.CachedResultBytes / 1024} KB");
            EditorGUILayout.LabelField("Queries", $"{r.QueriesExecuted} · p50 {r.Timings.P50Ms:0.##} ms · p95 {r.Timings.P95Ms:0.##} ms · max {r.Timings.MaxMs:0.##} ms");
            EditorGUILayout.LabelField("Frame", $"{r.PendingFrameWork} pending · last {r.LastFrameMs:0.##} ms");
            Gui.Header($"Views ({r.Views.Count})");
            foreach (var v in r.Views) EditorGUILayout.LabelField(v.Name, $"{v.State} · {v.Rows} rows · {v.Subscribers} subs · {v.ComputeCount} computes · {v.LastDuration.TotalMilliseconds:0.#} ms{(v.IsStale ? " · stale" : "")}");
            Gui.Header($"Jobs ({r.ActiveJobs} active)");
            foreach (var j in r.Jobs) EditorGUILayout.LabelField(j);
            Gui.Header("Updates per minute");
            foreach (var kv in r.UpdatesPerMinute.OrderByDescending(x => x.Value)) EditorGUILayout.LabelField(kv.Key, kv.Value.ToString());
            Gui.Header("Sources & streams");
            foreach (var x in r.Sources.Concat(r.Streams)) EditorGUILayout.LabelField(x);
            Gui.Header("Slowest queries");
            foreach (var q in r.Timings.Slowest) EditorGUILayout.LabelField(q, EditorStyles.miniLabel);
            Gui.Header("Events");
            foreach (var e in r.RecentEvents.AsEnumerable().Reverse().Take(30)) EditorGUILayout.LabelField(e.ToString(), EditorStyles.miniLabel);
            if (GUILayout.Button("Copy snapshot as JSON")) EditorGUIUtility.systemCopyBuffer = r.ToJson().ToJson(true);
        }
    }

    /// <summary>
    /// Platform Validator (SPEC §16, DX K8): for a target, what the context uses that the target cannot run and what is
    /// wrong with the declared content (locations, budgets, formats, connections, secrets …), in one list
    /// (<see cref="PlatformChecks"/>). Works without a context: then only the content is checked.
    /// </summary>
    internal sealed class PlatformTool : IStudioTool
    {
        public string Title => "Platform";
        private int _target;
        private IReadOnlyList<PlatformCheck> _checks;
        private DataContext _checked;
        private int _declared;

        /// <summary>The last checks drawn (tests).</summary>
        internal IReadOnlyList<PlatformCheck> Checks => _checks;

        public void Draw(StudioState s)
        {
            var names = PlatformChecks.Targets.Select(x => x.Name).ToArray();
            int t = EditorGUILayout.Popup("Target", _target, names);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Content", _declared == 0 ? "none declared" : $"{_declared} items declared");
            if (GUILayout.Button("Edit…", GUILayout.Width(60))) SettingsService.OpenProjectSettings("Project/DataCore");
            EditorGUILayout.EndHorizontal();
            // Checks (and the declared content, which may call providers and read files) are refreshed on change or on request, not every repaint.
            if (t != _target || _checks == null || _checked != s.Context || GUILayout.Button("Check again"))
            {
                _target = t;
                _checked = s.Context;
                try
                {
                    _declared = DataContentBuild.Declared().Sum(d => d.Items.Count);
                    _checks = PlatformChecks.Run(PlatformChecks.Targets[_target].Target, s.Context);
                }
                catch (Exception ex) when (!(ex is ExitGUIException)) { _checks = Array.Empty<PlatformCheck>(); s.Fail(ex); }
            }
            if (s.Context == null) EditorGUILayout.HelpBox("No context chosen: only the declared content is checked.", MessageType.None);
            PlatformChecks.Draw(_checks, names[_target]);
        }
    }

    /// <summary>Project Manager (SPEC §16): save, open (import) and export DataProjects and definition files.</summary>
    public sealed class ProjectTool : IStudioTool
    {
        public string Title => "Project";
        void IStudioTool.Draw(StudioState s) => Draw(s);
        private string _path = "";

        internal void Draw(StudioState s)
        {
            EditorGUILayout.BeginHorizontal();
            _path = EditorGUILayout.TextField("Project folder", _path);
            if (GUILayout.Button("…", GUILayout.Width(30)))
            {
                var p = EditorUtility.SaveFolderPanel("DataProject folder", Application.dataPath, "MyData.dcproject");
                if (!string.IsNullOrEmpty(p)) _path = p;
            }
            EditorGUILayout.EndHorizontal();
            bool exists = !string.IsNullOrWhiteSpace(_path) && File.Exists(Path.Combine(_path, "manifest.json"));
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(s.Context == null || string.IsNullOrWhiteSpace(_path)))
                if (GUILayout.Button(exists ? "Save (overwrite)" : "Save"))
                    s.Try(() => Report(s, Save(s.Context, _path), $"Saved to {_path}. Runtime: DataProject.Open(path)."));
            using (new EditorGUI.DisabledScope(!exists))
                if (GUILayout.Button("Open (import)"))
                    s.Try(() =>
                    {
                        s.Context = EditorDataContexts.OpenProject(_path, out var problems);
                        s.Dataset = null;
                        const string done = "Opened in an editor context (kept across reloads; the folder changes only when you save). Sources are not connected: Connections → Connect sources.";
                        if (problems.Count == 0) s.Info(done);
                        else s.Warn($"Opened with {problems.Count} problem(s); what could not be restored is kept and saved again as it was:\n- " + string.Join("\n- ", problems));
                    });
            using (new EditorGUI.DisabledScope(s.Context == null))
                if (GUILayout.Button("Export copy…"))
                {
                    var p = EditorUtility.SaveFolderPanel("Export DataProject", Application.dataPath, "Export.dcproject");
                    if (!string.IsNullOrEmpty(p)) s.Try(() => Report(s, Save(s.Context, p), $"Exported to {p}."));
                }
            EditorGUILayout.EndHorizontal();

            Gui.Header("Definitions (schemas, queries, dataflows, connections — no data, no secrets)");
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(s.Context == null))
                if (GUILayout.Button("Export definitions…"))
                {
                    var p = EditorUtility.SaveFilePanel("Definitions", Application.dataPath, "datacore.definitions", "json");
                    if (!string.IsNullOrEmpty(p)) s.Try(() =>
                    {
                        var defs = DataDefinitions.Capture(s.Context);
                        File.WriteAllText(p, defs.ToJson(s.Context.Types).ToJson(true));
                        Report(s, defs.Warnings, "Saved; at runtime: DataDefinitions.Parse(text).Apply(context).");
                    });
                }
            using (new EditorGUI.DisabledScope(s.Context == null))
                if (GUILayout.Button("Apply definitions…"))
                {
                    var p = EditorUtility.OpenFilePanel("Definitions", Application.dataPath, "json");
                    if (!string.IsNullOrEmpty(p)) s.Try(() =>
                    {
                        var defs = DataDefinitions.Parse(File.ReadAllText(p), s.Context.Types);
                        var ctx = s.Context;
                        _apply = EditorOperation.Start("Applying definitions", ct => defs.ApplyAsync(ctx, null, ct), t =>
                        {
                            if (t.IsFaulted) s.Fail(t.Exception.InnerException ?? t.Exception);
                            else if (!t.IsCanceled) { var problems = ((System.Threading.Tasks.Task<IReadOnlyList<string>>)t).Result; s.Info(problems.Count == 0 ? "Applied." : string.Join("\n", problems)); }
                        }, s.Repaint);
                    });
                }
            EditorGUILayout.EndHorizontal();
            if (_apply?.IsRunning == true) EditorGUILayout.HelpBox($"{_apply.Label}… {_apply.Elapsed.TotalSeconds:0.0} s", MessageType.None);
            _deterministic = EditorGUILayout.ToggleLeft(new GUIContent("Deterministic save (version control: same content, same bytes)", "ProjectSaveOptions.Deterministic"), _deterministic);
        }

        private EditorOperation _apply;
        private static bool _deterministic = true;

        /// <summary>Saves a context as a DataProject in a folder (the same call the runtime uses), with its sources (credential keys, never secrets).</summary>
        public static IReadOnlyList<string> Save(DataContext context, string folder) => Save(context, folder, new ProjectSaveOptions { Deterministic = _deterministic });

        /// <returns>What was left out because it looked like a secret.</returns>
        public static IReadOnlyList<string> Save(DataContext context, string folder, ProjectSaveOptions options)
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(folder));
            var warnings = DataProject.Save(context, Path.GetFileName(folder), fileSystem: new ManagedFileSystem(parent), options: options);
            if (folder.Replace('\\', '/').StartsWith(Application.dataPath, StringComparison.Ordinal)) AssetDatabase.Refresh();
            return warnings;
        }

        private static void Report(StudioState s, IReadOnlyList<string> warnings, string done)
        {
            if (warnings.Count == 0) s.Info(done);
            else s.Warn(done + "\nNot saved because they looked like secrets (use a credential key):\n- " + string.Join("\n- ", warnings));
        }

        public static DataContext Open(string folder)
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(folder));
            return DataProject.Open(Path.GetFileName(folder), new ManagedFileSystem(parent), new DataContextOptions { Name = "editor:" + Path.GetFileName(folder) });
        }
    }
}
