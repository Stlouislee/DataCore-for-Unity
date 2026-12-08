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
            AllowWrite = AllowWrite, RemoteExecution = RemoteExecution, Connection = ToOptions()
        };

        /// <summary>
        /// The configuration of a registered source. Options the connector marks <see cref="ConnectorOptionDescriptor.Secret"/>
        /// are left out: secrets live in the credential store only.
        /// </summary>
        public static ConnectionDefinition FromSource(DataSource source)
        {
            var o = source.Options;
            var c = new ConnectionDefinition
            {
                Connector = source.Descriptor.Name, CredentialKey = o.Connection?.CredentialKey, Mode = o.Mode, Dataset = o.Dataset, Target = o.Target,
                Key = o.Key, IfExists = o.IfExists, CacheTtl = o.CacheTtl, RefreshInterval = o.RefreshInterval, AllowWrite = o.AllowWrite,
                RemoteExecution = o.RemoteExecution, Timeout = o.Connection?.Timeout, Retry = IsDefault(o.Connection?.Retry) ? null : o.Connection.Retry
            };
            var secret = new HashSet<string>((source.Descriptor.Options ?? Array.Empty<ConnectorOptionDescriptor>()).Where(x => x.Secret).Select(x => x.Key), StringComparer.Ordinal);
            foreach (var kv in (o.Connection?.Properties ?? new Dictionary<string, string>()).OrderBy(k => k.Key, StringComparer.Ordinal))
                if (!secret.Contains(kv.Key)) c.Options[kv.Key] = kv.Value;
            return c;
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
            if (Retry != null)
                n.Set("retry", JsonNode.Object().Set("max_attempts", (long)Retry.MaxAttempts).Set("initial_delay_ms", (long)Retry.InitialDelay.TotalMilliseconds)
                    .Set("multiplier", JsonNode.From(Retry.Multiplier)).Set("max_delay_ms", (long)Retry.MaxDelay.TotalMilliseconds));
            return n;
        }

        public static ConnectionDefinition FromJson(JsonNode n)
        {
            var c = new ConnectionDefinition
            {
                Connector = n.Required("connector").AsString(), CredentialKey = n.GetString("credential_key"),
                Mode = Enum.TryParse<SourceMode>(n.GetString("mode") ?? "Reference", out var mode) ? mode : SourceMode.Reference,
                Dataset = n.GetString("dataset"), Target = n.GetString("target"),
                IfExists = Enum.TryParse<ImportConflict>(n.GetString("if_exists") ?? "Fail", out var ie) ? ie : ImportConflict.Fail,
                AllowWrite = n.GetBoolean("allow_write"), RemoteExecution = n.GetBoolean("remote_execution", true)
            };
            if (n["key"] is JsonNode k && k.Kind == JsonKind.Array) c.Key = k.Items.Select(x => x.AsString()).ToList();
            if (n.Has("cache_ttl_ms")) c.CacheTtl = TimeSpan.FromMilliseconds(n.GetInt64("cache_ttl_ms"));
            if (n.Has("refresh_interval_ms")) c.RefreshInterval = TimeSpan.FromMilliseconds(n.GetInt64("refresh_interval_ms"));
            if (n.Has("timeout_ms")) c.Timeout = TimeSpan.FromMilliseconds(n.GetInt64("timeout_ms"));
            if (n["retry"] is JsonNode r && r.Kind == JsonKind.Object)
                c.Retry = new RetryPolicy
                {
                    MaxAttempts = (int)r.GetInt64("max_attempts", 4), InitialDelay = TimeSpan.FromMilliseconds(r.GetInt64("initial_delay_ms", 200)),
                    Multiplier = r["multiplier"] is JsonNode m ? m.AsDouble() : 2, MaxDelay = TimeSpan.FromMilliseconds(r.GetInt64("max_delay_ms", 30000))
                };
            foreach (var o in n["options"]?.Members ?? Array.Empty<KeyValuePair<string, JsonNode>>()) c.Options[o.Key] = o.Value.AsString();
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
            foreach (var s in context.Sources.All) d.Connections[s.Name] = ConnectionDefinition.FromSource(s);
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
        /// platforms without threads stay responsive.
        /// </summary>
        public async System.Threading.Tasks.Task<IReadOnlyList<string>> ApplyAsync(DataContext context, Func<string, IDataConnector> connectors = null, CancellationToken ct = default)
        {
            var problems = new List<string>();
            foreach (var kv in Tables) if (!context.Datasets.Contains(kv.Key)) context.Datasets.CreateTable(kv.Key, kv.Value);
            foreach (var kv in Graphs) if (!context.Datasets.Contains(kv.Key)) context.Datasets.CreateGraph(kv.Key, kv.Value.Nodes, EdgeProperties(kv.Value.Edges));
            foreach (var kv in Queries) context.Queries.SaveNamed(kv.Key, kv.Value);
            foreach (var kv in Connections)
            {
                if (context.Sources.All.Any(s => s.Name == kv.Key)) continue;
                var connector = kv.Value.CreateConnector(context, connectors, out var problem);
                if (connector == null) { problems.Add($"connection '{kv.Key}': {problem}"); continue; }
                try
                {
                    await context.Sources.RegisterAsync(kv.Key, connector, kv.Value.ToSourceOptions(), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DataCoreException || ex is AggregateException || ex is System.IO.IOException) { problems.Add($"connection '{kv.Key}': {ex.Message}"); }
            }
            // Views may read other views: define what can be defined until nothing more can.
            var pending = Dataflows.Where(kv => !context.Views.TryGet(kv.Key, out _)).ToList();
            while (pending.Count > 0)
            {
                var failed = new List<KeyValuePair<string, PlanNode>>();
                string last = null;
                foreach (var kv in pending)
                {
                    try { context.Views.Define(kv.Key, kv.Value); }
                    catch (QueryValidationException ex) { failed.Add(kv); last = ex.Message; }
                }
                if (failed.Count == pending.Count) { problems.AddRange(failed.Select(f => $"dataflow '{f.Key}': {last}")); break; }
                pending = failed;
            }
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
