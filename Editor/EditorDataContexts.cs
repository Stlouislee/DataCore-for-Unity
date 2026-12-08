using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.LiteDb;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using UnityEditor;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>The kinds of context the editor keeps open (<see cref="EditorDataContexts"/>).</summary>
    public enum EditorContextKind
    {
        /// <summary>A scratch context: data in memory, kept in <c>Library/DataCore</c>.</summary>
        Scratch,
        /// <summary>A DataProject folder opened for editing (the folder changes only when saved).</summary>
        Project,
        /// <summary>A storage file or folder (LiteDB file, <see cref="FileStorageProvider"/> folder), e.g. one pulled from a device.</summary>
        Storage
    }

    /// <summary>One context the editor keeps open.</summary>
    public sealed class EditorContextInfo
    {
        internal EditorContextInfo(string key, EditorContextKind kind, string name, string path) { Key = key; Kind = kind; Name = name; Path = path; }

        /// <summary>Stable id (survives reloads).</summary>
        public string Key { get; }
        public EditorContextKind Kind { get; }
        public string Name { get; }

        /// <summary>The project folder or storage path (null for scratch contexts).</summary>
        public string Path { get; }

        /// <summary>The open context (null if it could not be reopened; see the console).</summary>
        public DataContext Context { get; internal set; }
    }

    /// <summary>
    /// Contexts the editor works on that outlive domain reloads and editor restarts (DX K11): scratch contexts,
    /// project folders and storage files. Before a reload each one is snapshotted under <c>Library/DataCore/contexts</c>
    /// (scratch and project contexts as a deterministic DataProject, storage contexts as definitions — their data is
    /// already in the storage) and reopened after it. Nothing is written to the project folder or the storage
    /// file except by the context itself. The Studio uses this; scripts and tests can too.
    /// </summary>
    [InitializeOnLoad]
    public static class EditorDataContexts
    {
        private static readonly List<EditorContextInfo> _entries = new List<EditorContextInfo>();

        static EditorDataContexts()
        {
            EditorCredentialStore.Install();                    // restored sources find their secrets
            Restore();
            AssemblyReloadEvents.beforeAssemblyReload += Persist;
            EditorApplication.quitting += Persist;
        }

        /// <summary>Where the editor keeps its contexts between reloads.</summary>
        public static string Root => System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "..", "Library", "DataCore"));

        private static string IndexFile => System.IO.Path.Combine(Root, "contexts.json");
        private static string SnapshotDir => System.IO.Path.Combine(Root, "contexts");

        /// <summary>The contexts currently open (in the order they were opened).</summary>
        public static IReadOnlyList<DataContext> Open => _entries.Where(e => e.Context != null).Select(e => e.Context).ToList();

        public static IReadOnlyList<EditorContextInfo> Entries => _entries.ToList();

        public static EditorContextInfo InfoOf(DataContext context) => _entries.FirstOrDefault(e => ReferenceEquals(e.Context, context));

        public static EditorContextInfo Find(string key) => _entries.FirstOrDefault(e => e.Key == key);

        /// <summary>The scratch context of this name, created if there is none.</summary>
        public static DataContext OpenScratch(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A scratch context needs a name.", nameof(name));
            var e = _entries.FirstOrDefault(x => x.Kind == EditorContextKind.Scratch && x.Name == name && x.Context != null);
            if (e != null) return e.Context;
            return Add(EditorContextKind.Scratch, name, null, DataContext.Create(new DataContextOptions { Name = name }));
        }

        /// <summary>Opens a DataProject folder (or returns it if open). Changes stay in the editor until saved with the Project tool or <c>DataProject.Save</c>.</summary>
        public static DataContext OpenProject(string folder) => OpenProject(folder, out _);

        /// <summary>
        /// Opens a DataProject folder, returning what could not be restored. Its sources are registered without
        /// connecting (connect them with <c>context.Sources.ConnectAllAsync()</c> or the Studio's "Connect sources").
        /// </summary>
        public static DataContext OpenProject(string folder, out IReadOnlyList<string> problems)
        {
            problems = Array.Empty<string>();
            var full = System.IO.Path.GetFullPath(folder);
            var e = _entries.FirstOrDefault(x => x.Kind == EditorContextKind.Project && Same(x.Path, full) && x.Context != null);
            if (e != null) return e.Context;
            var name = "editor:" + System.IO.Path.GetFileName(full);
            var ctx = DataProject.Open(System.IO.Path.GetFileName(full), new ManagedFileSystem(System.IO.Path.GetDirectoryName(full)), new DataContextOptions { Name = name }, out problems);
            foreach (var p in problems) Debug.LogWarning($"[DataCore] {name}: {p}");
            return Add(EditorContextKind.Project, name, full, ctx);
        }

        /// <summary>Opens a storage: a LiteDB file, or a folder written by <see cref="FileStorageProvider"/>.</summary>
        public static DataContext OpenStorage(string liteDbFileOrFolder)
        {
            var full = System.IO.Path.GetFullPath(liteDbFileOrFolder);
            var e = _entries.FirstOrDefault(x => x.Kind == EditorContextKind.Storage && Same(x.Path, full) && x.Context != null);
            if (e != null) return e.Context;
            var name = "storage:" + System.IO.Path.GetFileName(full);
            return Add(EditorContextKind.Storage, name, full, CreateStorageContext(name, full));
        }

        /// <summary>Closes a context the editor opened and forgets it (a scratch context's data is discarded).</summary>
        public static bool Close(DataContext context)
        {
            var e = InfoOf(context);
            if (e == null) return false;
            _entries.Remove(e);
            try { context.Dispose(); } catch (Exception ex) { Debug.LogException(ex); }
            DeleteSnapshot(e.Key);
            WriteIndex();
            return true;
        }

        /// <summary>Writes the snapshots now (also done before every reload and when the editor quits).</summary>
        public static void Save()
        {
            foreach (var e in _entries.Where(x => x.Context != null))
            {
                try { Snapshot(e); }
                catch (Exception ex) { Debug.LogWarning($"[DataCore] editor context '{e.Name}' not snapshotted (the previous snapshot is kept): {ex.Message}"); }
            }
            WriteIndex();
        }

        private static DataContext Add(EditorContextKind kind, string name, string path, DataContext ctx)
        {
            var e = new EditorContextInfo(Guid.NewGuid().ToString("N"), kind, name, path) { Context = ctx };
            _entries.Add(e);
            WriteIndex();
            return ctx;
        }

        private static DataContext CreateStorageContext(string name, string full)
        {
            IStorageProvider storage = Directory.Exists(full)
                ? new FileStorageProvider(new ManagedFileSystem(System.IO.Path.GetDirectoryName(full)), System.IO.Path.GetFileName(full))
                : LiteDbStorageProvider.ForFile(full);
            return DataContext.Create(new DataContextOptions { Name = name, Storage = storage });
        }

        private static bool Same(string a, string b) => string.Equals(a?.Replace('\\', '/').TrimEnd('/'), b?.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        // ── Reload ─────────────────────────────────────────────────

        internal static void Persist()
        {
            Studio.EditorOperation.CancelAll();                    // operations still running would touch disposed contexts
            try { Save(); }
            catch (Exception ex) { Debug.LogException(ex); }
            foreach (var e in _entries)
            {
                try { e.Context?.Dispose(); }                      // releases storage files before the domain goes
                catch (Exception ex) { Debug.LogException(ex); }
                e.Context = null;
            }
        }

        /// <summary>Writes the snapshot next to the old one and swaps it in only when complete, so a failed save keeps the previous snapshot.</summary>
        private static void Snapshot(EditorContextInfo e)
        {
            Directory.CreateDirectory(SnapshotDir);
            if (e.Kind == EditorContextKind.Storage)
            {
                var defs = DataDefinitions.Capture(e.Context);
                foreach (var w in defs.Warnings) Debug.LogWarning($"[DataCore] {e.Name}: not kept: {w}");
                var file = System.IO.Path.Combine(SnapshotDir, e.Key + ".definitions.json");
                File.WriteAllText(file + ".tmp", defs.ToJson(e.Context.Types).ToJson(true));
                if (File.Exists(file)) File.Delete(file);
                File.Move(file + ".tmp", file);
                return;
            }
            var tmp = e.Key + ".dcproject.tmp";
            var tmpDir = System.IO.Path.Combine(SnapshotDir, tmp);
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
            foreach (var w in DataProject.Save(e.Context, tmp, e.Name, new ManagedFileSystem(SnapshotDir), new ProjectSaveOptions { Deterministic = true }))
                Debug.LogWarning($"[DataCore] {e.Name}: not kept: {w}");
            var dir = System.IO.Path.Combine(SnapshotDir, e.Key + ".dcproject");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            // A folder written a moment ago can be briefly locked on Windows (antivirus, indexer): retry the swap a few times.
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Move(tmpDir, dir); return; }
                catch (Exception ex) when ((ex is UnauthorizedAccessException || ex is IOException) && attempt < 4) { System.Threading.Thread.Sleep(50 * (attempt + 1)); }
            }
        }

        private static void DeleteSnapshot(string key)
        {
            var dir = System.IO.Path.Combine(SnapshotDir, key + ".dcproject");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            var defs = System.IO.Path.Combine(SnapshotDir, key + ".definitions.json");
            if (File.Exists(defs)) File.Delete(defs);
        }

        private static void WriteIndex()
        {
            Directory.CreateDirectory(Root);
            var list = JsonNode.Array(_entries.Select(e => JsonNode.Object().Set("key", e.Key).Set("kind", e.Kind.ToString()).Set("name", e.Name).SetIf("path", e.Path)));
            File.WriteAllText(IndexFile, list.ToJson(true));
        }

        internal static void Restore()
        {
            _entries.Clear();
            if (!File.Exists(IndexFile)) return;
            JsonNode list;
            try { list = JsonNode.Parse(File.ReadAllText(IndexFile)); }
            catch (Exception ex) { Debug.LogWarning("[DataCore] editor contexts not restored: " + ex.Message); return; }
            foreach (var n in list.Items)
            {
                var e = new EditorContextInfo(n.Required("key").AsString(), (EditorContextKind)Enum.Parse(typeof(EditorContextKind), n.Required("kind").AsString()),
                    n.Required("name").AsString(), n.GetString("path"));
                try { e.Context = Reopen(e); _entries.Add(e); }
                catch (Exception ex)
                {
                    // Reported once: the entry is dropped (its snapshot stays in Library/DataCore/contexts for recovery).
                    Debug.LogWarning($"[DataCore] editor context '{e.Name}' could not be reopened and was closed: {ex.Message}");
                }
            }
            WriteIndex();
        }

        private static DataContext Reopen(EditorContextInfo e)
        {
            // Never connects a source (no network, files or credentials on a reload); "Connect sources" in the Studio does.
            if (e.Kind == EditorContextKind.Storage)
            {
                var ctx = CreateStorageContext(e.Name, e.Path);
                try
                {
                    var defs = System.IO.Path.Combine(SnapshotDir, e.Key + ".definitions.json");
                    if (File.Exists(defs))
                    {
                        var apply = DataDefinitions.Parse(File.ReadAllText(defs), ctx.Types).ApplyAsync(ctx, connectSources: false);
                        // Detached: no source connects, so this completes synchronously (nothing awaits the network).
                        if (!apply.IsCompleted) throw new InvalidOperationException("restoring definitions did not complete synchronously.");
                        foreach (var p in apply.Result) Debug.LogWarning($"[DataCore] {e.Name}: {p}");
                    }
                    return ctx;
                }
                catch { ctx.Dispose(); throw; }
            }
            var snapshot = System.IO.Path.Combine(SnapshotDir, e.Key + ".dcproject");
            IReadOnlyList<string> problems;
            DataContext back;
            if (!Directory.Exists(snapshot))
            {
                if (e.Kind == EditorContextKind.Project && e.Path != null && Directory.Exists(e.Path))
                    back = DataProject.Open(System.IO.Path.GetFileName(e.Path), new ManagedFileSystem(System.IO.Path.GetDirectoryName(e.Path)), new DataContextOptions { Name = e.Name }, out problems);
                else return DataContext.Create(new DataContextOptions { Name = e.Name });
            }
            else back = DataProject.Open(e.Key + ".dcproject", new ManagedFileSystem(SnapshotDir), new DataContextOptions { Name = e.Name }, out problems);
            foreach (var p in problems) Debug.LogWarning($"[DataCore] {e.Name}: {p}");
            return back;
        }
    }
}
