// Scene script of the Android smoke run (Tools~/android-smoke.sh, CHECKLIST 10B-05). Copied into a throwaway
// host project. Reads the shipped content inside the APK (jar:) with ShippedContent, in Memory mode (Auto) and
// in PersistentCache mode (twice: the second launch must copy nothing), and queries it. Output goes to logcat.
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.UnityIntegration;
using UnityEngine;
using Debug = UnityEngine.Debug;

public sealed class AndroidSmoke : MonoBehaviour
{
    private bool _ok = true;

    private static void Log(string line) => Debug.Log("SMOKE " + line);

    private IEnumerator Await(Task task, string what, double seconds = 120)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (sw.Elapsed.TotalSeconds > seconds) { Log($"TIMEOUT {what}"); _ok = false; yield break; }
            yield return null;
        }
    }

    private IEnumerator Start()
    {
        yield return null;
        Log($"START platform={DataPlatform.Current.Capabilities} device={SystemInfo.deviceModel} streamingAssets={Application.streamingAssetsPath}");

        yield return Mount("auto", new ShippedContentOptions());

        var cache = Path.Combine(Application.persistentDataPath, "DataCore", "smoke-cache");
        if (Directory.Exists(cache)) Directory.Delete(cache, true);
        yield return Mount("cache-first", new ShippedContentOptions { Materialize = Materialize.PersistentCache, CachePath = cache });
        yield return Mount("cache-second", new ShippedContentOptions { Materialize = Materialize.PersistentCache, CachePath = cache });
        Log($"DONE ok={_ok}");
    }

    private IEnumerator Mount(string label, ShippedContentOptions options)
    {
        ShippedContent.Unmount();
        var sw = Stopwatch.StartNew();
        var t = ShippedContent.MountAsync(options);
        yield return Await(t, label);
        if (!t.IsCompleted || t.IsFaulted) { _ok = false; Log($"MOUNT {label} error={t.Exception?.GetBaseException()} ok=False"); yield break; }
        var fs = (ShippedFileSystem)t.Result;
        double ms = sw.Elapsed.TotalMilliseconds;
        try
        {
            using (var ctx = DataContext.Create())
            {
                var o = SourceOptions.Import();
                o.Connection["root"] = "shipped:/";
                o.Dataset = "cities.parquet";
                ctx.Sources.Register("cities", new FileConnector(), o);
                var r = ctx.Queries.Execute(AroAro.DataCore.Plan.Query.From("cities").Where("pop", AroAro.DataCore.Plan.CompareOp.Greater, 4_990_000L).OrderBy("id").Plan);
                int rows = ctx.Datasets.GetTable("cities").Count;
                bool expectedMode = label == "auto" ? fs.Mode == Materialize.Memory : fs.Mode == Materialize.PersistentCache;
                bool expectedCopies = label == "cache-first" ? fs.CopiedFiles == fs.Manifest.Files.Count : fs.CopiedFiles == 0;
                bool ok = expectedMode && expectedCopies && rows == 5000 && r.Count == 10 && (string)r[0, "name"] == "city4991" && fs.Source.StartsWith("jar:", StringComparison.Ordinal);
                Log($"MOUNT {label} mode={fs.Mode} platform={fs.Platform} source={fs.Source} copied={fs.CopiedFiles} files={fs.Manifest.Files.Count} bytes={fs.Manifest.TotalBytes} "
                    + $"mount_ms={ms:F0} rows={rows} query_rows={r.Count} first={r[0, "name"]} ok={ok}");
                if (!ok) _ok = false;
            }
        }
        catch (Exception e) { _ok = false; Log($"MOUNT {label} error={e.GetType().Name}: {e.Message} ok=False"); }
    }
}
