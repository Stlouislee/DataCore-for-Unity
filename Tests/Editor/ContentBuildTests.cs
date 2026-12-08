using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Editor;
using AroAro.DataCore.Editor.Studio;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
using UnityEngine.TestTools;

namespace AroAro.DataCore.Tests
{
    /// <summary>
    /// CHECKLIST 10F-02 (Platform tab: context and content issues together), 10F-03 (<c>DataContentBuild.Prepare/Cleanup</c>,
    /// the hook, <c>DataContentSettings</c>) and 10F-04 (<c>DataContentCli</c>). Every test works in its own temporary
    /// "project" folder, never in this Unity project's Assets.
    /// </summary>
    public sealed class ContentBuildTests
    {
        private const string Token = "ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghij0123";   // fake
        private string _project;

        private string P(params string[] parts) => Path.Combine(new[] { _project }.Concat(parts).ToArray());
        private string Shipped(params string[] parts) => Path.Combine(new[] { _project, "Assets", "StreamingAssets", "DataCore" }.Concat(parts).ToArray());
        private string LastBuild => P("Library", "DataCore", "LastBuild.json");

        private void WriteFile(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }

        [SetUp]
        public void SetUp()
        {
            _project = Path.Combine(Path.GetTempPath(), "dc-content-" + Guid.NewGuid().ToString("N"));
            WriteFile(P("Assets", "Data", "cities.csv"), "id,name\n1,Oslo\n2,Lima\n");
            WriteFile(P("Assets", "Data", "tables", "a.csv"), "id\n1\n");
            WriteFile(P("Assets", "Data", "tables", "b.csv"), "id\n2\n");
            WriteFile(P("Assets", "Data", "tables", "b.csv.meta"), "guid: x");
            WriteFile(P("Assets", "Data", "leaky.csv"), "id,note\n1," + Token + "\n");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_project)) Directory.Delete(_project, true);
        }

        private DataContentBuildOptions Options(ContentValidationLevel level, params ContentItem[] items)
            => new DataContentBuildOptions { Content = new[] { new ContentSet(items, "v-test") }, ProjectPath = _project, Level = level };

        // ── 10F-03 Prepare / Cleanup ───────────────────────────────

        [Test]
        public void Prepare_Places_Sources_Writes_The_Manifest_And_The_Report_And_Cleanup_Removes_Them()
        {
            var report = DataContentBuild.Prepare(BuildTarget.Android, Options(ContentValidationLevel.Error,
                new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv") { Platforms = new[] { "mobile" } },
                new ContentItem("shipped:/tables", "Assets/Data/tables")));

            Assert.IsFalse(report.Skipped);
            Assert.IsFalse(report.Failed, string.Join("\n", report.Issues));
            Assert.AreEqual(0, report.Errors, string.Join("\n", report.Issues));
            Assert.IsTrue(File.Exists(Shipped("cities.csv")));
            Assert.IsTrue(File.Exists(Shipped("tables", "a.csv")));
            Assert.IsTrue(File.Exists(Shipped("tables", "b.csv")));
            Assert.IsFalse(File.Exists(Shipped("tables", "b.csv.meta")), ".meta files are not content");
            Assert.AreEqual(3, report.PlacedFiles.Count);

            var manifest = ContentManifest.Parse(File.ReadAllText(Shipped("manifest.json")));
            CollectionAssert.AreEqual(new[] { "cities.csv", "tables/a.csv", "tables/b.csv" }, manifest.Files.Select(f => f.Path).ToArray());
            Assert.AreEqual("v-test", manifest.ContentVersion);
            CollectionAssert.AreEqual(new[] { "mobile" }, manifest.Find("cities.csv").Platforms);
            Assert.IsEmpty(manifest.Verify(new ManagedFileSystem(Shipped()), ""));

            Assert.IsTrue(File.Exists(LastBuild));
            var saved = JsonNode.Parse(File.ReadAllText(LastBuild));
            Assert.AreEqual("android", saved.GetString("platform"));
            Assert.AreEqual(3, saved["placed"].Items.Count);
            Assert.IsFalse(saved.GetBoolean("cleanedUp"));
            StringAssert.Contains("3 placed", report.Summary);

            DataContentBuild.Cleanup(report);
            Assert.IsTrue(report.CleanedUp);
            Assert.IsFalse(Directory.Exists(P("Assets", "StreamingAssets")), "the folders the build created are removed");
            Assert.IsTrue(JsonNode.Parse(File.ReadAllText(LastBuild)).GetBoolean("cleanedUp"));
            Assert.IsTrue(File.Exists(P("Assets", "Data", "cities.csv")), "sources are untouched");
        }

        [Test]
        public void Content_Already_In_StreamingAssets_Is_Listed_Kept_And_Its_Manifest_Restored()
        {
            WriteFile(Shipped("readme.txt"), "hello");
            WriteFile(Shipped("manifest.json"), "{\"format\":1,\"contentVersion\":\"mine\",\"files\":[]}");
            var before = File.ReadAllBytes(Shipped("manifest.json"));
            var report = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(ContentValidationLevel.Error,
                new ContentItem("shipped:/readme.txt"), new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv")));
            CollectionAssert.AreEqual(new[] { "cities.csv", "readme.txt" }, report.Manifest.Files.Select(f => f.Path).ToArray());
            DataContentBuild.Cleanup(report);
            Assert.IsTrue(File.Exists(Shipped("readme.txt")));
            Assert.IsFalse(File.Exists(Shipped("cities.csv")));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Shipped("manifest.json")));
        }

        [Test]
        public void A_Build_That_Was_Not_Cleaned_Up_Is_Cleaned_Before_The_Next()
        {
            var first = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(ContentValidationLevel.Error, new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv")));
            Assert.IsFalse(first.CleanedUp);
            var second = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(ContentValidationLevel.Error, new ContentItem("shipped:/other.csv", "Assets/Data/cities.csv")));
            Assert.IsFalse(File.Exists(Shipped("cities.csv")), "the first build's copy is gone");
            Assert.IsTrue(File.Exists(Shipped("other.csv")));
            DataContentBuild.Cleanup(second);
            Assert.IsFalse(Directory.Exists(P("Assets", "StreamingAssets")));
        }

        [Test]
        public void Error_Level_Throws_BuildFailedException_Places_Nothing_And_Never_Shows_The_Secret()
        {
            var ex = Assert.Throws<BuildFailedException>(() => DataContentBuild.Prepare(BuildTarget.Android, Options(ContentValidationLevel.Error,
                new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv"),
                new ContentItem("shipped:/leaky.csv", "Assets/Data/leaky.csv"),
                new ContentItem("Assets/Data/cities.csv"))));
            StringAssert.Contains("secret", ex.Message);
            StringAssert.Contains("Assets/", ex.Message);
            StringAssert.DoesNotContain(Token, ex.Message);
            Assert.IsFalse(Directory.Exists(P("Assets", "StreamingAssets")), "nothing placed");
            var saved = JsonNode.Parse(File.ReadAllText(LastBuild));
            Assert.IsTrue(saved.GetBoolean("failed"));
            Assert.Greater(saved.GetInt64("errors"), 0);
            StringAssert.DoesNotContain(Token, File.ReadAllText(LastBuild));
        }

        [Test]
        public void Problems_Found_In_The_Shipped_Folder_Fail_The_Build_And_Remove_What_Was_Placed()
        {
            WriteFile(Shipped("notes.txt"), "use " + Token);                     // already in StreamingAssets, not declared
            Assert.Throws<BuildFailedException>(() => DataContentBuild.Prepare(BuildTarget.StandaloneWindows64,
                Options(ContentValidationLevel.Error, new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv"))));
            Assert.IsFalse(File.Exists(Shipped("cities.csv")), "placed file removed");
            Assert.IsFalse(File.Exists(Shipped("manifest.json")));
            Assert.IsTrue(File.Exists(Shipped("notes.txt")), "the project's own file is kept");
        }

        [Test]
        public void Warn_Level_Logs_And_Continues_And_Off_Does_Not_Check()
        {
            var warn = DataContentBuild.Prepare(BuildTarget.Android, Options(ContentValidationLevel.Warn, new ContentItem("shipped:/leaky.csv", "Assets/Data/leaky.csv")));
            Assert.IsFalse(warn.Failed);
            Assert.Greater(warn.Errors, 0);
            Assert.IsTrue(File.Exists(Shipped("leaky.csv")));
            DataContentBuild.Cleanup(warn);
            var off = DataContentBuild.Prepare(BuildTarget.Android, Options(ContentValidationLevel.Off, new ContentItem("shipped:/leaky.csv", "Assets/Data/leaky.csv")));
            Assert.AreEqual(0, off.Issues.Count);
            DataContentBuild.Cleanup(off);
        }

        [Test]
        public void Overwriting_A_Different_File_Already_Shipped_Is_Refused()
        {
            WriteFile(Shipped("cities.csv"), "id\n99\n");
            Assert.Throws<BuildFailedException>(() => DataContentBuild.Prepare(BuildTarget.StandaloneWindows64,
                Options(ContentValidationLevel.Error, new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv"))));
            Assert.AreEqual("id\n99\n", File.ReadAllText(Shipped("cities.csv")));
        }

        // ── 10F-03 the hook does nothing without content ───────────

        [Test]
        public void Nothing_Declared_Means_The_Hook_Does_Nothing()
        {
            var empty = ScriptableObject.CreateInstance<DataContentSettings>();
            try
            {
                Assert.IsEmpty(DataContentBuild.Declared(empty));
                var realReport = Path.Combine(DataContentBuild.ProjectPath, "Library", "DataCore", "LastBuild.json");
                var stamp = File.Exists(realReport) ? File.GetLastWriteTimeUtc(realReport) : (DateTime?)null;
                bool hadShipped = Directory.Exists(Path.Combine(Application.streamingAssetsPath, "DataCore"));
                Assert.IsNull(DataContentBuildProcessor.Preprocess(BuildTarget.StandaloneWindows64, empty));
                Assert.AreEqual(stamp, File.Exists(realReport) ? File.GetLastWriteTimeUtc(realReport) : (DateTime?)null, "no report written");
                Assert.AreEqual(hadShipped, Directory.Exists(Path.Combine(Application.streamingAssetsPath, "DataCore")), "nothing placed");

                var skipped = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, new DataContentBuildOptions { Content = new ContentSet[0], ProjectPath = _project });
                Assert.IsTrue(skipped.Skipped);
                Assert.IsFalse(Directory.Exists(P("Library")));
                Assert.IsFalse(Directory.Exists(P("Assets", "StreamingAssets")));
                // content for another platform only: skipped too
                var other = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(ContentValidationLevel.Error, new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv") { Platforms = new[] { "webgl" } }));
                Assert.IsTrue(other.Skipped);
                Assert.IsFalse(Directory.Exists(P("Assets", "StreamingAssets")));
            }
            finally { UnityEngine.Object.DestroyImmediate(empty); }
            Assert.IsTrue(typeof(IPreprocessBuildWithReport).IsAssignableFrom(typeof(DataContentBuildProcessor)));
            Assert.IsTrue(typeof(IPostprocessBuildWithReport).IsAssignableFrom(typeof(DataContentBuildProcessor)));
        }

        [Test]
        public void Settings_Registered_Content_And_Providers_Are_Declared()
        {
            var settings = ScriptableObject.CreateInstance<DataContentSettings>();
            var set = new ContentSet().Add("shipped:/code.csv");
            try
            {
                settings.Content.Add(new DataContentSettings.Item { location = "shipped:/cities.csv", source = "Assets/Data/cities.csv", platforms = new List<string> { "android" } });
                settings.Level = ContentValidationLevel.Warn;
                settings.MaxTotalMB = 5;
                settings.ContentVersion = "2026.12";
                var options = DataContentBuildOptions.FromSettings(settings, BuildTarget.Android);
                Assert.AreEqual(ContentValidationLevel.Warn, options.Level);
                Assert.AreEqual(5L << 20, options.Budget.MaxTotalBytes);
                Assert.AreEqual(64L << 20, options.Budget.MaxInMemoryBytes, "unset limits keep the platform default");
                var item = options.Content.Single().Items.Single();
                Assert.AreEqual(("shipped:/cities.csv", "Assets/Data/cities.csv"), (item.Location, item.Source));
                CollectionAssert.AreEqual(new[] { "android" }, item.Platforms);
                Assert.AreEqual("2026.12", options.Content.Single().ContentVersion);

                var empty = ScriptableObject.CreateInstance<DataContentSettings>();
                DataContentBuild.Register(set);
                using (DataContentBuild.AddProvider(() => new[] { new ContentSet().Add("shipped:/plan.csv") }))
                    CollectionAssert.AreEquivalent(new[] { "shipped:/code.csv", "shipped:/plan.csv" }, DataContentBuild.Declared(empty).SelectMany(s => s.Items).Select(i => i.Location).ToArray());
                Assert.IsTrue(DataContentBuild.Unregister(set));
                Assert.IsEmpty(DataContentBuild.Declared(empty));
                UnityEngine.Object.DestroyImmediate(empty);
            }
            finally { DataContentBuild.Unregister(set); UnityEngine.Object.DestroyImmediate(settings); }
        }

        private sealed class FakeAssetList : IShippedAssetList
        {
            public DataContentBuildRoots Roots;
            public List<ContentItem> Items = new List<ContentItem>();
            public IEnumerable<ContentItem> Shipped(DataContentBuildRoots roots) { Roots = roots; return Items; }
        }

        [Test]
        public void Shipped_Data_Assets_Are_Asked_With_The_Build_Roots_And_Placed()
        {
            var settings = ScriptableObject.CreateInstance<DataContentSettings>();
            var fake = new FakeAssetList();
            var before = DataContentBuild.ShippedAssets;
            try
            {
                DataContentBuild.ShippedAssets = fake;
                var roots = new DataContentBuildRoots(new[] { "Assets/Scenes/Main.unity" }, new[] { "Assets/Resources" });
                Assert.IsEmpty(DataContentBuild.Declared(settings, roots), "an empty ship list declares nothing: the hook stays idle");
                Assert.IsNull(DataContentBuildProcessor.Preprocess(BuildTarget.StandaloneWindows64, settings, roots));

                settings.Content.Add(new DataContentSettings.Item { location = "shipped:/cities.csv", source = "Assets/Data/cities.csv" });
                fake.Items.Add(new ContentItem("shipped:/Data/tables/a.csv", "Assets/Data/tables/a.csv") { Format = "csv" });
                var declared = DataContentBuild.Declared(settings, roots);
                CollectionAssert.AreEqual(new[] { "Assets/Scenes/Main.unity" }, fake.Roots.Scenes);
                CollectionAssert.AreEqual(new[] { "Assets/Resources" }, fake.Roots.ResourcesFolders);
                CollectionAssert.Contains(fake.Roots.Content, "Assets/Data/cities.csv", "declared content is a root");
                CollectionAssert.Contains(fake.Roots.All, "Assets/Scenes/Main.unity");

                var report = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, new DataContentBuildOptions { Content = declared, ProjectPath = _project });
                Assert.IsTrue(File.Exists(Shipped("Data", "tables", "a.csv")));
                Assert.IsNotNull(report.Manifest.Find("Data/tables/a.csv"));
                DataContentBuild.Cleanup(report);
            }
            finally { DataContentBuild.ShippedAssets = before; UnityEngine.Object.DestroyImmediate(settings); }
        }

        // ── 10F-02 Platform tab ────────────────────────────────────

        [Test]
        public void Platform_Checks_Show_Context_And_Content_Issues_Together()
        {
            using var ctx = DataContext.Create(new DataContextOptions { Name = "platform-tab" });
            var content = new[] { new ContentSet().Add("Assets/Data/cities.csv") };
            var options = new DataContentBuildOptions { ProjectPath = _project };
            var checks = PlatformChecks.Run(BuildTarget.WebGL, ctx, content, options);
            Assert.That(checks, Has.Some.Matches<PlatformCheck>(c => c.Origin == PlatformChecks.Context && c.Issue.Kind == "scheduler"));
            Assert.That(checks, Has.Some.Matches<PlatformCheck>(c => c.Origin == PlatformChecks.Content && c.Issue.Kind == "location" && c.Issue.Severity == PlatformIssueSeverity.Error));
            Assert.AreEqual(PlatformIssueSeverity.Error, checks[0].Issue.Severity, "errors first");

            var contentOnly = PlatformChecks.Run(BuildTarget.Android, null, new[] { new ContentSet().Add("shipped:/cities.csv", "Assets/Data/cities.csv") }, new DataContentBuildOptions { ProjectPath = _project });
            Assert.IsEmpty(contentOnly.Where(c => c.Issue.Severity == PlatformIssueSeverity.Error));

            LogAssert.ignoreFailingMessages = true;
            var studio = DataCoreStudio.Open("Platform");
            try
            {
                Assert.AreEqual("Platform", studio.SelectedTool);
                Assert.IsInstanceOf<PlatformTool>(studio.Tool("Platform"));
                studio.Context = ctx;
                studio.Repaint();
            }
            finally { studio.Close(); }
        }

        // ── 10F-04 CLI ─────────────────────────────────────────────

        private int Cli(out string output, params string[] args)
        {
            var w = new StringWriter();
            var task = DataContentCli.ExecuteAsync(args, w);
            Assert.IsTrue(task.Wait(TimeSpan.FromSeconds(60)), "the command finished");
            output = w.ToString();
            return task.Result;
        }

        private string ContentFile(ContentSet set)
        {
            var path = P("content-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, set.ToString());
            return path;
        }

        [Test]
        public void Cli_Validate_Returns_0_For_Good_Content_1_For_Errors_And_2_For_Bad_Usage()
        {
            var good = ContentFile(new ContentSet().Add("shipped:/cities.csv", "Assets/Data/cities.csv"));
            var bad = ContentFile(new ContentSet().Add("shipped:/leaky.csv", "Assets/Data/leaky.csv"));
            Assert.AreEqual(DataContentCli.Ok, Cli(out var o1, "validate", "--target", "android", "--target", "webgl", "--content", good, "--project-path", _project), o1);
            Assert.AreEqual(DataContentCli.Failed, Cli(out var o2, "validate", "--target", "android", "--content", bad, "--project-path", _project), o2);
            StringAssert.Contains("secret", o2);
            StringAssert.DoesNotContain(Token, o2);
            Assert.AreEqual(DataContentCli.Usage, Cli(out _, "frobnicate"));
            Assert.AreEqual(DataContentCli.Usage, Cli(out _, "validate", "--target", "gameboy", "--content", good, "--project-path", _project));
            Assert.AreEqual(DataContentCli.Usage, Cli(out _, "prepare", "--project-path", _project));                        // no target
            Assert.AreEqual(DataContentCli.Usage, Cli(out _));
            Assert.AreEqual(DataContentCli.Ok, Cli(out var help, "help"));
            StringAssert.Contains("snapshot", help);
        }

        [Test]
        public void Cli_Prepare_And_Cleanup()
        {
            var good = ContentFile(new ContentSet().Add("shipped:/cities.csv", "Assets/Data/cities.csv"));
            var bad = ContentFile(new ContentSet().Add("shipped:/leaky.csv", "Assets/Data/leaky.csv"));
            Assert.AreEqual(DataContentCli.Ok, Cli(out var o1, "prepare", "--target", "webgl", "--content", good, "--project-path", _project, "--content-version", "ci-7"), o1);
            Assert.IsTrue(File.Exists(Shipped("cities.csv")));
            Assert.AreEqual("ci-7", ContentManifest.Parse(File.ReadAllText(Shipped("manifest.json"))).ContentVersion);
            Assert.AreEqual(DataContentCli.Ok, Cli(out var o2, "cleanup", "--project-path", _project), o2);
            Assert.IsFalse(File.Exists(Shipped("cities.csv")));
            Assert.AreEqual(DataContentCli.Failed, Cli(out var o3, "prepare", "--target", "android", "--content", bad, "--project-path", _project), o3);
            Assert.IsFalse(File.Exists(Shipped("leaky.csv")));
        }

        [Test]
        public void Cli_Pack_And_Snapshot_A_Project()
        {
            var data = P("data");
            WriteFile(Path.Combine(data, "cities.csv"), "id,name\n1,Oslo\n2,Lima\n");
            var projectDir = P("World.dcproject");
            using (var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: new ManagedFileSystem(data)) }))
            {
                var o = new SourceOptions { Mode = SourceMode.Reference, Dataset = "cities.csv" };
                o.Connection["root"] = data;
                ctx.Sources.Register("cities", new FileConnector(), o);
                ctx.Datasets.CreateTable("notes", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(new Dictionary<string, object> { ["id"] = 1 });
                DataProject.Save(ctx, "World.dcproject", "world", new ManagedFileSystem(_project));
            }
            Assert.AreEqual(DataContentCli.Ok, Cli(out var o1, "pack", "--project", projectDir, "--out", "Build/world.dcpack", "--project-path", _project), o1);
            var pack1 = File.ReadAllBytes(P("Build", "world.dcpack"));
            Assert.AreEqual(DataContentCli.Ok, Cli(out _, "pack", "--project", projectDir, "--out", "Build/world.dcpack", "--project-path", _project));
            CollectionAssert.AreEqual(pack1, File.ReadAllBytes(P("Build", "world.dcpack")), "deterministic");
            using (var back = ProjectExchange.Unpack(pack1)) Assert.IsTrue(back.Datasets.Contains("notes"));

            Assert.AreEqual(DataContentCli.Ok, Cli(out var o2, "snapshot", "--project", projectDir, "--source", "cities", "--out", "Build/cities.parquet", "--project-path", _project), o2);
            Assert.IsTrue(File.Exists(P("Build", "cities.parquet")));
            Assert.IsTrue(File.Exists(P("Build", "cities.parquet" + SourceSnapshot.SidecarSuffix)));
            Assert.AreEqual(DataContentCli.Usage, Cli(out _, "snapshot", "--project", projectDir, "--source", "nope", "--out", "x.parquet", "--project-path", _project));
            Assert.AreEqual(DataContentCli.Usage, Cli(out _, "pack", "--project", P("missing.dcproject"), "--out", "x.dcpack", "--project-path", _project));
        }
    }
}
