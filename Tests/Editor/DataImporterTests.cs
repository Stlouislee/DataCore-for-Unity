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
                {
                    var t = (DataTable)a.LoadInto(ctx, "shipped_cities");
                    CollectionAssert.AreEqual(new[] { "id" }, t.Schema.PrimaryKey.ToArray());
                    Assert.AreEqual("Wellington", t.Find(2L)["name"]);
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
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
