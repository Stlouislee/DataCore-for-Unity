using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Events;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Workspaces;
using UnityEngine;
using UnityEngine.Networking;

namespace AroAro.DataCore.UnityIntegration
{
    /// <summary>How shipped content is made readable (DX K3).</summary>
    public enum Materialize
    {
        /// <summary>
        /// Per platform: Direct on desktop, the editor and iOS; on Android Memory up to
        /// <see cref="ShippedContentOptions.MemoryLimitBytes"/> of content, PersistentCache above; Memory in WebGL.
        /// </summary>
        Auto,

        /// <summary>Read the StreamingAssets directory in place (desktop, editor, iOS). Not possible inside an APK or in a browser.</summary>
        Direct,

        /// <summary>Load the files into memory once (through UnityWebRequest: <c>jar:</c> on Android, HTTP in WebGL).</summary>
        Memory,

        /// <summary>
        /// Copy the files to <see cref="ShippedContentOptions.CachePath"/> on first launch and read them from there
        /// (random access to large files on Android). Files whose SHA-256 is unchanged are not copied again.
        /// </summary>
        PersistentCache
    }

    /// <summary>Options for <see cref="ShippedContent.MountAsync"/>.</summary>
    public sealed class ShippedContentOptions
    {
        /// <summary>Directory under StreamingAssets that holds the content and its <c>manifest.json</c>.</summary>
        public string Root { get; set; } = "DataCore";

        public Materialize Materialize { get; set; } = Materialize.Auto;

        /// <summary>Content up to this size is loaded into memory by Auto on Android (D5); above it, PersistentCache. WebGL warns above it.</summary>
        public long MemoryLimitBytes { get; set; } = 64L << 20;

        /// <summary>
        /// Memory mode: the files (or directories) to load while mounting; <c>null</c> loads everything. Others are
        /// listed and <c>Exists</c>, but must be loaded with <see cref="ShippedFileSystem.LoadAsync"/> before they are read.
        /// </summary>
        public IReadOnlyList<string> Preload { get; set; }

        /// <summary>
        /// Read as on another platform (<c>android</c> or <c>webgl</c>): content is fetched through UnityWebRequest from a
        /// <c>file://</c> URL and Auto chooses as that platform would. For testing the device paths in the editor.
        /// </summary>
        public string SimulatePlatform { get; set; }

        /// <summary>Where the content is: a directory or a URL (<c>http(s)</c>, <c>file</c>, <c>jar</c>). Default: <c>Application.streamingAssetsPath/Root</c>.</summary>
        public string Source { get; set; }

        /// <summary>PersistentCache: the directory to copy into. Default: <c>Application.persistentDataPath/DataCore/shipped/Root</c>.</summary>
        public string CachePath { get; set; }

        /// <summary>Check each loaded or copied file's SHA-256 against the manifest (sizes are always checked).</summary>
        public bool VerifyHashes { get; set; } = true;

        /// <summary>The mount name on the platform's <see cref="MountedFileSystem"/>; default <c>shipped</c>.</summary>
        public string MountName { get; set; } = DataLocation.Shipped;

        /// <summary>Mount the result on <see cref="DataPlatform.Current"/> so <c>shipped:/…</c> locations resolve (default true).</summary>
        public bool Install { get; set; } = true;
    }

    /// <summary>
    /// Content shipped in the build, read the same way on every platform (DX K3, D1, D5). Put the files under
    /// <c>Assets/StreamingAssets/DataCore/</c> with a <see cref="ContentManifest"/> (<c>manifest.json</c>), then:
    /// <code>
    /// await ShippedContent.MountAsync();
    /// ctx.Sources.Register("cities", new FileConnector(), new SourceOptions { Dataset = "cities.parquet",
    ///     Connection = { ["root"] = "shipped:/" } });
    /// </code>
    /// Desktop, editor and iOS read the directory in place; Android reads inside the APK with UnityWebRequest
    /// (into memory, or into a persistent cache for large content); WebGL fetches over same-origin HTTP. The
    /// manifest is required wherever the directory cannot be listed (Android, WebGL, simulation).
    /// </summary>
    public static class ShippedContent
    {
        /// <summary>The last mounted content (or <c>null</c>).</summary>
        public static ShippedFileSystem Current { get; private set; }

