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
        /// <summary>The content to ship; <c>null</c>: what is declared (<see cref="DataContentBuild.Declared"/>).</summary>
        public IReadOnlyList<ContentSet> Content { get; set; }

        /// <summary>Error (default) fails on errors, Warn logs them, Off skips the checks.</summary>
        public ContentValidationLevel Level { get; set; } = ContentValidationLevel.Error;

        /// <summary>Written to the manifest; <c>null</c>: the content list's version, else a fingerprint of the files.</summary>
        public string ContentVersion { get; set; }

        /// <summary>Folder under StreamingAssets (<c>ShippedContentOptions.Root</c>).</summary>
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

        /// <summary>The build's roots for the data-asset ship list (<see cref="DataContentBuild.ShippedAssets"/>); <c>null</c>: <see cref="DataContentBuildRoots.ForBuild"/>.</summary>
        public DataContentBuildRoots Roots { get; set; }

        /// <summary>Where the report goes; <c>null</c>: <c>Library/DataCore/LastBuild.json</c>; empty: not written.</summary>
        public string ReportPath { get; set; }

        /// <summary>The project's settings (Project Settings → DataCore) and every declared content list.</summary>
        public static DataContentBuildOptions FromSettings(DataContentSettings settings = null, BuildTarget? target = null, DataContentBuildRoots roots = null)
        {
            settings ??= DataContentSettings.Instance;
            var caps = DataContentBuild.CapabilitiesFor(target ?? EditorUserBuildSettings.activeBuildTarget);
            DataDefinitions published = null;
            if (!string.IsNullOrWhiteSpace(settings.PublishedDefinitions))
                published = DataDefinitions.Parse(File.ReadAllText(Path.Combine(DataContentBuild.ProjectPath, settings.PublishedDefinitions)));
            return new DataContentBuildOptions
            {
                Content = DataContentBuild.Declared(settings, roots), Roots = roots, Level = settings.Level, Root = settings.Root,
                ContentVersion = string.IsNullOrWhiteSpace(settings.ContentVersion) ? null : settings.ContentVersion,
                Budget = settings.BudgetFor(caps), Published = published
            };
        }
    }

    /// <summary>
    /// What a build starts from (its root assets): the enabled build scenes, the <c>Resources</c> folders and the sources of
    /// the declared content, as project-relative paths. A data asset whose shipping is automatic ships only if these depend on it.
    /// </summary>
    public sealed class DataContentBuildRoots
    {
        public DataContentBuildRoots(IEnumerable<string> scenes = null, IEnumerable<string> resourcesFolders = null, IEnumerable<string> content = null)
        {
            Scenes = (scenes ?? Enumerable.Empty<string>()).ToList();
            ResourcesFolders = (resourcesFolders ?? Enumerable.Empty<string>()).ToList();
            Content = (content ?? Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal).ToList();
        }

        public IReadOnlyList<string> Scenes { get; }
        public IReadOnlyList<string> ResourcesFolders { get; }

        /// <summary>Sources of declared content inside the project (<c>Assets/…</c>, <c>Packages/…</c>).</summary>
        public IReadOnlyList<string> Content { get; }

        /// <summary>All roots in one list (for <c>AssetDatabase.GetDependencies</c>).</summary>
        public IReadOnlyList<string> All => Scenes.Concat(ResourcesFolders).Concat(Content).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>These roots plus the project-relative <paramref name="sources"/> of declared content.</summary>
        public DataContentBuildRoots WithContent(IEnumerable<string> sources)
            => new DataContentBuildRoots(Scenes, ResourcesFolders, Content.Concat((sources ?? Enumerable.Empty<string>())
                .Select(x => x.Replace('\\', '/')).Where(x => x.StartsWith("Assets/", StringComparison.Ordinal) || x.StartsWith("Packages/", StringComparison.Ordinal))));

        /// <summary>The enabled scenes of the build settings (or <paramref name="scenes"/>) and every <c>Resources</c> folder under <c>Assets</c>.</summary>
        public static DataContentBuildRoots ForBuild(IEnumerable<string> scenes = null)
        {
            scenes ??= EditorBuildSettings.scenes.Where(s => s.enabled && !string.IsNullOrEmpty(s.path)).Select(s => s.path);
            var resources = Directory.Exists("Assets")
                ? Directory.GetDirectories("Assets", "Resources", SearchOption.AllDirectories).Select(d => d.Replace('\\', '/'))
                : Enumerable.Empty<string>();
            return new DataContentBuildRoots(scenes, resources);
        }
    }

    /// <summary>
    /// The contract with the data-asset importer (group E): the data assets a build with these roots ships to StreamingAssets,
    /// as content items (<c>shipped:/…</c> location, asset file as source, format). Rules on the importer's side: an asset set to
    /// StreamingAssets always ships; an Auto asset over 1 MB ships only if the roots depend on it; assets under <c>Packages/</c>
    /// only when set explicitly; invalid or empty shipped paths are never listed.
    /// </summary>
    public interface IShippedAssetList
    {
        IEnumerable<ContentItem> Shipped(DataContentBuildRoots roots);
    }

    /// <summary>What <see cref="DataContentBuild.Prepare"/> did: issues, the files it placed and the manifest. Written as <c>LastBuild.json</c>.</summary>
    public sealed class DataContentBuildReport
    {
        public string Target { get; internal set; }
        public string Platform { get; internal set; }
        public DateTimeOffset Time { get; internal set; } = DateTimeOffset.UtcNow;

        /// <summary>Nothing was declared for the target: nothing was read, written or checked.</summary>
        public bool Skipped { get; internal set; }

        public IReadOnlyList<PlatformIssue> Issues { get; internal set; } = Array.Empty<PlatformIssue>();
        public ContentManifest Manifest { get; internal set; }

        /// <summary>The shipped content folder (StreamingAssets/Root).</summary>
        public string ContentDirectory { get; internal set; }
        public string ManifestPath { get; internal set; }

        /// <summary>Files the build copied in (removed by <see cref="DataContentBuild.Cleanup"/>).</summary>
        public IReadOnlyList<string> PlacedFiles => _placed;

        /// <summary>Folders the build created (removed when empty).</summary>
        public IReadOnlyList<string> CreatedDirectories => _dirs;

        public bool CleanedUp { get; internal set; }

        /// <summary>The checks found errors at <see cref="ContentValidationLevel.Error"/>: the build was stopped.</summary>
        public bool Failed { get; internal set; }

        public string ReportPath { get; internal set; }

        public int Errors => Issues.Count(i => i.Severity == PlatformIssueSeverity.Error);
        public int Warnings => Issues.Count(i => i.Severity == PlatformIssueSeverity.Warning);

        internal readonly List<string> _placed = new List<string>();
        internal readonly List<string> _dirs = new List<string>();
        internal bool ManifestWritten;
        internal byte[] PreviousManifest;

        /// <summary>The one-line console summary.</summary>
        public string Summary => Skipped
            ? $"[DataCore] content for {Platform}: nothing declared."
            : $"[DataCore] content for {Platform}: {Manifest?.Files.Count ?? 0} files ({Size(Manifest?.TotalBytes ?? 0)}), {_placed.Count} placed, {Errors} errors, {Warnings} warnings"
              + (Failed ? " — build stopped" : "") + (string.IsNullOrEmpty(ReportPath) ? "." : $" → {ReportPath}");

        private static string Size(long b) => b >= 1 << 20 ? $"{b / 1048576.0:0.#} MB" : b >= 1024 ? $"{b / 1024.0:0.#} KB" : $"{b} bytes";

        public JsonNode ToJson()
        {
            var issues = JsonNode.Array(Issues.Select(i => JsonNode.Object().Set("severity", i.Severity.ToString()).Set("kind", i.Kind).Set("name", i.Name)
                .Set("message", i.Message).SetIf("remedy", i.Remedy)));
            var n = JsonNode.Object().Set("format", "datacore-build-report").Set("version", 1).SetIf("target", Target).SetIf("platform", Platform)
                .Set("time", Time.ToString("o", System.Globalization.CultureInfo.InvariantCulture)).Set("skipped", Skipped).Set("failed", Failed)
                .Set("cleanedUp", CleanedUp).Set("errors", Errors).Set("warnings", Warnings).Set("issues", issues)
                .SetIf("contentDirectory", ContentDirectory).SetIf("manifestPath", ManifestPath).Set("manifestWritten", ManifestWritten)
                .Set("placed", JsonNode.Array(_placed.Select(JsonNode.From))).Set("createdDirectories", JsonNode.Array(_dirs.Select(JsonNode.From)));
            if (PreviousManifest != null) n.Set("previousManifest", Convert.ToBase64String(PreviousManifest));
            if (Manifest != null) n.Set("manifest", Manifest.ToJson());
            return n;
        }

        /// <summary>Reads a report (for <see cref="DataContentBuild.Cleanup"/> after a separate build step). Issues are not read back.</summary>
        public static DataContentBuildReport FromJson(JsonNode n)
        {
            if (n == null || n.GetString("format") != "datacore-build-report") throw new FormatException("Not a DataCore build report.");
            var r = new DataContentBuildReport
            {
                Target = n.GetString("target"), Platform = n.GetString("platform"), Skipped = n.GetBoolean("skipped"), Failed = n.GetBoolean("failed"),
                CleanedUp = n.GetBoolean("cleanedUp"), ContentDirectory = n.GetString("contentDirectory"), ManifestPath = n.GetString("manifestPath"),
                ManifestWritten = n.GetBoolean("manifestWritten"),
                PreviousManifest = n.GetString("previousManifest") is string pm ? Convert.FromBase64String(pm) : null,
                Manifest = n["manifest"] is JsonNode m && !m.IsNull ? ContentManifest.FromJson(m) : null
            };
            foreach (var p in n["placed"]?.Items ?? Array.Empty<JsonNode>()) r._placed.Add(p.AsString());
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
    public static class DataContentBuild
    {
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

        /// <summary>
        /// Every declared content list, plus the data assets that ship to StreamingAssets (<see cref="ShippedAssets"/>) for a
        /// build whose roots are <paramref name="roots"/> (default: <see cref="DataContentBuildRoots.ForBuild"/>). The roots
        /// always include the sources of the declared content.
        /// </summary>
        public static IReadOnlyList<ContentSet> Declared(DataContentSettings settings, DataContentBuildRoots roots)
        {
            settings ??= DataContentSettings.Instance;
            var all = new List<ContentSet>();
            if (settings.HasContent) all.Add(settings.ToContentSet());
            lock (_registered) all.AddRange(_registered);
            List<Func<IEnumerable<ContentSet>>> providers;
            lock (_providers) providers = _providers.ToList();
            foreach (var p in providers) all.AddRange(p() ?? Enumerable.Empty<ContentSet>());
            all = all.Where(s => s != null && !s.IsEmpty).ToList();
            var assets = ShippedAssets;
            if (assets != null)
            {
                var sources = all.SelectMany(s => s.Items).Select(i => i.Source).Where(x => !string.IsNullOrEmpty(x));
                var shipped = assets.Shipped((roots ?? DataContentBuildRoots.ForBuild()).WithContent(sources))?.Where(i => i != null).ToList();
                if (shipped != null && shipped.Count > 0) all.Add(new ContentSet(shipped));
            }
            return all;
        }

        /// <summary>
        /// The data assets that ship to StreamingAssets (DX K6), asked for every build with the build's roots; <c>null</c>
        /// when no importer is installed. Each item is a <c>shipped:/</c> location with the asset file as its source. The
        /// data-asset importer (group E, <c>DataAssets.ShippedToStreamingAssets(roots)</c>) sets this.
        /// </summary>
        public static IShippedAssetList ShippedAssets { get; set; }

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
        /// Checks the declared content for a target without placing anything (the Studio Platform tab, the
        /// <c>Tools/DataCore/Validate Content</c> menu, <c>DataContentCli validate</c>).
        /// </summary>
        public static IReadOnlyList<PlatformIssue> Validate(PlatformCapabilities target, DataContentBuildOptions options = null)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            options ??= DataContentBuildOptions.FromSettings();
            var content = ContentSet.Merge(options.Content ?? Declared());
            if (content.IsEmpty) return Array.Empty<PlatformIssue>();
            var (project, _, dir) = Paths(options);
            return ContentValidator.Validate(content, Files(project, dir), target, ValidationOptions(options));
        }

        public static IReadOnlyList<PlatformIssue> Validate(BuildTarget target, DataContentBuildOptions options = null)
            => Validate(CapabilitiesFor(target), options ?? DataContentBuildOptions.FromSettings(null, target));

        /// <summary>
        /// Gets the declared content ready for a build of <paramref name="target"/>: checks it, copies sources to their
        /// <c>shipped:/</c> locations under StreamingAssets/<see cref="DataContentBuildOptions.Root"/>, writes
        /// <c>manifest.json</c>, checks the shipped files and writes the report (<c>Library/DataCore/LastBuild.json</c>).
        /// With nothing declared for the target it returns a skipped report and touches nothing.
        /// </summary>
        /// <exception cref="BuildFailedException">Errors were found at <see cref="ContentValidationLevel.Error"/>; nothing placed is left behind.</exception>
        public static DataContentBuildReport Prepare(BuildTarget target, DataContentBuildOptions options = null)
        {
            options ??= DataContentBuildOptions.FromSettings(null, target);
            var caps = CapabilitiesFor(target);
            var content = ContentSet.Merge(options.Content ?? Declared());
            var report = new DataContentBuildReport { Target = target.ToString(), Platform = caps.Platform };
            var items = content.Items.Where(i => i.AppliesTo(caps.Platform)).ToList();
            if (items.Count == 0) { report.Skipped = true; return report; }

            var (project, streaming, dir) = Paths(options);
            report.ContentDirectory = dir;
            report.ManifestPath = Path.Combine(dir, ContentManifest.DefaultFileName);
            report.ReportPath = options.ReportPath ?? Path.Combine(project, "Library", "DataCore", "LastBuild.json");
            CleanupStale(report.ReportPath);
            var issues = new List<PlatformIssue>();
            var vo = ValidationOptions(options);
            bool check = options.Level != ContentValidationLevel.Off;

            if (check)
            {
                // The budget is checked on the manifest below, which also counts content already in the folder.
                issues.AddRange(ContentValidator.Validate(new ContentSet(items), Files(project, dir), caps, vo).Where(i => i.Kind != "budget"));
                if (Stop(options, issues)) return Fail(report, issues, options);
            }

            // Place every source on shipped:/ into the content folder.
            var platformsOf = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var declared = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var item in items)
                {
                    if (DataLocation.MountOf(item.Location) != DataLocation.Shipped) continue;
                    string rel;
                    try { rel = DataLocation.Parse(item.Location).Path; }
                    catch (Security.AccessDeniedException) { continue; }   // reported by the checks
                    if (string.IsNullOrEmpty(item.Source))
                    {
                        declared.Add(rel);
                        continue;
                    }
                    var src = Path.GetFullPath(Path.IsPathRooted(item.Source) ? item.Source : Path.Combine(project, item.Source));
                    var dst = Path.GetFullPath(Path.Combine(dir, rel));
                    if (!IsInside(dir, dst)) continue;
                    if (Directory.Exists(src))
                    {
                        foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)))
                        {
                            var sub = f.Substring(src.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/');
                            var r = rel.Length == 0 ? sub : rel + "/" + sub;
                            Place(f, Path.Combine(dir, r), report, issues, item.Location);
                            declared.Add(r);
                            platformsOf[r] = item.Platforms;
                        }
                    }
                    else if (File.Exists(src))
                    {
                        Place(src, dst, report, issues, item.Location);
                        declared.Add(rel);
                        platformsOf[rel] = item.Platforms;
                    }
                    else if (!check) issues.Add(Issue("location", item.Location, PlatformIssueSeverity.Error, $"its source '{item.Source}' does not exist."));
                }

                EnsureDirectory(dir, report);
                var files = new ManagedFileSystem(dir, confined: true);
                var manifest = ContentManifest.Build(files, "", options.ContentVersion ?? content.ContentVersion,
                    p => platformsOf.TryGetValue(p, out var ps) && ps != null && ps.Count > 0 ? ps : null);
                report.Manifest = manifest;
                // An earlier build's manifest was restored or removed by the stale cleanup above, so one here is the project's own.
                if (File.Exists(report.ManifestPath)) report.PreviousManifest = File.ReadAllBytes(report.ManifestPath);
                File.WriteAllText(report.ManifestPath, manifest.ToString());
                report.ManifestWritten = true;

                if (check)
                {
                    vo.Checked = new HashSet<string>(manifest.Files.Select(f => f.Path).Where(p => declared.Contains(p) || declared.Any(d => p.StartsWith(d + "/", StringComparison.Ordinal))), StringComparer.Ordinal);
                    issues.AddRange(ContentValidator.Validate(manifest, files, "", caps, vo));
                }
            }
            catch (Exception ex) when (!(ex is BuildFailedException) && !(ex is OutOfMemoryException))
            {
                issues.Add(Issue("location", dir, PlatformIssueSeverity.Error, "could not place the content: " + ex.Message));
                Cleanup(report);
                report.Issues = issues;
                report.Failed = true;
                Write(report);
                throw new BuildFailedException(report.Summary + "\n" + ex.Message);
            }

            if (Stop(options, issues))
            {
                Cleanup(report);
                return Fail(report, issues, options);
            }
            report.Issues = issues;
            Write(report);
            Log(report, options);
            return report;
        }

        /// <summary>Removes the files and folders <see cref="Prepare"/> placed and restores the manifest that was there before.</summary>
        public static void Cleanup(DataContentBuildReport report)
        {
            if (report == null || report.Skipped || report.CleanedUp) return;
            foreach (var f in report.PlacedFiles) { Delete(f); Delete(f + ".meta"); }
            if (report.ManifestWritten && report.ManifestPath != null)
            {
                if (report.PreviousManifest != null) File.WriteAllBytes(report.ManifestPath, report.PreviousManifest);
                else { Delete(report.ManifestPath); Delete(report.ManifestPath + ".meta"); }
            }
            foreach (var d in report.CreatedDirectories.OrderByDescending(d => d.Length))
                if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) { Directory.Delete(d); Delete(d + ".meta"); }
            report.CleanedUp = true;
            if (!string.IsNullOrEmpty(report.ReportPath) && File.Exists(report.ReportPath)) Write(report);
        }

        /// <summary>Cleans up after the report at <paramref name="reportPath"/> (default <c>Library/DataCore/LastBuild.json</c>) if it was not; returns that report or <c>null</c>.</summary>
        public static DataContentBuildReport CleanupLast(string reportPath = null)
        {
            reportPath ??= Path.Combine(ProjectPath, "Library", "DataCore", "LastBuild.json");
            if (!File.Exists(reportPath)) return null;
            var r = DataContentBuildReport.FromJson(JsonNode.Parse(File.ReadAllText(reportPath)));
            r.ReportPath = reportPath;
            Cleanup(r);
            return r;
        }

        // ── helpers ────────────────────────────────────────────────

        private static DataContentBuildReport CleanupStale(string reportPath)
        {
            if (string.IsNullOrEmpty(reportPath) || !File.Exists(reportPath)) return null;
            try { return CleanupLast(reportPath); }
            catch (Exception ex) when (ex is FormatException || ex is IOException) { return null; }
        }

        private static (string Project, string Streaming, string Dir) Paths(DataContentBuildOptions o)
        {
            var project = Path.GetFullPath(o.ProjectPath ?? ProjectPath);
            var streaming = Path.GetFullPath(o.StreamingAssetsPath ?? Path.Combine(project, "Assets", "StreamingAssets"));
            var root = string.IsNullOrWhiteSpace(o.Root) ? "DataCore" : o.Root;
            return (project, streaming, Path.GetFullPath(Path.Combine(streaming, root)));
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
            => o.Level == ContentValidationLevel.Error && issues.Any(i => i.Severity == PlatformIssueSeverity.Error);

        private static DataContentBuildReport Fail(DataContentBuildReport report, List<PlatformIssue> issues, DataContentBuildOptions options)
        {
            report.Issues = issues;
            report.Failed = true;
            Write(report);
            var errors = issues.Where(i => i.Severity == PlatformIssueSeverity.Error).Take(20).Select(i => "  " + i);
            throw new BuildFailedException(report.Summary + "\n" + string.Join("\n", errors)
                + "\n(Project Settings → DataCore sets the level: Error fails the build, Warn only logs.)");
        }

        private static void Log(DataContentBuildReport report, DataContentBuildOptions options)
        {
            foreach (var i in report.Issues.Where(i => i.Severity != PlatformIssueSeverity.Info)) Debug.LogWarning("[DataCore] " + i);
            Debug.Log(report.Summary);
        }

        private static void Write(DataContentBuildReport report)
        {
            if (string.IsNullOrEmpty(report.ReportPath)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(report.ReportPath));
            File.WriteAllText(report.ReportPath, report.ToJson().ToJson(indented: true));
        }

        private static void Place(string src, string dst, DataContentBuildReport report, List<PlatformIssue> issues, string location)
        {
            dst = Path.GetFullPath(dst);
            if (File.Exists(dst))
            {
                // Already there: the project's own file (an earlier build's copies were removed by the stale cleanup). Never overwritten or removed.
                if (SameBytes(src, dst)) return;
                issues.Add(Issue("placement", location, PlatformIssueSeverity.Error,
                    $"would overwrite '{dst}', which is already in StreamingAssets with different content.", "remove that file, or drop the source and ship the file as it is"));
                return;
            }
            EnsureDirectory(Path.GetDirectoryName(dst), report);
            File.Copy(src, dst, overwrite: true);
            report._placed.Add(dst);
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

        private static void Delete(string path) { if (File.Exists(path)) File.Delete(path); }

        private static PlatformIssue Issue(string kind, string name, PlatformIssueSeverity s, string message, string remedy = null) => new PlatformIssue(kind, name, s, message, remedy);

        // ── menu ───────────────────────────────────────────────────

        [MenuItem("Tools/DataCore/Validate Content", false, 40)]
        internal static void ValidateContentMenu()
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            var declared = Declared();
            if (declared.Count == 0)
            {
                EditorUtility.DisplayDialog("DataCore content", "No content is declared (Project Settings → DataCore, DataContentBuild.Register or a provider): builds are not changed.", "OK");
                return;
            }
            var issues = Validate(target);
            foreach (var i in issues) Debug.Log("[DataCore] " + i);
            int errors = issues.Count(i => i.Severity == PlatformIssueSeverity.Error), warnings = issues.Count(i => i.Severity == PlatformIssueSeverity.Warning);
            EditorUtility.DisplayDialog("DataCore content", $"{target}: {declared.Sum(s => s.Items.Count)} items, {errors} errors, {warnings} warnings." + (issues.Count > 0 ? " Details in the Console." : ""), "OK");
        }
    }

    /// <summary>
    /// The build hook (DX §7 D2): always registered, but it does nothing unless content is declared. It calls
    /// <see cref="DataContentBuild.Prepare"/> before the build and <see cref="DataContentBuild.Cleanup"/> after it.
    /// </summary>
    internal sealed class DataContentBuildProcessor : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        internal static DataContentBuildReport Last;

        public int callbackOrder => 0;

        // Roots: the enabled build-settings scenes (a build's report does not list its scenes before it runs), Resources folders, declared content.
        public void OnPreprocessBuild(BuildReport report)
            => Last = Preprocess(report.summary.platform, DataContentSettings.Instance, DataContentBuildRoots.ForBuild());

        public void OnPostprocessBuild(BuildReport report)
        {
            if (Last != null && DataContentSettings.Instance.CleanupAfterBuild) DataContentBuild.Cleanup(Last);
            Last = null;
        }

        /// <summary><c>null</c> (and no work at all) when nothing is declared.</summary>
        internal static DataContentBuildReport Preprocess(BuildTarget target, DataContentSettings settings, DataContentBuildRoots roots = null)
        {
            var declared = DataContentBuild.Declared(settings, roots);
            if (declared.Count == 0) return null;
            var options = DataContentBuildOptions.FromSettings(settings, target, roots);
            options.Content = declared;
            return DataContentBuild.Prepare(target, options);
        }
    }
}
