using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Workspaces;

namespace AroAro.DataCore.Tooling
{
    /// <summary>
    /// Size limits for shipped content on a target (DX K8). A limit of 0 or less means none. Overruns are reported
    /// with <see cref="Severity"/> (a warning by default: a large build still works, it is just slow or heavy).
    /// </summary>
    public sealed class ContentBudget
    {
        private const long MB = 1024L * 1024;

        /// <summary>All shipped content for the target together.</summary>
        public long MaxTotalBytes { get; set; }

        /// <summary>Any one file.</summary>
        public long MaxFileBytes { get; set; }

        /// <summary>
        /// Content held in memory at run time: on WebGL all shipped content is (there are no files), so a total above
        /// this is reported; on Android content above it is copied to the persistent cache on first launch (reported as information).
        /// </summary>
        public long MaxInMemoryBytes { get; set; }

        public PlatformIssueSeverity Severity { get; set; } = PlatformIssueSeverity.Warning;

        /// <summary>No limits.</summary>
        public static ContentBudget Unlimited => new ContentBudget();

        /// <summary>
        /// Defaults per target: Android 150 MB in all (Google Play's base download) and 64 MB in memory (the
        /// <c>ShippedContent</c> memory limit); WebGL 128 MB in memory; others none.
        /// </summary>
        public static ContentBudget For(PlatformCapabilities target)
        {
            switch (target?.Platform)
            {
                case "android": return new ContentBudget { MaxTotalBytes = 150 * MB, MaxInMemoryBytes = 64 * MB };
                case "webgl": return new ContentBudget { MaxInMemoryBytes = 128 * MB };
                default: return Unlimited;
            }
        }
    }

    /// <summary>Options for <see cref="ContentValidator"/>.</summary>
    public sealed class ContentValidationOptions
    {
        /// <summary>Size limits; <c>null</c>: <see cref="ContentBudget.For"/> the target.</summary>
        public ContentBudget Budget { get; set; }

        /// <summary>The definitions of the version already released, to check that the new schemas can upgrade it (null: not checked).</summary>
        public DataDefinitions Published { get; set; }

        /// <summary>When set, each connection's <c>credential_key</c> must have a secret in this store.</summary>
        public ICredentialStore Credentials { get; set; }

        /// <summary>Connectors registered in code, by name (as for <see cref="DataDefinitions.Apply"/>).</summary>
        public Func<string, IDataConnector> Connectors { get; set; }

        /// <summary>Files larger than this are not read to check their format and contents (reported as information). Default 64 MB.</summary>
        public long MaxReadBytes { get; set; } = 64L * 1024 * 1024;

        /// <summary>Manifest paths already checked as declared content (the build passes them so files are not reported twice).</summary>
        internal ISet<string> Checked { get; set; }
    }

    /// <summary>
    /// Checks content — what an app ships and loads — for a target platform, without running the app (DX K8).
    /// It is the second entry point of the platform checks: <see cref="PlatformValidator"/> checks a live context,
    /// this checks content lists (<see cref="ContentSet"/>), definitions, packs, project folders and manifests, and both
    /// return <see cref="PlatformIssue"/>s. Issue kinds:
    /// <list type="bullet">
    /// <item><c>location</c>: the content cannot be found or reached on the target (an <c>Assets/</c> path, files expected in <c>persistent:</c>, a missing file).</item>
    /// <item><c>budget</c>: sizes over the target's <see cref="ContentBudget"/>.</item>
    /// <item><c>format</c>: no format reads the file, or it does not parse.</item>
    /// <item><c>connection</c>: a connection's connector or protocol is not available on the target.</item>
    /// <item><c>secret</c> and <c>credential</c>: secrets in content (values are never shown), credential keys without a secret.</item>
    /// <item><c>sensitive</c>: values of sensitive fields shipped in the clear.</item>
    /// <item><c>schema</c>: data that does not fit its declared schema, schemas that cannot upgrade the released ones.</item>
    /// </list>
    /// </summary>
    public static class ContentValidator
    {
        // ── content lists ──────────────────────────────────────────

