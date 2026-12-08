using System.IO;
using System.Linq;
using AroAro.DataCore.Editor;
using AroAro.DataCore.Tooling;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace AroAro.DataCore.Tests
{
    /// <summary>
    /// The placement record (<see cref="DataContentBuild.MarkerPath"/>) is neither imported nor shipped, while the placed content is:
    /// a real Standalone build in this project, so it is explicit (run with -testFilter AroAro.DataCore.Tests.ContentMarkerBuildProbe).
    /// </summary>
    [Explicit("builds a Windows player")]
    public sealed class ContentMarkerBuildProbe
    {
        private const string ScenePath = "Assets/DataCoreMarkerProbe.unity";
        private const string Root = "DataCoreMarkerProbe";

        [Test]
        public void The_Placement_Record_Is_Neither_Imported_Nor_Shipped()
        {
            var project = Path.GetDirectoryName(Application.dataPath);
            var source = Path.Combine(Application.dataPath, "DataCoreMarkerProbeSource");
            var output = Path.Combine(Path.GetTempPath(), "dc-marker-probe-" + System.Guid.NewGuid().ToString("N"));
            var marker = DataContentBuild.MarkerPath(Application.streamingAssetsPath, Root);
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "data.csv"), "id\n1\n");
            DataContentBuildReport prepared = null;
            try
            {
                prepared = DataContentBuild.Prepare(BuildTarget.StandaloneWindows64, new DataContentBuildOptions
                {
                    Content = new[] { new ContentSet().Add("shipped:/probe/data.csv", "Assets/DataCoreMarkerProbeSource/data.csv") }, Root = Root,
                    ProjectPath = project, ReportPath = Path.Combine(output + "-report", "LastBuild.json")
                });
                Assert.IsTrue(File.Exists(marker), "the record exists while the content is placed");
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                Assert.IsTrue(File.Exists(Path.Combine(Application.streamingAssetsPath, Root, "probe", "data.csv.meta")), "placed content is imported");
                Assert.IsFalse(File.Exists(marker + ".meta"), "the record is not imported");

                var scene = UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Single);
                UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene, ScenePath);
                var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = new[] { ScenePath }, target = BuildTarget.StandaloneWindows64, locationPathName = Path.Combine(output, "Probe.exe"), options = BuildOptions.None
                });
                Assert.AreEqual(BuildResult.Succeeded, report.summary.result, "the probe build");
                Assert.IsTrue(File.Exists(Path.Combine(output, "Probe_Data", "StreamingAssets", Root, "probe", "data.csv")), "the content is shipped");
                Assert.IsTrue(File.Exists(Path.Combine(output, "Probe_Data", "StreamingAssets", Root, "manifest.json")), "the manifest is shipped");
                var leaked = Directory.GetFiles(output, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f).Contains("datacore-placed")).ToList();
                CollectionAssert.IsEmpty(leaked, "the record is not shipped");
            }
            finally
            {
                if (prepared != null) DataContentBuild.Cleanup(prepared);
                Directory.Delete(source, true);
                if (File.Exists(source + ".meta")) File.Delete(source + ".meta");
                if (Directory.Exists(output)) Directory.Delete(output, true);
                if (Directory.Exists(output + "-report")) Directory.Delete(output + "-report", true);
                AssetDatabase.DeleteAsset(ScenePath);
                AssetDatabase.Refresh();
            }
            Assert.IsFalse(File.Exists(marker), "the record is removed by cleanup");
        }
    }
}
