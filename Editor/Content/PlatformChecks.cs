using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using UnityEditor;

namespace AroAro.DataCore.Editor
{
    /// <summary>One issue and where it comes from: <see cref="PlatformChecks.Context"/> or <see cref="PlatformChecks.Content"/>.</summary>
    public sealed class PlatformCheck
    {
        public PlatformCheck(string origin, PlatformIssue issue) { Origin = origin; Issue = issue; }
        public string Origin { get; }
        public PlatformIssue Issue { get; }
        public override string ToString() => $"[{Origin}] {Issue}";
    }

    /// <summary>
    /// Context checks (<see cref="PlatformValidator"/>) and content checks (<see cref="ContentValidator"/>) for a target, as
    /// one list (DX K8, E9). The Studio Platform tab shows it; a component Inspector can call <see cref="Run"/> with its own
    /// content plan and <see cref="Draw"/> the result the same way.
    /// </summary>
    public static class PlatformChecks
    {
        public const string Context = "context", Content = "content";

        /// <summary>The targets the editor offers, with their capabilities.</summary>
        public static readonly IReadOnlyList<(string Name, BuildTarget Target)> Targets = new[]
        {
            ("WebGL", BuildTarget.WebGL), ("Desktop", BuildTarget.StandaloneWindows64), ("Android", BuildTarget.Android), ("iOS", BuildTarget.iOS)
        };

        /// <summary>
        /// Checks <paramref name="context"/> (if any) and <paramref name="content"/> (default: the declared content,
        /// <see cref="DataContentBuild.Declared"/>) for <paramref name="target"/>. Errors first.
        /// </summary>
        public static IReadOnlyList<PlatformCheck> Run(BuildTarget target, DataContext context = null, IReadOnlyList<ContentSet> content = null, DataContentBuildOptions options = null)
        {
            var caps = DataContentBuild.CapabilitiesFor(target);
            var all = new List<PlatformCheck>();
            if (context != null) all.AddRange(PlatformValidator.Validate(context, caps).Select(i => new PlatformCheck(Context, i)));
            options ??= DataContentBuildOptions.FromSettings(null, target);
            if (content != null) { options.Content = content; options.DataAssets = null; }
            all.AddRange(DataContentBuild.Validate(caps, options).Select(i => new PlatformCheck(Content, i)));
            return all.OrderByDescending(c => c.Issue.Severity).ToList();
        }

        /// <summary>Draws checks as help boxes (IMGUI).</summary>
        public static void Draw(IReadOnlyList<PlatformCheck> checks, string targetName)
        {
            if (!checks.Any(c => c.Issue.Severity == PlatformIssueSeverity.Error))
                EditorGUILayout.HelpBox($"Nothing in this context or the declared content is unavailable on {targetName}.", MessageType.Info);
            foreach (var c in checks)
            {
                var i = c.Issue;
                EditorGUILayout.HelpBox($"[{c.Origin}] {i.Kind} '{i.Name}': {i.Message}{(i.Remedy != null ? "\n→ " + i.Remedy : "")}",
                    i.Severity == PlatformIssueSeverity.Error ? MessageType.Error : i.Severity == PlatformIssueSeverity.Warning ? MessageType.Warning : MessageType.Info);
            }
        }
    }
}
