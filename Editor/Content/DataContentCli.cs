using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace AroAro.DataCore.Editor
{
    /// <summary>
    /// Content commands for CI (DX K9), run in batch mode:
    /// <c>Unity -batchmode -projectPath P -executeMethod AroAro.DataCore.Editor.DataContentCli.Run &lt;command&gt; [options]</c>.
    /// <list type="bullet">
    /// <item><c>validate [--target android|ios|webgl|desktop|&lt;BuildTarget&gt;]… [--content list.json]</c>: checks the declared content (or the list) for each target.</item>
    /// <item><c>prepare --target T [--content list.json] [--content-version V]</c>: <see cref="DataContentBuild.Prepare"/>; the files stay for the build that follows.</item>
    /// <item><c>cleanup [--report Library/DataCore/LastBuild.json]</c>: <see cref="DataContentBuild.Cleanup"/> after that build.</item>
    /// <item><c>pack --project P.dcproject --out world.dcpack [--name N]</c>: a deterministic pack of a project folder.</item>
    /// <item><c>snapshot --project P.dcproject --source S --out file.parquet [--format parquet]</c>: <see cref="SourceSnapshot.CaptureAsync"/> of one of its sources.</item>
    /// </list>
    /// Exit codes: 0 success, 1 content errors or a failed command, 2 wrong usage. Relative paths are relative to the project folder.
    /// </summary>
    public static class DataContentCli
    {
        public const int Ok = 0, Failed = 1, Usage = 2;
        public const string MethodName = "AroAro.DataCore.Editor.DataContentCli.Run";

        /// <summary>The <c>-executeMethod</c> entry point: runs the command after the method name and exits the editor with its code.</summary>
        public static void Run()
        {
            var args = Environment.GetCommandLineArgs();
            int at = Array.IndexOf(args, MethodName);
            var mine = at >= 0 ? args.Skip(at + 1).ToArray() : Array.Empty<string>();
            var output = new StringWriter();
            Task<int> task;
            try { task = ExecuteAsync(mine, output); }
            catch (Exception ex) { task = Task.FromResult(Report(output, ex)); }
            void Finish()
            {
                if (!task.IsCompleted) return;
                EditorApplication.update -= Finish;
                int code = task.IsFaulted ? Report(output, task.Exception?.GetBaseException()) : task.Result;
                foreach (var line in output.ToString().Split('\n').Where(l => l.Trim().Length > 0)) { Console.WriteLine(line.TrimEnd('\r')); Debug.Log("[DataCore CLI] " + line.TrimEnd('\r')); }
                Debug.Log($"[DataCore CLI] exit code {code}");
                if (Application.isBatchMode) EditorApplication.Exit(code);
            }
            if (task.IsCompleted) Finish();
            else EditorApplication.update += Finish;
        }

        private static int Report(TextWriter output, Exception ex)
        {
            output.WriteLine("error: " + (ex?.Message ?? "unknown failure"));
            return Failed;
        }

        /// <summary>Runs one command (the words after the method name) and returns its exit code; output goes to <paramref name="output"/>.</summary>
        public static async Task<int> ExecuteAsync(IReadOnlyList<string> args, TextWriter output)
        {
            output ??= TextWriter.Null;
            if (!TryParse(args, out var command, out var opts, out var error)) { output.WriteLine("error: " + error); Help(output); return Usage; }
            try
            {
                switch (command)
                {
                    case "validate": return Validate(opts, output);
                    case "prepare": return Prepare(opts, output);
                    case "cleanup": return Cleanup(opts, output);
                    case "pack": return Pack(opts, output);
                    case "snapshot": return await SnapshotAsync(opts, output);
                    case "help": Help(output); return Ok;
                    default: output.WriteLine($"error: unknown command '{command}'."); Help(output); return Usage;
                }
            }
            catch (UsageException ex) { output.WriteLine("error: " + ex.Message); return Usage; }
            catch (BuildFailedException ex) { output.WriteLine(ex.Message); return Failed; }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                output.WriteLine($"error: {ex.GetType().Name}: {ex.Message}");
                return Failed;
            }
        }

        private static readonly HashSet<string> Commands = new HashSet<string>(StringComparer.Ordinal) { "validate", "prepare", "cleanup", "pack", "snapshot", "help" };

        private sealed class UsageException : Exception { public UsageException(string m) : base(m) { } }

        private static void Help(TextWriter o)
        {
            o.WriteLine("usage: -executeMethod " + MethodName + " <validate|prepare|cleanup|pack|snapshot|help> [options]");
            o.WriteLine("  validate [--target T]... [--content list.json] [--level Off|Warn|Error] [--project-path dir]");
            o.WriteLine("  prepare  --target T [--content list.json] [--content-version V] [--level Off|Warn|Error] [--streaming-assets dir]");
            o.WriteLine("  cleanup  [--report Library/DataCore/LastBuild.json]");
            o.WriteLine("  pack     --project P.dcproject --out world.dcpack [--name N]");
            o.WriteLine("  snapshot --project P.dcproject --source S --out file.parquet [--format parquet]");
            o.WriteLine("exit codes: 0 ok, 1 content errors or failure, 2 usage");
        }

        private static bool TryParse(IReadOnlyList<string> args, out string command, out Dictionary<string, List<string>> opts, out string error)
        {
            command = null; error = null;
            opts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < (args?.Count ?? 0); i++)
            {
                var a = args[i];
                if (a.StartsWith("--", StringComparison.Ordinal))
                {
                    var name = a.Substring(2);
                    if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal)) { error = $"option '{a}' needs a value."; return false; }
                    if (!opts.TryGetValue(name, out var list)) opts[name] = list = new List<string>();
                    list.Add(args[++i]);
                }
                else if (a.StartsWith("-", StringComparison.Ordinal))
                {
                    // Unity's own arguments (-logFile x, -quit): skip them and their value, but never a command word.
                    if (i + 1 < args.Count && !args[i + 1].StartsWith("-", StringComparison.Ordinal) && !(command == null && Commands.Contains(args[i + 1].ToLowerInvariant()))) i++;
                }
                else if (command == null) command = a.ToLowerInvariant();
                else { error = $"unexpected '{a}'."; return false; }
            }
            if (command == null) { error = "no command."; return false; }
            return true;
        }

        private static string One(Dictionary<string, List<string>> o, string name, bool required = false)
        {
            if (o.TryGetValue(name, out var v) && v.Count > 0) return v[v.Count - 1];
            if (required) throw new UsageException($"--{name} is required.");
            return null;
        }

        private static string ProjectDir(Dictionary<string, List<string>> o) => Path.GetFullPath(One(o, "project-path") ?? DataContentBuild.ProjectPath);

        private static string Full(Dictionary<string, List<string>> o, string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(ProjectDir(o), path));

        /// <summary>A target name: android, ios, webgl, desktop, or a <see cref="BuildTarget"/> name.</summary>
        public static BuildTarget ParseTarget(string name)
        {
            switch ((name ?? "").ToLowerInvariant())
            {
                case "android": case "mobile": case "quest": return BuildTarget.Android;
                case "ios": return BuildTarget.iOS;
                case "webgl": case "web": return BuildTarget.WebGL;
                case "desktop": case "windows": return BuildTarget.StandaloneWindows64;
                case "mac": case "macos": return BuildTarget.StandaloneOSX;
                case "linux": return BuildTarget.StandaloneLinux64;
            }
            if (Enum.TryParse<BuildTarget>(name, true, out var t) && Enum.IsDefined(typeof(BuildTarget), t)) return t;
            throw new UsageException($"unknown target '{name}' (android, ios, webgl, desktop or a BuildTarget name).");
        }

        private static DataContentBuildOptions Options(Dictionary<string, List<string>> o, BuildTarget target)
        {
            var options = DataContentBuildOptions.FromSettings(null, target, null, ProjectDir(o));
            options.Owner = DataContentBuild.OwnerCli;
            if (One(o, "root") is string root) options.Root = root;
            if (One(o, "content") is string list) { options.Content = new[] { ContentSet.Parse(File.ReadAllText(Full(o, list))) }; options.DataAssets = null; }
            if (One(o, "content-version") is string v) options.ContentVersion = v;
            if (One(o, "streaming-assets") is string sa) options.StreamingAssetsPath = Full(o, sa);
            if (One(o, "report") is string rp) options.ReportPath = Full(o, rp);
            if (One(o, "level") is string level)
                options.Level = Enum.TryParse<ContentValidationLevel>(level, true, out var l) ? l : throw new UsageException($"unknown level '{level}' (Off, Warn, Error).");
            return options;
        }

        private static int Validate(Dictionary<string, List<string>> o, TextWriter output)
        {
            var targets = o.TryGetValue("target", out var t) ? t.Select(ParseTarget).ToList() : new List<BuildTarget> { EditorUserBuildSettings.activeBuildTarget };
            int errors = 0;
            foreach (var target in targets)
            {
                var options = Options(o, target);
                var content = ContentSet.Merge(options.Content ?? DataContentBuild.Declared());
                if (content.IsEmpty && (options.DataAssets?.Count ?? 0) == 0 && options.SetupIssues.Count == 0) { output.WriteLine($"{target}: no content declared."); continue; }
                if (options.Level == ContentValidationLevel.Off) { output.WriteLine($"{target}: checks are off (--level Off)."); continue; }
                var issues = DataContentBuild.Validate(DataContentBuild.CapabilitiesFor(target), options);
                foreach (var i in issues) output.WriteLine($"{target}: {i}");
                int e = issues.Count(i => i.Severity == PlatformIssueSeverity.Error);
                output.WriteLine($"{target}: {content.Items.Count + (options.DataAssets?.Count ?? 0)} items, {e} errors, {issues.Count(i => i.Severity == PlatformIssueSeverity.Warning)} warnings"
                    + (options.Level == ContentValidationLevel.Warn && e > 0 ? " (--level Warn: not failing)." : "."));
                if (options.Level == ContentValidationLevel.Error) errors += e;
            }
            return errors > 0 ? Failed : Ok;
        }

        private static int Prepare(Dictionary<string, List<string>> o, TextWriter output)
        {
            var target = ParseTarget(One(o, "target", required: true));
            var report = DataContentBuild.Prepare(target, Options(o, target));
            foreach (var i in report.Issues) output.WriteLine(i.ToString());
            output.WriteLine(report.Summary);
            if (!report.Skipped) output.WriteLine("The files stay for the build (the build hook uses them as they are). Run 'cleanup' after the build to remove them.");
            return Ok;
        }

        private static int Cleanup(Dictionary<string, List<string>> o, TextWriter output)
        {
            var path = One(o, "report") is string rp ? Full(o, rp) : Path.Combine(ProjectDir(o), "Library", "DataCore", "LastBuild.json");
            var r = DataContentBuild.CleanupLast(path);
            // Without the report (no Library/), the placement record next to the content still says what was placed.
            var recovery = DataContentBuild.Recover(ProjectDir(o), One(o, "root") ?? DataContentSettings.Instance.RootSetting,
                One(o, "streaming-assets") is string sa ? Full(o, sa) : null, path, keepCli: false);
            output.WriteLine(r == null && !recovery.CleanedUp ? $"nothing to clean up ({path} not found)." : $"cleaned up {r?.PlacedFiles.Count ?? 0} placed files.");
            foreach (var p in (r?.CleanupProblems ?? Array.Empty<string>()).Concat(recovery.Problems)) output.WriteLine("kept: " + p);
            return Ok;
        }

        private static Model.DataContext OpenProject(Dictionary<string, List<string>> o, TextWriter output)
        {
            var dir = Full(o, One(o, "project", required: true)).TrimEnd('/', '\\');
            if (!File.Exists(Path.Combine(dir, "manifest.json"))) throw new UsageException($"'{dir}' is not a DataCore project folder.");
            var ctx = DataProject.Open(Path.GetFileName(dir), new ManagedFileSystem(Path.GetDirectoryName(dir)), null, out var problems);
            foreach (var p in problems) output.WriteLine("warning: " + p);
            return ctx;
        }

        private static int Pack(Dictionary<string, List<string>> o, TextWriter output)
        {
            var outPath = Full(o, One(o, "out", required: true));
            using (var ctx = OpenProject(o, output))
            {
                var bytes = ProjectExchange.Pack(ctx, One(o, "name") ?? Path.GetFileNameWithoutExtension(outPath), new ProjectSaveOptions { Deterministic = true });
                Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                File.WriteAllBytes(outPath, bytes);
                output.WriteLine($"packed {bytes.Length} bytes → {outPath}");
            }
            return Ok;
        }

        private static async Task<int> SnapshotAsync(Dictionary<string, List<string>> o, TextWriter output)
        {
            var outPath = Full(o, One(o, "out", required: true));
            var source = One(o, "source", required: true);
            using (var ctx = OpenProject(o, output))
            {
                if (!ctx.Sources.TryGet(source, out _)) throw new UsageException($"the project has no source '{source}'.");
                foreach (var problem in await ctx.Sources.ConnectAllAsync()) output.WriteLine("warning: " + problem);
                var info = await SourceSnapshot.CaptureAsync(ctx, source, new ManagedFileSystem(Path.GetDirectoryName(outPath)), Path.GetFileName(outPath), One(o, "format"));
                output.WriteLine($"snapshot of '{source}': {info.Rows} rows, {info.Bytes} bytes → {outPath}");
            }
            return Ok;
        }
    }
}
