using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>Options for <see cref="DataContentBuild.Prepare"/>; <see cref="FromSettings"/> gives the project's.</summary>
    public sealed class DataContentBuildOptions
    {
        /// <summary>Who prepares: <see cref="DataContentBuild.OwnerBuild"/> (the build hook), <see cref="DataContentBuild.OwnerCli"/> or <see cref="DataContentBuild.OwnerApi"/> (default).</summary>
        public string Owner { get; set; } = DataContentBuild.OwnerApi;

        /// <summary>The content to ship; <c>null</c>: what is declared (<see cref="DataContentBuild.Declared"/>).</summary>
        public IReadOnlyList<ContentSet> Content { get; set; }

        /// <summary>Error (default) fails on errors, Warn logs them, Off skips the checks.</summary>
        public ContentValidationLevel Level { get; set; } = ContentValidationLevel.Error;

        /// <summary>Written to the manifest; <c>null</c>: the content list's version, else a fingerprint of the files.</summary>
        public string ContentVersion { get; set; }

        /// <summary>Folder under StreamingAssets (<c>ShippedContentOptions.Root</c>): a relative path without <c>..</c>.</summary>
        public string Root { get; set; } = "DataCore";

        /// <summary>The project folder sources are relative to; <c>null</c>: this Unity project.</summary>
        public string ProjectPath { get; set; }

        /// <summary>The StreamingAssets folder; <c>null</c>: <c>Assets/StreamingAssets</c> of <see cref="ProjectPath"/>.</summary>
        public string StreamingAssetsPath { get; set; }

        /// <summary><c>null</c>: <see cref="ContentBudget.For"/> the target.</summary>
        public ContentBudget Budget { get; set; }

        /// <summary>Definitions of the released version (schema compatibility), or <c>null</c>.</summary>
        public DataDefinitions Published { get; set; }

        /// <summary>Optional: checks that credential keys have a secret here.</summary>
        public ICredentialStore Credentials { get; set; }

        /// <summary>Connectors registered in code, by name.</summary>
        public Func<string, IDataConnector> Connectors { get; set; }

        /// <summary>
        /// Data assets whose files ship to StreamingAssets (<see cref="Editor.DataAssets.ShippedToStreamingAssets(IEnumerable{string})"/>), placed
        /// with the content; <see cref="FromSettings"/> fills it. <c>null</c>: none.
        /// </summary>
        public IReadOnlyList<DataAssetShipEntry> DataAssets { get; set; }

        /// <summary>Where the report goes; <c>null</c>: <c>Library/DataCore/LastBuild.json</c>; empty: not written.</summary>
        public string ReportPath { get; set; }

        /// <summary>Problems found while reading the settings (a missing content list or released definitions file); reported as errors.</summary>
        public List<PlatformIssue> SetupIssues { get; } = new List<PlatformIssue>();

        /// <summary>The project's settings (Project Settings → DataCore) and every declared content list. Never throws for a missing file: see <see cref="SetupIssues"/>.</summary>
        /// <param name="buildRoots">The build's root assets for the data-asset ship list; <c>null</c>: <see cref="Editor.DataAssets.DefaultBuildRoots"/>. The sources of the declared content are always added.</param>
        public static DataContentBuildOptions FromSettings(DataContentSettings settings = null, BuildTarget? target = null, IEnumerable<string> buildRoots = null, string projectPath = null)
        {
            settings ??= DataContentSettings.Instance;
            projectPath ??= DataContentBuild.ProjectPath;
            var caps = DataContentBuild.CapabilitiesFor(target ?? EditorUserBuildSettings.activeBuildTarget);
            var options = new DataContentBuildOptions
            {
                ProjectPath = projectPath, Level = settings.Level, Root = settings.RootSetting,
                ContentVersion = string.IsNullOrWhiteSpace(settings.ContentVersion) ? null : settings.ContentVersion, Budget = settings.BudgetFor(caps)
            };
            if (!string.IsNullOrWhiteSpace(settings.PublishedDefinitions))
            {
                var path = Path.Combine(projectPath, settings.PublishedDefinitions);
                try { options.Published = DataDefinitions.Parse(File.ReadAllText(path)); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException || ex is ArgumentException)
                {
                    options.SetupIssues.Add(new PlatformIssue("settings", settings.PublishedDefinitions, PlatformIssueSeverity.Error,
                        "the released definitions (Project Settings → DataCore) cannot be read: " + ex.Message, "fix the path or clear the field"));
                }
            }
            var declared = DataContentBuild.Declared(settings, projectPath);
            if (settings.ContentFileProblem != null)
                options.SetupIssues.Add(new PlatformIssue("settings", settings.ContentFile, PlatformIssueSeverity.Error,
                    "the content list file (Project Settings → DataCore) cannot be read: " + settings.ContentFileProblem, "fix the path or clear the field"));
            options.Content = declared;
            try { options.DataAssets = DataContentBuild.ShippedDataAssets(declared, buildRoots); }
            catch (InvalidOperationException ex) { options.SetupIssues.Add(new PlatformIssue("placement", "data assets", PlatformIssueSeverity.Error, ex.Message)); }
            return options;
        }
    }

    /// <summary>One file a build placed, with the SHA-256 it had (cleanup deletes it only if it still has it).</summary>
    public sealed class PlacedFile
    {
        public PlacedFile(string path, string sha256) { Path = path; Sha256 = sha256; }
        public string Path { get; }
        public string Sha256 { get; }
    }

    /// <summary>What <see cref="DataContentBuild.Prepare"/> did: issues, the files it placed and the manifest. Written as <c>LastBuild.json</c>.</summary>
    public sealed class DataContentBuildReport
    {
        public string Target { get; internal set; }
        public string Platform { get; internal set; }
        public DateTimeOffset Time { get; internal set; } = DateTimeOffset.UtcNow;

        /// <summary>Who prepared it (<see cref="DataContentBuild.OwnerBuild"/>, <see cref="DataContentBuild.OwnerCli"/>, <see cref="DataContentBuild.OwnerApi"/>).</summary>
        public string Owner { get; internal set; }

        /// <summary>Nothing was declared for the target: nothing was read, written or checked.</summary>
        public bool Skipped { get; internal set; }

        /// <summary>
        /// The build hook found content placed by <c>DataContentCli prepare</c> that is not cleaned up yet: it placed nothing and only
        /// checked that content (the CLI's <c>cleanup</c> removes it).
        /// </summary>
        public bool UsedExisting { get; internal set; }

        public IReadOnlyList<PlatformIssue> Issues { get; internal set; } = Array.Empty<PlatformIssue>();
        public ContentManifest Manifest { get; internal set; }

        /// <summary>The shipped content folder (StreamingAssets/Root).</summary>
        public string ContentDirectory { get; internal set; }
        public string ManifestPath { get; internal set; }

        /// <summary>Files the build copied in (removed by <see cref="DataContentBuild.Cleanup"/>).</summary>
        public IReadOnlyList<string> PlacedFiles => _placed.Select(p => p.Path).ToList();

        /// <summary>Folders the build created (removed when empty).</summary>
        public IReadOnlyList<string> CreatedDirectories => _dirs;

        public bool CleanedUp { get; internal set; }

        /// <summary>What <see cref="DataContentBuild.Cleanup"/> could not remove or restore (left in place, never forced).</summary>
        public IReadOnlyList<string> CleanupProblems { get; internal set; } = Array.Empty<string>();

        /// <summary>The checks found errors at <see cref="ContentValidationLevel.Error"/>: the build was stopped.</summary>
        public bool Failed { get; internal set; }

        public string ReportPath { get; internal set; }

        public int Errors => Issues.Count(i => i.Severity == PlatformIssueSeverity.Error);
        public int Warnings => Issues.Count(i => i.Severity == PlatformIssueSeverity.Warning);

        internal readonly List<PlacedFile> _placed = new List<PlacedFile>();
        internal readonly List<string> _dirs = new List<string>();
        // What Cleanup could not remove (still ours): carried into the next Prepare, which removes it with its own files.
        internal readonly List<PlacedFile> _leftFiles = new List<PlacedFile>();
        internal readonly List<string> _leftDirs = new List<string>();
        internal bool ManifestWritten;
        internal string ManifestSha;
        internal string MarkerFile;
        internal byte[] PreviousManifest;

        internal bool Touched => _placed.Count > 0 || ManifestWritten || _dirs.Count > 0;

        /// <summary>The one-line console summary.</summary>
        public string Summary => Skipped
            ? $"[DataCore] content for {Platform}: nothing declared."
            : $"[DataCore] content for {Platform}: {Manifest?.Files.Count ?? 0} files ({Size(Manifest?.TotalBytes ?? 0)}), {_placed.Count} placed{(UsedExisting ? " (using the content DataContentCli prepared)" : "")}, {Errors} errors, {Warnings} warnings"
              + (Failed ? " — build stopped" : "") + (string.IsNullOrEmpty(ReportPath) ? "." : $" → {ReportPath}");

        private static string Size(long b) => b >= 1 << 20 ? $"{b / 1048576.0:0.#} MB" : b >= 1024 ? $"{b / 1024.0:0.#} KB" : $"{b} bytes";

        public JsonNode ToJson()
        {
            var issues = JsonNode.Array(Issues.Select(i => JsonNode.Object().Set("severity", i.Severity.ToString()).Set("kind", i.Kind).Set("name", i.Name)
                .Set("message", i.Message).SetIf("remedy", i.Remedy)));
            var n = JsonNode.Object().Set("format", "datacore-build-report").Set("version", 2).SetIf("target", Target).SetIf("platform", Platform).SetIf("owner", Owner)
                .Set("time", Time.ToString("o", System.Globalization.CultureInfo.InvariantCulture)).Set("skipped", Skipped).Set("usedExisting", UsedExisting).Set("failed", Failed)
                .Set("cleanedUp", CleanedUp).Set("errors", Errors).Set("warnings", Warnings).Set("issues", issues)
                .Set("cleanupProblems", JsonNode.Array(CleanupProblems.Select(JsonNode.From)))
                .SetIf("contentDirectory", ContentDirectory).SetIf("markerPath", MarkerFile).SetIf("manifestPath", ManifestPath).Set("manifestWritten", ManifestWritten).SetIf("manifestSha256", ManifestSha)
                .Set("placed", JsonNode.Array(_placed.Select(p => JsonNode.Object().Set("path", p.Path).Set("sha256", p.Sha256))))
                .Set("createdDirectories", JsonNode.Array(_dirs.Select(JsonNode.From)));
            if (PreviousManifest != null) n.Set("previousManifest", Convert.ToBase64String(PreviousManifest));
            if (Manifest != null) n.Set("manifest", Manifest.ToJson());
            return n;
        }

        /// <summary>Reads a report (for <see cref="DataContentBuild.Cleanup"/> after a separate build step). Issues are not read back.</summary>
        public static DataContentBuildReport FromJson(JsonNode n)
        {
            if (n == null || n.Kind != JsonKind.Object || n.GetString("format") != "datacore-build-report") throw new FormatException("Not a DataCore build report.");
            var r = new DataContentBuildReport
            {
                Target = n.GetString("target"), Platform = n.GetString("platform"), Owner = n.GetString("owner"), Skipped = n.GetBoolean("skipped"),
                UsedExisting = n.GetBoolean("usedExisting"), Failed = n.GetBoolean("failed"), CleanedUp = n.GetBoolean("cleanedUp"),
                ContentDirectory = n.GetString("contentDirectory"), MarkerFile = n.GetString("markerPath"), ManifestPath = n.GetString("manifestPath"),
                ManifestWritten = n.GetBoolean("manifestWritten"), ManifestSha = n.GetString("manifestSha256"),
                PreviousManifest = n.GetString("previousManifest") is string pm ? Convert.FromBase64String(pm) : null,
                Manifest = n["manifest"] is JsonNode m && !m.IsNull ? ContentManifest.FromJson(m) : null
            };
            foreach (var p in n["placed"]?.Items ?? Array.Empty<JsonNode>())
                r._placed.Add(p.Kind == JsonKind.String ? new PlacedFile(p.AsString(), null) : new PlacedFile(p.GetString("path"), p.GetString("sha256")));
            foreach (var d in n["createdDirectories"]?.Items ?? Array.Empty<JsonNode>()) r._dirs.Add(d.AsString());
            return r;
        }
    }

    /// <summary>
    /// Build integration for shipped content (DX K9): <see cref="Prepare"/> checks the declared content for a
    /// target (<see cref="ContentValidator"/>), copies each source to its <c>shipped:/</c> location under
    /// StreamingAssets, writes the <see cref="ContentManifest"/>, checks the shipped files, and fails at
    /// <see cref="ContentValidationLevel.Error"/>; <see cref="Cleanup"/> removes what it placed. The build hook calls
    /// exactly these, only when content is declared; CI can call them directly (or through <see cref="DataContentCli"/>).
    /// </summary>
    /// <remarks>
    /// The build never damages or leaves junk in the project: placements are recorded in <c>Library/DataCore/LastBuild.json</c>
    /// and in a record beside StreamingAssets (<see cref="MarkerPath"/>: a hidden file Unity neither imports nor ships, so recovery
    /// works without <c>Library/</c>); a file is
    /// removed only while it still has the bytes the build placed; a failed or cancelled build is cleaned up after the build,
    /// on the next editor load, or at the next build (<see cref="Recover"/>). Content prepared by <c>DataContentCli prepare</c>
    /// stays until <c>DataContentCli cleanup</c>: the build hook then uses it as it is (it places nothing and only checks it).
    /// </remarks>
    public static class DataContentBuild
    {
        public const string OwnerBuild = "build", OwnerCli = "cli", OwnerApi = "api";

        /// <summary>
        /// Where the placement record of a content folder is kept until cleanup: a hidden file next to the StreamingAssets folder
        /// (<c>Assets/.datacore-placed-&lt;root&gt;.json</c>). Unity does not import files starting with a dot, and only StreamingAssets
        /// is copied into a player, so the record is never shipped (a record inside StreamingAssets would be).
        /// </summary>
        public static string MarkerPath(string streamingAssetsPath, string root)
        {
            var streaming = Path.GetFullPath(streamingAssetsPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var safe = new string((root ?? "DataCore").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '_').ToArray());
            return Path.Combine(Path.GetDirectoryName(streaming), ".datacore-placed-" + safe + ".json");
        }

        private static readonly List<ContentSet> _registered = new List<ContentSet>();
        private static readonly List<Func<IEnumerable<ContentSet>>> _providers = new List<Func<IEnumerable<ContentSet>>>();

        /// <summary>This Unity project's folder (the parent of <c>Assets</c>).</summary>
        public static string ProjectPath => Path.GetDirectoryName(Application.dataPath);

        /// <summary>Declares content in code (it ships with every build until <see cref="Unregister"/>).</summary>
        public static void Register(ContentSet content)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            lock (_registered) if (!_registered.Contains(content)) _registered.Add(content);
        }

        public static bool Unregister(ContentSet content) { lock (_registered) return _registered.Remove(content); }

        /// <summary>
        /// Adds a source of content lists asked at every build and check, e.g. the content plans of the components
        /// in the build's scenes. It must be cheap when there is nothing to declare. Dispose the result to remove it.
        /// </summary>
        public static IDisposable AddProvider(Func<IEnumerable<ContentSet>> provider)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            lock (_providers) _providers.Add(provider);
            return new Removal(() => { lock (_providers) _providers.Remove(provider); });
        }

        private sealed class Removal : IDisposable
        {
            private Action _a;
            public Removal(Action a) { _a = a; }
            public void Dispose() { _a?.Invoke(); _a = null; }
        }

        /// <summary>Every declared content list: Project Settings, <see cref="Register"/>ed lists and providers. Empty ones are left out.</summary>
        public static IReadOnlyList<ContentSet> Declared(DataContentSettings settings = null) => Declared(settings, null);

        internal static IReadOnlyList<ContentSet> Declared(DataContentSettings settings, string projectPath)
        {
            settings ??= DataContentSettings.Instance;
            var all = new List<ContentSet>();
            if (settings.HasContent) all.Add(settings.ToContentSet(projectPath));
            lock (_registered) all.AddRange(_registered);
            List<Func<IEnumerable<ContentSet>>> providers;
            lock (_providers) providers = _providers.ToList();
            foreach (var p in providers) all.AddRange(p() ?? Enumerable.Empty<ContentSet>());
            return all.Where(s => s != null && !s.IsEmpty).ToList();
        }

        /// <summary>
        /// The build's root assets: <paramref name="baseRoots"/> (default <see cref="DataAssets.DefaultBuildRoots"/>: enabled
        /// scenes and <c>Resources</c> assets) plus the project sources (<c>Assets/…</c>, <c>Packages/…</c>) of <paramref name="content"/>.
        /// </summary>
        public static IReadOnlyList<string> BuildRoots(IEnumerable<ContentSet> content, IEnumerable<string> baseRoots = null)
            => (baseRoots ?? DataAssets.DefaultBuildRoots())
                .Concat((content ?? Enumerable.Empty<ContentSet>()).Where(c => c != null).SelectMany(c => c.Items).Select(i => i.Source).Where(x => !string.IsNullOrEmpty(x))
                    .Select(x => x.Replace('\\', '/')).Where(x => x.StartsWith("Assets/", StringComparison.Ordinal) || x.StartsWith("Packages/", StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal).ToList();

        /// <summary>The data assets a build with this content ships to StreamingAssets (<see cref="DataAssets.ShippedToStreamingAssets(IEnumerable{string})"/> over <see cref="BuildRoots"/>).</summary>
        public static IReadOnlyList<DataAssetShipEntry> ShippedDataAssets(IEnumerable<ContentSet> content, IEnumerable<string> baseRoots = null)
            => DataAssets.ShippedToStreamingAssets(BuildRoots(content, baseRoots));

        /// <summary>The declared content plus the data assets of <paramref name="options"/>, as one list.</summary>
        internal static ContentSet AllContent(DataContentBuildOptions options)
        {
            var all = ContentSet.Merge(options.Content ?? Declared());
            foreach (var e in options.DataAssets ?? Array.Empty<DataAssetShipEntry>())
                if (e != null && !string.IsNullOrEmpty(e.Location) && !string.IsNullOrEmpty(e.SourceFile))
                    all.Items.Add(new ContentItem(e.Location, e.SourceFile) { Format = e.Format });
            return all;
        }

        /// <summary>Data assets with values that cannot be read (they load as null).</summary>
        private static IEnumerable<PlatformIssue> AssetIssues(DataContentBuildOptions options)
            => (options.DataAssets ?? Array.Empty<DataAssetShipEntry>()).Where(e => e?.Asset != null && e.Asset.FailedValues > 0)
                .Select(e => Issue("format", e.Location ?? e.AssetPath, PlatformIssueSeverity.Warning,
                    $"data asset '{e.AssetPath}' has {e.Asset.FailedValues} values that cannot be read as their field's type; they load as null.",
                    "fix the file or the field types in the importer"));

        /// <summary>The platform capabilities a build target has (WebGL, Android, iOS; anything else: desktop).</summary>
        public static PlatformCapabilities CapabilitiesFor(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.WebGL: return PlatformValidator.WebGL;
                case BuildTarget.Android: return PlatformValidator.Mobile;
                case BuildTarget.iOS: case BuildTarget.tvOS: case BuildTarget.VisionOS: return PlatformValidator.Ios;
                default: return PlatformValidator.Desktop;
            }
        }

        /// <summary>
        /// Why <paramref name="root"/> cannot be the content folder under StreamingAssets, or <c>null</c>: it must be a non-empty
        /// relative path without <c>..</c>, drive letters, <c>:</c> or a leading slash (no absolute or UNC paths).
        /// </summary>
        public static string RootProblem(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return "the content root is empty.";
            var r = root.Replace('\\', '/');
            if (r.StartsWith("/", StringComparison.Ordinal) || r.IndexOf(':') >= 0 || Path.IsPathRooted(root)) return $"the content root '{root}' is an absolute, drive or UNC path.";
            if (r.Split('/').Any(s => s == ".." || (s.Length > 0 && s.Trim('.').Length == 0))) return $"the content root '{root}' leaves StreamingAssets ('..').";
            if (r.Split('/').All(s => s.Length == 0 || s == ".")) return "the content root is empty.";
            return null;
        }

        /// <summary>
        /// Checks the declared content for a target without placing anything (the Studio Platform tab, the
        /// <c>Tools/DataCore/Validate Content</c> menu, <c>DataContentCli validate</c>).
        /// </summary>
        public static IReadOnlyList<PlatformIssue> Validate(PlatformCapabilities target, DataContentBuildOptions options = null)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            options ??= DataContentBuildOptions.FromSettings();
            var issues = new List<PlatformIssue>(options.SetupIssues);
            if (RootProblem(options.Root) is string rp) { issues.Add(Issue("settings", "root", PlatformIssueSeverity.Error, rp)); return issues; }
            var content = AllContent(options);
            if (content.IsEmpty) return issues;
            var (project, _, dir) = Paths(options);
            issues.AddRange(ContentValidator.Validate(content, Files(project, dir), target, ValidationOptions(options)));
            issues.AddRange(AssetIssues(options));
            return issues;
        }

        public static IReadOnlyList<PlatformIssue> Validate(BuildTarget target, DataContentBuildOptions options = null)
            => Validate(CapabilitiesFor(target), options ?? DataContentBuildOptions.FromSettings(null, target));

        /// <summary>
        /// Gets the declared content ready for a build of <paramref name="target"/>: cleans up what an earlier build left
        /// (<see cref="Recover"/>), checks the content, copies sources to their <c>shipped:/</c> locations under
        /// StreamingAssets/<see cref="DataContentBuildOptions.Root"/> (a folder source on <c>shipped:/</c> fills the root),
        /// writes <c>manifest.json</c>, checks the shipped files and writes the report (<c>Library/DataCore/LastBuild.json</c>).
        /// With nothing declared for the target it returns a skipped report and places nothing.
        /// </summary>
        /// <exception cref="BuildFailedException">Errors were found at <see cref="ContentValidationLevel.Error"/> (or the root is invalid); nothing placed is left behind.</exception>
        public static DataContentBuildReport Prepare(BuildTarget target, DataContentBuildOptions options = null)
        {
            options ??= DataContentBuildOptions.FromSettings(null, target);
            var caps = CapabilitiesFor(target);
            var report = new DataContentBuildReport { Target = target.ToString(), Platform = caps.Platform, Owner = options.Owner ?? OwnerApi };
            var project = Path.GetFullPath(options.ProjectPath ?? ProjectPath);
            report.ReportPath = options.ReportPath ?? Path.Combine(project, "Library", "DataCore", "LastBuild.json");
            if (RootProblem(options.Root) is string rootProblem)
                return Fail(report, new List<PlatformIssue>(options.SetupIssues) { Issue("settings", "root", PlatformIssueSeverity.Error, rootProblem, "use a folder name such as DataCore") }, options);

            var (_, streaming, dir) = Paths(options);
            report.ContentDirectory = dir;
            report.MarkerFile = MarkerPath(streaming, options.Root);
            report.ManifestPath = Path.Combine(dir, ContentManifest.DefaultFileName);
            var issues = new List<PlatformIssue>(options.SetupIssues);

            // What an earlier build left: cleaned now, unless DataContentCli prepared it and the build hook is running.
            var recovery = Recover(project, options.Root, options.StreamingAssetsPath, report.ReportPath, keepCli: report.Owner == OwnerBuild);
            foreach (var p in recovery.Problems) issues.Add(Issue("cleanup", dir, PlatformIssueSeverity.Warning, p, "it is removed by the next cleanup once it can be"));
            // What could not be removed is still ours: this build's cleanup removes it.
            foreach (var f in recovery.LeftFiles) report._placed.Add(f);
            foreach (var d in recovery.LeftDirs) if (!report._dirs.Contains(d)) report._dirs.Add(d);

            var content = AllContent(options);
            var items = content.Items.Where(i => i.AppliesTo(caps.Platform)).ToList();
            bool check = options.Level != ContentValidationLevel.Off;
            var vo = ValidationOptions(options);

            if (recovery.ActiveCli != null)
            {
                // CI flow: DataContentCli prepare → build → DataContentCli cleanup. The hook keeps the CLI's content as it is and checks it.
                report.UsedExisting = true;
                report.Manifest = recovery.ActiveCli.Manifest;
                if (check && File.Exists(report.ManifestPath))
                    try { issues.AddRange(ContentValidator.Validate(ContentManifest.Parse(File.ReadAllText(report.ManifestPath)), new ManagedFileSystem(dir, confined: true), "", caps, vo)); }
                    catch (Exception ex) when (ex is FormatException || ex is IOException) { issues.Add(Issue("format", report.ManifestPath, PlatformIssueSeverity.Error, "the prepared manifest cannot be read: " + ex.Message)); }
                if (Stop(options, issues)) return Fail(report, issues, options);
                report.Issues = issues;
                Write(report, markerToo: false);
                Log(report);
                return report;
            }

            if (items.Count == 0 && issues.Count == 0) { report.Skipped = true; return report; }
            if (items.Count == 0)
            {
                if (Stop(options, issues)) return Fail(report, issues, options);
                report.Issues = issues;
                report.Skipped = true;
                Log(report);
                return report;
            }

            if (check)
            {
                // The budget is checked on the manifest below, which also counts content already in the folder.
                issues.AddRange(ContentValidator.Validate(new ContentSet(items), Files(project, dir), caps, vo).Where(i => i.Kind != "budget"));
                issues.AddRange(AssetIssues(options));
                if (Stop(options, issues)) return Fail(report, issues, options);
            }

            var platformsOf = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var declared = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                // Plan every copy first, record it next to the content, then copy: a crash at any point can be undone.
                var plan = new List<(string Src, string Dst, string Rel, ContentItem Item)>();
                foreach (var item in items)
                {
                    if (DataLocation.MountOf(item.Location) != DataLocation.Shipped) continue;     // reported by the checks when it has a source
                    string rel;
                    try { rel = DataLocation.Parse(item.Location).Path; }
                    catch (Security.AccessDeniedException) { continue; }                          // reported by the checks
                    if (string.IsNullOrEmpty(item.Source)) { declared.Add(rel); continue; }
                    var src = Path.GetFullPath(Path.IsPathRooted(item.Source) ? item.Source : Path.Combine(project, item.Source));
                    if (Directory.Exists(src))
                    {
                        foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)))
                        {
                            var sub = f.Substring(src.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/');
                            var r = rel.Length == 0 ? sub : rel + "/" + sub;
                            plan.Add((f, Path.GetFullPath(Path.Combine(dir, r)), r, item));
                        }
                    }
                    else if (File.Exists(src))
                    {
                        if (rel.Length == 0) { if (!check) issues.Add(Issue("location", item.Location, PlatformIssueSeverity.Error, "is the content root; a single file needs a name.")); continue; }
                        plan.Add((src, Path.GetFullPath(Path.Combine(dir, rel)), rel, item));
                    }
                    else if (!check) issues.Add(Issue("location", item.Location, PlatformIssueSeverity.Error, $"its source '{item.Source}' does not exist."));
                }
                foreach (var (src, dst, rel, item) in plan)
                {
                    if (!IsInside(dir, dst)) continue;
                    if (string.Equals(rel, ContentManifest.DefaultFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(Issue("placement", item.Location, PlatformIssueSeverity.Error, $"'{rel}' is reserved in the content folder."));
                        continue;
                    }
                    if (File.Exists(dst))
                    {
                        // Already there: the project's own file (an earlier build's copies were removed above). Never overwritten or removed.
                        if (SameBytes(src, dst)) { declared.Add(rel); platformsOf[rel] = item.Platforms; continue; }
                        issues.Add(Issue("placement", item.Location, PlatformIssueSeverity.Error,
                            $"would overwrite '{dst}', which is already in StreamingAssets with different content.", "remove that file, or drop the source and ship the file as it is"));
                        continue;
                    }
                    EnsureDirectory(Path.GetDirectoryName(dst), report);
                    report._placed.Add(new PlacedFile(dst, Sha(src)));
                    WriteMarker(report);
                    File.Copy(src, dst, overwrite: false);
                    ClearReadOnly(dst);                       // copies of read-only (version-controlled) sources must stay removable
                    declared.Add(rel);
                    platformsOf[rel] = item.Platforms;
                }

                EnsureDirectory(dir, report);
                // Files left by an earlier build that could not be removed (e.g. locked) are not this build's content.
                var left = new HashSet<string>(recovery.LeftFiles.Select(f => Path.GetRelativePath(dir, f.Path).Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
                IFileSystem files = new ManagedFileSystem(dir, confined: true);
                if (left.Count > 0) files = new HidingFileSystem(files, left);
                var manifest = ContentManifest.Build(files, "", options.ContentVersion ?? content.ContentVersion,
                    p => platformsOf.TryGetValue(p, out var ps) && ps != null && ps.Count > 0 ? ps : null);
                report.Manifest = manifest;
                // An earlier build's manifest was restored or removed by the recovery above, so one here is the project's own.
                if (File.Exists(report.ManifestPath)) report.PreviousManifest = File.ReadAllBytes(report.ManifestPath);
                var text = manifest.ToString();
                report.ManifestSha = ContentManifest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(text));
                report.ManifestWritten = true;
                WriteMarker(report);
                if (File.Exists(report.ManifestPath)) ClearReadOnly(report.ManifestPath);
                File.WriteAllText(report.ManifestPath, text);

                if (check)
                {
                    vo.Checked = new HashSet<string>(manifest.Files.Select(f => f.Path).Where(p => declared.Contains(p) || declared.Any(d => d.Length == 0 || p.StartsWith(d + "/", StringComparison.Ordinal))), StringComparer.Ordinal);
                    issues.AddRange(ContentValidator.Validate(manifest, files, "", caps, vo));
                }
            }
            catch (Exception ex) when (!(ex is BuildFailedException) && !(ex is OutOfMemoryException))
            {
                issues.Add(Issue("location", dir, PlatformIssueSeverity.Error, "could not place the content: " + ex.Message));
                Cleanup(report);                              // never throws: the original error is the one reported
                report.Issues = issues;
                report.Failed = true;
                Write(report, markerToo: false);
                throw new BuildFailedException(report.Summary + "\n" + ex.GetType().Name + ": " + ex.Message);
            }

            if (Stop(options, issues))
            {
                Cleanup(report);
                return Fail(report, issues, options);
            }
            report.Issues = issues;
            Write(report, markerToo: true);
            Log(report);
            return report;
        }

        /// <summary>
        /// Removes the files and folders <see cref="Prepare"/> placed and restores the manifest that was there before. A file is
        /// removed only while it still has the bytes the build placed (a file someone put there since is kept). Never throws:
        /// what cannot be removed is kept and listed in <see cref="DataContentBuildReport.CleanupProblems"/>.
        /// </summary>
        public static void Cleanup(DataContentBuildReport report)
        {
            if (report == null || report.Skipped || report.CleanedUp || report.UsedExisting) return;
            var problems = new List<string>();
            void Try(string what, Action a)
            {
                try { a(); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { problems.Add($"{what}: {ex.Message}"); }
            }
            foreach (var f in report._placed)
            {
                int before = problems.Count;
                Try($"could not remove '{f.Path}'", () =>
                {
                    if (!File.Exists(f.Path)) return;
                    if (f.Sha256 != null && !string.Equals(Sha(f.Path), f.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        problems.Add($"kept '{f.Path}': it changed after the build placed it.");
                        return;
                    }
                    ClearReadOnly(f.Path);
                    File.Delete(f.Path);
                    if (File.Exists(f.Path + ".meta")) { ClearReadOnly(f.Path + ".meta"); File.Delete(f.Path + ".meta"); }
                });
                if (problems.Count > before && File.Exists(f.Path) && !problems[problems.Count - 1].StartsWith("kept", StringComparison.Ordinal)) report._leftFiles.Add(f);
            }
            if (report.ManifestWritten && report.ManifestPath != null)
                Try($"could not restore '{report.ManifestPath}'", () =>
                {
                    bool ours = File.Exists(report.ManifestPath) && (report.ManifestSha == null || string.Equals(Sha(report.ManifestPath), report.ManifestSha, StringComparison.OrdinalIgnoreCase));
                    if (File.Exists(report.ManifestPath) && !ours) { problems.Add($"kept '{report.ManifestPath}': it changed after the build wrote it."); return; }
                    if (File.Exists(report.ManifestPath)) ClearReadOnly(report.ManifestPath);
                    if (report.PreviousManifest != null) File.WriteAllBytes(report.ManifestPath, report.PreviousManifest);
                    else if (File.Exists(report.ManifestPath)) { File.Delete(report.ManifestPath); if (File.Exists(report.ManifestPath + ".meta")) File.Delete(report.ManifestPath + ".meta"); }
                });
            foreach (var d in report.CreatedDirectories.OrderByDescending(d => d.Length))
                Try($"could not remove '{d}'", () =>
                {
                    if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) { Directory.Delete(d); if (File.Exists(d + ".meta")) File.Delete(d + ".meta"); }
                    else if (Directory.Exists(d) && report._leftFiles.Count > 0) report._leftDirs.Add(d);
                });
            if (report.ContentDirectory != null && report.Touched)
                Try("could not update the placement record", () =>
                {
                    var marker = report.MarkerFile;
                    if (marker == null) return;
                    if (report._leftFiles.Count > 0 && Directory.Exists(report.ContentDirectory))
                    {
                        // Keep a record of what is still ours, so a later cleanup (next build, editor load, CLI) removes it.
                        var left = new DataContentBuildReport { Owner = report.Owner, ContentDirectory = report.ContentDirectory, MarkerFile = marker };
                        left._placed.AddRange(report._leftFiles);
                        left._dirs.AddRange(report._leftDirs);
                        WriteMarker(left);
                        return;
                    }
                    if (File.Exists(marker)) { ClearReadOnly(marker); File.Delete(marker); }
                    if (File.Exists(marker + ".meta")) File.Delete(marker + ".meta");
                    if (Directory.Exists(report.ContentDirectory) && !Directory.EnumerateFileSystemEntries(report.ContentDirectory).Any()
                        && report.CreatedDirectories.Contains(report.ContentDirectory))
                        foreach (var d in report.CreatedDirectories.OrderByDescending(d => d.Length))
                            if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) { Directory.Delete(d); if (File.Exists(d + ".meta")) File.Delete(d + ".meta"); }
                });
            report.CleanedUp = true;
            report.CleanupProblems = problems;
            if (!string.IsNullOrEmpty(report.ReportPath) && File.Exists(report.ReportPath)) Try("could not update the report", () => Write(report, markerToo: false));
        }

        /// <summary>Cleans up after the report at <paramref name="reportPath"/> (default <c>Library/DataCore/LastBuild.json</c>) if it was not; returns that report or <c>null</c>.</summary>
        public static DataContentBuildReport CleanupLast(string reportPath = null)
        {
            reportPath ??= Path.Combine(ProjectPath, "Library", "DataCore", "LastBuild.json");
            if (!File.Exists(reportPath)) return null;
            var r = DataContentBuildReport.FromJson(JsonNode.Parse(File.ReadAllText(reportPath)));
            r.ReportPath = reportPath;
            Cleanup(r);
            // Without Library/ (or with an older report) the marker in the content folder still knows what was placed.
            if (r.MarkerFile != null) RecoverMarker(r.MarkerFile, new List<string>(), keepCli: false);
            return r;
        }

        /// <summary>What <see cref="Recover"/> did.</summary>
        public sealed class Recovery
        {
            /// <summary>What could not be removed or restored (kept in place).</summary>
            public List<string> Problems { get; } = new List<string>();

            /// <summary>A <c>DataContentCli prepare</c> not yet cleaned up, kept because <c>keepCli</c> was set.</summary>
            public DataContentBuildReport ActiveCli { get; internal set; }

            /// <summary>Whether anything was cleaned up.</summary>
            public bool CleanedUp { get; internal set; }

            internal List<PlacedFile> LeftFiles { get; } = new List<PlacedFile>();
            internal List<string> LeftDirs { get; } = new List<string>();
        }

        /// <summary>
        /// Undoes what an earlier <see cref="Prepare"/> left in the project because its build failed, was cancelled or crashed:
        /// from <c>Library/DataCore/LastBuild.json</c>, and from the placement record in the content folder (so it works without
        /// <c>Library/</c>). Restores the project's own <c>manifest.json</c>. With <paramref name="keepCli"/>, content placed by
        /// <c>DataContentCli prepare</c> is kept (returned in <see cref="Recovery.ActiveCli"/>). Cheap when nothing is left. Never throws.
        /// </summary>
        public static Recovery Recover(string projectPath = null, string root = null, string streamingAssetsPath = null, string reportPath = null, bool keepCli = true)
        {
            var result = new Recovery();
            try
            {
                var project = Path.GetFullPath(projectPath ?? ProjectPath);
                reportPath ??= Path.Combine(project, "Library", "DataCore", "LastBuild.json");
                string marker = null;
                if (RootProblem(root ?? "DataCore") == null)
                    marker = MarkerPath(streamingAssetsPath ?? Path.Combine(project, "Assets", "StreamingAssets"), root ?? "DataCore");
                if (File.Exists(reportPath))
                {
                    DataContentBuildReport last = null;
                    try { last = DataContentBuildReport.FromJson(JsonNode.Parse(File.ReadAllText(reportPath))); last.ReportPath = reportPath; }
                    catch (Exception ex) when (ex is FormatException || ex is IOException || ex is UnauthorizedAccessException) { result.Problems.Add($"'{reportPath}' cannot be read: {ex.Message}"); }
                    if (last != null && !last.CleanedUp && !last.Skipped && !last.UsedExisting)
                    {
                        if (keepCli && last.Owner == OwnerCli) { result.ActiveCli = last; return result; }
                        Cleanup(last);
                        result.Problems.AddRange(last.CleanupProblems);
                        result.LeftFiles.AddRange(last._leftFiles.Where(f => !result.LeftFiles.Any(x => string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase))));
                        result.LeftDirs.AddRange(last._leftDirs);
                        result.CleanedUp = true;
                        if (last.MarkerFile != null && last.MarkerFile != marker) RecoverMarker(last.MarkerFile, result.Problems, keepCli: false);
                    }
                }
                if (marker != null)
                {
                    bool had = File.Exists(marker);
                    var active = RecoverMarker(marker, result.Problems, keepCli, result);
                    if (active != null) result.ActiveCli = active;
                    else if (had) result.CleanedUp = true;
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { result.Problems.Add("recovery failed: " + ex.Message); }
            return result;
        }

        /// <summary>Cleans up from the placement record at <paramref name="marker"/>; returns the record when it is a kept CLI preparation.</summary>
        private static DataContentBuildReport RecoverMarker(string marker, List<string> problems, bool keepCli, Recovery into = null)
        {
            if (!File.Exists(marker)) return null;
            DataContentBuildReport r;
            try { r = ReadMarker(marker); }
            catch (Exception ex) when (ex is FormatException || ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                problems.Add($"'{marker}' cannot be read ({ex.Message}); nothing removed.");
                return null;
            }
            if (keepCli && r.Owner == OwnerCli) return r;
            Cleanup(r);
            problems.AddRange(r.CleanupProblems);
            into?.LeftFiles.AddRange(r._leftFiles.Where(f => !into.LeftFiles.Any(x => string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase))));
            into?.LeftDirs.AddRange(r._leftDirs);
            return null;
        }

        // ── placement record (marker) ──────────────────────────────

        private static void WriteMarker(DataContentBuildReport report)
        {
            var dir = report.ContentDirectory;
            var path = report.MarkerFile ?? throw new InvalidOperationException("no placement record path");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string Rel(string p) => Path.GetRelativePath(dir, p).Replace('\\', '/');
            var n = JsonNode.Object().Set("format", "datacore-placed").Set("version", 2).SetIf("owner", report.Owner)
                .Set("contentDirectory", Path.GetRelativePath(Path.GetDirectoryName(path), dir).Replace('\\', '/'))
                .Set("placed", JsonNode.Array(report._placed.Select(p => JsonNode.Object().Set("path", Rel(p.Path)).Set("sha256", p.Sha256))))
                .Set("createdDirectories", JsonNode.Array(report._dirs.Select(d => JsonNode.From(Rel(d)))))
                .Set("manifestWritten", report.ManifestWritten).SetIf("manifestSha256", report.ManifestSha);
            if (report.PreviousManifest != null) n.Set("previousManifest", Convert.ToBase64String(report.PreviousManifest));
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, n.ToJson(indented: true));
            if (File.Exists(path)) { ClearReadOnly(path); File.Replace(tmp, path, null); }
            else File.Move(tmp, path);
        }

        private static DataContentBuildReport ReadMarker(string marker)
        {
            var n = JsonNode.Parse(File.ReadAllText(marker));
            if (n.GetString("format") != "datacore-placed") throw new FormatException("not a DataCore placement record.");
            var dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(marker), n.Required("contentDirectory").AsString()));
            string Abs(string rel)
            {
                var full = Path.GetFullPath(Path.Combine(dir, rel));
                // Placed files must be inside the content folder; created folders may be its parents (StreamingAssets).
                return full;
            }
            var r = new DataContentBuildReport
            {
                Owner = n.GetString("owner"), ContentDirectory = dir, MarkerFile = marker, ManifestPath = Path.Combine(dir, ContentManifest.DefaultFileName),
                ManifestWritten = n.GetBoolean("manifestWritten"), ManifestSha = n.GetString("manifestSha256"),
                PreviousManifest = n.GetString("previousManifest") is string pm ? Convert.FromBase64String(pm) : null
            };
            foreach (var p in n["placed"]?.Items ?? Array.Empty<JsonNode>())
            {
                var full = Abs(p.Required("path").AsString());
                if (!IsInside(dir, full)) throw new FormatException($"placed path '{p.GetString("path")}' is outside the content folder.");
                r._placed.Add(new PlacedFile(full, p.GetString("sha256")));
            }
            foreach (var d in n["createdDirectories"]?.Items ?? Array.Empty<JsonNode>()) r._dirs.Add(Abs(d.AsString()));
            return r;
        }

        // ── helpers ────────────────────────────────────────────────

        internal static (string Project, string Streaming, string Dir) Paths(DataContentBuildOptions o)
        {
            var project = Path.GetFullPath(o.ProjectPath ?? ProjectPath);
            var streaming = Path.GetFullPath(o.StreamingAssetsPath ?? Path.Combine(project, "Assets", "StreamingAssets"));
            return (project, streaming, Path.GetFullPath(Path.Combine(streaming, o.Root)));
        }

        /// <summary>The project as the default mount, the content folder as <c>shipped:</c> (read-only).</summary>
        private static IFileSystem Files(string project, string dir)
        {
            var fs = new MountedFileSystem(new ManagedFileSystem(project));
            fs.Mount(DataLocation.Shipped, Directory.Exists(dir) ? (IFileSystem)new ManagedFileSystem(dir, confined: true) : new InMemoryFileSystem(), readOnly: true);
            return fs;
        }

        private static ContentValidationOptions ValidationOptions(DataContentBuildOptions o)
            => new ContentValidationOptions { Budget = o.Budget, Published = o.Published, Credentials = o.Credentials, Connectors = o.Connectors };

        private static bool Stop(DataContentBuildOptions o, List<PlatformIssue> issues)
            => o.Level == ContentValidationLevel.Error && issues.Any(i => i.Severity == PlatformIssueSeverity.Error)
               || issues.Any(i => i.Kind == "settings" && i.Name == "root");

        private static DataContentBuildReport Fail(DataContentBuildReport report, List<PlatformIssue> issues, DataContentBuildOptions options)
        {
            report.Issues = issues;
            report.Failed = true;
            try { Write(report, markerToo: false); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            var errors = issues.Where(i => i.Severity == PlatformIssueSeverity.Error).Take(20).Select(i => "  " + i);
            throw new BuildFailedException(report.Summary + "\n" + string.Join("\n", errors)
                + "\n(Project Settings → DataCore sets the level: Error fails the build, Warn only logs.)");
        }

        private static void Log(DataContentBuildReport report)
        {
            foreach (var i in report.Issues.Where(i => i.Severity != PlatformIssueSeverity.Info)) Debug.LogWarning("[DataCore] " + i);
            Debug.Log(report.Summary);
        }

        private static void Write(DataContentBuildReport report, bool markerToo)
        {
            if (report.UsedExisting) return;      // the CLI's record (LastBuild.json, marker) stays as it is until its cleanup
            if (markerToo && report.Touched) WriteMarker(report);
            if (string.IsNullOrEmpty(report.ReportPath)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(report.ReportPath));
            File.WriteAllText(report.ReportPath, report.ToJson().ToJson(indented: true));
        }

        private static void EnsureDirectory(string dir, DataContentBuildReport report)
        {
            var missing = new Stack<string>();
            for (var d = dir; !string.IsNullOrEmpty(d) && !Directory.Exists(d); d = Path.GetDirectoryName(d)) missing.Push(d);
            while (missing.Count > 0)
            {
                var d = missing.Pop();
                Directory.CreateDirectory(d);
                report._dirs.Add(d);
            }
        }

        private static void ClearReadOnly(string path)
        {
            var a = File.GetAttributes(path);
            if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
        }

        private static string Sha(string path)
        {
            using (var s = File.OpenRead(path)) return ContentManifest.Hash(s).Sha256;
        }

        private static bool SameBytes(string a, string b)
        {
            var fa = new FileInfo(a); var fb = new FileInfo(b);
            if (fa.Length != fb.Length) return false;
            return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }

        private static bool IsInside(string dir, string path)
        {
            var root = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        private static PlatformIssue Issue(string kind, string name, PlatformIssueSeverity s, string message, string remedy = null) => new PlatformIssue(kind, name, s, message, remedy);

        // ── menu ───────────────────────────────────────────────────

        [MenuItem("Tools/DataCore/Validate Content", false, 40)]
        internal static void ValidateContentMenu()
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            var options = DataContentBuildOptions.FromSettings(null, target);
            var declared = AllContent(options);
            if (declared.IsEmpty && options.SetupIssues.Count == 0)
            {
                EditorUtility.DisplayDialog("DataCore content", "No content is declared (Project Settings → DataCore, DataContentBuild.Register or a provider): builds are not changed.", "OK");
                return;
            }
            var issues = Validate(CapabilitiesFor(target), options);
            foreach (var i in issues) Debug.Log("[DataCore] " + i);
            int errors = issues.Count(i => i.Severity == PlatformIssueSeverity.Error), warnings = issues.Count(i => i.Severity == PlatformIssueSeverity.Warning);
            EditorUtility.DisplayDialog("DataCore content", $"{target}: {declared.Items.Count} items, {errors} errors, {warnings} warnings." + (issues.Count > 0 ? " Details in the Console." : ""), "OK");
        }
    }

    /// <summary>
    /// The build hook (DX §7 D2): always registered; it places nothing unless content is declared. Before every build it
    /// first undoes what a failed or cancelled earlier build left (<see cref="DataContentBuild.Recover"/>), then calls
    /// <see cref="DataContentBuild.Prepare"/>; after the build (or, when the build failed, at the next editor update) it
    /// calls <see cref="DataContentBuild.Cleanup"/>. Content prepared by <c>DataContentCli prepare</c> is used as it is.
    /// </summary>
    internal sealed class DataContentBuildProcessor : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        internal static DataContentBuildReport Last;

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            Last = null;
            // Post-process is not called when a build fails or is cancelled: clean up at the next editor update instead.
            EditorApplication.delayCall -= AfterBuild;
            EditorApplication.delayCall += AfterBuild;
            Last = Preprocess(report.summary.platform, DataContentSettings.Instance);
        }

        public void OnPostprocessBuild(BuildReport report) => AfterBuild();

        private static void AfterBuild()
        {
            var last = Last;
            Last = null;
            if (last != null && DataContentSettings.Instance.CleanupAfterBuild) DataContentBuild.Cleanup(last);
            if (last?.CleanupProblems.Count > 0) Debug.LogWarning("[DataCore] cleanup after the build kept: " + string.Join("; ", last.CleanupProblems));
        }

        /// <summary><c>null</c> when nothing is declared (after undoing what an earlier failed build left).</summary>
        internal static DataContentBuildReport Preprocess(BuildTarget target, DataContentSettings settings, IEnumerable<string> buildRoots = null, string projectPath = null)
        {
            settings ??= DataContentSettings.Instance;
            var recovery = DataContentBuild.Recover(projectPath, settings.RootSetting, keepCli: true);
            if (recovery.Problems.Count > 0) Debug.LogWarning("[DataCore] cleaning up after an earlier build kept: " + string.Join("; ", recovery.Problems));
            var options = DataContentBuildOptions.FromSettings(settings, target, buildRoots, projectPath);
            options.Owner = DataContentBuild.OwnerBuild;
            if (recovery.ActiveCli == null && options.Content.Count == 0 && (options.DataAssets?.Count ?? 0) == 0 && options.SetupIssues.Count == 0) return null;
            return DataContentBuild.Prepare(target, options);
        }
    }

    /// <summary>A file system without some files (paths relative to its root): leftovers the manifest must not list or read.</summary>
    internal sealed class HidingFileSystem : IFileSystem, IDirectoryListing
    {
        private readonly IFileSystem _inner;
        private readonly HashSet<string> _hidden;
        public HidingFileSystem(IFileSystem inner, HashSet<string> hidden) { _inner = inner; _hidden = hidden; }
        private static string Norm(string p)
        {
            var n = (p ?? "").Replace('\\', '/');
            while (n.StartsWith("./", StringComparison.Ordinal)) n = n.Substring(2);
            return n == "." ? "" : n.TrimStart('/');
        }
        private bool Hidden(string p) => _hidden.Contains(Norm(p));
        public bool Exists(string path) => !Hidden(path) && _inner.Exists(path);
        public Stream OpenRead(string path) => Hidden(path) ? throw new FileNotFoundException("hidden", path) : _inner.OpenRead(path);
        public Stream OpenWrite(string path) => _inner.OpenWrite(path);
        public bool Delete(string path) => _inner.Delete(path);
        public string Resolve(string path) => _inner.Resolve(path);
        public IEnumerable<string> List(string directory, string pattern = "*")
        {
            var dir = Norm(directory);
            return _inner.List(directory, pattern).Where(f => !_hidden.Contains((dir.Length == 0 ? "" : dir + "/") + Path.GetFileName(f))).ToList();
        }
        public IEnumerable<string> ListDirectories(string directory) => _inner is IDirectoryListing d ? d.ListDirectories(directory) : Enumerable.Empty<string>();
    }

    /// <summary>On editor load (delayed), undoes what a failed, cancelled or crashed build left in StreamingAssets.</summary>
    [InitializeOnLoad]
    internal static class DataContentRecoveryOnLoad
    {
        static DataContentRecoveryOnLoad() => EditorApplication.delayCall += Run;

        private static void Run()
        {
            if (BuildPipeline.isBuildingPlayer || DataContentBuildProcessor.Last != null) return;
            var r = DataContentBuild.Recover(null, DataContentSettings.Instance.RootSetting, keepCli: true);
            if (r.Problems.Count > 0) Debug.LogWarning("[DataCore] cleaning up after an earlier build kept: " + string.Join("; ", r.Problems));
        }
    }
}