        /// <summary>True when <see cref="Current"/> is mounted on the current platform's file system.</summary>
        public static bool IsMounted
            => Current != null && DataPlatform.Current.FileSystem is MountedFileSystem m && m.TryGetMount(Current.MountName, out var fs) && ReferenceEquals(fs, Current);

        /// <summary>The platform name this player reads content as: <c>desktop</c>, <c>android</c>, <c>ios</c> or <c>webgl</c>.</summary>
        public static string RuntimePlatformName
        {
            get
            {
                switch (Application.platform)
                {
                    case RuntimePlatform.Android: return "android";
                    case RuntimePlatform.WebGLPlayer: return "webgl";
                    case RuntimePlatform.IPhonePlayer: case RuntimePlatform.tvOS: return "ios";
                    default: return Application.platform.ToString() == "VisionOS" ? "ios" : "desktop";   // VisionOS is not in every supported Unity
                }
            }
        }

        /// <summary>
        /// Makes shipped content readable and (by default) mounts it as <c>shipped:</c> on the platform's file
        /// system. Returns the read-only file system (a <see cref="ShippedFileSystem"/>). Call it from the main thread.
        /// </summary>
        public static async Task<IFileSystem> MountAsync(ShippedContentOptions options = null, CancellationToken ct = default)
        {
            options ??= new ShippedContentOptions();
            var platform = (options.SimulatePlatform ?? RuntimePlatformName).ToLowerInvariant();
            bool simulated = options.SimulatePlatform != null;
            var source = options.Source ?? CombineSource(Application.streamingAssetsPath, options.Root);
            bool sourceIsUrl = IsUrl(source);

            ShippedFileSystem fs;
            var mode = options.Materialize;
            if (mode == Materialize.Direct || (mode == Materialize.Auto && !simulated && !sourceIsUrl && (platform == "desktop" || platform == "ios")))
            {
                if (platform == "android" || platform == "webgl")
                    throw new CapabilityNotSupportedException("shipped-direct", $"{platform} content is inside the APK or on the web server and cannot be read in place; use Memory or PersistentCache.");
                if (sourceIsUrl) throw new ArgumentException($"Direct needs a directory, not a URL ('{source}').");
                if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"No shipped content at '{source}'. Put it under Assets/StreamingAssets/{options.Root}/.");
                var manifestPath = Path.Combine(source, ContentManifest.DefaultFileName);
                var manifest = File.Exists(manifestPath) ? ContentManifest.Parse(File.ReadAllText(manifestPath)) : null;
                fs = new ShippedFileSystem(new ReadOnlyFileSystem(new ManagedFileSystem(source, confined: true)), manifest, Materialize.Direct, source, options.MountName, platform, listFromManifest: false);
            }
            else
            {
                var baseUrl = sourceIsUrl ? source.TrimEnd('/') : new Uri(Path.GetFullPath(source)).AbsoluteUri.TrimEnd('/');
                ContentManifest manifest;
                try { manifest = ContentManifest.Parse(Encoding.UTF8.GetString(await Fetch.BytesAsync(baseUrl + "/" + ContentManifest.DefaultFileName, ct))); }
                catch (IOException e)
                {
                    throw new FileNotFoundException($"Shipped content at '{baseUrl}' has no readable {ContentManifest.DefaultFileName} ({e.Message}). "
                        + "Android and WebGL cannot list StreamingAssets; write one with ContentManifest.Build.", e);
                }
                var entries = manifest.Files.Where(f => ForPlatform(f, platform)).ToList();
                var preloadPaths = options.Preload?.Select(p => DataLocation.NormalizeRelative(p)).ToList();
                var preload = entries.Where(e => preloadPaths == null || preloadPaths.Any(p => e.Path == p || e.Path.StartsWith(p + "/", StringComparison.Ordinal))).ToList();
                long total = preload.Sum(f => f.Bytes);                            // what Memory mode would hold now
                if (mode == Materialize.Auto)
                    mode = platform == "android" && total > options.MemoryLimitBytes ? Materialize.PersistentCache : Materialize.Memory;
                if (mode == Materialize.PersistentCache && platform == "webgl")
                    throw new CapabilityNotSupportedException("shipped-persistent-cache", "WebGL has no file system to cache into; use Memory.");
                if (mode == Materialize.Memory && total > options.MemoryLimitBytes)
                    DataCoreLog.Warning($"DataCore: loading {total / (1024 * 1024)} MB of shipped content into memory (limit {options.MemoryLimitBytes / (1024 * 1024)} MB).");

                if (mode == Materialize.Memory)
                {
                    var memory = new InMemoryFileSystem();
                    fs = new ShippedFileSystem(new ReadOnlyFileSystem(memory), manifest, Materialize.Memory, baseUrl, options.MountName, platform, listFromManifest: true)
                    { Memory = memory, Entries = entries, VerifyHashes = options.VerifyHashes };
                    foreach (var e in preload) await fs.LoadAsync(e.Path, ct);
                }
                else
                {
                    var cache = Path.GetFullPath(options.CachePath ?? Path.Combine(Application.persistentDataPath, "DataCore", "shipped", Safe(options.Root)));
                    int copied = await PersistentCache.SyncAsync(baseUrl, manifest, entries, cache, options.VerifyHashes, ct);
                    fs = new ShippedFileSystem(new ReadOnlyFileSystem(new ManagedFileSystem(cache, confined: true)), manifest, Materialize.PersistentCache, baseUrl, options.MountName, platform, listFromManifest: true)
                    { Entries = entries, CopiedFiles = copied, CachePath = cache };
                }
            }

