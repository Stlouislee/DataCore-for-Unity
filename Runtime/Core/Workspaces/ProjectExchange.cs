using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>
    /// A file system in memory (SPEC §17: platforms without System.IO, tests, exchanging projects). Paths
    /// use <c>/</c>; a file being written is invisible until its stream is disposed, and only one writer
    /// may hold a file (as on disk, so storage locks behave the same).
    /// </summary>
    public sealed class InMemoryFileSystem : IFileSystem, IDirectoryListing
    {
        private readonly Dictionary<string, byte[]> _files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly HashSet<string> _writing = new HashSet<string>(StringComparer.Ordinal);

        public IReadOnlyCollection<string> Files { get { lock (_files) return _files.Keys.ToList(); } }

        public string Resolve(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A path is required.", nameof(path));
            var parts = new List<string>();
            foreach (var p in path.Replace('\\', '/').Split('/'))
            {
                if (p.Length == 0 || p == ".") continue;
                if (p == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
                parts.Add(p);
            }
            return string.Join("/", parts);
        }

        public bool Exists(string path) { lock (_files) return _files.ContainsKey(Resolve(path)); }

        public Stream OpenRead(string path)
        {
            lock (_files)
                return _files.TryGetValue(Resolve(path), out var b) ? new MemoryStream(b, writable: false) : throw new FileNotFoundException("No such file.", path);
        }

        public Stream OpenWrite(string path)
        {
            var key = Resolve(path);
            lock (_files) if (!_writing.Add(key)) throw new IOException($"'{key}' is open for writing.");
            return new Writer(this, key);
        }

        public bool Delete(string path) { lock (_files) return _files.Remove(Resolve(path)); }

        public IEnumerable<string> List(string directory, string pattern = "*")
        {
            var dir = Resolve(directory);
            var re = new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase);
            lock (_files)
                return _files.Keys.Where(f => (f.LastIndexOf('/') < 0 ? "" : f.Substring(0, f.LastIndexOf('/'))) == dir && re.IsMatch(f.Substring(f.LastIndexOf('/') + 1))).ToList();
        }

        public IEnumerable<string> ListDirectories(string directory)
        {
            var dir = Resolve(string.IsNullOrWhiteSpace(directory) ? "." : directory);
            var prefix = dir.Length == 0 ? "" : dir + "/";
            lock (_files)
                return _files.Keys.Where(f => f.StartsWith(prefix, StringComparison.Ordinal) && f.IndexOf('/', prefix.Length) > 0)
                    .Select(f => f.Substring(prefix.Length, f.IndexOf('/', prefix.Length) - prefix.Length)).Distinct(StringComparer.Ordinal).ToList();
        }

        public void Write(string path, byte[] content) { using (var s = OpenWrite(path)) s.Write(content, 0, content.Length); }

        /// <summary>Stores <paramref name="content"/> as the file without copying it; the caller must not change the array afterwards.</summary>
        internal void Adopt(string path, byte[] content)
        {
            var key = Resolve(path);
            lock (_files) _files[key] = content ?? throw new ArgumentNullException(nameof(content));
        }

        private sealed class Writer : MemoryStream
        {
            private readonly InMemoryFileSystem _fs; private readonly string _key; private bool _done;
            public Writer(InMemoryFileSystem fs, string key) { _fs = fs; _key = key; }
            protected override void Dispose(bool disposing)
            {
                if (!_done)
                {
                    _done = true;
                    lock (_fs._files) { _fs._files[_key] = ToArray(); _fs._writing.Remove(_key); }
                }
                base.Dispose(disposing);
            }
        }
    }

    /// <summary>Moving projects between devices and platforms as one file (SPEC §12.3, §24-12 跨设备项目).</summary>
    public static class ProjectExchange
    {
        /// <summary>Saves a project off the calling thread where the platform has threads (SPEC §18: I/O 均有异步版本).</summary>
        public static Task SaveAsync(DataContext context, string path, string name = null, IFileSystem fileSystem = null, CancellationToken ct = default)
            => context.Platform.Scheduler.Run(() => { DataProject.Save(context, path, name, fileSystem); return true; }, ct);

        /// <summary>Opens a project off the calling thread; like <see cref="DataProject.Open(string, IFileSystem, DataContextOptions)"/> it throws <see cref="ProjectRestoreException"/> if parts cannot be restored, and connects no source.</summary>
        public static Task<DataContext> OpenAsync(string path, IFileSystem fileSystem = null, DataContextOptions options = null, CancellationToken ct = default)
            => (options?.Platform?.Scheduler ?? DefaultScheduler.Instance).Run(() => DataProject.Open(path, fileSystem, options), ct);

        public static Task<byte[]> PackAsync(DataContext context, string name = null, CancellationToken ct = default)
            => context.Platform.Scheduler.Run(() => Pack(context, name), ct);

        public static Task<DataContext> UnpackAsync(byte[] archive, DataContextOptions options = null, CancellationToken ct = default)
            => (options?.Platform?.Scheduler ?? DefaultScheduler.Instance).Run(() => Unpack(archive, options), ct);

        /// <summary>The project of a context as a zip archive (the same files <see cref="DataProject.Save"/> writes).</summary>
        public static byte[] Pack(DataContext context, string name = null) => Pack(context, name, null);

        /// <summary>
        /// The project of a context as a zip archive, saved with <paramref name="options"/> (e.g. a deterministic
        /// subset to ship). Deterministic archives also carry fixed entry times, so equal content gives equal bytes.
        /// </summary>
        public static byte[] Pack(DataContext context, string name, ProjectSaveOptions options)
        {
            var fs = new InMemoryFileSystem();
            DataProject.Save(context, "project", name, fs, options);
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                    foreach (var f in fs.Files.Where(f => f.StartsWith("project/", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal))
                    {
                        var entry = zip.CreateEntry(f.Substring("project/".Length), CompressionLevel.Optimal);
                        if (options?.Deterministic == true) entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                        using (var w = entry.Open()) using (var r = fs.OpenRead(f)) r.CopyTo(w);
                    }
                return ms.ToArray();
            }
        }

        /// <summary>Largest total size an archive may expand to (protects against zip bombs). Default 2 GB.</summary>
        public static long MaxUnpackedBytes { get; set; } = 2L * 1024 * 1024 * 1024;

        /// <summary>
        /// Opens a packed project into a new context. Its sources are registered without connecting (see
        /// <see cref="DataProject.Open(string, IFileSystem, DataContextOptions, out IReadOnlyList{string}, Func{string, Connectivity.IDataConnector})"/>);
        /// throws <see cref="ProjectRestoreException"/> if parts cannot be restored — use the overload with <c>problems</c> to open it anyway.
        /// </summary>
        public static DataContext Unpack(byte[] archive, DataContextOptions options = null)
        {
            var ctx = Unpack(archive, options, out var problems);
            if (problems.Count == 0) return ctx;
            ctx.Dispose();
            throw new ProjectRestoreException("archive", problems);
        }

        /// <summary>Opens a packed project, reporting what could not be restored instead of throwing.</summary>
        public static DataContext Unpack(byte[] archive, DataContextOptions options, out IReadOnlyList<string> problems)
        {
            var fs = new InMemoryFileSystem();
            long total = 0;
            using (var zip = new ZipArchive(new MemoryStream(archive ?? throw new ArgumentNullException(nameof(archive))), ZipArchiveMode.Read))
                foreach (var e in zip.Entries.Where(e => e.Length > 0 || !e.FullName.EndsWith("/", StringComparison.Ordinal)))
                {
                    var path = fs.Resolve("project/" + e.FullName);
                    if (!path.StartsWith("project/", StringComparison.Ordinal)) throw new InvalidDataException($"Entry '{e.FullName}' points outside the project.");
                    using (var r = e.Open()) using (var w = fs.OpenWrite(path))
                    {
                        var buf = new byte[81920]; int n;
                        while ((n = r.Read(buf, 0, buf.Length)) > 0)
                        {
                            if ((total += n) > MaxUnpackedBytes) throw new InvalidDataException($"The archive expands beyond {MaxUnpackedBytes} bytes.");
                            w.Write(buf, 0, n);
                        }
                    }
                }
            return DataProject.Open("project", fs, options, out problems);
        }
    }
}
