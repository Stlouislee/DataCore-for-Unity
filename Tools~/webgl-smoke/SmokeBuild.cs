// Editor side of the WebGL smoke run (Tools~/webgl-smoke.sh): a one-object scene, shipped content in
// StreamingAssets (10B-05, ShippedSmokeContent) and a WebGL build.
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class SmokeBuild
{
    public static void Build()
    {
        ShippedSmokeContent.Write();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        new GameObject("Smoke").AddComponent<WebGLSmoke>();
        EditorSceneManager.SaveScene(scene, "Assets/Smoke/Smoke.unity");

        PlayerSettings.WebGL.compressionFormat = WebGLCompressionFormat.Disabled;   // served as plain files
        PlayerSettings.WebGL.decompressionFallback = false;
        PlayerSettings.WebGL.dataCaching = false;
        PlayerSettings.runInBackground = true;
        PlayerSettings.SetManagedStrippingLevel(NamedBuildTarget.WebGL, ManagedStrippingLevel.Minimal);

        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { "Assets/Smoke/Smoke.unity" },
            locationPathName = "Build",
            target = BuildTarget.WebGL,
            options = BuildOptions.None
        });
        Debug.Log($"SMOKE-BUILD result={report.summary.result} size={report.summary.totalSize} time={report.summary.totalTime}");
        EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
    }
}
