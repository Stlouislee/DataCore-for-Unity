using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace AroAro.DataCore.Tests
{
    using Query = AroAro.DataCore.Plan.Query;

    /// <summary>
    /// CHECKLIST 10D-02 (PlayMode): <c>DataContextBehaviour</c> storage Auto (Browser under a simulated WebGL platform),
    /// the Content list as a plan, <c>Ready</c>/<c>onReady</c>, bindings that wait for complete content, <c>ReloadContentAsync</c>,
    /// errors on the component, and an empty plan behaving as before.
    /// </summary>
    public sealed class ContentPlanComponentTests
    {
        private readonly List<Object> _created = new List<Object>();

        private const string CitiesCsv = "id,name,pop\nakl,Auckland,1700\nwlg,Wellington,210\n";

        private static string Definitions()
        {
            var defs = new DataDefinitions();
            defs.Tables["cities"] = Schema.Builder().Key("id", DataType.String).Add("name", DataType.String).Add("pop", DataType.Int32).Build();
            return defs.ToJson().ToJson();
        }

        private TextAsset Text(string name, string text)
        {
            var t = new TextAsset(text) { name = name };
            _created.Add(t);
            return t;
        }

        /// <summary>An inactive context object with content, and a view of the cities below it (both wake up on activation).</summary>
        private (DataContextBehaviour Host, DataViewComponent View, List<int> Counts) Scene(params DataContentEntry[] content)
        {
            var go = new GameObject("content-host");
            go.SetActive(false);
            _created.Add(go);
            var host = go.AddComponent<DataContextBehaviour>();
            host.Scope = DataContextScope.Component;
            host.Content.AddRange(content);
            var child = new GameObject("cities-view");
            child.transform.SetParent(go.transform);
            var view = child.AddComponent<DataViewComponent>();
            view.SetPlan(Query.From("cities").Plan);
            var counts = new List<int>();
            view.onRowCount.AddListener(counts.Add);
            return (host, view, counts);
        }

        private static IEnumerator Until(Func<bool> condition, float seconds = 10f)
        {
            float end = Time.realtimeSinceStartup + seconds;
            while (!condition() && Time.realtimeSinceStartup < end) yield return null;
            Assert.IsTrue(condition(), "condition not reached in time");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var o in _created) if (o) Object.DestroyImmediate(o);
            _created.Clear();
        }

        [UnityTest]
        public IEnumerator Content_Ready_Then_A_Binding_Shows_Data()
        {
            var (host, view, counts) = Scene(
                new DataContentEntry(Text("cities", CitiesCsv)) { key = "id" },
                new DataContentEntry(Text("defs", Definitions())));
            int ready = 0;
            host.onReady.AddListener(() => ready++);
            host.gameObject.SetActive(true);

            if (host.ContentStatus == DataContentStatus.Loading)
                Assert.IsNull(view.View, "the view waits for the content");
            yield return Until(() => host.Ready.IsCompleted);
            Assert.AreEqual(DataContentStatus.Ready, host.ContentStatus, string.Join("\n", host.ContentProblems));
            yield return Until(() => counts.Count > 0);
            yield return null;
            Assert.AreEqual(1, ready);
            Assert.AreEqual(2, view.Result.Count);
            CollectionAssert.DoesNotContain(counts, 0, "the binding never showed the empty, half-loaded table");
            Assert.AreEqual(DataType.Int32, host.Context.Datasets.GetTable("cities").Schema["pop"].Type);   // the declared types
            // Definitions ran first although listed second.
            Assert.AreEqual(new[] { 1, 0 }, host.ContentReport.Steps.Select(s => s.Index).ToArray());
        }

        [UnityTest]
        public IEnumerator Reload_Refreshes_Views()
        {
            var entry = new DataContentEntry(Text("cities", CitiesCsv)) { key = "id" };
            var (host, view, counts) = Scene(entry);
            int ready = 0;
            host.onReady.AddListener(() => ready++);
            host.gameObject.SetActive(true);
            yield return Until(() => host.Ready.IsCompleted && view.Result != null && view.Result.Count == 2);

            entry.asset = Text("cities", CitiesCsv + "chc,Christchurch,380\n");
            var reload = host.ReloadContentAsync();
            yield return Until(() => reload.IsCompleted);
            Assert.IsTrue(reload.Result.Succeeded, string.Join("\n", reload.Result.Problems));
            yield return Until(() => view.Result.Count == 3);
            Assert.AreEqual(DataContentStatus.Ready, host.ContentStatus);
            Assert.AreEqual(2, ready);
            Assert.AreEqual(3, counts.Last());
        }

        [UnityTest]
        public IEnumerator Plan_Errors_Surface_On_The_Component_Without_Exceptions()
        {
            var (host, view, _) = Scene(
                new DataContentEntry("persistent:/does-not-exist-p10d.csv", ContentEntryKind.Data),
                new DataContentEntry(Text("cities", CitiesCsv)));
            string failed = null;
            host.onContentFailed.AddListener(s => failed = s);
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("content loaded with problems"));   // a warning, never an exception
            host.gameObject.SetActive(true);
            yield return Until(() => host.Ready.IsCompleted);
            yield return null;

            Assert.AreEqual(DataContentStatus.Failed, host.ContentStatus);
            Assert.IsNotEmpty(host.ContentProblems);
            StringAssert.Contains("does-not-exist-p10d", failed);
            Assert.AreEqual(2, view.Result.Count, "the other steps were applied and the view attached");
            LogAssert.NoUnexpectedReceived();
        }

        [UnityTest]
        public IEnumerator An_Empty_Plan_Works_As_Before()
        {
            var go = new GameObject("plain");
            go.SetActive(false);
            _created.Add(go);
            var host = go.AddComponent<DataContextBehaviour>();
            host.Scope = DataContextScope.Component;
            int ready = 0;
            host.onReady.AddListener(() => ready++);
            go.SetActive(true);
            Assert.IsTrue(host.Ready.IsCompleted);
            Assert.AreEqual(DataContentStatus.Ready, host.ContentStatus);
            Assert.IsFalse(host.HasContent);
            Assert.IsTrue(host.Plan.IsEmpty);
            Assert.AreEqual(DataStorageMode.Memory, host.EffectiveStorage);
            yield return null;
            Assert.AreEqual(1, ready);
            Assert.AreEqual("in-memory", host.Context.StorageInfo.Name);
        }

        [Test]
        public void Auto_Picks_Browser_Storage_Under_Simulated_WebGL()
        {
            var original = DataPlatform.Current;
            var folder = Path.Combine(Application.persistentDataPath, "p10d-auto");
            try
            {
                DataPlatform.Current = new DataPlatform(PlatformValidator.WebGL, fileSystem: original.FileSystem, network: original.Network, credentials: original.Credentials);
                var go = new GameObject("webgl");
                go.SetActive(false);
                _created.Add(go);
                var host = go.AddComponent<DataContextBehaviour>();
                host.Scope = DataContextScope.Component;
                host.StorageFile = "p10d-auto.db";
                go.SetActive(true);

                Assert.AreEqual(DataStorageMode.Auto, host.Storage);
                Assert.AreEqual(DataStorageMode.Browser, host.EffectiveStorage);
                Assert.AreEqual("browser", host.Context.StorageInfo.Name);
                Object.DestroyImmediate(go);

                // LiteDB asked for explicitly cannot run in a browser: browser storage, with a note.
                Assert.AreEqual(DataStorageMode.Browser, DataContextBehaviour.ResolveStorage(DataStorageMode.LiteDb, "x.db", PlatformValidator.WebGL));
                Assert.AreEqual(DataStorageMode.Memory, DataContextBehaviour.ResolveStorage(DataStorageMode.Auto, "", PlatformValidator.WebGL));
            }
            finally { DataPlatform.Current = original; }

            // Elsewhere Auto with a file is LiteDB (as before this setting existed), without one memory.
            Assert.AreEqual(DataStorageMode.LiteDb, DataContextBehaviour.ResolveStorage(DataStorageMode.Auto, "x.db", PlatformValidator.Desktop));
            Assert.AreEqual(DataStorageMode.LiteDb, DataContextBehaviour.ResolveStorage(DataStorageMode.Auto, "x.db", PlatformValidator.Mobile));
            Assert.AreEqual(DataStorageMode.Memory, DataContextBehaviour.ResolveStorage(DataStorageMode.Auto, null, PlatformValidator.Desktop));
            Assert.AreEqual(DataStorageMode.Browser, DataContextBehaviour.ResolveStorage(DataStorageMode.Browser, null, PlatformValidator.Desktop));
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { }
        }

        [Test]
        public void The_Content_List_Is_A_Plan_Both_Ways()
        {
            var go = new GameObject("plan");
            go.SetActive(false);
            _created.Add(go);
            var host = go.AddComponent<DataContextBehaviour>();
            var defs = Text("defs", Definitions());
            host.Content.Add(new DataContentEntry(defs));

            // A plan built in code shows in the component (assets matched by name)...
            var code = new DataContentPlan { Policy = SeedPolicy.UpgradeMerge, ContentVersion = "7" }
                .Add("asset:/defs", ContentKinds.Definitions)
                .Add("shipped:/world.dcpack", ContentKinds.Pack, policy: SeedPolicy.Replace)
                .Add("shipped:/cities.csv", ContentKinds.Data, dataset: "cities", key: new[] { "id" }, source: "Assets/Data/cities.csv");
            host.Plan = code;
            Assert.AreEqual(3, host.Content.Count);
            Assert.AreSame(defs, host.Content[0].asset);
            Assert.AreEqual("shipped:/world.dcpack", host.Content[1].location);
            Assert.AreEqual(ContentEntryPolicy.Replace, host.Content[1].policy);
            Assert.AreEqual(SeedPolicy.UpgradeMerge, host.SeedPolicy);

            // ...and the component's list exports as the same JSON code can run.
            Assert.AreEqual(code.ToString(), host.Plan.ToString());
            Assert.AreEqual(code.ToString(), DataContentPlan.Parse(host.Plan.ToString()).ToString());
            // For the build: what ships at a location (the TextAsset ships with the scene).
            CollectionAssert.AreEqual(new[] { "shipped:/world.dcpack", "shipped:/cities.csv" }, host.ToContentSet().Items.Select(i => i.Location).ToArray());
        }
    }
}
