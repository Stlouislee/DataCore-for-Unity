using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AroAro.DataCore.Tests
{
    /// <summary>
    /// CHECKLIST 10B-03 (<c>ShippedContent.MountAsync</c>: Direct, Memory, PersistentCache, simulated Android and
    /// WebGL paths) and 10B-04 (the bootstrap's <c>MountedFileSystem</c>, <c>TextAssetFileSystem</c>).
    /// </summary>
    public sealed class ShippedContentTests
    {
        private string _root, _content, _cache;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Application.temporaryCachePath, "dc-shipped-" + Guid.NewGuid().ToString("N"));
            _content = Path.Combine(_root, "StreamingAssets", "DataCore");
            _cache = Path.Combine(_root, "cache");
            Directory.CreateDirectory(Path.Combine(_content, "tables"));
            WriteCities(Path.Combine(_content, "cities.parquet"), 500);
            File.WriteAllText(Path.Combine(_content, "tables", "notes.csv"), "id,note\n1,first\n2,second\n");
            WriteManifest("v1");
        }

        [TearDown]
        public void TearDown()
        {
            ShippedContent.Unmount();
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }

        private static void WriteCities(string path, int count)
        {
            var schema = Schema.Builder().Add("id", DataType.Int32).Add("name", DataType.String).Add("pop", DataType.Int64).Build();
            var rows = Enumerable.Range(1, count).Select(i => new object[] { i, "city" + i, (long)i * 1000 }).ToList();
            using (var f = File.Create(path)) new ParquetFormat().Write(f, schema, rows, new FormatOptions());
        }

        private void WriteManifest(string version)
            => File.WriteAllText(Path.Combine(_content, ContentManifest.DefaultFileName),
                ContentManifest.Build(new ManagedFileSystem(_content), "", version).ToJson().ToJson(true));

        private static IEnumerator Await(Task task, float seconds = 30)
        {
            float until = Time.realtimeSinceStartup + seconds;
            while (!task.IsCompleted && Time.realtimeSinceStartup < until) yield return null;
            Assert.IsTrue(task.IsCompleted, "timed out");
        }

        /// <summary>Reads the shipped Parquet through the file connector (root shipped:/) and runs a query.</summary>
        private static void QueryShippedParquet(int expectedRows)
        {
            using (var ctx = DataContext.Create())
            {
                var options = SourceOptions.Import();
                options.Connection["root"] = "shipped:/";
                options.Dataset = "cities.parquet";
                ctx.Sources.Register("cities", new FileConnector(), options);
                Assert.AreEqual(expectedRows, ctx.Datasets.GetTable("cities").Count);
                var r = ctx.Queries.Execute(Plan.Query.From("cities").Where("pop", CompareOp.Greater, 498_000L).OrderBy("id").Plan);
                CollectionAssert.AreEqual(new object[] { "city499", "city500" }.Take(Math.Max(0, expectedRows - 498)).ToArray(), r.Column("name").ToArray());
                Assert.IsFalse(PlatformValidator.Validate(ctx, PlatformValidator.WebGL).Any(i => i.Kind == "source" && i.Severity == PlatformIssueSeverity.Error));
            }
        }

        [UnityTest]
        public IEnumerator Simulated_Android_Loads_Small_Content_Into_Memory_And_Queries_Parquet()
        {
            var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "android" });
            yield return Await(t);
            Assert.IsNull(t.Exception, t.Exception?.ToString());
            var fs = (ShippedFileSystem)t.Result;
            Assert.AreEqual(Materialize.Memory, fs.Mode);
            Assert.AreEqual("android", fs.Platform);
            StringAssert.StartsWith("file:", fs.Source);                                   // the UnityWebRequest path, as on a device
            Assert.IsTrue(ShippedContent.IsMounted);
            Assert.IsInstanceOf<MountedFileSystem>(DataPlatform.Current.FileSystem);
            CollectionAssert.AreEqual(new[] { "shipped:/tables/notes.csv" }, DataPlatform.Current.FileSystem.List("shipped:/tables").ToArray());
            QueryShippedParquet(500);
            Assert.Throws<AccessDeniedException>(() => DataPlatform.Current.FileSystem.OpenWrite("shipped:/cities.parquet"));
        }

        [UnityTest]
        public IEnumerator Simulated_WebGL_Fetches_Content_Over_A_Url_And_Queries_Parquet()
        {
            var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "webgl", MemoryLimitBytes = 1 });   // over the limit: warns, still Memory
            yield return Await(t);
            Assert.IsNull(t.Exception, t.Exception?.ToString());
            var fs = (ShippedFileSystem)t.Result;
            Assert.AreEqual(Materialize.Memory, fs.Mode);
            Assert.AreEqual("v1", fs.Manifest.ContentVersion);
            QueryShippedParquet(500);

            var refused = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "webgl", Materialize = Materialize.PersistentCache, Install = false });
            yield return Await(refused);
            Assert.IsInstanceOf<CapabilityNotSupportedException>(refused.Exception?.GetBaseException());
        }

        [UnityTest]
        public IEnumerator Simulated_Android_Caches_Large_Content_Once_And_Copies_Only_Changed_Files()
        {
            var options = new ShippedContentOptions { Source = _content, SimulatePlatform = "android", MemoryLimitBytes = 1024, CachePath = _cache };
            var first = ShippedContent.MountAsync(options);
            yield return Await(first);
            Assert.IsNull(first.Exception, first.Exception?.ToString());
            var fs = (ShippedFileSystem)first.Result;
            Assert.AreEqual(Materialize.PersistentCache, fs.Mode);                        // over MemoryLimitBytes: Auto picks the cache (D5)
            Assert.AreEqual(2, fs.CopiedFiles);
            Assert.IsTrue(File.Exists(Path.Combine(_cache, "cities.parquet")));
            QueryShippedParquet(500);

            // Second launch: nothing changed, nothing copied (decided by hash).
            var second = ShippedContent.MountAsync(options);
            yield return Await(second);
            Assert.IsNull(second.Exception, second.Exception?.ToString());
            Assert.AreEqual(0, ((ShippedFileSystem)second.Result).CopiedFiles);
            QueryShippedParquet(500);

            // An update to one file: only that file is copied.
            WriteCities(Path.Combine(_content, "cities.parquet"), 499);
            WriteManifest("v2");
            var third = ShippedContent.MountAsync(options);
            yield return Await(third);
            Assert.IsNull(third.Exception, third.Exception?.ToString());
            Assert.AreEqual(1, ((ShippedFileSystem)third.Result).CopiedFiles);
            QueryShippedParquet(499);
        }

        [UnityTest]
        public IEnumerator Content_That_Does_Not_Match_The_Manifest_Is_Refused()
        {
            var bytes = File.ReadAllBytes(Path.Combine(_content, "tables", "notes.csv"));
            bytes[bytes.Length - 2] ^= 0x01;
            File.WriteAllBytes(Path.Combine(_content, "tables", "notes.csv"), bytes);
            var memory = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "webgl", Install = false });
            yield return Await(memory);
            Assert.IsInstanceOf<InvalidDataException>(memory.Exception?.GetBaseException());
            var cache = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "android", Materialize = Materialize.PersistentCache, CachePath = _cache, Install = false });
            yield return Await(cache);
            Assert.IsInstanceOf<InvalidDataException>(cache.Exception?.GetBaseException());
            Assert.IsFalse(File.Exists(Path.Combine(_cache, "tables", "notes.csv")));
        }

        [UnityTest]
        public IEnumerator Memory_Mode_Preloads_Only_What_Is_Listed_And_Loads_The_Rest_On_Request()
        {
            var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "webgl", Preload = new[] { "tables" } });
            yield return Await(t);
            Assert.IsNull(t.Exception, t.Exception?.ToString());
            var fs = (ShippedFileSystem)t.Result;
            CollectionAssert.AreEqual(new[] { "cities.parquet" }, fs.NotLoaded.ToArray());
            Assert.IsTrue(fs.Exists("cities.parquet"));
            Assert.Throws<InvalidOperationException>(() => fs.OpenRead("cities.parquet"));
            var load = fs.LoadAsync("cities.parquet");
            yield return Await(load);
            Assert.IsNull(load.Exception, load.Exception?.ToString());
            Assert.IsEmpty(fs.NotLoaded);
            QueryShippedParquet(500);
        }

        [UnityTest]
        public IEnumerator The_Editor_Reads_The_Directory_In_Place()
        {
            var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content });
            yield return Await(t);
            Assert.IsNull(t.Exception, t.Exception?.ToString());
            var fs = (ShippedFileSystem)t.Result;
            Assert.AreEqual(Materialize.Direct, fs.Mode);
            Assert.AreEqual("desktop", fs.Platform);
            Assert.IsNotNull(fs.Manifest);
            QueryShippedParquet(500);

            var direct = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "android", Materialize = Materialize.Direct, Install = false });
            yield return Await(direct);
            Assert.IsInstanceOf<CapabilityNotSupportedException>(direct.Exception?.GetBaseException());
        }

        // ── review of PR #191 ──────────────────────────────────────

        [UnityTest]
        public IEnumerator A_Manifest_Cannot_Send_The_Cache_Outside_Its_Directory()
        {
            var outside = Path.Combine(_root, "evil.txt");
            var hash = ContentManifest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("x"));
            foreach (var path in new[] { "../evil.txt", "./C:/evil.txt", "x/../../evil.txt", (_root + "/evil.txt").Replace('\\', '/') })
            {
                File.WriteAllText(Path.Combine(_content, ContentManifest.DefaultFileName),
                    "{\"contentVersion\":\"1\",\"files\":[{\"path\":\"" + path.Replace("\\", "\\\\") + "\",\"bytes\":1,\"sha256\":\"" + hash + "\"}]}");
                var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "android", Materialize = Materialize.PersistentCache, CachePath = _cache, Install = false });
                yield return Await(t);
                Assert.IsTrue(t.IsFaulted, path);
                Assert.IsInstanceOf<FormatException>(t.Exception.InnerException, path + ": " + t.Exception.InnerException);   // refused while reading the manifest
                Assert.IsFalse(File.Exists(outside), path);
            }
        }

        [UnityTest]
        public IEnumerator Concurrent_Mounts_Share_One_Cache_Without_Racing()
        {
            var options = new ShippedContentOptions { Source = _content, SimulatePlatform = "android", Materialize = Materialize.PersistentCache, CachePath = _cache, Install = false };
            var a = ShippedContent.MountAsync(options);
            var b = ShippedContent.MountAsync(options);
            yield return Await(Task.WhenAll(a, b));
            Assert.IsNull(a.Exception, a.Exception?.ToString());
            Assert.IsNull(b.Exception, b.Exception?.ToString());
            Assert.AreEqual(2, ((ShippedFileSystem)a.Result).CopiedFiles + ((ShippedFileSystem)b.Result).CopiedFiles);   // copied once, not twice
        }

        [UnityTest]
        public IEnumerator The_Memory_Limit_Counts_Only_What_Is_Preloaded()
        {
            long notes = new FileInfo(Path.Combine(_content, "tables", "notes.csv")).Length;
            var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "android", MemoryLimitBytes = notes, Preload = new[] { "tables" }, Install = false });
            yield return Await(t);
            Assert.IsNull(t.Exception, t.Exception?.ToString());
            Assert.AreEqual(Materialize.Memory, ((ShippedFileSystem)t.Result).Mode);           // the Parquet file is not loaded, so it does not count
        }

        [UnityTest]
        public IEnumerator Cancelling_A_Mount_Aborts_Cleanly()
        {
            var cts = new System.Threading.CancellationTokenSource();
            var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content, SimulatePlatform = "webgl", Install = false }, cts.Token);
            cts.Cancel();
            yield return Await(t);
            Assert.IsTrue(t.IsCanceled, t.Status + " " + t.Exception);
            for (int i = 0; i < 10; i++) yield return null;                                 // a late abort must not touch a disposed request (no error logged)
        }

        [UnityTest]
        public IEnumerator Replacing_A_Platform_Without_Mounts_Is_Reported()
        {
            var before = DataPlatform.Current;
            try
            {
                DataPlatform.Current = new DataPlatform(before.Capabilities, fileSystem: new ManagedFileSystem(_root), network: before.Network);
                LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("Contexts created before this"));
                var t = ShippedContent.MountAsync(new ShippedContentOptions { Source = _content });
                yield return Await(t);
                Assert.IsNull(t.Exception, t.Exception?.ToString());
                Assert.IsInstanceOf<MountedFileSystem>(DataPlatform.Current.FileSystem);
            }
            finally { ShippedContent.Unmount(); DataPlatform.Current = before; }
        }

        // ── 10B-04 ─────────────────────────────────────────────────

        [Test]
        public void The_Bootstrap_Installs_A_Mounted_File_System_Over_Persistent_Data()
        {
            var p = UnityHostBootstrap.CreatePlatform();
            var mounts = p.FileSystem as MountedFileSystem;
            Assert.IsNotNull(mounts);
            Assert.IsInstanceOf<ManagedFileSystem>(mounts.Default);
            Assert.AreEqual(Path.GetFullPath(Application.persistentDataPath), ((ManagedFileSystem)mounts.Default).Root);
            CollectionAssert.AreEqual(new[] { DataLocation.Persistent }, mounts.Mounts.ToArray());
            Assert.IsInstanceOf<MountedFileSystem>(DataPlatform.Current.FileSystem);       // installed at startup
            var name = "dc-mount-" + Guid.NewGuid().ToString("N") + ".txt";
            try
            {
                using (var w = new StreamWriter(mounts.OpenWrite("persistent:/" + name))) w.Write("x");
                Assert.IsTrue(File.Exists(Path.Combine(Application.persistentDataPath, name)));
                Assert.IsTrue(mounts.Exists(name));                                        // plain paths keep their old meaning
            }
            finally { File.Delete(Path.Combine(Application.persistentDataPath, name)); }
        }

        [Test]
        public void Text_Assets_Mount_As_A_Read_Only_File_System_The_File_Connector_Reads()
        {
            var csv = new TextAsset("id,name\n1,Oslo\n2,Lima\n");
            var assets = new TextAssetFileSystem(new Dictionary<string, TextAsset> { ["data/cities.csv"] = csv });
            CollectionAssert.AreEqual(new[] { "data/cities.csv" }, assets.List("data").ToArray());
            CollectionAssert.AreEqual(new[] { "data" }, assets.ListDirectories("").ToArray());
            Assert.Throws<AccessDeniedException>(() => assets.OpenWrite("data/x.csv"));
            Assert.Throws<AccessDeniedException>(() => assets.Exists("../x"));

            var mounts = (MountedFileSystem)DataPlatform.Current.FileSystem;
            mounts.Mount("assets", assets);
            try
            {
                using (var ctx = DataContext.Create())
                {
                    var options = SourceOptions.Import();
                    options.Connection["root"] = "assets:/data";
                    options.Dataset = "cities.csv";
                    ctx.Sources.Register("cities", new FileConnector(), options);
                    var r = ctx.Queries.Execute(Plan.Query.From("cities").Where("name", CompareOp.Equal, "Lima").Plan);
                    Assert.AreEqual(1, r.Count);
                    Assert.IsEmpty(PlatformValidator.Validate(ctx, PlatformValidator.WebGL).Where(i => i.Kind == "source"));
                }
            }
            finally { mounts.Unmount("assets"); }
        }
    }
}
