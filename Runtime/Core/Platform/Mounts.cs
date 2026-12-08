using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Security;

namespace AroAro.DataCore.Platform
{
    /// <summary>
    /// Optional: a file system that can list the subdirectories of a directory. <see cref="IFileSystem.List"/>
    /// lists files only; tools that walk a tree (<see cref="AroAro.DataCore.Workspaces.ContentManifest.Build"/>)
    /// use this when the file system offers it.
    /// </summary>
    public interface IDirectoryListing
    {
        /// <summary>Names (not paths) of the directories directly under <paramref name="directory"/>.</summary>
        IEnumerable<string> ListDirectories(string directory);
    }

    /// <summary>
    /// Locations written as <c>mount:/path</c> (DX K1). <c>persistent:</c> is the app's writable data,
    /// <c>shipped:</c> the read-only content shipped in the build, <c>memory:</c> a scratch area; apps may
    /// mount others. A location without a mount prefix (a relative or absolute path) is passed to the default
    /// file system unchanged. Paths after the prefix are relative to the mount's root: <c>..</c> that would
    /// leave the root is refused.
    /// </summary>
    public static class DataLocation
    {
        public const string Persistent = "persistent", Shipped = "shipped", Memory = "memory";

        /// <summary>
        /// Splits a location into its mount and its path inside the mount (normalised, <c>/</c>-separated, no
        /// leading <c>/</c>). Mount is <c>null</c> when the location has no mount prefix; then Path is the
        /// location as given. Mount names have two or more characters, so <c>C:\data</c> is a path, and URLs
        /// (<c>scheme://</c>) are never mounts.
        /// </summary>
        /// <exception cref="AccessDeniedException">The path leaves the mount's root.</exception>
        public static (string Mount, string Path) Parse(string location)
        {
            if (!TrySplit(location, out var mount, out var rest)) return (null, location);
            return (mount, NormalizeRelative(rest, location));
        }

        /// <summary>True when the location names a mount (<c>name:</c> prefix).</summary>
        public static bool HasMount(string location) => TrySplit(location, out _, out _);

        /// <summary>The mount name of a location, or <c>null</c>.</summary>
        public static string MountOf(string location) => TrySplit(location, out var m, out _) ? m : null;

        /// <summary><c>mount:/path</c>.</summary>
        public static string Format(string mount, string path)
        {
            if (!IsValidMountName(mount)) throw new ArgumentException($"'{mount}' is not a valid mount name (letters, digits, '_', '-', '.'; two or more characters, starting with a letter).", nameof(mount));
            return mount + ":/" + NormalizeRelative(path ?? "", path);
        }

        /// <summary>Appends a relative path to a location (with or without a mount).</summary>
        public static string Combine(string location, string relative)
        {
            if (string.IsNullOrEmpty(location)) return relative;
            if (string.IsNullOrEmpty(relative)) return location;
            if (TrySplit(location, out var mount, out var rest)) return Format(mount, NormalizeRelative(rest, location) + "/" + relative);
            return location.TrimEnd('/', '\\') + "/" + relative;
        }

        /// <summary>
        /// Whether reading this location needs the platform's own file system: true for plain paths and
        /// <c>persistent:</c>, false for content mounts (<c>shipped:</c>, <c>memory:</c>, app mounts), which
        /// every platform can serve. Used by <see cref="AroAro.DataCore.Connectivity.FileConnector"/>'s requirements.
        /// </summary>
        public static bool NeedsFileSystem(string location)
        {
            var mount = MountOf(location);
            return mount == null || mount == Persistent || !IsContentMount(mount);
        }

        private static volatile HashSet<string> _contentMounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Shipped, Memory };

