using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>One file a content manifest lists.</summary>
    public sealed class ContentUpdateFile
    {
        /// <summary>Relative path, <c>/</c>-separated (no <c>..</c>, no absolute paths).</summary>
        public string Path { get; set; }

        /// <summary>Lower-case hex SHA-256 of the file.</summary>
        public string Sha256 { get; set; }

        public long Bytes { get; set; }

        /// <summary>Where to download it; default: <see cref="Path"/> relative to the manifest's URL.</summary>
        public string Url { get; set; }
    }

    /// <summary>What <see cref="ContentUpdater"/> needs from a content manifest: its version and files.</summary>
    public sealed class ContentUpdateManifest
    {
        public ContentUpdateManifest(string contentVersion, IReadOnlyList<ContentUpdateFile> files)
        {
            ContentVersion = contentVersion; Files = files ?? Array.Empty<ContentUpdateFile>();
        }

        public string ContentVersion { get; }
        public IReadOnlyList<ContentUpdateFile> Files { get; }
    }

    /// <summary>
    /// Reads the (already verified) manifest payload. The default, <see cref="ContentManifestJson"/>, reads the
    /// content manifest JSON (DX K2); another manifest format plugs in here.
    /// </summary>
    public interface IContentManifestReader
    {
        ContentUpdateManifest Read(byte[] payload);
    }

    /// <summary>
    /// Reads manifest JSON: <c>{"content_version": "...", "files": [{"path", "sha256", "bytes", "url"?}, …]}</c>
    /// (camelCase names are read too). Other members (kind, platforms …) are ignored.
    /// </summary>
    public sealed class ContentManifestJson : IContentManifestReader
    {
        public static readonly ContentManifestJson Instance = new ContentManifestJson();

        public ContentUpdateManifest Read(byte[] payload)
        {
            var n = JsonNode.Parse(Encoding.UTF8.GetString(payload));
            string S(JsonNode o, string snake, string camel) => o.GetString(snake) ?? o.GetString(camel);
            var version = S(n, "content_version", "contentVersion") ?? throw new FormatException("The manifest has no content_version.");
            var files = (n["files"]?.Items ?? Array.Empty<JsonNode>()).Select(f => new ContentUpdateFile
            {
                Path = f.Required("path").AsString(),
                Sha256 = f.Required("sha256").AsString().ToLowerInvariant(),
                Bytes = f["bytes"] != null ? f.GetInt64("bytes") : -1,
                Url = f.GetString("url")
            }).ToList();
            return new ContentUpdateManifest(version, files);
        }
    }

    /// <summary>Settings of <see cref="ContentUpdater"/>. Keys are public keys; secrets never go here or in files.</summary>
    public sealed class ContentUpdateOptions
    {
        /// <summary>
        /// Ed25519 public keys (32 bytes) built into the app. A manifest must be signed by one of them (DX D7).
        /// Weak keys (the identity and other small-order points, e.g. an all-zero placeholder) are refused with
        /// <see cref="ContentUpdateException"/> reason <c>bad_key</c>: anyone could sign for them.
        /// </summary>
        public IReadOnlyList<byte[]> TrustedKeys { get; set; } = Array.Empty<byte[]>();

        /// <summary>
        /// Accept manifests without a signature. Off by default. With it on there is NO protection against
        /// tampering: whoever can change the response can simply serve an unsigned manifest (hashes then only
        /// guard against corruption). Use it only for trusted transports during development.
        /// </summary>
        public bool AllowUnsigned { get; set; }

        /// <summary>Accept an older content version than the installed one (rollback). Off by default.</summary>
        public bool AllowDowngrade { get; set; }

        /// <summary>Directory (platform file system, usually persistent) where versions are staged and the installed version is recorded.</summary>
        public string Root { get; set; } = "datacore/content";

        /// <summary>File system for <see cref="Root"/> (default: the context's platform file system).</summary>
        public IFileSystem FileSystem { get; set; }

        public IContentManifestReader Reader { get; set; } = ContentManifestJson.Instance;

        /// <summary>A credential-store key whose secret is sent as <c>Authorization: Bearer …</c> (optional).</summary>
        public string CredentialKey { get; set; }

        public TimeSpan? Timeout { get; set; }

        /// <summary>
        /// Runs after every file is downloaded and verified, before the version is recorded (e.g. seeding a
        /// context from the staged files). If it throws, the version is not recorded.
        /// </summary>
        public Func<InstalledContent, CancellationToken, Task> Install { get; set; }

        /// <summary>Keep the previous version's files after applying (default: they are deleted).</summary>
        public bool KeepPrevious { get; set; }
    }

    /// <summary>The result of <see cref="ContentUpdater.CheckAsync"/>: a verified remote manifest compared with what is installed.</summary>
    public sealed class ContentUpdate
    {
        internal ContentUpdate() { }

        public string ManifestUrl { get; internal set; }
        public string ContentVersion => Manifest.ContentVersion;
        public string InstalledVersion { get; internal set; }

        /// <summary>The remote version differs from the installed one and is not a refused downgrade.</summary>
        public bool IsAvailable { get; internal set; }

        /// <summary>The remote version is older than the installed one (dotted numeric versions only).</summary>
        public bool IsDowngrade { get; internal set; }

        /// <summary>Signed by a trusted key (false only with <see cref="ContentUpdateOptions.AllowUnsigned"/>).</summary>
        public bool IsSigned { get; internal set; }

        /// <summary>Index into <see cref="ContentUpdateOptions.TrustedKeys"/> of the key that signed it, or -1.</summary>
        public int SignedBy { get; internal set; } = -1;

        public ContentUpdateManifest Manifest { get; internal set; }
        public long TotalBytes => Manifest.Files.Sum(f => Math.Max(0, f.Bytes));

        internal byte[] Payload;
        internal byte[] Document;
    }

    /// <summary>Content installed by <see cref="ContentUpdater.ApplyAsync"/>.</summary>
    public sealed class InstalledContent
    {
        public string Version { get; set; }

        /// <summary>Directory of the files, in <see cref="FileSystem"/>.</summary>
        public string Directory { get; set; }

        public IFileSystem FileSystem { get; set; }
        public DateTimeOffset AppliedAt { get; set; }
        public string ManifestSha256 { get; set; }
        public IReadOnlyList<string> Files { get; set; } = Array.Empty<string>();
    }

    public sealed class ContentApplyResult
    {
        public string Version { get; set; }
        public int Downloaded { get; set; }

        /// <summary>Files already staged and verified (an interrupted apply resumed), not downloaded again.</summary>
        public int Reused { get; set; }

        public long BytesDownloaded { get; set; }

        /// <summary>False when this version was already installed (nothing done).</summary>
        public bool Changed { get; set; }

        public InstalledContent Installed { get; set; }
    }

    /// <summary>An update refused: bad signature, unsigned, hash or size mismatch, unsafe path, downgrade.</summary>
    public sealed class ContentUpdateException : DataCoreException
    {
        public ContentUpdateException(string reason, string message, Exception inner = null) : base(message, inner) { Reason = reason; }

        /// <summary><c>unsigned</c>, <c>bad_signature</c>, <c>hash_mismatch</c>, <c>size_mismatch</c>, <c>unsafe_path</c>, <c>downgrade</c>, <c>download_failed</c>, <c>bad_manifest</c>.</summary>
        public string Reason { get; }

        public override string Code => "content_update_refused";
    }

    /// <summary>
    /// Updates content from a remote manifest (DX K14), with no cloud service: the app supplies the URL.
    /// <see cref="CheckAsync"/> fetches the manifest and verifies its Ed25519 signature against keys built into
    /// the app (unsigned manifests are refused unless allowed); <see cref="ApplyAsync"/> downloads the listed
    /// files, checks each SHA-256, stages them under <see cref="ContentUpdateOptions.Root"/>, runs the optional
    /// install step and records the content version. An interrupted apply resumes: verified files are kept.
    /// <para>
    /// Signed manifest document: <c>{"format": "datacore-signed-manifest", "version": 1, "payload": base64,
    /// "signature": base64}</c>, the signature covering the payload bytes. <see cref="SignManifest"/> makes one (CI).
    /// </para>
    /// </summary>
    public static class ContentUpdater
    {
        public const string SignedFormat = "datacore-signed-manifest";
        private const string StateFile = "installed.json";

        /// <summary>Fetches and verifies the manifest at <paramref name="manifestUrl"/> and compares it with the installed version.</summary>
        public static async Task<ContentUpdate> CheckAsync(DataContext context, string manifestUrl, ContentUpdateOptions options = null, CancellationToken ct = default)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (string.IsNullOrEmpty(manifestUrl)) throw new ArgumentException("A manifest URL is required.", nameof(manifestUrl));
            options ??= new ContentUpdateOptions();
            CheckKeys(options.TrustedKeys ?? Array.Empty<byte[]>());   // a weak key is a configuration error, reported before any download
            var doc = await Download(context, options, manifestUrl, ct).ConfigureAwait(false);
            var payload = Unwrap(doc, options, out int signedBy);
            ContentUpdateManifest manifest;
            try { manifest = (options.Reader ?? ContentManifestJson.Instance).Read(payload); }
            catch (Exception ex) when (ex is FormatException || ex is KeyNotFoundException || ex is InvalidOperationException)
            {
                throw new ContentUpdateException("bad_manifest", $"{manifestUrl}: the manifest cannot be read: {ex.Message}", ex);
            }
            CheckVersionName(manifest.ContentVersion);
            foreach (var f in manifest.Files) CheckPath(f.Path);
            var installed = Installed(context, options)?.Version;
            bool downgrade = installed != null && Compare(manifest.ContentVersion, installed) < 0;
            return new ContentUpdate
            {
                ManifestUrl = manifestUrl, InstalledVersion = installed, Manifest = manifest, Payload = payload, Document = doc,
                IsSigned = signedBy >= 0, SignedBy = signedBy, IsDowngrade = downgrade,
                IsAvailable = !string.Equals(installed, manifest.ContentVersion, StringComparison.Ordinal) && (!downgrade || options.AllowDowngrade)
            };
        }

        /// <summary>
        /// Downloads, verifies and installs a checked update, then records its version. A file whose hash or size
        /// differs from the signed manifest is refused (<see cref="ContentUpdateException"/>) and the version is not recorded.
        /// </summary>
        public static async Task<ContentApplyResult> ApplyAsync(DataContext context, ContentUpdate update, ContentUpdateOptions options = null, CancellationToken ct = default)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (update == null) throw new ArgumentNullException(nameof(update));
            options ??= new ContentUpdateOptions();
            var fs = FileSystemOf(context, options);
            var previous = Installed(context, options);
            if (previous != null && previous.Version == update.ContentVersion)
                return new ContentApplyResult { Version = update.ContentVersion, Installed = previous };
            if (previous != null && Compare(update.ContentVersion, previous.Version) < 0 && !options.AllowDowngrade)
                throw new ContentUpdateException("downgrade", $"Content {update.ContentVersion} is older than the installed {previous.Version}; set AllowDowngrade to roll back.");

            var dir = Root(options) + "/" + update.ContentVersion;
            var result = new ContentApplyResult { Version = update.ContentVersion, Changed = true };
            var baseUrl = BaseUrl(update.ManifestUrl);
            foreach (var f in update.Manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                var path = dir + "/" + CheckPath(f.Path);
                if (fs.Exists(path) && Matches(fs, path, f)) { result.Reused++; continue; }
                var body = await Download(context, options, f.Url ?? baseUrl + f.Path, ct).ConfigureAwait(false);
                if (f.Bytes >= 0 && body.Length != f.Bytes)
                    throw new ContentUpdateException("size_mismatch", $"'{f.Path}' is {body.Length} bytes; the manifest says {f.Bytes}. Refused.");
                var hash = Hash(body);
                if (!string.Equals(hash, f.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ContentUpdateException("hash_mismatch", $"'{f.Path}' has SHA-256 {hash}; the manifest says {f.Sha256}. Refused.");
                using (var s = fs.OpenWrite(path)) s.Write(body, 0, body.Length);
                result.Downloaded++;
                result.BytesDownloaded += body.Length;
            }
            Write(fs, dir + "/" + ManifestFile, update.Payload);
            Write(fs, dir + "/" + DocumentFile, update.Document);

            var installed = new InstalledContent
            {
                Version = update.ContentVersion, Directory = dir, FileSystem = fs, AppliedAt = DateTimeOffset.UtcNow,
                ManifestSha256 = Hash(update.Payload), Files = update.Manifest.Files.Select(f => f.Path).ToList()
            };
            if (options.Install != null) await options.Install(installed, ct).ConfigureAwait(false);

            var state = JsonNode.Object().Set("format_version", 1).Set("content_version", installed.Version).Set("directory", dir)
                .Set("applied_at", installed.AppliedAt.ToString("o", CultureInfo.InvariantCulture)).Set("manifest_sha256", installed.ManifestSha256)
                .Set("signed", update.IsSigned).Set("files", JsonNode.Array(installed.Files.Select(JsonNode.From)));
            Write(fs, Root(options) + "/" + StateFile, Encoding.UTF8.GetBytes(state.ToJson(indented: true)));
            context.Diagnostics.Record("content", $"content {installed.Version} applied ({result.Downloaded} downloaded, {result.Reused} reused)", installed.Version);

            if (previous != null && !options.KeepPrevious && previous.Directory != dir)
                DeletePrevious(context, fs, Root(options), previous);
            result.Installed = installed;
            return result;
        }

        /// <summary>
        /// Deletes the files of the version that was replaced. <c>installed.json</c> is local state that could have
        /// been altered, so only plain relative paths inside a version directory directly under Root are deleted.
        /// </summary>
        private static void DeletePrevious(DataContext context, IFileSystem fs, string root, InstalledContent previous)
        {
            var d = previous.Directory ?? "";
            var version = d.StartsWith(root + "/", StringComparison.Ordinal) ? d.Substring(root.Length + 1) : null;
            bool dirOk = version != null && IsPlainPath(version) && !version.Contains("/") && version == previous.Version;
            if (!dirOk) { context.Diagnostics.Record("content", $"previous content directory '{d}' is not under '{root}'; nothing deleted", previous.Version); return; }
            foreach (var f in previous.Files.Concat(Reserved))
            {
                if (!IsPlainPath(f)) { context.Diagnostics.Record("content", $"previous content file '{f}' is not a plain relative path; not deleted", previous.Version); continue; }
                try { fs.Delete(d + "/" + f); } catch (IOException) { }
            }
        }

        /// <summary>The content version recorded by the last apply, or <c>null</c> when none was applied.</summary>
        public static InstalledContent Installed(DataContext context, ContentUpdateOptions options = null)
        {
            options ??= new ContentUpdateOptions();
            // An optional read: without a usable file system (WebGL: a MountedFileSystem with no persistent mount) nothing is installed.
            var fs = options.FileSystem ?? (DataLocation.IsReachable(context.Platform, Root(options)) ? context.Platform.FileSystem : null);
            var path = Root(options) + "/" + StateFile;
            if (fs == null || !fs.Exists(path)) return null;
            JsonNode n;
            using (var s = fs.OpenRead(path)) using (var r = new StreamReader(s)) n = JsonNode.Parse(r.ReadToEnd());
            return new InstalledContent
            {
                Version = n.GetString("content_version"), Directory = n.GetString("directory"), FileSystem = fs,
                AppliedAt = DateTimeOffset.Parse(n.GetString("applied_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                ManifestSha256 = n.GetString("manifest_sha256"),
                Files = (n["files"]?.Items ?? Array.Empty<JsonNode>()).Select(i => i.AsString()).ToList()
            };
        }

        /// <summary>
        /// Wraps manifest bytes in a signed document (for build machines and CI). The private seed comes from a
        /// secret store or environment variable, never from a file in the project.
        /// </summary>
        public static byte[] SignManifest(byte[] payload, byte[] privateSeed)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            var doc = JsonNode.Object().Set("format", SignedFormat).Set("version", 1)
                .Set("payload", Convert.ToBase64String(payload))
                .Set("signature", Convert.ToBase64String(Ed25519.Sign(privateSeed, payload)));
            return Encoding.UTF8.GetBytes(doc.ToJson(indented: true));
        }

        // ── helpers ────────────────────────────────────────────────

        private static byte[] Unwrap(byte[] doc, ContentUpdateOptions options, out int signedBy)
        {
            signedBy = -1;
            JsonNode n = null;
            try { n = JsonNode.Parse(Encoding.UTF8.GetString(doc)); } catch (FormatException) { }
            bool envelope = n != null && n.Kind == JsonKind.Object && n["format"] is JsonNode f && f.Kind == JsonKind.String && f.AsString() == SignedFormat;   // a content manifest has a numeric "format"
            if (!envelope)
            {
                if (!options.AllowUnsigned) throw new ContentUpdateException("unsigned", "The manifest is not signed; unsigned remote content is refused (set AllowUnsigned to accept it).");
                return doc;
            }
            byte[] payload, signature;
            try
            {
                payload = Convert.FromBase64String(n.Required("payload").AsString());
                signature = Convert.FromBase64String(n.Required("signature").AsString());
            }
            catch (Exception ex) when (ex is FormatException || ex is KeyNotFoundException || ex is InvalidOperationException)
            {
                throw new ContentUpdateException("bad_signature", "The signed manifest is malformed: " + ex.Message, ex);
            }
            var keys = options.TrustedKeys ?? Array.Empty<byte[]>();
            CheckKeys(keys);
            for (int i = 0; i < keys.Count; i++)
                if (Ed25519.Verify(keys[i], payload, signature)) { signedBy = i; return payload; }
            throw new ContentUpdateException("bad_signature", keys.Count == 0
                ? "No trusted keys are configured (ContentUpdateOptions.TrustedKeys); the manifest cannot be verified."
                : "The manifest signature does not match any trusted key. Refused.");
        }

        private static async Task<byte[]> Download(DataContext context, ContentUpdateOptions options, string url, CancellationToken ct)
        {
            var net = DataPlatform.RequireNetwork(context.Platform);
            var req = new NetworkRequest { Url = url, Timeout = options.Timeout };
            if (options.CredentialKey != null)
            {
                var store = context.Platform.Credentials ?? throw new CapabilityNotSupportedException("credential-store", "no credential store is installed on this platform.");
                if (!store.TryGet(options.CredentialKey, out var secret)) throw new ResourceNotFoundException("credential", options.CredentialKey);
                req.Headers["Authorization"] = "Bearer " + secret;
            }
            var resp = await net.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccess) throw new ContentUpdateException("download_failed", $"{url}: HTTP {resp.StatusCode}.");
            return resp.Body ?? Array.Empty<byte>();
        }

        private static IFileSystem FileSystemOf(DataContext context, ContentUpdateOptions options)
            => options.FileSystem ?? DataPlatform.RequireFileSystem(context.Platform);

        private static string Root(ContentUpdateOptions options) => (options.Root ?? "datacore/content").TrimEnd('/');

        private static bool Matches(IFileSystem fs, string path, ContentUpdateFile f)
        {
            byte[] b;
            using (var s = fs.OpenRead(path)) using (var ms = new MemoryStream()) { s.CopyTo(ms); b = ms.ToArray(); }
            return (f.Bytes < 0 || b.Length == f.Bytes) && string.Equals(Hash(b), f.Sha256, StringComparison.OrdinalIgnoreCase);
        }

        private static void Write(IFileSystem fs, string path, byte[] bytes) { using (var s = fs.OpenWrite(path)) s.Write(bytes, 0, bytes.Length); }

        private static string Hash(byte[] b) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(b)).Replace("-", "").ToLowerInvariant(); }

        private static string BaseUrl(string manifestUrl)
        {
            var u = manifestUrl;
            int q = u.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) u = u.Substring(0, q);
            int slash = u.LastIndexOf('/');
            return slash >= 0 ? u.Substring(0, slash + 1) : "";
        }

        /// <summary>Names the updater writes into a version directory itself; content may not use them.</summary>
        private static readonly string[] Reserved = { ManifestFile, DocumentFile };
        private const string ManifestFile = "manifest.json", DocumentFile = "manifest.document.json";

        /// <summary>Manifest paths stay inside the version directory and do not overwrite the updater's own files.</summary>
        private static string CheckPath(string path)
        {
            if (!IsPlainPath(path))
                throw new ContentUpdateException("unsafe_path", $"The manifest path '{path}' is not a plain relative path. Refused.");
            if (Reserved.Contains(path, StringComparer.OrdinalIgnoreCase))
                throw new ContentUpdateException("unsafe_path", $"The manifest path '{path}' is reserved for the updater's own records. Refused.");
            return path;
        }

        private static bool IsPlainPath(string path)
            => !string.IsNullOrEmpty(path) && !path.StartsWith("/", StringComparison.Ordinal) && !path.Contains("\\") && !path.Contains(":")
               && !path.Split('/').Any(p => p.Length == 0 || p == "." || p == "..");

        private static void CheckKeys(IReadOnlyList<byte[]> keys)
        {
            for (int i = 0; i < keys.Count; i++)
                if (!Ed25519.IsValidPublicKey(keys[i]))
                    throw new ContentUpdateException("bad_key", $"TrustedKeys[{i}] is not a usable Ed25519 public key (wrong length, not a curve point, or a small-order/identity point such as an all-zero placeholder). Refused: anyone could sign for it.");
        }

        private static void CheckVersionName(string version)
        {
            if (string.IsNullOrEmpty(version) || version.Any(c => !((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_' || c == '+')) || version.Trim('.').Length == 0 || version.Contains(".."))
                throw new ContentUpdateException("bad_manifest", $"Content version '{version}' must use letters, digits and . - _ + only.");
            if (string.Equals(version, StateFile, StringComparison.OrdinalIgnoreCase))
                throw new ContentUpdateException("bad_manifest", $"Content version '{version}' is reserved.");
        }

        /// <summary>Orders dotted numeric versions (2026.12 &lt; 2026.12.1); others are not ordered (0).</summary>
        internal static int Compare(string a, string b)
        {
            var pa = a.Split('.'); var pb = b.Split('.');
            if (!pa.Concat(pb).All(p => p.Length > 0 && p.All(c => c >= '0' && c <= '9'))) return 0;
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                var x = i < pa.Length ? System.Numerics.BigInteger.Parse(pa[i], CultureInfo.InvariantCulture) : 0;
                var y = i < pb.Length ? System.Numerics.BigInteger.Parse(pb[i], CultureInfo.InvariantCulture) : 0;
                if (x != y) return x < y ? -1 : 1;
            }
            return 0;
        }
    }
}
