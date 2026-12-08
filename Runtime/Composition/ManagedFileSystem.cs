using System;
using System.Collections.Generic;
using System.IO;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore
{
    /// <summary>
    /// <see cref="IFileSystem"/> over <c>System.IO</c>, for hosts with a real file system
    /// (desktop, mobile app sandboxes, servers). Relative paths resolve against <see cref="Root"/>.
    /// </summary>
    public sealed class ManagedFileSystem : IFileSystem, IDirectoryListing
    {
        public ManagedFileSystem(string root = null)
        {
            Root = Path.GetFullPath(root ?? DataCoreHost.PersistentDataPath);
        }

        public string Root { get; }

        public string Resolve(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A path is required.", nameof(path));
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Root, path));
        }

        public bool Exists(string path) => File.Exists(Resolve(path));

        public Stream OpenRead(string path) => File.OpenRead(Resolve(path));

        public Stream OpenWrite(string path)
        {
            var full = Resolve(path);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            return new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
        }

        public bool Delete(string path)
        {
            var full = Resolve(path);
            if (!File.Exists(full)) return false;
            File.Delete(full);
            return true;
        }

        public IEnumerable<string> List(string directory, string pattern = "*")
        {
            var full = Resolve(directory);
            return Directory.Exists(full) ? Directory.GetFiles(full, pattern) : Array.Empty<string>();
        }

        public IEnumerable<string> ListDirectories(string directory)
        {
            var full = Resolve(directory);
            return Directory.Exists(full) ? Array.ConvertAll(Directory.GetDirectories(full), d => Path.GetFileName(d)) : Array.Empty<string>();
        }
    }
}