        /// <summary>
        /// Checks every item of <paramref name="content"/> meant for <paramref name="target"/>. Files are read through
        /// <paramref name="files"/> at <see cref="ContentItem.ReadPath"/>: in the editor, a file system over the project with
        /// <c>shipped:</c> mounted on the shipped content folder.
        /// </summary>
        public static IReadOnlyList<PlatformIssue> Validate(ContentSet content, IFileSystem files, PlatformCapabilities target, ContentValidationOptions options = null)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            if (target == null) throw new ArgumentNullException(nameof(target));
            options ??= new ContentValidationOptions();
            var issues = new List<PlatformIssue>();
            var defs = new DataDefinitions();
            var data = new List<(ContentItem Item, Schema Schema, HashSet<string> Filled)>();
            var sizes = new List<(string Name, long Bytes)>();
            using (var ctx = NewContext(target))
            {
                foreach (var item in Expand(content.Items.Where(i => i != null && i.AppliesTo(target.Platform)), files))
                {
                    var name = item.Location ?? item.Source ?? "?";
                    if (!CheckLocation(item, target, issues)) continue;
                    if (files == null) { issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Warning, "not checked: no file system to read content from.")); continue; }
                    var read = item.ReadPath;
                    var kind = item.Kind ?? KindOf(read, files);
                    bool shipped = IsShipped(item.Location);
                    try
                    {
                        if (kind == ContentKinds.Project)
                        {
                            var bundle = ProjectFiles(files, read);
                            if (bundle == null) { issues.Add(Missing(item)); continue; }
                            if (shipped) sizes.Add((name, bundle.Sum(f => f.Bytes)));
                            CheckBundle(name, bundle, defs, issues, options);
                            continue;
                        }
                        if (!files.Exists(read)) { issues.Add(Missing(item)); continue; }
                        long bytes = Length(files, read);
                        if (shipped) sizes.Add((name, bytes));
                        if (bytes > options.MaxReadBytes)
                        {
                            issues.Add(new PlatformIssue("format", name, PlatformIssueSeverity.Info, $"not read to check its format and contents ({Mb(bytes)} > {Mb(options.MaxReadBytes)})."));
                            continue;
                        }
                        var raw = ReadAll(files, read);
                        switch (kind)
                        {
                            case ContentKinds.Definitions:
                                try { Merge(defs, DataDefinitions.Parse(Encoding.UTF8.GetString(raw))); }
                                catch (Exception ex) when (IsDataError(ex)) { issues.Add(new PlatformIssue("format", name, PlatformIssueSeverity.Error, "is not a valid definitions document: " + Short(ex.Message))); }
                                break;
                            case ContentKinds.Pack:
                                var entries = PackFiles(raw, name, issues);
                                if (entries != null) CheckBundle(name, entries, defs, issues, options);
                                break;
                            case ContentKinds.Data:
                                var read1 = CheckData(ctx, item, read, raw, name, issues);
                                if (read1.Schema != null) data.Add((item, read1.Schema, read1.Filled));
                                break;
                            default:
                                if (LooksLikeText(raw)) issues.AddRange(ScanText(name, Encoding.UTF8.GetString(raw)));
                                break;
                        }
                    }
                    catch (Exception ex) when (IsDataError(ex) || ex is IOException || ex is UnauthorizedAccessException)
                    {
                        issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Error, "cannot be read: " + Short(ex.Message)));
                    }
                }
            }

            issues.AddRange(Validate(defs, target, options));
            foreach (var (item, schema, filled) in data)
            {
                if (DatasetNames.IsInternal(item.Dataset))
                {
                    issues.Add(new PlatformIssue("schema", item.Location, PlatformIssueSeverity.Error, $"'{item.Dataset}' is an internal DataCore dataset; content cannot fill it.", "load it into a dataset of your own"));
                    continue;
                }
                if (item.Dataset == null || !defs.Tables.TryGetValue(item.Dataset, out var declared)) continue;
                CheckAgainstDeclared(item.Location, item.Dataset, schema, filled, declared, issues);
            }
            issues.AddRange(CheckBudget(sizes, target, options.Budget));
            return issues;
        }

        /// <summary>A folder (not a project) stands for each file in it, at the same relative path under its location.</summary>
        private static IEnumerable<ContentItem> Expand(IEnumerable<ContentItem> items, IFileSystem files)
        {
            foreach (var item in items)
            {
                var read = item.ReadPath;
                List<string> inside = null;
                if (files != null && !string.IsNullOrEmpty(read) && item.Kind != ContentKinds.Project && !IsUrl(item.Location, out _))
                    try { if (!files.Exists(read) && KindOf(read, files) != ContentKinds.Project) inside = Tree(files, read.TrimEnd('/', '\\'), "", 0); }
                    catch (Exception ex) when (IsDataError(ex) || ex is IOException || ex is UnauthorizedAccessException || ex is Security.AccessDeniedException) { }
                if (inside == null || inside.Count == 0) { yield return item; continue; }
                foreach (var rel in inside)
                    yield return new ContentItem(DataLocation.Combine(item.Location, rel), string.IsNullOrEmpty(item.Source) ? null : item.Source.TrimEnd('/', '\\') + "/" + rel)
                    { Format = item.Format, Platforms = item.Platforms };
            }
        }

        private static List<string> Tree(IFileSystem fs, string dir, string rel, int depth)
        {
            var list = new List<string>();
            if (depth > ContentManifest.MaxDepth) return list;
            foreach (var f in fs.List(dir))
            {
                var n = Path.GetFileName(f);
                if (!n.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) list.Add(rel.Length == 0 ? n : rel + "/" + n);
            }
            if (fs is IDirectoryListing l)
                foreach (var sub in l.ListDirectories(dir).OrderBy(x => x, StringComparer.Ordinal))
                    list.AddRange(Tree(fs, dir + "/" + sub, rel.Length == 0 ? sub : rel + "/" + sub, depth + 1));
            return list;
        }

        // ── definitions ────────────────────────────────────────────

        /// <summary>
        /// Checks definitions for a target: each connection's connector, protocol and locations (Fallback,
        /// PersistentCache) must be available there; no secrets (<see cref="ScanSecrets"/>); credential keys have a
        /// secret when <see cref="ContentValidationOptions.Credentials"/> is set; and, with
        /// <see cref="ContentValidationOptions.Published"/>, the schemas can upgrade the released ones (<see cref="CheckSchemas"/>).
        /// </summary>
        public static IReadOnlyList<PlatformIssue> Validate(DataDefinitions definitions, PlatformCapabilities target, ContentValidationOptions options = null)
        {
            if (definitions == null) throw new ArgumentNullException(nameof(definitions));
            if (target == null) throw new ArgumentNullException(nameof(target));
            options ??= new ContentValidationOptions();
            var issues = new List<PlatformIssue>();
            using (var ctx = NewContext(target))
                foreach (var kv in definitions.Connections.OrderBy(k => k.Key, StringComparer.Ordinal))
                    CheckConnection(ctx, kv.Key, kv.Value, target, options, issues);
            issues.AddRange(ScanSecrets(definitions));
            if (options.Published != null) issues.AddRange(CheckSchemas(options.Published, definitions));
            return issues;
        }

        private static void CheckConnection(DataContext ctx, string name, ConnectionDefinition c, PlatformCapabilities target, ContentValidationOptions options, List<PlatformIssue> issues)
        {
            string gateway = target.Platform == "webgl" ? "reach it through a DataCore gateway (HTTP)" : null;
            ConnectorDescriptor descriptor = null;
            try { if (ctx.Connectors.Contains(c.Connector ?? "")) descriptor = ctx.Connectors.Describe(c.Connector); } catch (Exception ex) when (IsDataError(ex)) { }
            var connector = c.CreateConnector(ctx, options.Connectors, out var problem);
            if (connector == null && descriptor?.RequiresCodeRegistration == true)
                issues.Add(new PlatformIssue("connection", name, PlatformIssueSeverity.Info, $"connector '{c.Connector}' must be registered in code before the definitions are applied."));
            else if (connector == null)
            {
                issues.Add(new PlatformIssue("connection", name, PlatformIssueSeverity.Error, problem ?? $"no connector '{c.Connector}'.", "register it in context.Connectors (or pass a factory)"));
                return;
            }
            descriptor ??= SafeDescribe(connector);
            if (descriptor != null && !ContentSet.Listed(descriptor.Platforms, target.Platform))
                issues.Add(new PlatformIssue("connection", name, PlatformIssueSeverity.Error, $"its connector '{c.Connector}' does not support {target.Platform}."));

            IEnumerable<string> needs;
            if (connector is FileConnector) needs = c.Options.TryGetValue("root", out var root) && !DataLocation.NeedsFileSystem(root) ? Array.Empty<string>() : new[] { PlatformRequirement.FileSystem };
            else if (connector is IPlatformRequirements r) needs = r.Requires;
            else if (connector == null && descriptor?.Name == "sql") needs = new[] { PlatformRequirement.RawSockets };
            else needs = Array.Empty<string>();
            foreach (var need in needs.Where(x => !PlatformRequirement.Met(target, x)))
                issues.Add(new PlatformIssue("connection", name, PlatformIssueSeverity.Error, $"needs {need}, which {target.Platform} does not have.",
                    need == PlatformRequirement.FileSystem ? "ship the files and set root to shipped:/…" : gateway));

            foreach (var kv in c.Options.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (!Uri.TryCreate(kv.Value ?? "", UriKind.Absolute, out var uri) || kv.Value.IndexOf("://", StringComparison.Ordinal) < 0) continue;
                var scheme = uri.Scheme.ToLowerInvariant();
                if (RawSchemes.Contains(scheme) && !target.RawSockets)
                    issues.Add(new PlatformIssue("connection", name, PlatformIssueSeverity.Error, $"option '{kv.Key}' uses {scheme}://, which needs raw sockets; {target.Platform} has none.",
                        target.Platform == "webgl" ? (scheme.StartsWith("mqtt", StringComparison.Ordinal) ? "use MQTT over WebSocket (ws/wss) or a gateway" : "reach it through a DataCore gateway (HTTP)") : null));
                else if (WebSchemes.Contains(scheme) && !target.Http)
                    issues.Add(new PlatformIssue("connection", name, PlatformIssueSeverity.Error, $"option '{kv.Key}' uses {scheme}://, which needs HTTP; {target.Platform} has none."));
            }
            if (!string.IsNullOrEmpty(c.Fallback) && !target.FileSystem && DataLocation.NeedsFileSystem(c.Fallback))
                issues.Add(new PlatformIssue("connection", name, PlatformIssueSeverity.Error, $"its fallback '{c.Fallback}' needs a file system, which {target.Platform} does not have.", "ship the snapshot at shipped:/…"));
            if (!string.IsNullOrEmpty(c.PersistentCache) && !target.FileSystem && DataLocation.NeedsFileSystem(c.PersistentCache))
                issues.Add(new PlatformIssue("connection", name, PlatformIssueSeverity.Warning, $"its persistent cache '{c.PersistentCache}' is skipped on {target.Platform} (no file system)."));
            if (!string.IsNullOrEmpty(c.CredentialKey) && options.Credentials != null && !options.Credentials.TryGet(c.CredentialKey, out _))
                issues.Add(new PlatformIssue("credential", name, PlatformIssueSeverity.Warning, $"credential key '{c.CredentialKey}' has no secret in the credential store.",
                    "set it in the store the app uses (editor: Connections → Credentials; player: your own ICredentialStore)"));
        }

        private static ConnectorDescriptor SafeDescribe(IDataConnector c)
        {
            try { return c.Describe(); } catch (Exception ex) when (IsDataError(ex)) { return null; }
        }

        private static readonly HashSet<string> RawSchemes = new HashSet<string>(StringComparer.Ordinal)
            { "mqtt", "mqtts", "tcp", "udp", "amqp", "amqps", "redis", "rediss", "postgres", "postgresql", "mysql", "sqlserver", "mssql", "mongodb", "nats" };

        private static readonly HashSet<string> WebSchemes = new HashSet<string>(StringComparer.Ordinal) { "http", "https", "ws", "wss" };

        // ── secrets ────────────────────────────────────────────────

        /// <summary>
        /// Secrets in definitions: options named like secrets (<see cref="ConnectionDefinition.LooksLikeSecretName"/>) that hold
        /// a value, user info and secret query parameters in URLs, and values that look like known tokens. The issues name the
        /// connection and option; the value is never shown.
        /// </summary>
        public static IReadOnlyList<PlatformIssue> ScanSecrets(DataDefinitions definitions)
        {
            if (definitions == null) throw new ArgumentNullException(nameof(definitions));
            var issues = new List<PlatformIssue>();
            foreach (var kv in definitions.Connections.OrderBy(k => k.Key, StringComparer.Ordinal))
                foreach (var o in kv.Value.Options.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (string.IsNullOrEmpty(o.Value)) continue;
                    if (ConnectionDefinition.LooksLikeSecretName(o.Key))
                    {
                        issues.Add(SecretIssue(kv.Key, $"option '{o.Key}' holds a secret ({Redact(o.Value)})."));
                        continue;
                    }
                    ConnectionDefinition.StripUrlSecrets(o.Value, what => issues.Add(SecretIssue(kv.Key, $"option '{o.Key}' has {what} ({Redact(o.Value)}).")));
                    foreach (var t in Tokens.Where(t => t.Pattern.IsMatch(o.Value)))
                        issues.Add(SecretIssue(kv.Key, $"option '{o.Key}' looks like {t.Name} ({Redact(o.Value)})."));
                }
            return issues;
        }

        /// <summary>
        /// Secrets in a text file (JSON, CSV, project files …): known token formats, URLs with a password, connection
        /// strings with a password, and JSON members named like secrets holding a string. Issues give the line, never the value.
        /// </summary>
        public static IReadOnlyList<PlatformIssue> ScanText(string name, string text)
        {
            var issues = new List<PlatformIssue>();
            if (string.IsNullOrEmpty(text)) return issues;
            int Line(int at) { int n = 1; for (int i = 0; i < at && i < text.Length; i++) if (text[i] == '\n') n++; return n; }
            foreach (var t in Tokens.Concat(TextOnly))
                foreach (Match m in t.Pattern.Matches(text))
                {
                    issues.Add(SecretIssue(name, $"line {Line(m.Index)} has {t.Name} ({Redact(m.Value)})."));
                    if (issues.Count >= 50) return issues;
                }
            foreach (Match m in JsonMember.Matches(text))
            {
                var member = m.Groups["name"].Value;
                if (!LooksLikeSecretField(member) || m.Groups["value"].Value.Length == 0) continue;
                issues.Add(SecretIssue(name, $"line {Line(m.Index)}: member '{member}' holds a secret ({Redact(m.Groups["value"].Value)})."));
                if (issues.Count >= 50) break;
            }
            return issues;
        }

        /// <summary>
        /// Whether a column or JSON member name says it holds a secret (<c>password</c>, <c>token</c>, <c>api_key</c>,
        /// <c>secret</c> …). Stricter than <see cref="ConnectionDefinition.LooksLikeSecretName"/>: a plain <c>key</c> or
        /// <c>sig</c> is data (a primary key), not a secret.
        /// </summary>
        public static bool LooksLikeSecretField(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var n = name.ToLowerInvariant().Replace('-', '_');
            if (n.EndsWith("_header", StringComparison.Ordinal) || n.EndsWith("_field", StringComparison.Ordinal) || n == "credential_key" || n.EndsWith("_count", StringComparison.Ordinal)) return false;
            var words = n.Split('_', '.', ' ');
            return StrictSecretParts.Any(p => n == p || (p.Contains('_') ? n.Contains(p) : words.Contains(p)));
        }

        private static readonly string[] StrictSecretParts = { "password", "passwd", "pwd", "secret", "token", "api_key", "apikey", "access_key", "private_key", "client_secret", "auth_token" };

        private static readonly (string Name, Regex Pattern)[] Tokens =
        {
            ("an AWS access key", new Regex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant)),
            ("a GitHub token", new Regex(@"\b(?:gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,})", RegexOptions.CultureInvariant)),
            ("a Slack token", new Regex(@"\bxox[abprs]-[A-Za-z0-9-]{10,}", RegexOptions.CultureInvariant)),
            ("a Google API key", new Regex(@"\bAIza[0-9A-Za-z_\-]{35}", RegexOptions.CultureInvariant)),
            ("a Stripe key", new Regex(@"\b[sr]k_live_[0-9A-Za-z]{16,}", RegexOptions.CultureInvariant)),
            ("an API secret key", new Regex(@"\bsk-(?:ant-|proj-)?[A-Za-z0-9_\-]{32,}", RegexOptions.CultureInvariant)),
            ("a private key", new Regex(@"-----BEGIN (?:[A-Z]+ )?PRIVATE KEY-----", RegexOptions.CultureInvariant)),
            ("a JSON web token", new Regex(@"\beyJ[A-Za-z0-9_\-]{8,}\.eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}", RegexOptions.CultureInvariant)),
        };

        private static readonly (string Name, Regex Pattern)[] TextOnly =
        {
            ("a URL with a password", new Regex(@"\b[a-zA-Z][a-zA-Z0-9+.\-]*://[^/\s:@""']+:[^/\s@""']+@", RegexOptions.CultureInvariant)),
            ("a connection string with a password", new Regex(@"(?i)\b(?:password|pwd)\s*=\s*[^;""'\s]+", RegexOptions.CultureInvariant)),
        };

        private static readonly Regex JsonMember = new Regex(@"""(?<name>[A-Za-z0-9_\-. ]{1,64})""\s*:\s*""(?<value>(?:[^""\\]|\\.)*)""", RegexOptions.CultureInvariant);

        private static PlatformIssue SecretIssue(string name, string message)
            => new PlatformIssue("secret", name, PlatformIssueSeverity.Error, message, "keep secrets out of content: use a credential key and the platform's credential store");

        /// <summary>A secret's description for reports: its length only, never its characters.</summary>
        internal static string Redact(string value) => $"value redacted, {value?.Length ?? 0} characters";

        // ── schemas ────────────────────────────────────────────────

        /// <summary>
        /// Whether data saved with the <paramref name="published"/> schemas upgrades to the <paramref name="current"/> ones:
        /// removed tables and fields lose data (warning), changed types are converted (warning), new fields that are
        /// required and have no default cannot be filled (error). The remedy lists the migration (<see cref="SchemaDesign.MigrationTo"/>).
        /// </summary>
        public static IReadOnlyList<PlatformIssue> CheckSchemas(DataDefinitions published, DataDefinitions current)
        {
            if (published == null) throw new ArgumentNullException(nameof(published));
            if (current == null) throw new ArgumentNullException(nameof(current));
            var issues = new List<PlatformIssue>();
            foreach (var kv in published.Tables.Where(k => !DatasetNames.IsInternal(k.Key)).OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (!current.Tables.TryGetValue(kv.Key, out var now))
                {
                    issues.Add(new PlatformIssue("schema", kv.Key, PlatformIssueSeverity.Warning, "was released but is no longer declared; data saved on devices is no longer described."));
                    continue;
                }
                var was = kv.Value;
                var steps = new List<string>();
                foreach (var f in was.Fields.Where(f => now.IndexOf(f.Name) < 0))
                {
                    steps.Add($"drop {f.Name}");
                    issues.Add(new PlatformIssue("schema", kv.Key, PlatformIssueSeverity.Warning, $"field '{f.Name}' was removed: its values on devices are lost when they upgrade.", "keep the field, or rename it with a migration step to keep its values"));
                }
                foreach (var f in now.Fields)
                {
                    int i = was.IndexOf(f.Name);
                    if (i < 0)
                    {
                        steps.Add($"add {f.Name}: {f.Type}");
                        if (!f.Nullable && !f.HasDefault)
                            issues.Add(new PlatformIssue("schema", kv.Key, PlatformIssueSeverity.Error, $"new field '{f.Name}' is required and has no default: rows saved by the released version cannot be upgraded.", "make it nullable or give it a default"));
                    }
                    else if (!was.Fields[i].Type.Equals(f.Type))
                    {
                        steps.Add($"convert {f.Name}: {was.Fields[i].Type} → {f.Type}");
                        issues.Add(new PlatformIssue("schema", kv.Key, PlatformIssueSeverity.Warning, $"field '{f.Name}' changes type ({was.Fields[i].Type} → {f.Type}); saved values are converted on upgrade and may fail or lose precision."));
                    }
                }
                if (steps.Count > 0)
                {
                    var preview = "migration: " + string.Join(", ", steps);
                    for (int j = 0; j < issues.Count; j++)
                        if (issues[j].Kind == "schema" && issues[j].Name == kv.Key)
                            issues[j] = new PlatformIssue("schema", kv.Key, issues[j].Severity, issues[j].Message, issues[j].Remedy == null ? preview : issues[j].Remedy + "; " + preview);
                    issues.Add(new PlatformIssue("schema", kv.Key, PlatformIssueSeverity.Info, "changes since the released version.", preview));
                }
            }
            return issues;
        }

        private static void CheckAgainstDeclared(string name, string dataset, Schema file, HashSet<string> filled, Schema declared, List<PlatformIssue> issues)
        {
            foreach (var f in declared.Fields)
            {
                int i = file.IndexOf(f.Name);
                if (i < 0)
                {
                    if (!f.Nullable && !f.HasDefault)
                        issues.Add(new PlatformIssue("schema", name, PlatformIssueSeverity.Error, $"has no column '{f.Name}', which '{dataset}' requires."));
                    continue;
                }
                var t = file.Fields[i].Type;
                bool fits = t.Equals(f.Type) || f.Type.Equals(DataType.String) || (t.IsNumeric && f.Type.IsNumeric) || !filled.Contains(f.Name);
                if (!fits)
                    issues.Add(new PlatformIssue("schema", name, PlatformIssueSeverity.Warning, $"column '{f.Name}' reads as {t} but '{dataset}' declares {f.Type}."));
                if (f.HasRole(FieldRoles.Sensitive) && filled.Contains(f.Name))
                    issues.Add(SensitiveIssue(name, f.Name, dataset));
            }
            foreach (var f in file.Fields.Where(x => declared.IndexOf(x.Name) < 0))
                issues.Add(new PlatformIssue("schema", name, PlatformIssueSeverity.Warning, $"column '{f.Name}' is not in the declared schema of '{dataset}'."));
        }

        private static PlatformIssue SensitiveIssue(string name, string field, string dataset)
            => new PlatformIssue("sensitive", name, PlatformIssueSeverity.Warning,
                $"ships values of sensitive field '{field}'{(dataset != null ? $" ('{dataset}')" : "")} in the clear: anyone with the build can read them.",
                "leave sensitive values out of shipped content, or fetch them at run time from a source that checks access");

        // ── budgets ────────────────────────────────────────────────

        /// <summary>Checks the files of a manifest meant for <paramref name="target"/> against a budget (<see cref="ContentBudget.For"/> by default).</summary>
        public static IReadOnlyList<PlatformIssue> CheckBudget(ContentManifest manifest, PlatformCapabilities target, ContentBudget budget = null)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            return CheckBudget(manifest.Files.Where(f => ContentSet.Listed(f.Platforms, target.Platform)).Select(f => (f.Path, f.Bytes)), target, budget);
        }

        private static IReadOnlyList<PlatformIssue> CheckBudget(IEnumerable<(string Name, long Bytes)> files, PlatformCapabilities target, ContentBudget budget)
        {
            budget ??= ContentBudget.For(target);
            var list = files.ToList();
            var issues = new List<PlatformIssue>();
            long total = list.Sum(f => f.Bytes);
            if (budget.MaxFileBytes > 0)
                foreach (var f in list.Where(f => f.Bytes > budget.MaxFileBytes))
                    issues.Add(new PlatformIssue("budget", f.Name, budget.Severity, $"is {Mb(f.Bytes)}, over the {Mb(budget.MaxFileBytes)} per-file budget for {target.Platform}."));
            if (budget.MaxTotalBytes > 0 && total > budget.MaxTotalBytes)
                issues.Add(new PlatformIssue("budget", "content", budget.Severity, $"ships {Mb(total)} for {target.Platform}, over the {Mb(budget.MaxTotalBytes)} budget.",
                    target.Platform == "android" ? "deliver large content with asset packs or download it (ContentUpdater)" : "ship less, or download content at run time"));
            if (budget.MaxInMemoryBytes > 0 && total > budget.MaxInMemoryBytes)
            {
                if (!target.FileSystem)
                    issues.Add(new PlatformIssue("budget", "content", budget.Severity, $"{Mb(total)} of shipped content is held in memory on {target.Platform} (budget {Mb(budget.MaxInMemoryBytes)}).",
                        "preload only what starts the app (ShippedContentOptions.Preload); load the rest on demand"));
                else if (target.Platform == "android")
                    issues.Add(new PlatformIssue("budget", "content", PlatformIssueSeverity.Info, $"{Mb(total)} is over {Mb(budget.MaxInMemoryBytes)}: on first launch it is copied to the persistent cache (ShippedContent Materialize.Auto)."));
            }
            return issues;
        }

        // ── manifests ──────────────────────────────────────────────

        /// <summary>
        /// Checks shipped files listed in a manifest, as found under <paramref name="root"/> on <paramref name="files"/>:
        /// missing or changed files, the budget, data files that do not parse, and secrets in any text file.
        /// </summary>
        public static IReadOnlyList<PlatformIssue> Validate(ContentManifest manifest, IFileSystem files, string root, PlatformCapabilities target, ContentValidationOptions options = null)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            if (files == null) throw new ArgumentNullException(nameof(files));
            options ??= new ContentValidationOptions();
            var issues = new List<PlatformIssue>();
            foreach (var bad in manifest.Verify(files, root))
                issues.Add(new PlatformIssue("location", bad, PlatformIssueSeverity.Error, "is missing or does not match the manifest."));
            issues.AddRange(CheckBudget(manifest, target, options.Budget));
            var defs = new DataDefinitions();
            using (var ctx = NewContext(target))
                foreach (var e in manifest.Files.Where(f => ContentSet.Listed(f.Platforms, target.Platform)))
                {
                    if (options.Checked != null && options.Checked.Contains(e.Path)) continue;
                    if (e.Bytes > options.MaxReadBytes) continue;
                    var path = string.IsNullOrEmpty(root) ? e.Path : root.TrimEnd('/', '\\') + "/" + e.Path;
                    try
                    {
                        if (!files.Exists(path)) continue;
                        var raw = ReadAll(files, path);
                        var item = new ContentItem(e.Path);
                        var kind = KindOf(e.Path, raw);
                        if (kind == ContentKinds.Definitions)
                        {
                            try { Merge(defs, DataDefinitions.Parse(Encoding.UTF8.GetString(raw))); }
                            catch (Exception ex) when (IsDataError(ex)) { issues.Add(new PlatformIssue("format", e.Path, PlatformIssueSeverity.Error, "is not a valid definitions document: " + Short(ex.Message))); }
                        }
                        else if (kind == ContentKinds.Pack) { var b = PackFiles(raw, e.Path, issues); if (b != null) CheckBundle(e.Path, b, defs, issues, options); }
                        else if (kind == ContentKinds.Data && !IsProjectFile(e.Path)) CheckData(ctx, item, path, raw, e.Path, issues);
                        else if (LooksLikeText(raw)) issues.AddRange(ScanText(e.Path, Encoding.UTF8.GetString(raw)));
                    }
                    catch (Exception ex) when (IsDataError(ex) || ex is IOException || ex is UnauthorizedAccessException)
                    {
                        issues.Add(new PlatformIssue("location", e.Path, PlatformIssueSeverity.Error, "cannot be read: " + Short(ex.Message)));
                    }
                }
            if (defs.Connections.Count > 0) issues.AddRange(Validate(defs, target, new ContentValidationOptions { Connectors = options.Connectors, Credentials = options.Credentials }));
            return issues;
        }

        // project folders shipped as plain files: their JSON is scanned as text, not read as data
        private static bool IsProjectFile(string path) => path.Split('/').Any(s => s.EndsWith(".dcproject", StringComparison.OrdinalIgnoreCase));

        // ── kinds, locations ───────────────────────────────────────

        /// <summary>
        /// The kind of a file from its name (and, for <c>.json</c>, its first bytes when <paramref name="files"/> is
        /// given): <c>.dcpack</c> pack; <c>.dcproject</c> or a folder with a project manifest, project; a definitions
        /// document, definitions; a format DataCore reads, data; anything else, file.
        /// </summary>
        public static string KindOf(string path, IFileSystem files = null)
        {
            if (string.IsNullOrEmpty(path)) return ContentKinds.File;
            if (path.TrimEnd('/', '\\').EndsWith(".dcproject", StringComparison.OrdinalIgnoreCase)) return ContentKinds.Project;
            byte[] head = null;
            if (files != null && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                try { if (files.Exists(path)) head = ReadAll(files, path, 4096); } catch (Exception ex) when (IsDataError(ex) || ex is IOException || ex is UnauthorizedAccessException) { }
            if (files != null && !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && Path.GetExtension(path).Length == 0)
                try { if (!files.Exists(path) && files.Exists(path.TrimEnd('/', '\\') + "/manifest.json")) return ContentKinds.Project; } catch (Exception ex) when (IsDataError(ex) || ex is IOException) { }
            return KindOf(path, head);
        }

        private static string KindOf(string path, byte[] head)
        {
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            if (ext == "dcpack") return ContentKinds.Pack;
            if (ext == "dcproject") return ContentKinds.Project;
            if (ext == "json" && head != null && Encoding.UTF8.GetString(head).Contains("\"datacore-definitions\"")) return ContentKinds.Definitions;
            return DataExtensions.Contains(ext) ? ContentKinds.Data : ContentKinds.File;
        }

        private static readonly HashSet<string> DataExtensions = new HashSet<string>(StringComparer.Ordinal)
            { "csv", "tsv", "json", "jsonl", "ndjson", "geojson", "graphml", "xlsx", "parquet" };

        private static bool IsShipped(string location)
        {
            var mount = DataLocation.MountOf(location);
            return mount != null && mount != DataLocation.Persistent && DataLocation.IsContentMount(mount);
        }

        private static bool IsUrl(string location, out string scheme)
        {
            scheme = null;
            if (string.IsNullOrEmpty(location) || location.IndexOf("://", StringComparison.Ordinal) < 0 || DataLocation.HasMount(location)) return false;
            if (!Uri.TryCreate(location, UriKind.Absolute, out var uri)) return false;
            scheme = uri.Scheme.ToLowerInvariant();
            return scheme != "file";
        }

        /// <summary>Location rules; returns whether the content should be read from <see cref="ContentItem.ReadPath"/>.</summary>
        private static bool CheckLocation(ContentItem item, PlatformCapabilities target, List<PlatformIssue> issues)
        {
            var loc = item.Location;
            var name = loc ?? item.Source ?? "?";
            bool hasSource = !string.IsNullOrEmpty(item.Source);
            if (string.IsNullOrWhiteSpace(loc)) { issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Error, "has no location.")); return false; }
            const string ship = "ship it at shipped:/… (the build copies it into StreamingAssets) and read it from there";
            if (IsUrl(loc, out var scheme))
            {
                if (hasSource) issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Error, "is a URL but also has a source to ship; shipped content goes on shipped:/…."));
                if (WebSchemes.Contains(scheme) && !target.Http) issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Error, $"needs HTTP, which {target.Platform} does not have."));
                else if (!WebSchemes.Contains(scheme) && !target.RawSockets) issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Error, $"uses {scheme}://, which needs raw sockets; {target.Platform} has none."));
                return false;
            }
            string mount;
            try { mount = DataLocation.Parse(loc).Mount; }
            catch (Security.AccessDeniedException ex) { issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Error, Short(ex.Message))); return false; }

            if (mount != null && mount != DataLocation.Persistent && DataLocation.IsContentMount(mount)) return true;   // shipped:, memory:, app mounts: every platform
            if (mount == DataLocation.Persistent || (mount == null && !Path.IsPathRooted(loc) && !IsAssetsPath(loc)))
            {
                if (hasSource)
                {
                    issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Error, "is in the app's persistent data, which is empty on a fresh install: the shipped file would not be there.", ship));
                    return true;   // still check the source's contents
                }
                if (!target.FileSystem)
                    issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Error, $"needs a file system, which {target.Platform} does not have.", "use shipped:/… or browser storage"));
                return false;      // runtime data: nothing to read now
            }
            if (IsAssetsPath(loc))
            {
                issues.Add(new PlatformIssue("location", name, PlatformIssueSeverity.Error, "is a path in the Unity project (Assets/); it does not exist in a player build.", ship));
                return true;
            }
            // an absolute path on this machine
            issues.Add(new PlatformIssue("location", name, target.Platform == "desktop" ? PlatformIssueSeverity.Warning : PlatformIssueSeverity.Error,
                $"is an absolute path on this machine; {(target.FileSystem ? "other devices will not have it" : $"{target.Platform} has no file system")}.", ship));
            return true;
        }

        private static bool IsAssetsPath(string p) => p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Assets\\", StringComparison.OrdinalIgnoreCase);

        private static PlatformIssue Missing(ContentItem item)
            => new PlatformIssue("location", item.Location ?? item.Source, PlatformIssueSeverity.Error,
                string.IsNullOrEmpty(item.Source) ? "is not there: nothing ships at this location." : $"its source '{item.Source}' does not exist.");

        // ── data files ─────────────────────────────────────────────

        private static (Schema Schema, HashSet<string> Filled) CheckData(DataContext ctx, ContentItem item, string read, byte[] raw, string name, List<PlatformIssue> issues)
        {
            IDataFormatProvider format;
            try { format = item.Format != null ? ctx.Formats[item.Format] : ctx.Formats.ForPath(read); }
            catch (DataCoreException ex)
            {
                issues.Add(new PlatformIssue("format", name, PlatformIssueSeverity.Error, Short(ex.Message), "convert it to a format DataCore reads, or register an IDataFormatProvider"));
                return (null, null);
            }
            if (LooksLikeText(raw)) issues.AddRange(ScanText(name, Encoding.UTF8.GetString(raw)));
            if (!format.CanRead) { issues.Add(new PlatformIssue("format", name, PlatformIssueSeverity.Error, $"format '{format.Name}' cannot be read.")); return (null, null); }
            FormatResult result;
            try { using (var s = new MemoryStream(raw, writable: false)) result = format.Read(s, new FormatOptions()); }
            catch (Exception ex) when (!(ex is OutOfMemoryException) && !(ex is OperationCanceledException))
            {
                issues.Add(new PlatformIssue("format", name, PlatformIssueSeverity.Error, $"cannot be read as {format.Name}: {Short(ex.Message)}"));
                return (null, null);
            }
            var schema = result.Schema;
            var filled = new HashSet<string>(StringComparer.Ordinal);
            if (schema == null) return (null, null);
            var rows = result.Rows;
            for (int c = 0; c < schema.Fields.Count; c++)
                if (rows.Any(r => c < r.Length && r[c] != null && !(r[c] is string s && s.Length == 0))) filled.Add(schema.Fields[c].Name);
            foreach (var f in schema.Fields)
            {
                if (LooksLikeSecretField(f.Name) && filled.Contains(f.Name))
                    issues.Add(SecretIssue(name, $"column '{f.Name}' holds secrets (values redacted)."));
                if (f.HasRole(FieldRoles.Sensitive) && filled.Contains(f.Name) && item.Dataset == null)
                    issues.Add(SensitiveIssue(name, f.Name, null));
            }
            return (schema, filled);
        }

        // ── packs and projects ─────────────────────────────────────

        private sealed class BundleFile { public string Path; public long Bytes; public Func<byte[]> Read; }

        private static List<BundleFile> PackFiles(byte[] raw, string name, List<PlatformIssue> issues)
        {
            try
            {
                var list = new List<BundleFile>();
                using (var zip = new ZipArchive(new MemoryStream(raw, writable: false), ZipArchiveMode.Read))
                    foreach (var e in zip.Entries.Where(e => !e.FullName.EndsWith("/", StringComparison.Ordinal)))
                    {
                        byte[] bytes;
                        using (var s = e.Open()) using (var ms = new MemoryStream()) { s.CopyTo(ms); bytes = ms.ToArray(); }
                        list.Add(new BundleFile { Path = e.FullName.Replace('\\', '/'), Bytes = bytes.LongLength, Read = () => bytes });
                    }
                if (!list.Any(f => f.Path == "manifest.json"))
                    issues.Add(new PlatformIssue("format", name, PlatformIssueSeverity.Error, "is not a DataCore pack (no manifest.json)."));
                return list;
            }
            catch (InvalidDataException ex)
            {
                issues.Add(new PlatformIssue("format", name, PlatformIssueSeverity.Error, "is not a valid pack (zip): " + Short(ex.Message)));
                return null;
            }
        }

        private static List<BundleFile> ProjectFiles(IFileSystem fs, string dir)
        {
            var root = dir.TrimEnd('/', '\\');
            if (!fs.Exists(root + "/manifest.json")) return null;
            var list = new List<BundleFile>();
            void Walk(string d, string rel, int depth)
            {
                if (depth > ContentManifest.MaxDepth) return;
                foreach (var f in fs.List(d))
                {
                    var n = Path.GetFileName(f);
                    if (n.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                    var full = d + "/" + n;
                    list.Add(new BundleFile { Path = rel.Length == 0 ? n : rel + "/" + n, Bytes = Length(fs, full), Read = () => ReadAll(fs, full) });
                }
                if (fs is IDirectoryListing l)
                    foreach (var sub in l.ListDirectories(d).OrderBy(x => x, StringComparer.Ordinal))
                        Walk(d + "/" + sub, rel.Length == 0 ? sub : rel + "/" + sub, depth + 1);
            }
            Walk(root, "", 0);
            return list;
        }

        /// <summary>A project's files (folder or pack): connections join the definitions, schemas are checked for sensitive fields, the rest is scanned for secrets.</summary>
        private static void CheckBundle(string name, List<BundleFile> files, DataDefinitions defs, List<PlatformIssue> issues, ContentValidationOptions options)
        {
            var manifest = files.FirstOrDefault(f => f.Path == "manifest.json");
            if (manifest != null)
                try
                {
                    var m = JsonNode.Parse(Encoding.UTF8.GetString(manifest.Read()));
                    if (m.GetString("format") != DataProject.FormatName) issues.Add(new PlatformIssue("format", name, PlatformIssueSeverity.Error, "is not a DataCore project (manifest format)."));
                }
                catch (Exception ex) when (IsDataError(ex)) { issues.Add(new PlatformIssue("format", name, PlatformIssueSeverity.Error, "has an unreadable manifest: " + Short(ex.Message))); }
            var filledById = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var f in files.Where(f => f.Path.StartsWith("datasets/", StringComparison.Ordinal) && f.Path.EndsWith(".jsonl", StringComparison.Ordinal)))
            {
                var id = f.Path.Split('/')[1];
                filledById[id] = (filledById.TryGetValue(id, out var any) && any) || f.Bytes > 2;
            }
            // DataCore's own datasets (_datacore_…, e.g. seed records) are not the app's content: not checked.
            var internalIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files.Where(f => f.Path.StartsWith("schemas/", StringComparison.Ordinal) && f.Path.EndsWith(".json", StringComparison.Ordinal) && f.Bytes <= options.MaxReadBytes))
                try { if (DatasetNames.IsInternal(JsonNode.Parse(Encoding.UTF8.GetString(f.Read())).GetString("name"))) internalIds.Add(Path.GetFileNameWithoutExtension(f.Path)); }
                catch (Exception ex) when (IsDataError(ex)) { }
            bool Internal(string path)
            {
                var parts = path.Split('/');
                return parts.Length >= 2 && (parts[0] == "datasets" && internalIds.Contains(parts[1]) || parts[0] == "schemas" && internalIds.Contains(Path.GetFileNameWithoutExtension(parts[1])));
            }
            foreach (var f in files.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                if (f.Bytes > options.MaxReadBytes || Internal(f.Path)) continue;
                var where = name + "#" + f.Path;
                try
                {
                    if (f.Path == "sources/sources.json")
                    {
                        foreach (var e in JsonNode.Parse(Encoding.UTF8.GetString(f.Read())).Items)
                        {
                            if (e.Kind != JsonKind.Object || !e.Has("connector")) continue;
                            var cname = e.GetString("name") ?? "?";
                            try { defs.Connections[name + "#" + cname] = ConnectionDefinition.FromJson(e); }
                            catch (FormatException ex) { issues.Add(new PlatformIssue("format", where, PlatformIssueSeverity.Error, $"connection '{cname}': {Short(ex.Message)}")); }
                        }
                        continue;
                    }
                    var raw = f.Read();
                    if (f.Path.StartsWith("schemas/", StringComparison.Ordinal) && f.Path.EndsWith(".json", StringComparison.Ordinal))
                    {
                        // { "name", "definition": { "collections": { "rows" | "nodes" | "edges": { "fields": [...] } } } }
                        var id = Path.GetFileNameWithoutExtension(f.Path);
                        var doc = JsonNode.Parse(Encoding.UTF8.GetString(raw));
                        if ((!filledById.TryGetValue(id, out var hasRows) || hasRows) && doc["definition"]?["collections"] is JsonNode cols && cols.Kind == JsonKind.Object)
                            foreach (var col in cols.Members)
                                foreach (var field in Schema.FromJson(col.Value).Fields.Where(x => x.HasRole(FieldRoles.Sensitive)))
                                    issues.Add(SensitiveIssue(name, field.Name, doc.GetString("name")));
                    }
                    if (LooksLikeText(raw)) issues.AddRange(ScanText(where, Encoding.UTF8.GetString(raw)));
                }
                catch (Exception ex) when (IsDataError(ex))
                {
                    issues.Add(new PlatformIssue("format", where, PlatformIssueSeverity.Error, "cannot be read: " + Short(ex.Message)));
                }
            }
        }

        // ── helpers ────────────────────────────────────────────────

        private static DataContext NewContext(PlatformCapabilities target)
            => DataContext.Create(new DataContextOptions { Name = "content-validator", Platform = new DataPlatform(target) });

        private static void Merge(DataDefinitions into, DataDefinitions from)
        {
            foreach (var kv in from.Tables) into.Tables[kv.Key] = kv.Value;
            foreach (var kv in from.Graphs) into.Graphs[kv.Key] = kv.Value;
            foreach (var kv in from.Queries) into.Queries[kv.Key] = kv.Value;
            foreach (var kv in from.Dataflows) into.Dataflows[kv.Key] = kv.Value;
            foreach (var kv in from.Connections) into.Connections[kv.Key] = kv.Value;
        }

        private static long Length(IFileSystem fs, string path)
        {
            using (var s = fs.OpenRead(path))
            {
                if (s.CanSeek) return s.Length;
                long n = 0; var buf = new byte[81920]; int r;
                while ((r = s.Read(buf, 0, buf.Length)) > 0) n += r;
                return n;
            }
        }

        private static byte[] ReadAll(IFileSystem fs, string path, int max = int.MaxValue)
        {
            using (var s = fs.OpenRead(path))
            using (var ms = new MemoryStream())
            {
                var buf = new byte[81920]; int r;
                while (ms.Length < max && (r = s.Read(buf, 0, (int)Math.Min(buf.Length, max - ms.Length))) > 0) ms.Write(buf, 0, r);
                return ms.ToArray();
            }
        }

        /// <summary>No NUL bytes in the first 8 KB: text, scanned for secrets.</summary>
        private static bool LooksLikeText(byte[] raw)
        {
            int n = Math.Min(raw.Length, 8192);
            for (int i = 0; i < n; i++) if (raw[i] == 0) return false;
            return true;
        }

        private static bool IsDataError(Exception ex)
            => ex is FormatException || ex is DataCoreException || ex is ArgumentException || ex is InvalidOperationException || ex is InvalidCastException
               || ex is KeyNotFoundException || ex is OverflowException || ex is InvalidDataException || ex is NotSupportedException;

        private static string Short(string message) => message == null ? "" : message.Length <= 200 ? message : message.Substring(0, 200) + "…";

        private static string Mb(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):0.#} MB" : bytes >= 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes} bytes";
    }
}
