using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;

namespace AroAro.DataCore.Workspaces
{
    /// <summary>
    /// One step of a <see cref="DataContentPlan"/>: a piece of content (<see cref="Item"/>: where it is, what it is, the dataset
    /// it fills) and how it is seeded (<see cref="Policy"/>, <see cref="Key"/>, <see cref="Name"/>).
    /// </summary>
    public sealed class ContentStep
    {
        public ContentStep() { }

        public ContentStep(ContentItem item) { Item = item ?? throw new ArgumentNullException(nameof(item)); }

        /// <summary>A step for the content at <paramref name="location"/> (<c>shipped:/defs.json</c>, <c>persistent:/…</c>, a path).</summary>
        public ContentStep(string location, string kind = null, string dataset = null, string source = null)
            : this(new ContentItem(location, source, kind) { Dataset = dataset }) { }

        /// <summary>The content: location, authoring source, kind, dataset, format, platforms (validated and shipped as a <see cref="ContentSet"/> item).</summary>
        public ContentItem Item { get; set; } = new ContentItem();

        /// <summary>This step's seed policy; <c>null</c>: the plan's <see cref="DataContentPlan.Policy"/>.</summary>
        public SeedPolicy? Policy { get; set; }

        /// <summary>For data files: the key fields (later seeds are matched to the user's rows by them). Empty: none.</summary>
        public IReadOnlyList<string> Key { get; set; } = Array.Empty<string>();

        /// <summary>The name the seed is recorded under (<see cref="DataSeed.Recorded"/>); <c>null</c>: the file or folder name without extension.</summary>
        public string Name { get; set; }

        public string Location => Item?.Location;
        public string Kind => Item?.Kind;
        public string Dataset => Item?.Dataset;

        public JsonNode ToJson()
        {
            var n = (Item ?? new ContentItem()).ToJson();
            if (Policy.HasValue) n.Set("policy", Policy.Value.ToString());
            if (Key != null && Key.Count > 0) n.Set("key", JsonNode.Array(Key.Select(JsonNode.From)));
            n.SetIf("name", Name);
            return n;
        }

        /// <exception cref="FormatException">The JSON is not a content step (only this exception, whatever is wrong).</exception>
        public static ContentStep FromJson(JsonNode n) => DataContentPlan.Checked(() =>
        {
            var step = new ContentStep(ContentItem.FromJson(n)) { Name = n.GetString("name") };
            var p = n["policy"];
            if (p != null && !p.IsNull) step.Policy = DataContentPlan.ParsePolicy(p);
            if (n["key"] is JsonNode k && !k.IsNull)
            {
                if (k.Kind != JsonKind.Array) throw new FormatException("'key' must be an array of field names.");
                step.Key = k.Items.Select(x => x.Kind == JsonKind.String ? x.AsString() : throw new FormatException("'key' must be an array of field names.")).ToList();
            }
            return step;
        });

        public override string ToString() => (Item?.ToString() ?? "?") + (Policy.HasValue ? $" [{Policy}]" : "");
    }

    /// <summary>Settings of one <see cref="DataContentPlan.RunAsync(DataContext, ContentPlanRunOptions, CancellationToken)"/>.</summary>
    public sealed class ContentPlanRunOptions
    {
        /// <summary>Where step locations are read; <c>null</c>: the context's platform file system (<c>shipped:</c> needs the mount, e.g. <c>ShippedContent.MountAsync</c> in Unity).</summary>
        public IFileSystem FileSystem { get; set; }

        /// <summary>
        /// Authoring: when set, steps that have a <see cref="ContentItem.Source"/> are read there, on this file system (e.g. the
        /// Unity project folder), instead of at their location, so content can be used before a build placed it.
        /// </summary>
        public IFileSystem SourceFileSystem { get; set; }

        /// <summary>
        /// Turns a step into content; return <c>null</c> to use the default (by kind, at the location). Use it for content the
        /// plan cannot read by location, such as host assets (<see cref="DataContentPlan.AssetMount"/>), or to read from elsewhere.
        /// </summary>
        public Func<ContentStep, ContentSource> Resolve { get; set; }

