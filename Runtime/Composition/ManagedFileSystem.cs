using System;
using System.Collections.Generic;
using System.IO;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore
{
    /// <summary>
    /// <see cref="IFileSystem"/> over <c>System.IO</c>, for hosts with a real file system
    /// (desktop, mobile app sandboxes, servers). Relative paths resolve against <see cref="Root"/>.
    /// A <see cref="Confined"/> file system resolves only paths inside <see cref="Root"/> (the final check behind
    /// read-only and content mounts): anything that resolves elsewhere throws <see cref="Security.AccessDeniedException"/>.
    /// </summary>
    public sealed class ManagedFileSystem : IFileSystem, IDirectoryListing
    {
        private static readonly StringComparison PathComparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public ManagedFileSystem(string root = null, bool confined = false)
        {
            Root = Path.GetFullPath(root ?? DataCoreHost.PersistentDataPath);
            Confined = confined;
        }

        public string Root { get; }

        /// <summary>When true, absolute paths and paths resolving outside <see cref="Root"/> are refused.</summary>
        public bool Confined { get; }

        public string Resolve(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A path is required.", nameof(path));
            var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Root, path));
            if (Confined && !IsInside(full))
                throw new Security.AccessDeniedException($"'{path}' resolves outside '{Root}'.");
            return full;
        }

        /// <summary>Whether a full path is <see cref="Root"/> or below it.</summary>
        public bool IsInside(string fullPath)
        {
            var root = Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root, PathComparison)
                || fullPath.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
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
            if (!Directory.Exists(full)) return Array.Empty<string>();
            // Symbolic links and junctions are not followed: they can leave the root or loop.
            return Array.ConvertAll(Array.FindAll(Directory.GetDirectories(full), d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0), d => Path.GetFileName(d));
        }
    }
}
