using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore.Editor;
using AroAro.DataCore.Model;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace AroAro.DataCore.Tests
{
    /// <summary>Hosts an Inspector so its IMGUI runs inside a real OnGUI.</summary>
    internal sealed class InspectorHostWindow : EditorWindow
    {
        public UnityEditor.Editor Inspector;
        public Exception Error;
        public int Draws;

        private void OnGUI()
        {
            if (Inspector == null) return;
            try { Inspector.OnInspectorGUI(); Draws++; }
            catch (ExitGUIException) { throw; }
            catch (Exception ex) { Error ??= ex; }
        }
    }

    /// <summary>
    /// CHECKLIST 10D-03 (EditMode): the <c>DataContextBehaviour</c> Inspector draws without exceptions and shows the checks for a
    /// target (10F-02's Inspector half); "Open in Studio" gives a context whose datasets match the plan; and a component's plan
    /// in a build scene reaches <c>DataContentBuild.Declared()</c> and <c>Prepare</c>.
    /// </summary>
    public sealed class ContentPlanEditorTests
    {
        private const string CitiesCsv = "id,name,pop\nakl,Auckland,1700\nwlg,Wellington,210\n";
        private readonly List<Object> _created = new List<Object>();
        private string _temp;

        private static string Definitions()
        {
            var defs = new DataDefinitions();
            defs.Tables["cities"] = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int32).Build();
            defs.Queries["big"] = Plan.Query.From("cities").Plan;
            return defs.ToJson().ToJson();
        }

        private TextAsset Text(string name, string text)
        {
            var t = new TextAsset(text) { name = name };
            _created.Add(t);
            return t;
        }

        private DataContextBehaviour Component(string name, params DataContentEntry[] entries)
        {
            var go = new GameObject(name);
            _created.Add(go);
            var b = go.AddComponent<DataContextBehaviour>();
            b.Content.AddRange(entries);
            return b;
        }

        [SetUp]
        public void SetUp()
        {
            _temp = Path.Combine(Path.GetTempPath(), "dc-p10d-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temp);
            File.WriteAllText(Path.Combine(_temp, "towns.csv"), "id,name\nt1,Taupo\nt2,Nelson\n");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var o in _created) if (o) Object.DestroyImmediate(o);
            _created.Clear();
            try { Directory.Delete(_temp, true); } catch (IOException) { }
        }

        private static IEnumerator Wait(Task task, float seconds = 30f)
        {
            var end = DateTime.UtcNow.AddSeconds(seconds);
            while (!task.IsCompleted && DateTime.UtcNow < end) yield return null;
            Assert.IsTrue(task.IsCompleted, "the task did not finish in time");
            if (task.IsFaulted) throw task.Exception.GetBaseException();
        }

        [UnityTest]
        public IEnumerator The_Inspector_Draws_Without_Exceptions_And_Shows_The_Checks_For_A_Target()
        {
            var b = Component("inspected",
                new DataContentEntry(Text("defs", Definitions())),
                new DataContentEntry(Text("cities", CitiesCsv)) { key = "id" },
                new DataContentEntry("persistent:/import.csv", ContentEntryKind.Data),
                new DataContentEntry("shipped:/towns.csv", ContentEntryKind.Data) { source = Path.Combine(_temp, "towns.csv") });
            var inspector = (DataContextBehaviourEditor)UnityEditor.Editor.CreateEditor(b);
            _created.Add(inspector);
            Assert.IsInstanceOf<DataContextBehaviourEditor>(inspector);

            // Every target's checks run (what the Validate button does); WebGL has no file system for persistent:/import.csv.
            for (int t = 0; t < PlatformChecks.Targets.Count; t++) Assert.IsNotNull(inspector.Validate(b, t));
            var webgl = inspector.Validate(b, PlatformChecks.Targets.Select(x => x.Name).ToList().IndexOf("WebGL"));
            Assert.IsTrue(webgl.Any(c => c.Origin == PlatformChecks.Content && c.Issue.Name == "persistent:/import.csv" && c.Issue.Severity == PlatformIssueSeverity.Error),
                string.Join("\n", webgl));
            Assert.IsFalse(webgl.Any(c => c.Issue.Name != null && c.Issue.Name.Contains("towns") && c.Issue.Severity == PlatformIssueSeverity.Error), string.Join("\n", webgl));

            // Draw it in a real OnGUI (layout and repaint).
            LogAssert.ignoreFailingMessages = true;                                          // batch mode without graphics may log that windows cannot render
            var host = ScriptableObject.CreateInstance<InspectorHostWindow>();
            var drawn = (DataContextBehaviourEditor)UnityEditor.Editor.CreateEditor(b);          // a fresh Inspector: nothing checked yet
            _created.Add(drawn);
            int dirty = EditorUtility.GetDirtyCount(b);
            try
            {
                host.Inspector = drawn;
                host.Show();
                for (int frame = 0; frame < 120 && host.Draws < 2; frame++)
                {
                    host.SendEvent(new Event { type = EventType.Layout });
                    host.SendEvent(new Event { type = EventType.Repaint });
                    host.Repaint();
                    yield return null;
                }
                Assert.IsNull(host.Error, host.Error?.ToString());
            }
            finally { host.Close(); LogAssert.ignoreFailingMessages = false; }
            Assert.IsNull(host.Error, host.Error?.ToString());
            // Without a graphics device (-nographics) the editor never calls OnGUI; run with graphics to draw it.
            if (host.Draws == 0 && SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("No graphics device: the checks ran, the IMGUI was not drawn (run without -nographics to draw it).");
            Assert.Greater(host.Draws, 0, "the Inspector was not drawn");
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(b), "drawing does not change the component");
            Assert.IsNull(drawn.Checks, "checks run when asked, not on the first draw");
        }

        // ── review fixes ───────────────────────────────────────────

        [Test]
        public void A_Stale_Mount_From_Another_Session_Is_Started_Again()
        {
            Assume.That(!ShippedContent.IsMounted, "shipped content is mounted in this session");
            var saved = DataContextBehaviour.Mounting;
            try
            {
                var stale = Task.FromResult<AroAro.DataCore.Platform.IFileSystem>(null);    // finished, but nothing is mounted any more
                DataContextBehaviour.Mounting = stale;
                var fresh = DataContextBehaviour.MountTask();
                Assert.AreNotSame(stale, fresh);
                fresh.ContinueWith(t => _ = t.Exception);                                  // there is no shipped folder in the test host
                DataContextBehaviour.ResetStatics();                                          // what Enter Play Mode runs (SubsystemRegistration)
                Assert.IsNull(DataContextBehaviour.Mounting);
            }
            finally { DataContextBehaviour.Mounting = saved; }
        }

        [Test]
        public void A_Bad_Plan_File_Is_Reported_Not_Thrown_Into_The_Inspector()
        {
            var b = Component("import", new DataContentEntry("shipped:/keep.csv", ContentEntryKind.Data));
            foreach (var json in new[] { "{\"format\":5}", "{\"format\":\"datacore-content-plan\",\"version\":\"abc\"}", "{\"format\":\"datacore-content-plan\",\"steps\":[{\"location\":\"a\",\"key\":[1,{}]}]}" })
            {
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("Not a content plan"));
                Assert.DoesNotThrow(() => DataContextBehaviourEditor.ImportPlan(b, json));
            }
            Assert.AreEqual("shipped:/keep.csv", b.Content.Single().location);
        }

        [Test]
        public void A_Context_In_A_Prefab_Instance_Of_A_Closed_Scene_Reaches_The_Build()
        {
            const string folder = "Assets/__DataCoreP10DPrefab";
            var scenePath = folder + "/PrefabScene.unity";
            try
            {
                Directory.CreateDirectory(folder);
                var go = new GameObject("prefab-context");
                var b = go.AddComponent<DataContextBehaviour>();
                b.Content.Add(new DataContentEntry("shipped:/p10d/prefab.csv", ContentEntryKind.Data) { source = Path.Combine(_temp, "towns.csv") });
                var prefab = PrefabUtility.SaveAsPrefabAsset(go, folder + "/Context.prefab");
                Object.DestroyImmediate(go);
                Assert.IsNotNull(prefab);

                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                PrefabUtility.InstantiatePrefab(prefab, scene);
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, scenePath));
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);   // closed: read from disk

                var script = AssetDatabase.FindAssets("DataContextBehaviour t:MonoScript").First(g => AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(g)).GetClass() == typeof(DataContextBehaviour));
                Assert.IsFalse(File.ReadAllText(scenePath).Contains(script), "the scene file only references the prefab");
                var sets = ComponentContent.InScenes(new[] { scenePath });
                Assert.AreEqual("shipped:/p10d/prefab.csv", sets.SelectMany(x => x.Items).Single().Location);
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [UnityTest]
        public IEnumerator Open_In_Studio_Gives_A_Context_Whose_Datasets_Match_The_Plan()
        {
            var b = Component("studio-plan",
                new DataContentEntry(Text("cities", CitiesCsv)) { key = "id" },
                new DataContentEntry(Text("defs", Definitions())),
                new DataContentEntry("shipped:/towns.csv", ContentEntryKind.Data) { source = Path.Combine(_temp, "towns.csv"), key = "id" });
            var open = ComponentContent.OpenInStudioAsync(b, show: false);
            yield return Wait(open);
            var (ctx, report) = open.Result;
            try
            {
                Assert.IsTrue(report.Succeeded, string.Join("\n", report.Problems));
                Assert.AreSame(ctx, EditorDataContexts.Find(EditorDataContexts.InfoOf(ctx).Key).Context);
                Assert.AreEqual(EditorContextKind.Scratch, EditorDataContexts.InfoOf(ctx).Kind);

                var planned = b.Plan.Steps.Where(s => s.Kind == ContentKinds.Data).Select(s => s.Dataset ?? Path.GetFileNameWithoutExtension(s.Location)).OrderBy(x => x).ToArray();
                CollectionAssert.AreEqual(new[] { "cities", "towns" }, planned);
                var datasets = ctx.Datasets.All.Where(d => !DatasetNames.IsInternal(d.Name)).Select(d => d.Name).OrderBy(x => x).ToArray();
                CollectionAssert.AreEqual(planned, datasets);
                Assert.AreEqual(2, ctx.Datasets.GetTable("cities").Count);
                Assert.AreEqual(DataType.Int32, ctx.Datasets.GetTable("cities").Schema["pop"].Type);
                Assert.AreEqual(2, ctx.Datasets.GetTable("towns").Count);
                Assert.IsTrue(ctx.Queries.TryGetNamed("big", out _));

                // Opening again replaces the context (fresh, the same datasets).
                var again = ComponentContent.OpenInStudioAsync(b, show: false);
                yield return Wait(again);
                Assert.AreNotSame(ctx, again.Result.Context);
                Assert.IsTrue(ctx.IsDisposed);
                ctx = again.Result.Context;
                CollectionAssert.AreEqual(datasets, ctx.Datasets.All.Where(d => !DatasetNames.IsInternal(d.Name)).Select(d => d.Name).OrderBy(x => x).ToArray());
            }
            finally { EditorDataContexts.Close(ctx); }
        }

        [Test]
        public void A_Components_Plan_In_A_Build_Scene_Reaches_Declared_And_Prepare()
        {
            const string folder = "Assets/__DataCoreP10D";
            var scenePath = folder + "/PlanScene.unity";
            var previous = EditorBuildSettings.scenes;
            var project = Path.Combine(_temp, "project");
            Directory.CreateDirectory(project);
            var source = Path.Combine(_temp, "towns.csv");
            Scene scene = default;
            try
            {
                Directory.CreateDirectory(folder);
                scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var go = new GameObject("planned");
                var b = go.AddComponent<DataContextBehaviour>();
                b.Content.Add(new DataContentEntry("shipped:/p10d/towns.csv", ContentEntryKind.Data) { source = source });
                File.WriteAllText(folder + "/defs.json", Definitions());
                AssetDatabase.ImportAsset(folder + "/defs.json");
                b.Content.Add(new DataContentEntry(AssetDatabase.LoadAssetAtPath<TextAsset>(folder + "/defs.json")));   // ships with the scene, not listed
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, scenePath));
                EditorBuildSettings.scenes = previous.Concat(new[] { new EditorBuildSettingsScene(scenePath, true) }).ToArray();

                // Open scene: read as it is now.
                var declared = DataContentBuild.Declared();
                Assert.IsTrue(declared.SelectMany(s => s.Items).Any(i => i.Location == "shipped:/p10d/towns.csv" && i.Source == source), string.Join("\n", declared));
                Assert.IsFalse(declared.SelectMany(s => s.Items).Any(i => DataContentPlan.IsAsset(i.Location)));

                // Closed scene: read from the file.
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                scene = default;
                var fromFile = ComponentContent.InScenes(new[] { scenePath });
                Assert.AreEqual(1, fromFile.Count);
                Assert.AreEqual("shipped:/p10d/towns.csv", fromFile[0].Items.Single().Location);

                // The build step places it.
                var report = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, new DataContentBuildOptions { ProjectPath = project, Level = ContentValidationLevel.Error });
                try
                {
                    Assert.IsFalse(report.Failed, string.Join("\n", report.Issues));
                    Assert.IsTrue(File.Exists(Path.Combine(project, "Assets", "StreamingAssets", "DataCore", "p10d", "towns.csv")), report.Summary);
                    Assert.IsNotNull(report.Manifest.Find("p10d/towns.csv"));
                }
                finally { DataContentBuild.Cleanup(report); }
            }
            finally
            {
                EditorBuildSettings.scenes = previous;
                if (scene.IsValid() && scene.isLoaded) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
