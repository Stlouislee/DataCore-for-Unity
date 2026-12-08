using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.UnityIntegration;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>One <see cref="DataAsset"/> whose file is to be placed under StreamingAssets (<see cref="DataAssets.ShippedToStreamingAssets()"/>).</summary>
    public sealed class DataAssetShipEntry
    {
        public DataAsset Asset { get; internal set; }
        public string Guid { get; internal set; }

        /// <summary>The source file, project-relative (<c>Assets/Data/cities.parquet</c>).</summary>
        public string AssetPath { get; internal set; }

        /// <summary>The source file's absolute path.</summary>
        public string SourceFile { get; internal set; }

        /// <summary>Where the file goes under the shipped content root (StreamingAssets/&lt;root&gt;/), e.g. <c>Data/cities.parquet</c>.</summary>
        public string ShippedPath { get; internal set; }

        /// <summary>The location a player reads: <c>shipped:/Data/cities.parquet</c>.</summary>
        public string Location { get; internal set; }

        public string Format { get; internal set; }
        public long Bytes { get; internal set; }

        /// <summary>SHA-256 of the file when it was last imported (lower-case hex).</summary>
        public string Sha256 { get; internal set; }

        /// <summary>Why it ships: <c>explicit</c> ("Ship as" StreamingAssets) or <c>referenced</c> (Auto, over 1 MB, used by build content).</summary>
        public string Reason { get; internal set; }
    }

    /// <summary>
    /// Finds the project's <see cref="DataAsset"/>s and opens them in the editor (DX K6). The ship list is the contract
    /// with the build step (<c>DataContentBuild.Prepare</c>, K9): it copies each <see cref="ShippedToStreamingAssets()"/>
    /// entry's <see cref="DataAssetShipEntry.SourceFile"/> to <c>StreamingAssets/&lt;root&gt;/&lt;ShippedPath&gt;</c> and lists it in the manifest.
    /// </summary>
    public static class DataAssets
    {
        /// <summary>Dataset metadata that links a dataset loaded with <see cref="OpenInEditor"/> to its asset (GUID).</summary>
        public const string AssetGuidKey = "datacore.asset.guid";

        /// <summary>Dataset metadata: the SHA-256 of the file when it was opened (write-back refuses if the file changed since).</summary>
        public const string AssetHashKey = "datacore.asset.sha256";

        /// <summary>Every DataAsset in the project (Assets and packages).</summary>
        public static IReadOnlyList<DataAsset> FindAll()
            => AssetDatabase.FindAssets("t:" + nameof(DataAsset)).Select(AssetDatabase.GUIDToAssetPath).Distinct()
                .Select(AssetDatabase.LoadAssetAtPath<DataAsset>).Where(a => a != null).ToList();

        /// <summary>What a build includes by default: the enabled scenes of the Build Settings and every asset in a <c>Resources</c> folder.</summary>
        public static IReadOnlyList<string> DefaultBuildRoots()
            => EditorBuildSettings.scenes.Where(s => s.enabled && !string.IsNullOrEmpty(s.path)).Select(s => s.path)
                .Concat(AssetDatabase.GetAllAssetPaths().Where(p => p.IndexOf("/Resources/", StringComparison.Ordinal) >= 0 && !AssetDatabase.IsValidFolder(p)))
                .Distinct().ToList();

        /// <summary>The ship list for the default build roots (<see cref="DefaultBuildRoots"/>).</summary>
        public static IReadOnlyList<DataAssetShipEntry> ShippedToStreamingAssets() => ShippedToStreamingAssets(DefaultBuildRoots());

        /// <summary>
        /// The DataAssets whose files a build places under StreamingAssets, ordered by <see cref="DataAssetShipEntry.ShippedPath"/>:
        /// <list type="bullet">
        /// <item>"Ship as" StreamingAssets (explicit): always, also from packages.</item>
        /// <item>"Ship as" Auto (files over 1 MB): only from <c>Assets/</c>, and only when one of <paramref name="buildRoots"/>
        /// (scenes, Resources assets, anything the build step adds) depends on the asset.</item>
        /// <item>Never an asset whose shipped path is not valid (see its issues).</item>
        /// </list>
        /// Two entries with the same shipped path are refused (<see cref="InvalidOperationException"/>), so a build never
        /// silently places one file over another.
        /// </summary>
        public static IReadOnlyList<DataAssetShipEntry> ShippedToStreamingAssets(IEnumerable<string> buildRoots)
        {
            var roots = (buildRoots ?? Enumerable.Empty<string>()).Where(r => !string.IsNullOrEmpty(r)).Distinct().ToArray();
            HashSet<string> used = null;
            var list = new List<DataAssetShipEntry>();
            foreach (var a in FindAll().Where(a => a.Ship == ShipMode.StreamingAssets && !string.IsNullOrEmpty(a.ShippedPath)))
            {
                var path = AssetDatabase.GetAssetPath(a);
                if (a.ShipIsAutomatic)
                {
                    if (!path.StartsWith("Assets/", StringComparison.Ordinal)) continue;
                    used ??= new HashSet<string>(roots.Length == 0 ? Array.Empty<string>() : AssetDatabase.GetDependencies(roots, true), StringComparer.Ordinal);
                    if (!used.Contains(path)) continue;
                }
                list.Add(new DataAssetShipEntry
                {
                    Asset = a, Guid = AssetDatabase.AssetPathToGUID(path), AssetPath = path, SourceFile = Path.GetFullPath(path),
                    ShippedPath = a.ShippedPath, Location = a.ShippedLocation, Format = a.Format, Bytes = a.FileBytes, Sha256 = a.Sha256,
                    Reason = a.ShipIsAutomatic ? "referenced" : "explicit"
                });
            }
            var clash = list.GroupBy(e => e.ShippedPath, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (clash != null)
                throw new InvalidOperationException($"These data assets ship to the same path '{clash.Key}': {string.Join(", ", clash.Select(e => e.AssetPath))}. Set a different 'Shipped path' in one of them.");
            return list.OrderBy(e => e.ShippedPath, StringComparer.Ordinal).ToList();
        }

        /// <summary>The asset a dataset was loaded from by <see cref="OpenInEditor"/>, or <c>null</c>.</summary>
        public static DataAsset SourceOf(Dataset dataset)
        {
            if (dataset == null || !dataset.Metadata.TryGetValue(AssetGuidKey, out var guid)) return null;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            return string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<DataAsset>(path);
        }

        /// <summary>
        /// Loads the asset into an editor context (default: the persistent scratch context <c>assets</c>, see
        /// <see cref="EditorDataContexts"/>), replacing a dataset of the same name, and links the dataset to the asset (and
        /// the file's hash) so the Data Inspector can write edits back to the file. Load problems are logged.
        /// </summary>
        public static Dataset OpenInEditor(DataAsset asset, DataContext context = null, string dataset = null)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            context ??= EditorDataContexts.OpenScratch("assets");
            if (!context.Formats.All.Any(f => f.Name == "arrow")) context.Formats.Register(new ArrowIpcFormat());
            var name = dataset ?? asset.name;
            var path = AssetDatabase.GetAssetPath(asset);
            var bytes = File.ReadAllBytes(Path.GetFullPath(path));        // the project file itself, hashed as read
            var ds = DataFiles.Load(context, name, new MemoryStream(bytes, false), asset.FileName, out var problems, asset.Options, asset.Key.Count > 0 ? asset.Key : null, ImportConflict.Replace, asset.Format);
            foreach (var p in problems) Debug.LogWarning($"[DataCore] {path}: {p}");
            // Tables only: graphs are not edited in the Data Inspector, so they need no link back to the file.
            if (ds is DataTable t)
                t.Describe(ds.Description, new Dictionary<string, string> { [AssetGuidKey] = AssetDatabase.AssetPathToGUID(path), [AssetHashKey] = DataFileImporter.Sha256(bytes) });
            return ds;
        }

        /// <summary>Loads the asset (<see cref="OpenInEditor"/>) and shows it in the Studio and the Data Inspector.</summary>
        public static Dataset OpenInStudio(DataAsset asset)
        {
            var ds = OpenInEditor(asset);
            var studio = Studio.DataCoreStudio.Open("Explorer");
            studio.Context = ds.Context;
            studio.SelectDataset(ds.Name);
            if (ds is DataTable) Studio.DataInspectorWindow.Open(ds.Context, ds.Name);
            return ds;
        }
    }
}
