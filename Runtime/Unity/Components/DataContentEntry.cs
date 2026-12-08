using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>Where a <see cref="DataContextBehaviour"/> keeps its data (DX K7, B1).</summary>
    public enum DataStorageMode
    {
        /// <summary>
        /// With a storage file: LiteDB under <c>Application.persistentDataPath</c>, or browser storage (IndexedDB) in WebGL,
        /// where LiteDB does not run. Without one: memory (as before this setting existed).
        /// </summary>
        Auto,
        /// <summary>In memory: nothing survives the session.</summary>
        Memory,
        /// <summary>A LiteDB file under <c>Application.persistentDataPath</c> (desktop, mobile). In WebGL browser storage is used instead.</summary>
        LiteDb,
        /// <summary>Browser storage (<see cref="BrowserStorageProvider"/>): IndexedDB in WebGL, files under the persistent data path elsewhere.</summary>
        Browser
    }

    /// <summary>How <see cref="DataContextBehaviour.ReloadContentAsync"/> treats the data the content delivered before.</summary>
    public enum ContentReload
    {
        /// <summary>The default: the plan's own policies; the user's data wins, unchanged content writes nothing.</summary>
        KeepUserData,
        /// <summary>Destructive: the content replaces what it delivered (Replace, forced) and re-creates datasets the user removed.</summary>
        Replace
    }

    /// <summary>Where a <see cref="DataContextBehaviour"/>'s content is (<see cref="DataContextBehaviour.ContentStatus"/>).</summary>
    public enum DataContentStatus
    {
        /// <summary>Not started (edit mode, or the component has not woken up).</summary>
        NotLoaded,
        /// <summary>The content plan is running; components that show data wait for it.</summary>
        Loading,
        /// <summary>Every step of the plan was applied (or there is no content).</summary>
        Ready,
        /// <summary>At least one step failed; the rest were applied. See <see cref="DataContextBehaviour.ContentProblems"/>.</summary>
        Failed
    }

    /// <summary>What a <see cref="DataContentEntry"/> holds (maps to <see cref="ContentKinds"/>).</summary>
    public enum ContentEntryKind
    {
        /// <summary>From the asset or the file: a DataAsset is data, a definitions document is definitions, <c>.dcpack</c> a pack.</summary>
        Auto,
        Definitions,
        Data,
        Pack,
        Project,
        /// <summary>Shipped and checked, not loaded.</summary>
        File
    }

    /// <summary>A <see cref="DataContentEntry"/>'s seed policy.</summary>
    public enum ContentEntryPolicy
    {
        /// <summary>The component's seed policy.</summary>
        Default,
        IfMissing,
        Replace,
        UpgradeMerge
    }

    /// <summary>
    /// One entry of a <see cref="DataContextBehaviour"/>'s Content list: a <see cref="DataAsset"/>, a <see cref="TextAsset"/>
    /// (definitions JSON, <c>.dcpack</c> bytes, a small data file) or a location (<c>shipped:/world.dcpack</c>). The list is a
    /// <see cref="DataContentPlan"/> (<see cref="DataContextBehaviour.Plan"/>): each entry is one <see cref="ContentStep"/>.
    /// Assets the component carries become <c>asset:/name</c> steps, except StreamingAssets data assets, which are read at
    /// their <c>shipped:/</c> location in a player.
    /// </summary>
    [Serializable]
    public sealed class DataContentEntry
    {
        [Tooltip("A DataAsset, or a TextAsset (definitions JSON, .dcpack bytes, a CSV/JSON data file). Empty: use Location.")]
        public UnityEngine.Object asset;

        [Tooltip("When there is no asset: where the content is at run time, e.g. shipped:/world.dcpack or persistent:/import.csv.")]
        public string location;

        [Tooltip("Optional, with a shipped:/ location: the file or folder in the project the build places there (e.g. Assets/Content/world.dcpack).")]
        public string source;

        public ContentEntryKind kind;

        [Tooltip("The dataset a data file fills; empty: the asset or file name.")]
        public string dataset;

        [Tooltip("Key fields of a data file, comma-separated (later seeds match rows by them).")]
        public string key;

        public ContentEntryPolicy policy;

        [Tooltip("Platforms, comma-separated (android, ios, webgl, desktop, mobile); empty: all.")]
        public string platforms;

        [Tooltip("The format of a TextAsset data file (csv, json, jsonl, geojson …); filled in by the editor from the file's extension.")]
        public string format;

        public DataContentEntry() { }

        public DataContentEntry(UnityEngine.Object asset) { this.asset = asset; }

        public DataContentEntry(string location, ContentEntryKind kind = ContentEntryKind.Auto) { this.location = location; this.kind = kind; }

        /// <summary>No asset (or a missing one: deleted, or not saved with the scene) and no location.</summary>
        public bool IsEmpty => !asset && string.IsNullOrWhiteSpace(location);

        internal static IReadOnlyList<string> List(string csv)
            => string.IsNullOrWhiteSpace(csv) ? Array.Empty<string>() : csv.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

        internal static string KindName(ContentEntryKind k)
        {
            switch (k)
            {
                case ContentEntryKind.Definitions: return ContentKinds.Definitions;
                case ContentEntryKind.Data: return ContentKinds.Data;
                case ContentEntryKind.Pack: return ContentKinds.Pack;
                case ContentEntryKind.Project: return ContentKinds.Project;
                case ContentEntryKind.File: return ContentKinds.File;
                default: return null;
            }
        }

        internal static ContentEntryKind KindOf(string name)
        {
            switch (name)
            {
                case ContentKinds.Definitions: return ContentEntryKind.Definitions;
                case ContentKinds.Data: return ContentEntryKind.Data;
                case ContentKinds.Pack: return ContentEntryKind.Pack;
                case ContentKinds.Project: return ContentEntryKind.Project;
                case null: case "": return ContentEntryKind.Auto;
                default: return ContentEntryKind.File;
            }
        }

        /// <summary>This entry as a plan step (<c>null</c> when empty).</summary>
        internal ContentStep ToStep()
        {
            if (IsEmpty) return null;
            var item = new ContentItem { Platforms = List(platforms), Dataset = string.IsNullOrWhiteSpace(dataset) ? null : dataset.Trim() };
            var step = new ContentStep(item) { Key = List(key), Policy = policy == ContentEntryPolicy.Default ? (SeedPolicy?)null : (SeedPolicy)(policy - 1) };
            // A missing reference (deleted asset, object not saved with the scene) is Unity-null but not null: treat it as none.
            switch (asset ? asset : null)
            {
                case DataAsset da:
                    item.Location = da.ShippedLocation ?? AssetLocation(da.name);
                    item.Source = da.Ship == ShipMode.StreamingAssets && da.ShippedLocation != null ? da.SourcePath : null;
                    item.Kind = ContentKinds.Data;
                    item.Format = da.Format;
                    item.Dataset ??= da.name;
                    if (step.Key.Count == 0) step.Key = da.Key;
                    break;
                case TextAsset ta:
                    item.Location = AssetLocation(ta.name);
                    item.Kind = KindName(kind) ?? DetectKind(ta);
                    item.Format = item.Kind == ContentKinds.Data ? (string.IsNullOrWhiteSpace(format) ? SniffFormat(ta) : format.Trim().TrimStart('.').ToLowerInvariant()) : null;
                    if (item.Kind == ContentKinds.Data) item.Dataset ??= ta.name;
                    break;
                case null:
                    if (string.IsNullOrWhiteSpace(location)) return null;
                    item.Location = location.Trim();
                    item.Source = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
                    item.Kind = KindName(kind);
                    item.Format = string.IsNullOrWhiteSpace(format) ? null : format.Trim().TrimStart('.').ToLowerInvariant();
                    break;
                default:
                    item.Location = AssetLocation(asset.name);   // not content the component can read: reported when the plan runs
                    item.Kind = KindName(kind);
                    break;
            }
            return step;
        }

        /// <summary>An entry for a step (assets are matched by name to <paramref name="assets"/>).</summary>
        internal static DataContentEntry FromStep(ContentStep step, IEnumerable<UnityEngine.Object> assets)
        {
            var item = step.Item ?? new ContentItem();
            var e = new DataContentEntry
            {
                kind = KindOf(item.Kind), dataset = item.Dataset, key = string.Join(", ", step.Key ?? Array.Empty<string>()),
                policy = step.Policy.HasValue ? (ContentEntryPolicy)((int)step.Policy.Value + 1) : ContentEntryPolicy.Default,
                platforms = string.Join(", ", item.Platforms ?? Array.Empty<string>()), format = item.Format
            };
            UnityEngine.Object match = null;
            if (DataContentPlan.IsAsset(item.Location))
            {
                var n = SafeParse(item.Location);
                match = assets?.FirstOrDefault(a => a && a.name == n);
            }
            else match = assets?.OfType<DataAsset>().FirstOrDefault(a => a && a.ShippedLocation != null && a.ShippedLocation == item.Location);
            if (match) e.asset = match;
            else { e.location = item.Location; e.source = item.Source; }
            return e;
        }

        private static string SafeParse(string location)
        {
            try { return DataLocation.Parse(location).Path; }
            catch (Security.AccessDeniedException) { return location; }
        }

        /// <summary><c>asset:/name</c> (names that are not a valid path are kept as close as possible).</summary>
        internal static string AssetLocation(string name)
        {
            try { return DataLocation.Format(DataContentPlan.AssetMount, name); }
            catch (Exception ex) when (ex is ArgumentException || ex is Security.AccessDeniedException)
            {
                return DataLocation.Format(DataContentPlan.AssetMount, new string((name ?? "asset").Select(c => c == ':' || c == '\\' || c == '/' ? '_' : c).ToArray()));
            }
        }

        internal static string DetectKind(TextAsset ta)
        {
            var bytes = ta.bytes ?? Array.Empty<byte>();
            if (bytes.Length >= 4 && bytes[0] == (byte)'P' && bytes[1] == (byte)'K' && bytes[2] == 3 && bytes[3] == 4) return ContentKinds.Pack;
            var head = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
            return head.Contains("\"datacore-definitions\"") ? ContentKinds.Definitions : ContentKinds.Data;
        }

        internal static string SniffFormat(TextAsset ta)
        {
            var t = (ta.text ?? "").TrimStart('﻿', ' ', '\t', '\r', '\n');
            if (t.StartsWith("{", StringComparison.Ordinal))
            {
                if (t.Contains("\"FeatureCollection\"")) return "geojson";
                int nl = t.IndexOf('\n');
                return nl > 0 && t.Substring(nl).TrimStart().StartsWith("{", StringComparison.Ordinal) ? "jsonl" : "json";
            }
            if (t.StartsWith("[", StringComparison.Ordinal)) return "json";
            if (t.StartsWith("<", StringComparison.Ordinal)) return "graphml";
            return "csv";
        }
    }
}
