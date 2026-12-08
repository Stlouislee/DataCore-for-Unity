// Editor side of the smoke runs (Tools~/webgl-smoke.sh, Tools~/android-smoke.sh; CHECKLIST 10B-05): shipped
// content in StreamingAssets/DataCore — a 5000-row Parquet file and a CSV in a subdirectory — and its manifest.
// The scenes mount it with ShippedContent.MountAsync and query it through the file connector (root shipped:/).
using System.IO;
using System.Linq;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Workspaces;
using UnityEditor;
using UnityEngine;

public static class ShippedSmokeContent
{
    public static void Write(string dir = "Assets/StreamingAssets/DataCore")
    {
        Directory.CreateDirectory(Path.Combine(dir, "tables"));
        var schema = Schema.Builder().Add("id", DataType.Int32).Add("name", DataType.String).Add("pop", DataType.Int64).Build();
        var rows = Enumerable.Range(1, 5000).Select(i => new object[] { i, "city" + i, (long)i * 1000 }).ToList();
        using (var f = File.Create(Path.Combine(dir, "cities.parquet"))) new ParquetFormat().Write(f, schema, rows, new FormatOptions());
        File.WriteAllText(Path.Combine(dir, "tables", "notes.csv"), "id,note\n1,first\n2,second\n");
        var manifest = ContentManifest.Build(new ManagedFileSystem(dir), "", "smoke-1");
        File.WriteAllText(Path.Combine(dir, ContentManifest.DefaultFileName), manifest.ToJson().ToJson(true));
        AssetDatabase.Refresh();
        Debug.Log($"SMOKE-BUILD shipped content in {dir}: {manifest.Files.Count} files, {manifest.TotalBytes} bytes");
    }
}