        /// <summary>Overrides every step's policy (e.g. <see cref="SeedPolicy.Replace"/> to reload content while iterating).</summary>
        public SeedPolicy? Policy { get; set; }

        /// <summary>Apply even content applied before (see <see cref="SeedOptions.Force"/>).</summary>
        public bool Force { get; set; }

        /// <summary>Overrides <see cref="DataContentPlan.ConnectSources"/>.</summary>
        public bool? ConnectSources { get; set; }

        /// <summary>Connectors by name for the content's connections (<see cref="SeedOptions.Connectors"/>).</summary>
        public Func<string, IDataConnector> Connectors { get; set; }

        /// <summary>Platform name steps are filtered by (<see cref="ContentItem.Platforms"/>); <c>null</c>: the context's.</summary>
        public string Platform { get; set; }

        /// <summary>Views recompute once, after the whole plan, not after each step (default true). See <see cref="Reactive.ViewCollection.Batch"/>.</summary>
        public bool BatchViews { get; set; } = true;
    }

    public enum ContentStepStatus
    {
        /// <summary>The content was applied (and recorded).</summary>
        Applied,
        /// <summary>The same content was applied before with the same options: nothing written.</summary>
        Unchanged,
        /// <summary>Not run: not for this platform, or a kind that is shipped but not loaded (<see cref="ContentKinds.File"/>).</summary>
        Skipped,
        /// <summary>Could not be read or applied; see <see cref="ContentStepReport.Problems"/>. Nothing of this step was written.</summary>
        Failed
    }

    /// <summary>What running one step did.</summary>
    public sealed class ContentStepReport
    {
        internal readonly List<string> ProblemList = new List<string>();

        internal ContentStepReport(ContentStep step, int index) { Step = step; Index = index; }

        public ContentStep Step { get; }

        /// <summary>The step's position in <see cref="DataContentPlan.Steps"/>.</summary>
        public int Index { get; }

        public ContentStepStatus Status { get; internal set; }

        /// <summary>What seeding did (<c>null</c> when the step was skipped or failed before seeding).</summary>
        public SeedReport Seed { get; internal set; }

        /// <summary>Why the step failed, and problems the seed reported (e.g. definitions that could not be applied).</summary>
        public IReadOnlyList<string> Problems => ProblemList;

        public string Note { get; internal set; }

        public override string ToString() => $"#{Index} {Step?.Location}: {Status}" + (Note != null ? " — " + Note : "") + (ProblemList.Count > 0 ? " — " + string.Join("; ", ProblemList) : "");
    }

    /// <summary>What <see cref="DataContentPlan.RunAsync(DataContext, ContentPlanRunOptions, CancellationToken)"/> did, step by step, in the order run.</summary>
    public sealed class ContentPlanReport
    {
        internal readonly List<ContentStepReport> StepList = new List<ContentStepReport>();

        /// <summary>The steps in the order they ran (definitions first).</summary>
        public IReadOnlyList<ContentStepReport> Steps => StepList;

        /// <summary>No step failed.</summary>
        public bool Succeeded => StepList.All(s => s.Status != ContentStepStatus.Failed);

        /// <summary>Every problem, prefixed with its step's location.</summary>
        public IReadOnlyList<string> Problems => StepList.SelectMany(s => s.Problems.Select(p => $"{s.Step?.Location}: {p}")).ToList();

        public IReadOnlyList<SeedReport> Seeds => StepList.Where(s => s.Seed != null).Select(s => s.Seed).ToList();

        public override string ToString()
            => $"content plan: {(Succeeded ? "ready" : "failed")}; " + string.Join(", ", Enum.GetValues(typeof(ContentStepStatus)).Cast<ContentStepStatus>()
                   .Select(st => (st, n: StepList.Count(s => s.Status == st))).Where(x => x.n > 0).Select(x => $"{x.n} {x.st.ToString().ToLowerInvariant()}"));
    }