            if (options.Install) Install(fs);
            Current = fs;
            return fs;
        }

        /// <summary>Forgets the content of the previous session (the host's new platform has no mounts).</summary>
        internal static void ResetSession() => Current = null;

        /// <summary>Removes the mount installed by <see cref="MountAsync"/>.</summary>
        public static bool Unmount()
        {
            var current = Current;
            Current = null;
            return current != null && DataPlatform.Current.FileSystem is MountedFileSystem m && m.Unmount(current.MountName);
        }

        private static void Install(ShippedFileSystem fs)
        {
            var platform = DataPlatform.Current;
            if (platform.FileSystem is MountedFileSystem mounted) { mounted.Mount(fs.MountName, fs); return; }
            // A host that installed a plain file system: wrap it so plain paths keep working and shipped: resolves too.
            mounted = new MountedFileSystem(platform.FileSystem).Mount(fs.MountName, fs);
            DataPlatform.Current = new DataPlatform(platform.Capabilities, platform.Scheduler, mounted, platform.Network, platform.Compute, platform.Credentials);
            DataCoreLog.Warning($"DataCore: the platform's file system was not a MountedFileSystem, so DataPlatform.Current was replaced to mount '{fs.MountName}:'. "
                + $"Contexts created before this keep the old platform and cannot read '{fs.MountName}:/…'; mount shipped content before creating contexts, or install a MountedFileSystem in the host.");
        }

        internal static bool ForPlatform(ContentEntry e, string platform)
            => e.Platforms == null || e.Platforms.Count == 0 || e.Platforms.Contains(platform) || e.Platforms.Contains("any")
               || ((platform == "android" || platform == "ios") && e.Platforms.Contains("mobile"));

        private static bool IsUrl(string s) => s != null && Regex.IsMatch(s, "^[A-Za-z][A-Za-z0-9+.-]+:", RegexOptions.CultureInvariant) && !(s.Length > 1 && s[1] == ':');

