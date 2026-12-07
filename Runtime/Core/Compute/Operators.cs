using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Compute
{
    /// <summary>A table passed to or returned from an operator: a schema and rows of normalized values.</summary>
    public sealed class RowSet
    {
        public RowSet(Schema schema, IReadOnlyList<object[]> rows)
        {
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            Rows = rows ?? throw new ArgumentNullException(nameof(rows));
        }

        public Schema Schema { get; }
        public IReadOnlyList<object[]> Rows { get; }
        public int Count => Rows.Count;

        public object this[int row, string field] => Rows[row][Index(field)];

        public int Index(string field)
        {
            int i = Schema.IndexOf(field);
            return i >= 0 ? i : throw new KeyNotFoundException($"No field '{field}'.");
        }

        public IEnumerable<object> Column(string field)
        {
            int i = Index(field);
            return Rows.Select(r => r[i]);
        }

        /// <summary>Non-missing values of a numeric field as doubles.</summary>
        public double[] Numbers(string field)
        {
            int i = Index(field);
            if (!Schema.Fields[i].Type.IsNumeric) throw new OperatorException($"Field '{field}' is {Schema.Fields[i].Type}, not numeric.");
            return Rows.Where(r => r[i] != null).Select(r => TypeRules.ToDouble(r[i])).ToArray();
        }

        public static RowSet From(QueryResult r) => new RowSet(r.Schema, r.Rows);

        public static RowSet From(TableSnapshot s) => new RowSet(s.Schema, s.Records.Select(r => r.Values.ToArray()).ToList());

        public static RowSet Build(Schema schema, IEnumerable<object[]> rows)
            => new RowSet(schema, rows.Select(r => schema.Fields.Select((f, i) => DataValues.Normalize(r[i], f.Type)).ToArray()).ToList());
    }

    /// <summary>A graph passed to an operator: node and edge rows plus the node key field.</summary>
    public sealed class GraphInput
    {
        public GraphInput(RowSet nodes, RowSet edges, string nodeKey)
        {
            Nodes = nodes;
            Edges = edges;
            NodeKey = nodeKey;
        }

        public RowSet Nodes { get; }
        public RowSet Edges { get; }
        public string NodeKey { get; }

        public IEnumerable<string> NodeIds => Nodes.Column(NodeKey).Select(DataValues.ToCanonicalString);

        public IEnumerable<(string Id, string From, string To, string Type, object[] Row)> EdgeList
        {
            get
            {
                int id = Edges.Index(DataGraph.EdgeIdField), f = Edges.Index(DataGraph.EdgeFromField), t = Edges.Index(DataGraph.EdgeToField), ty = Edges.Index(DataGraph.EdgeTypeField);
                return Edges.Rows.Select(r => ((string)r[id], (string)r[f], (string)r[t], (string)r[ty], r));
            }
        }

        public static GraphInput From(DataGraph g)
        {
            var snap = g.Snapshot();
            return new GraphInput(new RowSet(g.NodeSchema, snap.Nodes.Select(n => n.Values.ToArray()).ToList()),
                new RowSet(g.EdgeSchema, snap.Edges.Select(e => e.Values.ToArray()).ToList()), g.NodeKeyField);
        }
    }

    public enum PortKind
    {
        Table,
        Graph,
        Scalar
    }

    /// <summary>An operator input or output.</summary>
    public sealed class PortDescriptor
    {
        public PortDescriptor(string name, PortKind kind, string description = null, bool optional = false, Schema schema = null)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Kind = kind;
            Description = description;
            Optional = optional;
            Schema = schema;
        }

        public string Name { get; }
        public PortKind Kind { get; }
        public string Description { get; }
        public bool Optional { get; }

        /// <summary>For tables: fields the port needs (input) or produces (output), when fixed.</summary>
        public Schema Schema { get; }

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("name", Name).Set("kind", Kind.ToString().ToLowerInvariant()).SetIf("description", Description);
            if (Optional) o.Set("optional", true);
            if (Schema != null) o.Set("schema", Schema.ToJson());
            return o;
        }
    }

    /// <summary>An operator parameter, typed and constrained.</summary>
    public sealed class OperatorParameter
    {
        public OperatorParameter(string name, DataType type, string description = null, bool required = false, object defaultValue = null,
            IEnumerable<object> allowed = null)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Type = type ?? throw new ArgumentNullException(nameof(type));
            Description = description;
            Required = required;
            Default = defaultValue == null ? null : DataValues.Normalize(defaultValue, type);
            Allowed = allowed?.Select(a => DataValues.Normalize(a, type)).ToArray() ?? Array.Empty<object>();
        }

        public string Name { get; }
        public DataType Type { get; }
        public string Description { get; }
        public bool Required { get; }
        public object Default { get; }
        public IReadOnlyList<object> Allowed { get; }

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("name", Name).Set("type", Type.ToJson()).SetIf("description", Description);
            if (Required) o.Set("required", true);
            if (Default != null) o.Set("default", DataValues.ToJson(Default, Type));
            if (Allowed.Count > 0) o.Set("allowed", JsonNode.Array(Allowed.Select(a => DataValues.ToJson(a, Type))));
            return o;
        }
    }

    /// <summary>Rough cost class, for scheduling and for agents choosing what to run.</summary>
    public enum CostHint
    {
        Trivial,
        Linear,
        NLogN,
        Quadratic,
        Expensive
    }

    /// <summary>
    /// Everything a caller (code, editor, agent) needs to know about an operator without running it
    /// (SPEC §7.3): inputs, outputs, parameters, cost, backends, platforms, determinism, side
    /// effects and incremental support.
    /// </summary>
    public sealed class OperatorDescriptor
    {
        public string Name { get; set; }
        public string Version { get; set; } = "1.0";
        public string Description { get; set; }

        /// <summary>Domain such as <c>data-processing</c>, <c>statistics</c>, <c>graph</c>.</summary>
        public string Domain { get; set; }

        public IReadOnlyList<PortDescriptor> Inputs { get; set; } = Array.Empty<PortDescriptor>();
        public IReadOnlyList<PortDescriptor> Outputs { get; set; } = Array.Empty<PortDescriptor>();
        public IReadOnlyList<OperatorParameter> Parameters { get; set; } = Array.Empty<OperatorParameter>();
        public CostHint Cost { get; set; } = CostHint.Linear;

        /// <summary>Execution backends it can use, in preference order (<c>managed</c>, <c>gpu</c>, <c>remote:…</c>).</summary>
        public IReadOnlyList<string> Backends { get; set; } = new[] { "managed" };

        public IReadOnlyList<string> Platforms { get; set; } = new[] { "any" };
        public bool Deterministic { get; set; } = true;

        /// <summary>Writes outside its outputs (files, network, datasets). Such operators need explicit permission.</summary>
        public bool HasSideEffects { get; set; }

        public bool SupportsIncremental { get; set; }

        public JsonNode ToJson() => JsonNode.Object()
            .Set("name", Name).Set("version", Version).SetIf("description", Description).SetIf("domain", Domain)
            .Set("inputs", JsonNode.Array(Inputs.Select(p => p.ToJson())))
            .Set("outputs", JsonNode.Array(Outputs.Select(p => p.ToJson())))
            .Set("parameters", JsonNode.Array(Parameters.Select(p => p.ToJson())))
            .Set("cost", Cost.ToString().ToLowerInvariant())
            .Set("backends", JsonNode.Array(Backends.Select(JsonNode.From)))
            .Set("platforms", JsonNode.Array(Platforms.Select(JsonNode.From)))
            .Set("deterministic", Deterministic).Set("side_effects", HasSideEffects).Set("incremental", SupportsIncremental);
    }

    /// <summary>A value on an operator port.</summary>
    public sealed class OperatorValue
    {
        private OperatorValue(PortKind kind, RowSet table, GraphInput graph, object scalar)
        {
            Kind = kind;
            Table = table;
            Graph = graph;
            Scalar = scalar;
        }

        public PortKind Kind { get; }
        public RowSet Table { get; }
        public GraphInput Graph { get; }
        public object Scalar { get; }

        public static OperatorValue Of(RowSet table) => new OperatorValue(PortKind.Table, table ?? throw new ArgumentNullException(nameof(table)), null, null);
        public static OperatorValue Of(GraphInput graph) => new OperatorValue(PortKind.Graph, null, graph ?? throw new ArgumentNullException(nameof(graph)), null);
        public static OperatorValue OfScalar(object value) => new OperatorValue(PortKind.Scalar, null, null, value);
    }

    public sealed class ValidationResult
    {
        public static readonly ValidationResult Ok = new ValidationResult(Array.Empty<string>());
        public ValidationResult(IReadOnlyList<string> errors) { Errors = errors ?? Array.Empty<string>(); }
        public IReadOnlyList<string> Errors { get; }
        public bool IsValid => Errors.Count == 0;
        public static ValidationResult Fail(params string[] errors) => new ValidationResult(errors);
    }

    /// <summary>Progress reported by a running operator.</summary>
    public readonly struct OperatorProgress
    {
        public OperatorProgress(double fraction, string message = null)
        {
            Fraction = Math.Max(0, Math.Min(1, fraction));
            Message = message;
        }

        public double Fraction { get; }
        public string Message { get; }
    }

    /// <summary>What an operator receives when it runs.</summary>
    public sealed class OperatorContext
    {
        internal OperatorContext(DataContext context, IReadOnlyDictionary<string, OperatorValue> inputs, IReadOnlyDictionary<string, object> parameters,
            ExecutionOptions options, string backend, IProgress<OperatorProgress> progress)
        {
            Context = context;
            Inputs = inputs;
            Parameters = parameters;
            Options = options;
            Backend = backend;
            Progress = progress;
            Random = new Random(options.Seed ?? 0);
        }

        public DataContext Context { get; }
        public IReadOnlyDictionary<string, OperatorValue> Inputs { get; }
        public IReadOnlyDictionary<string, object> Parameters { get; }
        public ExecutionOptions Options { get; }

        /// <summary>The backend chosen for this run.</summary>
        public string Backend { get; }

        public IProgress<OperatorProgress> Progress { get; }

        /// <summary>When a sliced operator should yield (<see cref="ISlicedOperator"/>); never due unless the job runs cooperatively.</summary>
        public OperatorSlicer Slicer { get; internal set; } = OperatorSlicer.Never;

        /// <summary>Seeded from <see cref="ExecutionOptions.Seed"/> (0 by default), so randomized operators are reproducible.</summary>
        public Random Random { get; }

        public RowSet Table(string port) => Inputs.TryGetValue(port, out var v) && v.Kind == PortKind.Table ? v.Table : throw new OperatorException($"Input '{port}' is not a table.");
        public GraphInput Graph(string port) => Inputs.TryGetValue(port, out var v) && v.Kind == PortKind.Graph ? v.Graph : throw new OperatorException($"Input '{port}' is not a graph.");
        public T Param<T>(string name) => Parameters.TryGetValue(name, out var v) && v != null ? (T)v : default;
        public bool HasParam(string name) => Parameters.TryGetValue(name, out var v) && v != null;

        public void Report(double fraction, string message = null) => Progress?.Report(new OperatorProgress(fraction, message));
    }

    public sealed class OperatorResult
    {
        public OperatorResult(IReadOnlyDictionary<string, OperatorValue> outputs, IReadOnlyDictionary<string, object> metrics = null)
        {
            Outputs = outputs ?? throw new ArgumentNullException(nameof(outputs));
            Metrics = metrics ?? new Dictionary<string, object>();
        }

        public IReadOnlyDictionary<string, OperatorValue> Outputs { get; }
        public IReadOnlyDictionary<string, object> Metrics { get; }

        /// <summary>
        /// Optional record-level lineage: per output port, for each output row the indexes of the
        /// rows of the (single) table input it came from (SPEC §13.3 记录级映射).
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<int[]>> RowLineage { get; set; }

        public RowSet Table(string port) => Outputs.TryGetValue(port, out var v) && v.Kind == PortKind.Table ? v.Table : throw new KeyNotFoundException($"No table output '{port}'.");
        public object Scalar(string port) => Outputs.TryGetValue(port, out var v) && v.Kind == PortKind.Scalar ? v.Scalar : throw new KeyNotFoundException($"No scalar output '{port}'.");

        public static OperatorResult Single(string port, RowSet table, IReadOnlyDictionary<string, object> metrics = null)
            => new OperatorResult(new Dictionary<string, OperatorValue> { [port] = OperatorValue.Of(table) }, metrics);
    }

    /// <summary>An operator failed or was misused.</summary>
    public sealed class OperatorException : DataCoreException
    {
        public OperatorException(string message, Exception inner = null) : base(message, inner) { }
        public override string Code => "operator_error";
    }

    /// <summary>
    /// A transformation, computation or analysis over data (SPEC §7.3, extension point
    /// <c>IDataOperator</c>): several typed inputs and outputs, asynchronous and cancellable.
    /// </summary>
    public interface IDataOperator
    {
        OperatorDescriptor Descriptor { get; }

        ValidationResult Validate(IReadOnlyDictionary<string, OperatorValue> inputs, IReadOnlyDictionary<string, object> parameters);

        Task<OperatorResult> ExecuteAsync(OperatorContext context, CancellationToken ct);

        /// <summary>Schema of a table output for the given input schemas (needed to use the operator inside queries and views).</summary>
        Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> inputSchemas, IReadOnlyDictionary<string, object> parameters);
    }

    /// <summary>Convenience base: synchronous <see cref="Execute"/>, descriptor-driven validation.</summary>
    public abstract class OperatorBase : IDataOperator
    {
        public abstract OperatorDescriptor Descriptor { get; }

        public virtual ValidationResult Validate(IReadOnlyDictionary<string, OperatorValue> inputs, IReadOnlyDictionary<string, object> parameters)
        {
            var errors = new List<string>();
            foreach (var p in Descriptor.Inputs)
            {
                if (!inputs.TryGetValue(p.Name, out var v)) { if (!p.Optional) errors.Add($"Missing input '{p.Name}'."); continue; }
                if (v.Kind != p.Kind) { errors.Add($"Input '{p.Name}' must be a {p.Kind.ToString().ToLowerInvariant()}."); continue; }
                if (p.Schema != null && v.Kind == PortKind.Table)
                    foreach (var f in p.Schema.Fields)
                        if (!v.Table.Schema.TryGetField(f.Name, out var have)) errors.Add($"Input '{p.Name}' needs field '{f.Name}'.");
                        else if (f.Type.IsNumeric && !have.Type.IsNumeric) errors.Add($"Input '{p.Name}' field '{f.Name}' must be numeric.");
            }
            foreach (var extra in inputs.Keys.Where(k => Descriptor.Inputs.All(p => p.Name != k))) errors.Add($"Unknown input '{extra}'.");
            errors.AddRange(ValidateMore(inputs, parameters));
            return new ValidationResult(errors);
        }

        /// <summary>Operator-specific checks (e.g. that named fields exist).</summary>
        protected virtual IEnumerable<string> ValidateMore(IReadOnlyDictionary<string, OperatorValue> inputs, IReadOnlyDictionary<string, object> parameters)
            => Enumerable.Empty<string>();

        public virtual Task<OperatorResult> ExecuteAsync(OperatorContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Execute(context, ct));
        }

        protected abstract OperatorResult Execute(OperatorContext context, CancellationToken ct);

        public virtual Schema OutputSchema(string port, IReadOnlyDictionary<string, Schema> inputSchemas, IReadOnlyDictionary<string, object> parameters)
            => Descriptor.Outputs.FirstOrDefault(o => o.Name == port)?.Schema
               ?? throw new OperatorException($"Operator '{Descriptor.Name}' cannot tell the schema of output '{port}' before running.");
    }

    /// <summary>The operators available in a context (SPEC §7.3 registry, §15.1 List/Describe operator).</summary>
    public sealed class OperatorRegistry
    {
        private readonly DataContext _context;
        private readonly Dictionary<string, IDataOperator> _ops = new Dictionary<string, IDataOperator>(StringComparer.Ordinal);

        private readonly HashSet<string> _builtIn = new HashSet<string>(StringComparer.Ordinal);

        internal OperatorRegistry(DataContext context)
        {
            _context = context;
            foreach (var op in BuiltInOperators.All()) { Register(op); _builtIn.Add(op.Descriptor.Name); }
        }

        public bool IsBuiltIn(string name) { lock (_ops) return _builtIn.Contains(name); }

        /// <summary>Operators registered by applications (not built in).</summary>
        public IReadOnlyList<IDataOperator> Custom { get { lock (_ops) return _ops.Values.Where(o => !_builtIn.Contains(o.Descriptor.Name)).ToList(); } }

        public void Register(IDataOperator op)
        {
            if (op == null) throw new ArgumentNullException(nameof(op));
            var d = op.Descriptor;
            if (string.IsNullOrEmpty(d.Name)) throw new ArgumentException("An operator needs a name.");
            lock (_ops)
            {
                if (_ops.ContainsKey(d.Name)) throw new InvalidOperationException($"An operator named '{d.Name}' is already registered.");
                _ops[d.Name] = op;
            }
            _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Operator, d.Name, d.Version, d.Description,
                d.Backends.Concat(d.SupportsIncremental ? new[] { "incremental" } : Array.Empty<string>()), d.Platforms), op);
            _context.Catalog.Register(new CatalogEntry(ResourceKinds.Operator, "operator:" + d.Name, d.Name, op, d.Description,
                d.Domain != null ? new[] { d.Domain } : null, new Dictionary<string, string> { ["descriptor"] = d.ToJson().ToString() }));
        }

        private readonly Dictionary<string, string> _aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["community-detection"] = "label_propagation",
            ["centrality"] = "pagerank",
            ["components"] = "connected_components",
            ["regression"] = "linear_regression"
        };

        /// <summary>Another name for an operator (task-level names such as <c>community-detection</c>).</summary>
        public void Alias(string alias, string operatorName)
        {
            if (!TryGet(operatorName, out var target)) throw new ResourceNotFoundException("operator", operatorName);
            lock (_ops) _aliases[alias] = target.Descriptor.Name;   // aliases of aliases resolve to the operator
        }

        public bool TryGet(string name, out IDataOperator op)
        {
            lock (_ops)
                return _ops.TryGetValue(name ?? "", out op) || (_aliases.TryGetValue(name ?? "", out var real) && _ops.TryGetValue(real, out op));
        }

        public IDataOperator this[string name] => TryGet(name, out var op) ? op : throw new ResourceNotFoundException("operator", name);

        public IReadOnlyList<OperatorDescriptor> List(string domain = null)
        {
            lock (_ops) return _ops.Values.Select(o => o.Descriptor).Where(d => domain == null || d.Domain == domain).OrderBy(d => d.Name, StringComparer.Ordinal).ToList();
        }

        /// <summary>Normalizes parameters against the descriptor: defaults, types, required, allowed values.</summary>
        internal static IReadOnlyDictionary<string, object> BindParameters(OperatorDescriptor d, IReadOnlyDictionary<string, object> given)
        {
            given ??= new Dictionary<string, object>();
            var bound = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var extra in given.Keys.Where(k => d.Parameters.All(p => p.Name != k)))
                throw new OperatorException($"Operator '{d.Name}' has no parameter '{extra}'.");
            foreach (var p in d.Parameters)
            {
                given.TryGetValue(p.Name, out var raw);
                object v;
                if (raw == null) v = p.Default;
                else if (!DataValues.TryNormalize(raw, p.Type, out v, out var err) && !DataValues.TryCast(raw, p.Type, out v, out err))
                    throw new OperatorException($"Parameter '{p.Name}': {err}");
                if (v == null && p.Required) throw new OperatorException($"Parameter '{p.Name}' is required.");
                if (v != null && p.Allowed.Count > 0 && !p.Allowed.Contains(v, ValueEqualityComparer.Instance))
                    throw new OperatorException($"Parameter '{p.Name}' must be one of: {string.Join(", ", p.Allowed.Select(DataValues.ToCanonicalString))}.");
                bound[p.Name] = v;
            }
            return bound;
        }
    }
}
