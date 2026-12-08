using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Editor;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace AroAro.DataCore.Tests
{
    /// <summary>
    /// Regression tests for the review of PR #194 (10F-02…04): the build step never damages or leaves junk in the project and
    /// never fails a build on ordinary game data. Each test works in its own temporary "project" folder.
    /// </summary>
    public sealed class ContentBuildReviewTests
    {
        private string _project;

        private string P(params string[] parts) => Path.Combine(new[] { _project }.Concat(parts).ToArray());
        private string Shipped(params string[] parts) => Path.Combine(new[] { _project, "Assets", "StreamingAssets", "DataCore" }.Concat(parts).ToArray());
        private string LastBuild => P("Library", "DataCore", "LastBuild.json");
        private string Marker => DataContentBuild.MarkerPath(P("Assets", "StreamingAssets"), "DataCore");

        private void WriteFile(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }

        [SetUp]
        public void SetUp()
        {
            _project = Path.Combine(Path.GetTempPath(), "dc-content-review-" + Guid.NewGuid().ToString("N"));
            WriteFile(P("Assets", "Data", "cities.csv"), "id,name\n1,Oslo\n");
            WriteFile(P("Assets", "Data", "more", "towns.csv"), "id,name\n2,Lima\n");
        }

        [TearDown]
        public void TearDown()
        {
            if (!Directory.Exists(_project)) return;
            foreach (var f in Directory.GetFiles(_project, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_project, true);
        }

        private DataContentBuildOptions Options(params ContentItem[] items)
            => new DataContentBuildOptions { Content = new[] { new ContentSet(items) }, ProjectPath = _project };

        private DataContentSettings Settings(params DataContentSettings.Item[] items)
        {
            var s = ScriptableObject.CreateInstance<DataContentSettings>();
            s.Content.AddRange(items);
            return s;
        }

        private bool NothingLeft() => !Directory.Exists(P("Assets", "StreamingAssets")) && !File.Exists(Marker);

        // ── #1 read-only sources, files that cannot be removed ─────

        [Test]
        public void Copies_Of_Read_Only_Sources_Are_Removable()
        {
            File.SetAttributes(P("Assets", "Data", "cities.csv"), FileAttributes.ReadOnly);
            var report = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv")));
            Assert.IsFalse(File.GetAttributes(Shipped("cities.csv")).HasFlag(FileAttributes.ReadOnly));
            DataContentBuild.Cleanup(report);
            Assert.IsEmpty(report.CleanupProblems);
            Assert.IsTrue(NothingLeft());
        }

        [Test]
        public void A_File_That_Cannot_Be_Removed_Is_Reported_And_Never_Blocks_The_Next_Build()
        {
            DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv")));
            DataContentBuildReport second;
            using (new FileStream(Shipped("cities.csv"), FileMode.Open, FileAccess.Read, FileShare.None))     // locked (an open handle, antivirus …)
                second = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(new ContentItem("shipped:/towns.csv", "Assets/Data/more/towns.csv")));
            Assert.That(second.Issues, Has.Some.Matches<PlatformIssue>(i => i.Kind == "cleanup" && i.Severity == PlatformIssueSeverity.Warning));
            Assert.IsTrue(File.Exists(Shipped("towns.csv")));
            DataContentBuild.Cleanup(second);
            DataContentBuild.Recover(_project, "DataCore", keepCli: false);
            Assert.IsTrue(NothingLeft(), "removed once it is no longer locked");
        }

        [Test]
        public void Placement_Errors_Are_Reported_With_The_Original_Error()
        {
            WriteFile(P("Assets", "StreamingAssets", "DataCore"), "a file where the content folder should be");
            var ex = Assert.Throws<BuildFailedException>(() => DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv"))));
            StringAssert.Contains("IOException", ex.Message);
            Assert.AreEqual("a file where the content folder should be", File.ReadAllText(P("Assets", "StreamingAssets", "DataCore")));
        }

        [Test]
        public void Cleanup_Keeps_A_File_Someone_Changed_After_The_Build_Placed_It()
        {
            var report = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv")));
            File.WriteAllText(Shipped("cities.csv"), "id\n42\n");
            DataContentBuild.Cleanup(report);
            Assert.AreEqual("id\n42\n", File.ReadAllText(Shipped("cities.csv")));
            Assert.That(report.CleanupProblems, Has.Some.Contains("changed"));
        }

        // ── #2 failed or cancelled builds ──────────────────────────

        [Test]
        public void A_Failed_Build_Is_Undone_By_The_Next_Build_Even_With_Nothing_Declared()
        {
            WriteFile(Shipped("manifest.json"), "{\"format\":1,\"contentVersion\":\"mine\",\"files\":[]}");
            var before = File.ReadAllBytes(Shipped("manifest.json"));
            var hook = Options(new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv"));
            hook.Owner = DataContentBuild.OwnerBuild;
            DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, hook);              // the build then fails: no post-process, no cleanup
            Assert.IsTrue(File.Exists(Shipped("cities.csv")));

            var empty = Settings();
            try { Assert.IsNull(DataContentBuildProcessor.Preprocess(BuildTarget.StandaloneWindows64, empty, null, _project)); }
            finally { UnityEngine.Object.DestroyImmediate(empty); }
            Assert.IsFalse(File.Exists(Shipped("cities.csv")));
            Assert.IsFalse(File.Exists(Marker));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Shipped("manifest.json")), "the project's manifest is restored");
        }

        [Test]
        public void Recovery_Works_Without_Library()
        {
            var report = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv")));
            Assert.IsTrue(File.Exists(Marker));
            StringAssert.DoesNotStartWith(Path.GetFullPath(P("Assets", "StreamingAssets")), Path.GetFullPath(Marker), "the record is outside StreamingAssets (never shipped)");
            StringAssert.StartsWith(".", Path.GetFileName(Marker), "hidden: Unity does not import it");
            Directory.Delete(P("Library"), true);
            var r = DataContentBuild.Recover(_project, "DataCore", keepCli: true);
            Assert.IsTrue(r.CleanedUp);
            Assert.IsTrue(NothingLeft());
        }

        // ── #3 / #6 shipped:/ folders and unplaceable items ────────

        [Test]
        public void A_Folder_On_The_Shipped_Root_Is_Placed_There()
        {
            var report = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(new ContentItem("shipped:/", "Assets/Data")));
            Assert.IsTrue(File.Exists(Shipped("cities.csv")));
            Assert.IsTrue(File.Exists(Shipped("more", "towns.csv")));
            CollectionAssert.AreEqual(new[] { "cities.csv", "more/towns.csv" }, report.Manifest.Files.Select(f => f.Path).ToArray());
            DataContentBuild.Cleanup(report);
            Assert.IsTrue(NothingLeft());
        }

        [Test]
        public void Items_The_Build_Cannot_Place_Fail_Instead_Of_Shipping_Nothing()
        {
            foreach (var item in new[] { new ContentItem("memory:/cities.csv", "Assets/Data/cities.csv"), new ContentItem("shipped:/", "Assets/Data/cities.csv") })
            {
                var ex = Assert.Throws<BuildFailedException>(() => DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, Options(item)));
                StringAssert.Contains("location", ex.Message);
                Assert.IsTrue(NothingLeft());
            }
        }

        // ── #4 ordinary data never fails the build ─────────────────

        [Test]
        public void Ordinary_Game_Data_Builds_And_A_Real_Key_Does_Not()
        {
            WriteFile(P("Assets", "Data", "achievements.csv"), "id,title,secret\n1,Hidden room,true\n");
            WriteFile(P("Assets", "Data", "nlp.csv"), "token,token_id,auth_token_ttl\nthe,17,3600\n");
            WriteFile(P("Assets", "Data", "strings.json"), "{\"en\":{\"secret_door\":\"You found the secret door!\",\"token\":\"Token\"}}");
            var ok = DataContentBuild.Prepare(BuildTarget.Android, Options(new ContentItem("shipped:/achievements.csv", "Assets/Data/achievements.csv"),
                new ContentItem("shipped:/nlp.csv", "Assets/Data/nlp.csv"), new ContentItem("shipped:/strings.json", "Assets/Data/strings.json")));
            Assert.AreEqual(0, ok.Errors, string.Join("\n", ok.Issues));
            DataContentBuild.Cleanup(ok);

            WriteFile(P("Assets", "Data", "keys.csv"), "id,note\n1,ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghij0123\n");
            Assert.Throws<BuildFailedException>(() => DataContentBuild.Prepare(BuildTarget.Android, Options(new ContentItem("shipped:/keys.csv", "Assets/Data/keys.csv"))));
            Assert.IsTrue(NothingLeft());
        }

        // ── #5 CLI prepare, then the editor build, then CLI cleanup ─

        private int Cli(out string output, params string[] args)
        {
            var w = new StringWriter();
            var task = DataContentCli.ExecuteAsync(args, w);
            Assert.IsTrue(task.Wait(TimeSpan.FromSeconds(60)));
            output = w.ToString();
            return task.Result;
        }

        [Test]
        public void Cli_Prepare_Then_A_Build_Then_Cli_Cleanup()
        {
            var list = P("content.json");
            File.WriteAllText(list, new ContentSet().Add("shipped:/cities.csv", "Assets/Data/cities.csv").ToString());
            Assert.AreEqual(DataContentCli.Ok, Cli(out var o1, "prepare", "--target", "android", "--content", list, "--project-path", _project), o1);
            Assert.IsTrue(File.Exists(Shipped("cities.csv")));

            // The build: the hook (with other content in its settings) keeps the CLI's content, places nothing, checks it.
            var settings = Settings(new DataContentSettings.Item { location = "shipped:/towns.csv", source = "Assets/Data/more/towns.csv" });
            try
            {
                var hook = DataContentBuildProcessor.Preprocess(BuildTarget.Android, settings, null, _project);
                Assert.IsTrue(hook.UsedExisting);
                Assert.IsEmpty(hook.PlacedFiles);
                Assert.IsTrue(File.Exists(Shipped("cities.csv")), "the CLI's content is still there for the build");
                Assert.IsFalse(File.Exists(Shipped("towns.csv")));
                DataContentBuild.Cleanup(hook);                                           // the hook's post-process
                Assert.IsTrue(File.Exists(Shipped("cities.csv")), "the hook does not remove the CLI's content");
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }

            Assert.AreEqual(DataContentCli.Ok, Cli(out var o2, "cleanup", "--project-path", _project), o2);
            Assert.IsTrue(NothingLeft());
        }

        [Test]
        public void Cli_Honours_The_Level()
        {
            WriteFile(P("Assets", "Data", "keys.csv"), "id,note\n1,ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghij0123\n");
            var list = P("bad.json");
            File.WriteAllText(list, new ContentSet().Add("shipped:/keys.csv", "Assets/Data/keys.csv").ToString());
            Assert.AreEqual(DataContentCli.Failed, Cli(out _, "validate", "--target", "android", "--content", list, "--project-path", _project));
            Assert.AreEqual(DataContentCli.Ok, Cli(out var warn, "validate", "--target", "android", "--content", list, "--project-path", _project, "--level", "Warn"), warn);
            StringAssert.Contains("not failing", warn);
            Assert.AreEqual(DataContentCli.Ok, Cli(out var prep, "prepare", "--target", "android", "--content", list, "--project-path", _project, "--level", "Warn"), prep);
            Assert.IsTrue(File.Exists(Shipped("keys.csv")));
            Assert.AreEqual(DataContentCli.Ok, Cli(out _, "cleanup", "--project-path", _project));
            Assert.IsTrue(NothingLeft());
        }

        // ── #7 URL secrets in every output channel ─────────────────

        [Test]
        public void Url_Secrets_Never_Reach_Any_Output()
        {
            const string pass = "Hunt3r2SuperSecretPw";
            var url = "https://bob:" + pass + "@example.org/a.csv?token=" + pass;
            var options = Options(new ContentItem(url));
            var ex = Assert.Throws<BuildFailedException>(() => DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, options));
            StringAssert.Contains("secret", ex.Message);
            StringAssert.DoesNotContain(pass, ex.Message);
            StringAssert.DoesNotContain(pass, File.ReadAllText(LastBuild));
            var list = P("url.json");
            File.WriteAllText(list, new ContentSet().Add(url).ToString());
            Assert.AreEqual(DataContentCli.Failed, Cli(out var cli, "validate", "--target", "desktop", "--content", list, "--project-path", _project));
            StringAssert.DoesNotContain(pass, cli);
            var checks = PlatformChecks.Run(BuildTarget.StandaloneWindows64, null, new[] { new ContentSet().Add(url) }, new DataContentBuildOptions { ProjectPath = _project });
            Assert.That(checks, Has.Some.Matches<PlatformCheck>(c => c.Issue.Kind == "secret"));
            Assert.That(checks.Select(c => c.ToString()), Has.None.Contains(pass));
        }

        // ── #10 root; #11 settings files ───────────────────────────

        [TestCase("../Elsewhere")]
        [TestCase("C:/Elsewhere")]
        [TestCase("\\\\server\\share")]
        [TestCase("")]
        public void Invalid_Roots_Are_Refused(string root)
        {
            var options = Options(new ContentItem("shipped:/cities.csv", "Assets/Data/cities.csv"));
            options.Root = root;
            options.Level = ContentValidationLevel.Off;
            var ex = Assert.Throws<BuildFailedException>(() => DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, options));
            StringAssert.Contains("root", ex.Message);
            Assert.That(DataContentBuild.Validate(PlatformValidator.Desktop, options), Has.Some.Matches<PlatformIssue>(i => i.Name == "root"));
            Assert.IsNull(DataContentBuild.RootProblem("DataCore/Levels"));
        }

        [Test]
        public void Missing_Settings_Files_Are_Issues_Not_Exceptions()
        {
            var settings = Settings();
            try
            {
                settings.ContentFile = "Assets/missing-content.json";
                settings.PublishedDefinitions = "Assets/missing-defs.json";
                var options = DataContentBuildOptions.FromSettings(settings, BuildTarget.StandaloneWindows64, null, _project);
                Assert.AreEqual(2, options.SetupIssues.Count);
                Assert.That(DataContentBuild.Validate(PlatformValidator.Desktop, options), Has.Some.Matches<PlatformIssue>(i => i.Kind == "settings"));
                Assert.Throws<BuildFailedException>(() => DataContentBuildProcessor.Preprocess(BuildTarget.StandaloneWindows64, settings, null, _project));
                settings.Level = ContentValidationLevel.Warn;
                var warn = DataContentBuildProcessor.Preprocess(BuildTarget.StandaloneWindows64, settings, null, _project);
                Assert.Greater(warn.Errors, 0);
                Assert.IsTrue(NothingLeft());
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }
    }
}
