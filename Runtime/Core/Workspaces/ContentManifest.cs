using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>One file of shipped content: its path (relative to the content root, <c>/</c>-separated), size and SHA-256.</summary>
    public sealed class ContentEntry
    {
        public string Path { get; set; }
        public long Bytes { get; set; }

        /// <summary>Lower-case hex SHA-256 of the file's bytes.</summary>
        public string Sha256 { get; set; }

        /// <summary>The file's format, from its extension (<c>csv</c>, <c>parquet</c>, <c>dcpack</c>, <c>json</c>, …).</summary>
        public string Kind { get; set; }

        /// <summary>Platforms the file is meant for (<c>android</c>, <c>webgl</c>, …); empty means all.</summary>
        public IReadOnlyList<string> Platforms { get; set; } = Array.Empty<string>();

        public override string ToString() => $"{Path} ({Bytes} bytes, sha256 {Sha256})";
    }

    /// <summary>
    /// The list of files that make up shipped content (DX K2): path, size, SHA-256, kind, platforms and a
    /// content version. Where a directory cannot be listed (inside an Android APK, over HTTP in WebGL) the
    /// manifest says what is there; it also detects corruption and tells two content versions apart.
    /// Platform-independent; written next to the content as <see cref="DefaultFileName"/>.
    /// </summary>
    /// <example><code>
    /// var manifest = ContentManifest.Build(new ManagedFileSystem("Assets/StreamingAssets"), "DataCore", "2026.12");
    /// File.WriteAllText("Assets/StreamingAssets/DataCore/manifest.json", manifest.ToJson().ToJson(true));
    /// var problems = manifest.Verify(fs, "DataCore");   // paths that are missing or changed
    /// </code></example>
    public sealed class ContentManifest
    {
        public const int FormatVersion = 1;

        /// <summary>The manifest's file name inside the content root. <see cref="Build"/> never lists it.</summary>
        public const string DefaultFileName = "manifest.json";

        private readonly List<ContentEntry> _files = new List<ContentEntry>();

        public ContentManifest(string contentVersion = null, IEnumerable<ContentEntry> files = null)
        {
            ContentVersion = contentVersion;
            if (files != null) foreach (var f in files) Add(f);
        }

        /// <summary>The app's own label for this content (a date, a build number); compared by updaters and caches.</summary>
        public string ContentVersion { get; set; }

        /// <summary>Entries in path order.</summary>
        public IReadOnlyList<ContentEntry> Files => _files;

        public long TotalBytes => _files.Sum(f => f.Bytes);

        /// <summary>
        /// Adds or replaces the entry for a path; keeps the list in path order. The path must stay inside the
        /// content root (see <see cref="DataLocation.NormalizeRelative"/>: no <c>..</c> escapes, drive letters or
        /// <c>:</c>), and may not differ from another entry's only in case (Android, WebGL and Windows would mix them up).
        /// </summary>
        public void Add(ContentEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            entry.Path = DataLocation.NormalizeRelative(entry.Path ?? throw new ArgumentException("An entry needs a path.", nameof(entry)));
            if (entry.Path.Length == 0) throw new ArgumentException("An entry needs a file path, not the root.", nameof(entry));
            var clash = _files.FirstOrDefault(f => f.Path != entry.Path && string.Equals(f.Path, entry.Path, StringComparison.OrdinalIgnoreCase));
            if (clash != null) throw new ArgumentException($"'{entry.Path}' and '{clash.Path}' differ only in case; shipped content must not rely on case.", nameof(entry));
            _files.RemoveAll(f => f.Path == entry.Path);
            int at = _files.FindIndex(f => string.CompareOrdinal(f.Path, entry.Path) > 0);
            _files.Insert(at < 0 ? _files.Count : at, entry);
        }

        /// <summary>Removes the entry for a path; false when there is none.</summary>
        public bool Remove(string path)
        {
            var e = Find(path);
            return e != null && _files.Remove(e);
        }

        /// <summary>The entry for a path relative to the content root, or <c>null</c>.</summary>
        public ContentEntry Find(string path)
        {
            if (path == null) return null;
            string p;
            try { p = DataLocation.NormalizeRelative(path); } catch (Security.AccessDeniedException) { return null; }
            return _files.FirstOrDefault(f => f.Path == p);
        }

        /// <summary>
        /// A content version derived from the files (paths and hashes): <c>sha256:</c> and 16 hex digits. Used
        /// when no version is given, so every written manifest has one.
        /// </summary>
        public string Fingerprint
        {
            get
            {
                var text = string.Join("\n", _files.Select(f => f.Path + " " + f.Sha256));
                return "sha256:" + Sha256Hex(System.Text.Encoding.UTF8.GetBytes(text)).Substring(0, 16);
            }
        }

        /// <summary>Directory depth <see cref="Build"/> refuses to go beyond (a guard against link cycles).</summary>
        public const int MaxDepth = 64;

        /// <summary>
        /// Lists every file under <paramref name="root"/> on <paramref name="fs"/> (subdirectories too when the
        /// file system implements <see cref="IDirectoryListing"/>), hashing each one. Skips the manifest itself
        /// (any case) and Unity <c>.meta</c> files. Without <paramref name="contentVersion"/> the version is the
        /// <see cref="Fingerprint"/>. Throws when two files differ only in case, or deeper than <see cref="MaxDepth"/>.
        /// </summary>
        /// <param name="root">A directory on <paramref name="fs"/>: a relative path, an absolute one, a location such as <c>shipped:/</c>, or empty for the root.</param>
        /// <param name="platforms">Optional: platforms for a path, or <c>null</c>/empty for all.</param>
        public static ContentManifest Build(IFileSystem fs, string root, string contentVersion, Func<string, IReadOnlyList<string>> platforms = null)
        {
            if (fs == null) throw new ArgumentNullException(nameof(fs));
            var manifest = new ContentManifest(contentVersion);
            void Walk(string dir, string rel, int depth)
            {
                if (depth > MaxDepth) throw new InvalidOperationException($"'{rel}' is more than {MaxDepth} directories deep; is there a link cycle?");
                foreach (var f in fs.List(Dir(dir)))
                {
                    var name = System.IO.Path.GetFileName(f);
                    if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                    if (rel.Length == 0 && string.Equals(name, DefaultFileName, StringComparison.OrdinalIgnoreCase)) continue;
                    var path = rel.Length == 0 ? name : rel + "/" + name;
                    long bytes; string sha;
                    using (var s = fs.OpenRead(Join(dir, name))) (sha, bytes) = Hash(s);
                    manifest.Add(new ContentEntry { Path = path, Bytes = bytes, Sha256 = sha, Kind = KindOf(name), Platforms = platforms?.Invoke(path) ?? Array.Empty<string>() });
                }
                if (fs is IDirectoryListing d)
                    foreach (var sub in d.ListDirectories(Dir(dir)).OrderBy(x => x, StringComparer.Ordinal))
                        Walk(Join(dir, sub), rel.Length == 0 ? sub : rel + "/" + sub, depth + 1);
            }
            Walk(root ?? "", "", 0);
            if (string.IsNullOrEmpty(manifest.ContentVersion)) manifest.ContentVersion = manifest.Fingerprint;
            return manifest;
        }

        /// <summary>
        /// Paths (relative to the root) of entries that are missing on <paramref name="fs"/> or whose size or
        /// SHA-256 differs. Empty when the content matches the manifest.
        /// </summary>
        public IReadOnlyList<string> Verify(IFileSystem fs, string root)
        {
            if (fs == null) throw new ArgumentNullException(nameof(fs));
            var bad = new List<string>();
            foreach (var e in _files)
            {
                var path = Join(root ?? "", e.Path);
                if (!fs.Exists(path)) { bad.Add(e.Path); continue; }
                using (var s = fs.OpenRead(path))
                {
                    var (sha, bytes) = Hash(s);
                    if (bytes != e.Bytes || !string.Equals(sha, e.Sha256, StringComparison.OrdinalIgnoreCase)) bad.Add(e.Path);
                }
            }
            return bad;
        }

        /// <summary>Whether <paramref name="bytes"/> are the content of <paramref name="entry"/> (size and SHA-256).</summary>
        public static bool Matches(ContentEntry entry, byte[] bytes)
            => entry != null && bytes != null && bytes.LongLength == entry.Bytes && string.Equals(Sha256Hex(bytes), entry.Sha256, StringComparison.OrdinalIgnoreCase);

        /// <summary>Lower-case hex SHA-256 of a byte array.</summary>
        public static string Sha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes ?? Array.Empty<byte>()));
        }

        /// <summary>Lower-case hex SHA-256 and length of a stream, read to its end.</summary>
        public static (string Sha256, long Bytes) Hash(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[81920];
                long total = 0;
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) > 0) { sha.TransformBlock(buffer, 0, n, null, 0); total += n; }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return (Hex(sha.Hash), total);
            }
        }

        // ── JSON ───────────────────────────────────────────────────

        public JsonNode ToJson()
        {
            var files = JsonNode.Array();
            foreach (var f in _files)
            {
                var o = JsonNode.Object().Set("path", f.Path).Set("bytes", f.Bytes).Set("sha256", f.Sha256).SetIf("kind", f.Kind);
                if (f.Platforms != null && f.Platforms.Count > 0) o.Set("platforms", JsonNode.Array(f.Platforms.Select(x => JsonNode.From(x))));
                files.Add(o);
            }
            // Always a version (the fingerprint when none was set), so the content updater (K14) reads it too.
            var version = string.IsNullOrEmpty(ContentVersion) ? Fingerprint : ContentVersion;
            return JsonNode.Object().Set("format", FormatVersion).Set("contentVersion", version).Set("files", files);
        }

        /// <summary>
        /// Reads a manifest. Every entry needs a <c>path</c> inside the root, a <c>bytes</c> size and a 64-digit hex
        /// <c>sha256</c>; anything else (an escaping or drive path, a missing hash, paths differing only in case)
        /// is a <see cref="FormatException"/>, so a manifest from a server cannot point outside the content root.
        /// </summary>
        public static ContentManifest FromJson(JsonNode node)
        {
            if (node == null || node.Kind != JsonKind.Object) throw new FormatException("A content manifest is a JSON object.");
            long format = node.GetInt64("format", FormatVersion);
            if (format > FormatVersion) throw new FormatException($"Content manifest format {format} is newer than this DataCore reads ({FormatVersion}).");
            var m = new ContentManifest(node.GetString("contentVersion"));
            var files = node["files"];
            if (files != null && !files.IsNull)
                foreach (var f in files.Items)
                {
                    var path = f.GetString("path") ?? throw new FormatException("A manifest entry has no 'path'.");
                    var sha = f.GetString("sha256");
                    if (sha == null || sha.Length != 64 || !sha.All(Uri.IsHexDigit)) throw new FormatException($"Manifest entry '{path}' has no valid 'sha256'.");
                    if (f["bytes"] == null || f.GetInt64("bytes") < 0) throw new FormatException($"Manifest entry '{path}' has no valid 'bytes'.");
                    try
                    {
                        m.Add(new ContentEntry
                        {
                            Path = path, Bytes = f.GetInt64("bytes"), Sha256 = sha.ToLowerInvariant(), Kind = f.GetString("kind"),
                            Platforms = f["platforms"] is JsonNode p && !p.IsNull ? p.Items.Select(x => x.AsString()).ToList() : (IReadOnlyList<string>)Array.Empty<string>()
                        });
                    }
                    catch (Exception e) when (e is Security.AccessDeniedException || e is ArgumentException)
                    {
                        throw new FormatException($"Manifest entry '{path}' is not allowed: {e.Message}", e);
                    }
                }
            if (string.IsNullOrEmpty(m.ContentVersion)) m.ContentVersion = m.Fingerprint;
            return m;
        }

        /// <summary>Reads a manifest from JSON text.</summary>
        public static ContentManifest Parse(string json) => FromJson(JsonNode.Parse(json));

        /// <summary>The manifest as indented JSON text (stable: entries in path order).</summary>
        public override string ToString() => ToJson().ToJson(indented: true);

        // ── helpers ────────────────────────────────────────────────

        private static string Dir(string dir) => string.IsNullOrEmpty(dir) ? "." : dir;

        private static string Join(string dir, string name)
        {
            if (string.IsNullOrEmpty(dir) || dir == ".") return name;
            return dir.EndsWith(":", StringComparison.Ordinal) ? dir + "/" + name : dir.TrimEnd('/', '\\') + "/" + name;
        }

        private static string KindOf(string name)
        {
            var ext = System.IO.Path.GetExtension(name);
            return string.IsNullOrEmpty(ext) ? null : ext.TrimStart('.').ToLowerInvariant();
        }

        private static string Hex(byte[] hash)
        {
            var c = new char[hash.Length * 2];
            const string digits = "0123456789abcdef";
            for (int i = 0; i < hash.Length; i++) { c[2 * i] = digits[hash[i] >> 4]; c[2 * i + 1] = digits[hash[i] & 15]; }
            return new string(c);
        }
    }
}