    /// <summary>
    /// What a context loads when it starts, and how (DX K7): an ordered list of <see cref="ContentStep"/>s — definitions,
    /// data files, <c>.dcpack</c> archives, project folders — each seeded with <see cref="DataSeed.ApplyAsync"/>. One
    /// serializable type shared by code, CI and the <c>DataContextBehaviour</c> component (its Content list is a plan):
    /// <code>
    /// var plan = new DataContentPlan()
    ///     .Add("shipped:/defs.json", ContentKinds.Definitions)
    ///     .Add("shipped:/cities.csv", ContentKinds.Data, dataset: "cities", key: new[] { "id" });
    /// File.WriteAllText("plan.json", plan.ToString());                 // and back: DataContentPlan.Parse(text)
    /// await ShippedContent.MountAsync();                               // Unity: makes shipped:/ readable
    /// var report = await plan.RunAsync(context);
    /// </code>
    /// <para>
    /// Order: definitions steps run first (in list order), so the tables, views and connections they declare exist; then the
    /// other steps in list order. A data file whose dataset a definitions step declared (an empty table, never seeded by that
    /// file) fills that table, typed to its declared schema, even under <see cref="SeedPolicy.IfMissing"/>.
    /// </para>
    /// <para>
    /// Running never throws for bad content: each step's outcome, failures included, is in the <see cref="ContentPlanReport"/>.
    /// Like seeding, it never connects a source unless <see cref="ConnectSources"/> is set, and an unchanged plan writes nothing.
    /// </para>
    /// JSON: <c>{"format":"datacore-content-plan","version":1,"policy":"IfMissing","steps":[{"location":…,"kind":…,"dataset":…,"key":[…],"policy":…}]}</c>.
    /// </summary>
    public sealed class DataContentPlan
    {
        public const string FormatName = "datacore-content-plan";
        public const int FormatVersion = 1;

        /// <summary>
        /// The mount name for content the host carries itself rather than at a location (Unity: a <c>DataAsset</c> or
        /// <c>TextAsset</c> referenced by the component): <c>asset:/cities</c>. Such steps are run through
        /// <see cref="ContentPlanRunOptions.Resolve"/>, and are left out of <see cref="ToContentSet"/> (the host ships them).
        /// </summary>
        public const string AssetMount = "asset";

        public DataContentPlan() { }

        public DataContentPlan(IEnumerable<ContentStep> steps) { if (steps != null) Steps.AddRange(steps.Where(s => s != null)); }

        public List<ContentStep> Steps { get; } = new List<ContentStep>();

        /// <summary>The policy of steps that do not set one. Default <see cref="SeedPolicy.IfMissing"/> (D4).</summary>
        public SeedPolicy Policy { get; set; } = SeedPolicy.IfMissing;

        /// <summary>The app's label for this content; recorded with each seed and written to the shipped manifest.</summary>
        public string ContentVersion { get; set; }

        /// <summary>Connect the connections the content brings (off by default: they are registered detached).</summary>
        public bool ConnectSources { get; set; }

        public bool IsEmpty => Steps.Count == 0;

        /// <summary>Adds a step and returns this plan.</summary>
        public DataContentPlan Add(string location, string kind = null, string dataset = null, IReadOnlyList<string> key = null, SeedPolicy? policy = null, string source = null)
        {
            Steps.Add(new ContentStep(location, kind, dataset, source) { Key = key ?? Array.Empty<string>(), Policy = policy });
            return this;
        }

        /// <summary>Adds a step and returns this plan.</summary>
        public DataContentPlan Add(ContentStep step)
        {
            Steps.Add(step ?? throw new ArgumentNullException(nameof(step)));
            return this;
        }

        /// <summary>
        /// The plan's content as a <see cref="ContentSet"/> for validation and the build (<c>DataContentBuild</c>): one item per
        /// step, except host assets (<see cref="AssetMount"/>), which the host ships itself.
        /// </summary>
        public ContentSet ToContentSet()
            => new ContentSet(Steps.Where(s => s?.Item != null && !IsAsset(s.Location)).Select(s => s.Item), ContentVersion);

        /// <summary>Whether a location is a host asset (<c>asset:/…</c>).</summary>
        public static bool IsAsset(string location) => string.Equals(DataLocation.MountOf(location), AssetMount, StringComparison.OrdinalIgnoreCase);

        public JsonNode ToJson()
        {
            var n = JsonNode.Object().Set("format", FormatName).Set("version", FormatVersion).Set("policy", Policy.ToString()).SetIf("contentVersion", ContentVersion);
            if (ConnectSources) n.Set("connectSources", true);
            return n.Set("steps", JsonNode.Array(Steps.Where(s => s != null).Select(s => s.ToJson())));
        }

