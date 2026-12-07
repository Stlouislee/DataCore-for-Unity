using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Editor.Studio
{
    /// <summary>One editor tool: a tab of the studio (SPEC §16). Tools only call public DataCore APIs.</summary>
    internal interface IStudioTool
    {
        string Title { get; }
        void Draw(StudioState state);
    }

    /// <summary>What the tools share: the context they work on, the selected dataset, the status line.</summary>
    internal sealed class StudioState
    {
        public DataContext Context;
        public string Dataset;
        public Plan.PlanNode CurrentPlan;
        public string Status;
        public bool StatusIsError;
        /// <summary>Contexts the studio opened (projects, scratch); disposed with the window.</summary>
        public readonly List<DataContext> Owned = new List<DataContext>();

        public void Info(string message) { Status = message; StatusIsError = false; }
        public void Fail(Exception ex) { Status = ex.Message; StatusIsError = true; }

        /// <summary>Runs an action; errors go to the status line instead of breaking the editor (SPEC §16-19 异常安全).</summary>
        public void Try(Action action, string done = null)
        {
            try { action(); if (done != null) Info(done); }
            catch (Exception ex) when (!(ex is ExitGUIException)) { Fail(ex); }
        }

        public IReadOnlyList<string> DatasetNames => Context == null ? Array.Empty<string>() : Context.Datasets.All.Select(d => d.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// DataCore Studio: the editor tools of SPEC §16 on any live context (play mode) or a project opened
    /// in the editor. Everything a tab does is available as API (DataContext, DataBrowser, DataDefinitions,
    /// PlatformValidator, context.Diagnostics, DataProject …); the windows add no data contract of their own.
    /// </summary>
    public sealed class DataCoreStudio : EditorWindow
    {
        private readonly StudioState _state = new StudioState();
        private IStudioTool[] _tools;
        private int _tab;
        private Vector2 _scroll;

        public static readonly string[] ToolNames =
        {
            "Explorer", "Connections", "Schema", "Inspector", "Graph", "Profiler", "Query", "Debugger",
            "Dataflow", "Parameters", "Selections", "Workspaces", "Bindings", "Monitor", "Platform", "Project"
        };

        [MenuItem("Window/DataCore/Studio", false, 0)] public static void OpenStudio() => Open(null);
        [MenuItem("Window/DataCore/Data Explorer", false, 20)] private static void M0() => Open("Explorer");
        [MenuItem("Window/DataCore/Connection Manager", false, 21)] private static void M1() => Open("Connections");
        [MenuItem("Window/DataCore/Schema Designer", false, 22)] private static void M2() => Open("Schema");
        [MenuItem("Window/DataCore/Data Inspector", false, 23)] private static void M3() => Open("Inspector");
        [MenuItem("Window/DataCore/Graph Inspector", false, 24)] private static void M4() => Open("Graph");
        [MenuItem("Window/DataCore/Data Profiler", false, 25)] private static void M5() => Open("Profiler");
        [MenuItem("Window/DataCore/Query Builder", false, 26)] private static void M6() => Open("Query");
        [MenuItem("Window/DataCore/Query Debugger", false, 27)] private static void M7() => Open("Debugger");
        [MenuItem("Window/DataCore/Dataflow Designer", false, 28)] private static void M8() => Open("Dataflow");
        [MenuItem("Window/DataCore/Parameter Inspector", false, 29)] private static void M9() => Open("Parameters");
        [MenuItem("Window/DataCore/Selection Inspector", false, 30)] private static void M10() => Open("Selections");
        [MenuItem("Window/DataCore/Workspace Manager", false, 31)] private static void M11() => Open("Workspaces");
        [MenuItem("Window/DataCore/Binding Inspector", false, 32)] private static void M12() => Open("Bindings");
        [MenuItem("Window/DataCore/Runtime Monitor", false, 33)] private static void M13() => Open("Monitor");
        [MenuItem("Window/DataCore/Platform Validator", false, 34)] private static void M14() => Open("Platform");
        [MenuItem("Window/DataCore/Project Manager", false, 35)] private static void M15() => Open("Project");

        public static DataCoreStudio Open(string tool)
        {
            var w = GetWindow<DataCoreStudio>("DataCore Studio");
            if (tool != null) w.Select(tool);
            w.Show();
            return w;
        }

        /// <summary>Switches to a tool by name (see <see cref="ToolNames"/>).</summary>
        public void Select(string tool)
        {
            int i = Array.IndexOf(ToolNames, tool);
            if (i < 0) throw new ArgumentException($"Unknown tool '{tool}'.");
            _tab = i;
            Repaint();
        }

        public string SelectedTool => ToolNames[_tab];

        /// <summary>The context the tools act on.</summary>
        public DataContext Context
        {
            get => _state.Context;
            set { _state.Context = value; _state.Dataset = null; Repaint(); }
        }

        /// <summary>Takes ownership of a context the studio opened; it is disposed with the window.</summary>
        internal void Own(DataContext c) { _state.Owned.Add(c); Context = c; }

        private void OnEnable()
        {
            _tools = new IStudioTool[]
            {
                new ExplorerTool(), new ConnectionsTool(), new SchemaTool(), new InspectorTool(), new GraphTool(), new ProfilerTool(),
                new QueryTool(), new DebuggerTool(), new DataflowTool(), new ParametersTool(), new SelectionsTool(), new WorkspacesTool(),
                new BindingsTool(), new MonitorTool(), new PlatformTool(), new ProjectTool()
            };
            EditorApplication.playModeStateChanged += OnPlayMode;
        }

        private void OnDisable()
        {
            EditorApplication.playModeStateChanged -= OnPlayMode;
            foreach (var c in _state.Owned) { try { c.Dispose(); } catch (Exception ex) { Debug.LogException(ex); } }
            _state.Owned.Clear();
        }

        private void OnPlayMode(PlayModeStateChange change)
        {
            // Contexts of a finished play session are gone.
            if (_state.Context != null && !DataContext.Live.Contains(_state.Context)) Context = null;
            Repaint();
        }

        private void OnInspectorUpdate()
        {
            if (EditorApplication.isPlaying && (_tab == Array.IndexOf(ToolNames, "Monitor") || _tab == Array.IndexOf(ToolNames, "Selections"))) Repaint();
        }

        private void OnGUI()
        {
            DrawContextBar();
            _tab = GUILayout.SelectionGrid(_tab, ToolNames, 8, EditorStyles.toolbarButton);
            EditorGUILayout.Space();
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            if (_state.Context == null && ToolNames[_tab] != "Project" && ToolNames[_tab] != "Bindings")
                EditorGUILayout.HelpBox("Choose a context above: a live one (enter play mode), a new scratch context, or open a project (Project tab).", MessageType.Info);
            else
            {
                try { _tools[_tab].Draw(_state); }
                catch (ExitGUIException) { throw; }
                catch (Exception ex) { _state.Fail(ex); }
            }
            EditorGUILayout.EndScrollView();
            if (!string.IsNullOrEmpty(_state.Status))
                EditorGUILayout.HelpBox(_state.Status, _state.StatusIsError ? MessageType.Error : MessageType.Info);
        }

        private void DrawContextBar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            var live = DataContext.Live.Where(c => !c.Name?.StartsWith("workspace:", StringComparison.Ordinal) ?? true).ToList();
            var labels = live.Select((c, i) => $"{c.Name ?? "context"} #{i + 1}{(_state.Owned.Contains(c) ? " (editor)" : "")}").ToArray();
            int current = live.IndexOf(_state.Context);
            int chosen = EditorGUILayout.Popup(current, labels, EditorStyles.toolbarPopup, GUILayout.Width(240));
            if (chosen != current && chosen >= 0) Context = live[chosen];
            if (GUILayout.Button("New scratch context", EditorStyles.toolbarButton, GUILayout.Width(140)))
                Own(DataContext.Create(new DataContextOptions { Name = "editor" }));
            GUILayout.FlexibleSpace();
            if (_state.Context != null) GUILayout.Label($"{_state.Context.Datasets.All.Count()} datasets · storage {_state.Context.StorageInfo.Name}", EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();
        }
    }

    /// <summary>Small IMGUI helpers shared by the tools.</summary>
    internal static class Gui
    {
        public static string DatasetPopup(StudioState s, string label, string current, Func<Dataset, bool> filter = null)
        {
            var names = s.Context.Datasets.All.Where(d => filter == null || filter(d)).Select(d => d.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            int i = Math.Max(0, Array.IndexOf(names, current));
            if (names.Length == 0) { EditorGUILayout.LabelField(label, "(no datasets)"); return null; }
            return names[EditorGUILayout.Popup(label, i, names)];
        }

        public static void Table(Plan.QueryResult r, int maxRows = 200, Action<int> onSelect = null, int selected = -1)
        {
            if (r == null) return;
            EditorGUILayout.BeginHorizontal();
            foreach (var f in r.Schema.Fields) GUILayout.Label(f.Name + " : " + f.Type, EditorStyles.boldLabel, GUILayout.Width(140));
            EditorGUILayout.EndHorizontal();
            for (int i = 0; i < Math.Min(maxRows, r.Count); i++)
            {
                EditorGUILayout.BeginHorizontal(i == selected ? EditorStyles.helpBox : GUIStyle.none);
                for (int c = 0; c < r.Schema.Fields.Count; c++)
                    GUILayout.Label(Show(r.Rows[i][c]), GUILayout.Width(140));
                if (onSelect != null && GUILayout.Button("›", GUILayout.Width(22))) onSelect(i);
                EditorGUILayout.EndHorizontal();
            }
            if (r.Count > maxRows) EditorGUILayout.LabelField($"… {r.Count - maxRows} more rows");
        }

        public static string Show(object v)
        {
            var s = v == null ? "∅" : DataValues.ToCanonicalString(v);
            return s.Length > 60 ? s.Substring(0, 57) + "…" : s;
        }

        public static void Header(string text) { EditorGUILayout.Space(); EditorGUILayout.LabelField(text, EditorStyles.boldLabel); }
    }
}