        private static string CombineSource(string streamingAssets, string root)
            => string.IsNullOrEmpty(root) ? streamingAssets : streamingAssets.TrimEnd('/', '\\') + "/" + root.Trim('/', '\\');

        internal static string Url(string baseUrl, string path) => baseUrl + "/" + string.Join("/", path.Split('/').Select(Uri.EscapeDataString));

        private static string Safe(string root) => string.IsNullOrEmpty(root) ? "_" : Regex.Replace(root, "[^A-Za-z0-9_.-]", "_");

        /// <summary>Copies content into a directory, skipping files whose recorded SHA-256 is unchanged.</summary>
        private static class PersistentCache
        {
            public const string IndexFile = ".datacore-cache.json";

            private static readonly Dictionary<string, SemaphoreSlim> Gates = new Dictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

            /// <summary>The full path of a manifest path under <paramref name="dir"/>; refuses anything that resolves outside it.</summary>
            internal static string Inside(string dir, string relative)
            {
                var root = new ManagedFileSystem(dir, confined: true);
                return root.Resolve(DataLocation.NormalizeRelative(relative));   // both checks: segment rules, then the resolved full path
            }

            /// <summary>One sync per cache directory at a time (two MountAsync calls would otherwise race on the same files).</summary>
            public static async Task<int> SyncAsync(string baseUrl, ContentManifest manifest, IReadOnlyList<ContentEntry> entries, string dir, bool verify, CancellationToken ct)
            {
                SemaphoreSlim gate;
                lock (Gates) if (!Gates.TryGetValue(dir, out gate)) Gates[dir] = gate = new SemaphoreSlim(1, 1);
                await gate.WaitAsync(ct);
                try { return await SyncLockedAsync(baseUrl, manifest, entries, dir, verify, ct); }
                finally { gate.Release(); }
            }

            private static async Task<int> SyncLockedAsync(string baseUrl, ContentManifest manifest, IReadOnlyList<ContentEntry> entries, string dir, bool verify, CancellationToken ct)
            {
                Directory.CreateDirectory(dir);
                var indexPath = Path.Combine(dir, IndexFile);
                ContentManifest index;
                try { index = File.Exists(indexPath) ? ContentManifest.Parse(File.ReadAllText(indexPath)) : new ContentManifest(); }
                catch (FormatException) { index = new ContentManifest(); }
                int copied = 0;
                foreach (var e in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var target = Inside(dir, e.Path);
                    var known = index.Find(e.Path);
                    if (known != null && string.Equals(known.Sha256, e.Sha256, StringComparison.OrdinalIgnoreCase) && File.Exists(target) && new FileInfo(target).Length == e.Bytes)
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    var part = target + ".part";
                    await Fetch.ToFileAsync(Url(baseUrl, e.Path), part, ct);
                    var (sha, bytes) = await DataCoreScheduler.Run(() => { using (var s = File.OpenRead(part)) return ContentManifest.Hash(s); }, ct);
                    if (bytes != e.Bytes || (verify && !string.Equals(sha, e.Sha256, StringComparison.OrdinalIgnoreCase)))
                    {
                        File.Delete(part);
                        throw new InvalidDataException($"Shipped content '{e.Path}' does not match its manifest ({bytes} bytes, sha256 {sha}; expected {e.Bytes} bytes, {e.Sha256}).");
                    }
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(part, target);
                    index.Add(new ContentEntry { Path = e.Path, Bytes = e.Bytes, Sha256 = e.Sha256, Kind = e.Kind, Platforms = e.Platforms });
                    File.WriteAllText(indexPath, index.ToString());                     // progress survives an interrupted first launch
                    copied++;
                }
                foreach (var stale in index.Files.Where(f => entries.All(e => e.Path != f.Path)).ToList())
                {
                    string p;
                    try { p = Inside(dir, stale.Path); }
                    catch (AccessDeniedException) { index.Remove(stale.Path); continue; }   // never delete outside the cache
                    if (File.Exists(p)) File.Delete(p);
                    index.Remove(stale.Path);
                }
                index.ContentVersion = manifest.ContentVersion;
                File.WriteAllText(indexPath, index.ToString());
                return copied;
            }
        }

