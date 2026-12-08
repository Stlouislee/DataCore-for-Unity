using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AroAro.DataCore.Editor
{
    /// <summary>
    /// The editor side of <see cref="DataContextBehaviour"/>'s content plan (DX K7, K9): the plans of the components in the
    /// build's scenes are declared to <see cref="DataContentBuild"/> (so content declared on a component ships and is
    /// validated), and "Open in Studio" runs a component's plan in a persistent editor context.
    /// </summary>
    [InitializeOnLoad]
    public static class ComponentContent
    {
        private static readonly Dictionary<string, (DateTime Written, List<ContentSet> Sets)> FileCache = new Dictionary<string, (DateTime, List<ContentSet>)>(StringComparer.OrdinalIgnoreCase);
        private static string _scriptGuid;

        static ComponentContent()
        {
            DataContentBuild.AddProvider(() => InScenes());
        }

        /// <summary>
        /// The content (<see cref="DataContextBehaviour.ToContentSet"/>) of every <see cref="DataContextBehaviour"/> with content in
        /// <paramref name="scenePaths"/> (default: the enabled scenes of the build settings). Open scenes are read as they are now,
        /// unsaved edits included; others from disk, and only when the scene file mentions the component. Components in prefabs
        /// that are not in a scene are not found: declare their content with <see cref="DataContentBuild.Register"/>.
        /// </summary>
        public static IReadOnlyList<ContentSet> InScenes(IEnumerable<string> scenePaths = null)
        {
            var list = new List<ContentSet>();
            var paths = (scenePaths ?? EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path)).Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList();
            if (paths.Count == 0) return list;
            foreach (var path in paths)
            {
                var open = SceneManager.GetSceneByPath(path);
                if (open.IsValid() && open.isLoaded) { list.AddRange(From(open)); continue; }
                list.AddRange(FromFile(path));
            }
            return list;
        }

        /// <summary>The content of the components with content in a loaded (or preview) scene.</summary>
        public static IReadOnlyList<ContentSet> From(Scene scene)
            => scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<DataContextBehaviour>(true))
                .Where(b => b && b.HasContent).Select(b => b.ToContentSet()).Where(s => !s.IsEmpty).ToList();

        private static IEnumerable<ContentSet> FromFile(string path)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) return Array.Empty<ContentSet>();
            var written = File.GetLastWriteTimeUtc(full);
            foreach (var dep in AssetDatabase.GetDependencies(path, true))
                if (dep.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && File.Exists(dep))
                {
                    var t = File.GetLastWriteTimeUtc(dep);
                    if (t > written) written = t;
                }
            if (FileCache.TryGetValue(full, out var cached) && cached.Written == written) return cached.Sets;
            var sets = new List<ContentSet>();
            var guid = ScriptGuid();
            // Cheap first: a scene without the component's script is not opened.
            if (guid != null && Mentions(path, full, guid))
            {
                var preview = EditorSceneManager.OpenPreviewScene(path);
                try { sets.AddRange(From(preview)); }
                finally { EditorSceneManager.ClosePreviewScene(preview); }
            }
            FileCache[full] = (written, sets);
            return sets;
        }

        /// <summary>
        /// Whether a scene can hold the component: its file names the script, or a prefab it uses does (a prefab instance
        /// without overrides is only a reference to the prefab in the scene file).
        /// </summary>
        private static bool Mentions(string path, string full, string guid)
        {
            if (File.ReadAllText(full).Contains(guid)) return true;
            foreach (var dep in AssetDatabase.GetDependencies(path, true))
            {
                if (!dep.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                var file = Path.GetFullPath(dep);
                if (File.Exists(file) && File.ReadAllText(file).Contains(guid)) return true;
            }
            return false;
        }

        private static string ScriptGuid()
        {
            if (_scriptGuid != null) return _scriptGuid;
            foreach (var g in AssetDatabase.FindAssets("DataContextBehaviour t:MonoScript"))
            {
                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(g));
                if (script != null && script.GetClass() == typeof(DataContextBehaviour)) return _scriptGuid = g;
            }
            return null;
        }

        /// <summary>The name of the editor context "Open in Studio" uses for a component.</summary>
        public static string ContextName(DataContextBehaviour component)
            => "plan:" + (component.gameObject.scene.IsValid() && !string.IsNullOrEmpty(component.gameObject.scene.name) ? component.gameObject.scene.name + "/" : "") + component.name;

        /// <summary>
        /// Runs the component's plan in a fresh persistent scratch context (<see cref="EditorDataContexts"/>, kept across domain
        /// reloads; an earlier one for the same component is replaced) and, with <paramref name="show"/>, opens it in the Studio.
        /// Content is read from its project sources; connections are registered detached unless the plan connects them.
        /// Problems are logged and in the report; nothing throws for bad content.
        /// </summary>
        public static async Task<(DataContext Context, ContentPlanReport Report)> OpenInStudioAsync(DataContextBehaviour component, bool show = true, CancellationToken ct = default)
        {
            if (component == null) throw new ArgumentNullException(nameof(component));
            var name = ContextName(component);
            var earlier = EditorDataContexts.Entries.FirstOrDefault(e => e.Kind == EditorContextKind.Scratch && e.Name == name && e.Context != null);
            if (earlier != null) EditorDataContexts.Close(earlier.Context);
            var ctx = EditorDataContexts.OpenScratch(name);
            var report = await component.RunPlanAsync(ctx, null, ct);
            foreach (var p in report.Problems) Debug.LogWarning($"[DataCore] {name}: {p}", component);
            if (show)
            {
                var studio = Studio.DataCoreStudio.Open("Explorer");
                studio.Context = ctx;
                studio.Repaint();
            }
            return (ctx, report);
        }
    }
}
