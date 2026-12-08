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
    /// <summary>One <see cref="DataAsset"/> whose file is to be placed under StreamingAssets (<see cref="DataAssets.ShippedToStreamingAssets"/>).</summary>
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
    }

    /// <summary>
    /// Finds the project's <see cref="DataAsset"/>s and opens them in the editor (DX K6). The ship list is the contract
    /// with the build step (<c>DataContentBuild.Prepare</c>, K9): it copies each <see cref="ShippedToStreamingAssets"/>
    /// entry's <see cref="DataAssetShipEntry.SourceFile"/> to <c>StreamingAssets/&lt;root&gt;/&lt;ShippedPath&gt;</c> and lists it in the manifest.
    /// </summary>
    public static class DataAssets
    {
        /// <summary>Dataset metadata that links a dataset loaded with <see cref="OpenInEditor"/> to its asset (GUID).</summary>
        public const string AssetGuidKey = "datacore.asset.guid";

        /// <summary>Every DataAsset in the project (Assets and packages).</summary>
        public static IReadOnlyList<DataAsset> FindAll()
            => AssetDatabase.FindAssets("t:" + nameof(DataAsset)).Select(AssetDatabase.GUIDToAssetPath).Distinct()
                .Select(AssetDatabase.LoadAssetAtPath<DataAsset>).Where(a => a != null).ToList();

        /// <summary>
        /// The DataAssets whose "Ship as" resolves to StreamingAssets, ordered by <see cref="DataAssetShipEntry.ShippedPath"/>.
        /// Two assets with the same shipped path are refused (<see cref="InvalidOperationException"/>), so a build never
        /// silently places one file over another.
        /// </summary>
        public static IReadOnlyList<DataAssetShipEntry> ShippedToStreamingAssets()
        {
            var list = new List<DataAssetShipEntry>();
            foreach (var a in FindAll().Where(a => a.Ship == ShipMode.StreamingAssets))
            {
                var path = AssetDatabase.GetAssetPath(a);
                list.Add(new DataAssetShipEntry
                {
                    Asset = a, Guid = AssetDatabase.AssetPathToGUID(path), AssetPath = path, SourceFile = Path.GetFullPath(path),
                    ShippedPath = a.ShippedPath, Location = a.ShippedLocation, Format = a.Format, Bytes = a.FileBytes, Sha256 = a.Sha256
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
        /// <see cref="EditorDataContexts"/>), replacing a dataset of the same name, and links the dataset to the asset so the
        /// Data Inspector can write edits back to the file.
        /// </summary>
        public static Dataset OpenInEditor(DataAsset asset, DataContext context = null, string dataset = null)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            context ??= EditorDataContexts.OpenScratch("assets");
            if (!context.Formats.All.Any(f => f.Name == "arrow")) context.Formats.Register(new ArrowIpcFormat());
            var name = dataset ?? asset.name;
            var path = AssetDatabase.GetAssetPath(asset);
            Dataset ds;
            // Read the project file itself: the asset's embedded copy may be older than an unsaved reimport.
            using (var s = File.OpenRead(Path.GetFullPath(path)))
                ds = DataFiles.Load(context, name, s, asset.FileName, asset.Options, asset.Key.Count > 0 ? asset.Key : null, ImportConflict.Replace, asset.Format);
            // Tables only: graphs are not edited in the Data Inspector, so they need no link back to the file.
            if (ds is DataTable t) t.Describe(ds.Description, new Dictionary<string, string> { [AssetGuidKey] = AssetDatabase.AssetPathToGUID(path) });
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
