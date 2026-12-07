using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Plan
{
    /// <summary>
    /// A third-party plan operator (SPEC §20 <c>IQueryOperator</c>): turns its node into a
    /// physical node given the compiled inputs.
    /// </summary>
    public interface IQueryOperator
    {
        string Name { get; }

        /// <summary>Output fields for the given inputs and arguments; throw <see cref="QueryValidationException"/> if invalid.</summary>
        IReadOnlyList<QueryField> Describe(IReadOnlyList<IReadOnlyList<QueryField>> inputs, JsonNode arguments);

        /// <summary>Produces output rows from materialized input rows.</summary>
        IEnumerable<object[]> Execute(IReadOnlyList<IReadOnlyList<object[]>> inputs, JsonNode arguments, CancellationToken ct);
    }

    /// <summary>
    /// Compiles and runs query plans for one <see cref="DataContext"/> (SPEC §7.2): validates
    /// against schemas, matches capabilities, optimizes, pushes work to sources that can do it,
    /// and runs the rest in the managed reference engine.
    /// </summary>
    public sealed class QueryEngine
    {
        private readonly DataContext _context;
        private readonly ConcurrentDictionary<string, IQuerySource> _sources = new ConcurrentDictionary<string, IQuerySource>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, IQueryOperator> _operators = new ConcurrentDictionary<string, IQueryOperator>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, PlanNode> _named = new ConcurrentDictionary<string, PlanNode>(StringComparer.Ordinal);

        internal QueryEngine(DataContext context)
        {
            _context = context;
            Functions = new FunctionRegistry();
        }

        public FunctionRegistry Functions { get; }

        private readonly List<IExecutionProvider> _providers = new List<IExecutionProvider>();

        /// <summary>Optional authorization check run before every query (SPEC §7.2, §19).</summary>
        public IQueryAuthorizer Authorizer { get; set; }

        public bool UnregisterProvider(IExecutionProvider provider)
        {
            lock (_providers) return _providers.Remove(provider);
        }

        /// <summary>Adds an execution provider; providers are consulted in registration order.</summary>
        public void RegisterProvider(IExecutionProvider provider)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            lock (_providers)
            {
                if (_providers.Any(p => p.Name == provider.Name)) throw new InvalidOperationException($"An execution provider '{provider.Name}' is already registered.");
                _providers.Add(provider);
            }
            _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Execution, provider.Name, "1.0",
                capabilities: provider.IsRemote ? new[] { "remote" } : Array.Empty<string>()), provider);
        }

        /// <summary>Makes an external source scannable by name (it shadows nothing: dataset names win).</summary>
        public void RegisterSource(IQuerySource source) => RegisterSource(source, listInCatalog: true);

        /// <param name="listInCatalog">False for sources that already have their own catalog entry (views); listing reads the schema.</param>
        internal void RegisterSource(IQuerySource source, bool listInCatalog)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (!_sources.TryAdd(source.Name, source)) throw new InvalidOperationException($"A query source '{source.Name}' is already registered.");
            if (!listInCatalog) return;
            _context.Catalog.Register(new CatalogEntry(ResourceKinds.Connector, "source:" + source.Name, source.Name, source,
                schema: source.Schema, metadata: new Dictionary<string, string> { ["remote"] = source.IsRemote ? "true" : "false" }));
        }

        public bool UnregisterSource(string name)
        {
            if (!_sources.TryRemove(name, out _)) return false;
            _context.Catalog.Unregister(ResourceKinds.Connector, "source:" + name);
            return true;
        }

        public void RegisterOperator(IQueryOperator op)
        {
            if (!_operators.TryAdd(op.Name, op)) throw new InvalidOperationException($"A query operator '{op.Name}' is already registered.");
            _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.QueryOperator, op.Name, "1.0"), op);
        }

        /// <summary>Saves a plan under a name (SPEC §7.1 Named Query); scan it with <c>Query.From("name")</c>.</summary>
        public void SaveNamed(string name, PlanNode plan, string description = null)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A named query needs a name.", nameof(name));
            Validate(plan, new ParameterValues()); // must at least bind (parameters may be missing)
            _named[name] = plan ?? throw new ArgumentNullException(nameof(plan));
            _context.Catalog.Unregister(ResourceKinds.Query, "query:" + name);
            _context.Catalog.Register(new CatalogEntry(ResourceKinds.Query, "query:" + name, name, plan, description,
                metadata: new Dictionary<string, string> { ["plan"] = plan.ToJsonText() }));
        }

        public bool TryGetNamed(string name, out PlanNode plan) => _named.TryGetValue(name, out plan);

        internal ColumnCache ColumnCache { get; } = new ColumnCache();

        /// <summary>
        /// Most memory the columnar engine may keep for column vectors of unchanged datasets (default 256 MB;
        /// 0 turns caching off). Vectors are rebuilt after a write.
        /// </summary>
        public long ColumnCacheBytes { get => ColumnCache.BudgetBytes; set { ColumnCache.BudgetBytes = Math.Max(0, value); if (value <= 0) ColumnCache.Clear(); else ColumnCache.Trim(); } }

        /// <summary>Memory the column cache holds now.</summary>
        public long ColumnCacheUsedBytes => ColumnCache.Bytes;

        /// <summary>All saved named queries.</summary>
        public IReadOnlyDictionary<string, PlanNode> NamedQueries => new Dictionary<string, PlanNode>(_named, StringComparer.Ordinal);

        // ── Public API ─────────────────────────────────────────────

        /// <summary>Runs a plan and materializes the result.</summary>
        public QueryResult Execute(PlanNode plan, ParameterValues parameters = null, QueryOptions options = null)
        {
            var env = new QueryEnvironment(_context, parameters, options, Functions, this);
            var started = DateTime.UtcNow;
            var physical = Compile(plan, env, "");
            var rows = new List<object[]>();
            try
            {
                foreach (var r in physical.Run(env))
                {
                    rows.Add(r);
                    if (rows.Count > env.Options.MaxResultRows)
                        throw new QueryLimitException("max_result_rows", env.Options.MaxResultRows, $"The result has more than {env.Options.MaxResultRows} rows; add a limit or raise MaxResultRows.");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (DataCoreException) { throw; }
            catch (Exception ex) { throw new QueryExecutionException("Query failed: " + ex.Message, ex); }
            var schema = ResultSchema(physical.Fields);
            var result = new QueryResult(schema, rows, physical, env, DateTime.UtcNow - started);
            _context.Diagnostics.QueryExecuted(result.Elapsed, result.ScannedRows, result.Count, string.Join(",", plan.Datasets()));
            return result;
        }

        /// <summary>
        /// Runs a plan for a debugger (SPEC §16 Query Debugger): the plan, per-operator rows and timings,
        /// or — when it fails — the error with its code and the plan path where it happened. Never throws
        /// for query errors.
        /// </summary>
        public QueryDiagnosis Diagnose(PlanNode plan, ParameterValues parameters = null, QueryOptions options = null)
        {
            string explain = null;
            try { explain = Explain(plan, parameters, options); } catch (DataCoreException) { }
            try
            {
                var r = Execute(plan, parameters, options);
                return new QueryDiagnosis(explain, r, null);
            }
            catch (DataCoreException ex) { return new QueryDiagnosis(explain, null, ex); }
        }

        /// <summary>Parses SQL (see <see cref="SqlParser"/>) into a plan using this context's functions.</summary>
        public PlanNode ParseSql(string sql) => SqlParser.Parse(sql, Functions);

        /// <summary>Parses and runs SQL.</summary>
        public QueryResult ExecuteSql(string sql, ParameterValues parameters = null, QueryOptions options = null)
            => Execute(ParseSql(sql), parameters, options);

        /// <summary>Runs a plan off the calling thread (where the platform has threads).</summary>
        public Task<QueryResult> ExecuteAsync(PlanNode plan, ParameterValues parameters = null, QueryOptions options = null)
            => _context.Platform.Scheduler.Run(() => Execute(plan, parameters, options), options?.Cancellation ?? default);

        /// <summary>
        /// Streams the result in batches without materializing it all (SPEC §18 Streaming Results /
        /// Chunked Processing). The plan is compiled up front, so validation errors surface immediately.
        /// </summary>
        public QueryStream Stream(PlanNode plan, ParameterValues parameters = null, QueryOptions options = null, int batchSize = 1024)
        {
            // Streaming exists so results need not fit in memory: no result-row cap unless the caller sets one.
            options ??= new QueryOptions { MaxResultRows = long.MaxValue };
            var env = new QueryEnvironment(_context, parameters, options, Functions, this);
            var physical = Compile(plan, env, "");
            return new QueryStream(ResultSchema(physical.Fields), physical, env, batchSize);
        }

        /// <summary>
        /// Runs a query and saves the result as a new table, recording its lineage (sources and
        /// versions, the plan, parameters; SPEC §13.3, §15.1 Materialize).
        /// </summary>
        public DataTable Materialize(PlanNode plan, string dataset, string description = null, ParameterValues parameters = null, QueryOptions options = null)
        {
            var started = DateTimeOffset.UtcNow;
            var r = Execute(plan, parameters, options);
            var b = Schema.Builder();
            foreach (var f in r.Schema.Fields) b.Add(new Field(f.Name, f.Type).WithUnit(f.Unit).WithSemanticType(f.SemanticType).WithDescription(f.Description));
            var t = _context.Datasets.CreateTable(dataset, b.Build(), description ?? "Materialized query result");
            t.InsertMany(r.ToDictionaries().Select(x => (IDictionary<string, object>)x));
            var prm = JsonNode.Object();
            if (parameters != null) foreach (var n in parameters.Names) { parameters.TryGet(n, out var v, out _, out _); prm.Set(n, Provenance.LineageStore.ValueJson(v)); }
            foreach (var kv in r.ParameterVersions) if (_context.Parameters.TryGet(kv.Key, out var p)) prm.Set(kv.Key, Provenance.LineageStore.ValueJson(p.Value));
            _context.Lineage.Record(new Provenance.LineageRecord
            {
                Kind = "query", Output = t.Name, OutputVersion = t.Version, Query = plan.ToJsonText(), Parameters = prm,
                Sources = r.DatasetVersions.Select(v => new Provenance.SourceVersion(v.Key, v.Value)).ToList(),
                StartedAt = started, FinishedAt = DateTimeOffset.UtcNow, Status = "succeeded", Deterministic = r.IsDeterministic,
                External = r.UsesRemote, Backend = r.UsesRemote ? "remote" : "managed", Environment = _context.Lineage.Environment(null)
            });
            return t;
        }

        /// <summary>Checks a plan against current schemas without running it; returns the output schema.</summary>
        /// <exception cref="QueryValidationException">The plan is invalid.</exception>
        public Schema Validate(PlanNode plan, ParameterValues parameters = null)
        {
            var env = new QueryEnvironment(_context, parameters, null, Functions, this) { ValidateOnly = true };
            return ResultSchema(Compile(plan, env, "").Fields);
        }

        /// <summary>The optimized physical plan as text: operators, engines, output fields (SPEC §7.2 执行计划解释).</summary>
        public string Explain(PlanNode plan, ParameterValues parameters = null, QueryOptions options = null)
        {
            var env = new QueryEnvironment(_context, parameters, options, Functions, this) { ValidateOnly = parameters == null };
            var sb = new StringBuilder();
            Compile(plan, env, "").Explain(sb, 0, analyze: false);
            return sb.ToString();
        }

        private static Schema ResultSchema(IReadOnlyList<QueryField> fields)
        {
            var b = Schema.Builder();
            foreach (var f in fields) b.Add(f.ToField());
            return b.Build();
        }

        // ── Compilation ────────────────────────────────────────────

        internal PhysicalNode Compile(PlanNode plan, QueryEnvironment env, string path)
        {
            if (plan == null) throw new QueryValidationException("Missing plan.", path);
            plan = Optimizer.Optimize(plan);
            var physical = CompileNode(plan, env, path);
            if (path.Length == 0 && env.Options.Columnar) Columnar.Mark(physical, consumedFully: true);
            if (path.Length == 0 && Authorizer != null && !env.ValidateOnly)
            {
                var engines = new HashSet<string>(StringComparer.Ordinal);
                void Walk(PhysicalNode n) { engines.Add(n.Engine); foreach (var c in n.Children) Walk(c); }
                Walk(physical);
                Authorizer.Authorize(new QueryAccess(plan, env.DatasetsRead.ToList(), env.UsesRemote, engines));
            }
            return physical;
        }

        private PhysicalNode CompileNode(PlanNode plan, QueryEnvironment env, string path)
        {
            path = path.Length == 0 ? plan.Operator : path + "/" + plan.Operator;
            var exprs = new ExprCompiler(env);
            if (env.Options.AllowPushdown && !(plan is ScanNode))
            {
                IExecutionProvider provider;
                lock (_providers) provider = _providers.FirstOrDefault(p => (!p.IsRemote || env.Options.AllowRemoteExecution) && p.CanExecute(plan));
                if (provider != null)
                {
                    // Validate with the managed compiler (fixes the output fields), then hand the subtree over.
                    var managed = CompileNodeManaged(plan, env, path);
                    if (provider.IsRemote) env.UsesRemote = true;
                    return new ProviderOp(provider, plan, managed.Fields);
                }
            }
            return CompileNodeManaged(plan, env, path);
        }

        private PhysicalNode CompileNodeManaged(PlanNode plan, QueryEnvironment env, string path)
        {
            var exprs = new ExprCompiler(env);
            switch (plan)
            {
                case ScanNode s: return Scan(s, env, path, null);
                case ValuesNode v: return new ValuesScan(v.Schema.Fields.Select(f => new QueryField(f.Name, f.Type, null, f)).ToList(), v.Rows);
                case FilterNode f:
                    {
                        if (f.Input is ScanNode scan) return Scan(scan, env, path, f.Predicate);
                        var input = CompileNode(f.Input, env, path);
                        return new FilterOp(input, exprs.CompilePredicate(f.Predicate, new Scope(input.Fields), path), Describe(f.Predicate));
                    }
                case ProjectNode p:
                    {
                        var input = CompileNode(p.Input, env, path);
                        var scope = new Scope(input.Fields);
                        var compiled = p.Fields.Select(x => exprs.Compile(x.Expr, scope, path + "/" + x.Name)).ToArray();
                        var fields = p.Fields.Select((x, i) => x.Expr is ColumnExpr c
                            ? input.Fields[scope.Resolve(c.Name, path)].Unqualified(x.Name)
                            : new QueryField(x.Name, compiled[i].Type)).ToList();
                        return new ProjectOp(input, fields, compiled);
                    }
                case ExtendNode x:
                    {
                        var input = CompileNode(x.Input, env, path);
                        var scope = new Scope(input.Fields);
                        var added = x.Fields.Select(f => (f.Name, Compiled: exprs.Compile(f.Expr, scope, path + "/" + f.Name))).ToList();
                        var fields = new List<QueryField>();
                        var compiled = new List<Compiled>();
                        for (int i = 0; i < input.Fields.Count; i++)
                        {
                            var f = input.Fields[i];
                            if (added.Any(a => a.Name == f.Name || a.Name == f.BaseName)) continue;
                            int idx = i;
                            fields.Add(f);
                            compiled.Add(new Compiled(f.Type, r => r[idx]));
                        }
                        foreach (var a in added) { fields.Add(new QueryField(a.Name, a.Compiled.Type)); compiled.Add(a.Compiled); }
                        return new ProjectOp(input, fields, compiled.ToArray());
                    }
                case AggregateNode a: return Aggregate(a, env, exprs, path);
                case SortNode s:
                    {
                        var input = CompileNode(s.Input, env, path);
                        var scope = new Scope(input.Fields);
                        var keys = s.Keys.Select(k =>
                        {
                            var c = exprs.Compile(k.Expr, scope, path);
                            if (!c.Type.IsOrderable) throw new QueryValidationException($"Cannot sort by {c.Type}.", path);
                            return (c, k.Descending, k.NullsFirst);
                        }).ToArray();
                        return new SortOp(input, keys, string.Join(", ", s.Keys.Select(k => Describe(k.Expr) + (k.Descending ? " desc" : ""))));
                    }
                case LimitNode l:
                    {
                        if (l.Input is ScanNode scan && l.Offset == 0) return Scan(scan, env, path, null, l.Limit);
                        if (l.Input is FilterNode fl && fl.Input is ScanNode fs && l.Offset == 0) return Scan(fs, env, path, fl.Predicate, l.Limit);
                        return new LimitOp(CompileNode(l.Input, env, path), l.Limit, l.Offset);
                    }
                case DistinctNode d: return new DistinctOp(CompileNode(d.Input, env, path));
                case AliasNode al: return Requalify(CompileNode(al.Input, env, path), al.Alias);
                case JoinNode j: return Join(j, env, exprs, path);
                case SetOpNode s: return SetOp(s, env, path);
                case WindowNode w: return Window(w, env, exprs, path);
                case PivotNode p: return Pivot(p, env, exprs, path);
                case UnpivotNode u: return Unpivot(u, env, path);
                case GraphNeighborsNode g: return GraphOperators.Neighbors(g, env, exprs, path);
                case ShortestPathNode sp: return GraphOperators.ShortestPath(sp, env, exprs, path);
                case PatternMatchNode m: return GraphOperators.Match(m, env, exprs, path);
                case ExtensionOperatorNode x: return Extension(x, env, path);
                case ComputeNode cn: return ComputeOperator(cn, env, path);
                case ExplodeNode ex: return Explode(ex, env, path);
                case SampleNode sn:
                    {
                        var input = CompileNode(sn.Input, env, path + "/input");
                        if (!sn.Seed.HasValue) env.NonDeterministic = true;
                        return new GeneratorOp("sample", input.Fields, (e, _) => SampleRows(input.Run(e), sn), sn.Count.HasValue ? $"sample {sn.Count} rows" : $"sample {sn.Fraction:P0}", "managed", input);
                    }
                default: throw new CapabilityNotSupportedException("plan-operator:" + plan.Operator, "no engine can run it.");
            }
        }

        internal static string Describe(ScalarExpr e)
        {
            switch (e)
            {
                case ColumnExpr c: return c.Name;
                case LiteralExpr l: return l.Value is string s ? "'" + s + "'" : DataValues.ToCanonicalString(l.Value) ?? "null";
                case ParameterExpr p: return ":" + p.Name;
                case BinaryExpr b: return "(" + Describe(b.Left) + " " + ScalarExpr.Snake(b.Operator.ToString()) + " " + Describe(b.Right) + ")";
                case UnaryExpr u: return ScalarExpr.Snake(u.Operator.ToString()) + "(" + Describe(u.Operand) + ")";
                case CallExpr c: return c.Function + "(" + string.Join(", ", c.Args.Select(Describe)) + ")";
                case InExpr i: return Describe(i.Operand) + (i.Negated ? " not in " : " in ") + (i.ListParameter != null ? ":" + i.ListParameter : "(" + string.Join(", ", i.Values.Select(Describe)) + ")");
                case CastExpr c: return "cast(" + Describe(c.Operand) + " as " + c.Type + ")";
                default: return e.Kind;
            }
        }

        /// <summary>Demands Read on every dataset a view result read (through nested views too); returns sensitive field names the caller may not see.</summary>
        private HashSet<string> ViewReadRights(QueryResult result, int depth)
        {
            var hidden = new HashSet<string>(StringComparer.Ordinal);
            if (result == null || depth > 16) return hidden;
            foreach (var name in result.DatasetVersions.Keys)
            {
                if (_context.Datasets.TryGet(name, out var ds))
                {
                    _context.Security.Demand(Security.DataAction.Read, "dataset", ds.Name);
                    hidden.UnionWith(_context.Security.MaskedFields(ds.Name, ds is DataTable t ? t.Schema : ((DataGraph)ds).NodeSchema));
                }
                else if (_context.Views.TryGet(name, out var v)) hidden.UnionWith(ViewReadRights(v.Computation.Result, depth + 1));
            }
            return hidden;
        }

        // ── Scans, with index lookup and pushdown ──────────────────

        private PhysicalNode Scan(ScanNode s, QueryEnvironment env, string path, ScalarExpr predicate, long? limit = null)
        {
            var exprs = new ExprCompiler(env);
            if (_context.Datasets.TryGet(s.Dataset, out var dataset))
            {
                _context.Security.Demand(Security.DataAction.Read, "dataset", dataset.Name);
                var schemaNow = dataset is DataTable st ? st.Schema : ((DataGraph)dataset).NodeSchema;
                var masked = _context.Security.MaskedFields(dataset.Name, dataset is DataGraph dg && s.Collection == DataGraph.EdgesCollection ? dg.EdgeSchema : schemaNow);
                // Masked (sensitive) fields: no pushdown — filters run on masked values, so they cannot probe the hidden data.
                var (fields, records, detail) = DatasetRecords(dataset, s, env, masked.Count > 0 ? null : predicate, out var residual);
                if (masked.Count > 0)
                {
                    residual = predicate;
                    var inner = records;
                    records = () => inner().Select(r => Security.Masking.Mask(r, masked));
                    detail += $" (masked: {string.Join(", ", masked)})";
                }
                // Full scans of committed data may reuse cached column vectors (never masked or in-transaction reads).
                bool cacheable = masked.Count == 0 && _context.CurrentTransaction == null && detail.EndsWith(" full scan", StringComparison.Ordinal);
                PhysicalNode node = cacheable
                    ? new DatasetScan(fields, records, detail, _context.Name + "|" + dataset.Name + "|" + (s.Collection ?? ""), () => dataset.Version)
                    : new DatasetScan(fields, records, detail);
                if (residual != null) node = new FilterOp(node, exprs.CompilePredicate(residual, new Scope(fields), path), Describe(residual));
                if (limit.HasValue) node = new LimitOp(node, limit, 0);
                return node;
            }
            if (_named.TryGetValue(s.Dataset, out var named))
            {
                env.DatasetsRead.Add(s.Dataset);
                PhysicalNode node = CompileNode(Optimizer.Optimize(named), env, path + "/named:" + s.Dataset);
                if (s.Alias != null) node = Requalify(node, s.Alias);
                if (predicate != null) node = new FilterOp(node, exprs.CompilePredicate(predicate, new Scope(node.Fields), path), Describe(predicate));
                if (limit.HasValue) node = new LimitOp(node, limit, 0);
                return node;
            }
            if (_sources.TryGetValue(s.Dataset, out var source))
            {
                if (source.IsRemote && !env.Options.AllowRemoteExecution)
                    throw new CapabilityNotSupportedException("remote-execution", $"source '{source.Name}' is remote and the query does not allow remote execution.");
                if (source.IsRemote) env.UsesRemote = true;
                string q = s.Alias ?? s.Dataset;
                if (source is IStampedSource stamped)
                {
                    // A view: take its current result and the stamp of exactly that result, together.
                    var (snapshot, stamp) = stamped.Capture();
                    env.SourcesRead.Add(source.Name);
                    env.DatasetsRead.Add(source.Name);
                    env.Stamps["view:" + source.Name] = stamp;
                    var vfields = snapshot.Schema.Fields.Select(f => new QueryField(f.Name, f.Type, q, f, source.Name)).ToList();
                    // A view computes with its definer's rights; whoever reads it needs the rights to what it read (SPEC §19).
                    var hidden = ViewReadRights(snapshot, 0);
                    var vrows = snapshot.Rows;
                    if (hidden.Count > 0)
                    {
                        var cols = snapshot.Schema.Fields.Select((f, i) => (f.Name, i)).Where(x => hidden.Contains(x.Name) || hidden.Any(h => x.Name.EndsWith("." + h, StringComparison.Ordinal))).Select(x => x.i).ToArray();
                        if (cols.Length > 0) vrows = snapshot.Rows.Select(r => { var c = (object[])r.Clone(); foreach (var i in cols) c[i] = null; return c; }).ToList();
                    }
                    PhysicalNode vnode = new ValuesScan(vfields, vrows);
                    if (predicate != null) vnode = new FilterOp(vnode, exprs.CompilePredicate(predicate, new Scope(vfields), path), Describe(predicate));
                    if (limit.HasValue) vnode = new LimitOp(vnode, limit, 0);
                    return vnode;
                }
                var fields = source.Schema.Fields.Select(f => new QueryField(f.Name, f.Type, q, f, source.Name)).ToList();
                env.DatasetsRead.Add(source.Name);
                env.SourcesRead.Add(source.Name);
                ScalarExpr pushed = null, residual = predicate;
                if (predicate != null && env.Options.AllowPushdown && source is IPushdownSource ps)
                {
                    // Push the conjuncts the source accepts; keep the rest in the managed engine.
                    var conj = BinaryExpr.Conjuncts(BindParameters(predicate, env, path)).ToList();
                    var accepted = conj.Where(ps.CanFilter).ToList();
                    pushed = BinaryExpr.AndAll(accepted);
                    residual = BinaryExpr.AndAll(conj.Except(accepted));
                }
                long? pushedLimit = env.Options.AllowPushdown && source is IPushdownSource && residual == null ? limit : null;
                // Validates the pushed condition and doubles as the fallback if the source declines at run time.
                var fallback = pushed != null ? new ExprCompiler(env).CompilePredicate(pushed, new Scope(fields), path) : null;
                PhysicalNode node = new SourceScan(source, fields, pushed, pushedLimit, fallback);
                if (residual != null) node = new FilterOp(node, exprs.CompilePredicate(residual, new Scope(fields), path), Describe(residual));
                if (limit.HasValue && pushedLimit == null) node = new LimitOp(node, limit, 0);
                return node;
            }
            throw new QueryValidationException($"Unknown dataset '{s.Dataset}'.", path);
        }

        /// <summary>Replaces parameters with literals so a source can push the condition down.</summary>
        private static ScalarExpr BindParameters(ScalarExpr e, QueryEnvironment env, string path)
        {
            if (e is ParameterExpr p)
            {
                var (v, t) = env.Parameter(p.Name, path);
                return new LiteralExpr(v, t);
            }
            if (e is InExpr i && i.ListParameter != null)
            {
                var (v, _) = env.Parameter(i.ListParameter, path, list: true);
                var items = v == null ? new List<ScalarExpr>() : ((System.Collections.IEnumerable)v).Cast<object>().Select(x => (ScalarExpr)new LiteralExpr(x)).ToList();
                return new InExpr(BindParameters(i.Operand, env, path), items, i.Negated);
            }
            var children = e.Children.ToList();
            if (children.Count == 0) return e;
            return e.WithChildren(children.Select(c => BindParameters(c, env, path)).ToList());
        }

        private (List<QueryField>, Func<IEnumerable<DataRecord>>, string) DatasetRecords(Dataset dataset, ScanNode s, QueryEnvironment env, ScalarExpr predicate, out ScalarExpr residual)
        {
            string q = s.Alias ?? s.Dataset;
            env.DatasetsRead.Add(dataset.Name);
            env.VersionsRead[dataset.Name] = dataset.Version;
            env.Stamps["dataset:" + dataset.Name] = dataset.Stamp; // read before the snapshot: a later commit makes the view stale
            residual = predicate;
            switch (dataset)
            {
                case DataTable t:
                    {
                        if (s.Collection != null && s.Collection != DataTable.RowsCollection)
                            throw new QueryValidationException($"Table '{s.Dataset}' has no collection '{s.Collection}'.", "scan");
                        var schema = t.Schema;
                        var fields = schema.Fields.Select(f => new QueryField(f.Name, f.Type, q, f, dataset.Name)).ToList();
                        // Key or index lookup for an equality conjunct on a key/unique/indexed field.
                        if (predicate != null)
                        {
                            var conj = BinaryExpr.Conjuncts(predicate).ToList();
                            foreach (var c in conj)
                            {
                                if (!(c is BinaryExpr b) || b.Operator != BinaryOperator.Equal || !(b.Left is ColumnExpr col)) continue;
                                if (!(b.Right is LiteralExpr || b.Right is ParameterExpr)) continue;
                                if (!schema.TryGetField(col.Name.StartsWith(q + ".", StringComparison.Ordinal) ? col.Name.Substring(q.Length + 1) : col.Name, out var f)) continue;
                                bool isKey = schema.PrimaryKey.Count == 1 && schema.PrimaryKey[0] == f.Name;
                                if (!isKey && !f.Unique && !f.Indexed) continue;
                                var value = new ExprCompiler(env).Compile(b.Right, new Scope(fields), "scan").Eval(null);
                                if (env.ValidateOnly && value == null) break;
                                if (!DataValues.TryNormalize(value, f.Type, out var key, out _, _context.Types)) break; // let the filter report the mismatch
                                residual = BinaryExpr.AndAll(conj.Where(x => !ReferenceEquals(x, c)));
                                string detail = $"{s.Dataset} {(isKey ? "key" : "index")} lookup {f.Name} = {DataValues.ToCanonicalString(key)}";
                                return (fields, () => key == null ? Enumerable.Empty<DataRecord>() : isKey ? (t.Find(key) is DataRecord r ? new[] { r } : Array.Empty<DataRecord>()) : t.FindBy(f.Name, key), detail);
                            }
                        }
                        return (fields, () => t.Snapshot().Records, s.Dataset + " full scan");
                    }
                case DataGraph g:
                    {
                        string col = s.Collection ?? DataGraph.NodesCollection;
                        Schema schema = col == DataGraph.NodesCollection ? g.NodeSchema : col == DataGraph.EdgesCollection ? g.EdgeSchema
                            : throw new QueryValidationException($"Graph '{s.Dataset}' has collections 'nodes' and 'edges', not '{col}'.", "scan");
                        var fields = schema.Fields.Select(f => new QueryField(f.Name, f.Type, q, f, dataset.Name)).ToList();
                        return (fields, () => col == DataGraph.NodesCollection ? (IEnumerable<DataRecord>)g.Snapshot().Nodes : g.Snapshot().Edges, $"{s.Dataset}.{col} full scan");
                    }
                default:
                    throw new CapabilityNotSupportedException("scan:" + dataset.Kind, "this dataset kind cannot be queried yet.");
            }
        }

        private static PhysicalNode Requalify(PhysicalNode node, string alias)
            => new ProjectOp(node, node.Fields.Select(f => new QueryField(f.BaseName, f.Type, alias, f.Source, f.Dataset)).ToList(),
                node.Fields.Select((f, i) => new Compiled(f.Type, r => r[i])).ToArray());

        // ── Aggregation ────────────────────────────────────────────

        private PhysicalNode Aggregate(AggregateNode a, QueryEnvironment env, ExprCompiler exprs, string path)
        {
            var input = CompileNode(a.Input, env, path);
            var scope = new Scope(input.Fields);
            var groups = a.GroupBy.Select(g => exprs.Compile(g.Expr, scope, path + "/" + g.Name)).ToArray();
            var fields = a.GroupBy.Select((g, i) => g.Expr is ColumnExpr c ? input.Fields[scope.Resolve(c.Name, path)].Unqualified(g.Name) : new QueryField(g.Name, groups[i].Type)).ToList();
            var aggs = new List<(IAggregateFunction, Compiled, DataType, bool)>();
            foreach (var call in a.Aggregates)
            {
                var (fn, arg, argType, result) = ResolveAggregate(call, scope, exprs, path);
                aggs.Add((fn, arg, argType, call.Distinct));
                fields.Add(new QueryField(call.Name, result, null, call.Argument is ColumnExpr ac && (call.Function == "min" || call.Function == "max" || call.Function == "sum" || call.Function == "mean" || call.Function == "avg") ? input.Fields[scope.Resolve(ac.Name, path)].Source : null));
            }
            var dup = fields.GroupBy(f => f.Name).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) throw new QueryValidationException($"Duplicate output field '{dup.Key}'.", path);
            return new AggregateOp(input, fields, groups, aggs.ToArray());
        }

        private (IAggregateFunction, Compiled, DataType, DataType) ResolveAggregate(AggregateCall call, Scope scope, ExprCompiler exprs, string path)
        {
            string name = call.Function == "count" && call.Distinct ? "count" : call.Function;
            if (!Functions.TryGetAggregate(name, out var fn)) throw new QueryValidationException($"Unknown aggregate '{call.Function}'.", path);
            var arg = call.Argument != null ? exprs.Compile(call.Argument, scope, path + "/" + call.Name) : null;
            if (!fn.TryResolve(arg?.Type, out var result, out var err)) throw new QueryValidationException($"{call.Name}: {err}", path);
            return (fn, arg, arg?.Type, result);
        }

        // ── Joins ──────────────────────────────────────────────────

        private PhysicalNode Join(JoinNode j, QueryEnvironment env, ExprCompiler exprs, string path)
        {
            var left = CompileNode(j.Left, env, path + "/left");
            var right = CompileNode(j.Right, env, path + "/right");
            var lq = QualifierOf(j.Left, "left");
            var rq = QualifierOf(j.Right, "right");
            var lf = left.Fields.Select(f => f.Qualifier == null ? new QueryField(f.Name, f.Type, lq, f.Source) : f).ToList();
            var rf = right.Fields.Select(f => f.Qualifier == null ? new QueryField(f.Name, f.Type, rq, f.Source) : f).ToList();
            if (lf.Where(f => f.Qualifier != null).Select(f => f.Qualifier).Intersect(rf.Where(f => f.Qualifier != null).Select(f => f.Qualifier)).Any())
                throw new QueryValidationException("Both join inputs have the same alias; give one an alias.", path);
            var combined = lf.Concat(rf).ToList();
            var scope = new Scope(combined);

            var leftKeys = new List<Compiled>();
            var rightKeys = new List<Compiled>();
            ScalarExpr residualExpr = null;
            var coalesce = new List<(int, int)>();
            if (j.Using != null)
            {
                foreach (var u in j.Using)
                {
                    int li = new Scope(lf).Resolve(u, path + "/using");
                    int ri = new Scope(rf).Resolve(u, path + "/using");
                    if (!TypeRules.Comparable(lf[li].Type, rf[ri].Type)) throw new QueryValidationException($"Join field '{u}' has types {lf[li].Type} and {rf[ri].Type}.", path);
                    leftKeys.Add(new Compiled(lf[li].Type, r => r[li]));
                    rightKeys.Add(new Compiled(rf[ri].Type, r => r[ri]));
                    coalesce.Add((li, ri));
                }
                if (j.On != null) residualExpr = j.On;
            }
            else
            {
                // Equality conjuncts between one left and one right field become hash keys.
                var rest = new List<ScalarExpr>();
                foreach (var c in BinaryExpr.Conjuncts(j.On))
                {
                    if (c is BinaryExpr b && b.Operator == BinaryOperator.Equal && b.Left is ColumnExpr x && b.Right is ColumnExpr y)
                    {
                        int xi = scope.Resolve(x.Name, path), yi = scope.Resolve(y.Name, path);
                        if (xi < lf.Count && yi >= lf.Count || yi < lf.Count && xi >= lf.Count)
                        {
                            int l = Math.Min(xi, yi), r = Math.Max(xi, yi) - lf.Count;
                            if (!TypeRules.Comparable(lf[l].Type, rf[r].Type)) throw new QueryValidationException($"Cannot join {lf[l].Type} with {rf[r].Type}.", path);
                            leftKeys.Add(new Compiled(lf[l].Type, row => row[l]));
                            rightKeys.Add(new Compiled(rf[r].Type, row => row[r]));
                            continue;
                        }
                    }
                    rest.Add(c);
                }
                residualExpr = BinaryExpr.AndAll(rest);
            }
            var residual = residualExpr != null ? exprs.CompilePredicate(residualExpr, scope, path + "/on") : null;

            // Output: left fields, then right fields (semi/anti: left only); using fields once, coalesced.
            var outputMap = new List<int>();
            var outFields = new List<QueryField>();
            var usingRight = new HashSet<int>(coalesce.Select(c => c.Item2));
            for (int i = 0; i < lf.Count; i++)
            {
                int k = coalesce.FindIndex(c => c.Item1 == i);
                bool coalesced = k >= 0 && (j.Kind == JoinKind.Right || j.Kind == JoinKind.Full);
                outputMap.Add(coalesced ? -1 - k : i);
                // A coalesced field holds values from either side: give it a type both fit (values are normalized to it).
                var type = lf[i].Type;
                if (coalesced && !TypeRules.TryCommon(lf[i].Type, rf[coalesce[k].Item2].Type, out type)) type = lf[i].Type;
                outFields.Add(k >= 0 ? new QueryField(lf[i].BaseName, type, null, lf[i].Source, lf[i].Dataset) : lf[i]);
            }
            if (j.Kind != JoinKind.Semi && j.Kind != JoinKind.Anti)
                for (int i = 0; i < rf.Count; i++)
                {
                    if (usingRight.Contains(i)) continue;
                    outputMap.Add(lf.Count + i);
                    outFields.Add(rf[i]);
                }
            // Names: bare unless they collide, then alias-qualified.
            var counts = outFields.GroupBy(f => f.BaseName).ToDictionary(g => g.Key, g => g.Count());
            outFields = outFields.Select(f => counts[f.BaseName] > 1 && f.Qualifier != null ? f.Renamed(f.Qualifier + "." + f.BaseName) : f.Renamed(f.BaseName)).ToList();
            return new JoinOp(j.Kind, left, right, outFields, leftKeys.ToArray(), rightKeys.ToArray(), residual, outputMap.ToArray(), coalesce.ToArray());
        }

        private static string QualifierOf(PlanNode n, string fallback) => n switch
        {
            ScanNode s => s.Alias ?? s.Dataset,
            AliasNode a => a.Alias,
            FilterNode f => QualifierOf(f.Input, fallback),
            _ => fallback
        };

        private PhysicalNode SetOp(SetOpNode s, QueryEnvironment env, string path)
        {
            var left = CompileNode(s.Left, env, path + "/left");
            var right = CompileNode(s.Right, env, path + "/right");
            if (left.Fields.Count != right.Fields.Count) throw new QueryValidationException($"Set operation inputs have {left.Fields.Count} and {right.Fields.Count} fields.", path);
            var fields = new List<QueryField>();
            for (int i = 0; i < left.Fields.Count; i++)
            {
                if (!TypeRules.TryCommon(left.Fields[i].Type, right.Fields[i].Type, out var t))
                    throw new QueryValidationException($"Field {i + 1} has types {left.Fields[i].Type} and {right.Fields[i].Type}.", path);
                fields.Add(new QueryField(left.Fields[i].BaseName, t, null, left.Fields[i].Source));
            }
            return new SetOpExec(s.Kind, s.All, left, right, fields);
        }

        // ── Windows, pivot, unpivot ─────────────────────────────────

        private PhysicalNode Window(WindowNode w, QueryEnvironment env, ExprCompiler exprs, string path)
        {
            var input = CompileNode(w.Input, env, path);
            var scope = new Scope(input.Fields);
            var fields = input.Fields.ToList();
            var fns = new List<WindowOp.Fn>();
            foreach (var call in w.Functions)
            {
                var fn = new WindowOp.Fn
                {
                    Function = call.Function,
                    Args = call.Args.Select(a => exprs.Compile(a, scope, path + "/" + call.Name)).ToArray(),
                    Partition = call.PartitionBy.Select(p => exprs.Compile(p, scope, path)).ToArray(),
                    Order = call.OrderBy.Select(k => (exprs.Compile(k.Expr, scope, path), k.Descending, k.NullsFirst)).ToArray(),
                    Preceding = call.Preceding,
                    Following = call.Following
                };
                switch (call.Function)
                {
                    case "row_number":
                    case "rank":
                    case "dense_rank":
                        if ((call.Function != "row_number") && fn.Order.Length == 0) throw new QueryValidationException($"{call.Function} needs an order.", path);
                        fn.ResultType = DataType.Int64;
                        break;
                    case "lag":
                    case "lead":
                        if (fn.Args.Length == 0 || fn.Args.Length > 3) throw new QueryValidationException($"{call.Function}(value[, offset[, default]])", path);
                        if (fn.Args.Length > 1 && (!fn.Args[1].IsConstant || !fn.Args[1].Type.IsInteger)) throw new QueryValidationException($"{call.Function} offset must be a constant integer.", path);
                        fn.ResultType = fn.Args[0].Type;
                        break;
                    default:
                        if (!Functions.TryGetAggregate(call.Function, out var agg)) throw new QueryValidationException($"Unknown window function '{call.Function}'.", path);
                        fn.Aggregate = agg;
                        fn.ArgType = fn.Args.Length > 0 ? fn.Args[0].Type : null;
                        if (!agg.TryResolve(fn.ArgType, out var rt, out var err)) throw new QueryValidationException($"{call.Name}: {err}", path);
                        fn.ResultType = rt;
                        break;
                }
                fns.Add(fn);
                fields.Add(new QueryField(call.Name, fn.ResultType));
            }
            if (fields.GroupBy(f => f.Name).Any(g => g.Count() > 1)) throw new QueryValidationException("Window output names clash with input fields.", path);
            return new WindowOp(input, fields, fns.ToArray());
        }

        private PhysicalNode Pivot(PivotNode p, QueryEnvironment env, ExprCompiler exprs, string path)
        {
            var input = CompileNode(p.Input, env, path);
            var scope = new Scope(input.Fields);
            var rowIdx = p.Rows.Select(r => scope.Resolve(r, path)).ToArray();
            int colIdx = scope.Resolve(p.Column, path);
            var (fn, arg, argType, result) = ResolveAggregate(p.Aggregate, scope, exprs, path);
            var values = p.Values.Select(v =>
            {
                if (!TypeRules.Comparable(v.Type, input.Fields[colIdx].Type)) throw new QueryValidationException($"Pivot value {DataValues.ToCanonicalString(v.Value)} cannot match {input.Fields[colIdx].Type}.", path);
                return DataValues.TryNormalize(v.Value, input.Fields[colIdx].Type, out var n, out _) ? n : v.Value;
            }).ToArray();
            var fields = rowIdx.Select(i => input.Fields[i].Unqualified(input.Fields[i].BaseName)).ToList();
            fields.AddRange(values.Select(v => new QueryField(DataValues.ToCanonicalString(v) ?? "null", result)));
            if (fields.GroupBy(f => f.Name).Any(g => g.Count() > 1)) throw new QueryValidationException("Pivot output names clash.", path);
            return new PivotOp(input, fields, rowIdx, colIdx, values, fn, arg, argType);
        }

        private PhysicalNode Unpivot(UnpivotNode u, QueryEnvironment env, string path)
        {
            var input = CompileNode(u.Input, env, path);
            var scope = new Scope(input.Fields);
            var cols = u.Columns.Select(c => scope.Resolve(c, path)).ToArray();
            DataType t = input.Fields[cols[0]].Type;
            foreach (var c in cols.Skip(1))
                if (!TypeRules.TryCommon(t, input.Fields[c].Type, out t)) throw new QueryValidationException($"Unpivot columns have no common type.", path);
            var keep = Enumerable.Range(0, input.Fields.Count).Where(i => !cols.Contains(i)).ToArray();
            var fields = keep.Select(i => input.Fields[i].Unqualified(input.Fields[i].BaseName)).ToList();
            fields.Add(new QueryField(u.NameField, DataType.String));
            fields.Add(new QueryField(u.ValueField, t));
            return new UnpivotOp(input, fields, keep, cols, cols.Select(c => input.Fields[c].BaseName).ToArray(), t);
        }

        private PhysicalNode ComputeOperator(ComputeNode n, QueryEnvironment env, string path)
        {
            if (!_context.Operators.TryGet(n.Name, out var op)) throw new QueryValidationException($"Unknown operator '{n.Name}'.", path);
            var d = op.Descriptor;
            _context.Security.Demand(Security.DataAction.Execute, "operator", d.Name);
            if (_context.Security.RequireIsolationForUntrusted && !_context.Security.IsTrusted(d.Name, _context.Operators.IsBuiltIn(d.Name)))
                throw new CapabilityNotSupportedException("isolated-execution", $"operator '{d.Name}' is not trusted and cannot run inside a query; run it as a job on an isolated executor.");
            var parameters = Compute.OperatorRegistry.BindParameters(d, n.ParametersJson.Members.ToDictionary(m => m.Key, m => (object)ParamValue(m.Value)));
            string port = n.Output ?? d.Outputs.FirstOrDefault(o => o.Kind == Compute.PortKind.Table)?.Name
                ?? throw new QueryValidationException($"Operator '{n.Name}' has no table output.", path);
            var inputs = new Dictionary<string, (Compute.PortDescriptor Port, PhysicalNode Table, DataGraph Graph)>(StringComparer.Ordinal);
            foreach (var p in d.Inputs)
            {
                if (!n.InputPorts.TryGetValue(p.Name, out var plan)) { if (p.Optional) continue; throw new QueryValidationException($"Operator '{n.Name}' needs input '{p.Name}'.", path); }
                if (p.Kind == Compute.PortKind.Graph)
                {
                    if (!(plan is ScanNode gs) || !_context.Datasets.TryGet(gs.Dataset, out var ds) || !(ds is DataGraph g))
                        throw new QueryValidationException($"Input '{p.Name}' must be a graph dataset.", path);
                    env.DatasetsRead.Add(g.Name);
                    env.VersionsRead[g.Name] = g.Version;
                    env.Stamps["dataset:" + g.Name] = g.Stamp;
                    inputs[p.Name] = (p, null, g);
                }
                else inputs[p.Name] = (p, CompileNode(plan, env, path + "/" + p.Name), null);
            }
            var schemas = inputs.Where(i => i.Value.Table != null).ToDictionary(i => i.Key, i => ResultSchema(i.Value.Table.Fields));
            // The same policy as jobs (SPEC §17.2, §19): queries never run operators with side
            // effects, and the backend must be one the operator and platform offer under the
            // query's remote-execution permission.
            if (d.HasSideEffects)
                throw new CapabilityNotSupportedException("side-effects", $"operator '{d.Name}' has side effects and cannot run inside a query or view; run it as a job.");
            var exec = new Compute.ExecutionOptions { AllowRemoteExecution = env.Options.AllowRemoteExecution, MemoryBudgetMB = env.Options.MemoryBudgetMB };
            string backend = _context.Jobs.SelectBackend(d, exec);
            // Parameters and fields are checked now (validate/explain), against empty inputs of the right shape.
            var shapes = inputs.ToDictionary(i => i.Key, i => i.Value.Graph != null
                ? Compute.OperatorValue.Of(Compute.GraphInput.From(i.Value.Graph))
                : Compute.OperatorValue.Of(new Compute.RowSet(schemas[i.Key], Array.Empty<object[]>())));
            var precheck = op.Validate(shapes, parameters);
            if (!precheck.IsValid) throw new QueryValidationException($"Operator '{n.Name}': {string.Join(" ", precheck.Errors)}", path);
            Schema outSchema;
            try { outSchema = op.OutputSchema(port, schemas, parameters); }
            catch (DataCoreException ex) { throw new QueryValidationException(ex.Message, path); }
            var fields = outSchema.Fields.Select(f => new QueryField(f.Name, f.Type, null, f)).ToList();
            if (!op.Descriptor.Deterministic) env.NonDeterministic = true;
            return new GeneratorOp("compute", fields, (e, _) =>
            {
                var values = inputs.ToDictionary(i => i.Key, i => i.Value.Graph != null
                    ? Compute.OperatorValue.Of(Compute.GraphInput.From(i.Value.Graph))
                    : Compute.OperatorValue.Of(new Compute.RowSet(ResultSchema(i.Value.Table.Fields), i.Value.Table.Run(e).ToList())));
                var check = op.Validate(values, parameters);
                if (!check.IsValid) throw new QueryExecutionException($"Operator '{n.Name}': {string.Join(" ", check.Errors)}");
                Compute.JobManager.CheckMemory(d, values, exec);
                var ctx = new Compute.OperatorContext(_context, values, parameters, exec, backend, null);
                var result = op.ExecuteAsync(ctx, e.Options.Cancellation).GetAwaiter().GetResult();
                var table = result.Table(port);
                var order = fields.Select(f => table.Schema.IndexOf(f.Name)).ToArray();
                if (order.Any(i => i < 0)) throw new QueryExecutionException($"Operator '{n.Name}' returned fields that differ from its declared output schema.");
                return table.Rows.Select(r => order.Select(i => r[i]).ToArray());
            }, $"{n.Name} → {port}", "operator:" + n.Name, inputs.Values.Where(i => i.Table != null).Select(i => i.Table).ToArray());
        }

        private PhysicalNode Explode(ExplodeNode n, QueryEnvironment env, string path)
        {
            var input = CompileNode(n.Input, env, path + "/input");
            int f = new Scope(input.Fields).Resolve(n.Field, path);
            var src = input.Fields[f];
            bool json = src.Type.IsText;
            if (!json && src.Type.Kind != DataTypeKind.List) throw new QueryValidationException($"Explode needs a list or JSON array field; '{n.Field}' is {src.Type}.", path);
            var elementType = json ? DataType.String : src.Type.Element;
            var fields = input.Fields.Select((x, i) => i == f ? new QueryField(n.As ?? x.BaseName, elementType) : x).ToList();
            if (n.Ordinal != null) fields.Add(new QueryField(n.Ordinal, DataType.Int64));
            return new GeneratorOp("explode", fields, (e, _) => Rows(e), $"explode {n.Field}", "managed", input);

            IEnumerable<object[]> Rows(QueryEnvironment e)
            {
                foreach (var row in input.Run(e))
                {
                    IReadOnlyList<object> items = null;
                    var v = row[f];
                    if (v is IEnumerable<object> list && !(v is string)) items = list.ToList();
                    else if (v is string s && json)
                    {
                        JsonNode node = null;
                        try { node = JsonNode.Parse(s); } catch (FormatException) { }
                        if (node?.Kind == JsonKind.Array) items = node.Items.Select(i => (object)(i.Kind == JsonKind.String ? i.AsString() : i.IsNull ? null : i.ToJson())).ToList();
                    }
                    if (items == null || items.Count == 0)
                    {
                        if (!n.KeepEmpty) continue;
                        var empty = (object[])row.Clone();
                        empty[f] = null;
                        yield return n.Ordinal == null ? empty : empty.Concat(new object[] { null }).ToArray();
                        continue;
                    }
                    for (int i = 0; i < items.Count; i++)
                    {
                        var r = (object[])row.Clone();
                        r[f] = items[i];
                        yield return n.Ordinal == null ? r : r.Concat(new object[] { (long)i }).ToArray();
                    }
                }
            }
        }

        private static IEnumerable<object[]> SampleRows(IEnumerable<object[]> rows, SampleNode n)
        {
            var rng = n.Seed.HasValue ? new Random(n.Seed.Value) : new Random();
            if (n.Fraction.HasValue) return rows.Where(_ => rng.NextDouble() < n.Fraction.Value);
            var reservoir = new List<object[]>();
            long seen = 0, k = n.Count.Value;
            foreach (var r in rows)
            {
                seen++;
                if (reservoir.Count < k) reservoir.Add(r);
                else { long j = (long)(rng.NextDouble() * seen); if (j < k) reservoir[(int)j] = r; }
            }
            return reservoir;
        }

        private static object ParamValue(JsonNode v)
        {
            if (v.Kind == JsonKind.Array) return v.Items.Select(ParamValue).ToList().AsReadOnly();
            return v.Kind == JsonKind.Null ? null : ((LiteralExpr)PlanNode.LiteralFromJson(v)).Value;
        }

        private PhysicalNode Extension(ExtensionOperatorNode x, QueryEnvironment env, string path)
        {
            if (!_operators.TryGetValue(x.Name, out var op))
                throw new CapabilityNotSupportedException("query-operator:" + x.Name, "no operator with this name is registered.");
            var inputs = x.InputNodes.Select((n, i) => CompileNode(n, env, path + "/" + i)).ToArray();
            var fields = op.Describe(inputs.Select(i => i.Fields).ToList(), x.Arguments);
            return new MultiInputOp(x.Name, fields, inputs, (e, rows) => op.Execute(rows, x.Arguments, e.Options.Cancellation));
        }
    }

    /// <summary>Extension operator node with several materialized inputs.</summary>
    internal sealed class MultiInputOp : PhysicalNode
    {
        private readonly Func<QueryEnvironment, IReadOnlyList<IReadOnlyList<object[]>>, IEnumerable<object[]>> _run;
        private readonly string _name;

        public MultiInputOp(string name, IReadOnlyList<QueryField> fields, PhysicalNode[] inputs, Func<QueryEnvironment, IReadOnlyList<IReadOnlyList<object[]>>, IEnumerable<object[]>> run)
            : base("operator", fields, inputs) { _name = name; _run = run; }

        public override string Detail => _name;
        public override string Engine => "extension:" + _name;

        private protected override IEnumerable<object[]> Produce(QueryEnvironment env)
        {
            var inputs = Children.Select(c => (IReadOnlyList<object[]>)c.Run(env).ToList()).ToList();
            foreach (var r in _run(env, inputs))
            {
                if (r.Length != Fields.Count) throw new QueryExecutionException($"Operator '{_name}' produced a row with {r.Length} values for {Fields.Count} fields.");
                yield return r.Select((v, i) => DataValues.Normalize(v, Fields[i].Type)).ToArray();
            }
        }
    }

    /// <summary>A materialized query result (SPEC §4 DataSnapshot of a query).</summary>
    public sealed class QueryResult
    {
        private readonly IReadOnlyList<object[]> _rows;
        private readonly PhysicalNode _plan;

        internal QueryResult(Schema schema, IReadOnlyList<object[]> rows, PhysicalNode plan, QueryEnvironment env, TimeSpan elapsed)
        {
            Schema = schema;
            _rows = rows;
            _plan = plan;
            Elapsed = elapsed;
            ScannedRows = env.ScannedRows;
            IsDeterministic = !env.NonDeterministic;
            UsesRemote = env.UsesRemote;
            DatasetVersions = new Dictionary<string, long>(env.VersionsRead);
            ParameterVersions = new Dictionary<string, long>(env.ParametersRead);
            SelectionVersions = new Dictionary<string, long>(env.SelectionsRead);
            SourcesRead = env.SourcesRead.ToList();
            InputStamps = new Dictionary<string, long>(env.Stamps);
        }

        private QueryResult(QueryResult from, IReadOnlyList<object[]> rows, IReadOnlyDictionary<string, long> versions, IReadOnlyDictionary<string, long> stamps, TimeSpan elapsed)
        {
            Schema = from.Schema; _rows = rows; _plan = from._plan; Elapsed = elapsed; ScannedRows = from.ScannedRows;
            IsDeterministic = from.IsDeterministic; UsesRemote = from.UsesRemote; DatasetVersions = versions;
            ParameterVersions = from.ParameterVersions; SelectionVersions = from.SelectionVersions; SourcesRead = from.SourcesRead; InputStamps = stamps;
        }

        /// <summary>The same result with other rows and input versions (incremental view updates).</summary>
        internal QueryResult With(IReadOnlyList<object[]> rows, IReadOnlyDictionary<string, long> versions, IReadOnlyDictionary<string, long> stamps, TimeSpan elapsed)
            => new QueryResult(this, rows, versions, stamps, elapsed);

        /// <summary>Global stamp of every input the result was computed from (reactive dependency tracking).</summary>
        public IReadOnlyDictionary<string, long> InputStamps { get; }

        /// <summary>Version of each context parameter the query used (reactive dependency tracking).</summary>
        public IReadOnlyDictionary<string, long> ParameterVersions { get; }

        /// <summary>Version of each selection the query used.</summary>
        public IReadOnlyDictionary<string, long> SelectionVersions { get; }

        /// <summary>Registered sources (including views) the query read.</summary>
        public IReadOnlyCollection<string> SourcesRead { get; }

        public Schema Schema { get; }
        public int Count => _rows.Count;
        public TimeSpan Elapsed { get; }
        public long ScannedRows { get; }

        /// <summary>False if a non-deterministic function was used (the result cannot be reproduced exactly).</summary>
        public bool IsDeterministic { get; }

        /// <summary>True when a remote provider computed part of the result.</summary>
        public bool UsesRemote { get; }

        /// <summary>Version of each context dataset that was read (for lineage and staleness checks).</summary>
        public IReadOnlyDictionary<string, long> DatasetVersions { get; }

        public IReadOnlyList<object[]> Rows => _rows;

        public object this[int row, string field] => _rows[row][Schema.IndexOf(field) is int i && i >= 0 ? i : throw new KeyNotFoundException($"No field '{field}'.")];

        /// <summary>One field's values as a typed array (columnar access without per-row lookups, SPEC §18).</summary>
        public T[] Column<T>(string field)
        {
            int i = Schema.IndexOf(field);
            if (i < 0) throw new KeyNotFoundException($"No field '{field}'.");
            var a = new T[_rows.Count];
            for (int r = 0; r < a.Length; r++) a[r] = _rows[r][i] is T v ? v : default;
            return a;
        }

        public object[] Column(string field) => Column<object>(field);

        /// <summary>Rows as dictionaries (convenient, not fast).</summary>
        public IEnumerable<Dictionary<string, object>> ToDictionaries()
            => _rows.Select(r => Schema.Fields.Select((f, i) => (f.Name, r[i])).ToDictionary(x => x.Name, x => x.Item2, StringComparer.Ordinal));

        /// <summary>Operators of the executed plan with rows and timings.</summary>
        public QueryProfile Profile() => _plan.Profile();

        /// <summary>The executed plan with actual row counts per operator.</summary>
        public string Explain()
        {
            var sb = new StringBuilder();
            _plan.Explain(sb, 0, analyze: true);
            return sb.ToString();
        }

        public JsonNode ToJson()
        {
            var rows = JsonNode.Array();
            foreach (var r in _rows)
            {
                var o = JsonNode.Object();
                for (int i = 0; i < Schema.Fields.Count; i++) o.Set(Schema.Fields[i].Name, DataValues.ToJson(r[i], Schema.Fields[i].Type));
                rows.Add(o);
            }
            return JsonNode.Object().Set("schema", Schema.ToJson()).Set("rows", rows);
        }
    }

    /// <summary>A result delivered in batches (SPEC §18 Streaming Results). Enumerate once.</summary>
    public sealed class QueryStream
    {
        private readonly PhysicalNode _plan;
        private readonly QueryEnvironment _env;
        private readonly int _batchSize;

        internal QueryStream(Schema schema, PhysicalNode plan, QueryEnvironment env, int batchSize)
        {
            if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize));
            Schema = schema;
            _plan = plan;
            _env = env;
            _batchSize = batchSize;
        }

        public Schema Schema { get; }

        internal QueryResult ToResult(List<object[]> rows, TimeSpan elapsed) => new QueryResult(Schema, rows, _plan, _env, elapsed);

        /// <summary>
        /// The result as typed column chunks (SPEC §18 列式批量访问): numbers as <c>double[]</c>/<c>long[]</c>,
        /// booleans as <c>bool[]</c>, with a null mask — ready to copy into native buffers or GPU without
        /// boxing per value on the consumer side.
        /// </summary>
        public IEnumerable<ColumnBatch> ColumnBatches()
        {
            if (!_plan.Columnar)
            {
                foreach (var rows in Batches()) yield return ColumnBatch.From(Schema, rows);
                yield break;
            }
            // Straight from the engine's chunks: active rows gathered into batches of the requested size.
            var segments = new List<(Chunk, int, int)>();
            int count = 0;
            long total = 0;
            foreach (var ch in _plan.RunChunks(_env))
            {
                int k = 0;
                while (k < ch.Active)
                {
                    int take = Math.Min(ch.Active - k, _batchSize - count);
                    if ((total += take) > _env.Options.MaxResultRows)
                        throw new QueryLimitException("max_result_rows", _env.Options.MaxResultRows, $"The result has more than {_env.Options.MaxResultRows} rows.");
                    segments.Add((ch, k, k + take));
                    count += take;
                    k += take;
                    if (count == _batchSize) { yield return ColumnBatch.Gather(Schema, segments, count); segments = new List<(Chunk, int, int)>(); count = 0; }
                }
            }
            if (count > 0) yield return ColumnBatch.Gather(Schema, segments, count);
        }

        public IEnumerable<IReadOnlyList<object[]>> Batches()
        {
            var batch = new List<object[]>(_batchSize);
            long total = 0;
            foreach (var r in _plan.Run(_env))
            {
                if (++total > _env.Options.MaxResultRows)
                    throw new QueryLimitException("max_result_rows", _env.Options.MaxResultRows, $"The result has more than {_env.Options.MaxResultRows} rows.");
                batch.Add(r);
                if (batch.Count == _batchSize) { yield return batch; batch = new List<object[]>(_batchSize); }
            }
            if (batch.Count > 0) yield return batch;
        }
    }

    /// <summary>A query's outcome for debugging: plan text, result and profile, or the error.</summary>
    public sealed class QueryDiagnosis
    {
        internal QueryDiagnosis(string plan, QueryResult result, DataCoreException error) { Plan = plan; Result = result; Error = error; }
        public bool Succeeded => Error == null;
        public string Plan { get; }
        public QueryResult Result { get; }
        public QueryProfile Profile => Result?.Profile();
        public DataCoreException Error { get; }
        public string ErrorCode => Error?.Code;
        /// <summary>Where in the plan the error was found (validation errors), e.g. <c>project/filter</c>.</summary>
        public string ErrorPath => (Error as QueryValidationException)?.Path;
        /// <summary>The slowest operators (self time), slowest first.</summary>
        public IReadOnlyList<QueryProfile> Hotspots(int n = 3) => Profile == null ? new List<QueryProfile>() : Profile.All().OrderByDescending(p => p.SelfTime).Take(n).ToList();
    }

    /// <summary>
    /// A chunk of rows in columns (SPEC §18 列式批量访问): what <see cref="QueryStream.ColumnBatches"/> delivers,
    /// and what an <see cref="IColumnarQuerySource"/> hands the engine. Typed accessors (<see cref="Longs"/>,
    /// <see cref="Doubles"/>, <see cref="Bools"/>) copy the column once per batch and return that array on every
    /// call; the engine's own vectors are never exposed.
    /// </summary>
    public sealed class ColumnBatch
    {
        private readonly ColumnVector[] _vectors;
        private readonly Array[] _views;

        internal ColumnBatch(Schema schema, int count, ColumnVector[] vectors)
        {
            Schema = schema;
            Count = count;
            _vectors = vectors;
            _views = new Array[vectors.Length];
        }

        public Schema Schema { get; }
        public int Count { get; }

        /// <summary>
        /// A batch from typed arrays, one per field, at least <paramref name="count"/> long: <c>int[]</c> for int32,
        /// <c>long[]</c> int64, <c>double[]</c> float64 (NaN is missing), <c>decimal[]</c>, <c>bool[]</c>,
        /// <c>DateTimeOffset[]</c> timestamps, <c>string[]</c> text; <c>object[]</c> works for any type.
        /// <paramref name="nulls"/> (optional, per field, may hold nulls) marks missing values.
        /// Typed arrays are taken over, not copied: don't change them after handing them in.
        /// </summary>
        public static ColumnBatch FromColumns(Schema schema, int count, IReadOnlyList<Array> columns, IReadOnlyList<bool[]> nulls = null)
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            if (columns == null || columns.Count != schema.Fields.Count) throw new ArgumentException($"Give one array per field ({schema.Fields.Count}).", nameof(columns));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            var vectors = new ColumnVector[columns.Count];
            for (int c = 0; c < columns.Count; c++)
            {
                var f = schema.Fields[c];
                var a = columns[c] ?? throw new ArgumentException($"No array for field '{f.Name}'.", nameof(columns));
                if (a.Length < count) throw new ArgumentException($"Field '{f.Name}' has {a.Length} values; the batch has {count}.", nameof(columns));
                var mask = nulls != null && c < nulls.Count ? nulls[c] : null;
                var typed = TypedColumn(a, f.Type, count, mask);
                if (typed != null) { vectors[c] = typed; continue; }
                var boxes = new object[count];
                for (int i = 0; i < count; i++)
                {
                    if (mask != null && i < mask.Length && mask[i]) continue;
                    var v = a.GetValue(i);
                    boxes[i] = v is double d && double.IsNaN(d) ? null : DataValues.Normalize(v, f.Type);
                }
                vectors[c] = Columnar.FromBoxes(boxes, f.Type);
            }
            return new ColumnBatch(schema, count, vectors);
        }

        /// <summary>Arrays already in the type's representation become vectors without boxing.</summary>
        private static ColumnVector TypedColumn(Array a, DataType type, int count, bool[] mask)
        {
            bool[] Nulls(Func<int, bool> missing)
            {
                bool[] n = null;
                for (int i = 0; i < count; i++)
                    if ((mask != null && i < mask.Length && mask[i]) || missing(i)) (n ??= new bool[count])[i] = true;
                return n;
            }
            // The batch takes the arrays as they are (no copy), like an Arrow record batch.
            switch (type.Kind)
            {
                case DataTypeKind.Int64 when a is long[] l: return new Vec<long>(count, l, Nulls(_ => false), null);
                case DataTypeKind.Int32 when a is int[] iv: return new Vec<int>(count, iv, Nulls(_ => false), null);
                case DataTypeKind.Float64 when a is double[] d: return new Vec<double>(count, d, Nulls(i => double.IsNaN(d[i]) || double.IsInfinity(d[i])), null);
                case DataTypeKind.Decimal when a is decimal[] m: return new Vec<decimal>(count, m, Nulls(_ => false), null);
                case DataTypeKind.Bool when a is bool[] b: return new Vec<bool>(count, b, Nulls(_ => false), null);
                case DataTypeKind.String when a is string[] s:
                case DataTypeKind.Categorical when a is string[] s2:
                    {
                        var src = (string[])a;
                        var o = new object[count];
                        for (int i = 0; i < count; i++)
                        {
                            if (mask != null && i < mask.Length && mask[i]) continue;
                            var x = src[i];
                            if (x != null && !DataValues.IsWellFormed(x)) throw new DataTypeMismatchException($"Text in row {i} contains an unpaired surrogate (not valid Unicode).");
                            o[i] = x;
                        }
                        return new ObjVec(o);
                    }
            }
            return null;
        }

        /// <summary>Float64/Float32/Decimal columns as doubles (missing: NaN).</summary>
        public double[] Doubles(string field)
        {
            int c = Index(field);
            var k = Schema.Fields[c].Type.Kind;
            if (k != DataTypeKind.Float64 && k != DataTypeKind.Float32 && k != DataTypeKind.Decimal) throw new InvalidOperationException($"'{field}' is not a floating-point column.");
            return (double[])(_views[c] ??= MakeDoubles(_vectors[c]));
        }

        /// <summary>Integer columns as longs.</summary>
        public long[] Longs(string field)
        {
            int c = Index(field);
            var k = Schema.Fields[c].Type.Kind;
            if (k != DataTypeKind.Int32 && k != DataTypeKind.Int64 && k != DataTypeKind.UInt32) throw new InvalidOperationException($"'{field}' is not an integer column.");
            return (long[])(_views[c] ??= MakeLongs(_vectors[c]));
        }

        public bool[] Bools(string field)
        {
            int c = Index(field);
            if (Schema.Fields[c].Type.Kind != DataTypeKind.Bool) throw new InvalidOperationException($"'{field}' is not a bool column.");
            return (bool[])(_views[c] ??= Make(_vectors[c], v => v is bool b && b));
        }

        /// <summary>Decimal columns exactly (no rounding through double).</summary>
        public decimal[] Decimals(string field)
        {
            int c = Index(field);
            if (Schema.Fields[c].Type.Kind != DataTypeKind.Decimal) throw new InvalidOperationException($"'{field}' is not a decimal column.");
            var v = _vectors[c];
            var a = new decimal[Count];
            if (v is Vec<decimal> m) Array.Copy(m.Values, a, Count);
            else for (int i = 0; i < Count; i++) a[i] = v.Get(i) is decimal d ? d : 0m;
            if (v is Vec<decimal> mv && mv.Nulls != null) for (int i = 0; i < Count; i++) if (mv.Nulls[i]) a[i] = 0m;
            return a;
        }

        /// <summary>Any column, values exactly as the result holds them (type and precision kept).</summary>
        public object[] Values(string field) { var v = _vectors[Index(field)]; var a = new object[Count]; for (int i = 0; i < Count; i++) a[i] = v.Get(i); return a; }
        public bool IsNull(string field, int row) => _vectors[Index(field)].IsNull(row);

        internal Chunk ToChunk() => new Chunk(Count, _vectors, null, Count);

        /// <summary>The batch as rows (for consumers that need rows).</summary>
        public List<object[]> ToRows()
        {
            var rows = new List<object[]>(Count);
            var ch = ToChunk();
            for (int i = 0; i < Count; i++) rows.Add(ch.RowAt(i));
            return rows;
        }

        /// <summary>Rows cut into batches of at most <paramref name="size"/> rows.</summary>
        public static IEnumerable<ColumnBatch> Slices(Schema schema, IReadOnlyList<object[]> rows, int size = Chunk.Size)
        {
            for (int i = 0; i < rows.Count; i += size)
            {
                int n = Math.Min(size, rows.Count - i);
                var part = new object[n][];
                for (int k = 0; k < n; k++) part[k] = rows[i + k];
                yield return From(schema, part);
            }
        }

        /// <summary>A batch over boxed per-column values (each array holds the column's values for every row).</summary>
        internal static ColumnBatch FromBoxedColumns(Schema schema, int count, object[][] columns)
        {
            var vectors = new ColumnVector[columns.Length];
            for (int c = 0; c < vectors.Length; c++) vectors[c] = Columnar.FromBoxes(columns[c], schema.Fields[c].Type);
            return new ColumnBatch(schema, count, vectors);
        }

        private int Index(string field) { int i = Schema.IndexOf(field); return i >= 0 ? i : throw new KeyNotFoundException($"No field '{field}'."); }

        private double[] MakeDoubles(ColumnVector v)
        {
            var a = new double[Count];
            if (v is Vec<double> d && d.Nulls == null) { Array.Copy(d.Values, a, Count); return a; }
            for (int i = 0; i < Count; i++) { var x = v.Get(i); a[i] = x == null ? double.NaN : TypeRules.ToDouble(x); }
            return a;
        }

        private long[] MakeLongs(ColumnVector v)
        {
            var a = new long[Count];
            if (v is Vec<long> l && l.Nulls == null) { Array.Copy(l.Values, a, Count); return a; }
            for (int i = 0; i < Count; i++) { var x = v.Get(i); if (x != null) a[i] = Convert.ToInt64(x, System.Globalization.CultureInfo.InvariantCulture); }
            return a;
        }

        private T[] Make<T>(ColumnVector v, Func<object, T> f)
        {
            var a = new T[Count];
            for (int i = 0; i < Count; i++) a[i] = f(v.Get(i));
            return a;
        }

        internal static ColumnBatch From(Schema schema, IReadOnlyList<object[]> rows)
        {
            int n = rows.Count, w = schema.Fields.Count;
            var vectors = new ColumnVector[w];
            for (int c = 0; c < w; c++)
            {
                var boxes = new object[n];
                for (int i = 0; i < n; i++) boxes[i] = rows[i][c];
                vectors[c] = Columnar.FromBoxes(boxes, schema.Fields[c].Type);
            }
            return new ColumnBatch(schema, n, vectors);
        }

        /// <summary>The active rows of consecutive chunk segments, gathered into one compact batch.</summary>
        internal static ColumnBatch Gather(Schema schema, IReadOnlyList<(Chunk Chunk, int From, int To)> segments, int count)
        {
            var vectors = new ColumnVector[schema.Fields.Count];
            for (int c = 0; c < vectors.Length; c++)
            {
                var first = segments.Count > 0 ? segments[0].Chunk.Columns[c] : null;
                vectors[c] = first switch
                {
                    Vec<long> _ => GatherTyped<long>(segments, c, count),
                    Vec<int> _ => GatherTyped<int>(segments, c, count),
                    Vec<double> _ => GatherTyped<double>(segments, c, count),
                    Vec<decimal> _ => GatherTyped<decimal>(segments, c, count),
                    Vec<bool> _ => GatherTyped<bool>(segments, c, count),
                    Vec<DateTimeOffset> _ => GatherTyped<DateTimeOffset>(segments, c, count),
                    _ => null
                } ?? GatherBoxed(segments, c, count, schema.Fields[c].Type);
            }
            return new ColumnBatch(schema, count, vectors);
        }

        private static ColumnVector GatherTyped<T>(IReadOnlyList<(Chunk Chunk, int From, int To)> segments, int c, int count) where T : struct
        {
            var values = new T[count];
            bool[] nulls = null;
            object[] boxes = new object[count];
            bool keepBoxes = true;
            int o = 0;
            foreach (var (ch, from, to) in segments)
            {
                if (!(ch.Columns[c] is Vec<T> v)) return null; // mixed representations: gather boxed
                if (v.Boxes == null) keepBoxes = false;
                for (int k = from; k < to; k++, o++)
                {
                    int i = ch.Row(k);
                    if (v.Nulls != null && v.Nulls[i]) { (nulls ??= new bool[count])[o] = true; continue; }
                    values[o] = v.Values[i];
                    if (keepBoxes) boxes[o] = v.Boxes[i];
                }
            }
            return new Vec<T>(values, nulls, keepBoxes ? boxes : null);
        }

        private static ColumnVector GatherBoxed(IReadOnlyList<(Chunk Chunk, int From, int To)> segments, int c, int count, DataType type)
        {
            var boxes = new object[count];
            int o = 0;
            foreach (var (ch, from, to) in segments)
                for (int k = from; k < to; k++) boxes[o++] = ch.Columns[c].Get(ch.Row(k));
            return Columnar.FromBoxes(boxes, type);
        }
    }

    /// <summary>
    /// A source that can hand the engine its data in columns (SPEC §18, CHECKLIST 9A-04): Parquet, Arrow,
    /// columnar stores. The engine reads the batches straight into its column chunks, without building rows.
    /// </summary>
    public interface IColumnarQuerySource : IQuerySource
    {
        /// <summary>The data in batches (each at most a few thousand rows works best), in the source's row order.</summary>
        IEnumerable<ColumnBatch> ScanColumns(CancellationToken ct);
    }
}
