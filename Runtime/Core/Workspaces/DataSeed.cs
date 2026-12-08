using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>How <see cref="DataSeed.ApplyAsync"/> treats datasets the context already has (DX K4, decision D4).</summary>
    public enum SeedPolicy
    {
        /// <summary>The default: create datasets the context does not have; leave existing ones exactly as they are.</summary>
        IfMissing,

        /// <summary>The seed's datasets replace the context's (rows and schema): edits made on the device to them are lost.</summary>
        Replace,

        /// <summary>
        /// Three-way merge, field by field: the base is the seed applied last time, one side the context's data (the
        /// user's edits), the other the new seed. Fields only the seed changed are taken; fields only the user changed
        /// are kept; both changed differently is a conflict settled by <see cref="SeedOptions.Merge"/> (default: the user's data wins).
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
        /// When the seed's schema of a table differs from the context's, migrate the context's table (fields added,
        /// dropped, converted; <see cref="SchemaDesign.MigrationTo"/>) before merging. On by default; off, such a dataset blocks the seed.
        /// </summary>
        public bool MigrateSchemas { get; set; } = true;

        /// <summary>
        /// Keep a copy of the seeded values as the base of the next <see cref="SeedPolicy.UpgradeMerge"/> (internal datasets
        /// <c>_datacore_seed/{source}/{dataset}</c>; one per dataset, replaced on every apply). On by default: without it a
        /// later upgrade cannot tell the user's edits from the old seed, and every differing field becomes a conflict.
        /// </summary>
        public bool KeepBaseline { get; set; } = true;

        /// <summary>Apply even if this content (same fingerprint, same policy) was applied already.</summary>
        public bool Force { get; set; }

        /// <summary>
        /// Connect the connections the seed brings (they may read files, the network and credentials). Off by default:
        /// they are registered detached; connect them with <c>context.Sources.ConnectAllAsync()</c>.
        /// </summary>
        public bool ConnectSources { get; set; }

        /// <summary>Connectors by name for the seed's connections (then <c>context.Connectors</c>, then <see cref="DataDefinitions.ConnectorFactories"/>).</summary>
        public Func<string, IDataConnector> Connectors { get; set; }

        internal SeedOptions Clone() => (SeedOptions)MemberwiseClone();
    }

    public enum SeedStatus
    {
        /// <summary>The seed was applied (possibly changing nothing) and recorded.</summary>
        Applied,
        /// <summary>The same content was applied before with the same policy: nothing was read beyond its fingerprint and nothing written.</summary>
        Unchanged,
        /// <summary>Nothing was applied or recorded: an unresolved conflict or a dataset that could not be seeded (see the problems).</summary>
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
        /// <summary>Merged or replaced, but nothing had to change.</summary>
        Unchanged,
        /// <summary>Left as it is (it exists and the policy is <see cref="SeedPolicy.IfMissing"/>, or the user removed it).</summary>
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

        /// <summary>Rows with at least one conflict (resolved or not).</summary>
        public int Conflicted { get; internal set; }

        /// <summary>Masked (sensitive) values the seed would have overwritten with nothing, kept instead.</summary>
        public int MaskedKept { get; internal set; }

        /// <summary>A previous seed was recorded for this dataset (the base of the merge).</summary>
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

        /// <summary>The datasets the seed held.</summary>
        public IReadOnlyList<string> Datasets { get; internal set; } = Array.Empty<string>();

        public string PreviousFingerprint { get; internal set; }
        public string PreviousContentVersion { get; internal set; }

        /// <summary>How many times content from this source was applied (unchanged seeds are not counted).</summary>
        public long Applications { get; internal set; }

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
    /// and policy did not change since it was last applied writes nothing, so it can run on every start.
    /// <para>
    /// Seeding never connects a source or uses a credential unless <see cref="SeedOptions.ConnectSources"/> is set.
    /// It is a write: it needs <c>Write</c> on <c>_datacore_seed</c> (and <c>Create</c>/<c>Write</c> on the datasets it
    /// creates or changes) under the context's policies, and is audited. Masked (sensitive) values are never overwritten with nothing.
    /// </para>
    /// <para>
    /// The base of <see cref="SeedPolicy.UpgradeMerge"/> is a copy of the values seeded last time (see
    /// <see cref="SeedOptions.KeepBaseline"/>): it costs as much storage as the seed's data, at most one copy per
    /// dataset, and survives app updates that replace the seed file itself.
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
        public const string RecordDataset = "_datacore_seed";

        /// <summary>The internal dataset holding the base of the next merge for a seeded dataset.</summary>
        public static string BaselineDataset(string source, string dataset) => RecordDataset + "/" + source + "/" + dataset;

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
            if (!options.Force && previous != null && previous.Fingerprint == input.Fingerprint && previous.Policy == options.Policy)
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
                    try { items = ApplyData(context, source, loaded, options, report); break; }
                    catch (DataConflictException) when (attempt < 8) { }   // written meanwhile: plan again
                }
                if (items == null) { report.Status = SeedStatus.Blocked; return report; }

                if (!loaded.SchemaOnly) UpdateBaselines(context, source.Name, items, previous, options);
                var defs = loaded.Definitions;
                if (defs != null && (defs.Queries.Count > 0 || defs.Dataflows.Count > 0 || defs.Connections.Count > 0))
                {
                    var problems = await defs.ApplyAsync(context, options.Connectors, ct, connectSources: options.ConnectSources).ConfigureAwait(false);
                    report.ProblemList.AddRange(problems.Select(p => "definitions: " + p));
                }
                Record(context, source.Name, report, previous, loaded.States.Select(s => s.Name).ToList());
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
            if (!context.Datasets.TryGet(RecordDataset, out var d) || !(d is DataTable t) || sourceName == null) return null;
            var r = t.Find(sourceName);
            if (r == null) return null;
            string S(string f) => r.Schema.Contains(f) ? r[f] as string : null;
            return new SeedRecord
            {
                Source = sourceName, Fingerprint = S("fingerprint"), ContentVersion = S("content_version"),
                Policy = Enum.TryParse<SeedPolicy>(S("policy"), out var p) ? p : SeedPolicy.IfMissing,
                AppliedAt = r["applied_at"] is DateTimeOffset at ? at : default,
                Datasets = S("datasets") is string ds ? JsonNode.Parse(ds).Items.Select(i => i.AsString()).ToList() : (IReadOnlyList<string>)Array.Empty<string>(),
                PreviousFingerprint = S("previous_fingerprint"), PreviousContentVersion = S("previous_version"),
                Applications = r["applications"] is long n ? n : 0
            };
        }

        /// <summary>Every seed record of the context.</summary>
        public static IReadOnlyList<SeedRecord> Records(DataContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (!context.Datasets.TryGet(RecordDataset, out var d) || !(d is DataTable t)) return Array.Empty<SeedRecord>();
            return t.Records.Select(r => Recorded(context, r["source"] as string)).Where(x => x != null).ToList();
        }

        /// <summary>
        /// Forgets a source: removes its record and its baselines (the data seeded stays). The next apply is a first seed again.
        /// </summary>
        public static bool Forget(DataContext context, string sourceName)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (!context.Datasets.TryGet(RecordDataset, out var d) || !(d is DataTable t) || t.Find(sourceName) == null) return false;
            context.Security.Demand(DataAction.Write, "dataset", RecordDataset, audit: true);
            var prefix = RecordDataset + "/" + sourceName + "/";
            foreach (var b in context.Datasets.All.Where(x => x.Name.StartsWith(prefix, StringComparison.Ordinal)).Select(x => x.Name).ToList()) context.Drop(b);
            t.Delete(sourceName);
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

        // ── applying ───────────────────────────────────────────────

        private sealed class Item
        {
            public DatasetState Seed;
            public SeedDatasetReport Report;
            public Dataset Target;
            public DatasetState Before;       // the context's state (migrated in memory when the seed's schema differs)
            public DatasetState Compared;     // the seed as the context's schema (what "the seed's version" of a row is)
            public DatasetState Base;         // the merge base, as the context's schema
            public SchemaMigration Migration; // run on the context's table before writing
            public long Version;              // version the plan was made against
            public DatasetState Write;
            public bool Create;
            public bool StoreBaseline;
        }

        /// <summary>Plans every dataset, then (if nothing blocks) migrates and writes. Null when blocked (reasons in the report).</summary>
        private static List<Item> ApplyData(DataContext context, ContentSource source, LoadedContent loaded, SeedOptions options, SeedReport report)
        {
            var items = new List<Item>();
            var conflicts = new List<MergeConflict>();
            var problems = new List<string>();
            var migrations = new List<SeedMigration>();
            var mergeOptions = options.Merge ?? new MergeOptions { Policy = ConflictPolicy.PreferTarget };
            var mb = new Dictionary<string, DatasetState>(StringComparer.Ordinal);
            var mt = new Dictionary<string, DatasetState>(StringComparer.Ordinal);
            var ms = new Dictionary<string, DatasetState>(StringComparer.Ordinal);
            string migrationName = "seed:" + source.Name + ":" + (report.Fingerprint ?? "").Replace("sha256:", "").Substring(0, Math.Min(16, (report.Fingerprint ?? "").Replace("sha256:", "").Length));

            foreach (var s in loaded.States)
            {
                var it = new Item { Seed = s, Report = new SeedDatasetReport(s.Name) };
                items.Add(it);
                void Fail(string why) { it.Report.Action = SeedAction.Failed; it.Report.Note = why; problems.Add($"dataset '{s.Name}': {why}"); }
                var baseline = loaded.SchemaOnly ? null : Baseline(context, source.Name, s.Name);
                it.Report.HadBaseline = baseline != null;

                if (!context.Datasets.TryGet(s.Name, out var d))
                {
                    if (options.Policy == SeedPolicy.UpgradeMerge && baseline != null)
                    {
                        // Seeded before and removed on the device since: a choice of the user's, settled like any conflict.
                        var c = new MergeConflict(ConflictKind.Dataset, s.Name, null, null, null, "seeded", "dropped", "seeded");
                        conflicts.Add(c);
                        switch (mergeOptions.Policy)
                        {
                            case ConflictPolicy.PreferSource: c.Resolution = s; c.Resolved = true; break;
                            case ConflictPolicy.PreferTarget: c.Resolution = null; c.Resolved = true; break;
                            case ConflictPolicy.Custom:
                                if (mergeOptions.Resolver == null) throw new InvalidOperationException("ConflictPolicy.Custom needs a Resolver.");
                                c.Resolution = mergeOptions.Resolver(c); c.Resolved = true; break;
                        }
                        if (!c.Resolved) { it.Report.Action = SeedAction.Skipped; it.Report.Note = "removed on the device (unresolved)"; continue; }
                        if (c.Resolution == null) { it.Report.Action = SeedAction.Skipped; it.Report.Note = "removed on the device; not recreated"; continue; }
                    }
                    it.Create = true;
                    it.Write = Fresh(s);
                    it.Report.Action = SeedAction.Created;
                    it.Report.Inserted = s.Collections.Values.Sum(c => c.Count);
                    it.StoreBaseline = true;
                    continue;
                }

                var before = DatasetState.Capture(d);
                it.Target = d; it.Before = before; it.Version = before.Version;
                if (before.Stored.Kind != s.Stored.Kind) { Fail($"the seed has a {s.Stored.Kind}, the context a {before.Stored.Kind}"); continue; }
                if (options.Policy == SeedPolicy.IfMissing) { it.Report.Action = SeedAction.Skipped; it.Report.Note = "exists (IfMissing)"; continue; }

                bool sameFields = SameFields(before, s);
                bool migrate = !sameFields && (options.Policy == SeedPolicy.UpgradeMerge || loaded.SchemaOnly);
                if (migrate)
                {
                    if (s.Stored.Kind != "table") { Fail("the seed changes the graph's schema; graph schemas are not migrated (use Replace)"); continue; }
                    if (!options.MigrateSchemas) { Fail("the seed's schema differs and MigrateSchemas is off"); continue; }
                    var oldSchema = before.SchemaOf(DataTable.RowsCollection);
                    var newSchema = s.SchemaOf(DataTable.RowsCollection);
                    if (!oldSchema.PrimaryKey.SequenceEqual(newSchema.PrimaryKey)) { Fail("the seed changes the primary key; records cannot be matched (use Replace)"); continue; }
                    var m = SchemaDesign.MigrationTo(oldSchema, newSchema, migrationName);
                    try { it.Before = Migrated(context, before, m); }
                    catch (ConstraintViolationException ex) { Fail("the schema cannot be migrated: " + ex.Message); continue; }
                    it.Migration = m;
                    migrations.Add(new SeedMigration(s.Name, m, SchemaCompatibility.Compare(oldSchema, it.Before.SchemaOf(DataTable.RowsCollection))));
                }
                if (loaded.SchemaOnly)
                {
                    it.Report.Action = it.Migration != null ? SeedAction.Merged : SeedAction.Unchanged;
                    continue;
                }

                if (options.Policy == SeedPolicy.Replace)
                {
                    try
                    {
                        if (sameFields)
                        {
                            it.Compared = As(s, it.Before, context);
                            it.Write = it.Compared;
                        }
                        else
                        {
                            it.Compared = Rekey(s, it.Before, s.Collections.ToDictionary(kv => kv.Key, kv => kv.Value.Fork(), StringComparer.Ordinal));
                            it.Write = it.Compared;
                            foreach (var kv in s.Collections)
                                if (before.Collections.TryGetValue(kv.Key, out var bc))
                                    migrations.Add(new SeedMigration(s.Name, null, SchemaCompatibility.Compare(bc.Schema, kv.Value.Schema)));
                        }
                    }
                    catch (ConstraintViolationException ex) { Fail(ex.Message); continue; }
                    it.Report.Action = SeedAction.Replaced;
                    it.StoreBaseline = true;
                    continue;
                }

                // UpgradeMerge: base, user and seed, all in the context's (possibly migrated) schema.
                try { it.Compared = As(s, it.Before, context); }
                catch (ConstraintViolationException ex) { Fail(ex.Message); continue; }
                it.Base = baseline != null ? BaseAs(baseline, it.Before, context, migrationName, out var dropped) : Empty(it.Before);
                if (baseline != null && it.Base == null) { it.Base = Empty(it.Before); it.Report.HadBaseline = false; it.Report.Note = "the previous seed could not be read in this schema; merged as a first seed"; }
                if (baseline == null) it.Report.Note = "no previous seed recorded; merged as a first seed (rows that differ are conflicts)";
                if (s.Stored.Kind == "table" && !s.SchemaOf(DataTable.RowsCollection).HasPrimaryKey && baseline != null)
                    problems.Add($"dataset '{s.Name}' has no primary key: rows are matched by position (give the seed a key)");
                it.Report.Action = SeedAction.Merged;
                it.StoreBaseline = true;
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

            foreach (var it in items.Where(i => i.Target != null && i.Write != null)) it.Report.MaskedKept = KeepMasked(context, it);
            foreach (var it in items) Count(it, conflicts);
            foreach (var it in items.Where(i => i.Report.Action == SeedAction.Merged && i.Write == null && i.Migration == null)) it.Report.Action = SeedAction.Unchanged;

            report.DatasetList.Clear(); report.DatasetList.AddRange(items.Select(i => i.Report));
            report.ConflictList.Clear(); report.ConflictList.AddRange(conflicts);
            report.MigrationList.Clear(); report.MigrationList.AddRange(migrations);
            foreach (var p in problems) if (!report.ProblemList.Contains(p)) report.ProblemList.Add(p);
            if (problems.Count > 0 && items.Any(i => i.Report.Action == SeedAction.Failed)) return null;
            if (conflicts.Any(c => !c.Resolved))
            {
                report.ProblemList.Add($"{conflicts.Count(c => !c.Resolved)} unresolved conflict(s) (MergeOptions.Policy is {mergeOptions.Policy}); nothing applied");
                return null;
            }

            // Write: datasets to create are checked by policy first; schema migrations run before the rows are written.
            foreach (var it in items.Where(i => i.Create)) context.Security.Demand(DataAction.Create, "dataset", it.Seed.Name, audit: true);
            var expected = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var it in items.Where(i => i.Target != null && (i.Write != null || i.Migration != null)))
            {
                if (it.Target.Version != it.Version) throw new DataConflictException(it.Target.Name, it.Version, it.Target.Version);
                if (it.Migration != null && it.Migration.Steps.Count > 0)
                {
                    var changes = ((DataTable)it.Target).Migrate(it.Migration, new WriteOptions { Source = "seed:" + source.Name });
                    var i = report.MigrationList.FindIndex(m => m.Dataset == it.Seed.Name && m.Migration == it.Migration);
                    if (i >= 0) report.MigrationList[i] = new SeedMigration(it.Seed.Name, it.Migration, changes);
                }
                if (it.Write != null) expected[it.Target.Id] = it.Target.Version;
            }
            var writes = items.Where(i => i.Write != null).Select(i => i.Write).ToList();
            if (writes.Count > 0)
            {
                try { StateWriter.Apply(context, writes, null, source: "seed:" + source.Name, expected: expected); }
                catch (ConstraintViolationException ex)
                {
                    report.ProblemList.Add("the seed breaks a constraint; no rows written: " + ex.Message);
                    return null;
                }
            }
            return items;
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

        private static DatasetState Fresh(DatasetState s)
            => new DatasetState(new StoredDataset(Guid.NewGuid().ToString("N"), s.Name, s.Stored.Kind, s.Version, s.Stored.Definition),
                s.Collections.ToDictionary(kv => kv.Key, kv => kv.Value.Fork(), StringComparer.Ordinal));

        /// <summary>A state with the identity (id, name, version, definition) of <paramref name="like"/> and the given collections.</summary>
        private static DatasetState Rekey(DatasetState s, DatasetState like, IReadOnlyDictionary<string, RecordCollection> collections)
            => new DatasetState(new StoredDataset(like.Id, like.Name, like.Stored.Kind, like.Version, like.Stored.Definition), collections);

        private static DatasetState Empty(DatasetState like)
            => Rekey(like, like, like.Collections.ToDictionary(kv => kv.Key, kv => new RecordCollection(kv.Key, kv.Value.Schema), StringComparer.Ordinal));

        /// <summary>Field names and types per collection, ignoring order, nullability and descriptions.</summary>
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

        /// <summary>The seed's records in the schema of the context's dataset (fields by name). Throws <see cref="ConstraintViolationException"/> when a record does not fit.</summary>
        private static DatasetState As(DatasetState s, DatasetState like, DataContext context)
            => Rekey(s, like, like.Collections.ToDictionary(kv => kv.Key,
                kv => s.Collections.TryGetValue(kv.Key, out var sc) ? Project(sc, kv.Value.Schema, null, like.Name, context, skipBad: false) : new RecordCollection(kv.Key, kv.Value.Schema),
                StringComparer.Ordinal));

        /// <summary>The previous seed (the merge base) in the context's schema: migrated like the context's table when its fields differ. Null when it cannot be.</summary>
        private static DatasetState BaseAs(DatasetState baseline, DatasetState like, DataContext context, string migrationName, out int dropped)
        {
            dropped = 0;
            var collections = new Dictionary<string, RecordCollection>(StringComparer.Ordinal);
            foreach (var kv in like.Collections)
            {
                if (!baseline.Collections.TryGetValue(kv.Key, out var bc)) { collections[kv.Key] = new RecordCollection(kv.Key, kv.Value.Schema); continue; }
                Func<IReadOnlyDictionary<string, object>, Dictionary<string, object>> transform = null;
                bool same = bc.Schema.Fields.Count == kv.Value.Schema.Fields.Count && bc.Schema.Fields.All(f => kv.Value.Schema.IndexOf(f.Name) is int i && i >= 0 && kv.Value.Schema.Fields[i].Type.Equals(f.Type));
                if (!same)
                {
                    if (like.Stored.Kind != "table" || !bc.Schema.PrimaryKey.SequenceEqual(kv.Value.Schema.PrimaryKey)) return null;
                    try { transform = SchemaDesign.MigrationTo(bc.Schema, kv.Value.Schema, migrationName).Plan(context, like.Name, bc.Schema).Transform; }
                    catch (ConstraintViolationException) { return null; }
                }
                int before = bc.Count;
                var projected = Project(bc, kv.Value.Schema, transform, like.Name, context, skipBad: true);
                dropped += before - projected.Count;
                collections[kv.Key] = projected;
            }
            return Rekey(baseline, like, collections);
        }

        private static RecordCollection Project(RecordCollection from, Schema to, Func<IReadOnlyDictionary<string, object>, Dictionary<string, object>> transform,
            string dataset, DataContext context, bool skipBad)
        {
            var c = new RecordCollection(from.Name, to);
            foreach (var r in from.Records)
            {
                try
                {
                    IReadOnlyDictionary<string, object> input = transform != null ? transform(r.ToDictionary()) : r.ToDictionary();
                    var dict = input.Where(x => to.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
                    var values = RecordFactory.BuildValues(dataset, to, dict, null, context.Types);
                    c.Put(new DataRecord(to, to.HasPrimaryKey ? RecordFactory.KeyFromValues(to, values) : r.Key, values));
                }
                catch (ConstraintViolationException) when (skipBad) { }   // a base row that cannot be read: treated as not seeded before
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

        /// <summary>The seeded values become the next base; baselines of datasets the seed no longer has go (storage stays one copy of the seed).</summary>
        private static void UpdateBaselines(DataContext context, string source, List<Item> items, SeedRecord previous, SeedOptions options)
        {
            var prefix = RecordDataset + "/" + source + "/";
            var seeded = new HashSet<string>(items.Select(i => i.Seed.Name), StringComparer.Ordinal);
            foreach (var name in context.Datasets.All.Select(d => d.Name).Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                if (!options.KeepBaseline || !seeded.Contains(name.Substring(prefix.Length))) context.Drop(name);
            if (!options.KeepBaseline) return;
            foreach (var it in items.Where(i => i.StoreBaseline))
            {
                var name = BaselineDataset(source, it.Seed.Name);
                context.Drop(name);
                StateWriter.Install(context, it.Seed, newId: Guid.NewGuid().ToString("N"), newName: name);
            }
        }

        private static void Record(DataContext context, string source, SeedReport report, SeedRecord previous, List<string> datasets)
        {
            if (!context.Datasets.TryGet(RecordDataset, out var d))
            {
                var schema = Schema.Builder().Key("source", DataType.String).Add("fingerprint", DataType.String).Add("content_version", DataType.String)
                    .Add("policy", DataType.String).Add("applied_at", DataType.Timestamp).Add("datasets", DataType.String)
                    .Add("previous_fingerprint", DataType.String).Add("previous_version", DataType.String).Add("applications", DataType.Int64).Build();
                d = context.Datasets.CreateTable(RecordDataset, schema, "Seeds applied to this context (DataSeed); internal");
            }
            ((DataTable)d).Upsert(new Dictionary<string, object>
            {
                ["source"] = source, ["fingerprint"] = report.Fingerprint, ["content_version"] = report.ContentVersion, ["policy"] = report.Policy.ToString(),
                ["applied_at"] = DateTimeOffset.UtcNow, ["datasets"] = JsonNode.Array(datasets.Select(JsonNode.From)).ToJson(),
                ["previous_fingerprint"] = previous?.Fingerprint, ["previous_version"] = previous?.ContentVersion, ["applications"] = (previous?.Applications ?? 0) + 1
            }, new WriteOptions { Source = "seed:" + source });
        }
    }
}
