using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>How <see cref="DataSeed.ApplyAsync"/> treats datasets the context already has (DX K4, decision D4: the user's data wins).</summary>
    public enum SeedPolicy
    {
        /// <summary>The default: create datasets the context does not have (and never had from this seed); leave existing ones exactly as they are.</summary>
        IfMissing,

        /// <summary>
        /// The seed's datasets replace the context's (rows and schema): edits made on the device to them are lost. Also
        /// re-creates seeded datasets the user removed.
        /// </summary>
        Replace,

        /// <summary>
        /// Three-way merge of schemas and rows, field by field: the base is the seed applied last time, one side the
        /// context's data (the user's edits), the other the new seed. What only the seed changed is taken; what only the
        /// user changed (values, deleted rows, added fields) is kept; both changed differently is a conflict settled by
        /// <see cref="SeedOptions.Merge"/> (default: the user's data wins).
        /// </summary>
        UpgradeMerge
    }

    /// <summary>Settings of <see cref="DataSeed.ApplyAsync"/>.</summary>
    public sealed class SeedOptions
    {
        public SeedPolicy Policy { get; set; } = SeedPolicy.IfMissing;

        /// <summary>The app's label for this content (a date, a build number); recorded, not compared.</summary>
        public string ContentVersion { get; set; }

        /// <summary>For <see cref="SeedPolicy.UpgradeMerge"/>: how conflicts are settled. Default <see cref="ConflictPolicy.PreferTarget"/>: the user's data wins.</summary>
        public MergeOptions Merge { get; set; } = new MergeOptions { Policy = ConflictPolicy.PreferTarget };

        /// <summary>
        /// When the seed's schema of a table changed, change the context's table too (three-way: fields the seed added are
        /// added, fields it converted are converted, fields it removed are removed unless the user has data in them; fields
        /// the user added stay). On by default; off, such a dataset blocks the seed.
        /// </summary>
        public bool MigrateSchemas { get; set; } = true;

        /// <summary>
        /// Keep a copy of the seeded values as the base of the next <see cref="SeedPolicy.UpgradeMerge"/> (internal datasets
        /// <c>_datacore_seed/{source}/{dataset}</c>; one per dataset, replaced on every apply). On by default. Without it
        /// the seed record still keeps the seeded schemas and the keys of the rows delivered, so rows the user deleted are
        /// not brought back; but a value the user edited cannot be told from an old seed value, so every row that differs
        /// from the new seed is a conflict (by default settled for the user).
        /// </summary>
        public bool KeepBaseline { get; set; } = true;

        /// <summary>Apply even if this content was applied already with the same options; also re-creates seeded datasets the user removed.</summary>
        public bool Force { get; set; }

        /// <summary>
        /// Connect the connections the seed brings (they may read files, the network and credentials). Off by default:
        /// they are registered detached; connect them with <c>context.Sources.ConnectAllAsync()</c>.
        /// </summary>
        public bool ConnectSources { get; set; }

        /// <summary>Connectors by name for the seed's connections (then <c>context.Connectors</c>, then <see cref="DataDefinitions.ConnectorFactories"/>).</summary>
        public Func<string, IDataConnector> Connectors { get; set; }

        internal SeedOptions Clone() => (SeedOptions)MemberwiseClone();

        /// <summary>What, besides the content, decides the outcome: a change re-applies an unchanged seed.</summary>
        internal string Signature => $"{Policy};merge={(Merge ?? new MergeOptions { Policy = ConflictPolicy.PreferTarget }).Policy};baseline={KeepBaseline};migrate={MigrateSchemas};connect={ConnectSources}";
    }

    public enum SeedStatus
    {
        /// <summary>The seed was applied (possibly changing nothing) and recorded.</summary>
        Applied,
        /// <summary>The same content was applied before with the same options: nothing was read beyond its fingerprint and nothing written.</summary>
        Unchanged,
        /// <summary>Nothing was written or recorded: an unresolved conflict or a dataset that could not be seeded (see the problems).</summary>
        Blocked
    }

    public enum SeedAction
    {
        /// <summary>The context did not have it: created with the seed's rows.</summary>
        Created,
        /// <summary>Replaced by the seed (<see cref="SeedPolicy.Replace"/>).</summary>
        Replaced,
        /// <summary>Merged with the seed (<see cref="SeedPolicy.UpgradeMerge"/>) or its schema migrated.</summary>
        Merged,
        /// <summary>Merged, but nothing had to change.</summary>
        Unchanged,
        /// <summary>Left as it is: it exists and the policy is <see cref="SeedPolicy.IfMissing"/>, or the user removed it.</summary>
        Skipped,
        /// <summary>Could not be seeded (see <see cref="SeedReport.Problems"/>); the whole seed is blocked.</summary>
        Failed
    }

    /// <summary>What seeding did to one dataset. Row counts are records (graph nodes and edges included).</summary>
    public sealed class SeedDatasetReport
    {
        internal SeedDatasetReport(string dataset) { Dataset = dataset; }

        public string Dataset { get; }
        public SeedAction Action { get; internal set; }
        public int Inserted { get; internal set; }
        public int Updated { get; internal set; }
        public int Deleted { get; internal set; }

        /// <summary>Seeded rows that differ from the seed afterwards: the user's version kept, wholly or field by field (their edits, their deletions, conflicts settled for them).</summary>
        public int Kept { get; internal set; }

        /// <summary>Rows the seed delivered before that the user deleted and the new seed still has: not brought back (part of <see cref="Kept"/>).</summary>
        public int KeptDeleted { get; internal set; }

        /// <summary>Rows with at least one conflict (resolved or not).</summary>
        public int Conflicted { get; internal set; }

        /// <summary>Masked (sensitive) values the seed would have overwritten with nothing, kept instead.</summary>
        public int MaskedKept { get; internal set; }

        /// <summary>A copy of the previous seed's values was there as the base of the merge.</summary>
        public bool HadBaseline { get; internal set; }

        public string Note { get; internal set; }

        public override string ToString() => $"{Dataset}: {Action} (+{Inserted} ~{Updated} -{Deleted}, kept {Kept}, conflicts {Conflicted})" + (Note != null ? " — " + Note : "");
    }

    /// <summary>A schema change seeding made to a dataset of the context.</summary>
    public sealed class SeedMigration
    {
        internal SeedMigration(string dataset, SchemaMigration migration, IReadOnlyList<SchemaChange> changes)
        {
            Dataset = dataset; Migration = migration; Changes = changes ?? Array.Empty<SchemaChange>();
        }

        public string Dataset { get; }

        /// <summary>The migration applied (data kept and converted); <c>null</c> when <see cref="SeedPolicy.Replace"/> replaced the schema with the data.</summary>
        public SchemaMigration Migration { get; }

        /// <summary>Every change, removed fields included.</summary>
        public IReadOnlyList<SchemaChange> Changes { get; }

        public override string ToString() => $"{Dataset}: {(Migration != null ? "migrated" : "replaced")} ({string.Join("; ", Changes.Select(c => c.Description))})";
    }

    /// <summary>Everything <see cref="DataSeed.ApplyAsync"/> did, per dataset, with conflicts, migrations and problems.</summary>
    public sealed class SeedReport
    {
        internal readonly List<SeedDatasetReport> DatasetList = new List<SeedDatasetReport>();
        internal readonly List<MergeConflict> ConflictList = new List<MergeConflict>();
        internal readonly List<SeedMigration> MigrationList = new List<SeedMigration>();
        internal readonly List<string> ProblemList = new List<string>();

        internal SeedReport(string source, SeedPolicy policy, string contentVersion) { Source = source; Policy = policy; ContentVersion = contentVersion; }

        public string Source { get; }
        public SeedPolicy Policy { get; }
        public string ContentVersion { get; }
        public string Fingerprint { get; internal set; }

        /// <summary>The fingerprint recorded before this apply, or <c>null</c> for a first seed.</summary>
        public string PreviousFingerprint { get; internal set; }

        public SeedStatus Status { get; internal set; }

        /// <summary>Not blocked (applied, or unchanged).</summary>
        public bool Succeeded => Status != SeedStatus.Blocked;

        public IReadOnlyList<SeedDatasetReport> Datasets => DatasetList;
        public IReadOnlyList<MergeConflict> Conflicts => ConflictList;
        public IReadOnlyList<SeedMigration> Migrations => MigrationList;

        /// <summary>What could not be done or needs attention (also definitions that could not be applied, and project parts that could not be read).</summary>
        public IReadOnlyList<string> Problems => ProblemList;

        public IReadOnlyList<string> Created => Names(SeedAction.Created);
        public IReadOnlyList<string> Updated => DatasetList.Where(d => d.Action == SeedAction.Replaced || d.Action == SeedAction.Merged).Select(d => d.Dataset).ToList();
        public IReadOnlyList<string> Skipped => DatasetList.Where(d => d.Action == SeedAction.Skipped || d.Action == SeedAction.Unchanged).Select(d => d.Dataset).ToList();

        private IReadOnlyList<string> Names(SeedAction a) => DatasetList.Where(d => d.Action == a).Select(d => d.Dataset).ToList();

        public override string ToString()
            => $"seed '{Source}' ({Policy}): {Status}; {DatasetList.Count} dataset(s), +{DatasetList.Sum(d => d.Inserted)} ~{DatasetList.Sum(d => d.Updated)} -{DatasetList.Sum(d => d.Deleted)}, "
               + $"kept {DatasetList.Sum(d => d.Kept)}, {ConflictList.Count} conflict(s), {MigrationList.Count} migration(s), {ProblemList.Count} problem(s)";
    }

    /// <summary>What was seeded last from a source (kept in the internal dataset <c>_datacore_seed</c>).</summary>
    public sealed class SeedRecord
    {
        public string Source { get; internal set; }
        public string Fingerprint { get; internal set; }
        public string ContentVersion { get; internal set; }
        public SeedPolicy Policy { get; internal set; }
        public DateTimeOffset AppliedAt { get; internal set; }

        /// <summary>Every dataset this source has delivered (created, replaced or merged), so far.</summary>
        public IReadOnlyList<string> Datasets { get; internal set; } = Array.Empty<string>();

        public string PreviousFingerprint { get; internal set; }
        public string PreviousContentVersion { get; internal set; }

        /// <summary>How many times content from this source was applied (unchanged seeds are not counted).</summary>
        public long Applications { get; internal set; }

        internal string Options;
        internal Dictionary<string, Dictionary<string, Schema>> Schemas = new Dictionary<string, Dictionary<string, Schema>>(StringComparer.Ordinal);
        internal Dictionary<string, Dictionary<string, HashSet<string>>> Delivered = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.Ordinal);

        public override string ToString() => $"{Source} {ContentVersion ?? "(no version)"} {Fingerprint} {Policy} at {AppliedAt:u}";
    }

    /// <summary>A seed could not be applied (thrown by <see cref="DataSeed.Installer"/>; <see cref="DataSeed.ApplyAsync"/> reports instead).</summary>
    public sealed class SeedException : DataCoreException
    {
        public SeedException(SeedReport report)
            : base($"The seed '{report.Source}' was not applied: " + string.Join("; ", report.Problems.Concat(report.Conflicts.Where(c => !c.Resolved).Select(c => "unresolved conflict " + c))))
        {
            Report = report;
        }

        public SeedReport Report { get; }
        public override string Code => "seed_blocked";
    }

    /// <summary>
    /// Loads content (<see cref="ContentSource"/>) into an <b>existing</b> context — first launch, app updates, content
    /// updates — with a policy, and records what was applied (DX K4). Seeding is idempotent: a source whose fingerprint
    /// and options did not change since it was last applied writes nothing, so it can run on every start.
    /// <para>
    /// The user's data wins (D4): a seed never brings back a dataset, row or field the user removed (except
    /// <see cref="SeedPolicy.Replace"/> or <see cref="SeedOptions.Force"/> for datasets), never drops a field the user
    /// added or has data in, and settles every clash — values, deletions, unique values — by <see cref="SeedOptions.Merge"/>.
    /// </para>
    /// <para>
    /// All or nothing: everything (schema changes, rows, constraint checks) is planned in memory first; then the datasets
    /// that exist, their merge bases, and schema changes are written in one transaction. A blocked seed writes nothing.
    /// </para>
    /// <para>
    /// Seeding never connects a source or uses a credential unless <see cref="SeedOptions.ConnectSources"/> is set.
    /// It is a write: it needs <c>Write</c> on <c>_datacore_seed</c> (and <c>Create</c>/<c>Write</c> on the datasets it
    /// creates or changes) under the context's policies, and is audited. Masked (sensitive) values are never overwritten with nothing.
    /// </para>
    /// </summary>
    /// <example><code>
    /// var shipped = await ShippedContent.MountAsync();
    /// var report = await DataSeed.ApplyAsync(app, ContentSource.Archive(shipped, "world.dcpack"),
    ///     new SeedOptions { Policy = SeedPolicy.UpgradeMerge, ContentVersion = "2026.12" });
    /// foreach (var d in report.Datasets) Debug.Log(d);
    /// </code></example>
    public static class DataSeed
    {
        /// <summary>The internal dataset holding one record per seeded source.</summary>
        public const string RecordDataset = DatasetNames.InternalPrefix + "seed";

        /// <summary>The internal dataset holding the base of the next merge for a seeded dataset.</summary>
        public static string BaselineDataset(string source, string dataset) => BaselinePrefix(source) + dataset;

        private static string BaselinePrefix(string source) => RecordDataset + "/" + source + "/";

        public static async Task<SeedReport> ApplyAsync(DataContext context, ContentSource source, SeedOptions options = null, CancellationToken ct = default)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (source == null) throw new ArgumentNullException(nameof(source));
            options ??= new SeedOptions();
            var report = new SeedReport(source.Name, options.Policy, options.ContentVersion);
            var fs = source.ResolveFileSystem(context);
            var scheduler = context.Platform.Scheduler;
            var input = await scheduler.Run(() => source.Read(fs), ct).ConfigureAwait(false);
            report.Fingerprint = input.Fingerprint;
            var previous = Recorded(context, source.Name);
            report.PreviousFingerprint = previous?.Fingerprint;
            if (!options.Force && previous != null && previous.Fingerprint == input.Fingerprint && previous.Options == options.Signature)
            {
                report.Status = SeedStatus.Unchanged;
                return report;
            }

            context.Security.Demand(DataAction.Write, "dataset", RecordDataset, audit: true);   // seeding is a write
            using (var loaded = await scheduler.Run(() => source.Load(context, fs, input, options.Connectors), ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                report.ProblemList.AddRange(loaded.Problems.Select(p => "content: " + p));
                List<Item> items = null;
                for (int attempt = 0; ; attempt++)
                {
                    try { items = ApplyData(context, source, loaded, options, report, previous); break; }
                    catch (DataConflictException) when (attempt < 8) { }   // written meanwhile: plan again
                }
                if (items == null) { report.Status = SeedStatus.Blocked; return report; }

                var defs = loaded.Definitions;
                if (defs != null && (defs.Queries.Count > 0 || defs.Dataflows.Count > 0 || defs.Connections.Count > 0))
                {
                    var problems = await defs.ApplyAsync(context, options.Connectors, ct, connectSources: options.ConnectSources).ConfigureAwait(false);
                    report.ProblemList.AddRange(problems.Select(p => "definitions: " + p));
                }
                report.Status = SeedStatus.Applied;
                context.Security.Audit(DataAction.Write, "seed", source.Name, null, true, report.ToString());
                context.Diagnostics.Record("seed", report.ToString(), source.Name);
                return report;
            }
        }

        /// <summary>The record of the last seed applied from <paramref name="sourceName"/>, or <c>null</c>.</summary>
        public static SeedRecord Recorded(DataContext context, string sourceName)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (sourceName == null || !context.Datasets.TryGet(RecordDataset, out var d) || !(d is DataTable t)) return null;
            var r = t.Find(sourceName);
            if (r == null) return null;
            string S(string f) => r.Schema.Contains(f) ? r[f] as string : null;
            var rec = new SeedRecord
            {
                Source = sourceName, Fingerprint = S("fingerprint"), ContentVersion = S("content_version"), Options = S("options"),
                Policy = Enum.TryParse<SeedPolicy>(S("policy"), out var p) ? p : SeedPolicy.IfMissing,
                AppliedAt = r["applied_at"] is DateTimeOffset at ? at : default,
                Datasets = S("datasets") is string ds ? JsonNode.Parse(ds).Items.Select(i => i.AsString()).ToList() : (IReadOnlyList<string>)Array.Empty<string>(),
                PreviousFingerprint = S("previous_fingerprint"), PreviousContentVersion = S("previous_version"),
                Applications = r["applications"] is long n ? n : 0
            };
            if (S("schemas") is string sj)
                foreach (var m in JsonNode.Parse(sj).Members)
                    rec.Schemas[m.Key] = m.Value.Members.ToDictionary(c => c.Key, c => Schema.FromJson(c.Value, context.Types), StringComparer.Ordinal);
            if (S("delivered") is string dj)
                foreach (var m in JsonNode.Parse(dj).Members)
                    rec.Delivered[m.Key] = m.Value.Members.ToDictionary(c => c.Key,
                        c => new HashSet<string>(c.Value.AsString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal), StringComparer.Ordinal);
            return rec;
        }

        /// <summary>Every seed record of the context.</summary>
        public static IReadOnlyList<SeedRecord> Records(DataContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (!context.Datasets.TryGet(RecordDataset, out var d) || !(d is DataTable t)) return Array.Empty<SeedRecord>();
            return t.Records.Select(r => Recorded(context, r["source"] as string)).Where(x => x != null).ToList();
        }

        /// <summary>
        /// Forgets a source: removes its record and its baselines (the data seeded stays). The next apply is a first seed
        /// again — datasets and rows the user removed are no longer known as such.
        /// </summary>
        public static bool Forget(DataContext context, string sourceName)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (!context.Datasets.TryGet(RecordDataset, out var d) || !(d is DataTable t) || t.Find(sourceName) == null) return false;
            context.Security.Demand(DataAction.Write, "dataset", RecordDataset, audit: true);
            using (InternalDatasets.Allow())
            {
                var prefix = BaselinePrefix(sourceName);
                foreach (var b in context.Datasets.All.Where(x => x.Name.StartsWith(prefix, StringComparison.Ordinal)).Select(x => x.Name).ToList()) context.Drop(b);
                t.Delete(sourceName);
            }
            return true;
        }

        /// <summary>
        /// A ready-made <see cref="ContentUpdateOptions.Install"/> step (DX K14 → K4): seeds the context from a file of the
        /// downloaded content (<paramref name="path"/> relative to its directory; kind from <see cref="ContentSource.Detect"/>),
        /// recording the content version. A blocked seed throws <see cref="SeedException"/>, so the update is not recorded
        /// as installed and is tried again.
        /// </summary>
        public static Func<InstalledContent, CancellationToken, Task> Installer(DataContext context, string path, SeedOptions options = null, Action<SeedReport> reported = null)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A path inside the content is required.", nameof(path));
            return Installer(context, installed => ContentSource.Detect(installed.FileSystem, installed.Directory.TrimEnd('/') + "/" + path.TrimStart('/')), options, reported);
        }

        /// <summary><see cref="Installer(DataContext, string, SeedOptions, Action{SeedReport})"/> with the content chosen by code.</summary>
        public static Func<InstalledContent, CancellationToken, Task> Installer(DataContext context, Func<InstalledContent, ContentSource> source, SeedOptions options = null, Action<SeedReport> reported = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (source == null) throw new ArgumentNullException(nameof(source));
            return async (installed, ct) =>
            {
                var o = (options ?? new SeedOptions()).Clone();
                o.ContentVersion ??= installed.Version;
                var report = await ApplyAsync(context, source(installed), o, ct).ConfigureAwait(false);
                reported?.Invoke(report);
                if (!report.Succeeded) throw new SeedException(report);
            };
        }

        // ── planning ───────────────────────────────────────────────

        private sealed class Item
        {
            public DatasetState Seed;
            public SeedDatasetReport Report;
            public Dataset Target;
            public DatasetState Before;        // the context's state (migrated in memory when the schema changes)
            public DatasetState Original;      // the context's state as captured
            public DatasetState Compared;      // the seed in the context's schema
            public DatasetState Base;          // the merge base in the context's schema
            public DatasetState Baseline;      // the stored baseline dataset, if any
            public long Version;
            public DatasetState Write;
            public bool Create;
            public bool Delivered;             // the seed was applied to this dataset (recorded, baseline kept)
        }

        /// <summary>
        /// Plans every dataset in memory — schema merge, migration, row merge, deleted rows, unique values, masked fields —
        /// and, if nothing blocks, writes it all in one go. Null when blocked (reasons in the report).
        /// </summary>
        private static List<Item> ApplyData(DataContext context, ContentSource source, LoadedContent loaded, SeedOptions options, SeedReport report, SeedRecord previous)
        {
            var items = new List<Item>();
            var conflicts = new List<MergeConflict>();
            var problems = new List<string>();
            var migrations = new List<SeedMigration>();
            var mergeOptions = options.Merge ?? new MergeOptions { Policy = ConflictPolicy.PreferTarget };
            var mb = new Dictionary<string, DatasetState>(StringComparer.Ordinal);
            var mt = new Dictionary<string, DatasetState>(StringComparer.Ordinal);
            var ms = new Dictionary<string, DatasetState>(StringComparer.Ordinal);
            var fp = (report.Fingerprint ?? "").Replace("sha256:", "");
            string migrationName = "seed:" + source.Name + ":" + fp.Substring(0, Math.Min(16, fp.Length));
            var seededBefore = new HashSet<string>(previous?.Datasets ?? Array.Empty<string>(), StringComparer.Ordinal);

            foreach (var s in loaded.States)
            {
                var it = new Item { Seed = s, Report = new SeedDatasetReport(s.Name) };
                items.Add(it);
                void Fail(string why) { it.Report.Action = SeedAction.Failed; it.Report.Note = why; problems.Add($"dataset '{s.Name}': {why}"); }
                it.Baseline = loaded.SchemaOnly ? null : Baseline(context, source.Name, s.Name);
                it.Report.HadBaseline = it.Baseline != null;

                if (!context.Datasets.TryGet(s.Name, out var d))
                {
                    if ((seededBefore.Contains(s.Name) || it.Baseline != null) && options.Policy != SeedPolicy.Replace && !options.Force)
                    {
                        it.Report.Action = SeedAction.Skipped;
                        it.Report.Note = "removed on the device; not re-created (Replace or Force re-creates it)";
                        continue;
                    }
                    it.Create = it.Delivered = true;
                    it.Write = Fresh(s, s.Name);
                    it.Report.Action = SeedAction.Created;
                    it.Report.Inserted = s.Collections.Values.Sum(c => c.Count);
                    continue;
                }

                var before = DatasetState.Capture(d);
                it.Target = d; it.Before = it.Original = before; it.Version = before.Version;
                if (before.Stored.Kind != s.Stored.Kind) { Fail($"the seed has a {s.Stored.Kind}, the context a {before.Stored.Kind}"); continue; }
                if (options.Policy == SeedPolicy.IfMissing) { it.Report.Action = SeedAction.Skipped; it.Report.Note = "exists (IfMissing)"; continue; }

                if (options.Policy == SeedPolicy.Replace && !loaded.SchemaOnly)
                {
                    try
                    {
                        if (SameFields(before, s)) it.Compared = As(s, before, context, fill: false);
                        else
                        {
                            it.Compared = Rekey(before, s.Collections.ToDictionary(kv => kv.Key, kv => kv.Value.Fork(), StringComparer.Ordinal));
                            foreach (var kv in s.Collections)
                                if (before.Collections.TryGetValue(kv.Key, out var bc))
                                    migrations.Add(new SeedMigration(s.Name, null, SchemaCompatibility.Compare(bc.Schema, kv.Value.Schema)));
                        }
                    }
                    catch (ConstraintViolationException ex) { Fail(ex.Message); continue; }
                    it.Write = it.Compared;
                    it.Report.Action = SeedAction.Replaced;
                    it.Delivered = true;
                    continue;
                }

                // UpgradeMerge (or a definitions seed under Replace): the schema first, three-way against the previous seed's schema.
                Dictionary<string, Schema> baseSchemas = it.Baseline?.Collections.ToDictionary(kv => kv.Key, kv => kv.Value.Schema, StringComparer.Ordinal);
                if (baseSchemas == null && previous != null) previous.Schemas.TryGetValue(s.Name, out baseSchemas);
                if (s.Stored.Kind == "table")
                {
                    var rows = DataTable.RowsCollection;
                    var cs = before.SchemaOf(rows); var ss = s.SchemaOf(rows);
                    if (!cs.PrimaryKey.SequenceEqual(ss.PrimaryKey)) { Fail("the seed changes the primary key; records cannot be matched (use Replace)"); continue; }
                    Schema bs = null;
                    baseSchemas?.TryGetValue(rows, out bs);
                    RecordCollection baseRows = null;
                    it.Baseline?.Collections.TryGetValue(rows, out baseRows);
                    var m = MergeSchema(s.Name, before.Collections[rows], bs, baseRows, ss, mergeOptions, conflicts, migrationName, out var note);
                    if (note != null) it.Report.Note = note;
                    if (m.Steps.Count > 0)
                    {
                        if (!options.MigrateSchemas) { Fail("the seed's schema changed and MigrateSchemas is off"); continue; }
                        try { it.Before = Migrated(context, before, m); }
                        catch (ConstraintViolationException ex) { Fail("the schema cannot be migrated: " + ex.Message); continue; }
                        migrations.Add(new SeedMigration(s.Name, m, SchemaCompatibility.Compare(cs, it.Before.SchemaOf(rows))));
                    }
                }
                else if (!SameFields(before, s)) { Fail("the seed changes the graph's schema; graph schemas are not migrated (use Replace)"); continue; }

                it.Delivered = true;
                if (loaded.SchemaOnly)
                {
                    bool migrated = !ReferenceEquals(it.Before, before);
                    if (migrated) it.Write = it.Before;
                    it.Report.Action = migrated ? SeedAction.Merged : SeedAction.Unchanged;
                    continue;
                }

                try { it.Compared = As(s, it.Before, context, fill: true); }
                catch (ConstraintViolationException ex) { Fail(ex.Message); continue; }
                it.Base = it.Baseline != null ? BaseAs(it.Baseline, it.Before, context, migrationName) : Empty(it.Before);
                if (it.Baseline != null && it.Base == null) { it.Base = Empty(it.Before); it.Report.HadBaseline = false; it.Report.Note = "the previous seed could not be read in this schema; merged as a first seed"; }
                else if (it.Baseline == null) it.Report.Note ??= "no copy of the previous seed; rows that differ are conflicts, rows delivered before and deleted stay deleted";
                it.Report.Action = SeedAction.Merged;
                mb[it.Before.Id] = it.Base; mt[it.Before.Id] = it.Before; ms[it.Before.Id] = it.Compared;
            }

            if (ms.Count > 0)
            {
                var plan = ThreeWayMerge.Plan(mb, mt, ms, mergeOptions);
                conflicts.AddRange(plan.Conflicts);
                foreach (var w in plan.Writes)
                {
                    var it = items.FirstOrDefault(i => i.Before != null && i.Before.Id == w.Id);
                    if (it != null) it.Write = w;
                }
            }

            foreach (var it in items.Where(i => i.Report.Action == SeedAction.Merged && i.Compared != null))
            {
                bool keyless = it.Seed.Stored.Kind == "table" && !it.Seed.SchemaOf(DataTable.RowsCollection).HasPrimaryKey;
                if (keyless && conflicts.Any(c => c.Dataset == it.Seed.Name))
                {
                    it.Report.Action = SeedAction.Failed;
                    it.Report.Note = "the table has no primary key: the device's rows and the seed's are matched by position and collide";
                    problems.Add($"dataset '{it.Seed.Name}': has no primary key, so its rows cannot be merged safely (the user's rows and the seed's are matched by position); give the table a key, or use Replace");
                    continue;
                }
                if (!it.Report.HadBaseline && it.Write != null) KeepDeletedRows(it, previous, mergeOptions, conflicts);
                if (it.Write == null && !ReferenceEquals(it.Before, it.Original)) it.Write = it.Before;   // a schema change alone
            }

            foreach (var it in items.Where(i => i.Write != null && i.Report.Action != SeedAction.Failed))
            {
                if (it.Target != null) it.Report.MaskedKept = KeepMasked(context, it);
                SettleUnique(it, mergeOptions, conflicts, problems);
            }
            foreach (var it in items) Count(it, conflicts);
            foreach (var it in items.Where(i => i.Report.Action == SeedAction.Merged && i.Write == null)) it.Report.Action = SeedAction.Unchanged;

            report.DatasetList.Clear(); report.DatasetList.AddRange(items.Select(i => i.Report));
            report.ConflictList.Clear(); report.ConflictList.AddRange(conflicts);
            report.MigrationList.Clear(); report.MigrationList.AddRange(migrations);
            foreach (var p in problems) if (!report.ProblemList.Contains(p)) report.ProblemList.Add(p);
            if (items.Any(i => i.Report.Action == SeedAction.Failed) || problems.Count > 0) return null;
            if (conflicts.Any(c => !c.Resolved))
            {
                report.ProblemList.Add($"{conflicts.Count(c => !c.Resolved)} unresolved conflict(s) (MergeOptions.Policy is {mergeOptions.Policy}); nothing applied");
                return null;
            }

            // ── commit: datasets, schema changes and merge bases together ──
            foreach (var it in items.Where(i => i.Create)) context.Security.Demand(DataAction.Create, "dataset", it.Seed.Name, audit: true);
            var writes = new List<DatasetState>();
            var expected = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var it in items.Where(i => i.Write != null))
            {
                writes.Add(it.Write);
                if (it.Target != null) expected[it.Target.Id] = it.Version;
            }
            if (options.KeepBaseline && !loaded.SchemaOnly)
                foreach (var it in items.Where(i => i.Delivered))
                {
                    if (it.Baseline != null)
                    {
                        writes.Add(Rekey(it.Baseline, it.Seed.Collections.ToDictionary(kv => kv.Key, kv => kv.Value.Fork(), StringComparer.Ordinal)));
                        expected[it.Baseline.Id] = it.Baseline.Version;
                    }
                    else writes.Add(Fresh(it.Seed, BaselineDataset(source.Name, it.Seed.Name)));
                }
            using (InternalDatasets.Allow())
            {
                if (writes.Count > 0)
                {
                    try { StateWriter.Apply(context, writes, null, source: "seed:" + source.Name, expected: expected); }
                    catch (ConstraintViolationException ex)
                    {
                        report.ProblemList.Add("the seed breaks a constraint; nothing written: " + ex.Message);
                        return null;
                    }
                }
                // Bases of datasets the seed no longer has (or all, without KeepBaseline): storage stays one copy of the seed.
                var keep = new HashSet<string>(options.KeepBaseline ? items.Where(i => i.Delivered || i.Baseline != null).Select(i => i.Seed.Name) : Enumerable.Empty<string>(), StringComparer.Ordinal);
                var prefix = BaselinePrefix(source.Name);
                foreach (var name in context.Datasets.All.Select(x => x.Name).Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                    if (!keep.Contains(name.Substring(prefix.Length))) context.Drop(name);
                WriteRecord(context, source.Name, report, previous, options, items);
            }
            return items;
        }

        // ── schema merge ───────────────────────────────────────────

        /// <summary>
        /// The migration that takes the context's table to the merged schema: fields the seed added are added (unless the
        /// user removed them), fields only the seed converted are converted, fields the seed removed are removed unless the
        /// user added them or has data in them, fields the user added stay; a type changed on both sides is a conflict.
        /// Without the previous seed's schema nothing of the context's is removed.
        /// </summary>
        private static SchemaMigration MergeSchema(string dataset, RecordCollection current, Schema baseSchema, RecordCollection baseRows, Schema seed,
            MergeOptions options, List<MergeConflict> conflicts, string name, out string note)
        {
            note = null;
            var notes = new List<string>();
            var m = new SchemaMigration(name, "seed schema merge");
            var cs = current.Schema;
            foreach (var f in cs.Fields)
            {
                int si = seed.IndexOf(f.Name);
                int bi = baseSchema?.IndexOf(f.Name) ?? -1;
                if (si < 0)
                {
                    if (bi < 0) continue;                                    // the user added it (or no base): kept
                    if (!UserHasData(current, f.Name, baseRows))
                    {
                        m.Drop(f.Name); notes.Add($"field '{f.Name}' removed by the seed");
                        continue;
                    }
                    var c = new MergeConflict(ConflictKind.Dataset, dataset, null, null, f.Name, "field", "has values on the device", "removed by the seed");
                    if (Settle(c, options, conflicts, source: true)) { m.Drop(f.Name); notes.Add($"field '{f.Name}' removed by the seed (the device's values went with it)"); }
                    else notes.Add($"field '{f.Name}' removed by the seed but kept: the device has values in it");
                    continue;
                }
                var st = seed.Fields[si].Type;
                if (st.Equals(f.Type)) continue;
                var bt = bi >= 0 ? baseSchema.Fields[bi].Type : null;
                if (bt != null && bt.Equals(f.Type)) { m.Convert(f.Name, st); continue; }   // only the seed changed it
                if (bt != null && bt.Equals(st)) continue;                                   // only the user changed it
                var tc = new MergeConflict(ConflictKind.Dataset, dataset, null, null, f.Name, bt?.ToString(), f.Type.ToString(), st.ToString());
                if (Settle(tc, options, conflicts, source: true)) m.Convert(f.Name, st);
            }
            foreach (var f in seed.Fields.Where(x => cs.IndexOf(x.Name) < 0))
            {
                if (baseSchema != null && baseSchema.IndexOf(f.Name) >= 0) { notes.Add($"field '{f.Name}' was removed on the device; not added back"); continue; }
                m.Add(f.Nullable || f.HasDefault ? f : f.AsNullable(true));
            }
            if (notes.Count > 0) note = string.Join("; ", notes);
            return m;
        }

        /// <summary>Whether the device holds values in a field the seed did not deliver (edited, or in rows the user added).</summary>
        private static bool UserHasData(RecordCollection current, string field, RecordCollection baseRows)
        {
            int bi = baseRows?.Schema.IndexOf(field) ?? -1;
            foreach (var r in current.Records)
            {
                var v = r[field];
                if (baseRows != null && baseRows.TryGet(r.Key, out var b)) { if (!ValueEqualityComparer.Instance.Equals(v, bi >= 0 ? b[bi] : null)) return true; }
                else if (v != null) return true;
            }
            return false;
        }

        /// <summary>Records and settles a conflict by policy; true when the seed's side wins.</summary>
        private static bool Settle(MergeConflict c, MergeOptions options, List<MergeConflict> conflicts, bool source)
        {
            conflicts.Add(c);
            switch (options.Policy)
            {
                case ConflictPolicy.PreferSource: c.Resolution = c.SourceValue; c.Resolved = true; return true;
                case ConflictPolicy.PreferTarget: c.Resolution = c.TargetValue; c.Resolved = true; return false;
                case ConflictPolicy.Custom:
                    if (options.Resolver == null) throw new InvalidOperationException("ConflictPolicy.Custom needs a Resolver.");
                    c.Resolution = options.Resolver(c); c.Resolved = true;
                    return Equals(c.Resolution, c.SourceValue) && !Equals(c.SourceValue, c.TargetValue);
                default: return false;   // Fail: unresolved, blocks the seed
            }
        }

        // ── rows ───────────────────────────────────────────────────

        /// <summary>
        /// Without a copy of the previous seed, the record still knows which keys were delivered: a seed row whose key was
        /// delivered before and is gone from the context was deleted by the user, and is not brought back (by default).
        /// </summary>
        private static void KeepDeletedRows(Item it, SeedRecord previous, MergeOptions options, List<MergeConflict> conflicts)
        {
            if (previous == null || !previous.Delivered.TryGetValue(it.Seed.Name, out var delivered)) return;
            foreach (var kv in it.Write.Collections)
            {
                if (!delivered.TryGetValue(kv.Key, out var keys) || !it.Before.Collections.TryGetValue(kv.Key, out var bc)) continue;
                foreach (var r in kv.Value.Records.ToList())
                {
                    if (bc.TryGet(r.Key, out _) || !keys.Contains(KeyHash(r.Key))) continue;
                    var c = new MergeConflict(ConflictKind.DeleteModify, it.Seed.Name, Coll(it.Seed, kv.Key), r.Key, null, null, null, r);
                    conflicts.Add(c);
                    bool bringBack;
                    switch (options.Policy)
                    {
                        case ConflictPolicy.PreferSource: c.Resolution = r; c.Resolved = true; bringBack = true; break;
                        case ConflictPolicy.PreferTarget: c.Resolved = true; bringBack = false; break;
                        case ConflictPolicy.Custom: c.Resolution = options.Resolver(c); c.Resolved = true; bringBack = c.Resolution != null; break;
                        default: bringBack = false; break;
                    }
                    if (!bringBack) { kv.Value.Remove(r.Key); it.Report.KeptDeleted++; }
                }
            }
        }

        /// <summary>
        /// Unique values checked on the final state in memory. A seed row taking a value a row of the device's holds is a
        /// conflict: the user's row wins by default (the seed's change to that row is not applied, a new seed row is
        /// skipped). Duplicates the seed brings by itself block the seed.
        /// </summary>
        private static void SettleUnique(Item it, MergeOptions options, List<MergeConflict> conflicts, List<string> problems)
        {
            foreach (var kv in it.Write.Collections)
            {
                var uniques = kv.Value.Schema.Fields.Where(f => f.Unique).ToList();
                if (uniques.Count == 0) continue;
                RecordCollection bc = null;
                it.Original?.Collections.TryGetValue(kv.Key, out bc);
                if (bc != null && bc.Schema.ToJson().ToJson() != kv.Value.Schema.ToJson().ToJson()) it.Before?.Collections.TryGetValue(kv.Key, out bc);
                RecordCollection sc = null;
                it.Compared?.Collections.TryGetValue(kv.Key, out sc);
                bool IsUser(DataRecord r) => bc != null && bc.TryGet(r.Key, out var b) && b.ContentEquals(r);
                for (int pass = 0; pass < 8; pass++)
                {
                    bool changed = false;
                    foreach (var f in uniques)
                    {
                        var clashes = kv.Value.Records.Where(r => r[f.Name] != null).GroupBy(r => r[f.Name], ValueEqualityComparer.Instance).Where(g => g.Count() > 1).ToList();
                        foreach (var g in clashes)
                        {
                            var user = g.Where(IsUser).ToList();
                            var seeded = g.Where(r => !IsUser(r)).ToList();
                            if (user.Count != 1)
                            {
                                problems.Add($"dataset '{it.Seed.Name}': unique field '{f.Name}' would hold the same value in {g.Count()} rows of the seed");
                                return;
                            }
                            foreach (var sr in seeded)
                            {
                                bool sensitive = f.HasRole(FieldRoles.Sensitive);
                                var c = new MergeConflict(ConflictKind.Constraint, it.Seed.Name, Coll(it.Seed, kv.Key), sr.Key, f.Name, null,
                                    sensitive ? null : user[0][f.Name], sensitive ? null : sr[f.Name]);
                                conflicts.Add(c);
                                bool seedWins;
                                switch (options.Policy)
                                {
                                    case ConflictPolicy.PreferSource: c.Resolution = sr; c.Resolved = true; seedWins = true; break;
                                    case ConflictPolicy.PreferTarget: c.Resolution = user[0]; c.Resolved = true; seedWins = false; break;
                                    case ConflictPolicy.Custom: c.Resolution = options.Resolver(c); c.Resolved = true; seedWins = c.Resolution is DataRecord dr && dr.Key.Equals(sr.Key); break;
                                    default: seedWins = false; continue;   // Fail: unresolved, blocks the seed
                                }
                                if (seedWins)
                                {
                                    // The seed's row stands; the user's row goes back to the seed's version, or goes.
                                    var u = user[0];
                                    if (sc != null && sc.TryGet(u.Key, out var su)) kv.Value.Put(su); else kv.Value.Remove(u.Key);
                                }
                                else if (bc != null && bc.TryGet(sr.Key, out var old)) kv.Value.Put(old);
                                else kv.Value.Remove(sr.Key);
                                changed = true;
                            }
                        }
                    }
                    if (!changed) break;
                }
            }
        }

        /// <summary>Row counts of one dataset: what the write changes relative to the context, and where the user's version stays.</summary>
        private static void Count(Item it, List<MergeConflict> conflicts)
        {
            var r = it.Report;
            r.Conflicted = conflicts.Where(c => c.Dataset == it.Seed.Name).Select(c => c.Key.HasValue ? (object)c.Key.Value : c.Field ?? "").Distinct().Count();
            if (it.Before == null || it.Compared == null) return;
            var after = it.Write ?? it.Before;
            int ins = 0, upd = 0, del = 0, kept = 0;
            foreach (var kv in it.Before.Collections)
            {
                var bc = kv.Value;
                after.Collections.TryGetValue(kv.Key, out var ac);
                it.Compared.Collections.TryGetValue(kv.Key, out var sc);
                RecordCollection basec = null;
                it.Base?.Collections.TryGetValue(kv.Key, out basec);
                if (ac != null && !ReferenceEquals(after, it.Before))
                {
                    foreach (var a in ac.Records) { if (!bc.TryGet(a.Key, out var b)) ins++; else if (!b.ContentEquals(a)) upd++; }
                    foreach (var b in bc.Records) if (!ac.TryGet(b.Key, out _)) del++;
                }
                if (sc == null) continue;
                var keys = new HashSet<RowKey>(sc.Records.Select(x => x.Key));
                if (basec != null) keys.UnionWith(basec.Records.Select(x => x.Key));
                foreach (var k in keys)
                {
                    DataRecord a = null;
                    ac?.TryGet(k, out a);
                    sc.TryGet(k, out var s);
                    if (!Same(a, s)) kept++;
                }
            }
            r.Inserted = ins; r.Updated = upd; r.Deleted = del; r.Kept = kept;
        }

        private static bool Same(DataRecord a, DataRecord b) => a == null ? b == null : b != null && a.ContentEquals(b);

        private static string Coll(DatasetState d, string c) => d.Stored.Kind == "table" ? null : c;

        /// <summary>
        /// Sensitive fields the acting principal may not read are masked for it; a seed must not wipe them: where the write
        /// would set such a field to nothing and the context has a value, the value stays.
        /// </summary>
        private static int KeepMasked(DataContext context, Item it)
        {
            int kept = 0;
            foreach (var kv in it.Write.Collections)
            {
                if (!it.Before.Collections.TryGetValue(kv.Key, out var bc) || bc.Schema.ToJson().ToJson() != kv.Value.Schema.ToJson().ToJson()) continue;
                var masked = context.Security.MaskedFields(it.Target.Name, kv.Value.Schema);
                if (masked.Count == 0) continue;
                var idx = kv.Value.Schema.Fields.Select((f, i) => (f, i)).Where(x => masked.Contains(x.f.Name)).Select(x => x.i).ToList();
                foreach (var w in kv.Value.Records.ToList())
                {
                    if (!bc.TryGet(w.Key, out var b)) continue;
                    object[] values = null;
                    foreach (var i in idx)
                        if (w[i] == null && b[i] != null) { values ??= w.CopyValues(); values[i] = b[i]; kept++; }
                    if (values != null) kv.Value.Put(new DataRecord(w.Schema, w.Key, values));
                }
            }
            return kept;
        }

        // ── states ─────────────────────────────────────────────────

        private static DatasetState Fresh(DatasetState s, string name)
            => new DatasetState(new StoredDataset(Guid.NewGuid().ToString("N"), name, s.Stored.Kind, s.Version, s.Stored.Definition),
                s.Collections.ToDictionary(kv => kv.Key, kv => kv.Value.Fork(), StringComparer.Ordinal));

        /// <summary>A state with the identity (id, name, version, definition) of <paramref name="like"/> and the given collections.</summary>
        private static DatasetState Rekey(DatasetState like, IReadOnlyDictionary<string, RecordCollection> collections)
            => new DatasetState(new StoredDataset(like.Id, like.Name, like.Stored.Kind, like.Version, like.Stored.Definition), collections);

        private static DatasetState Empty(DatasetState like)
            => Rekey(like, like.Collections.ToDictionary(kv => kv.Key, kv => new RecordCollection(kv.Key, kv.Value.Schema), StringComparer.Ordinal));

        /// <summary>Field names and types per collection, ignoring order, nullability and descriptions; and the same key.</summary>
        private static bool SameFields(DatasetState a, DatasetState b)
        {
            if (!a.Collections.Keys.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(b.Collections.Keys.OrderBy(k => k, StringComparer.Ordinal))) return false;
            foreach (var kv in a.Collections)
            {
                var fa = kv.Value.Schema.Fields; var fb = b.Collections[kv.Key].Schema.Fields;
                if (fa.Count != fb.Count) return false;
                foreach (var f in fa)
                {
                    int i = b.Collections[kv.Key].Schema.IndexOf(f.Name);
                    if (i < 0 || !fb[i].Type.Equals(f.Type)) return false;
                }
                if (!kv.Value.Schema.PrimaryKey.SequenceEqual(b.Collections[kv.Key].Schema.PrimaryKey)) return false;
            }
            return true;
        }

        /// <summary>
        /// The seed's records in the schema of the context's dataset (fields by name). With <paramref name="fill"/>, fields
        /// the seed does not have take the context's value: the seed has no say in them.
        /// </summary>
        private static DatasetState As(DatasetState s, DatasetState like, DataContext context, bool fill)
            => Rekey(like, like.Collections.ToDictionary(kv => kv.Key,
                kv => s.Collections.TryGetValue(kv.Key, out var sc) ? Project(sc, kv.Value.Schema, null, like.Name, context, skipBad: false, fill ? kv.Value : null)
                                                                    : new RecordCollection(kv.Key, kv.Value.Schema),
                StringComparer.Ordinal));

        /// <summary>The previous seed (the merge base) in the context's schema: converted like the context's table; fields it lacks take the context's value. Null when it cannot be.</summary>
        private static DatasetState BaseAs(DatasetState baseline, DatasetState like, DataContext context, string migrationName)
        {
            var collections = new Dictionary<string, RecordCollection>(StringComparer.Ordinal);
            foreach (var kv in like.Collections)
            {
                if (!baseline.Collections.TryGetValue(kv.Key, out var bc)) { collections[kv.Key] = new RecordCollection(kv.Key, kv.Value.Schema); continue; }
                Func<IReadOnlyDictionary<string, object>, Dictionary<string, object>> transform = null;
                bool same = bc.Schema.Fields.All(f => kv.Value.Schema.IndexOf(f.Name) is int i && (i < 0 || kv.Value.Schema.Fields[i].Type.Equals(f.Type)));
                if (!same)
                {
                    if (like.Stored.Kind != "table" || !bc.Schema.PrimaryKey.SequenceEqual(kv.Value.Schema.PrimaryKey)) return null;
                    var m = new SchemaMigration(migrationName, "base");
                    foreach (var f in bc.Schema.Fields)
                    {
                        int i = kv.Value.Schema.IndexOf(f.Name);
                        if (i >= 0 && !kv.Value.Schema.Fields[i].Type.Equals(f.Type)) m.Convert(f.Name, kv.Value.Schema.Fields[i].Type);
                    }
                    try { transform = m.Plan(context, like.Name, bc.Schema).Transform; }
                    catch (ConstraintViolationException) { return null; }
                }
                collections[kv.Key] = Project(bc, kv.Value.Schema, transform, like.Name, context, skipBad: true, kv.Value);
            }
            return Rekey(like, collections);
        }

        /// <summary>
        /// Records of <paramref name="from"/> in schema <paramref name="to"/>: fields by name; a field <paramref name="from"/>
        /// lacks, or whose value does not fit, takes the value of the same row in <paramref name="fill"/> (else nothing).
        /// </summary>
        private static RecordCollection Project(RecordCollection from, Schema to, Func<IReadOnlyDictionary<string, object>, Dictionary<string, object>> transform,
            string dataset, DataContext context, bool skipBad, RecordCollection fill)
        {
            var c = new RecordCollection(from.Name, to);
            var missing = to.Fields.Where(f => from.Schema.IndexOf(f.Name) < 0).Select(f => f.Name).ToList();
            foreach (var r in from.Records)
            {
                try
                {
                    IReadOnlyDictionary<string, object> input = transform != null ? transform(r.ToDictionary()) : r.ToDictionary();
                    var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                    var unfit = new List<string>();
                    foreach (var f in to.Fields)
                    {
                        if (!input.TryGetValue(f.Name, out var v) || missing.Contains(f.Name)) continue;
                        if (v == null || DataValues.TryNormalize(v, f.Type, out var nv, out _, context.Types)) dict[f.Name] = v;
                        else if (fill != null) unfit.Add(f.Name);
                        else dict[f.Name] = v;   // BuildValues reports it
                    }
                    var key = to.HasPrimaryKey ? RecordFactory.KeyFromValues(to, to.Fields.Select(f => dict.TryGetValue(f.Name, out var v) ? v : null).ToArray()) : r.Key;
                    if (to.HasPrimaryKey) key = RecordFactory.NormalizeKey(to, key.Parts.ToArray(), context.Types);
                    if (fill != null && fill.TryGet(key, out var same))
                        foreach (var f in missing.Concat(unfit)) dict[f] = same[f];
                    var values = RecordFactory.BuildValues(dataset, to, dict, null, context.Types);
                    c.Put(new DataRecord(to, to.HasPrimaryKey ? RecordFactory.KeyFromValues(to, values) : r.Key, values));
                }
                catch (Exception ex) when (skipBad && (ex is ConstraintViolationException || ex is ArgumentException)) { }   // a base row that cannot be read: treated as not seeded before
            }
            c.SetSequence(from.Sequence);
            return c;
        }

        /// <summary>The context's table after a migration, in memory (the same plan <see cref="DataTable.Migrate"/> runs).</summary>
        private static DatasetState Migrated(DataContext context, DatasetState before, SchemaMigration m)
        {
            var rows = before.Collections[DataTable.RowsCollection];
            var (schema, transform) = m.Plan(context, before.Name, rows.Schema);
            var c = new RecordCollection(rows.Name, schema);
            foreach (var r in rows.Records)
                c.Put(new DataRecord(schema, r.Key, RecordFactory.BuildValues(before.Name, schema, transform(r.ToDictionary()), null, context.Types)));
            c.SetSequence(rows.Sequence);
            return new DatasetState(before.Stored, new Dictionary<string, RecordCollection>(StringComparer.Ordinal) { [DataTable.RowsCollection] = c });
        }

        // ── baselines and records ──────────────────────────────────

        private static DatasetState Baseline(DataContext context, string source, string dataset)
            => context.Datasets.TryGet(BaselineDataset(source, dataset), out var d) ? DatasetState.Capture(d) : null;

        private static string KeyHash(RowKey key)
            => ContentManifest.Sha256Hex(Encoding.UTF8.GetBytes(key.ToStorageString())).Substring(0, 16);

        /// <summary>
        /// The record: fingerprint and options, datasets delivered (so far), the seed's schemas and the keys of the rows it
        /// delivered (16 hex digits of SHA-256 each), so a later seed knows what the user removed even without a baseline.
        /// </summary>
        private static void WriteRecord(DataContext context, string source, SeedReport report, SeedRecord previous, SeedOptions options, List<Item> items)
        {
            if (!context.Datasets.TryGet(RecordDataset, out var d))
            {
                var schema = Schema.Builder().Key("source", DataType.String).Add("fingerprint", DataType.String).Add("options", DataType.String)
                    .Add("content_version", DataType.String).Add("policy", DataType.String).Add("applied_at", DataType.Timestamp)
                    .Add("datasets", DataType.String).Add("schemas", DataType.String).Add("delivered", DataType.String)
                    .Add("previous_fingerprint", DataType.String).Add("previous_version", DataType.String).Add("applications", DataType.Int64).Build();
                d = context.Datasets.CreateTable(RecordDataset, schema, "Seeds applied to this context (DataSeed); internal");
            }
            var seeded = new SortedSet<string>(previous?.Datasets ?? Array.Empty<string>(), StringComparer.Ordinal);
            var schemas = new SortedDictionary<string, Dictionary<string, Schema>>(previous?.Schemas ?? new Dictionary<string, Dictionary<string, Schema>>(), StringComparer.Ordinal);
            var delivered = new SortedDictionary<string, Dictionary<string, HashSet<string>>>(previous?.Delivered ?? new Dictionary<string, Dictionary<string, HashSet<string>>>(), StringComparer.Ordinal);
            foreach (var it in items.Where(i => i.Delivered))
            {
                seeded.Add(it.Seed.Name);
                schemas[it.Seed.Name] = it.Seed.Collections.ToDictionary(kv => kv.Key, kv => kv.Value.Schema, StringComparer.Ordinal);
                if (!delivered.TryGetValue(it.Seed.Name, out var per)) delivered[it.Seed.Name] = per = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var kv in it.Seed.Collections)
                {
                    if (!per.TryGetValue(kv.Key, out var set)) per[kv.Key] = set = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var r in kv.Value.Records) set.Add(KeyHash(r.Key));
                }
            }
            var sj = JsonNode.Object();
            foreach (var kv in schemas)
            {
                var o = JsonNode.Object();
                foreach (var c in kv.Value.OrderBy(x => x.Key, StringComparer.Ordinal)) o.Set(c.Key, c.Value.ToJson(context.Types));
                sj.Set(kv.Key, o);
            }
            var dj = JsonNode.Object();
            foreach (var kv in delivered)
            {
                var o = JsonNode.Object();
                foreach (var c in kv.Value.OrderBy(x => x.Key, StringComparer.Ordinal)) o.Set(c.Key, string.Join(" ", c.Value.OrderBy(h => h, StringComparer.Ordinal)));
                dj.Set(kv.Key, o);
            }
            ((DataTable)d).Upsert(new Dictionary<string, object>
            {
                ["source"] = source, ["fingerprint"] = report.Fingerprint, ["options"] = options.Signature, ["content_version"] = report.ContentVersion,
                ["policy"] = report.Policy.ToString(), ["applied_at"] = DateTimeOffset.UtcNow,
                ["datasets"] = JsonNode.Array(seeded.Select(JsonNode.From)).ToJson(), ["schemas"] = sj.ToJson(), ["delivered"] = dj.ToJson(),
                ["previous_fingerprint"] = previous?.Fingerprint, ["previous_version"] = previous?.ContentVersion, ["applications"] = (previous?.Applications ?? 0) + 1
            }, new WriteOptions { Source = "seed:" + source });
        }
    }
}