        /// <exception cref="FormatException">The JSON is not a content plan (only this exception, whatever is wrong).</exception>
        public static DataContentPlan FromJson(JsonNode n) => Checked(() =>
        {
            if (n == null || n.Kind != JsonKind.Object || !(n["format"] is JsonNode f) || f.Kind != JsonKind.String || f.AsString() != FormatName)
                throw new FormatException("Not a DataCore content plan.");
            if (n["version"] is JsonNode v && !v.IsNull)
            {
                if (v.Kind != JsonKind.Number) throw new FormatException("'version' must be a number.");
                if (v.AsInt64() > FormatVersion) throw new FormatException($"Content plan version {v.AsInt64()} is newer than this DataCore reads ({FormatVersion}).");
            }
            var plan = new DataContentPlan { ContentVersion = n.GetString("contentVersion"), ConnectSources = n.GetBoolean("connectSources") };
            var p = n["policy"];
            if (p != null && !p.IsNull) plan.Policy = ParsePolicy(p);
            if (n["steps"] is JsonNode steps && !steps.IsNull)
            {
                if (steps.Kind != JsonKind.Array) throw new FormatException("'steps' must be an array.");
                foreach (var s in steps.Items) plan.Steps.Add(ContentStep.FromJson(s));
            }
            return plan;
        });

        /// <exception cref="FormatException">The text is not a content plan.</exception>
        public static DataContentPlan Parse(string json) => Checked(() => FromJson(JsonNode.Parse(json)));

        /// <summary>A seed policy by name (<c>IfMissing</c>, <c>Replace</c>, <c>UpgradeMerge</c>, any case); numbers and unknown names are refused.</summary>
        internal static SeedPolicy ParsePolicy(JsonNode n)
        {
            var s = n.Kind == JsonKind.String ? n.AsString().Trim() : throw new FormatException("A seed policy is a name: IfMissing, Replace or UpgradeMerge.");
            if (s.Length == 0 || !char.IsLetter(s[0]) || !Enum.TryParse<SeedPolicy>(s, true, out var policy) || !Enum.IsDefined(typeof(SeedPolicy), policy))
                throw new FormatException($"Unknown seed policy '{s}' (IfMissing, Replace or UpgradeMerge).");
            return policy;
        }

        /// <summary>Runs a reader and turns every error of a malformed document (wrong JSON kinds, numbers out of range) into a <see cref="FormatException"/>.</summary>
        internal static T Checked<T>(Func<T> read)
        {
            try { return read(); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is OverflowException || ex is ArgumentException || ex is InvalidCastException || ex is NullReferenceException)
            {
                throw new FormatException("Malformed content plan JSON: " + ex.Message, ex);
            }
        }

        public override string ToString() => ToJson().ToJson(indented: true);

        /// <summary>Runs the plan with <paramref name="resolve"/> for steps it cannot read by location (return <c>null</c> for the default).</summary>
        public Task<ContentPlanReport> RunAsync(DataContext context, Func<ContentStep, ContentSource> resolve, CancellationToken ct = default)
            => RunAsync(context, new ContentPlanRunOptions { Resolve = resolve }, ct);

        /// <summary>
        /// Loads the plan's content into <paramref name="context"/>: definitions steps first, then the others in order, each with
        /// <see cref="DataSeed.ApplyAsync"/>. Steps that fail are reported, not thrown, and do not stop the others. Only
        /// cancellation throws.
        /// </summary>
        public async Task<ContentPlanReport> RunAsync(DataContext context, ContentPlanRunOptions options = null, CancellationToken ct = default)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            options ??= new ContentPlanRunOptions();
            var report = new ContentPlanReport();
            var platform = options.Platform ?? context.Platform?.Capabilities?.Platform;

