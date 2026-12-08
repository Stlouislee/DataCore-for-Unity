using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Agent
{
    /// <summary>What a tool does to data; hosts decide which categories an agent may use (SPEC §19).</summary>
    public enum ToolEffect
    {
        /// <summary>Only reads.</summary>
        Read,
        /// <summary>Changes shared interaction state (parameters, selections) or runs computations.</summary>
        Interact,
        /// <summary>Changes datasets.</summary>
        Mutate
    }

    /// <summary>One tool: a name, a description, a JSON Schema for its arguments and a handler (SPEC §15.3 结构化 Tool Schema).</summary>
    public sealed class AgentTool
    {
        public AgentTool(string name, string category, ToolEffect effect, string description, JsonNode inputSchema, Func<JsonNode, JsonNode> handler)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Category = category;
            Effect = effect;
            Description = description;
            InputSchema = inputSchema ?? Schemas.Obj();
            Handler = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        public string Name { get; }

        /// <summary>SPEC §15.1 capability: discovery, understanding, query, computation, mutation, interaction, artifacts, monitoring.</summary>
        public string Category { get; }
        public ToolEffect Effect { get; }
        public string Description { get; }

        /// <summary>JSON Schema (draft 2020-12 subset) of the arguments object.</summary>
        public JsonNode InputSchema { get; }
        internal Func<JsonNode, JsonNode> Handler { get; }

        /// <summary><c>{name, description, input_schema}</c>: the shape LLM tool APIs and MCP expect.</summary>
        public JsonNode ToJson() => JsonNode.Object().Set("name", Name).Set("description", Description).Set("input_schema", InputSchema);
    }

    /// <summary>A tool call that could not be carried out; <see cref="Code"/> is machine-readable.</summary>
    public sealed class AgentToolException : DataCoreException
    {
        public AgentToolException(string code, string message, Exception inner = null) : base(message, inner) { ToolCode = code; }
        public string ToolCode { get; }
        public override string Code => ToolCode;
    }

    public sealed class AgentToolOptions
    {
        /// <summary>Allow tools that change datasets (insert, update, delete, create, materialize). Default false.</summary>
        public bool AllowMutation { get; set; }

        /// <summary>Allow setting parameters and selections and running operators. Default true.</summary>
        public bool AllowInteraction { get; set; } = true;

        /// <summary>Allow operators to run on remote backends (SPEC §19 远程执行策略). Default false.</summary>
        public bool AllowRemoteExecution { get; set; }

        /// <summary>Rows returned by a query or an operator output at most (results are marked truncated). Default 200.</summary>
        public int MaxRows { get; set; } = 200;

        /// <summary>How long <c>run_operator</c> waits for a result before returning the running job. Default 30 s.</summary>
        public TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>Name recorded as the source of parameter and selection changes. Default "agent".</summary>
        public string Source { get; set; } = "agent";
    }

    /// <summary>
    /// The agent data interface (SPEC §15.1): discovery, understanding, query, computation, mutation,
    /// interaction, artifacts and monitoring as tools over one <see cref="DataContext"/>. It calls
    /// the same public API as application code (SPEC §15.1 共享底层 Contract) and needs no LLM SDK;
    /// MCP and HTTP adapters live in a separate assembly and only forward to <see cref="Invoke"/>.
    /// </summary>
    public sealed class AgentToolbox
    {
        private readonly DataContext _ctx;
        private readonly Dictionary<string, AgentTool> _tools = new Dictionary<string, AgentTool>(StringComparer.Ordinal);

        public AgentToolbox(DataContext context, AgentToolOptions options = null) : this(context, options, nested: false) { }

        private AgentToolbox(DataContext context, AgentToolOptions options, bool nested)
        {
            _nested = nested;
            _ctx = context ?? throw new ArgumentNullException(nameof(context));
            Options = options ?? new AgentToolOptions();
            RegisterBuiltIns();
        }

        public AgentToolOptions Options { get; }

        /// <summary>The tools this toolbox exposes under its options (mutation tools only when allowed).</summary>
        public IReadOnlyList<AgentTool> Tools { get { lock (_tools) return _tools.Values.Where(Allowed).OrderBy(t => t.Name, StringComparer.Ordinal).ToList(); } }

        /// <summary>All tool definitions as a JSON array (for LLM tool lists).</summary>
        public JsonNode ToolSchemas() => JsonNode.Array(Tools.Select(t =>
        {
            var j = JsonNode.Parse(t.ToJson().ToJson());
            if (!WorkspaceTools.Contains(t.Name) && !_nested)
                j["input_schema"]["properties"].Set("workspace", Schemas.Str("Run in this workspace instead of the main data (see list_workspaces)"));
            return j;
        }));

        private static readonly HashSet<string> WorkspaceTools = new HashSet<string>(StringComparer.Ordinal)
            { "list_workspaces", "create_workspace", "compare_workspaces", "merge_workspace", "checkpoint_workspace", "rollback_workspace", "remove_workspace" };

        private readonly bool _nested;
        private readonly Dictionary<string, AgentToolbox> _byWorkspace = new Dictionary<string, AgentToolbox>(StringComparer.Ordinal);


        private AgentToolbox ForWorkspace(string name)
        {
            if (_nested) throw new AgentToolException("invalid_arguments", "Already inside a workspace.");
            var ws = _ctx.Workspaces.TryGet(name, out var w) ? w : throw new AgentToolException("not_found", $"No workspace named '{name}'.");
            lock (_byWorkspace)
            {
                if (!_byWorkspace.TryGetValue(name, out var tb) || tb._ctx != ws.Context) _byWorkspace[name] = tb = new AgentToolbox(ws.Context, Options, nested: true);
                return tb;
            }
        }

        /// <summary>Adds an application tool next to the built-in ones.</summary>
        public void Register(AgentTool tool)
        {
            if (tool == null) throw new ArgumentNullException(nameof(tool));
            lock (_tools)
            {
                if (_tools.ContainsKey(tool.Name)) throw new InvalidOperationException($"A tool named '{tool.Name}' already exists.");
                _tools[tool.Name] = tool;
            }
        }

        private bool Allowed(AgentTool t) => t.Effect == ToolEffect.Read
            || (t.Effect == ToolEffect.Interact && Options.AllowInteraction)
            || (t.Effect == ToolEffect.Mutate && Options.AllowMutation);

        /// <summary>Runs a tool. Throws <see cref="AgentToolException"/> for unknown or disallowed tools and bad arguments.</summary>
        public JsonNode Invoke(string tool, JsonNode arguments = null)
        {
            AgentTool t;
            lock (_tools) _tools.TryGetValue(tool ?? "", out t);
            if (t == null) throw new AgentToolException("unknown_tool", $"No tool named '{tool}'.");
            if (!Allowed(t)) throw new AgentToolException("not_permitted", $"Tool '{tool}' {(t.Effect == ToolEffect.Mutate ? "changes datasets" : "changes shared state")} and is not permitted for this agent.");
            arguments ??= JsonNode.Object();
            if (arguments.Kind != JsonKind.Object) throw new AgentToolException("invalid_arguments", "Arguments must be a JSON object.");
            if (arguments.Has("workspace") && !WorkspaceTools.Contains(t.Name))
            {
                // The same tool, in a workspace: never touches the main data (SPEC §11.2).
                var rest = JsonNode.Object();
                foreach (var m in arguments.Members) if (m.Key != "workspace") rest.Set(m.Key, m.Value);
                return ForWorkspace(arguments["workspace"].AsString()).Invoke(tool, rest);
            }
            try { return t.Handler(arguments); }
            catch (AgentToolException) { throw; }
            catch (KeyNotFoundException ex) { throw new AgentToolException("invalid_arguments", ex.Message, ex); }
            catch (FormatException ex) { throw new AgentToolException("invalid_arguments", ex.Message, ex); }
            catch (ArgumentException ex) { throw new AgentToolException("invalid_arguments", ex.Message, ex); }
            catch (ResourceNotFoundException ex) { throw new AgentToolException("not_found", ex.Message, ex); }
            catch (QueryValidationException ex) { throw new AgentToolException("invalid_query", ex.Message, ex); }
            catch (Security.AccessDeniedException ex) { throw new AgentToolException("access_denied", ex.Message, ex); }
            catch (DataCoreException ex) { throw new AgentToolException(ex.Code ?? "error", ex.Message, ex); }
            catch (InvalidOperationException ex) { throw new AgentToolException("invalid_operation", ex.Message, ex); }
        }

        /// <summary>
        /// Runs a tool from JSON text and never throws for tool errors: the reply is
        /// <c>{"ok":true,"result":…}</c> or <c>{"ok":false,"error":{"code":…,"message":…}}</c>.
        /// </summary>
        public string InvokeJson(string tool, string argumentsJson)
        {
            try
            {
                var args = string.IsNullOrWhiteSpace(argumentsJson) ? JsonNode.Object() : JsonNode.Parse(argumentsJson);
                return JsonNode.Object().Set("ok", true).Set("result", Invoke(tool, args)).ToJson();
            }
            catch (FormatException ex) { return Error("invalid_arguments", ex.Message); }
            catch (AgentToolException ex) { return Error(ex.ToolCode, ex.Message); }
            catch (OverflowException ex) { return Error("invalid_arguments", ex.Message); }
            catch (Exception ex) { return Error("internal_error", ex.Message); }   // never throws to the transport
        }

        private static string Error(string code, string message)
            => JsonNode.Object().Set("ok", false).Set("error", JsonNode.Object().Set("code", code).Set("message", message)).ToJson();

        // ── Built-in tools ─────────────────────────────────────────

        private void Add(string name, string category, ToolEffect effect, string description, JsonNode schema, Func<JsonNode, JsonNode> handler)
            => _tools[name] = new AgentTool(name, category, effect, description, schema, handler);

        private void RegisterBuiltIns()
        {
            // Discovery
            Add("list_datasets", "discovery", ToolEffect.Read, "Lists datasets with kind, size, version and description.",
                Schemas.Obj(), _ => JsonNode.Array(_ctx.Datasets.All.Where(d => !AroAro.DataCore.Model.DatasetNames.IsInternal(d.Name)).Select(DatasetSummary)));
            Add("search_catalog", "discovery", ToolEffect.Read,
                "Searches datasets, views, queries, operators, parameters and selections by text, kind, tag, field semantic type or field role.",
                Schemas.Obj(("text", Schemas.Str("Words matched against names, descriptions, tags and fields")),
                    ("kind", Schemas.Str("dataset | view | query | operator | parameter | selection | connector")),
                    ("tag", Schemas.Str()), ("semantic_type", Schemas.Str("e.g. temperature")), ("field_role", Schemas.Str("e.g. event_time"))),
                a => JsonNode.Array(_ctx.Catalog.Search(new CatalogQuery
                {
                    Text = a.GetString("text"), Kind = a.GetString("kind"), Tag = a.GetString("tag"),
                    SemanticType = a.GetString("semantic_type"), FieldRole = a.GetString("field_role")
                }).Select(e => JsonNode.Object().Set("kind", e.Kind).Set("name", e.Name).SetIf("description", e.Description)
                    .Set("tags", JsonNode.Array(e.Tags.Select(JsonNode.From))))));
            Add("list_views", "discovery", ToolEffect.Read, "Lists live views with state, version, size and dependencies.",
                Schemas.Obj(), _ => JsonNode.Array(_ctx.Views.All.Select(v => JsonNode.Object().Set("name", v.Name).Set("state", v.State.ToString())
                    .Set("output_version", v.OutputVersion).Set("stale", v.IsStale).Set("rows", (long)(v.Computation.Result?.Count ?? 0))
                    .Set("dependencies", JsonNode.Array(v.Dependencies.Select(JsonNode.From))).Set("definition", v.Definition.ToJson()))));

            // Understanding
            Add("get_schema", "understanding", ToolEffect.Read, "Schema of a dataset (graphs: node and edge schemas) or view, with roles, units, semantic types and keys.",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str("Dataset or view name"))), a => SchemaOf(a.Required("name").AsString()));
            Add("get_profile", "understanding", ToolEffect.Read,
                "Profile of a dataset (or view): per field count, missing, distinct, and by kind distribution/quantiles/outliers, top values, text patterns, time range/frequency/gaps, spatial bounds/CRS/coverage; graph degree and connectivity. 'sample' gives estimates (flagged).",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str()), ("fields", Schemas.Arr(Schemas.Str())), ("sample", Schemas.Int("Profile a sample of this many rows"))), a =>
                {
                    var name = a.Required("name").AsString();
                    if (!_ctx.Datasets.Contains(name)) return Profile(a);   // views: the basic profile
                    var p = _ctx.Profiles.Get(name, new Quality.ProfileOptions { SampleSize = a.Has("sample") ? (int?)a.GetInt64("sample") : null });
                    var json = p.ToJson();
                    if (a.Has("fields"))
                    {
                        var only = new HashSet<string>(a["fields"].Items.Select(i => i.AsString()), StringComparer.Ordinal);
                        json.Set("fields", JsonNode.Array(p.Fields.Where(f => only.Contains(f.Name)).Select(f => f.ToJson())));
                    }
                    return json;
                });
            Add("validate_data", "understanding", ToolEffect.Interact, "Runs data validation (schema constraints, registered rules, unit/CRS consistency) and writes issues to a queryable table.",
                Schemas.Obj(("dataset", Schemas.Str("One dataset, or all")), ("report", Schemas.Str("Table for the issues (default _validation)"))), a =>
                {
                    var r = _ctx.Validation.Run(a.GetString("dataset"), a.GetString("report", Quality.ValidationService.DefaultReport));
                    return JsonNode.Object().Set("valid", r.IsValid).Set("issues", (long)r.Issues.Count).Set("report", r.Dataset)
                        .Set("sample", JsonNode.Array(r.Issues.Take(20).Select(i => JsonNode.From(i.ToString()))));
                });
            Add("get_relationships", "understanding", ToolEffect.Read, "Foreign keys from and to a dataset, entity mappings, and graph structure.",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str())), a => Relationships(a.Required("name").AsString()));

            // Query
            var planArgs = Schemas.Obj(("plan", Schemas.Any("Query IR (JSON plan, see PlanNode)")), ("sql", Schemas.Str("SQL text instead of a plan (DataCore's SQL subset, compiled to the same IR)")),
                ("parameters", Schemas.Any("Parameter values by name")));
            Add("validate_query", "query", ToolEffect.Read, "Checks a query plan and returns its result schema, or the error and where it is.",
                planArgs, a =>
                {
                    try { return JsonNode.Object().Set("valid", true).Set("schema", _ctx.Queries.Validate(Plan(a), Params(a)).ToJson()); }
                    catch (QueryValidationException ex) { return JsonNode.Object().Set("valid", false).Set("error", ex.Message).SetIf("path", ex.Path); }
                });
            Add("explain_query", "query", ToolEffect.Read, "The physical plan the engine would run, with pushdown decisions.",
                planArgs, a => JsonNode.Object().Set("plan", _ctx.Queries.Explain(Plan(a), Params(a))));
            Add("execute_query", "query", ToolEffect.Read, "Runs a query and returns its rows (at most max_rows), schema and the dataset versions read.",
                Schemas.Obj(("plan", Schemas.Any()), ("sql", Schemas.Str()), ("parameters", Schemas.Any()), ("max_rows", Schemas.Int())),
                a => ResultJson(RunQuery(a), Rows(a)));

            // Computation
            Add("list_operators", "computation", ToolEffect.Read, "Lists operators (name, domain, description).",
                Schemas.Obj(("domain", Schemas.Str("data-processing | statistics | graph | …"))),
                a => JsonNode.Array(_ctx.Operators.List(a.GetString("domain")).Select(o => JsonNode.Object().Set("name", o.Name)
                    .Set("domain", o.Domain).SetIf("description", o.Description))));
            Add("describe_operator", "computation", ToolEffect.Read, "Full descriptor: inputs, outputs, parameters, cost, backends, determinism, side effects.",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str())), a => _ctx.Operators[a.Required("name").AsString()].Descriptor.ToJson());
            Add("run_operator", "computation", ToolEffect.Interact,
                "Runs an operator. Inputs map port names to a dataset/view name or a query plan. Waits by default and returns the outputs; with wait=false returns the job id.",
                Schemas.Obj(new[] { "operator" }, ("operator", Schemas.Str()), ("inputs", Schemas.Any("{port: dataset name | plan}")), ("parameters", Schemas.Any()),
                    ("wait", Schemas.Bool()), ("timeout_ms", Schemas.Int()), ("seed", Schemas.Int()), ("max_rows", Schemas.Int())), RunOperator);
            Add("job_status", "monitoring", ToolEffect.Read, "Status, progress, error and (when finished) outputs of a job.",
                Schemas.Obj(new[] { "job_id" }, ("job_id", Schemas.Str()), ("max_rows", Schemas.Int())), a => JobJson(_ctx.Jobs.Get(a.Required("job_id").AsString()), Rows(a)));
            Add("list_jobs", "monitoring", ToolEffect.Read, "Recent jobs, newest first.",
                Schemas.Obj(), _ => JsonNode.Array(_ctx.Jobs.All.Select(j => JobJson(j, 0))));
            Add("cancel_job", "monitoring", ToolEffect.Interact, "Cancels a running job.",
                Schemas.Obj(new[] { "job_id" }, ("job_id", Schemas.Str())), a => { var j = _ctx.Jobs.Get(a.Required("job_id").AsString()); j.Cancel(); return JobJson(j, 0); });

            // Interaction
            Add("get_parameters", "interaction", ToolEffect.Read, "Current value, type, version and constraints of parameters (all, or one by name).",
                Schemas.Obj(("name", Schemas.Str())), a => a.Has("name") ? _ctx.Parameters[a.Required("name").AsString()].ToJson() : JsonNode.Array(_ctx.Parameters.All.Select(p => p.ToJson())));
            Add("set_parameter", "interaction", ToolEffect.Interact, "Sets a parameter; views that use it update.",
                Schemas.Obj(new[] { "name", "value" }, ("name", Schemas.Str()), ("value", Schemas.Any())), a =>
                {
                    var p = _ctx.Parameters[a.Required("name").AsString()];
                    p.Set(DataValues.FromJson(a.Required("value"), p.Type, _ctx.Types), Options.Source);
                    return p.ToJson();
                });
            Add("get_selection", "interaction", ToolEffect.Read, "State of a selection (all, or one by name).",
                Schemas.Obj(("name", Schemas.Str())), a => a.Has("name") ? SelectionJson(_ctx.Selections[a.Required("name").AsString()]) : JsonNode.Array(_ctx.Selections.All.Select(SelectionJson)));
            Add("set_selection", "interaction", ToolEffect.Interact,
                "Changes a shared selection; views and scene bindings that follow it update. Give ids, or nodes/edges (graph), or a full state, or clear=true.",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str()), ("ids", Schemas.Arr(Schemas.Any())), ("nodes", Schemas.Arr(Schemas.Any())), ("edges", Schemas.Arr(Schemas.Any())),
                    ("state", Schemas.Any("A selection state as returned by get_selection")), ("clear", Schemas.Bool())), SetSelection);

            // Mutation
            Add("create_dataset", "mutation", ToolEffect.Mutate, "Creates a table from a schema (JSON, as returned by get_schema), or a graph with kind=graph.",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str()), ("kind", Schemas.Str("table | graph")), ("schema", Schemas.Any()), ("node_schema", Schemas.Any()),
                    ("edge_schema", Schemas.Any()), ("description", Schemas.Str())), CreateDataset);
            Add("insert_rows", "mutation", ToolEffect.Mutate, "Inserts rows (objects keyed by field name) into a table, atomically.",
                Schemas.Obj(new[] { "dataset", "rows" }, ("dataset", Schemas.Str()), ("rows", Schemas.Arr(Schemas.Any())), ("upsert", Schemas.Bool())), a =>
                {
                    var t = _ctx.Datasets.GetTable(a.Required("dataset").AsString());
                    var rows = a.Required("rows").Items.Select(r => Record(t.Schema, r)).ToList();
                    var written = a.GetBoolean("upsert") ? t.UpsertMany(rows) : t.InsertMany(rows);
                    return JsonNode.Object().Set("written", (long)written.Count).Set("version", t.Version);
                });
            Add("update_rows", "mutation", ToolEffect.Mutate, "Changes fields of rows identified by key, atomically: updates=[{key, changes}].",
                Schemas.Obj(new[] { "dataset", "updates" }, ("dataset", Schemas.Str()), ("updates", Schemas.Arr(Schemas.Any()))), a =>
                {
                    var t = _ctx.Datasets.GetTable(a.Required("dataset").AsString());
                    var patches = a.Required("updates").Items.Select(u => (Key(t, u.Required("key")), (IDictionary<string, object>)Record(t.Schema, u.Required("changes")))).ToList();
                    var written = t.PatchMany(patches);
                    return JsonNode.Object().Set("updated", (long)written.Count).Set("version", t.Version);
                });
            Add("delete_rows", "mutation", ToolEffect.Mutate, "Deletes rows by key (a value, or an array for composite keys), atomically.",
                Schemas.Obj(new[] { "dataset", "keys" }, ("dataset", Schemas.Str()), ("keys", Schemas.Arr(Schemas.Any()))), a =>
                {
                    var t = _ctx.Datasets.GetTable(a.Required("dataset").AsString());
                    var keys = new HashSet<RowKey>(a.Required("keys").Items.Select(k => RowKeyOf(t, k)));
                    int n = t.DeleteWhere(r => keys.Contains(r.Key));
                    return JsonNode.Object().Set("deleted", (long)n).Set("version", t.Version);
                });

            if (!_nested) RegisterWorkspaceTools();
            RegisterProvenanceTools();

            // Artifacts
            Add("materialize", "artifacts", ToolEffect.Mutate, "Saves a query result, or an operator job's output, as a new table.",
                Schemas.Obj(new[] { "dataset" }, ("dataset", Schemas.Str("Name of the new table")), ("plan", Schemas.Any()), ("job_id", Schemas.Str()), ("output", Schemas.Str("Job output port")),
                    ("description", Schemas.Str())), Materialize);
            Add("export_result", "artifacts", ToolEffect.Read, "Runs a query and returns all rows as CSV or JSON text.",
                Schemas.Obj(("plan", Schemas.Any()), ("sql", Schemas.Str()), ("parameters", Schemas.Any()), ("format", Schemas.Str("csv | json"))), a =>
                {
                    var r = RunQuery(a);
                    foreach (var ds in r.DatasetVersions.Keys) _ctx.Security.Demand(Security.DataAction.Export, "dataset", ds, audit: true);   // controlled export (SPEC §19)
                    string format = a.GetString("format", "csv");
                    return JsonNode.Object().Set("format", format).Set("rows", (long)r.Count).Set("content", format == "json" ? r.ToJson().ToJson() : Csv(r));
                });
        }

        private void RegisterWorkspaceTools()
        {
            Add("list_workspaces", "workspace", ToolEffect.Read, "Lists workspaces with their base, datasets, base versions and checkpoints.",
                Schemas.Obj(), _ => JsonNode.Array(_ctx.Workspaces.All.Select(w => JsonNode.Object().Set("name", w.Name).Set("base", w.Parent?.Name ?? "(main)")
                    .Set("datasets", JsonNode.Array(w.Context.Datasets.All.Select(d => JsonNode.From(d.Name))))
                    .Set("base_versions", VersionsJson(w.BaseVersions))
                    .Set("checkpoints", JsonNode.Array(w.Checkpoints.Select(c => JsonNode.From(c.Name)))))));
            Add("create_workspace", "workspace", ToolEffect.Interact,
                "Creates a workspace: a fork of the main data (or of another workspace) that changes independently. Cheap: data is shared until changed.",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str()), ("from", Schemas.Str("Workspace to fork; default the main data")),
                    ("datasets", Schemas.Arr(Schemas.Str(), "Fork only these datasets")), ("empty", Schemas.Bool("Start empty"))), a =>
                {
                    var name = a.Required("name").AsString();
                    var w = a.GetBoolean("empty") ? _ctx.Workspaces.Create(name)
                        : _ctx.Workspaces.Fork(name, a.Has("from") ? _ctx.Workspaces[a.Required("from").AsString()] : null, a["datasets"]?.Items.Select(i => i.AsString()));
                    return JsonNode.Object().Set("name", w.Name).Set("datasets", JsonNode.Array(w.Context.Datasets.All.Select(d => JsonNode.From(d.Name))));
                });
            Add("compare_workspaces", "workspace", ToolEffect.Read, "Differences between two workspaces (omit one for the main data), per dataset, record and field.",
                Schemas.Obj(("a", Schemas.Str()), ("b", Schemas.Str()), ("max_records", Schemas.Int())), a =>
                {
                    Workspaces.Workspace W(string k) => a.Has(k) ? _ctx.Workspaces[a.Required(k).AsString()] : null;
                    return DiffJson(_ctx.Workspaces.Compare(W("a"), W("b")), (int)a.GetInt64("max_records", 50));
                });
            Add("checkpoint_workspace", "workspace", ToolEffect.Interact, "Saves a named checkpoint of a workspace.",
                Schemas.Obj(new[] { "name", "checkpoint" }, ("name", Schemas.Str()), ("checkpoint", Schemas.Str()), ("note", Schemas.Str())), a =>
                {
                    var cp = _ctx.Workspaces[a.Required("name").AsString()].Checkpoint(a.Required("checkpoint").AsString(), a.GetString("note"));
                    return JsonNode.Object().Set("checkpoint", cp.Name).Set("versions", VersionsJson(cp.Versions));
                });
            Add("rollback_workspace", "workspace", ToolEffect.Interact, "Returns a workspace to a checkpoint.",
                Schemas.Obj(new[] { "name", "checkpoint" }, ("name", Schemas.Str()), ("checkpoint", Schemas.Str())), a =>
                {
                    _ctx.Workspaces[a.Required("name").AsString()].Rollback(a.Required("checkpoint").AsString());
                    return JsonNode.Object().Set("rolled_back", true);
                });
            Add("merge_workspace", "workspace", ToolEffect.Mutate,
                "Merges a workspace into its base (three-way, field by field). Conflicts: policy fail (default: nothing applied, conflicts listed), prefer_source or prefer_target.",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str()), ("policy", Schemas.Str("fail | prefer_source | prefer_target"))), a =>
                {
                    var policy = a.GetString("policy", "fail") switch
                    {
                        "prefer_source" => Workspaces.ConflictPolicy.PreferSource,
                        "prefer_target" => Workspaces.ConflictPolicy.PreferTarget,
                        "fail" => Workspaces.ConflictPolicy.Fail,
                        var other => throw new AgentToolException("invalid_arguments", $"Unknown policy '{other}'.")
                    };
                    var r = _ctx.Workspaces[a.Required("name").AsString()].MergeIntoBase(new Workspaces.MergeOptions { Policy = policy });
                    return JsonNode.Object().Set("applied", r.Applied).Set("changes", r.Diff.Summary)
                        .Set("conflicts", JsonNode.Array(r.Conflicts.Select(c => JsonNode.Object().Set("kind", c.Kind.ToString()).Set("dataset", c.Dataset)
                            .SetIf("key", c.Key?.ToString()).SetIf("field", c.Field).Set("resolved", c.Resolved).Set("description", c.ToString()))));
                });
            Add("remove_workspace", "workspace", ToolEffect.Mutate, "Removes a workspace (the main data is not affected).",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str())), a => JsonNode.Object().Set("removed", _ctx.Workspaces.Remove(a.Required("name").AsString())));
        }

        private void RegisterProvenanceTools()
        {
            Add("get_lineage", "provenance", ToolEffect.Read, "How a dataset was produced: sources and versions, query or operator, parameters, seed; whether it can be reproduced; upstream and downstream datasets.",
                Schemas.Obj(new[] { "dataset" }, ("dataset", Schemas.Str())), a =>
                {
                    var name = a.Required("dataset").AsString();
                    var latest = _ctx.Lineage.Latest(name);
                    var o = JsonNode.Object().Set("dataset", name)
                        .Set("upstream", JsonNode.Array(_ctx.Lineage.Upstream(name).Select(JsonNode.From)))
                        .Set("downstream", JsonNode.Array(_ctx.Lineage.Downstream(name).Select(JsonNode.From)));
                    if (latest == null) return o.Set("lineage", JsonNode.Null).Set("note", "No recorded computation produced this dataset (source data).");
                    var check = _ctx.Lineage.Check(latest);
                    return o.Set("lineage", latest.ToJson()).Set("reproducible", check.IsReproducible).Set("reasons", JsonNode.Array(check.Reasons.Select(JsonNode.From)));
                });
            Add("get_versions", "provenance", ToolEffect.Read, "Current version of a dataset, its pinned versions and the recorded versions produced by computations.",
                Schemas.Obj(new[] { "dataset" }, ("dataset", Schemas.Str())), a =>
                {
                    var d = _ctx.Datasets[a.Required("dataset").AsString()];
                    return JsonNode.Object().Set("dataset", d.Name).Set("version", d.Version)
                        .Set("pinned", JsonNode.Array(_ctx.Versions.Pins.Where(p => p.Dataset == d.Name).Select(p => JsonNode.Object().Set("version", p.Version).Set("query_as", p.SourceName).SetIf("reason", p.Reason))))
                        .Set("produced", JsonNode.Array(_ctx.Lineage.For(d.Name).Select(r => JsonNode.Object().Set("version", r.OutputVersion ?? -1).Set("by", r.Operator ?? r.Kind).Set("at", r.StartedAt.ToString("o")))));
                });
            Add("pin_version", "provenance", ToolEffect.Interact, "Keeps the current version of a dataset so results depending on it stay reproducible; it can be queried as name@vN.",
                Schemas.Obj(new[] { "dataset" }, ("dataset", Schemas.Str()), ("reason", Schemas.Str())), a =>
                {
                    var p = _ctx.Versions.Pin(a.Required("dataset").AsString(), a.GetString("reason"));
                    return JsonNode.Object().Set("dataset", p.Dataset).Set("version", p.Version).Set("query_as", p.SourceName);
                });
            Add("execution_history", "provenance", ToolEffect.Read, "Recent computations (operator runs and materializations), newest first.",
                Schemas.Obj(("limit", Schemas.Int())), a => JsonNode.Array(_ctx.Lineage.History.Take((int)Math.Max(1, Math.Min(a.GetInt64("limit", 50), 500))).Select(r => r.ToJson())));
            Add("save_artifact", "artifacts", ToolEffect.Interact, "Keeps a result: text content (e.g. a report or export) or a reference to a dataset version.",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str()), ("content", Schemas.Str()), ("dataset", Schemas.Str()), ("media_type", Schemas.Str()),
                    ("kind", Schemas.Str("export | report | file | model")), ("description", Schemas.Str())), a =>
                {
                    var name = a.Required("name").AsString();
                    Provenance.DataArtifact art;
                    if (a.Has("dataset")) art = _ctx.Artifacts.SaveDataset(name, a.Required("dataset").AsString(), a.GetString("description"));
                    else
                    {
                        var kind = Enum.TryParse<Provenance.ArtifactKind>(a.GetString("kind", "export"), true, out var k) && k != Provenance.ArtifactKind.Dataset ? k
                            : throw new AgentToolException("invalid_arguments", "kind must be export, report, file or model.");
                        art = _ctx.Artifacts.SaveText(name, a.Required("content").AsString(), a.GetString("media_type", "text/plain"), kind, a.GetString("description"));
                    }
                    return ArtifactJson(art, withContent: false);
                });
            Add("list_artifacts", "artifacts", ToolEffect.Read, "Saved artifacts.",
                Schemas.Obj(), _ => JsonNode.Array(_ctx.Artifacts.All.Select(x => ArtifactJson(x, withContent: false))));
            Add("get_artifact", "artifacts", ToolEffect.Read, "An artifact with its text content.",
                Schemas.Obj(new[] { "name" }, ("name", Schemas.Str())), a => ArtifactJson(_ctx.Artifacts[a.Required("name").AsString()], withContent: true));
        }

        private static JsonNode ArtifactJson(Provenance.DataArtifact x, bool withContent)
        {
            var o = JsonNode.Object().Set("name", x.Name).Set("kind", x.Kind.ToString().ToLowerInvariant()).Set("media_type", x.MediaType)
                .SetIf("description", x.Description).SetIf("dataset", x.Dataset).SetIf("lineage_id", x.LineageId).Set("created", x.Created.ToString("o"));
            if (x.DatasetVersion.HasValue) o.Set("dataset_version", x.DatasetVersion.Value);
            if (withContent && x.Content != null) o.Set("content", x.MediaType.StartsWith("text/") || x.MediaType.Contains("json") || x.MediaType.Contains("csv") ? x.Text : Convert.ToBase64String(x.Content));
            return o;
        }

        private JsonNode DiffJson(Workspaces.WorkspaceDiff d, int maxRecords)
            => JsonNode.Object().Set("summary", d.Summary).Set("datasets", JsonNode.Array(d.Datasets.Select(x => JsonNode.Object().Set("name", x.Name)
                .Set("added", x.Added).Set("removed", x.Removed).Set("schema_changed", x.SchemaChanged)
                .Set("inserted", (long)x.Inserted).Set("updated", (long)x.Updated).Set("deleted", (long)x.Deleted)
                .Set("records", JsonNode.Array(x.Records.Take(maxRecords).Select(r => JsonNode.Object().Set("key", r.Key.ToString())
                    .Set("change", r.IsInsert ? "insert" : r.IsDelete ? "delete" : "update")
                    .Set("fields", JsonNode.Array(r.Fields.Select(f => JsonNode.Object().Set("field", f.Field)
                        .Set("before", Provenance.LineageStore.ValueJson(f.Before)).Set("after", Provenance.LineageStore.ValueJson(f.After)))))))))));

        // ── Handlers ───────────────────────────────────────────────

        private static JsonNode DatasetSummary(Dataset d)
        {
            var o = JsonNode.Object().Set("name", d.Name).Set("kind", d.Kind.ToString().ToLowerInvariant()).Set("version", d.Version).SetIf("description", d.Description);
            if (d is DataTable t) o.Set("rows", (long)t.Count);
            if (d is DataGraph g) o.Set("nodes", (long)g.NodeCount).Set("edges", (long)g.EdgeCount);
            return o;
        }

        private JsonNode SchemaOf(string name)
        {
            if (_ctx.Datasets.TryGet(name, out var d))
            {
                if (d is DataTable t) return JsonNode.Object().Set("kind", "table").Set("schema", t.Schema.ToJson(_ctx.Types));
                var g = (DataGraph)d;
                return JsonNode.Object().Set("kind", "graph").Set("node_schema", g.NodeSchema.ToJson(_ctx.Types)).Set("edge_schema", g.EdgeSchema.ToJson(_ctx.Types));
            }
            if (_ctx.Views.TryGet(name, out var v)) return JsonNode.Object().Set("kind", "view").Set("schema", _ctx.Queries.Validate(v.Definition).ToJson(_ctx.Types));
            throw new ResourceNotFoundException("dataset or view", name);
        }

        private JsonNode Profile(JsonNode a)
        {
            string name = a.Required("name").AsString();
            var r = _ctx.Queries.Execute(AroAro.DataCore.Plan.Query.From(name).Plan);
            var only = a.Has("fields") ? new HashSet<string>(a["fields"].Items.Select(i => i.AsString()), StringComparer.Ordinal) : null;
            var fields = JsonNode.Array();
            for (int i = 0; i < r.Schema.Fields.Count; i++)
            {
                var f = r.Schema.Fields[i];
                if (only != null && !only.Contains(f.Name)) continue;
                var values = r.Rows.Select(row => row[i]).ToList();
                var present = values.Where(v => v != null).ToList();
                var o = JsonNode.Object().Set("name", f.Name).Set("type", f.Type.ToString()).Set("count", (long)values.Count)
                    .Set("missing", (long)(values.Count - present.Count)).Set("distinct", (long)present.Distinct(ValueEqualityComparer.Instance).Count());
                if (present.Count > 0 && f.Type.IsOrderable)
                {
                    var cmp = Comparer<object>.Create(DataValues.Compare);
                    var sorted = present.OrderBy(x => x, cmp).ToList();
                    o.Set("min", DataValues.ToJson(sorted[0], f.Type, _ctx.Types)).Set("max", DataValues.ToJson(sorted[sorted.Count - 1], f.Type, _ctx.Types));
                }
                if (present.Count > 0 && f.Type.IsNumeric) o.Set("mean", JsonNode.From(present.Average(TypeRules.ToDouble)));
                if (f.SemanticType != null) o.Set("semantic_type", f.SemanticType);
                if (f.Unit != null) o.Set("unit", f.Unit);
                fields.Add(o);
            }
            return JsonNode.Object().Set("name", name).Set("rows", (long)r.Count).Set("fields", fields);
        }

        private JsonNode Relationships(string name)
        {
            var d = _ctx.Datasets[name];
            var outgoing = JsonNode.Array();
            var incoming = JsonNode.Array();
            if (d is DataTable t)
                foreach (var fk in t.Schema.ForeignKeys) outgoing.Add(fk.ToJson());
            foreach (var other in _ctx.Datasets.All.OfType<DataTable>().Where(o => o.Name != name))
                foreach (var fk in other.Schema.ForeignKeys.Where(fk => fk.ReferencedDataset == name))
                    incoming.Add(fk.ToJson().Set("from", other.Name));
            var entities = JsonNode.Array(_ctx.Identity.Mappings.Where(m => m.Dataset == name)
                .Select(m => JsonNode.Object().Set("entity_type", m.EntityType).Set("field", m.Field)));
            var shared = JsonNode.Array(_ctx.Identity.Mappings.Where(m => m.Dataset != name && _ctx.Identity.Mappings.Any(x => x.Dataset == name && x.EntityType == m.EntityType))
                .Select(m => JsonNode.Object().Set("dataset", m.Dataset).Set("entity_type", m.EntityType).Set("field", m.Field)));
            var o = JsonNode.Object().Set("name", name).Set("references", outgoing).Set("referenced_by", incoming).Set("entities", entities).Set("same_entities_in", shared);
            if (d is DataGraph g) o.Set("graph", JsonNode.Object().Set("nodes", (long)g.NodeCount).Set("edges", (long)g.EdgeCount)
                .Set("edge_types", JsonNode.Array(g.Edges.Select(e => e["type"] as string).Where(s => s != null).Distinct().OrderBy(s => s, StringComparer.Ordinal).Select(JsonNode.From))));
            return o;
        }

        /// <summary>Query options carrying this agent's remote-execution permission.</summary>
        private QueryOptions QueryOptions() => new QueryOptions { AllowRemoteExecution = Options.AllowRemoteExecution };

        /// <summary>Runs a plan or SQL, refusing operators for agents without interaction rights (they run computations).</summary>
        private QueryResult RunQuery(JsonNode a)
        {
            if (a.Has("sql")) return _ctx.Queries.ExecuteSql(a.Required("sql").AsString(), Params(a), QueryOptions());
            return _ctx.Queries.Execute(CheckedPlan(Plan(a)), Params(a), QueryOptions());
        }

        private PlanNode CheckedPlan(PlanNode plan)
        {
            if (!Options.AllowInteraction && Contains<ComputeNode>(plan))
                throw new AgentToolException("not_permitted", "The plan runs an operator ('compute' node); this agent may not run computations.");
            return plan;
        }

        private static bool Contains<T>(PlanNode p) where T : PlanNode => p is T || p.Inputs.Any(Contains<T>);

        private static PlanNode Plan(JsonNode a)
        {
            var p = a["plan"] ?? throw new AgentToolException("invalid_arguments", "Give a 'plan' (query IR) or 'sql'.");
            return p.Kind == JsonKind.String ? PlanNode.Parse(p.AsString()) : PlanNode.FromJson(p);
        }

        private ParameterValues Params(JsonNode a)
        {
            if (!a.Has("parameters")) return null;
            var pv = new ParameterValues();
            foreach (var m in a["parameters"].Members) pv.Set(m.Key, Untyped(m.Value));
            return pv;
        }

        /// <summary>A JSON value without a declared type: numbers become long/decimal, arrays lists.</summary>
        internal static object Untyped(JsonNode v)
        {
            switch (v.Kind)
            {
                case JsonKind.Null: return null;
                case JsonKind.Boolean: return v.AsBoolean();
                case JsonKind.String: return v.AsString();
                case JsonKind.Number:
                    return long.TryParse(v.NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : (object)v.AsDecimal();
                case JsonKind.Array: return v.Items.Select(Untyped).ToList().AsReadOnly();
                default: throw new AgentToolException("invalid_arguments", "Objects are not values.");
            }
        }

        private int Rows(JsonNode a) => (int)Math.Max(0, Math.Min(a.GetInt64("max_rows", Options.MaxRows), Options.MaxRows));

        private JsonNode ResultJson(QueryResult r, int max)
        {
            var rows = JsonNode.Array();
            foreach (var row in r.Rows.Take(max)) rows.Add(RowJson(r.Schema, row));
            return JsonNode.Object().Set("schema", r.Schema.ToJson(_ctx.Types)).Set("rows", rows).Set("row_count", (long)r.Count).Set("truncated", r.Count > max)
                .Set("dataset_versions", VersionsJson(r.DatasetVersions));
        }

        private static JsonNode VersionsJson(IReadOnlyDictionary<string, long> v)
        {
            var o = JsonNode.Object();
            foreach (var kv in v.OrderBy(k => k.Key, StringComparer.Ordinal)) o.Set(kv.Key, kv.Value);
            return o;
        }

        private JsonNode RowJson(Schema s, object[] row)
        {
            var o = JsonNode.Object();
            for (int i = 0; i < s.Fields.Count; i++) o.Set(s.Fields[i].Name, DataValues.ToJson(row[i], s.Fields[i].Type, _ctx.Types));
            return o;
        }

        private JsonNode RunOperator(JsonNode a)
        {
            var name = a.Required("operator").AsString();
            var op = _ctx.Operators[name];
            var inputs = new Dictionary<string, OperatorInput>(StringComparer.Ordinal);
            if (a.Has("inputs"))
                foreach (var m in a["inputs"].Members)
                    inputs[m.Key] = m.Value.Kind == JsonKind.String ? OperatorInput.FromDataset(m.Value.AsString()) : OperatorInput.FromQuery(PlanNode.FromJson(m.Value));
            var parameters = new Dictionary<string, object>(StringComparer.Ordinal);
            if (a.Has("parameters"))
                foreach (var m in a["parameters"].Members)
                {
                    var decl = op.Descriptor.Parameters.FirstOrDefault(p => p.Name == m.Key);
                    parameters[m.Key] = decl != null && m.Value.Kind != JsonKind.Null ? DataValues.FromJson(m.Value, decl.Type, _ctx.Types) : Untyped(m.Value);
                }
            var options = new ExecutionOptions { AllowRemoteExecution = Options.AllowRemoteExecution };
            if (a.Has("timeout_ms"))
            {
                long ms = a.GetInt64("timeout_ms");
                if (ms <= 0 || ms > (long)TimeSpan.FromDays(1).TotalMilliseconds) throw new AgentToolException("invalid_arguments", "timeout_ms must be between 1 and 86400000.");
                options.Timeout = TimeSpan.FromMilliseconds(ms);
            }
            if (a.Has("seed")) options.Seed = (int)a.GetInt64("seed");
            var job = _ctx.Jobs.Run(name, inputs, parameters, options);
            if (a.GetBoolean("wait", true))
            {
                try { job.Task.Wait(Options.MaxWait); }    // bounded: a long job is returned running; poll job_status
                catch (Exception) { /* reported in the job status */ }
            }
            return JobJson(job, Rows(a));
        }

        private JsonNode JobJson(DataJob j, int maxRows)
        {
            var o = JsonNode.Object().Set("job_id", j.Id).Set("operator", j.Operator).Set("backend", j.Backend).Set("status", j.Status.ToString().ToLowerInvariant())
                .Set("progress", JsonNode.From(j.Progress)).SetIf("message", j.ProgressMessage);
            if (j.Error != null) o.Set("error", j.Error.Message);
            if (j.Result != null && maxRows >= 0)
            {
                var outs = JsonNode.Object();
                foreach (var kv in j.Result.Outputs.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    switch (kv.Value.Kind)
                    {
                        case PortKind.Table:
                            var rows = JsonNode.Array();
                            foreach (var row in kv.Value.Table.Rows.Take(maxRows)) rows.Add(RowJson(kv.Value.Table.Schema, row));
                            outs.Set(kv.Key, JsonNode.Object().Set("schema", kv.Value.Table.Schema.ToJson(_ctx.Types)).Set("rows", rows)
                                .Set("row_count", (long)kv.Value.Table.Count).Set("truncated", kv.Value.Table.Count > maxRows));
                            break;
                        case PortKind.Scalar:
                            outs.Set(kv.Key, kv.Value.Scalar == null ? JsonNode.Null : DataValues.ToJson(kv.Value.Scalar, LiteralExpr.InferType(kv.Value.Scalar), _ctx.Types));
                            break;
                        default:
                            outs.Set(kv.Key, JsonNode.Object().Set("kind", kv.Value.Kind.ToString().ToLowerInvariant()));
                            break;
                    }
                }
                o.Set("outputs", outs);
                var metrics = JsonNode.Object();
                foreach (var kv in (j.Result.Metrics ?? new Dictionary<string, object>()).OrderBy(k => k.Key, StringComparer.Ordinal))
                    metrics.Set(kv.Key, kv.Value == null ? JsonNode.Null : DataValues.ToJson(kv.Value, LiteralExpr.InferType(kv.Value), _ctx.Types));
                o.Set("metrics", metrics);
            }
            return o;
        }

        private JsonNode SelectionJson(DataSelection s)
            => s.ToJson().Set("name", s.Name).Set("version", s.Version).SetIf("entity_type", s.EntityType);

        private JsonNode SetSelection(JsonNode a)
        {
            var s = _ctx.Selections[a.Required("name").AsString()];
            string src = Options.Source;
            if (a.GetBoolean("clear")) s.Clear(src);
            else if (a.Has("state")) s.Restore(a["state"], src);
            else if (a.Has("nodes") || a.Has("edges"))
                s.SetGraph((a["nodes"]?.Items ?? Array.Empty<JsonNode>()).Select(Untyped), (a["edges"]?.Items ?? Array.Empty<JsonNode>()).Select(Untyped), src);
            else if (a.Has("ids")) s.SetIds(a["ids"].Items.Select(Untyped), src);
            else throw new AgentToolException("invalid_arguments", "Give ids, nodes/edges, state, or clear=true.");
            return SelectionJson(s);
        }

        private JsonNode CreateDataset(JsonNode a)
        {
            string name = a.Required("name").AsString();
            string description = a.GetString("description");
            if (a.GetString("kind", "table") == "graph")
            {
                var g = _ctx.Datasets.CreateGraph(name,
                    a.Has("node_schema") ? Schema.FromJson(a["node_schema"], _ctx.Types) : null,
                    a.Has("edge_schema") ? Schema.FromJson(a["edge_schema"], _ctx.Types) : null, description);
                return DatasetSummary(g);
            }
            var t = _ctx.Datasets.CreateTable(name, Schema.FromJson(a.Required("schema"), _ctx.Types), description);
            return DatasetSummary(t);
        }

        private Dictionary<string, object> Record(Schema schema, JsonNode row)
        {
            if (row.Kind != JsonKind.Object) throw new AgentToolException("invalid_arguments", "A row is an object keyed by field name.");
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var m in row.Members)
            {
                var f = schema[m.Key] ?? throw new AgentToolException("invalid_arguments", $"No field '{m.Key}'.");
                d[m.Key] = DataValues.FromJson(m.Value, f.Type, _ctx.Types);
            }
            return d;
        }

        private object[] KeyParts(DataTable t, JsonNode key)
        {
            var pk = t.Schema.PrimaryKey;
            if (pk.Count == 0) throw new AgentToolException("invalid_arguments", $"Table '{t.Name}' has no primary key.");
            var parts = key.Kind == JsonKind.Array ? key.Items : new[] { key };
            if (parts.Count != pk.Count) throw new AgentToolException("invalid_arguments", $"The key of '{t.Name}' has {pk.Count} part(s).");
            return parts.Select((p, i) => DataValues.FromJson(p, t.Schema[pk[i]].Type, _ctx.Types)).ToArray();
        }

        private RowKey RowKeyOf(DataTable t, JsonNode key)
            => t.Find(KeyParts(t, key))?.Key ?? throw new AgentToolException("not_found", $"No row with key {key} in '{t.Name}'.");

        private object Key(DataTable t, JsonNode key) => RowKeyOf(t, key);

        private JsonNode Materialize(JsonNode a)
        {
            string dataset = a.Required("dataset").AsString();
            string description = a.GetString("description");
            if (a.Has("job_id"))
            {
                var job = _ctx.Jobs.Get(a.Required("job_id").AsString());
                if (job.Result == null) throw new AgentToolException("invalid_operation", $"Job {job.Id} has no result ({job.Status}).");
                string port = a.GetString("output") ?? job.Result.Outputs.First(o => o.Value.Kind == PortKind.Table).Key;
                return DatasetSummary(_ctx.Jobs.Materialize(job.Result, port, dataset, description));
            }
            return DatasetSummary(_ctx.Queries.Materialize(CheckedPlan(Plan(a)), dataset, description, Params(a), QueryOptions()));
        }

        private static string Csv(QueryResult r)
        {
            var sb = new StringBuilder();
            sb.Append(string.Join(",", r.Schema.Fields.Select(f => Cell(f.Name)))).Append('\n');
            foreach (var row in r.Rows) sb.Append(string.Join(",", row.Select(v => Cell(DataValues.ToCanonicalString(v))))).Append('\n');
            return sb.ToString();
        }

        private static string Cell(string s)
            => s == null ? "" : s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    /// <summary>Small builders for JSON Schema fragments.</summary>
    public static class Schemas
    {
        public static JsonNode Str(string description = null) => Typed("string", description);
        public static JsonNode Int(string description = null) => Typed("integer", description);
        public static JsonNode Bool(string description = null) => Typed("boolean", description);
        public static JsonNode Any(string description = null) => description == null ? JsonNode.Object() : JsonNode.Object().Set("description", description);
        public static JsonNode Arr(JsonNode items, string description = null) => Typed("array", description).Set("items", items);

        public static JsonNode Obj(params (string Name, JsonNode Schema)[] properties) => Obj(Array.Empty<string>(), properties);

        public static JsonNode Obj(string[] required, params (string Name, JsonNode Schema)[] properties)
        {
            var props = JsonNode.Object();
            foreach (var p in properties) props.Set(p.Name, p.Schema);
            var o = JsonNode.Object().Set("type", "object").Set("properties", props);
            if (required.Length > 0) o.Set("required", JsonNode.Array(required.Select(JsonNode.From)));
            return o;
        }

        private static JsonNode Typed(string type, string description)
        {
            var o = JsonNode.Object().Set("type", type);
            return description == null ? o : o.Set("description", description);
        }
    }
}
