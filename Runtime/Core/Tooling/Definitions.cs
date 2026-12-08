using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Tooling
{
    /// <summary>
    /// A source as configuration: connector name, options (never secrets: only the credential key), mode,
    /// dataset and the other <see cref="SourceOptions"/>. One JSON shape, used by <see cref="DataDefinitions"/>
    /// and by <c>DataProject</c>.
    /// </summary>
    public sealed class ConnectionDefinition
    {
        public string Connector { get; set; }
        public Dictionary<string, string> Options { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public string CredentialKey { get; set; }
        public SourceMode Mode { get; set; } = SourceMode.Reference;
        public string Dataset { get; set; }
        public string Target { get; set; }
        public IReadOnlyList<string> Key { get; set; }
        public ImportConflict IfExists { get; set; } = ImportConflict.Fail;
        public TimeSpan CacheTtl { get; set; } = TimeSpan.FromMinutes(5);
        public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(1);
        public bool AllowWrite { get; set; }
        public bool RemoteExecution { get; set; } = true;
        public TimeSpan? Timeout { get; set; }

        /// <summary>Retry policy; null: the default.</summary>
        public RetryPolicy Retry { get; set; }

        /// <summary><see cref="SourceOptions.Fallback"/>: a snapshot file served when the source is unreachable.</summary>
        public string Fallback { get; set; }

        /// <summary><see cref="SourceOptions.PersistentCache"/>.</summary>
        public string PersistentCache { get; set; }

        /// <summary>What <see cref="FromSource"/> left out because it looked like a secret (not serialized).</summary>
        public IReadOnlyList<string> Stripped { get; private set; } = Array.Empty<string>();

        public ConnectionOptions ToOptions()
        {
            var o = new ConnectionOptions { CredentialKey = CredentialKey, Timeout = Timeout };
            if (Retry != null) o.Retry = Retry;
            foreach (var kv in Options) o[kv.Key] = kv.Value;
            return o;
        }

        public SourceOptions ToSourceOptions() => new SourceOptions
        {
            Mode = Mode, Dataset = Dataset, Target = Target, Key = Key, IfExists = IfExists, CacheTtl = CacheTtl, RefreshInterval = RefreshInterval,
            AllowWrite = AllowWrite, RemoteExecution = RemoteExecution, Fallback = Fallback, PersistentCache = PersistentCache, Connection = ToOptions()
        };

        /// <summary>
        /// The configuration of a registered source, safe to save. Secrets live in the credential store only, so these
        /// are left out and listed in <see cref="Stripped"/>: options the connector marks <see cref="ConnectorOptionDescriptor.Secret"/>,
        /// options whose name looks like a secret (<see cref="LooksLikeSecretName"/>), user info in URLs
        /// (<c>https://user:pass@host</c>) and URL query parameters named like secrets (<c>api_key</c>, <c>token</c> …).
        /// </summary>
        public static ConnectionDefinition FromSource(DataSource source)
        {
            var o = source.Options;
            var c = new ConnectionDefinition
            {
                Connector = source.Descriptor.Name, CredentialKey = o.Connection?.CredentialKey, Mode = o.Mode, Dataset = o.Dataset, Target = o.Target,
                Key = o.Key, IfExists = o.IfExists, CacheTtl = o.CacheTtl, RefreshInterval = o.RefreshInterval, AllowWrite = o.AllowWrite,
                RemoteExecution = o.RemoteExecution, Timeout = o.Connection?.Timeout, Retry = IsDefault(o.Connection?.Retry) ? null : o.Connection.Retry,
                Fallback = o.Fallback, PersistentCache = o.PersistentCache
            };
            var secret = new HashSet<string>((source.Descriptor.Options ?? Array.Empty<ConnectorOptionDescriptor>()).Where(x => x.Secret).Select(x => x.Key), StringComparer.Ordinal);
            var stripped = new List<string>();
            foreach (var kv in (o.Connection?.Properties ?? new Dictionary<string, string>()).OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (secret.Contains(kv.Key) || LooksLikeSecretName(kv.Key)) { stripped.Add($"source '{source.Name}': option '{kv.Key}' (a secret; use a credential key)"); continue; }
                c.Options[kv.Key] = StripUrlSecrets(kv.Value, what => stripped.Add($"source '{source.Name}': {what} in option '{kv.Key}'"));
            }
            c.Stripped = stripped;
            return c;
        }

        private static readonly string[] SecretNameParts = { "password", "passwd", "pwd", "secret", "token", "api_key", "apikey", "access_key", "private_key", "sig", "signature", "key" };

        /// <summary>
        /// Whether a property or query-parameter name looks like it holds a secret (<c>password</c>, <c>token</c>,
        /// <c>api_key</c>, <c>key</c>, <c>sig</c> …). Names that only mention a key's <em>name</em> are allowed:
        /// <c>credential</c>, <c>credential_key</c>, <c>*_header</c>, <c>*_field</c>, <c>cursor_*</c>.
        /// </summary>
        public static bool LooksLikeSecretName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var n = name.ToLowerInvariant().Replace('-', '_');
            if (n == "credential" || n == "credential_key" || n.EndsWith("_header", StringComparison.Ordinal) || n.EndsWith("_field", StringComparison.Ordinal)
                || n.StartsWith("cursor", StringComparison.Ordinal)) return false;
            var words = n.Split('_', '.', ' ');
            return SecretNameParts.Any(p => n == p || (p.Contains('_') ? n.Contains(p) : words.Contains(p)));
        }

        /// <summary>The value with URL user info and secret-named query parameters removed (other values unchanged).</summary>
        internal static string StripUrlSecrets(string value, Action<string> report = null)
        {
            if (string.IsNullOrEmpty(value) || value.IndexOf("://", StringComparison.Ordinal) < 0) return value;
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return value;
            var result = value;
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                int at = result.IndexOf(uri.UserInfo + "@", StringComparison.Ordinal);
                if (at >= 0) { result = result.Remove(at, uri.UserInfo.Length + 1); report?.Invoke("URL user info"); }
            }
            int q = result.IndexOf('?');
            if (q >= 0)
            {
                int hash = result.IndexOf('#', q);
                string query = hash < 0 ? result.Substring(q + 1) : result.Substring(q + 1, hash - q - 1);
                var kept = new List<string>();
                foreach (var part in query.Split('&'))
                {
                    var name = Uri.UnescapeDataString(part.Split('=')[0]);
                    if (LooksLikeSecretName(name)) report?.Invoke($"URL query parameter '{name}'");
                    else if (part.Length > 0) kept.Add(part);
                }
                result = result.Substring(0, q) + (kept.Count > 0 ? "?" + string.Join("&", kept) : "") + (hash < 0 ? "" : result.Substring(hash));
            }
            return result;
        }

        private static bool IsDefault(RetryPolicy r)
        {
            if (r == null) return true;
            var d = RetryPolicy.Default;
            return r.MaxAttempts == d.MaxAttempts && r.InitialDelay == d.InitialDelay && r.Multiplier.Equals(d.Multiplier) && r.MaxDelay == d.MaxDelay;
        }

        /// <summary>The JSON form (defaults are left out, so older readers keep working).</summary>
        public JsonNode ToJson()
        {
            var o = JsonNode.Object(); foreach (var p in Options.OrderBy(k => k.Key, StringComparer.Ordinal)) o.Set(p.Key, p.Value);
            var n = JsonNode.Object().Set("connector", Connector).Set("options", o).SetIf("credential_key", CredentialKey)
                .Set("mode", Mode.ToString()).SetIf("dataset", Dataset).SetIf("target", Target);
            if (Key != null && Key.Count > 0) n.Set("key", JsonNode.Array(Key.Select(JsonNode.From)));
            if (IfExists != ImportConflict.Fail) n.Set("if_exists", IfExists.ToString());
            if (CacheTtl != TimeSpan.FromMinutes(5)) n.Set("cache_ttl_ms", (long)CacheTtl.TotalMilliseconds);
            if (RefreshInterval != TimeSpan.FromMinutes(1)) n.Set("refresh_interval_ms", (long)RefreshInterval.TotalMilliseconds);
            if (AllowWrite) n.Set("allow_write", true);
            if (!RemoteExecution) n.Set("remote_execution", false);
            if (Timeout.HasValue) n.Set("timeout_ms", (long)Timeout.Value.TotalMilliseconds);
            n.SetIf("fallback", Fallback).SetIf("persistent_cache", PersistentCache);
            if (Retry != null)
                n.Set("retry", JsonNode.Object().Set("max_attempts", (long)Retry.MaxAttempts).Set("initial_delay_ms", (long)Retry.InitialDelay.TotalMilliseconds)
                    .Set("multiplier", JsonNode.From(Retry.Multiplier)).Set("max_delay_ms", (long)Retry.MaxDelay.TotalMilliseconds));
            return n;
        }

        /// <summary>Reads a connection; malformed entries (wrong types, out-of-range numbers) throw <see cref="FormatException"/>.</summary>
        public static ConnectionDefinition FromJson(JsonNode n)
        {
            try { return Read(n); }
            catch (Exception ex) when (ex is OverflowException || ex is InvalidCastException || ex is InvalidOperationException || ex is ArgumentException
                || ex is FormatException || ex is KeyNotFoundException || ex is NullReferenceException || ex is DataCoreException)
            {
                throw new FormatException("malformed connection entry: " + ex.Message, ex);
            }
        }

        private static TimeSpan Millis(JsonNode n, string name, long max)
        {
            long v = n.GetInt64(name);
            if (v < 0 || v > max) throw new FormatException($"'{name}' is out of range ({v}).");
            return TimeSpan.FromMilliseconds(v);
        }

        private static ConnectionDefinition Read(JsonNode n)
        {
            if (n == null || n.Kind != JsonKind.Object) throw new FormatException("a connection is a JSON object.");
            var c = new ConnectionDefinition
            {
                Connector = n.Required("connector").AsString(), CredentialKey = n.GetString("credential_key"),
                Mode = Enum.TryParse<SourceMode>(n.GetString("mode") ?? "Reference", out var mode) ? mode : SourceMode.Reference,
                Dataset = n.GetString("dataset"), Target = n.GetString("target"),
                IfExists = Enum.TryParse<ImportConflict>(n.GetString("if_exists") ?? "Fail", out var ie) ? ie : ImportConflict.Fail,
                AllowWrite = n.GetBoolean("allow_write"), RemoteExecution = n.GetBoolean("remote_execution", true)
            };
            const long Day = 24L * 3600 * 1000, MaxTimer = int.MaxValue;
            string Text(JsonNode v, string what) => v != null && v.Kind == JsonKind.String ? v.AsString() : throw new FormatException($"'{what}' must be a string.");
            if (n["key"] is JsonNode k) c.Key = k.Kind == JsonKind.Array ? k.Items.Select(x => Text(x, "key")).ToList() : throw new FormatException("'key' must be an array of strings.");
            if (n.Has("cache_ttl_ms")) c.CacheTtl = Millis(n, "cache_ttl_ms", 365 * Day);
            if (n.Has("refresh_interval_ms")) c.RefreshInterval = Millis(n, "refresh_interval_ms", MaxTimer);
            if (n.Has("timeout_ms")) c.Timeout = Millis(n, "timeout_ms", MaxTimer);
            if (n["retry"] is JsonNode r && r.Kind == JsonKind.Object)
            {
                long attempts = r.GetInt64("max_attempts", 4);
                if (attempts < 1 || attempts > 1000) throw new FormatException($"'max_attempts' is out of range ({attempts}).");
                double mul = r["multiplier"] is JsonNode m ? m.AsDouble() : 2;
                if (!(mul >= 1 && mul <= 100)) throw new FormatException($"'multiplier' is out of range ({mul}).");
                c.Retry = new RetryPolicy
                {
                    MaxAttempts = (int)attempts, InitialDelay = r.Has("initial_delay_ms") ? Millis(r, "initial_delay_ms", MaxTimer) : TimeSpan.FromMilliseconds(200),
                    Multiplier = mul, MaxDelay = r.Has("max_delay_ms") ? Millis(r, "max_delay_ms", MaxTimer) : TimeSpan.FromSeconds(30)
                };
            }
            c.Fallback = n.GetString("fallback");
            c.PersistentCache = n.GetString("persistent_cache");
            if (n["options"] is JsonNode opts && opts.Kind != JsonKind.Object) throw new FormatException("'options' must be an object.");
            foreach (var o in n["options"]?.Members ?? Array.Empty<KeyValuePair<string, JsonNode>>()) c.Options[o.Key] = Text(o.Value, "options." + o.Key);
            return c;
        }

        /// <summary>
        /// The connector for this definition: from <paramref name="connectors"/>, then the context's
        /// registry (<c>context.Connectors</c>), then <see cref="DataDefinitions.ConnectorFactories"/>. A name
        /// such as <c>sql:postgresql</c> also matches the type <c>sql</c>. Null, with the reason, when none can be built.
        /// </summary>
        public IDataConnector CreateConnector(DataContext context, Func<string, IDataConnector> connectors, out string problem)
        {
            problem = null;
            var names = new List<string> { Connector };
            int colon = Connector?.IndexOf(':') ?? -1;
            if (colon > 0) names.Add(Connector.Substring(0, colon));
            foreach (var name in names)
            {
                var c = connectors?.Invoke(name);
                if (c != null) return c;
            }
            foreach (var name in names)
            {
                try
                {
                    if (context.Connectors.Contains(name)) return context.Connectors.Create(name);
                    if (DataDefinitions.ConnectorFactories.TryGetValue(name, out var f)) return f();
                }
                catch (InvalidOperationException ex) { problem = $"connector '{name}': {ex.Message}"; }
            }
            problem ??= $"no connector '{Connector}' (register it in context.Connectors or pass a factory)";
            return null;
        }
    }

    /// <summary>
    /// What the editor authors — schemas, queries, dataflows and connections — in one JSON document the
    /// runtime loads as is (SPEC §16: Editor 产出的 Query、Dataflow、Schema、连接配置可直接被 Runtime 加载).
    /// Keep it as a TextAsset or file; <see cref="Apply"/> it to any context.
    /// </summary>
    public sealed class DataDefinitions
    {
        public const int FormatVersion = 1;
        public Dictionary<string, Schema> Tables { get; } = new Dictionary<string, Schema>(StringComparer.Ordinal);
        public Dictionary<string, (Schema Nodes, Schema Edges)> Graphs { get; } = new Dictionary<string, (Schema, Schema)>(StringComparer.Ordinal);
        public Dictionary<string, PlanNode> Queries { get; } = new Dictionary<string, PlanNode>(StringComparer.Ordinal);
        public Dictionary<string, PlanNode> Dataflows { get; } = new Dictionary<string, PlanNode>(StringComparer.Ordinal);
        public Dictionary<string, ConnectionDefinition> Connections { get; } = new Dictionary<string, ConnectionDefinition>(StringComparer.Ordinal);

        /// <summary>What <see cref="Capture"/> left out because it looked like a secret (not serialized).</summary>
        public List<string> Warnings { get; } = new List<string>();

        /// <summary>The definitions of a context (structure only, no data): its schemas, named queries, views and sources.</summary>
        public static DataDefinitions Capture(DataContext context)
        {
            var d = new DataDefinitions();
            foreach (var ds in context.Datasets.All.Where(x => !x.Name.StartsWith("_", StringComparison.Ordinal)))
            {
                if (ds is DataTable t) d.Tables[t.Name] = t.Schema;
                else if (ds is DataGraph g) d.Graphs[g.Name] = (g.NodeSchema, g.EdgeSchema);
            }
            foreach (var kv in context.Queries.NamedQueries) d.Queries[kv.Key] = kv.Value;
            foreach (var v in context.Views.All.Where(v => !v.Name.StartsWith("binding:", StringComparison.Ordinal))) d.Dataflows[v.Name] = v.Definition;
            foreach (var s in context.Sources.All)
            {
                var c = ConnectionDefinition.FromSource(s);
                d.Connections[s.Name] = c;
                d.Warnings.AddRange(c.Stripped);
            }
            // Views and queries still waiting for a source to connect are part of the definitions too.
            foreach (var kv in context.UnrestoredViews)
                if (!d.Dataflows.ContainsKey(kv.Key) && kv.Value["plan"] is JsonNode vp) d.Dataflows[kv.Key] = PlanNode.FromJson(vp);
            foreach (var kv in context.UnrestoredQueries)
                if (!d.Queries.ContainsKey(kv.Key) && kv.Value["plan"] is JsonNode qp) d.Queries[kv.Key] = PlanNode.FromJson(qp);
            return d;
        }

        public JsonNode ToJson(TypeResolver types = null)
        {
            var tables = JsonNode.Object(); foreach (var kv in Tables) tables.Set(kv.Key, kv.Value.ToJson(types));
            var graphs = JsonNode.Object(); foreach (var kv in Graphs) graphs.Set(kv.Key, JsonNode.Object().Set("nodes", kv.Value.Nodes.ToJson(types)).Set("edges", EdgeProperties(kv.Value.Edges).ToJson(types)));
            var queries = JsonNode.Object(); foreach (var kv in Queries) queries.Set(kv.Key, kv.Value.ToJson());
            var flows = JsonNode.Object(); foreach (var kv in Dataflows) flows.Set(kv.Key, kv.Value.ToJson());
            var conns = JsonNode.Object();
            foreach (var kv in Connections) conns.Set(kv.Key, kv.Value.ToJson());
            return JsonNode.Object().Set("format", "datacore-definitions").Set("version", FormatVersion)
                .Set("tables", tables).Set("graphs", graphs).Set("queries", queries).Set("dataflows", flows).Set("connections", conns);
        }

        public static DataDefinitions FromJson(JsonNode n, TypeResolver types = null)
        {
            if (n.GetString("format") != "datacore-definitions") throw new FormatException("Not a DataCore definitions document.");
            var d = new DataDefinitions();
            foreach (var m in n["tables"]?.Members ?? Empty) d.Tables[m.Key] = Schema.FromJson(m.Value, types);
            foreach (var m in n["graphs"]?.Members ?? Empty) d.Graphs[m.Key] = (Schema.FromJson(m.Value.Required("nodes"), types), Schema.FromJson(m.Value.Required("edges"), types));
            foreach (var m in n["queries"]?.Members ?? Empty) d.Queries[m.Key] = PlanNode.FromJson(m.Value);
            foreach (var m in n["dataflows"]?.Members ?? Empty) d.Dataflows[m.Key] = PlanNode.FromJson(m.Value);
            foreach (var m in n["connections"]?.Members ?? Empty) d.Connections[m.Key] = ConnectionDefinition.FromJson(m.Value);
            return d;
        }

        public static DataDefinitions Parse(string json, TypeResolver types = null) => FromJson(JsonNode.Parse(json), types);

        private static readonly KeyValuePair<string, JsonNode>[] Empty = Array.Empty<KeyValuePair<string, JsonNode>>();

        /// <summary>
        /// Connectors by name for <see cref="Apply"/> when the context's registry (<c>context.Connectors</c>) has none of
        /// that name. Prefer registering in <c>context.Connectors</c>; this table is kept for compatibility.
        /// </summary>
        public static readonly Dictionary<string, Func<IDataConnector>> ConnectorFactories = new Dictionary<string, Func<IDataConnector>>(StringComparer.Ordinal)
        {
            ["file"] = () => new FileConnector(), ["http"] = () => new HttpConnector(), ["gateway"] = () => new GatewayConnector()
        };

        /// <summary>
        /// Creates what is missing in <paramref name="context"/>: tables and graphs, named queries,
        /// connections (sources), then dataflows (views) in dependency order. Existing datasets are left
        /// as they are. Connectors come from <paramref name="connectors"/>, then <c>context.Connectors</c>,
        /// then <see cref="ConnectorFactories"/>. Returns what could not be applied, with the reason.
        /// </summary>
        public IReadOnlyList<string> Apply(DataContext context, Func<string, IDataConnector> connectors = null)
            => ApplyAsync(context, connectors).GetAwaiter().GetResult();

        /// <summary>
        /// <see cref="Apply"/> without blocking: sources connect (and import) asynchronously, so editor tools and
        /// platforms without threads stay responsive. A source whose target dataset already exists keeps that data
        /// (it is not imported again). With <paramref name="connectSources"/> false, sources are registered without
        /// connecting (no network or file access, no credential used); views and queries over them wait until they
        /// are connected (<c>context.Sources.ConnectAllAsync()</c>). Failures are returned, never thrown.
        /// </summary>
        public async System.Threading.Tasks.Task<IReadOnlyList<string>> ApplyAsync(DataContext context, Func<string, IDataConnector> connectors = null, CancellationToken ct = default,
            bool connectSources = true)
        {
            var problems = new List<string>();
            foreach (var kv in Tables) if (!context.Datasets.Contains(kv.Key)) context.Datasets.CreateTable(kv.Key, kv.Value);
            foreach (var kv in Graphs) if (!context.Datasets.Contains(kv.Key)) context.Datasets.CreateGraph(kv.Key, kv.Value.Nodes, EdgeProperties(kv.Value.Edges));
            foreach (var kv in Connections)
            {
                if (context.Sources.TryGet(kv.Key, out _)) continue;
                var connector = kv.Value.CreateConnector(context, connectors, out var problem);
                if (connector == null) { problems.Add($"connection '{kv.Key}': {problem}"); continue; }
                try
                {
                    if (connectSources) await context.Sources.RegisterAsync(kv.Key, connector, kv.Value.ToSourceOptions(), restore: true, ct).ConfigureAwait(false);
                    else context.Sources.RegisterDetached(kv.Key, connector, kv.Value.ToSourceOptions());
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is OutOfMemoryException)) { problems.Add($"connection '{kv.Key}': {ex.Message}"); }
            }
            var items = Queries.Select(kv => (Kind: "query", kv.Key, Plan: kv.Value)).Where(x => !context.Queries.NamedQueries.ContainsKey(x.Key))
                .Concat(Dataflows.Where(kv => !context.Views.TryGet(kv.Key, out _)).Select(kv => (Kind: "dataflow", kv.Key, Plan: kv.Value))).ToList();
            problems.AddRange(Workspaces.DataProject.DefinePlans(context, items.Select(i => (i.Kind, i.Key, i.Plan, JsonNode.Object().Set("name", i.Key).Set("plan", i.Plan.ToJson()))).ToList()));
            return problems;
        }

        /// <summary>The edge schema minus the fields every graph has (what CreateGraph takes).</summary>
        private static Schema EdgeProperties(Schema edges)
        {
            var reserved = new[] { DataGraph.EdgeIdField, DataGraph.EdgeFromField, DataGraph.EdgeToField, DataGraph.EdgeTypeField };
            var b = Schema.Builder();
            foreach (var f in edges.Fields.Where(f => !reserved.Contains(f.Name))) b.Add(f);
            return b.Build();
        }
    }

    /// <summary>The Schema Designer's operations as an API.</summary>
    public static class SchemaDesign
    {
        /// <summary>
        /// The migration that turns <paramref name="current"/> into <paramref name="target"/>: fields to add,
        /// drop and convert (renames cannot be inferred: a renamed field shows as drop + add — add the
        /// rename step yourself to keep its values).
        /// </summary>
        public static SchemaMigration MigrationTo(Schema current, Schema target, string name = "designer")
        {
            var m = new SchemaMigration(name, "Schema Designer");
            foreach (var f in current.Fields.Where(f => target.IndexOf(f.Name) < 0)) m.Drop(f.Name);
            foreach (var f in target.Fields)
            {
                int i = current.IndexOf(f.Name);
                if (i < 0) m.Add(f);
                else if (!current.Fields[i].Type.Equals(f.Type)) m.Convert(f.Name, f.Type);
            }
            return m;
        }

        /// <summary>Applies the designed schema to an existing table (data kept and converted) and returns what changed.</summary>
        public static IReadOnlyList<SchemaChange> Apply(DataTable table, Schema target) => table.Migrate(MigrationTo(table.Schema, target));
    }
}