            // Resolve every step first: the kind decides the order.
            var runs = new List<(ContentStepReport Report, ContentSource Source)>();
            var steps = Steps.ToList();
            for (int i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                var r = new ContentStepReport(step, i);
                ContentSource source = null;
                try
                {
                    if (step?.Item == null || string.IsNullOrWhiteSpace(step.Location)) throw new FormatException("the step has no location.");
                    if (platform != null && !step.Item.AppliesTo(platform)) { r.Status = ContentStepStatus.Skipped; r.Note = $"not for {platform}"; }
                    else
                    {
                        source = options.Resolve?.Invoke(step) ?? Resolve(step, context, options, r);
                        if (source == null && r.Status != ContentStepStatus.Skipped) throw new FormatException("the step cannot be resolved.");
                    }
                }
                catch (Exception ex) when (IsContentError(ex))
                {
                    r.Status = ContentStepStatus.Failed;
                    r.ProblemList.Add(ex.Message);
                }
                runs.Add((r, source));
            }

            // Two steps recorded under one seed name would overwrite each other's record, and the plan would never be unchanged.
            var names = new Dictionary<string, ContentStepReport>(StringComparer.Ordinal);
            for (int i = 0; i < runs.Count; i++)
            {
                var (r, source) = runs[i];
                if (source == null) continue;
                if (names.TryGetValue(source.Name, out var first))
                {
                    r.Status = ContentStepStatus.Failed;
                    r.ProblemList.Add($"its seed name '{source.Name}' is also the name of step #{first.Index} ({first.Step?.Location}); set ContentStep.Name (or the entry's dataset/asset name) to tell them apart.");
                    runs[i] = (r, null);
                }
                else names[source.Name] = r;
            }

            var ordered = runs.Where(x => x.Source?.Kind == ContentKind.Definitions).Concat(runs.Where(x => x.Source?.Kind != ContentKind.Definitions)).ToList();
            var declared = new HashSet<string>(StringComparer.Ordinal);
            using (options.BatchViews ? context.Views.Batch() : null)
            {
                foreach (var (r, source) in ordered)
                {
                    report.StepList.Add(r);
                    if (source == null) continue;
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (source.Kind != ContentKind.Definitions && declared.Count == 0)
                            foreach (var (dr, ds) in ordered.Where(x => x.Source?.Kind == ContentKind.Definitions && x.Report.Status != ContentStepStatus.Failed))
                                foreach (var d in DataSeed.Recorded(context, ds.Name)?.Datasets ?? Array.Empty<string>()) declared.Add(d);
                        await Apply(context, r, source, options, declared, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (IsContentError(ex))
                    {
                        r.Status = ContentStepStatus.Failed;
                        r.ProblemList.Add(ex.Message);
                    }
                }
            }
            context.Diagnostics.Record("content-plan", report.ToString(), null);
            return report;
        }

        private async Task Apply(DataContext context, ContentStepReport r, ContentSource source, ContentPlanRunOptions options, HashSet<string> declared, CancellationToken ct)
        {
            var step = r.Step;
            var policy = options.Policy ?? step.Policy ?? Policy;
            var seed = new SeedOptions
            {
                Policy = policy, ContentVersion = ContentVersion, Force = options.Force,
                ConnectSources = options.ConnectSources ?? ConnectSources, Connectors = options.Connectors
            };

            // A data file filling a table its definitions declared: typed to the declared schema and key, and filled even under IfMissing.
            if (source.Kind == ContentKind.File && source.Dataset != null && declared.Contains(source.Dataset)
                && context.Datasets.TryGet(source.Dataset, out var existing) && existing is DataTable table)
            {
                var declaredKey = table.Schema.PrimaryKey;
                if (source.Key != null && source.Key.Count > 0 && declaredKey.Count > 0 && !source.Key.SequenceEqual(declaredKey, StringComparer.Ordinal))
                    throw new FormatException($"its key ({string.Join(", ", source.Key)}) is not the key the definitions declare for '{source.Dataset}' ({string.Join(", ", declaredKey)}); use the declared key or change the definitions.");
                var own = source.Format?.Schema;
                var extra = own?.Fields.Select(fl => fl.Name).Where(fl => !table.Schema.Contains(fl)).ToList();
                if (extra != null && extra.Count > 0)
                    throw new FormatException($"it has field(s) {string.Join(", ", extra.Select(x => "'" + x + "'"))} that the definitions do not declare for '{source.Dataset}'; declare them or leave them out of the file.");
                var format = Copy(source.Format);
                format.Schema = table.Schema;      // the declared types and key win over the file's own (e.g. a DataAsset's) schema
                source = ContentSource.File(source.FileSystem, source.Path, source.Dataset, format, declaredKey.Count > 0 ? declaredKey : source.Key).Named(source.Name);
                if (policy == SeedPolicy.IfMissing && !options.Force && table.Count == 0 && DataSeed.Recorded(context, source.Name) == null)
                {
                    seed.Policy = SeedPolicy.UpgradeMerge;
                    r.Note = $"filled the declared table '{source.Dataset}'";
                }
            }

            var result = await DataSeed.ApplyAsync(context, source, seed, ct).ConfigureAwait(false);
            r.Seed = result;
            r.ProblemList.AddRange(result.Problems);
            foreach (var c in result.Conflicts.Where(c => !c.Resolved)) r.ProblemList.Add("unresolved conflict " + c);
            r.Status = result.Status == SeedStatus.Blocked ? ContentStepStatus.Failed : result.Status == SeedStatus.Unchanged ? ContentStepStatus.Unchanged : ContentStepStatus.Applied;
        }

