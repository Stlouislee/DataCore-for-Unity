using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Editor;
using AroAro.DataCore.Editor.Studio;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace AroAro.DataCore.Tests
{
    /// <summary>CHECKLIST P10 A (editor): 10A-01, 10A-03, 10A-06, 10A-07 — connector form, non-blocking operations, contexts and secrets across reloads.</summary>
    public sealed class EditorProjectTests
    {
        /// <summary>HTTP that completes only on the main thread, in an editor update (as UnityWebRequest does).</summary>
        private sealed class MainThreadTransport : INetworkTransport
        {
            public int Sent;
            public Task<NetworkResponse> SendAsync(NetworkRequest request, CancellationToken ct = default)
            {
                Sent++;
                var tcs = new TaskCompletionSource<NetworkResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                int mainThread = Thread.CurrentThread.ManagedThreadId;
                void Complete()
                {
                    EditorApplication.update -= Complete;
                    var body = request.Url.EndsWith("/datasets") ? "[{\"name\":\"cities\",\"kind\":\"table\",\"rows\":2}]"
                        : Schema.Builder().Key("id", DataType.Int32).Build().ToJson().ToJson();
                    tcs.TrySetResult(new NetworkResponse { StatusCode = 200, Body = Encoding.UTF8.GetBytes(body) });
                }
                EditorApplication.update += Complete;
                return tcs.Task;
            }
        }

        private sealed class CustomConnector : DataConnectorBase
        {
            public override ConnectorDescriptor Describe() => new ConnectorDescriptor
            {
                Name = "custom", Options = new[] { new ConnectorOptionDescriptor("token_name", "a third-party option", required: true) }
            };
            public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct) => Task.FromResult((IReadOnlyList<DatasetDescriptor>)Array.Empty<DatasetDescriptor>());
            public override Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct) => Task.FromResult(Schema.Builder().Build());
        }

        // ── 10A-01 / 10A-02 ──

        [Test]
        public void The_Connection_Form_Lists_Every_Registered_Connector_And_Its_Options()
        {
            using var ctx = DataContext.Create();
            ctx.Connectors.Register("custom", () => new CustomConnector());
            var s = new StudioState { Context = ctx };
            var names = ConnectionsTool.ConnectorNames(s);
            CollectionAssert.AreEquivalent(ctx.Connectors.Names, names);
            CollectionAssert.IsSupersetOf(names, new[] { "file", "http", "gateway", "sql", "messages", "arrays", "custom" });

            var tool = new ConnectionsTool();
            tool.Select(s, "custom");
            Assert.AreEqual(new[] { "token_name" }, tool.Fields.Select(f => f.Key).ToArray());
            tool.Select(s, "file");
            Assert.IsFalse(tool.Fields.Any(f => f.Key == "path"));                          // no prefilled option nobody reads
            Assert.IsTrue(tool.Fields.Any(f => f.Key == "root"));
            tool.Select(s, "sql");
            Assert.IsTrue(tool.Descriptor.RequiresCodeRegistration);

            LogAssert.ignoreFailingMessages = true;                                          // batch mode without graphics
            var studio = DataCoreStudio.Open("Connections");
            try { studio.Context = ctx; studio.Repaint(); }
            finally { studio.Close(); }
        }

        // ── 10A-03 ──

        [UnityTest]
        public IEnumerator Test_And_Preview_Do_Not_Block_The_Editor_On_A_Main_Thread_Transport()
        {
            var net = new MainThreadTransport();
            var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(network: net) });
            try
            {
                var s = new StudioState { Context = ctx };
                var tool = new ConnectionsTool();
                tool.Select(s, "gateway");
                tool.SetOption("url", "http://gateway.test");
                int updates = 0;
                EditorApplication.CallbackFunction tick = () => updates++;
                EditorApplication.update += tick;
                try
                {
                    var clock = Stopwatch.StartNew();
                    var op = tool.StartTest(s);
                    Assert.Less(clock.ElapsedMilliseconds, 1000, "starting must not wait for the network");
                    Assert.IsTrue(op.IsRunning, "the transport completes only in a later editor update");
                    while (op.IsRunning && clock.Elapsed < TimeSpan.FromSeconds(10)) yield return null;
                    Assert.IsFalse(op.IsRunning, "Test did not finish within 10 s");
                    Assert.IsNull(op.Error, op.Error?.ToString());
                    Assert.Greater(updates, 0, "the editor kept updating while the test ran");
                    StringAssert.StartsWith("Connected", tool.Status);
                    Assert.AreEqual("cities", tool.Found.Single().Dataset.Name);

                    tool.SetDataset("cities");
                    op = tool.StartPreview(s);
                    while (op.IsRunning && clock.Elapsed < TimeSpan.FromSeconds(20)) yield return null;
                    Assert.IsNull(op.Error, op.Error?.ToString());
                    Assert.AreEqual("id", tool.Preview.Fields.Single().Name);
                    Assert.GreaterOrEqual(net.Sent, 2);
                }
                finally { EditorApplication.update -= tick; }
            }
            finally { ctx.Dispose(); }
        }

        [Test]
        public void Studio_Code_Never_Waits_On_A_Task()
        {
            var dir = Path.Combine(UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(DataCoreStudio).Assembly).resolvedPath, "Editor");
            foreach (var f in Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(f);
                StringAssert.DoesNotContain("GetAwaiter().GetResult()", text, f);
                StringAssert.DoesNotContain(".Wait()", text, f);
            }
        }

        // ── 10A-06 ──

        private const string Scratch = "p10a-reload-scratch";
        private static string Work => Path.GetFullPath(Path.Combine("Temp", "p10a-contexts"));

        [UnityTest]
        public IEnumerator Scratch_Project_And_Storage_Contexts_Come_Back_After_A_Script_Reload()
        {
            // Locals do not survive the reload: everything after it is found again by name.
            if (Directory.Exists(Work)) Directory.Delete(Work, true);
            Directory.CreateDirectory(Work);
            var scratch = EditorDataContexts.OpenScratch(Scratch);
            var t = scratch.Datasets.CreateTable("cities", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Build());
            t.Insert(new Dictionary<string, object> { ["id"] = 1, ["name"] = "Auckland" });
            t.Insert(new Dictionary<string, object> { ["id"] = 2, ["name"] = "Hamilton" });
            scratch.Views.Define("city_count", Plan.Query.From("cities").Aggregate(Agg.Count("n")).Plan);

            using (var p = DataContext.Create())
            {
                p.Datasets.CreateTable("parts", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(new Dictionary<string, object> { ["id"] = 7 });
                DataProject.Save(p, "Parts.dcproject", fileSystem: new ManagedFileSystem(Work));
            }
            var project = EditorDataContexts.OpenProject(Path.Combine(Work, "Parts.dcproject"));
            project.Views.Define("part_count", Plan.Query.From("parts").Aggregate(Agg.Count("n")).Plan);   // not saved to the folder

            var storage = EditorDataContexts.OpenStorage(Path.Combine(Work, "device.db"));
            storage.Datasets.CreateTable("readings", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(new Dictionary<string, object> { ["id"] = 1 });
            storage.Views.Define("reading_count", Plan.Query.From("readings").Aggregate(Agg.Count("n")).Plan);

            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            try
            {
                var entries = EditorDataContexts.Entries;
                var s = entries.Single(e => e.Kind == EditorContextKind.Scratch && e.Name == Scratch).Context;
                Assert.IsNotNull(s, "scratch context reopened");
                Assert.AreEqual(2, s.Datasets.GetTable("cities").Count);
                Assert.AreEqual(2L, s.Views["city_count"].Result[0, "n"]);

                var p = entries.Single(e => e.Kind == EditorContextKind.Project && e.Path.EndsWith("Parts.dcproject")).Context;
                Assert.AreEqual(1, p.Datasets.GetTable("parts").Count);
                Assert.AreEqual(1L, p.Views["part_count"].Result[0, "n"]);                 // the unsaved view survived
                Assert.IsFalse(File.ReadAllText(Path.Combine(Work, "Parts.dcproject", "dataflows", "views.json")).Contains("part_count"), "the folder is untouched");

                var st = entries.Single(e => e.Kind == EditorContextKind.Storage && e.Path.EndsWith("device.db")).Context;
                Assert.AreEqual(1, st.Datasets.GetTable("readings").Count);
                Assert.AreEqual(1L, st.Views["reading_count"].Result[0, "n"]);
            }
            finally
            {
                foreach (var e in EditorDataContexts.Entries.Where(e => e.Name == Scratch || (e.Path ?? "").StartsWith(Work)).ToList())
                    if (e.Context != null) EditorDataContexts.Close(e.Context);
                try { Directory.Delete(Work, true); } catch (IOException) { }
            }
        }

        // ── 10A-07 ──

        private const string SecretKey = "p10a-test-api";
        private const string Secret = "p10a-SECRET-5b1e77d0";
        private const string AssetsDir = "Assets/P10ACredentialTest";

        [UnityTest]
        public IEnumerator Editor_Secrets_Survive_A_Reload_And_Never_Reach_Assets_Or_ProjectSettings()
        {
            Assert.IsInstanceOf<EditorCredentialStore>(DataPlatform.Current.Credentials, "the editor platform uses the EditorPrefs store");
            // As the Connection Manager does: the secret goes to the store, the source keeps only the key.
            var ctx = EditorDataContexts.OpenScratch(Scratch + "-secret");
            ctx.Platform.Credentials.Set(SecretKey, Secret);
            var o = new ConnectionOptions { CredentialKey = SecretKey };
            o["url"] = "https://api.example.com";
            o["auth"] = "bearer";
            ctx.Sources.Register("api", new HttpConnector(), new SourceOptions { Dataset = "items", Connection = o });
            Directory.CreateDirectory(AssetsDir);
            ProjectTool.Save(ctx, Path.GetFullPath(Path.Combine(AssetsDir, "Api.dcproject")));
            File.WriteAllText(Path.Combine(AssetsDir, "api.definitions.json"), Tooling.DataDefinitions.Capture(ctx).ToJson().ToJson(true));
            AssetDatabase.SaveAssets();

            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            try
            {
                Assert.IsTrue(DataPlatform.Current.Credentials.TryGet(SecretKey, out var back), "secret kept across the reload");
                Assert.AreEqual(Secret, back);
                Assert.IsTrue(File.ReadAllText(Path.Combine(AssetsDir, "Api.dcproject", "sources", "sources.json")).Contains(SecretKey));
                var restored = EditorDataContexts.Entries.Single(e => e.Name == Scratch + "-secret").Context;
                Assert.IsTrue(restored.Sources.TryGet("api", out _), "the scratch context's source came back");
                foreach (var root in new[] { "Assets", "ProjectSettings", "Library/DataCore" })
                    foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                    {
                        if (new FileInfo(f).Length > 4 * 1024 * 1024) continue;
                        Assert.IsFalse(File.ReadAllText(f).Contains(Secret), $"secret found in {f}");
                    }
            }
            finally
            {
                new EditorCredentialStore().Remove(SecretKey);
                foreach (var e in EditorDataContexts.Entries.Where(e => e.Name == Scratch + "-secret").ToList()) if (e.Context != null) EditorDataContexts.Close(e.Context);
                AssetDatabase.DeleteAsset(AssetsDir);
            }
        }
    }
}
