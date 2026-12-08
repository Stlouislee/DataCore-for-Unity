using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Editor;
using AroAro.DataCore.Editor.Studio;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace AroAro.DataCore.Tests
{
    /// <summary>Review of #190 (P10 A), editor side: no connecting on open/reload, Play-mode secrets, snapshots, operations.</summary>
    public sealed class EditorProjectReviewTests
    {
        private static string Work => Path.GetFullPath(Path.Combine("Temp", "p10a-review"));

        [SetUp] public void SetUp() { if (Directory.Exists(Work)) Directory.Delete(Work, true); Directory.CreateDirectory(Work); }

        [TearDown]
        public void TearDown()
        {
            foreach (var e in EditorDataContexts.Entries.Where(e => e.Name.StartsWith("p10a-review") || (e.Path ?? "").StartsWith(Work)).ToList())
                if (e.Context != null) EditorDataContexts.Close(e.Context);
            try { Directory.Delete(Work, true); } catch (IOException) { }
        }

        [Test]
        public void Play_Mode_Secrets_Read_Through_But_Never_Reach_EditorPrefs()
        {
            const string key = "p10a-review-play", stored = "from-editor", runtime = "set-at-runtime";
            var editor = new EditorCredentialStore();
            editor.Set(key, stored);
            try
            {
                EditorCredentialStore.Install(playing: true);
                var play = (PlayModeCredentialStore)UnityHostBootstrap.Credentials;
                Assert.AreSame(play, DataPlatform.Current.Credentials);
                Assert.IsTrue(play.TryGet(key, out var v) && v == stored);                 // reads through
                play.Set(key, runtime);
                Assert.IsTrue(play.TryGet(key, out v) && v == runtime);
                Assert.IsTrue(editor.TryGet(key, out v) && v == stored, "runtime Set must not write EditorPrefs");
                play.Remove(key);
                Assert.IsFalse(play.TryGet(key, out _));
                Assert.IsTrue(editor.TryGet(key, out _), "runtime Remove must not touch EditorPrefs");
            }
            finally
            {
                EditorCredentialStore.Install(playing: false);
                editor.Remove(key);
            }
            Assert.IsInstanceOf<EditorCredentialStore>(DataPlatform.Current.Credentials);
        }

        [Test]
        public void The_Form_Refuses_Secret_Named_Other_Options()
        {
            using var ctx = DataContext.Create();
            var s = new StudioState { Context = ctx };
            var tool = new ConnectionsTool();
            tool.Select(s, "http");
            tool.SetOption("url", "https://api.example");
            tool.AddOtherOption("api_key", "K3Y");
            tool.AddOtherOption("region", "eu");
            var o = tool.BuildOptions();
            Assert.IsNull(o["api_key"]);
            Assert.AreEqual("eu", o["region"]);
            CollectionAssert.AreEqual(new[] { "api_key" }, tool.RefusedOptions.ToArray());
        }

        [UnityTest]
        public IEnumerator Opened_Projects_Do_Not_Connect_Until_Asked_From_The_Studio()
        {
            File.WriteAllText(Path.Combine(Work, "o.csv"), "id\n1\n2\n");
            var fs = new ManagedFileSystem(Work);
            using (var p = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: fs) }))
            {
                var o = new ConnectionOptions(); o["root"] = Work.Replace('\\', '/');
                p.Sources.Register("orders", new FileConnector(), new SourceOptions { Dataset = "o.csv", Connection = o });
                p.Views.Define("n", Plan.Query.From("orders").Aggregate(Plan.Agg.Count("n")).Plan);
                DataProject.Save(p, "P.dcproject", fileSystem: fs);
            }
            var ctx = EditorDataContexts.OpenProject(Path.Combine(Work, "P.dcproject"), out var problems);
            CollectionAssert.IsEmpty(problems);
            Assert.IsFalse(ctx.Sources["orders"].IsStarted);
            Assert.IsFalse(ctx.Views.TryGet("n", out _));

            var s = new StudioState { Context = ctx };
            var op = new ConnectionsTool().StartConnectAll(s);
            var until = DateTime.UtcNow.AddSeconds(10);
            while (op.IsRunning && DateTime.UtcNow < until) yield return null;
            Assert.IsNull(op.Error, op.Error?.ToString());
            Assert.IsTrue(ctx.Sources["orders"].IsStarted);
            Assert.AreEqual(2L, ctx.Views["n"].Result[0, "n"]);
        }

        [Test]
        public void Studio_Open_Reports_Problems()
        {
            var fs = new ManagedFileSystem(Work);
            using (var p = DataContext.Create())
            {
                p.Datasets.CreateTable("orders", Schema.Builder().Key("id", DataType.Int32).Build());
                p.Views.Define("big", Plan.Query.From("orders").Plan);
                DataProject.Save(p, "Part.dcproject", fileSystem: fs, options: new ProjectSaveOptions { Datasets = d => d.Name != "orders" });
            }
            EditorDataContexts.OpenProject(Path.Combine(Work, "Part.dcproject"), out var problems);
            Assert.IsTrue(problems.Any(x => x.Contains("big")));
        }

        [Test]
        public void Reloading_Keeps_Storage_Data_Without_Reimporting_And_Drops_A_Broken_Entry_Once()
        {
            File.WriteAllText(Path.Combine(Work, "r.csv"), "id\n1\n");
            var storage = EditorDataContexts.OpenStorage(Path.Combine(Work, "device.db"));
            var o = new ConnectionOptions(); o["root"] = Work.Replace('\\', '/');
            storage.Sources.Register("readings", new FileConnector(), new SourceOptions { Mode = SourceMode.Import, Dataset = "r.csv", Connection = o });
            Assert.AreEqual(1, storage.Datasets.GetTable("readings").Count);
            File.WriteAllText(Path.Combine(Work, "r.csv"), "id\n1\n2\n3\n");                  // the file changed; the storage keeps its copy
            var broken = EditorDataContexts.OpenScratch("p10a-review-broken");
            broken.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());

            EditorDataContexts.Persist();                                                    // as before a domain reload
            var key = EditorDataContexts.Entries.Single(e => e.Name == "p10a-review-broken").Key;
            File.WriteAllText(Path.Combine(EditorDataContexts.Root, "contexts", key + ".dcproject", "manifest.json"), "{ not json");
            LogAssert.Expect(LogType.Warning, new Regex("p10a-review-broken.*could not be reopened"));
            EditorDataContexts.Restore();                                                    // as after it

            var back = EditorDataContexts.Entries.Single(e => e.Kind == EditorContextKind.Storage && e.Path.EndsWith("device.db")).Context;
            Assert.AreEqual(1, back.Datasets.GetTable("readings").Count, "kept, not imported again");
            Assert.IsFalse(back.Sources["readings"].IsStarted, "a reload never connects");
            Assert.IsFalse(EditorDataContexts.Entries.Any(e => e.Name == "p10a-review-broken"), "dropped, not retried on every reload");

            int again = 0;
            Application.LogCallback count = (m, st, t) => { if (m.Contains("p10a-review-broken")) again++; };
            Application.logMessageReceived += count;
            try { EditorDataContexts.Persist(); EditorDataContexts.Restore(); }
            finally { Application.logMessageReceived -= count; }
            Assert.AreEqual(0, again, "reported once, not on every reload");
        }

        [Test]
        public void A_Failed_Snapshot_Keeps_The_Previous_One_And_The_Others_Are_Still_Saved()
        {
            var a = EditorDataContexts.OpenScratch("p10a-review-a");
            a.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(new Dictionary<string, object> { ["id"] = 1 });
            var b = EditorDataContexts.OpenScratch("p10a-review-b");
            EditorDataContexts.Save();
            string Dir(string name) => Path.Combine(EditorDataContexts.Root, "contexts", EditorDataContexts.Entries.Single(e => e.Name == name).Key + ".dcproject");
            Assert.IsTrue(Directory.Exists(Dir("p10a-review-a")));

            a.Security.AddPolicy(new Security.RolePolicy());                                  // nobody may export: saving a fails
            b.Datasets.CreateTable("u", Schema.Builder().Key("id", DataType.Int32).Build());
            LogAssert.Expect(LogType.Warning, new Regex("p10a-review-a.*not snapshotted"));
            EditorDataContexts.Save();
            Assert.IsTrue(File.Exists(Path.Combine(Dir("p10a-review-a"), "manifest.json")), "the previous snapshot is kept");
            StringAssert.Contains("\"u\"", File.ReadAllText(Path.Combine(Dir("p10a-review-b"), "manifest.json")), "the next entry was still saved");
        }

        [UnityTest]
        public IEnumerator Running_Operations_Are_Cancelled_Before_A_Reload_Disposes_Contexts()
        {
            var op = EditorOperation.Start("forever", ct => Task.Delay(Timeout.Infinite, ct), _ => { });
            Assert.IsTrue(op.IsRunning);
            EditorDataContexts.Persist();
            EditorDataContexts.Restore();
            var until = DateTime.UtcNow.AddSeconds(5);
            while (op.IsRunning && DateTime.UtcNow < until) yield return null;
            Assert.IsFalse(op.IsRunning);
            Assert.IsTrue(op.Cancelled);
        }
    }
}