        /// <summary>The default content of a step: by its kind (or the file's), read at its location (or its source when authoring).</summary>
        private static ContentSource Resolve(ContentStep step, DataContext context, ContentPlanRunOptions options, ContentStepReport r)
        {
            var item = step.Item;
            if (IsAsset(item.Location))
                throw new FileNotFoundException($"'{item.Location}' is a host asset; run the plan where it is (the component that holds it) or pass ContentPlanRunOptions.Resolve.");
            IFileSystem fs; string path;
            if (options.SourceFileSystem != null && !string.IsNullOrEmpty(item.Source)) { fs = options.SourceFileSystem; path = item.Source; }
            else
            {
                path = item.Location;
                fs = options.FileSystem ?? DataLocation.RequireResolvable(DataPlatform.RequireFileSystem(context.Platform), path);
            }
            var kind = item.Kind ?? ContentValidator.KindOf(path, fs);
            ContentSource source;
            switch (kind)
            {
                case ContentKinds.Definitions: source = ContentSource.Definitions(fs, path); break;
                case ContentKinds.Pack: source = ContentSource.Archive(fs, path); break;
                case ContentKinds.Project: source = ContentSource.Project(fs, path.TrimEnd('/')); break;
                case ContentKinds.Data:
                    {
                        var dataset = item.Dataset ?? Path.GetFileNameWithoutExtension(path.TrimEnd('/'));
                        var key = step.Key != null && step.Key.Count > 0 ? step.Key : null;
                        if (!string.IsNullOrEmpty(item.Format) && !string.Equals(Path.GetExtension(path).TrimStart('.'), item.Format, StringComparison.OrdinalIgnoreCase))
                        {
                            // The format is not the extension's: read the bytes under a name that says it.
                            var mem = new InMemoryFileSystem();
                            var name = Path.GetFileNameWithoutExtension(path) + "." + item.Format.ToLowerInvariant();
                            using (var input = fs.OpenRead(path)) using (var output = mem.OpenWrite(name)) input.CopyTo(output);
                            source = ContentSource.File(mem, name, dataset, null, key);
                        }
                        else source = ContentSource.File(fs, path, dataset, null, key);
                        break;
                    }
                default:
                    r.Status = ContentStepStatus.Skipped;
                    r.Note = "shipped, not loaded (kind 'file'); set its kind to load it";
                    return null;
            }
            return string.IsNullOrEmpty(step.Name) ? source : source.Named(step.Name);
        }

        private static FormatOptions Copy(FormatOptions f)
            => f == null ? new FormatOptions() : new FormatOptions { Encoding = f.Encoding, Delimiter = f.Delimiter, HasHeader = f.HasHeader, Schema = f.Schema, InferRows = f.InferRows, Sheet = f.Sheet, NullValues = f.NullValues };

        private static bool IsContentError(Exception ex)
            => !(ex is OperationCanceledException) && !(ex is OutOfMemoryException) && !(ex is StackOverflowException) && !(ex is ThreadAbortException);
    }
}
