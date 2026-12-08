using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;

namespace AroAro.DataCore.Tests
{
    /// <summary>
    /// CHECKLIST 10A-08: the package adds nothing of its own data to a build — the California housing CSV left the
    /// package's Resources for <c>Samples~</c>. Builds a Standalone player of an empty scene (takes a minute or two;
    /// not in the default <c>unity-test.sh</c> filter — run it with filter <c>AroAro.DataCore.Tests.PackageBuildTests</c>).
    /// </summary>
    public sealed class PackageBuildTests
    {
        [Test]
        public void The_Package_Has_No_Resources_Folder()
        {
            var root = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UnityIntegration.UnityHostBootstrap).Assembly).resolvedPath;
            var resources = Directory.GetDirectories(root, "Resources", SearchOption.AllDirectories)
                .Where(d => !d.Replace('\\', '/').Contains("~/")).ToList();   // Samples~, Documentation~ … are not imported
            CollectionAssert.IsEmpty(resources);
        }

        [Test]
        public void An_Empty_Standalone_Build_Does_Not_Contain_The_Sample_Csv()
        {
            var dir = Path.GetFullPath(Path.Combine("Temp", "p10a-build"));
            var scenePath = "Assets/P10AEmpty.unity";
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.SaveScene(scene, scenePath);
            try
            {
                var target = EditorUserBuildSettings.activeBuildTarget;
                Assume.That(BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.Standalone, target), "Standalone build support for the active target is not installed");
                var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = new[] { scenePath }, target = target, locationPathName = Path.Combine(dir, "Player" + (target.ToString().StartsWith("StandaloneWindows") ? ".exe" : "")),
                    options = BuildOptions.None
                });
                Assert.AreEqual(BuildResult.Succeeded, report.summary.result, string.Join("\n", report.steps.SelectMany(s => s.messages).Select(m => m.content)));
                var packed = report.packedAssets.SelectMany(p => p.contents).Select(c => c.sourceAssetPath).ToList();
                Assert.IsNotEmpty(packed, "the report lists packed assets");
                CollectionAssert.IsEmpty(packed.Where(p => p.Contains("california_housing")).ToList());
                CollectionAssert.IsEmpty(packed.Where(p => p.StartsWith("Packages/com.aroaro.datacore/") && p.Contains("/Resources/")).ToList());
            }
            finally
            {
                AssetDatabase.DeleteAsset(scenePath);
                try { Directory.Delete(dir, true); } catch (IOException) { }
            }
        }
    }
}
