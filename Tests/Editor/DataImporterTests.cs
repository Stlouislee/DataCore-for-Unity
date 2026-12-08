using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Editor;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.UnityIntegration;
using AroAro.DataCore.Workspaces;
using NUnit.Framework;
using UnityEngine.TestTools;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Tests
{
    /// <summary>CHECKLIST P10 E (editor): 10E-02 importer and DataAsset, 10E-03 Data Inspector edits with Undo and write-back.</summary>
    public sealed class DataImporterTests
    {
        private const string Dir = "Assets/P10EImporterTest";
        private const string Csv = "id,name,pop\n1,Auckland,1.6\n2,Wellington,0.2\n3,Christchurch,0.4\n";

        private static readonly Schema Cities = Schema.Builder().Add("id", DataType.Int64).Add("name", DataType.String).Add("pop", DataType.Float64).Build();
        private static readonly object[][] Rows = { new object[] { 1L, "Auckland", 1.6 }, new object[] { 2L, "Wellington", 0.2 }, new object[] { 3L, "Christchurch", 0.4 } };

        [SetUp]
        public void SetUp()
        {
            if (AssetDatabase.IsValidFolder(Dir)) AssetDatabase.DeleteAsset(Dir);
            Directory.CreateDirectory(Dir);
            File.WriteAllText(Path.Combine(Dir, "cities.csv"), Csv);
            File.WriteAllText(Path.Combine(Dir, "other.csv"), Csv);
            File.WriteAllText(Path.Combine(Dir, "semi.csv"), Csv.Replace(',', ';'));
            File.WriteAllText(Path.Combine(Dir, "cities.jsonl"), string.Concat(Rows.Select(r => $"{{\"id\":{r[0]},\"name\":\"{r[1]}\",\"pop\":{r[2]}}}\n")));
            File.WriteAllText(Path.Combine(Dir, "cities.geojson"), "{\"type\":\"FeatureCollection\",\"features\":[" + string.Join(",", Rows.Select(r =>
                $"{{\"type\":\"Feature\",\"id\":{r[0]},\"geometry\":{{\"type\":\"Point\",\"coordinates\":[174,-36]}},\"properties\":{{\"name\":\"{r[1]}\",\"pop\":{r[2]}}}}}")) + "]}");
            File.WriteAllText(Path.Combine(Dir, "graph.graphml"), "<graphml xmlns=\"http://graphml.graphdrawing.org/xmlns\"><key id=\"d0\" for=\"node\" attr.name=\"label\" attr.type=\"string\"/>"
                + "<graph edgedefault=\"directed\"><node id=\"a\"><data key=\"d0\">A</data></node><node id=\"b\"><data key=\"d0\">B</data></node><edge source=\"a\" target=\"b\"/></graph></graphml>");
            using (var s = File.Create(Path.Combine(Dir, "cities.parquet"))) new ParquetFormat().Write(s, Cities, Rows, new FormatOptions());
            using (var s = File.Create(Path.Combine(Dir, "cities.arrow"))) new ArrowIpcFormat().Write(s, Cities, Rows, new FormatOptions());
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }

        [TearDown]
        public void TearDown()
        {
            AssetDatabase.DeleteAsset(Dir);
            foreach (var e in EditorDataContexts.Entries.Where(e => e.Name == "assets").ToList()) if (e.Context != null) EditorDataContexts.Close(e.Context);
        }

        private static string P(string file) => Dir + "/" + file;
        private static DataFileImporter Importer(string file) => (DataFileImporter)AssetImporter.GetAtPath(P(file));
        /// <summary>Settings changed from code are saved like the Inspector's Apply: mark the importer dirty, then reimport.</summary>
        private static void Save(AssetImporter importer) { EditorUtility.SetDirty(importer); importer.SaveAndReimport(); }

        private static DataAsset Asset(string file) => AssetDatabase.LoadAssetAtPath<DataAsset>(P(file));

        // ── 10E-02 ──

        [Test]
        public void Primary_Extensions_Import_As_DataAssets_With_Schema_Rows_And_Preview()
        {
            foreach (var (file, format) in new[] { ("cities.parquet", "parquet"), ("cities.arrow", "arrow"), ("cities.jsonl", "jsonl") })
            {
                Assert.IsInstanceOf<DataFileImporter>(AssetImporter.GetAtPath(P(file)), file);
                var a = Asset(file);
                Assert.IsNotNull(a, file);
                Assert.AreEqual(format, a.Format, file);
                CollectionAssert.AreEqual(new[] { "id", "name", "pop" }, a.Schema.Fields.Select(f => f.Name).ToArray(), file);
                Assert.AreEqual(DataType.Int64, a.Schema["id"].Type, file);
                Assert.AreEqual(DataType.Float64, a.Schema["pop"].Type, file);
                Assert.AreEqual(3, a.Rows, file);
                Assert.AreEqual(3, a.Sample.Count, file);
                Assert.AreEqual("Wellington", a.Sample[1][1], file);
                CollectionAssert.IsEmpty(a.Issues, file);
                Assert.AreEqual(ShipMode.Embedded, a.Ship, "Auto embeds small files");
                Assert.IsTrue(a.HasEmbeddedBytes, file);
            }
            var geo = Asset("cities.geojson");
            Assert.AreEqual(DataType.Geometry, geo.Schema["geometry"].Type);
            var graph = Asset("graph.graphml");
            Assert.IsTrue(graph.IsGraph);
            Assert.AreEqual(2, graph.Rows);
            Assert.AreEqual(1, graph.Edges);
        }

        [Test]
        public void Csv_Keeps_Unitys_Importer_Until_Turned_On_And_Only_That_File_Changes()
        {
            Assert.IsFalse(DataFileImport.IsUsedFor(P("cities.csv")));
            Assert.IsInstanceOf<TextAsset>(AssetDatabase.LoadMainAssetAtPath(P("cities.csv")));

            CollectionAssert.AreEqual(new[] { P("cities.csv") }, DataFileImport.UseFor(P("cities.csv"), true).ToArray());
            Assert.IsTrue(DataFileImport.IsUsedFor(P("cities.csv")));
            Assert.AreEqual("csv", Asset("cities.csv").Format);
            Assert.AreEqual(3, Asset("cities.csv").Rows);
            // The other CSV files are untouched.
            Assert.IsFalse(DataFileImport.IsUsedFor(P("other.csv")));
            Assert.IsInstanceOf<TextAsset>(AssetDatabase.LoadMainAssetAtPath(P("other.csv")));
            Assert.IsNull(Asset("other.csv"));

            CollectionAssert.IsEmpty(DataFileImport.UseFor(P("cities.csv"), true), "already on");
            DataFileImport.UseFor(P("cities.csv"), false);
            Assert.IsFalse(DataFileImport.IsUsedFor(P("cities.csv")));
            Assert.IsInstanceOf<TextAsset>(AssetDatabase.LoadMainAssetAtPath(P("cities.csv")));

            Assert.Throws<ArgumentException>(() => DataFileImport.UseFor(P("cities.parquet"), true), "primary extensions need no override");
            var folder = DataFileImport.UseFor(Dir, true);
            CollectionAssert.AreEquivalent(new[] { P("cities.csv"), P("other.csv"), P("semi.csv") }, folder.ToArray());
        }

        [Test]
        public void Settings_Survive_A_Reimport_And_Shape_The_Asset()
        {
            DataFileImport.UseFor(P("semi.csv"), true);
            var imp = Importer("semi.csv");
            imp.delimiter = ";";
            imp.key = new[] { "id" };
            imp.typeOverrides = new List<DataTypeOverride> { new DataTypeOverride { field = "id", type = "int32" } };
            imp.shipAs = DataShipSetting.StreamingAssets;
            Save(imp);

            AssetDatabase.ImportAsset(P("semi.csv"), ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            imp = Importer("semi.csv");
            Assert.AreEqual(";", imp.delimiter);
            CollectionAssert.AreEqual(new[] { "id" }, imp.key);
            Assert.AreEqual("int32", imp.typeOverrides.Single().type);
            Assert.AreEqual(DataShipSetting.StreamingAssets, imp.shipAs);

            var a = Asset("semi.csv");
            CollectionAssert.IsEmpty(a.Issues);
            Assert.AreEqual(DataType.Int32, a.Schema["id"].Type, "type override");
            Assert.AreEqual(DataType.Float64, a.Schema["pop"].Type, "inferred");
            CollectionAssert.AreEqual(new[] { "id" }, a.Key.ToArray());
            Assert.AreEqual(';', a.Options.Delimiter);
            Assert.AreEqual(ShipMode.StreamingAssets, a.Ship);
            Assert.AreEqual("shipped:/P10EImporterTest/semi.csv", a.ShippedLocation);
            Assert.IsFalse(a.HasEmbeddedBytes, "StreamingAssets files are not copied into the asset");
            Assert.IsTrue(File.ReadAllText(P("semi.csv") + ".meta").Contains("DataFileImporter") || File.ReadAllText(P("semi.csv") + ".meta").Contains("delimiter"), "settings live in the .meta");

            // A bad override is reported, not thrown.
            imp.typeOverrides = new List<DataTypeOverride> { new DataTypeOverride { field = "name", type = "int64" } };
            Save(imp);
            Assert.That(Asset("semi.csv").Issues, Has.Some.Contains("3 rows: 'name' is not int64"));
        }

        [Test]
        public void Ship_List_Has_The_StreamingAssets_Assets_With_Their_Source_Files()
        {
            var imp = Importer("cities.parquet");
            imp.shipAs = DataShipSetting.StreamingAssets;
            imp.shippedPath = "world/cities.parquet";
            Save(imp);
            var entries = DataAssets.ShippedToStreamingAssets().Where(e => e.AssetPath.StartsWith(Dir, StringComparison.Ordinal)).ToList();
            var e = entries.Single();
            Assert.AreEqual(P("cities.parquet"), e.AssetPath);
            Assert.AreEqual("world/cities.parquet", e.ShippedPath);
            Assert.AreEqual("shipped:/world/cities.parquet", e.Location);
            Assert.IsTrue(File.Exists(e.SourceFile));
            Assert.AreEqual(new FileInfo(e.SourceFile).Length, e.Bytes);
            Assert.AreEqual("parquet", e.Format);

            var other = Importer("cities.arrow");
            other.shipAs = DataShipSetting.StreamingAssets;
            other.shippedPath = "world/cities.parquet";
            Save(other);
            Assert.Throws<InvalidOperationException>(() => DataAssets.ShippedToStreamingAssets(), "two files on one shipped path are refused");
        }

        [Test]
        public void A_DataAsset_Loads_Into_A_Context_Embedded_And_From_A_Shipped_Mount()
        {
            var a = Asset("cities.parquet");
            using (var ctx = DataContext.Create())
            {
                var t = (DataTable)a.LoadInto(ctx);
                Assert.AreEqual("cities", t.Name);
                Assert.AreEqual(3, t.Count);
            }

            var imp = Importer("cities.parquet");
            imp.shipAs = DataShipSetting.StreamingAssets;
            imp.key = new[] { "id" };
            Save(imp);
            a = Asset("cities.parquet");
            // As the build places it (DataContentBuild.Prepare) and ShippedContent mounts it: shipped:/<ShippedPath>.
            var root = Path.Combine(Path.GetTempPath(), "datacore-p10e-" + Guid.NewGuid().ToString("N"));
            try
            {
                var target = Path.Combine(root, a.ShippedPath);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(P("cities.parquet"), target);
                var mounted = new MountedFileSystem(new InMemoryFileSystem()).Mount(DataLocation.Shipped, new ReadOnlyFileSystem(new ManagedFileSystem(root, confined: true)));
                using (var ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(fileSystem: mounted) }))
                using (var shipped = a.OpenShipped(mounted))
                {
                    var t = (DataTable)DataFiles.Load(ctx, "shipped_cities", shipped, a.FileName, a.Options, a.Key, format: a.Format);
                    CollectionAssert.AreEqual(new[] { "id" }, t.Schema.PrimaryKey.ToArray());
                    Assert.AreEqual("Wellington", t.Find(2L)["name"]);
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        [Test]
        public void In_The_Editor_LoadInto_Reads_The_Source_File_Not_A_Stale_Copy()
        {
            var a = Asset("cities.jsonl");
            Assert.AreEqual(ShipMode.Embedded, a.Ship);
            // The file changes on disk before any reimport: the embedded bytes are stale, the source is not.
            File.AppendAllText(P("cities.jsonl"), "{\"id\":4,\"name\":\"Hamilton\",\"pop\":0.18}\n");
            using (var ctx = DataContext.Create())
                Assert.AreEqual(4, ((DataTable)a.LoadInto(ctx)).Count);
        }

        [Test]
        public void A_Failing_Override_Imports_And_Loads_The_Same_Way()
        {
            var imp = Importer("cities.jsonl");
            imp.typeOverrides = new List<DataTypeOverride> { new DataTypeOverride { field = "name", type = "int64" } };
            imp.key = new[] { "id" };
            Save(imp);
            var a = Asset("cities.jsonl");
            Assert.AreEqual(3, a.FailedValues, "shown in the Inspector, available to the validator");
            using (var ctx = DataContext.Create())
            {
                var t = (DataTable)a.LoadInto(ctx, out var problems);
                Assert.AreEqual(3, t.Count, "the load does not throw: values that do not convert are null, as in the probe");
                Assert.IsNull(t.Find(1L)["name"]);
                Assert.That(problems, Has.Some.Contains("3 rows: 'name' is not int64"));
                Assert.That(a.Issues, Has.Some.Contains("3 rows: 'name' is not int64"));
            }
        }

        [Test]
        public void A_Bad_Shipped_Path_Is_An_Issue_And_Is_Not_Shipped()
        {
            foreach (var bad in new[] { "../outside.parquet", "C:/x.parquet", ".", "a/.." })
            {
                var imp = Importer("cities.parquet");
                imp.shipAs = DataShipSetting.StreamingAssets;
                imp.shippedPath = bad;
                Save(imp);
                var a = Asset("cities.parquet");
                Assert.IsNotNull(a, $"{bad}: the asset keeps its main object");
                Assert.AreEqual("", a.ShippedPath ?? "", bad);
                Assert.IsNull(a.ShippedLocation, bad);
                Assert.That(a.Issues, Has.Some.Contains("Shipped path"), bad);
                Assert.IsFalse(DataAssets.ShippedToStreamingAssets(new string[0]).Any(e => e.AssetPath == P("cities.parquet")), bad);
            }
        }

        [Test]
        public void Files_Too_Large_To_Probe_Import_With_An_Issue()
        {
            long limit = DataFileImporter.MaxProbeBytes;
            try
            {
                DataFileImporter.MaxProbeBytes = 16;
                AssetDatabase.ImportAsset(P("cities.parquet"), ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                var a = Asset("cities.parquet");
                Assert.IsNotNull(a);
                Assert.IsNull(a.Schema);
                Assert.AreEqual("parquet", a.Format);
                Assert.That(a.Issues, Has.Some.Contains("more than the importer reads"));
            }
            finally
            {
                DataFileImporter.MaxProbeBytes = limit;
                AssetDatabase.ImportAsset(P("cities.parquet"), ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            }
        }

        [Test]
        public void Auto_Large_Files_Ship_Only_When_Build_Content_References_Them()
        {
            // Over 1 MB with Ship as Auto: StreamingAssets, but only shipped when something in the build uses it.
            var big = new StringBuilder();
            for (int i = 0; big.Length < (1 << 20) + 1024; i++) big.Append("{\"id\":").Append(i).Append(",\"name\":\"row number ").Append(i).Append("\"}\n");
            File.WriteAllText(P("big.jsonl"), big.ToString());
            AssetDatabase.ImportAsset(P("big.jsonl"), ImportAssetOptions.ForceSynchronousImport);
            var a = Asset("big.jsonl");
            Assert.AreEqual(ShipMode.StreamingAssets, a.Ship);
            Assert.IsTrue(a.ShipIsAutomatic);
            Assert.IsFalse(DataAssets.ShippedToStreamingAssets(new string[0]).Any(e => e.AssetPath == P("big.jsonl")), "not referenced: not shipped");

            var holder = ScriptableObject.CreateInstance<DataAssetHolder>();
            holder.data = a;
            AssetDatabase.CreateAsset(holder, P("holder.asset"));
            var entry = DataAssets.ShippedToStreamingAssets(new[] { P("holder.asset") }).Single(e => e.AssetPath == P("big.jsonl"));
            Assert.AreEqual("referenced", entry.Reason);

            // Explicit StreamingAssets always ships, referenced or not.
            var imp = Importer("cities.parquet");
            imp.shipAs = DataShipSetting.StreamingAssets;
            Save(imp);
            Assert.AreEqual("explicit", DataAssets.ShippedToStreamingAssets(new string[0]).Single(e => e.AssetPath == P("cities.parquet")).Reason);
        }

        [Test]
        public void Auto_Large_Files_In_Packages_Never_Ship_Explicit_Ones_Do()
        {
            // A data file inside a package (this package, which the test host references as a local, writable package).
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(DataAsset).Assembly);
            Assert.IsNotNull(package);
            var assetPath = $"Packages/{package.name}/P10EPackageTmp.jsonl";
            var big = new StringBuilder();
            for (int i = 0; big.Length < (1 << 20) + 1024; i++) big.Append("{\"id\":").Append(i).Append(",\"name\":\"row number ").Append(i).Append("\"}\n");
            File.WriteAllText(Path.Combine(package.resolvedPath, "P10EPackageTmp.jsonl"), big.ToString());
            try
            {
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
                var a = AssetDatabase.LoadAssetAtPath<DataAsset>(assetPath);
                Assert.IsNotNull(a);
                Assert.AreEqual(ShipMode.StreamingAssets, a.Ship);
                Assert.IsTrue(a.ShipIsAutomatic);
                var holder = ScriptableObject.CreateInstance<DataAssetHolder>();
                holder.data = a;
                AssetDatabase.CreateAsset(holder, P("pkgholder.asset"));
                Assert.IsTrue(AssetDatabase.GetDependencies(P("pkgholder.asset"), true).Contains(assetPath), "the holder does reference it");
                Assert.IsFalse(DataAssets.ShippedToStreamingAssets(new[] { P("pkgholder.asset") }).Any(e => e.AssetPath == assetPath), "Auto files in packages never ship");

                var imp = (DataFileImporter)AssetImporter.GetAtPath(assetPath);
                imp.shipAs = DataShipSetting.StreamingAssets;
                Save(imp);
                Assert.AreEqual("explicit", DataAssets.ShippedToStreamingAssets(new string[0]).Single(e => e.AssetPath == assetPath).Reason);
            }
            finally
            {
                AssetDatabase.DeleteAsset(assetPath);
                var file = Path.Combine(package.resolvedPath, "P10EPackageTmp.jsonl");
                if (File.Exists(file)) File.Delete(file);
                if (File.Exists(file + ".meta")) File.Delete(file + ".meta");
            }
        }

        // ── 10E-03 ──

        [Test]
        public void Edit_Write_Back_Reimport_Then_Undo_And_Redo()
        {
            DataFileImport.UseFor(P("semi.csv"), true);
            var imp = Importer("semi.csv");
            imp.delimiter = ";";
            imp.key = new[] { "id" };
            Save(imp);
            var asset = Asset("semi.csv");

            using (var ctx = DataContext.Create())
            {
                var table = (DataTable)DataAssets.OpenInEditor(asset, ctx);
                Assert.AreSame(asset, DataAssets.SourceOf(table));
                int steps = DataEdits.UndoableSteps;
                DataEdits.Patch(table, 2L, new Dictionary<string, object> { ["name"] = "Te Whanganui-a-Tara", ["pop"] = 0.25 });
                DataEdits.Insert(table, new Dictionary<string, object> { ["id"] = 0L, ["name"] = "Hamilton", ["pop"] = 0.18 });
                Assert.AreEqual(steps + 2, DataEdits.UndoableSteps);

                DataEdits.WriteBack(table);
                var text = File.ReadAllText(P("semi.csv"));
                StringAssert.StartsWith("id;name;pop\n1;Auckland;1.6\n2;Te Whanganui-a-Tara;0.25\n3;Christchurch;0.4\n0;Hamilton;0.18\n", text.Replace("\r\n", "\n"),
                    "delimiter and header kept; rows keep the file's order, the new one last");

                // Reimported: the asset and a fresh load equal the edited table.
                asset = Asset("semi.csv");
                Assert.AreEqual(4, asset.Rows);
                using (var check = DataContext.Create())
                {
                    var back = (DataTable)asset.LoadInto(check);
                    foreach (var r in table.Records)
                    {
                        var other = back.Find(r["id"]);
                        Assert.IsNotNull(other);
                        Assert.AreEqual(r["name"], other["name"]);
                        Assert.AreEqual(r["pop"], other["pop"]);
                    }
                    Assert.AreEqual(table.Count, back.Count);
                }

                Undo.PerformUndo();                                       // the insert
                Assert.IsFalse(table.Contains(0L));
                Undo.PerformUndo();                                       // the patch
                Assert.AreEqual("Wellington", table.Find(2L)["name"]);
                Assert.AreEqual(0.2, table.Find(2L)["pop"]);
                Undo.PerformRedo();
                Assert.AreEqual("Te Whanganui-a-Tara", table.Find(2L)["name"]);
                StringAssert.Contains("Te Whanganui-a-Tara", File.ReadAllText(P("semi.csv")), "undo changes the table, never the file");
            }
        }

        private DataTable OpenSemi(DataContext ctx)
        {
            DataFileImport.UseFor(P("semi.csv"), true);
            var imp = Importer("semi.csv");
            imp.delimiter = ";";
            imp.key = new[] { "id" };
            Save(imp);
            return (DataTable)DataAssets.OpenInEditor(Asset("semi.csv"), ctx);
        }

        [Test]
        public void Write_Back_Refuses_A_File_Changed_On_Disk_Since_It_Was_Opened()
        {
            using var ctx = DataContext.Create();
            var table = OpenSemi(ctx);
            DataEdits.Patch(table, 1L, new Dictionary<string, object> { ["name"] = "Tāmaki" });
            File.AppendAllText(P("semi.csv"), "9;Napier;0.06\n");                 // someone else's change
            var before = File.ReadAllText(P("semi.csv"));
            var ex = Assert.Throws<WriteBackRefusedException>(() => DataEdits.WriteBack(table));
            StringAssert.Contains("changed on disk", ex.Message);
            Assert.AreEqual(before, File.ReadAllText(P("semi.csv")));
        }

        [Test]
        public void Write_Back_Is_Atomic_And_Refuses_A_Read_Only_File()
        {
            using var ctx = DataContext.Create();
            var table = OpenSemi(ctx);
            DataEdits.Patch(table, 1L, new Dictionary<string, object> { ["name"] = "Tāmaki" });
            var full = Path.GetFullPath(P("semi.csv"));
            var before = File.ReadAllBytes(full);
            File.SetAttributes(full, FileAttributes.ReadOnly);
            try
            {
                Assert.Throws<WriteBackRefusedException>(() => DataEdits.WriteBack(table));
                CollectionAssert.AreEqual(before, File.ReadAllBytes(full));
            }
            finally { File.SetAttributes(full, FileAttributes.Normal); }
            DataEdits.WriteBack(table);
            Assert.IsFalse(File.Exists(full + ".datacore~"), "no temporary file is left");
            StringAssert.Contains("1;Tāmaki;1.6", File.ReadAllText(full));
        }

        [Test]
        public void Undo_Is_Skipped_When_The_Table_Changed_Outside_DataEdits()
        {
            using var ctx = DataContext.Create();
            var table = OpenSemi(ctx);
            DataEdits.Patch(table, 1L, new Dictionary<string, object> { ["name"] = "Edited" });
            table.Patch(2L, new Dictionary<string, object> { ["name"] = "Outside" });   // not through DataEdits
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("changed outside the Data Inspector"));
            Undo.PerformUndo();
            Assert.AreEqual("Outside", table.Find(2L)["name"], "the outside change is not lost");
            Assert.AreEqual("Edited", table.Find(1L)["name"]);
        }

        [Test]
        public void Edits_That_Change_Nothing_Or_Fail_Leave_No_Undo_Step_And_Unwritable_Formats_Are_Refused()
        {
            using var ctx = DataContext.Create();
            var table = (DataTable)DataAssets.OpenInEditor(Asset("cities.geojson"), ctx);
            int steps = DataEdits.UndoableSteps;
            Assert.Catch(() => DataEdits.Patch(table, 99L, new Dictionary<string, object> { ["name"] = "x" }));
            DataEdits.Edit(table, "nothing", () => { });
            Assert.AreEqual(steps, DataEdits.UndoableSteps);
            Assert.Throws<CapabilityNotSupportedException>(() => DataEdits.WriteBack(table));
        }
    }
}