        /// <summary>UnityWebRequest reads (main thread; <c>file:</c>, <c>jar:</c> and <c>http(s):</c> URLs).</summary>
        internal static class Fetch
        {
            public static Task<byte[]> BytesAsync(string url, CancellationToken ct)
                => Send(url, () => new DownloadHandlerBuffer(), www => www.downloadHandler.data ?? Array.Empty<byte>(), ct);

            public static Task<bool> ToFileAsync(string url, string path, CancellationToken ct)
                => Send(url, () => new DownloadHandlerFile(path) { removeFileOnAbort = true }, _ => true, ct);

            private static Task<T> Send<T>(string url, Func<DownloadHandler> handler, Func<UnityWebRequest, T> result, CancellationToken ct)
            {
                var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Start()
                {
                    if (ct.IsCancellationRequested) { tcs.TrySetCanceled(ct); return; }
                    var www = new UnityWebRequest(url, "GET") { downloadHandler = handler() };
                    bool finished = false;                                           // both callbacks run on the main thread
                    var reg = ct.Register(() => DataCoreMainThread.Post(() => { if (!finished && !www.isDone) www.Abort(); }));
                    www.SendWebRequest().completed += _ =>
                    {
                        finished = true;                                             // a cancel posted earlier must not touch the disposed request
                        reg.Dispose();
                        try
                        {
                            if (ct.IsCancellationRequested) tcs.TrySetCanceled(ct);
                            else if (www.result != UnityWebRequest.Result.Success)
                                tcs.TrySetException(www.responseCode == 404 ? new FileNotFoundException($"{url}: not found (404).") : new IOException($"{url}: {www.error}"));
                            else tcs.TrySetResult(result(www));
                        }
                        catch (Exception e) { tcs.TrySetException(e); }
                        finally { www.Dispose(); }
                    };
                }
                if (!DataCoreMainThread.IsCaptured || DataCoreMainThread.IsMainThread) Start();
                else DataCoreMainThread.Post(Start);
                return tcs.Task;
            }
        }
    }

    /// <summary>
    /// Mounted shipped content (returned by <see cref="ShippedContent.MountAsync"/>): read-only, with the
    /// manifest, how it was materialised and, in Memory mode, files loaded on demand.
    /// </summary>
    public sealed class ShippedFileSystem : IFileSystem, IDirectoryListing
    {
        private readonly IFileSystem _inner;
        private readonly bool _listFromManifest;

        internal ShippedFileSystem(IFileSystem inner, ContentManifest manifest, Materialize mode, string source, string mountName, string platform, bool listFromManifest)
        {
            _inner = inner; Manifest = manifest; Mode = mode; Source = source; MountName = mountName; Platform = platform; _listFromManifest = listFromManifest;
        }

        internal InMemoryFileSystem Memory { get; set; }
        internal IReadOnlyList<ContentEntry> Entries { get; set; }
        internal bool VerifyHashes { get; set; } = true;

        /// <summary>How the content is read (never Auto).</summary>
        public Materialize Mode { get; }

        /// <summary>The content's manifest (<c>null</c> in Direct mode when there is none).</summary>
        public ContentManifest Manifest { get; }

        /// <summary>The directory or URL the content was read from.</summary>
        public string Source { get; }

        public string MountName { get; }

        /// <summary>The platform the content was read as (<c>desktop</c>, <c>android</c>, <c>ios</c>, <c>webgl</c>).</summary>
        public string Platform { get; }

        /// <summary>PersistentCache: files copied by this mount (0 when the cache was already current).</summary>
        public int CopiedFiles { get; internal set; }

        /// <summary>PersistentCache: the cache directory.</summary>
        public string CachePath { get; internal set; }

        /// <summary>Memory mode: content files not loaded yet (see <see cref="ShippedContentOptions.Preload"/>).</summary>
        public IReadOnlyList<string> NotLoaded
            => Mode == Materialize.Memory ? Entries.Where(e => !Memory.Exists(e.Path)).Select(e => e.Path).ToList() : (IReadOnlyList<string>)Array.Empty<string>();

        /// <summary>Memory mode: loads one file (or every file under a directory). Does nothing for loaded files and other modes.</summary>
        public async Task LoadAsync(string path, CancellationToken ct = default)
        {
            if (Mode != Materialize.Memory) return;
            var p = DataLocation.NormalizeRelative(path);
            var wanted = Entries.Where(e => e.Path == p || p.Length == 0 || e.Path.StartsWith(p + "/", StringComparison.Ordinal)).ToList();
            if (wanted.Count == 0) throw new FileNotFoundException($"'{path}' is not in the shipped content's manifest.", path);
            foreach (var e in wanted)
            {
                if (Memory.Exists(e.Path)) continue;
                var bytes = await ShippedContent.Fetch.BytesAsync(ShippedContent.Url(Source, e.Path), ct);
                bool ok = bytes.LongLength == e.Bytes && (!VerifyHashes || await DataCoreScheduler.Run(() => ContentManifest.Matches(e, bytes), ct));
                if (!ok) throw new InvalidDataException($"Shipped content '{e.Path}' does not match its manifest (got {bytes.LongLength} bytes, expected {e.Bytes}{(VerifyHashes ? " with sha256 " + e.Sha256 : "")}).");
                Memory.Adopt(e.Path, bytes);                                       // no second copy of the download
            }
        }

        private ContentEntry Entry(string path)
        {
            if (!_listFromManifest) return null;
            var p = DataLocation.NormalizeRelative(path);
            return Entries.FirstOrDefault(e => e.Path == p);
        }

        public bool Exists(string path) => _inner.Exists(path) || Entry(path) != null;

        public Stream OpenRead(string path)
        {
            if (Mode == Materialize.Memory && !_inner.Exists(path) && Entry(path) is ContentEntry e)
                throw new InvalidOperationException($"Shipped file '{e.Path}' is not loaded yet; await ((ShippedFileSystem)fs).LoadAsync(\"{e.Path}\") or list it in ShippedContentOptions.Preload.");
            return _inner.OpenRead(path);
        }

        public Stream OpenWrite(string path) => _inner.OpenWrite(path);
        public bool Delete(string path) => _inner.Delete(path);
        public string Resolve(string path) => _inner.Resolve(path);

        public IEnumerable<string> List(string directory, string pattern = "*")
        {
            if (!_listFromManifest) return _inner.List(directory, pattern);
            var dir = DataLocation.NormalizeRelative(directory ?? "");
            var re = new Regex("^" + Regex.Escape(pattern ?? "*").Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);
            return Entries.Where(e => DirOf(e.Path) == dir && re.IsMatch(e.Path.Substring(e.Path.LastIndexOf('/') + 1))).Select(e => e.Path).ToList();
        }

        public IEnumerable<string> ListDirectories(string directory)
        {
            if (!_listFromManifest) return _inner is IDirectoryListing d ? d.ListDirectories(directory) : Enumerable.Empty<string>();
            var dir = DataLocation.NormalizeRelative(directory ?? "");
            var prefix = dir.Length == 0 ? "" : dir + "/";
            return Entries.Where(e => e.Path.StartsWith(prefix, StringComparison.Ordinal) && e.Path.IndexOf('/', prefix.Length) > 0)
                .Select(e => e.Path.Substring(prefix.Length, e.Path.IndexOf('/', prefix.Length) - prefix.Length)).Distinct(StringComparer.Ordinal).ToList();
        }

        private static string DirOf(string path) { int i = path.LastIndexOf('/'); return i < 0 ? "" : path.Substring(0, i); }

        public override string ToString() => $"shipped content ({Mode}, {Platform}) from {Source}";
    }
}
