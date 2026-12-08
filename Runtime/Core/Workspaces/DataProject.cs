using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Provenance;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>
    /// A project opened with parts that could not be restored (a source whose connector is missing, a view over a
    /// dataset a partial save left out …). Thrown by the opening calls that do not return problems; use
    /// <c>DataProject.Open(path, fs, options, out problems)</c> to open such a project anyway.
    /// </summary>
    public sealed class ProjectRestoreException : DataCoreException
    {
        public ProjectRestoreException(string path, IReadOnlyList<string> problems)
            : base($"Project '{path}' could not be restored completely:\n- " + string.Join("\n- ", problems)) { Path = path; Problems = problems; }
        public string Path { get; }
        public IReadOnlyList<string> Problems { get; }
        public override string Code => "project_incomplete";
    }

    /// <summary>What <see cref="DataProject.Save(DataContext, string, string, IFileSystem, ProjectSaveOptions)"/> writes, and how.</summary>
    public sealed class ProjectSaveOptions
    {
        /// <summary>
        /// Saving the same content gives the same bytes: no save timestamp, records ordered by key, datasets by
        /// name, and opening the project does not add an <c>open</c> event to workspace histories (version control friendly).
        /// </summary>
        public bool Deterministic { get; set; }

        public bool IncludeWorkspaces { get; set; } = true;
        public bool IncludeLineage { get; set; } = true;

        /// <summary>Save the sources (connector, options, credential key — never the secret) so <c>Open</c> registers them again.</summary>
        public bool IncludeConnections { get; set; } = true;

        /// <summary>Which datasets to save (null: all). Use it to ship part of a project.</summary>
        public Func<Dataset, bool> Datasets { get; set; }

        /// <summary>
        /// Also save DataCore's internal datasets (<see cref="DatasetNames.IsInternal"/>, e.g. seed records and merge
        /// bases). Off by default: projects and packs carry the user's data, not this context's bookkeeping.
        /// </summary>
        public bool IncludeInternal { get; set; }

        internal bool Includes(Dataset d) => (IncludeInternal || !DatasetNames.IsInternal(d.Name)) && (Datasets == null || Datasets(d));
    }

    /// <summary>
    /// A saved data application environment (SPEC §11.3, <c>.dcproject</c>): datasets with their
    /// schemas, named queries, view definitions (dataflows), parameters, selections, entity
    /// mappings, workspaces (with fork points and checkpoints, so they can still be merged),
    /// pinned versions, lineage and artifacts. An open, versioned directory format of JSON files;
    /// it holds no Unity scene or UI state — apps reference a project from their own files.
    /// </summary>
    public static class DataProject
    {
        public const string FormatName = "dcproject";

        /// <summary>
        /// The format version written by this release. Older projects are migrated on open.
        /// Version 2 saves sources (connections) in <c>sources/sources.json</c> and may be deterministic.
        /// </summary>
        public const int FormatVersion = 2;

        /// <summary>Upgrades from format version <c>n</c> to <c>n + 1</c> (manifest and files), applied in order on open (SPEC §11.3 可迁移).</summary>
        public static readonly Dictionary<int, Action<IFileSystem, string, JsonNode>> Migrations = new Dictionary<int, Action<IFileSystem, string, JsonNode>>
        {
            // v1 → v2: v1 listed sources by name only (no connector or options), so there is nothing to restore;
            // such entries are skipped on open. Nothing on disk changes (opening never writes).
            [1] = (fs, path, manifest) => manifest.Set("format_version", 2L)
        };

        // ── Save ───────────────────────────────────────────────────

        /// <summary>
        /// Saves the context and its workspaces to <paramref name="path"/> (a directory, e.g. <c>Analysis.dcproject</c>).
        /// Sources are saved with their connection settings and credential keys, never secrets: what looked like a
        /// secret (URL user info, <c>token</c>/<c>api_key</c>… options and query parameters) is left out and returned.
        /// Views and queries an earlier open could not restore are saved as they were.
        /// </summary>
        /// <returns>What was left out because it looked like a secret (also recorded in <c>context.Diagnostics</c>).</returns>
        public static IReadOnlyList<string> Save(DataContext context, string path, string name = null, IFileSystem fileSystem = null, ProjectSaveOptions options = null)
        {
            options ??= new ProjectSaveOptions();
            var warnings = new List<string>();
            var fs = fileSystem ?? DataPlatform.RequireFileSystem(context.Platform);
            // Controlled export (SPEC §19): saving copies data out, so every dataset — and every sensitive field — must be exportable.
            foreach (var d in context.Datasets.All.Where(options.Includes))
            {
                context.Security.Demand(Security.DataAction.Export, "dataset", d.Name, audit: true);
                var schemas = d is DataTable tt ? new[] { tt.Schema } : new[] { ((DataGraph)d).NodeSchema, ((DataGraph)d).EdgeSchema };
                foreach (var f in schemas.SelectMany(x => x.Fields).Where(f => f.HasRole(FieldRoles.Sensitive))) context.Security.Demand(Security.DataAction.ReadSensitive, "dataset", d.Name, f.Name);
            }
            // Everything is found through index files, so files an earlier save left behind are ignored on open.
            var datasets = WriteContext(fs, path, context, includeShared: true, options, warnings);
            var workspaces = JsonNode.Array();
            // Parents before children (they are restored in this order); directories are named by id,
            // never by user-chosen names, so names cannot collide or escape the project directory.
            int Depth(Workspace x) { int d = 0; for (var p = x.Parent; p != null; p = p.Parent) d++; return d; }
            foreach (var w in options.IncludeWorkspaces ? context.Workspaces.All.OrderBy(Depth).ThenBy(x => x.Name, StringComparer.Ordinal) : Enumerable.Empty<Workspace>())
            {
                string dir = Combine(path, "workspaces", w.Id);
                var meta = JsonNode.Object().Set("name", w.Name).Set("id", w.Id).SetIf("parent", w.Parent?.Name).Set("created", w.Created.ToString("o"));
                WriteContext(fs, dir, w.Context, includeShared: false, options, warnings);
                meta.Set("base", WriteStates(fs, Combine(dir, "base"), w.ForkPointSnapshot.Values, w.Context.Types, options.Deterministic));
                var cps = JsonNode.Array();
                int cpi = 0;
                foreach (var cp in w.Checkpoints)
                {
                    string cpDir = "cp" + (cpi++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    cps.Add(JsonNode.Object().Set("name", cp.Name).Set("dir", cpDir).SetIf("note", cp.Note).Set("at", cp.At.ToString("o"))
                        .Set("datasets", WriteStates(fs, Combine(dir, "checkpoints", cpDir), cp.States.Values, w.Context.Types, options.Deterministic)));
                }
                meta.Set("checkpoints", cps);
                meta.Set("history", JsonNode.Array(w.History.Select(e => JsonNode.Object().Set("at", e.At.ToString("o")).Set("kind", e.Kind).Set("message", e.Message)
                    .SetIf("dataset", e.Dataset).SetIf("source", e.Source))));
                WriteJson(fs, Combine(dir, "workspace.json"), meta);
                workspaces.Add(JsonNode.Object().Set("name", w.Name).Set("id", w.Id));
            }
            var manifest = JsonNode.Object()
                .Set("format", FormatName).Set("format_version", (long)FormatVersion)
                .Set("name", name ?? context.Name ?? "project");
            if (options.Deterministic) manifest.Set("deterministic", true);
            else manifest.Set("saved", DateTimeOffset.UtcNow.ToString("o"));
            manifest.Set("datacore_version", DataCoreInfo.Version).Set("datasets", datasets).Set("workspaces", workspaces);
            WriteJson(fs, Combine(path, "manifest.json"), manifest);   // last: a project is complete once its manifest is written
            context.ProjectPath = path;
            context.ProjectFileSystem = fileSystem;
            foreach (var w in warnings) context.Diagnostics.Record("project", "not saved: " + w, path);
            return warnings;
        }

        /// <summary>Writes one context's content; returns the dataset names.</summary>
        private static JsonNode WriteContext(IFileSystem fs, string dir, DataContext ctx, bool includeShared, ProjectSaveOptions options, List<string> warnings)
        {
            var states = DatasetState.CaptureAll(ctx, options.Includes).Values.ToList();
            var names = WriteStates(fs, Combine(dir, "datasets"), states, ctx.Types, options.Deterministic);
            foreach (var s in states) WriteJson(fs, Combine(dir, "schemas", s.Id + ".json"), StoredJson(s.Stored));
            var queries = ctx.Queries.NamedQueries.Select(kv => (kv.Key, Node: JsonNode.Object().Set("name", kv.Key).Set("plan", kv.Value.ToJson()))).ToList();
            queries.AddRange(ctx.UnrestoredQueries.Where(kv => !ctx.Queries.NamedQueries.ContainsKey(kv.Key)).Select(kv => (kv.Key, Node: kv.Value)));
            WriteJson(fs, Combine(dir, "queries", "queries.json"), JsonNode.Array(queries.OrderBy(q => q.Key, StringComparer.Ordinal).Select(q => q.Node)));
            var views = ctx.Views.All.Where(v => !v.Name.StartsWith("binding:", StringComparison.Ordinal)).Select(v => (Key: v.Name, Node: JsonNode.Object()
                .Set("name", v.Name).Set("plan", v.Definition.ToJson()).Set("refresh", v.Policy.Mode.ToString())
                .Set("debounce_ms", (long)v.Policy.Debounce.TotalMilliseconds).Set("min_interval_ms", (long)v.Policy.MinInterval.TotalMilliseconds)
                .Set("interval_ms", (long)v.Policy.Interval.TotalMilliseconds))).ToList();
            views.AddRange(ctx.UnrestoredViews.Where(kv => !ctx.Views.TryGet(kv.Key, out _)).Select(kv => (kv.Key, Node: kv.Value)));   // waiting for a source, or failed on open
            WriteJson(fs, Combine(dir, "dataflows", "views.json"), JsonNode.Array(views.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => v.Node)));
            WriteJson(fs, Combine(dir, "parameters", "parameters.json"), JsonNode.Array(ctx.Parameters.All.Select(p => JsonNode.Object()
                .Set("name", p.Name).Set("type", new Field("value", p.Type).ToJson(ctx.Types)).Set("value", DataValues.ToJson(p.Value, p.Type, ctx.Types)).SetIf("description", p.Description)
                .Set("allowed", JsonNode.Array(p.AllowedValues.Select(v => DataValues.ToJson(v, p.Type, ctx.Types))))
                .Set("minimum", p.Minimum == null ? JsonNode.Null : DataValues.ToJson(p.Minimum, p.Type, ctx.Types))
                .Set("maximum", p.Maximum == null ? JsonNode.Null : DataValues.ToJson(p.Maximum, p.Type, ctx.Types)).Set("nullable", p.Nullable))));
            WriteJson(fs, Combine(dir, "selections", "selections.json"), JsonNode.Array(ctx.Selections.All.Select(s => JsonNode.Object()
                .Set("name", s.Name).SetIf("entity_type", s.EntityType).SetIf("description", s.Description).Set("state", s.ToJson()))));
            WriteJson(fs, Combine(dir, "identity.json"), JsonNode.Array(ctx.Identity.Mappings.Where(m => m.Origin == "registered").Select(m => JsonNode.Object()
                .Set("entity_type", m.EntityType).Set("dataset", m.Dataset).Set("field", m.Field))));
            WriteJson(fs, Combine(dir, "sources", "sources.json"), WriteSources(ctx, options, warnings));
            // Pinned versions, lineage and artifacts.
            var pins = JsonNode.Array();
            int pi = 0;
            foreach (var p in ctx.Versions.Pins)
            {
                string pdir = "pin" + (pi++).ToString(System.Globalization.CultureInfo.InvariantCulture);
                WriteStates(fs, Combine(dir, "versions", pdir), new[] { p.State }, ctx.Types);
                pins.Add(JsonNode.Object().Set("dataset", p.Dataset).Set("version", p.Version).Set("dir", pdir).SetIf("reason", p.Reason));
            }
            WriteJson(fs, Combine(dir, "versions", "pins.json"), pins);
            if (options.IncludeLineage)
                WriteText(fs, Combine(dir, "lineage", "lineage.jsonl"), string.Join("\n", ctx.Lineage.History.AsEnumerable().Reverse().Select(r => r.ToJson().ToJson())));
            var arts = JsonNode.Array();
            int ai = 0;
            foreach (var a in ctx.Artifacts.All)
            {
                var o = JsonNode.Object().Set("name", a.Name).Set("kind", a.Kind.ToString()).Set("media_type", a.MediaType).SetIf("description", a.Description)
                    .SetIf("dataset", a.Dataset).SetIf("lineage_id", a.LineageId).Set("created", a.Created.ToString("o"));
                if (a.DatasetVersion.HasValue) o.Set("dataset_version", a.DatasetVersion.Value);
                if (a.Content != null)
                {
                    string file = "artifact" + (ai++).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin";
                    using (var st = fs.OpenWrite(Combine(dir, "artifacts", file))) st.Write(a.Content, 0, a.Content.Length);
                    o.Set("file", file);
                }
                var md = JsonNode.Object();
                foreach (var kv in a.Metadata) md.Set(kv.Key, kv.Value);
                arts.Add(o.Set("metadata", md));
            }
            WriteJson(fs, Combine(dir, "artifacts", "artifacts.json"), arts);
            return names;
        }

        /// <summary>
        /// The sources of a context as connection definitions (the same JSON shape as <see cref="DataDefinitions"/>
        /// connections), plus those an earlier open could not restore, so saving again does not lose them.
        /// </summary>
        private static JsonNode WriteSources(DataContext ctx, ProjectSaveOptions options, List<string> warnings)
        {
            var list = JsonNode.Array();
            if (!options.IncludeConnections) return list;
            var written = new HashSet<string>(StringComparer.Ordinal);
            foreach (var src in ctx.Sources.All)
            {
                var entry = JsonNode.Object().Set("name", src.Name).SetIf("description", src.Descriptor.Description);
                var def = ConnectionDefinition.FromSource(src);
                warnings.AddRange(def.Stripped);
                foreach (var m in def.ToJson().Members) entry.Set(m.Key, m.Value);
                // When the local copy was read, so a restored (not yet connected) source can say how old its data is.
                if (src.Mode != SourceMode.Reference && src.Mode != SourceMode.CachedReference && src.LastRefresh.HasValue)
                    entry.Set("data_time", src.LastRefresh.Value.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture));
                list.Add(entry);
                written.Add(src.Name);
            }
            foreach (var kv in ctx.UnrestoredConnections.OrderBy(k => k.Key, StringComparer.Ordinal))
                if (written.Add(kv.Key)) list.Add(kv.Value);
            return list;
        }

        private static JsonNode WriteStates(IFileSystem fs, string dir, IEnumerable<DatasetState> states, TypeResolver types, bool deterministic = false)
        {
            var list = JsonNode.Array();
            if (deterministic) states = states.OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal);
            foreach (var s in states)
            {
                string d = Combine(dir, s.Id);
                WriteJson(fs, Combine(d, "dataset.json"), StoredJson(s.Stored));
                foreach (var c in s.Collections)
                {
                    var sb = new StringBuilder();
                    var schema = c.Value.Schema;
                    var records = deterministic ? c.Value.Records.OrderBy(r => r.Key.ToStorageString(), StringComparer.Ordinal) : c.Value.Records;
                    foreach (var r in records)
                    {
                        var v = JsonNode.Object();
                        foreach (var f in schema.Fields) v.Set(f.Name, DataValues.ToJson(r[f.Name], f.Type, types));
                        sb.Append(JsonNode.Object().Set("k", r.Key.ToStorageString()).Set("v", v).ToJson()).Append('\n');
                    }
                    WriteText(fs, Combine(d, c.Key + ".jsonl"), sb.ToString());
                }
                list.Add(JsonNode.Object().Set("id", s.Id).Set("name", s.Name).Set("version", s.Version));
            }
            WriteJson(fs, Combine(dir, "index.json"), list);
            return list;
        }

        // ── Open ───────────────────────────────────────────────────

        /// <summary>
        /// Opens a project into a new context (data in memory; save again with <see cref="Save"/>).
        /// Workspaces come back with their fork points and checkpoints, so they can still be compared and merged.
        /// Sources are registered again; those that cannot be (no such connector, no credential …) are recorded
        /// in <c>context.Diagnostics</c> and kept for the next save. Use the overload with <c>problems</c> to see them.
        /// </summary>
        public static DataContext Open(string path, IFileSystem fileSystem = null, DataContextOptions options = null)
        {
            var ctx = Open(path, fileSystem, options, out var problems);
            if (problems.Count == 0) return ctx;
            ctx.Dispose();
            throw new ProjectRestoreException(path, problems);
        }

        /// <summary>
        /// Opens a project, reporting what could not be restored (sources, views, queries) in <paramref name="problems"/>
        /// instead of failing; what could not be restored is kept and saved again as it was.
        /// <para>
        /// Sources are registered <b>without connecting</b>: opening a project never reads the network or files of a
        /// source and never uses a credential (a project could point a stored credential at any address). Their status
        /// says not connected; data the project holds (imports) is there. Connect them explicitly with
        /// <c>context.Sources.ConnectAllAsync()</c> or <c>source.StartAsync()</c>; views and queries over them are
        /// defined then. Connectors come from <paramref name="connectors"/>, then <c>context.Connectors</c>, then
        /// <see cref="DataDefinitions.ConnectorFactories"/>.
        /// </para>
        /// </summary>
        public static DataContext Open(string path, IFileSystem fileSystem, DataContextOptions options, out IReadOnlyList<string> problems,
            Func<string, IDataConnector> connectors = null)
        {
            var found = new List<string>();
            problems = found;
            options ??= new DataContextOptions();
            var fs = fileSystem ?? DataPlatform.RequireFileSystem(options.Platform ?? DataPlatform.Current);
            var manifest = ReadJson(fs, Combine(path, "manifest.json")) ?? throw new ResourceNotFoundException("data project", path);
            if (manifest.GetString("format") != FormatName) throw new FormatException($"'{path}' is not a DataCore project.");
            int version = (int)manifest.GetInt64("format_version");
            if (version > FormatVersion)
                throw new CapabilityNotSupportedException("dcproject-format:" + version, $"this DataCore ({DataCoreInfo.Version}) reads format {FormatVersion} and older.");
            for (int v = version; v < FormatVersion; v++)
            {
                if (!Migrations.TryGetValue(v, out var migrate)) throw new CapabilityNotSupportedException("dcproject-migration:" + v, $"no migration from format {v}.");
                migrate(fs, path, manifest);
            }
            if (options.Storage == null) options.Storage = new EphemeralStorageProvider();
            options.Name ??= manifest.GetString("name");
            bool deterministic = manifest.GetBoolean("deterministic");
            var ctx = DataContext.Create(options);
            ctx.ProjectPath = path;
            ctx.ProjectFileSystem = fileSystem;
            try
            {
                ReadContext(fs, path, ctx, found, connectors);
                foreach (var wn in manifest["workspaces"]?.Items ?? Array.Empty<JsonNode>())
                {
                    string dir = Combine(path, "workspaces", CheckId(wn.Required("id").AsString()));
                    var meta = ReadJson(fs, Combine(dir, "workspace.json"));
                    var parent = meta.GetString("parent");
                    var w = ctx.Workspaces.Restore(meta.Required("name").AsString(), parent == null ? null : ctx.Workspaces[parent],
                        meta.GetString("id"), DateTimeOffset.Parse(meta.Required("created").AsString(), System.Globalization.CultureInfo.InvariantCulture));
                    ReadContext(fs, dir, w.Context, found, connectors);
                    w.ResetForkPoint(ReadStates(fs, Combine(dir, "base"), meta["base"], ctx.Types).ToDictionary(s => s.Id, StringComparer.Ordinal));
                    foreach (var cp in meta["checkpoints"]?.Items ?? Array.Empty<JsonNode>())
                        w.RestoreCheckpoint(new Checkpoint(cp.Required("name").AsString(), cp.GetString("note"),
                            DateTimeOffset.Parse(cp.Required("at").AsString(), System.Globalization.CultureInfo.InvariantCulture),
                            ReadStates(fs, Combine(dir, "checkpoints", CheckId(cp.Required("dir").AsString())), cp["datasets"], ctx.Types).ToDictionary(s => s.Id, StringComparer.Ordinal)));
                    foreach (var e in meta["history"]?.Items ?? Array.Empty<JsonNode>())
                        w.RestoreEvent(new WorkspaceEvent(DateTimeOffset.Parse(e.Required("at").AsString(), System.Globalization.CultureInfo.InvariantCulture),
                            e.GetString("kind"), e.GetString("message"), e.GetString("dataset"), e.GetString("source")));
                    if (!deterministic) w.Record("open", "opened from " + path);
                }
                foreach (var p in found) ctx.Diagnostics.Record("project", p, path);
                return ctx;
            }
            catch
            {
                ctx.Dispose();
                throw;
            }
        }

        private static void ReadContext(IFileSystem fs, string dir, DataContext ctx, List<string> problems, Func<string, IDataConnector> connectors)
        {
            foreach (var state in ReadStates(fs, Combine(dir, "datasets"), null, ctx.Types)) StateWriter.Install(ctx, state);
            foreach (var m in ReadJson(fs, Combine(dir, "identity.json"))?.Items ?? Array.Empty<JsonNode>())
                ctx.Identity.Map(m.Required("entity_type").AsString(), m.Required("dataset").AsString(), m.Required("field").AsString());
            foreach (var p in ReadJson(fs, Combine(dir, "parameters", "parameters.json"))?.Items ?? Array.Empty<JsonNode>())
            {
                var type = Field.FromJson(p.Required("type"), ctx.Types).Type;   // full type, including custom types
                if (ctx.Parameters.TryGet(p.Required("name").AsString(), out var existing)) ctx.Parameters.Remove(existing.Name);
                var param = ctx.Parameters.Create(p.Required("name").AsString(), DataValues.FromJson(p.Required("value"), type, ctx.Types), type, p.GetString("description"));
                var allowed = p["allowed"]?.Items.Select(v => DataValues.FromJson(v, type, ctx.Types)).ToList();
                object min = p["minimum"] is JsonNode mn && !mn.IsNull ? DataValues.FromJson(mn, type, ctx.Types) : null;
                object max = p["maximum"] is JsonNode mx && !mx.IsNull ? DataValues.FromJson(mx, type, ctx.Types) : null;
                if ((allowed?.Count ?? 0) > 0 || min != null || max != null || !p.GetBoolean("nullable", true)) param.Constrain(allowed, min, max, p.GetBoolean("nullable", true));
            }
            var selections = ReadJson(fs, Combine(dir, "selections", "selections.json"))?.Items ?? Array.Empty<JsonNode>();
            foreach (var s in selections)
                if (!ctx.Selections.TryGet(s.Required("name").AsString(), out _)) ctx.Selections.Create(s.Required("name").AsString(), s.GetString("entity_type"), s.GetString("description"));
            foreach (var s in selections) ctx.Selections[s.Required("name").AsString()].Restore(s.Required("state"), "project");
            ReadSources(fs, dir, ctx, problems, connectors);
            var items = new List<(string Kind, string Name, PlanNode Plan, JsonNode Raw)>();
            void Collect(string kind, JsonNode n)
            {
                string name = n.GetString("name");
                try { items.Add((kind, n.Required("name").AsString(), PlanNode.FromJson(n.Required("plan")), n)); }
                catch (Exception ex) when (IsDataError(ex))
                {
                    problems.Add($"{kind} '{name}': {ex.Message}");
                    if (name != null) (kind == "query" ? ctx.UnrestoredQueries : ctx.UnrestoredViews)[name] = n;
                }
            }
            foreach (var q in ReadJson(fs, Combine(dir, "queries", "queries.json"))?.Items ?? Array.Empty<JsonNode>()) Collect("query", q);
            foreach (var v in ReadJson(fs, Combine(dir, "dataflows", "views.json"))?.Items ?? Array.Empty<JsonNode>()) Collect("dataflow", v);
            problems.AddRange(DefinePlans(ctx, items));
            foreach (var p in ReadJson(fs, Combine(dir, "versions", "pins.json"))?.Items ?? Array.Empty<JsonNode>())
            {
                string pd = Combine(dir, "versions", CheckId(p.Required("dir").AsString()));
                var state = ReadStates(fs, pd, null, ctx.Types).FirstOrDefault();
                if (state != null) ctx.Versions.Restore(p.Required("dataset").AsString(), p.GetInt64("version"), state, p.GetString("reason"));
            }
            var lineage = ReadText(fs, Combine(dir, "lineage", "lineage.jsonl"));
            if (!string.IsNullOrWhiteSpace(lineage))
                ctx.Lineage.Load(lineage.Split('\n').Where(l => l.Length > 0).Select(l => LineageRecord.FromJson(JsonNode.Parse(l))));
            foreach (var a in ReadJson(fs, Combine(dir, "artifacts", "artifacts.json"))?.Items ?? Array.Empty<JsonNode>())
            {
                byte[] content = null;
                if (a.Has("file"))
                    using (var st = fs.OpenRead(Combine(dir, "artifacts", CheckId(a.Required("file").AsString()))))
                    using (var ms = new MemoryStream()) { st.CopyTo(ms); content = ms.ToArray(); }
                var md = a["metadata"]?.Members.ToDictionary(m => m.Key, m => m.Value.AsString());
                ctx.Artifacts.Save(new DataArtifact(a.Required("name").AsString(), (ArtifactKind)Enum.Parse(typeof(ArtifactKind), a.Required("kind").AsString()),
                    a.GetString("media_type"), content, a.GetString("dataset"), a.Has("dataset_version") ? a.GetInt64("dataset_version") : (long?)null,
                    a.GetString("description"), a.GetString("lineage_id"), md, DateTimeOffset.Parse(a.Required("created").AsString(), System.Globalization.CultureInfo.InvariantCulture)));
            }
        }

        private static bool IsDataError(Exception ex) => !(ex is OutOfMemoryException || ex is StackOverflowException || ex is OperationCanceledException);

        /// <summary>
        /// Registers the saved sources again (format 2) <b>without connecting them</b>; entries without a connector
        /// (format 1) are only catalog notes. Entries that cannot be registered are reported and kept for the next save.
        /// </summary>
        private static void ReadSources(IFileSystem fs, string dir, DataContext ctx, List<string> problems, Func<string, IDataConnector> connectors)
        {
            foreach (var e in ReadJson(fs, Combine(dir, "sources", "sources.json"))?.Items ?? Array.Empty<JsonNode>())
            {
                if (e.Kind != JsonKind.Object || !e.Has("connector")) continue;
                string name = null;
                try
                {
                    name = e.Required("name").AsString();
                    if (ctx.Sources.TryGet(name, out _)) continue;
                    var def = ConnectionDefinition.FromJson(e);
                    var connector = def.CreateConnector(ctx, connectors, out var problem);
                    if (connector == null) { problems.Add($"connection '{name}': {problem}"); ctx.UnrestoredConnections[name] = e; continue; }
                    DateTimeOffset? dataTime = e.GetString("data_time") is string dt && DateTimeOffset.TryParse(dt, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : (DateTimeOffset?)null;
                    ctx.Sources.RegisterDetached(name, connector, def.ToSourceOptions(), dataTime);
                }
                catch (Exception ex) when (IsDataError(ex))
                {
                    problems.Add($"connection '{name ?? "?"}': {ex.Message}");
                    if (name != null) ctx.UnrestoredConnections[name] = e;
                }
            }
        }

        /// <summary>
        /// Defines named queries and views, retrying until nothing more can be defined (they may read each other).
        /// What reads a source that is not connected yet — directly or through other waiting items — waits
        /// (kept, not a problem) and is defined by <see cref="DefineDeferred"/> when sources connect. The rest is
        /// returned as problems and also kept, so saving again does not lose it.
        /// </summary>
        internal static List<string> DefinePlans(DataContext ctx, IReadOnlyList<(string Kind, string Name, PlanNode Plan, JsonNode Raw)> items)
        {
            var problems = new List<string>();
            var pending = items.ToList();
            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            while (pending.Count > 0)
            {
                var failed = new List<(string Kind, string Name, PlanNode Plan, JsonNode Raw)>();
                foreach (var it in pending)
                {
                    try
                    {
                        if (it.Kind == "query") ctx.Queries.SaveNamed(it.Name, it.Plan);
                        else DefineView(ctx, it.Name, it.Plan, it.Raw);
                        ctx.UnrestoredQueries.Remove(it.Name);
                        ctx.UnrestoredViews.Remove(it.Name);
                    }
                    catch (Exception ex) when (ex is QueryValidationException || ex is DataCoreException || ex is ArgumentException)
                    {
                        failed.Add(it);
                        errors[it.Kind + ":" + it.Name] = ex.Message;
                    }
                }
                if (failed.Count == pending.Count) break;
                pending = failed;
            }
            if (pending.Count == 0) return problems;
            // Waiting: reads a not-connected source, or something else that waits.
            var waiting = new HashSet<string>(ctx.Sources.All.Where(s => !s.IsStarted).Select(s => s.Name), StringComparer.Ordinal);
            var waits = new HashSet<string>(StringComparer.Ordinal);
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var it in pending)
                    if (!waits.Contains(it.Name) && Scans(it.Plan).Any(waiting.Contains)) { waits.Add(it.Name); waiting.Add(it.Name); grew = true; }
            }
            foreach (var it in pending)
            {
                (it.Kind == "query" ? ctx.UnrestoredQueries : ctx.UnrestoredViews)[it.Name] = it.Raw;
                if (!waits.Contains(it.Name)) problems.Add($"{it.Kind} '{it.Name}': {errors[it.Kind + ":" + it.Name]}");
            }
            return problems;
        }

        /// <summary>Defines the saved views and queries that were waiting for sources to connect; returns those that still fail although nothing they read waits.</summary>
        public static IReadOnlyList<string> DefineDeferred(DataContext context)
        {
            var items = new List<(string Kind, string Name, PlanNode Plan, JsonNode Raw)>();
            var problems = new List<string>();
            foreach (var (kind, dict) in new[] { ("query", context.UnrestoredQueries), ("dataflow", context.UnrestoredViews) })
                foreach (var kv in dict.ToList())
                {
                    if (kind == "query" ? context.Queries.NamedQueries.ContainsKey(kv.Key) : context.Views.TryGet(kv.Key, out _)) { dict.Remove(kv.Key); continue; }
                    try { items.Add((kind, kv.Key, PlanNode.FromJson(kv.Value.Required("plan")), kv.Value)); }
                    catch (Exception ex) when (IsDataError(ex)) { problems.Add($"{kind} '{kv.Key}': {ex.Message}"); }
                }
            if (items.Count > 0) problems.AddRange(DefinePlans(context, items));
            return problems;
        }

        private static void DefineView(DataContext ctx, string name, PlanNode plan, JsonNode v)
        {
            if (v == null || !v.Has("refresh")) { ctx.Views.Define(name, plan); return; }
            ctx.Views.Define(name, plan, new RefreshPolicy
            {
                Mode = (RefreshMode)Enum.Parse(typeof(RefreshMode), v.GetString("refresh", "Auto")),
                Debounce = TimeSpan.FromMilliseconds(v.GetInt64("debounce_ms")),
                MinInterval = TimeSpan.FromMilliseconds(v.GetInt64("min_interval_ms")),
                Interval = TimeSpan.FromMilliseconds(v.GetInt64("interval_ms"))
            });
        }

        /// <summary>The datasets, views, queries and sources a plan reads by name.</summary>
        private static IEnumerable<string> Scans(PlanNode p)
        {
            if (p is ScanNode s) yield return s.Dataset;
            foreach (var i in p.Inputs) foreach (var n in Scans(i)) yield return n;
        }

        /// <summary>The datasets listed in <paramref name="list"/>, or in the directory's index.json.</summary>
        private static List<DatasetState> ReadStates(IFileSystem fs, string dir, JsonNode list, TypeResolver types)
        {
            list ??= ReadJson(fs, Combine(dir, "index.json"));
            return (list?.Items ?? Array.Empty<JsonNode>()).Select(d => ReadState(fs, Combine(dir, CheckId(d.Required("id").AsString())), types)).ToList();
        }

        private static DatasetState ReadState(IFileSystem fs, string dir, TypeResolver types)
        {
            var stored = StoredFromJson(ReadJson(fs, Combine(dir, "dataset.json")) ?? throw new FormatException($"Missing {Combine(dir, "dataset.json")}."));
            var def = stored.Definition;
            var collections = new Dictionary<string, RecordCollection>(StringComparer.Ordinal);
            foreach (var kv in def.Required("collections").Members)
            {
                var schema = Schema.FromJson(kv.Value, types);
                var c = new RecordCollection(kv.Key, schema);
                if (def["sequences"]?[kv.Key] is JsonNode seq) c.SetSequence(seq.AsInt64());
                var text = ReadText(fs, Combine(dir, kv.Key + ".jsonl")) ?? "";
                var records = new List<DataRecord>();
                foreach (var line in text.Split('\n'))
                {
                    if (line.Length == 0) continue;
                    var n = JsonNode.Parse(line);
                    var v = n.Required("v");
                    var values = schema.Fields.Select(f => DataValues.FromJson(v[f.Name] ?? JsonNode.Null, f.Type, types)).ToArray();
                    records.Add(new DataRecord(schema, RecordFactory.KeyFor(schema, n.Required("k").AsString(), values), values));
                }
                c.Load(records);
                collections[kv.Key] = c;
            }
            return new DatasetState(stored, collections);
        }

        // ── Files ──────────────────────────────────────────────────

        internal static JsonNode StoredJson(StoredDataset s)
            => JsonNode.Object().Set("id", s.Id).Set("name", s.Name).Set("kind", s.Kind).Set("version", s.Version).Set("definition", s.Definition);

        internal static StoredDataset StoredFromJson(JsonNode n)
            => new StoredDataset(n.Required("id").AsString(), n.Required("name").AsString(), n.Required("kind").AsString(), n.GetInt64("version"), n.Required("definition"));

        internal static string Combine(params string[] parts) => string.Join("/", parts.Where(p => !string.IsNullOrEmpty(p)).Select(p => p.TrimEnd('/', '\\')));

        internal static string SafeFileName(string name)
        {
            var sb = new StringBuilder();
            foreach (var ch in name) sb.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_');
            return sb.Length == 0 ? "project" : sb.ToString();
        }

        /// <summary>Ids used as path segments must be plain (a tampered project cannot reach outside its directory).</summary>
        internal static string CheckId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 128 || id.Any(ch => !(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.')) || id.Contains(".."))
                throw new FormatException($"Invalid identifier '{id}' in project file.");
            return id;
        }

        internal static void WriteJson(IFileSystem fs, string path, JsonNode node) => WriteText(fs, path, node.ToJson(indented: true));

        internal static void WriteText(IFileSystem fs, string path, string text)
        {
            using (var st = fs.OpenWrite(path))
            {
                var bytes = new UTF8Encoding(false).GetBytes(text ?? "");
                st.Write(bytes, 0, bytes.Length);
            }
        }

        internal static string ReadText(IFileSystem fs, string path)
        {
            if (!fs.Exists(path)) return null;
            using (var st = fs.OpenRead(path))
            using (var r = new StreamReader(st, new UTF8Encoding(false))) return r.ReadToEnd();
        }

        internal static JsonNode ReadJson(IFileSystem fs, string path)
        {
            var t = ReadText(fs, path);
            return t == null ? null : JsonNode.Parse(t);
        }
    }
}
