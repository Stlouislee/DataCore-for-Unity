using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore.Tooling
{
    public enum PlatformIssueSeverity { Info, Warning, Error }

    public sealed class PlatformIssue
    {
        internal PlatformIssue(string kind, string name, PlatformIssueSeverity severity, string message, string remedy = null)
        {
            // URLs in any part never show user info or secret query values (ContentValidator.RedactText).
            Kind = kind; Name = ContentValidator.RedactText(name); Severity = severity; Message = ContentValidator.RedactText(message); Remedy = ContentValidator.RedactText(remedy);
        }
        /// <summary><c>storage</c>, <c>source</c>, <c>transport</c>, <c>operator</c>, <c>compute</c>, <c>scheduler</c>.</summary>
        public string Kind { get; }
        public string Name { get; }
        public PlatformIssueSeverity Severity { get; }
        public string Message { get; }
        public string Remedy { get; }
        public override string ToString() => $"{Severity} {Kind} '{Name}': {Message}{(Remedy != null ? " → " + Remedy : "")}";
    }

    /// <summary>
    /// Checks what a context uses — storage, sources and their connectors, message transports,
    /// operators and compute backends — against a target platform's capabilities (SPEC §16 Platform
    /// Validator, §17: one API everywhere, unsupported capabilities diagnosed rather than failing late).
    /// </summary>
    public static class PlatformValidator
    {
        /// <summary>Well-known targets (SPEC §17.2).</summary>
        public static PlatformCapabilities WebGL => new PlatformCapabilities("webgl", threads: false, fileSystem: false, rawSockets: false, http: true, gpuCompute: false);
        public static PlatformCapabilities Desktop => new PlatformCapabilities("desktop", true, true, true, true, true);
        public static PlatformCapabilities Mobile => new PlatformCapabilities("android", true, true, true, true, true);
        public static PlatformCapabilities Ios => new PlatformCapabilities("ios", true, true, true, true, true);

        public static IReadOnlyList<PlatformIssue> Validate(DataContext context, PlatformCapabilities target)
        {
            var issues = new List<PlatformIssue>();
            bool Listed(IReadOnlyList<string> platforms) => platforms == null || platforms.Count == 0 || platforms.Contains("any") || platforms.Contains(target.Platform)
                || (target.Platform == "ios" || target.Platform == "android") && platforms.Contains("mobile");
            void Requirements(string kind, string name, object component, string remedy)
            {
                if (component is IPlatformRequirements r)
                    foreach (var need in r.Requires.Where(x => !PlatformRequirement.Met(target, x)))
                        issues.Add(new PlatformIssue(kind, name, PlatformIssueSeverity.Error, $"needs {need}, which {target.Platform} does not have.", remedy));
            }

            // Storage
            var storage = context.StorageInfo;
            if (storage != null && !Listed(storage.Platforms))
                issues.Add(new PlatformIssue("storage", storage.Name, PlatformIssueSeverity.Error, $"is not available on {target.Platform} (supports {string.Join(", ", storage.Platforms)}).",
                    target.Platform == "webgl" ? "use the browser storage provider, or sync with a service" : null));
            if (storage != null && !storage.Has(StorageCapabilities.Persistent) && storage.Name != "ephemeral")
                issues.Add(new PlatformIssue("storage", storage.Name, PlatformIssueSeverity.Info, "keeps data in memory only; it is lost when the app closes."));

            // Sources and connectors
            foreach (var s in context.Sources.All)
            {
                if (!Listed(s.Descriptor.Platforms))
                    issues.Add(new PlatformIssue("source", s.Name, PlatformIssueSeverity.Error, $"its connector '{s.Descriptor.Name}' does not support {target.Platform}."));
                Requirements("source", s.Name, s.Connector, target.Platform == "webgl" ? "reach it through a DataCore gateway (HTTP)" : null);
            }

            // Message transports
            foreach (var t in context.Transports.All)
                Requirements("transport", string.Join("/", t.Schemes), t, target.Platform == "webgl" ? "use a gateway or a browser bridge for this protocol" : null);

            // Operators: at least one backend must exist on the target.
            foreach (var d in context.Operators.List())
            {
                if (!Listed(d.Platforms))
                {
                    issues.Add(new PlatformIssue("operator", d.Name, PlatformIssueSeverity.Error, $"does not run on {target.Platform}."));
                    continue;
                }
                bool any = d.Backends.Any(b => b == "managed" || b.StartsWith("remote", StringComparison.Ordinal) || (b == "gpu" && target.GpuCompute)
                    || context.Platform.Compute.Any(c => c.Name == b && (!(c is IPlatformRequirements pr) || pr.Requires.All(x => PlatformRequirement.Met(target, x)))));
                if (!any) issues.Add(new PlatformIssue("operator", d.Name, PlatformIssueSeverity.Error, $"has no backend available on {target.Platform} ({string.Join(", ", d.Backends)})."));
                else if (!target.Threads && d.Cost >= Compute.CostHint.Quadratic)
                    issues.Add(new PlatformIssue("operator", d.Name, PlatformIssueSeverity.Warning, "is expensive and runs on the main thread here (cooperative scheduling).", "keep inputs small, or run it on a remote backend"));
            }

            // Compute providers
            foreach (var c in context.Platform.Compute) Requirements("compute", c.Name, c, null);

            if (!target.Threads)
                issues.Add(new PlatformIssue("scheduler", "threads", PlatformIssueSeverity.Info, "no background threads: async work runs cooperatively within the frame budget; heavy work should run remotely."));
            return issues;
        }
    }
}