        /// <summary>
        /// Whether a mount name is known as a content mount: <c>shipped</c>, <c>memory</c>, or a name passed to
        /// <see cref="RegisterContentMount"/> (every <see cref="MountedFileSystem.Mount"/> registers its name).
        /// Unknown prefixes are treated as plain paths, so the validator flags them where there is no file system.
        /// </summary>
        public static bool IsContentMount(string name) => name != null && !string.Equals(name, Persistent, StringComparison.OrdinalIgnoreCase) && _contentMounts.Contains(name);

        /// <summary>Declares an app mount name (e.g. <c>assets</c>) as content readable on every platform, before it is mounted.</summary>
        public static void RegisterContentMount(string name)
        {
            if (!IsValidMountName(name)) throw new ArgumentException($"'{name}' is not a valid mount name.", nameof(name));
            if (string.Equals(name, Persistent, StringComparison.OrdinalIgnoreCase) || _contentMounts.Contains(name)) return;
            lock (_contentMounts) _contentMounts = new HashSet<string>(_contentMounts, StringComparer.OrdinalIgnoreCase) { name };
        }

        /// <summary>
        /// Returns <paramref name="fs"/>, or throws a clear error when <paramref name="location"/> names a known mount
        /// (<c>persistent:</c>, <c>shipped:</c>, <c>memory:</c>, registered names) but <paramref name="fs"/> is not a
        /// <see cref="MountedFileSystem"/>, which would otherwise read a literal <c>shipped:</c> directory or report
        /// a missing file with no hint.
        /// </summary>
        public static IFileSystem RequireResolvable(IFileSystem fs, string location)
        {
            if (fs is MountedFileSystem) return fs;
            var mount = MountOf(location);
            if (mount != null && (mount == Persistent || IsContentMount(mount)))
                throw new CapabilityNotSupportedException("mount:" + mount, $"'{location}' is on the '{mount}' mount, but this platform's file system has no mounts. "
                    + (mount == Shipped ? "In Unity call await ShippedContent.MountAsync(); elsewhere install a MountedFileSystem and Mount(\"shipped\", …)."
                                        : $"Install a MountedFileSystem as the platform's file system and Mount(\"{mount}\", …)."));
            return fs;
        }

        /// <summary>
        /// Whether <paramref name="location"/> can be used on <paramref name="platform"/> right now: it has a file
        /// system and either the platform has a real one or the location is on a content mount. For optional
        /// reads (caches, fallbacks, recorded state) that should be skipped, not fail, where there are no files.
        /// </summary>
        public static bool IsReachable(IDataPlatform platform, string location)
            => platform?.FileSystem != null && (platform.Capabilities.FileSystem || !NeedsFileSystem(location));

