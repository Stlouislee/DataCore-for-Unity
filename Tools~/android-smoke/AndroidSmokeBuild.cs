// Editor side of the Android smoke run (Tools~/android-smoke.sh): a one-object scene, the same shipped content
// as the WebGL smoke run (ShippedSmokeContent) and an APK (IL2CPP, ARM64).
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class AndroidSmokeBuild
{
    public static void Build()
    {
        ShippedSmokeContent.Write();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        new GameObject("Smoke").AddComponent<AndroidSmoke>();
        EditorSceneManager.SaveScene(scene, "Assets/Smoke/AndroidSmoke.unity");

        PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android, "com.aroaro.datacore.smoke");
        PlayerSettings.productName = "DataCore Smoke";
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        PlayerSettings.SetManagedStrippingLevel(NamedBuildTarget.Android, ManagedStrippingLevel.Minimal);
        PlayerSettings.runInBackground = true;
        EditorUserBuildSettings.buildAppBundle = false;

        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { "Assets/Smoke/AndroidSmoke.unity" },
            locationPathName = "Build/datacore-smoke.apk",
            target = BuildTarget.Android,
            options = BuildOptions.None
        });
        Debug.Log($"SMOKE-BUILD result={report.summary.result} size={report.summary.totalSize} time={report.summary.totalTime}");
        EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
    }
}
