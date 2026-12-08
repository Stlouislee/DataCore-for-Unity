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
            var bytes = File.ReadAllBytes(ctx.assetPath);
            var asset = ScriptableObject.CreateInstance<DataAsset>();
            asset.name = Path.GetFileNameWithoutExtension(ctx.assetPath);
            var imported = Import(ctx.assetPath, bytes);
            asset.Set(imported);
            if (imported.Format == null || imported.Schema == null)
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

        internal DataAsset.Imported Import(string assetPath, byte[] bytes)
        {
            var formats = Formats();
            var fileName = Path.GetFileName(assetPath);
            var options = FormatOptions();
            var formatName = string.IsNullOrEmpty(format) ? null : format;
            var keyList = (key ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).ToList();
            var probe = DataFileProbe.Probe(new MemoryStream(bytes, false), fileName, options, formats, PreviewRows, keyList.Count > 0 ? keyList : null, formatName);
            var issues = probe.Issues.ToList();
            var overrides = (typeOverrides ?? new List<DataTypeOverride>()).Where(o => !string.IsNullOrWhiteSpace(o?.field) && !string.IsNullOrWhiteSpace(o.type)).ToList();
            if (probe.Readable && !probe.IsGraph && overrides.Count > 0)
            {
                var b = Schema.Builder();
                foreach (var f in probe.Schema.Fields)
                {
                    var o = overrides.FirstOrDefault(x => x.field == f.Name);
                    DataType t = null;
                    if (o != null)
                    {
                        try { t = DataType.Parse(o.type.Trim()); }
                        catch (Exception ex) when (ex is ArgumentException || ex is FormatException || ex is KeyNotFoundException || ex is ResourceNotFoundException) { issues.Add($"Type override for '{f.Name}': '{o.type}' is not a type."); }
                    }
                    b.Add(t == null ? f : f.WithType(t));
                }
                foreach (var o in overrides.Where(o => !probe.Schema.Contains(o.field))) issues.Add($"Type override for '{o.field}': no such field.");
                var typed = DataFileProbe.Probe(new MemoryStream(bytes, false), fileName, WithSchema(options, b.Build()), formats, PreviewRows, keyList.Count > 0 ? keyList : null, formatName);
                issues = typed.Issues.Concat(issues.Where(i => i.StartsWith("Type override", StringComparison.Ordinal))).ToList();
                probe = typed;
            }
            var ship = shipAs == DataShipSetting.Auto ? (bytes.Length <= DataAsset.EmbedLimitBytes ? ShipMode.Embedded : ShipMode.StreamingAssets)
                : shipAs == DataShipSetting.Embedded ? ShipMode.Embedded : shipAs == DataShipSetting.StreamingAssets ? ShipMode.StreamingAssets : ShipMode.None;
            return new DataAsset.Imported
            {
                Format = probe.Format, FileName = fileName, SourcePath = assetPath.Replace('\\', '/'), Sha256 = Sha256(bytes),
                Encoding = options.Encoding, Delimiter = delimiter, HasHeader = hasHeader, Sheet = sheet,
                Schema = probe.Schema, EdgeSchema = probe.EdgeSchema, Key = keyList, Issues = issues,
                Ship = ship, ShippedPath = DefaultShippedPath(assetPath, shippedPath), Bytes = bytes,
                Rows = probe.Rows ?? -1, Edges = probe.Edges ?? -1, FileBytes = bytes.Length, Sample = probe.Sample
            };
        }

        private static FormatOptions WithSchema(FormatOptions o, Schema schema) => new FormatOptions
        {
            Encoding = o.Encoding, Delimiter = o.Delimiter, HasHeader = o.HasHeader, Sheet = o.Sheet, Schema = schema
        };

        /// <summary>The path under the shipped root: the setting, or the asset path without <c>Assets/</c>.</summary>
        internal static string DefaultShippedPath(string assetPath, string setting)
        {
            var p = string.IsNullOrWhiteSpace(setting) ? assetPath.Replace('\\', '/') : setting.Trim().Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(setting) && p.StartsWith("Assets/", StringComparison.Ordinal)) p = p.Substring("Assets/".Length);
            return Platform.DataLocation.NormalizeRelative(p.TrimStart('/'));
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
