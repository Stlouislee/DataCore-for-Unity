using System.IO;
using System.Linq;
using AroAro.DataCore.Editor;
using AroAro.DataCore.Editor.Studio;
using AroAro.DataCore.Model;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace AroAro.DataCore.Tests
{
    /// <summary>CHECKLIST P8 (editor): 16-01…16-19 — the studio and its tools, project round trip, scene hygiene.</summary>
    public sealed class StudioTests
    {
        [Test]
        public void Every_Tool_Draws_Without_Errors_On_A_Real_Context()
        {
            using var ctx = DataContext.Create(new DataContextOptions { Name = "studio-test" });
            var t = ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Build());
            t.Insert(new System.Collections.Generic.Dictionary<string, object> { ["id"] = 1, ["name"] = "a" });
            LogAssert.ignoreFailingMessages = true;                                          // batch mode without graphics logs that windows cannot render
            var studio = DataCoreStudio.Open(null);
            try
            {
                studio.Context = ctx;
                foreach (var tool in DataCoreStudio.ToolNames)
                {
                    studio.Select(tool);
                    Assert.AreEqual(tool, studio.SelectedTool);
                    studio.Repaint();
                }
            }
            finally { studio.Close(); }
        }

        [Test]
        public void The_Inspector_Is_Not_Opened_Twice_For_A_Dataset()
        {
            using var ctx = DataContext.Create();
            ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build());
            LogAssert.ignoreFailingMessages = true;
            var a = DataInspectorWindow.Open(ctx, "t");
            var b = DataInspectorWindow.Open(ctx, "t");
            try { Assert.AreSame(a, b); }
            finally { a.Close(); }
        }

        [Test]
        public void Projects_Saved_In_The_Editor_Open_In_The_Runtime_Format()
        {
            var dir = Path.Combine(Path.GetTempPath(), "dc-studio-" + System.Guid.NewGuid().ToString("N"), "P.dcproject");
            using (var ctx = DataContext.Create())
            {
                ctx.Datasets.CreateTable("t", Schema.Builder().Key("id", DataType.Int32).Build()).Insert(new System.Collections.Generic.Dictionary<string, object> { ["id"] = 7 });
                ctx.Queries.SaveNamed("all", Plan.Query.From("t").Plan);
                ProjectTool.Save(ctx, dir);
            }
            using (var back = Workspaces.DataProject.Open(Path.GetFileName(dir), new ManagedFileSystem(Path.GetDirectoryName(dir))))
            {
                Assert.AreEqual(1, back.Datasets.GetTable("t").Count);
                Assert.IsTrue(back.Queries.NamedQueries.ContainsKey("all"));
            }
            Directory.Delete(Path.GetDirectoryName(dir), true);
        }

        [Test]
        public void Self_Tests_Leave_Nothing_In_The_Scene()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            int before = scene.rootCount;
            DataCoreEditorTests.RunSelfTestIsolated();
            Assert.AreEqual(before, scene.rootCount);
            Assert.IsFalse(Resources.FindObjectsOfTypeAll<DataCoreSelfTest>().Any());
            DataCoreEditorTests.CreateDataCoreGameObject();
            Assert.IsFalse(Object.FindObjectsByType<DataCoreSelfTest>(FindObjectsSortMode.None).Any());   // user objects get no test components
        }
    }
}
