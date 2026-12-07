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
    /// <summary>A source as configuration: connector name, options (never secrets: only the credential key), mode and dataset.</summary>
    public sealed class ConnectionDefinition
    {
        public string Connector { get; set; }
        public Dictionary<string, string> Options { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public string CredentialKey { get; set; }
        public SourceMode Mode { get; set; } = SourceMode.Reference;
        public string Dataset { get; set; }
        public string Target { get; set; }

        public ConnectionOptions ToOptions()
        {
            var o = new ConnectionOptions { CredentialKey = CredentialKey };
            foreach (var kv in Options) o[kv.Key] = kv.Value;
            return o;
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
            foreach (var s in context.Sources.All)
            {
                var c = new ConnectionDefinition { Connector = s.Descriptor.Name, CredentialKey = s.Options.Connection.CredentialKey, Mode = s.Mode, Dataset = s.Options.Dataset, Target = s.Options.Target };
                foreach (var kv in s.Options.Connection.Properties) c.Options[kv.Key] = kv.Value;
                d.Connections[s.Name] = c;
            }
            return d;
        }

        public JsonNode ToJson(TypeResolver types = null)
        {
            var tables = JsonNode.Object(); foreach (var kv in Tables) tables.Set(kv.Key, kv.Value.ToJson(types));
            var graphs = JsonNode.Object(); foreach (var kv in Graphs) graphs.Set(kv.Key, JsonNode.Object().Set("nodes", kv.Value.Nodes.ToJson(types)).Set("edges", EdgeProperties(kv.Value.Edges).ToJson(types)));
            var queries = JsonNode.Object(); foreach (var kv in Queries) queries.Set(kv.Key, kv.Value.ToJson());
            var flows = JsonNode.Object(); foreach (var kv in Dataflows) flows.Set(kv.Key, kv.Value.ToJson());
            var conns = JsonNode.Object();
            foreach (var kv in Connections)
            {
                var o = JsonNode.Object(); foreach (var p in kv.Value.Options) o.Set(p.Key, p.Value);
                conns.Set(kv.Key, JsonNode.Object().Set("connector", kv.Value.Connector).Set("options", o).SetIf("credential_key", kv.Value.CredentialKey)
                    .Set("mode", kv.Value.Mode.ToString()).SetIf("dataset", kv.Value.Dataset).SetIf("target", kv.Value.Target));
            }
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
            foreach (var m in n["connections"]?.Members ?? Empty)
            {
                var c = new ConnectionDefinition
                {
                    Connector = m.Value.Required("connector").AsString(), CredentialKey = m.Value.GetString("credential_key"),
                    Mode = Enum.TryParse<SourceMode>(m.Value.GetString("mode") ?? "Reference", out var mode) ? mode : SourceMode.Reference,
                    Dataset = m.Value.GetString("dataset"), Target = m.Value.GetString("target")
                };
                foreach (var o in m.Value["options"]?.Members ?? Empty) c.Options[o.Key] = o.Value.AsString();
                d.Connections[m.Key] = c;
            }
            return d;
        }

        public static DataDefinitions Parse(string json, TypeResolver types = null) => FromJson(JsonNode.Parse(json), types);

        private static readonly KeyValuePair<string, JsonNode>[] Empty = Array.Empty<KeyValuePair<string, JsonNode>>();

        /// <summary>Connectors by name for <see cref="Apply"/>; add your own (e.g. SQL with a connection factory).</summary>
        public static readonly Dictionary<string, Func<IDataConnector>> ConnectorFactories = new Dictionary<string, Func<IDataConnector>>(StringComparer.Ordinal)
        {
            ["file"] = () => new FileConnector(), ["http"] = () => new HttpConnector(), ["gateway"] = () => new GatewayConnector()
        };

        /// <summary>
        /// Creates what is missing in <paramref name="context"/>: tables and graphs, named queries,
        /// connections (sources), then dataflows (views) in dependency order. Existing datasets are left
        /// as they are. Returns what could not be applied, with the reason.
        /// </summary>
        public IReadOnlyList<string> Apply(DataContext context, Func<string, IDataConnector> connectors = null)
        {
            var problems = new List<string>();
            foreach (var kv in Tables) if (!context.Datasets.Contains(kv.Key)) context.Datasets.CreateTable(kv.Key, kv.Value);
            foreach (var kv in Graphs) if (!context.Datasets.Contains(kv.Key)) context.Datasets.CreateGraph(kv.Key, kv.Value.Nodes, EdgeProperties(kv.Value.Edges));
            foreach (var kv in Queries) context.Queries.SaveNamed(kv.Key, kv.Value);
            foreach (var kv in Connections)
            {
                if (context.Sources.All.Any(s => s.Name == kv.Key)) continue;
                var connector = connectors?.Invoke(kv.Value.Connector) ?? (ConnectorFactories.TryGetValue(kv.Value.Connector, out var f) ? f() : null);
                if (connector == null) { problems.Add($"connection '{kv.Key}': no connector '{kv.Value.Connector}' (pass a factory)"); continue; }
                try
                {
                    context.Sources.Register(kv.Key, connector, new SourceOptions { Mode = kv.Value.Mode, Dataset = kv.Value.Dataset, Target = kv.Value.Target, Connection = kv.Value.ToOptions() });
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