        /// <summary>Mount names: a letter, then letters, digits, <c>_</c>, <c>-</c> or <c>.</c>; at least two characters.</summary>
        public static bool IsValidMountName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length < 2 || !char.IsLetter(name[0]) || name[0] > 127) return false;
            foreach (var c in name)
                if (!(c < 128 && (char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.'))) return false;
            return true;
        }

        /// <summary>
        /// Normalises a path relative to a root: <c>\</c> becomes <c>/</c>, empty and <c>.</c> segments go,
        /// <c>..</c> pops a segment. Leading <c>/</c> is the root itself. Refuses (with
        /// <see cref="AccessDeniedException"/>) <c>..</c> above the root, UNC and device paths (<c>\\server</c>,
        /// <c>\\?\C:\</c>), and any segment containing <c>:</c> (drive letters such as <c>./C:/x</c> or
        /// <c>x/../C:/x</c>, NTFS streams) or made only of dots, checked on the normalised result.
        /// </summary>
        public static string NormalizeRelative(string path, string original = null)
        {
            path ??= "";
            var p = path.Replace('\\', '/');
            string Shown() => original ?? path;
            if (p.StartsWith("//", StringComparison.Ordinal) || p.IndexOf('\0') >= 0)
                throw new AccessDeniedException($"'{Shown()}' is an absolute or device path; a mount only serves paths inside its root.");
            var parts = new List<string>();
            foreach (var s in p.Split('/'))
            {
                if (s.Length == 0 || s == ".") continue;
                if (s == "..")
                {
                    if (parts.Count == 0) throw new AccessDeniedException($"'{Shown()}' leaves the mount's root.");
                    parts.RemoveAt(parts.Count - 1);
                    continue;
                }
                parts.Add(s);
            }
            foreach (var s in parts)
            {
                if (s.IndexOf(':') >= 0)
                    throw new AccessDeniedException($"'{Shown()}' has a segment with ':' ('{s}'), which could name a drive or stream; a mount only serves paths inside its root.");
                if (s.Trim('.').Length == 0)
                    throw new AccessDeniedException($"'{Shown()}' has a segment made only of dots ('{s}').");
            }
            return string.Join("/", parts);
        }

        private static bool TrySplit(string location, out string mount, out string rest)
        {
            mount = rest = null;
            if (string.IsNullOrEmpty(location)) return false;
            int colon = location.IndexOf(':');
            if (colon < 2) return false;
            var name = location.Substring(0, colon);
            if (!IsValidMountName(name)) return false;
            rest = location.Substring(colon + 1);
            mount = name.ToLowerInvariant();
            // name:// is a URL (http://, file://) unless the name is a known mount: shipped://server is then a
            // UNC-style path on that mount, which NormalizeRelative refuses, rather than a way around the mount.
            if (rest.StartsWith("//", StringComparison.Ordinal) && mount != Persistent && !IsContentMount(mount)) { mount = rest = null; return false; }
            return true;
        }
    }

    /// <summary>
    /// A read-only view of a file system, confined to it (DX K1): writes and deletes throw
    /// <see cref="AccessDeniedException"/>; absolute paths (<c>/x</c>, <c>C:\x</c>, <c>\\server</c>) and
    /// <c>..</c> that would leave the root are refused the same way.
    /// <see cref="List"/> returns paths relative to this view.
    /// </summary>
    public sealed class ReadOnlyFileSystem : IFileSystem, IDirectoryListing
    {
        public ReadOnlyFileSystem(IFileSystem inner) { Inner = inner ?? throw new ArgumentNullException(nameof(inner)); }

        public IFileSystem Inner { get; }

        private static string Relative(string path)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("\\", StringComparison.Ordinal))
                throw new AccessDeniedException($"'{path}' is an absolute path; a read-only mount only serves paths relative to its root.");
            return DataLocation.NormalizeRelative(path);
        }

        private static string InnerPath(string relative) => relative.Length == 0 ? "." : relative;

        public bool Exists(string path) => Inner.Exists(InnerPath(Relative(path)));
        public Stream OpenRead(string path) => Inner.OpenRead(InnerPath(Relative(path)));
        public Stream OpenWrite(string path) => throw new AccessDeniedException($"'{path}' is on a read-only file system.");
        public bool Delete(string path) => throw new AccessDeniedException($"'{path}' is on a read-only file system.");
        public string Resolve(string path) => Inner.Resolve(InnerPath(Relative(path)));

        public IEnumerable<string> List(string directory, string pattern = "*")
        {
            var dir = Relative(directory ?? "");
            return Inner.List(InnerPath(dir), pattern).Select(f => Join(dir, System.IO.Path.GetFileName(f))).ToList();
        }

        public IEnumerable<string> ListDirectories(string directory)
            => Inner is IDirectoryListing d ? d.ListDirectories(InnerPath(Relative(directory ?? ""))) : Enumerable.Empty<string>();

        internal static string Join(string dir, string name) => dir.Length == 0 ? name : dir + "/" + name;
    }

    /// <summary>
    /// One file system made of mounts (DX K1): <c>shipped:/cities.csv</c> goes to the <c>shipped</c> mount,
    /// a path without a prefix (relative or absolute) to the default mount, <c>persistent:/x</c> to the default
    /// mount as a path relative to its root. Install one as the platform's file system and every file feature
    /// (the <c>file</c> connector's <c>root</c>, storage, projects) can name locations on any mount.
    /// </summary>
    /// <remarks>
    /// The default mount may be <c>null</c> (WebGL: no file system); then only named mounts are readable and
    /// plain paths report <see cref="CapabilityNotSupportedException"/>. Mounting is thread-safe. <see cref="WithDefault"/>
    /// gives another default mount over the same named mounts.
    /// </remarks>
    public sealed class MountedFileSystem : IFileSystem, IDirectoryListing
    {
        /// <summary>The named mounts; shared by the file systems made with <see cref="WithDefault"/>.</summary>
        private sealed class MountTable
        {
            public volatile Dictionary<string, IFileSystem> Mounts = new Dictionary<string, IFileSystem>(StringComparer.OrdinalIgnoreCase);
            public readonly object Gate = new object();
        }

        private readonly MountTable _table;
        private Dictionary<string, IFileSystem> _mounts => _table.Mounts;

        /// <param name="defaultMount">The file system for paths without a prefix and for <c>persistent:</c>, or <c>null</c> for none.</param>
        public MountedFileSystem(IFileSystem defaultMount) : this(defaultMount, new MountTable()) { }

        private MountedFileSystem(IFileSystem defaultMount, MountTable table) { Default = defaultMount; _table = table; }

        /// <summary>
        /// A file system with another default mount that shares this one's named mounts: a mount or unmount on either
        /// is seen by both, so contexts holding the old one and contexts given the new one read the same
        /// <c>shipped:</c>. Hosts use it when they install a new platform (Unity's <c>UnityHostBootstrap.InstallHost</c>).
        /// </summary>
        /// <param name="defaultMount">The new file system for unprefixed paths and <c>persistent:</c>, or <c>null</c> for none.</param>
        public MountedFileSystem WithDefault(IFileSystem defaultMount) => new MountedFileSystem(defaultMount, _table);

        /// <summary>Whether <paramref name="other"/> has the same named mounts as this one (made with <see cref="WithDefault"/>).</summary>
        public bool SharesMountsWith(MountedFileSystem other) => other != null && ReferenceEquals(other._table, _table);

        /// <summary>The file system for unprefixed paths and <c>persistent:</c> (may be <c>null</c>).</summary>
        public IFileSystem Default { get; }

        /// <summary>
        /// Mounts (or replaces) <paramref name="fs"/> under <paramref name="name"/>. With
        /// <paramref name="readOnly"/> it is wrapped in a <see cref="ReadOnlyFileSystem"/> unless it already is one.
        /// <c>persistent</c> is the default mount and cannot be mounted here.
        /// </summary>
        public MountedFileSystem Mount(string name, IFileSystem fs, bool readOnly = false)
        {
            if (!DataLocation.IsValidMountName(name)) throw new ArgumentException($"'{name}' is not a valid mount name.", nameof(name));
            if (string.Equals(name, DataLocation.Persistent, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("'persistent' is the default mount; pass it to the MountedFileSystem constructor.", nameof(name));
            if (fs == null) throw new ArgumentNullException(nameof(fs));
            if (readOnly && !(fs is ReadOnlyFileSystem)) fs = new ReadOnlyFileSystem(fs);
            DataLocation.RegisterContentMount(name);
            lock (_table.Gate) _table.Mounts = new Dictionary<string, IFileSystem>(_table.Mounts, StringComparer.OrdinalIgnoreCase) { [name] = fs };
            return this;
        }

        public bool Unmount(string name)
        {
            lock (_table.Gate)
            {
                if (name == null || !_table.Mounts.ContainsKey(name)) return false;
                var next = new Dictionary<string, IFileSystem>(_table.Mounts, StringComparer.OrdinalIgnoreCase);
                next.Remove(name);
                _table.Mounts = next;
                return true;
            }
        }

        /// <summary>The file system mounted under <paramref name="name"/> (<c>persistent</c>: the default mount).</summary>
        public bool TryGetMount(string name, out IFileSystem fs)
        {
            if (string.Equals(name, DataLocation.Persistent, StringComparison.OrdinalIgnoreCase)) { fs = Default; return fs != null; }
            return _mounts.TryGetValue(name ?? "", out fs);
        }

        /// <summary>Mount names, including <c>persistent</c> when there is a default mount.</summary>
        public IReadOnlyCollection<string> Mounts
            => (Default != null ? new[] { DataLocation.Persistent } : Array.Empty<string>()).Concat(_mounts.Keys.OrderBy(k => k, StringComparer.Ordinal)).ToList();

        private (IFileSystem Fs, string Path, string Mount) Route(string location)
        {
            if (location == null) throw new ArgumentNullException(nameof(location));
            var mount = DataLocation.MountOf(location);
            if (mount != null)
            {
                bool persistent = mount == DataLocation.Persistent;
                if (persistent || _mounts.ContainsKey(mount) || mount == DataLocation.Shipped || mount == DataLocation.Memory)
                {
                    var path = DataLocation.Parse(location).Path;
                    if (persistent) return (NeedDefault(location), path.Length == 0 ? "." : path, null);
                    if (!_mounts.TryGetValue(mount, out var fs))
                        throw new CapabilityNotSupportedException("mount:" + mount, mount == DataLocation.Shipped
                            ? $"'{location}': shipped content is not mounted. Mount it first (Unity: await ShippedContent.MountAsync(); elsewhere: MountedFileSystem.Mount(\"shipped\", …))."
                            : $"'{location}': nothing is mounted as '{mount}'.");
                    return (fs, path, mount);
                }
                // Unknown prefix that is not mounted: treat it as an ordinary path (e.g. a file named "ab:c").
            }
            return (NeedDefault(location), location, null);
        }

        private IFileSystem NeedDefault(string location)
            => Default ?? throw new CapabilityNotSupportedException(PlatformRequirement.FileSystem,
                $"'{location}': this platform has no file system; only mounted locations (for example shipped:/…) are readable.");

        private static string In(string path) => path.Length == 0 ? "." : path;

        public bool Exists(string path) { var r = Route(path); return r.Fs.Exists(r.Mount == null ? r.Path : In(r.Path)); }
        public Stream OpenRead(string path) { var r = Route(path); return r.Fs.OpenRead(r.Mount == null ? r.Path : In(r.Path)); }
        public Stream OpenWrite(string path) { var r = Route(path); return r.Fs.OpenWrite(r.Mount == null ? r.Path : In(r.Path)); }
        public bool Delete(string path) { var r = Route(path); return r.Fs.Delete(r.Mount == null ? r.Path : In(r.Path)); }

        /// <summary>For the default mount, the inner file system's resolution; for named mounts, the canonical <c>mount:/path</c>.</summary>
        public string Resolve(string path)
        {
            var r = Route(path);
            return r.Mount == null ? r.Fs.Resolve(r.Path) : DataLocation.Format(r.Mount, r.Path);
        }

        /// <summary>Files in a directory; on a named mount the results are locations (<c>mount:/dir/file</c>) that open again here.</summary>
        public IEnumerable<string> List(string directory, string pattern = "*")
        {
            var r = Route(directory);
            if (r.Mount == null) return r.Fs.List(r.Path, pattern);
            return r.Fs.List(In(r.Path), pattern).Select(f => DataLocation.Format(r.Mount, ReadOnlyFileSystem.Join(r.Path, System.IO.Path.GetFileName(f)))).ToList();
        }

        public IEnumerable<string> ListDirectories(string directory)
        {
            var r = Route(directory);
            return r.Fs is IDirectoryListing d ? d.ListDirectories(r.Mount == null ? r.Path : In(r.Path)) : Enumerable.Empty<string>();
        }
    }
}
