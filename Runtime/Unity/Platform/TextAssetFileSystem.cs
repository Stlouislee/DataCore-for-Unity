using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using UnityEngine;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>
    /// A read-only file system over <see cref="TextAsset"/>s (DX K3, D1: small content, under about 1 MB). The
    /// bytes travel inside the build's assets, so every platform reads them synchronously, WebGL included.
    /// Mount it like any file system:
    /// <code>
    /// var assets = new TextAssetFileSystem(new Dictionary&lt;string, TextAsset&gt; { ["cities.csv"] = citiesAsset });
    /// ((MountedFileSystem)DataPlatform.Current.FileSystem).Mount("assets", assets);   // assets:/cities.csv
    /// </code>
    /// A <c>.bytes</c> asset keeps binary content (Parquet, <c>.dcpack</c>) intact. The bytes are copied when
    /// the file system is created, so reads work from any thread.
    /// </summary>
    public sealed class TextAssetFileSystem : IFileSystem, IDirectoryListing
    {
        private readonly Dictionary<string, byte[]> _files = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        /// <param name="files">Path (relative, <c>/</c>-separated, with its extension) → asset.</param>
        public TextAssetFileSystem(IEnumerable<KeyValuePair<string, TextAsset>> files)
        {
            if (files == null) throw new ArgumentNullException(nameof(files));
            foreach (var f in files) Add(f.Key, f.Value);
        }

        /// <summary>Adds (or replaces) a file. Call from the main thread (it reads the asset).</summary>
        public TextAssetFileSystem Add(string path, TextAsset asset)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset), $"No asset for '{path}'.");
            var key = DataLocation.NormalizeRelative(path);
            if (key.Length == 0) throw new ArgumentException("A file needs a path.", nameof(path));
            lock (_files) _files[key] = asset.bytes;
            return this;
        }

        /// <summary>Paths of the files.</summary>
        public IReadOnlyCollection<string> Files { get { lock (_files) return _files.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(); } }

        public bool Exists(string path) { lock (_files) return _files.ContainsKey(DataLocation.NormalizeRelative(path)); }

        public Stream OpenRead(string path)
        {
            var key = DataLocation.NormalizeRelative(path);
            lock (_files)
                return _files.TryGetValue(key, out var b) ? new MemoryStream(b, writable: false) : throw new FileNotFoundException($"No asset file '{key}'.", path);
        }

        public Stream OpenWrite(string path) => throw new AccessDeniedException($"'{path}' is a TextAsset; assets are read-only at runtime.");
        public bool Delete(string path) => throw new AccessDeniedException($"'{path}' is a TextAsset; assets are read-only at runtime.");
        public string Resolve(string path) => DataLocation.NormalizeRelative(path);

        public IEnumerable<string> List(string directory, string pattern = "*")
        {
            var dir = DataLocation.NormalizeRelative(directory ?? "");
            var re = new Regex("^" + Regex.Escape(pattern ?? "*").Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);
            lock (_files)
                return _files.Keys.Where(k => (k.LastIndexOf('/') < 0 ? "" : k.Substring(0, k.LastIndexOf('/'))) == dir && re.IsMatch(k.Substring(k.LastIndexOf('/') + 1)))
                    .OrderBy(k => k, StringComparer.Ordinal).ToList();
        }

        public IEnumerable<string> ListDirectories(string directory)
        {
            var dir = DataLocation.NormalizeRelative(directory ?? "");
            var prefix = dir.Length == 0 ? "" : dir + "/";
            lock (_files)
                return _files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && k.IndexOf('/', prefix.Length) > 0)
                    .Select(k => k.Substring(prefix.Length, k.IndexOf('/', prefix.Length) - prefix.Length)).Distinct(StringComparer.Ordinal).ToList();
        }
    }
}
