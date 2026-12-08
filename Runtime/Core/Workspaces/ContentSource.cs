using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>What a <see cref="ContentSource"/> holds.</summary>
    public enum ContentKind
    {
        /// <summary>A project folder (<c>.dcproject</c>): datasets with their data, queries, views, connections.</summary>
        Project,
        /// <summary>A packed project (<c>.dcpack</c>, see <see cref="ProjectExchange.Pack(DataContext, string, ProjectSaveOptions)"/>).</summary>
        Archive,
        /// <summary>A definitions document (<see cref="DataDefinitions"/>): schemas, queries, views, connections; no rows.</summary>
        Definitions,
        /// <summary>One data file (CSV, JSON, JSONL, GeoJSON, GraphML, Excel, Parquet …) read into one dataset.</summary>
        File
    }

    /// <summary>
    /// A piece of content that <see cref="DataSeed.ApplyAsync"/> can load into an existing context (DX K4): a project
    /// folder, a <c>.dcpack</c> archive, a definitions document or a single data file, from any
    /// <see cref="IFileSystem"/> — or, when no file system is given, from a location such as <c>shipped:world.dcpack</c>
    /// on the context's platform file system (resolved when the seed is applied).
    /// <para>
    /// Loading never connects a source and never uses a credential: projects and archives are opened with their
    /// sources detached (see <see cref="DataProject.Open(string, IFileSystem, DataContextOptions, out IReadOnlyList{string}, Func{string, IDataConnector})"/>).
    /// </para>
    /// </summary>
    public sealed class ContentSource
    {
        private byte[] _bytes;
        private string _text;

        private ContentSource(ContentKind kind, string name, IFileSystem fs, string path)
        {
            Kind = kind; FileSystem = fs; Path = path;
            Name = CheckName(name);
        }

        public ContentKind Kind { get; }

        /// <summary>
        /// The name seed records are kept under (<see cref="DataSeed.Recorded"/>). Defaults to the file or folder name
        /// without its extension, so the same content keeps its name across versions and directories; change it with <see cref="Named"/>.
        /// </summary>
        public string Name { get; private set; }

        /// <summary>Where the content is read from; <c>null</c>: the context's platform file system (locations such as <c>shipped:…</c> work there).</summary>
        public IFileSystem FileSystem { get; }

        /// <summary>The path or location on <see cref="FileSystem"/>; <c>null</c> for content given in memory.</summary>
        public string Path { get; }

        /// <summary>For <see cref="ContentKind.File"/>: the dataset the file becomes.</summary>
        public string Dataset { get; private set; }

        /// <summary>For <see cref="ContentKind.File"/>: key fields (rows of later seeds are matched by them; without a key, by position).</summary>
        public IReadOnlyList<string> Key { get; private set; }

        /// <summary>For <see cref="ContentKind.File"/>: how the file is read (encoding, delimiter, header, schema …).</summary>
        public FormatOptions Format { get; private set; }

        /// <summary>A project folder (<c>world.dcproject</c>) on <paramref name="fs"/> (<c>null</c>: the platform file system).</summary>
        public static ContentSource Project(IFileSystem fs, string path)
            => new ContentSource(ContentKind.Project, NameOf(path, ".dcproject"), fs, Required(path));

        /// <summary>A project folder at a location on the context's platform file system.</summary>
        public static ContentSource Project(string location) => Project(null, location);

        /// <summary>A <c>.dcpack</c> archive on <paramref name="fs"/> (<c>null</c>: the platform file system).</summary>
        public static ContentSource Archive(IFileSystem fs, string path)
            => new ContentSource(ContentKind.Archive, NameOf(path, null), fs, Required(path));

        /// <summary>A <c>.dcpack</c> archive at a location on the context's platform file system, e.g. <c>shipped:world.dcpack</c>.</summary>
        public static ContentSource Archive(string location) => Archive((IFileSystem)null, location);

        /// <summary>A <c>.dcpack</c> archive in memory.</summary>
        public static ContentSource Archive(byte[] dcpack, string name = "archive")
            => new ContentSource(ContentKind.Archive, name, null, null) { _bytes = dcpack ?? throw new ArgumentNullException(nameof(dcpack)) };

        /// <summary>A definitions document (JSON text, as <see cref="DataDefinitions.ToJson"/> writes it).</summary>
        public static ContentSource Definitions(string json, string name = "definitions")
            => new ContentSource(ContentKind.Definitions, name, null, null) { _text = json ?? throw new ArgumentNullException(nameof(json)) };

        /// <summary>A definitions file on <paramref name="fs"/> (<c>null</c>: the platform file system).</summary>
        public static ContentSource Definitions(IFileSystem fs, string path)
            => new ContentSource(ContentKind.Definitions, NameOf(path, null), fs, Required(path));

        /// <summary>
        /// One data file read into <paramref name="dataset"/> (format from the extension). With <paramref name="key"/>
        /// the dataset gets that primary key, so a later seed's rows are matched to the user's by key.
        /// </summary>
        public static ContentSource File(IFileSystem fs, string path, string dataset, FormatOptions format = null, IReadOnlyList<string> key = null)
        {
            if (string.IsNullOrWhiteSpace(dataset)) throw new ArgumentException("A dataset name is required.", nameof(dataset));
            return new ContentSource(ContentKind.File, NameOf(path, null), fs, Required(path)) { Dataset = dataset, Format = format, Key = key?.ToList() };
        }

        /// <summary>One data file at a location on the context's platform file system.</summary>
        public static ContentSource File(string location, string dataset, FormatOptions format = null, IReadOnlyList<string> key = null)
            => File(null, location, dataset, format, key);

        /// <summary>
        /// The kind from the path: <c>.dcpack</c> is an archive, a folder with a project <c>manifest.json</c> a project,
        /// a JSON file whose <c>format</c> is <c>datacore-definitions</c> a definitions file; anything else a data file
        /// read into <paramref name="dataset"/> (default: the file name without extension).
        /// </summary>
        public static ContentSource Detect(IFileSystem fs, string path, string dataset = null, IReadOnlyList<string> key = null)
        {
            Required(path);
            if (path.EndsWith(".dcpack", StringComparison.OrdinalIgnoreCase)) return Archive(fs, path);
            if (path.EndsWith(".dcproject", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/", StringComparison.Ordinal)) return Project(fs, path.TrimEnd('/'));
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && fs != null && fs.Exists(path))
            {
                try
                {
                    var n = JsonNode.Parse(ReadText(fs, path));
                    if (n.Kind == JsonKind.Object && n.GetString("format") == "datacore-definitions") return Definitions(fs, path);
                }
                catch (FormatException) { }
            }
            if (fs != null && !fs.Exists(path) && fs.Exists(path.TrimEnd('/') + "/manifest.json")) return Project(fs, path);
            return File(fs, path, dataset ?? NameOf(path, null), key: key);
        }

        /// <summary>The same content under another <see cref="Name"/>.</summary>
        public ContentSource Named(string name)
        {
            var c = (ContentSource)MemberwiseClone();
            c.Name = CheckName(name);
            return c;
        }

        /// <summary>
        /// A SHA-256 over the content's bytes (all files of a project folder; the file's bytes plus the dataset, key and
        /// format options for a data file): <c>sha256:</c> and 64 hex digits. A seed whose fingerprint did not change is
        /// not applied again. Reads the content; <paramref name="context"/> resolves locations when no file system was given.
        /// </summary>
        public string GetFingerprint(DataContext context = null) => Read(ResolveFileSystem(context)).Fingerprint;

        public override string ToString() => $"{Kind} '{Name}'" + (Path != null ? $" ({Path})" : "");

        // ── reading and loading (internal) ─────────────────────────

        internal IFileSystem ResolveFileSystem(DataContext context)
        {
            if (FileSystem != null || Path == null) return FileSystem;
            var platform = context?.Platform ?? DataPlatform.Current;
            return DataLocation.RequireResolvable(DataPlatform.RequireFileSystem(platform), Path);
        }

        internal sealed class Input
        {
            public string Fingerprint;
            public byte[] Bytes;
            public string Text;
        }

        /// <summary>Reads the bytes once (they are hashed and then parsed).</summary>
        internal Input Read(IFileSystem fs)
        {
            switch (Kind)
            {
                case ContentKind.Archive:
                    {
                        var b = _bytes ?? ReadBytes(fs, Path);
                        var files = new List<(string, Func<byte[]>)>();
                        using (var zip = new System.IO.Compression.ZipArchive(new MemoryStream(b, writable: false), System.IO.Compression.ZipArchiveMode.Read))
                            foreach (var e in zip.Entries.Where(e => !e.FullName.EndsWith("/", StringComparison.Ordinal)))
                            {
                                byte[] content;
                                using (var r = e.Open()) using (var ms = new MemoryStream()) { r.CopyTo(ms); content = ms.ToArray(); }
                                files.Add((e.FullName, () => content));
                            }
                        return new Input { Bytes = b, Fingerprint = ProjectFingerprint(files) };
                    }
                case ContentKind.Definitions:
                    {
                        var t = _text ?? ReadText(fs, Path);
                        return new Input { Text = t, Fingerprint = Sha(Encoding.UTF8.GetBytes(t)) };
                    }
                case ContentKind.File:
                    {
                        var b = ReadBytes(fs, Path);
                        var f = Format ?? new FormatOptions();
                        var extra = $"|{Dataset}|{string.Join(",", Key ?? Array.Empty<string>())}|{f.Encoding}|{f.Delimiter}|{f.HasHeader}|{f.Sheet}|{f.InferRows}|{string.Join(",", f.NullValues ?? Array.Empty<string>())}|{f.Schema?.ToJson().ToJson()}";
                        return new Input { Bytes = b, Fingerprint = Sha(Concat(b, Encoding.UTF8.GetBytes(extra))) };
                    }
                default:
                    {
                        if (!fs.Exists(DataProject.Combine(Path, "manifest.json"))) throw new ResourceNotFoundException("data project", Path);
                        // Every file of the folder, the project manifest included (Build leaves it out).
                        var listing = ContentManifest.Build(fs, Path, "seed").Files;
                        var files = listing.Select(e => (e.Path, (Func<byte[]>)(() => ReadBytes(fs, DataProject.Combine(Path, e.Path))))).ToList();
                        files.Add(("manifest.json", () => ReadBytes(fs, DataProject.Combine(Path, "manifest.json"))));
                        return new Input { Fingerprint = ProjectFingerprint(files, listing.ToDictionary(e => e.Path, e => "sha256:" + e.Sha256, StringComparer.Ordinal)) };
                    }
            }
        }

        /// <summary>
        /// Opens the content in a scratch context (memory only, the target's platform and types, sources detached) and
        /// takes its datasets (names starting with <c>_</c> are internal and left out) and its other definitions.
        /// </summary>
        internal LoadedContent Load(DataContext target, IFileSystem fs, Input input, Func<string, IDataConnector> connectors)
        {
            var options = new DataContextOptions { Name = "seed:" + Name, Storage = new EphemeralStorageProvider(), Platform = target.Platform };
            foreach (var p in target.Extensions.For(ExtensionPoints.DataType).Select(e => e.Instance).OfType<IDataTypeProvider>()) options.TypeProviders.Add(p);
            var loaded = new LoadedContent();
            IReadOnlyList<string> problems = Array.Empty<string>();
            switch (Kind)
            {
                case ContentKind.Project:
                    loaded.Scratch = DataProject.Open(Path, fs, options, out problems, connectors);
                    break;
                case ContentKind.Archive:
                    loaded.Scratch = ProjectExchange.Unpack(input.Bytes, options, out problems);
                    break;
                case ContentKind.Definitions:
                    {
                        loaded.Scratch = DataContext.Create(options);
                        var defs = DataDefinitions.Parse(input.Text, loaded.Scratch.Types);
                        var shapes = new DataDefinitions();
                        foreach (var kv in defs.Tables) shapes.Tables[kv.Key] = kv.Value;
                        foreach (var kv in defs.Graphs) shapes.Graphs[kv.Key] = kv.Value;
                        shapes.ApplyAsync(loaded.Scratch, connectSources: false).GetAwaiter().GetResult();   // no connections: completes synchronously
                        loaded.SchemaOnly = true;
                        defs.Tables.Clear(); defs.Graphs.Clear();
                        loaded.Definitions = defs;
                        break;
                    }
                case ContentKind.File:
                    loaded.Scratch = DataContext.Create(options);
                    ReadFile(loaded.Scratch, input.Bytes);
                    loaded.Definitions = new DataDefinitions();
                    break;
            }
            loaded.Problems.AddRange(problems);
            if (loaded.Definitions == null)
            {
                // Queries, views and connections of a project; its datasets come with their data below.
                var defs = DataDefinitions.Capture(loaded.Scratch);
                defs.Tables.Clear(); defs.Graphs.Clear();
                loaded.Definitions = defs;
            }
            loaded.States = DatasetState.CaptureAll(loaded.Scratch, d => !DatasetNames.IsHidden(d.Name)).Values
                .OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
            return loaded;
        }

        private void ReadFile(DataContext scratch, byte[] bytes)
        {
            var format = scratch.Formats.ForPath(Path);
            FormatResult r;
            using (var s = new MemoryStream(bytes, writable: false)) r = format.Read(s, Format ?? new FormatOptions());
            if (r.IsGraph)
            {
                var eb = Schema.Builder();
                foreach (var f in r.EdgeSchema.Fields.Skip(2)) eb.Add(f);
                var g = scratch.Datasets.CreateGraph(Dataset, r.Schema, eb.Build(), $"Seeded from '{Path}'");
                var nodeFields = r.Schema.Fields.Skip(1).ToList();
                g.AddNodes(r.Rows.Select(n => ((object)n[0], (IDictionary<string, object>)nodeFields.Select((f, i) => (f.Name, n[i + 1])).Where(x => x.Item2 != null).ToDictionary(x => x.Name, x => x.Item2))));
                var edgeFields = r.EdgeSchema.Fields.Skip(2).ToList();
                g.AddEdges(r.Edges.Select(e => ((object)e[0], (object)e[1], (string)null, (IDictionary<string, object>)edgeFields.Select((f, i) => (f.Name, e[i + 2])).Where(x => x.Item2 != null).ToDictionary(x => x.Name, x => x.Item2))));
                return;
            }
            var b = Schema.Builder();
            foreach (var f in r.Schema.Fields) b.Add(Key != null && Key.Contains(f.Name) ? new Field(f.Name, f.Type, false) : f);
            if (Key != null && Key.Count > 0)
            {
                var missing = Key.FirstOrDefault(k => !r.Schema.Contains(k));
                if (missing != null) throw new FormatException($"'{Path}' has no key field '{missing}'.");
                b.PrimaryKey(Key.ToArray());
            }
            var t = scratch.Datasets.CreateTable(Dataset, b.Build(), $"Seeded from '{Path}'");
            var fields = r.Schema.Fields;
            t.InsertMany(r.Rows.Select(row => (IDictionary<string, object>)fields.Select((f, i) => (f.Name, row[i])).ToDictionary(x => x.Name, x => x.Item2)));
        }

        /// <summary>
        /// A project's content fingerprint: every file except what changes on each save without changing the content
        /// (the manifest's save time, project name and DataCore version, lineage, workspace histories). So a project or pack saved
        /// again from the same data has the same fingerprint even when not saved deterministically. Dataset and workspace
        /// ids (random per context) are replaced by their names, so a CI run that builds the same data again matches too.
        /// </summary>
        private static string ProjectFingerprint(IEnumerable<(string Path, Func<byte[]> Read)> files, IReadOnlyDictionary<string, string> knownHashes = null)
        {
            var list = files.Select(f => (Path: f.Path.Replace('\\', '/'), f.Read)).ToList();
            var ids = new List<(string Id, string Name)>();
            var manifest = list.FirstOrDefault(f => f.Path == "manifest.json");
            if (manifest.Read != null)
            {
                try
                {
                    var n = JsonNode.Parse(new StreamReader(new MemoryStream(manifest.Read()), Encoding.UTF8, true).ReadToEnd());
                    foreach (var group in new[] { ("datasets", "@dataset:"), ("workspaces", "@workspace:") })
                        foreach (var e in n[group.Item1]?.Items ?? Array.Empty<JsonNode>())
                            if (e.GetString("id") is string id && id.Length >= 8 && e.GetString("name") is string nm) ids.Add((id, group.Item2 + nm));
                }
                catch (FormatException) { }
            }
            string Ids(string text) { foreach (var (id, nm) in ids) text = text.Replace(id, nm); return text; }
            var lines = new List<string>();
            foreach (var (path, read) in list)
            {
                if (path.StartsWith("lineage/", StringComparison.Ordinal)) continue;
                var p = Ids(path);
                string hash;
                if (path == "manifest.json") hash = Sha(Encoding.UTF8.GetBytes(Ids(Encoding.UTF8.GetString(Normalized(read(), "saved", "deterministic", "datacore_version", "name")))));
                else if (path.EndsWith("/workspace.json", StringComparison.Ordinal)) hash = Sha(Encoding.UTF8.GetBytes(Ids(Encoding.UTF8.GetString(Normalized(read(), "history")))));
                else if (ids.Count > 0 && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    hash = Sha(Encoding.UTF8.GetBytes(Ids(new StreamReader(new MemoryStream(read()), Encoding.UTF8, true).ReadToEnd())));
                else hash = knownHashes != null && knownHashes.TryGetValue(path, out var h) ? h : Sha(read());
                lines.Add(p + " " + hash);
            }
            lines.Sort(StringComparer.Ordinal);
            return Sha(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
        }

        private static byte[] Normalized(byte[] json, params string[] volatileMembers)
        {
            JsonNode n;
            try { n = JsonNode.Parse(new StreamReader(new MemoryStream(json), Encoding.UTF8, true).ReadToEnd()); } catch (FormatException) { return json; }
            if (n.Kind != JsonKind.Object) return json;
            var o = JsonNode.Object();
            foreach (var m in n.Members) if (!volatileMembers.Contains(m.Key)) o.Set(m.Key, m.Value);
            return Encoding.UTF8.GetBytes(o.ToJson());
        }

        /// <summary>Source names key seed records and merge bases (<c>_datacore_seed/{source}/{dataset}</c>), so they cannot contain a slash.</summary>
        private static string CheckName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A content source needs a name.", nameof(name));
            if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0) throw new ArgumentException($"A content source name cannot contain '/' or '\\' ('{name}').", nameof(name));
            return name;
        }

        private static string Required(string path) => string.IsNullOrWhiteSpace(path) ? throw new ArgumentException("A path is required.", nameof(path)) : path;

        private static string NameOf(string path, string strip)
        {
            Required(path);
            var p = path.Replace('\\', '/').TrimEnd('/');
            int colon = p.IndexOf(':');
            if (colon >= 0 && p.IndexOf('/') > colon || colon >= 0 && p.IndexOf('/') < 0) p = p.Substring(colon + 1);   // shipped:world.dcpack
            var name = p.Substring(p.LastIndexOf('/') + 1);
            if (strip != null && name.EndsWith(strip, StringComparison.OrdinalIgnoreCase)) return name.Substring(0, name.Length - strip.Length);
            int dot = name.LastIndexOf('.');
            name = dot > 0 ? name.Substring(0, dot) : name;
            return name.Length > 0 ? name : "content";
        }

        private static byte[] ReadBytes(IFileSystem fs, string path)
        {
            if (fs == null) throw new InvalidOperationException("No file system to read '" + path + "' from.");
            if (!fs.Exists(path)) throw new ResourceNotFoundException("file", path);
            using (var s = fs.OpenRead(path)) using (var ms = new MemoryStream()) { s.CopyTo(ms); return ms.ToArray(); }
        }

        private static string ReadText(IFileSystem fs, string path)
        {
            var b = ReadBytes(fs, path);
            return new StreamReader(new MemoryStream(b), Encoding.UTF8, detectEncodingFromByteOrderMarks: true).ReadToEnd();
        }

        private static byte[] Concat(byte[] a, byte[] b) { var r = new byte[a.Length + b.Length]; Buffer.BlockCopy(a, 0, r, 0, a.Length); Buffer.BlockCopy(b, 0, r, a.Length, b.Length); return r; }

        private static string Sha(byte[] b) => "sha256:" + ContentManifest.Sha256Hex(b);
    }

    /// <summary>Content opened in a scratch context, ready to be seeded.</summary>
    internal sealed class LoadedContent : IDisposable
    {
        public DataContext Scratch;
        public List<DatasetState> States = new List<DatasetState>();
        public DataDefinitions Definitions;
        public bool SchemaOnly;
        public readonly List<string> Problems = new List<string>();
        public void Dispose() => Scratch?.Dispose();
    }
}
