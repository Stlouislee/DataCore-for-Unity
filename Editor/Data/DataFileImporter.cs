using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.UnityIntegration;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>The importer's "Ship as" setting (DX K6, D1). Auto embeds files up to <see cref="DataAsset.EmbedLimitBytes"/>, and places larger ones in StreamingAssets.</summary>
    public enum DataShipSetting { Auto, Embedded, StreamingAssets, None }

    /// <summary>A field whose type the importer sets instead of inferring it.</summary>
    [Serializable]
    public sealed class DataTypeOverride
    {
        public string field;

        /// <summary>A type name <see cref="DataType.Parse"/> reads: <c>int32</c>, <c>float64</c>, <c>string</c>, <c>timestamp</c> …</summary>
        public string type;
    }

    /// <summary>
    /// Imports data files as <see cref="DataAsset"/>s (DX K6, D3). It is the importer for <c>.parquet</c>, <c>.arrow</c>,
    /// <c>.feather</c>, <c>.jsonl</c>, <c>.geojson</c> and <c>.graphml</c>, which Unity does not import otherwise. For
    /// <c>.csv</c>, <c>.tsv</c>, <c>.json</c> and <c>.xlsx</c> Unity's own importer stays the default; turn this one on per
    /// file or folder with <see cref="DataFileImport.UseFor"/> (or the Assets menu). The settings are kept in the
    /// file's <c>.meta</c>; the file itself is never changed by importing.
    /// </summary>
    [ScriptedImporter(1, new[] { "parquet", "parq", "arrow", "arrows", "feather", "jsonl", "ndjson", "geojson", "graphml" },
        new[] { "csv", "tsv", "json", "xlsx" })]
    public sealed class DataFileImporter : ScriptedImporter
    {
        /// <summary>Format name; empty chooses by extension.</summary>
        public string format = "";
        public string encoding = "utf-8";

        /// <summary>Field delimiter of delimited text; empty uses the format's (<c>,</c> for CSV, tab for TSV). <c>\t</c> means tab.</summary>
        public string delimiter = "";
        public bool hasHeader = true;

        /// <summary>Excel: the sheet to read; empty for the first.</summary>
        public string sheet = "";

        /// <summary>Fields that identify a row (the primary key of a loaded table).</summary>
        public string[] key = Array.Empty<string>();
        public List<DataTypeOverride> typeOverrides = new List<DataTypeOverride>();
        public DataShipSetting shipAs = DataShipSetting.Auto;

        /// <summary>Path under the shipped content root; empty uses the asset path without <c>Assets/</c>.</summary>
        public string shippedPath = "";

        /// <summary>Rows kept in the asset's preview.</summary>
        public const int PreviewRows = 50;

        public override void OnImportAsset(AssetImportContext ctx)
        {
            var asset = ScriptableObject.CreateInstance<DataAsset>();
            asset.name = Path.GetFileNameWithoutExtension(ctx.assetPath);
            DataAsset.Imported imported;
            try { imported = Import(ctx.assetPath); }
            catch (Exception ex)
            {
                // Importing never fails for what is in the file: the asset exists, with the reason as its issue.
                imported = new DataAsset.Imported { FileName = Path.GetFileName(ctx.assetPath), SourcePath = ctx.assetPath.Replace('\\', '/'), Ship = ShipMode.None, Issues = new[] { $"Not imported: {ex.Message}" } };
            }
            asset.Set(imported);
            if (imported.Format == null || imported.Schema == null || imported.FailedValues > 0)
                foreach (var issue in imported.Issues) ctx.LogImportWarning($"{ctx.assetPath}: {issue}", asset);
            ctx.AddObjectToAsset("data", asset);
            ctx.SetMainObject(asset);
        }

        /// <summary>The format options these settings describe (without a schema).</summary>
        public FormatOptions FormatOptions() => new FormatOptions
        {
            Encoding = string.IsNullOrEmpty(encoding) ? "utf-8" : encoding,
            Delimiter = DataAsset.DelimiterChar(delimiter),
            HasHeader = hasHeader,
            Sheet = string.IsNullOrEmpty(sheet) ? null : sheet
        };

        /// <summary>The formats the importer reads: the built-ins and Arrow.</summary>
        public static FormatRegistry Formats()
        {
            var formats = new FormatRegistry();
            formats.Register(new ArrowIpcFormat());
            return formats;
        }

        /// <summary>Files larger than this are imported without being read (no schema or preview; an issue says so). Default 1 GiB.</summary>
        public static long MaxProbeBytes { get; set; } = 1L << 30;

        internal DataAsset.Imported Import(string assetPath)
        {
            var formats = Formats();
            var fileName = Path.GetFileName(assetPath);
            var full = Path.GetFullPath(assetPath);
            long size = new FileInfo(full).Length;
            var options = FormatOptions();
            var formatName = string.IsNullOrEmpty(format) ? null : format;
            var keyList = (key ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).ToList();
            var issues = new List<string>();

            // Type overrides go into the one probe: values are typed from the file's own text.
            var types = new Dictionary<string, DataType>(StringComparer.Ordinal);
            foreach (var o in (typeOverrides ?? new List<DataTypeOverride>()).Where(o => !string.IsNullOrWhiteSpace(o?.field) && !string.IsNullOrWhiteSpace(o.type)))
            {
                try { types[o.field.Trim()] = DataType.Parse(o.type.Trim()); }
                catch (FormatException) { issues.Add($"Type override for '{o.field}': '{o.type}' is not a type."); }
            }

            ProbeResult probe;
            if (size > MaxProbeBytes)
            {
                probe = null;
                issues.Add($"The file is {size / (1024 * 1024)} MB, more than the importer reads ({MaxProbeBytes / (1024 * 1024)} MB): no schema or preview. It still ships and loads at runtime.");
            }
            else
                using (var s = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
                    probe = DataFileProbe.Probe(s, fileName, options, formats, PreviewRows, keyList.Count > 0 ? keyList : null, formatName, types);
            if (probe != null) issues.InsertRange(0, probe.Issues);

            bool automatic = shipAs == DataShipSetting.Auto;
            var ship = automatic ? (size <= DataAsset.EmbedLimitBytes ? ShipMode.Embedded : ShipMode.StreamingAssets)
                : shipAs == DataShipSetting.Embedded ? ShipMode.Embedded : shipAs == DataShipSetting.StreamingAssets ? ShipMode.StreamingAssets : ShipMode.None;
            if (ship == ShipMode.Embedded && size > int.MaxValue) { issues.Add("The file is too large to embed in the asset; it ships to StreamingAssets."); ship = ShipMode.StreamingAssets; }
            string shipped = null;
            if (ship == ShipMode.StreamingAssets)
            {
                shipped = ValidShippedPath(assetPath, shippedPath, out var problem);
                if (problem != null) issues.Add(problem);
            }
            return new DataAsset.Imported
            {
                Format = probe?.Format ?? (formatName ?? formats.TryForPath(fileName)?.Name), FileName = fileName, SourcePath = assetPath.Replace('\\', '/'), Sha256 = Sha256File(full),
                Encoding = options.Encoding, Delimiter = delimiter, HasHeader = hasHeader, Sheet = sheet,
                Schema = probe?.Schema, EdgeSchema = probe?.EdgeSchema, Key = keyList, Issues = issues,
                Ship = ship, ShipAutomatic = automatic, ShippedPath = shipped, Bytes = ship == ShipMode.Embedded ? File.ReadAllBytes(full) : null,
                Rows = probe?.Rows ?? -1, Edges = probe?.Edges ?? -1, FileBytes = size, Sample = probe?.Sample,
                FailedValues = probe?.FailedValues.Values.Sum() ?? 0
            };
        }

        /// <summary>
        /// The path under the shipped root: the setting, or the asset path without <c>Assets/</c>. A setting that is not a
        /// plain relative file path (<c>../x</c>, <c>C:/x</c>, <c>.</c>, <c>a/..</c>) is a problem, and the result is empty.
        /// </summary>
        internal static string ValidShippedPath(string assetPath, string setting, out string problem)
        {
            problem = null;
            bool custom = !string.IsNullOrWhiteSpace(setting);
            var p = (custom ? setting.Trim() : assetPath).Replace('\\', '/');
            if (!custom && p.StartsWith("Assets/", StringComparison.Ordinal)) p = p.Substring("Assets/".Length);
            string normalized;
            try { normalized = p.StartsWith("/", StringComparison.Ordinal) || p.Contains(":") ? null : Platform.DataLocation.NormalizeRelative(p); }
            catch (Exception ex) when (ex is ArgumentException || ex is Security.AccessDeniedException || ex is FormatException) { normalized = null; }
            if (string.IsNullOrEmpty(normalized) || normalized == "." || normalized.EndsWith("/", StringComparison.Ordinal))
            {
                problem = $"Shipped path '{p}' is not a relative file path inside the shipped content (no '..', drive or leading '/'); the file is not shipped until it is fixed.";
                return "";
            }
            return normalized;
        }

        internal static string Sha256File(string path)
        {
            using (var sha = SHA256.Create())
            using (var s = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }

        internal static string Sha256(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
    }

    /// <summary>
    /// Turns the DataCore importer on or off for files Unity imports itself (<c>.csv</c>, <c>.tsv</c>, <c>.json</c>,
    /// <c>.xlsx</c>; D3), through <see cref="AssetDatabase.SetImporterOverride{T}"/>. Other files keep Unity's importer.
    /// </summary>
    public static class DataFileImport
    {
        /// <summary>Extensions that need the override (Unity's importer is their default).</summary>
        public static readonly IReadOnlyList<string> OverrideExtensions = new[] { ".csv", ".tsv", ".json", ".xlsx" };

        /// <summary>Extensions the DataCore importer imports without an override.</summary>
        public static readonly IReadOnlyList<string> PrimaryExtensions = new[] { ".parquet", ".parq", ".arrow", ".arrows", ".feather", ".jsonl", ".ndjson", ".geojson", ".graphml" };

        /// <summary>
        /// Uses the DataCore importer for a file (or, for a folder, every <c>.csv</c>/<c>.tsv</c>/<c>.json</c>/<c>.xlsx</c> in it
        /// and its subfolders now; files added later keep Unity's importer until turned on). Returns the files changed.
        /// </summary>
        public static IReadOnlyList<string> UseFor(string assetPath, bool enable)
        {
            if (string.IsNullOrEmpty(assetPath)) throw new ArgumentException("An asset path is needed.", nameof(assetPath));
            var files = AssetDatabase.IsValidFolder(assetPath)
                ? AssetDatabase.FindAssets("", new[] { assetPath }).Select(AssetDatabase.GUIDToAssetPath).Where(CanOverride).Distinct().ToList()
                : new List<string> { assetPath };
            var changed = new List<string>();
            foreach (var f in files)
            {
                if (!CanOverride(f)) throw new ArgumentException($"'{f}' is not a .csv, .tsv, .json or .xlsx file; the DataCore importer imports {string.Join(", ", PrimaryExtensions)} files already.", nameof(assetPath));
                if (IsUsedFor(f) == enable) continue;
                if (enable) AssetDatabase.SetImporterOverride<DataFileImporter>(f);
                else AssetDatabase.ClearImporterOverride(f);
                changed.Add(f);
            }
            return changed;
        }

        /// <summary>True when the file is imported by the DataCore importer (an override, or a primary extension).</summary>
        public static bool IsUsedFor(string assetPath) => AssetImporter.GetAtPath(assetPath) is DataFileImporter;

        public static bool CanOverride(string assetPath) => OverrideExtensions.Contains(Path.GetExtension(assetPath ?? "").ToLowerInvariant());

        [MenuItem("Assets/DataCore/Import as Data File", false, 2000)]
        private static void Enable() { foreach (var p in Selected()) UseFor(p, true); }

        [MenuItem("Assets/DataCore/Import as Data File", true)]
        private static bool CanEnable() => Selected().Any(p => AssetDatabase.IsValidFolder(p) || (CanOverride(p) && !IsUsedFor(p)));

        [MenuItem("Assets/DataCore/Use Unity's Importer", false, 2001)]
        private static void Disable() { foreach (var p in Selected()) UseFor(p, false); }

        [MenuItem("Assets/DataCore/Use Unity's Importer", true)]
        private static bool CanDisable() => Selected().Any(p => AssetDatabase.IsValidFolder(p) || (CanOverride(p) && IsUsedFor(p)));

        private static IEnumerable<string> Selected() => Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath).Where(p => !string.IsNullOrEmpty(p));
    }
}
