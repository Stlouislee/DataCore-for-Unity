using System;
using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Model
{
    /// <summary>Which edges to follow from a node.</summary>
    public enum EdgeDirection
    {
        Out,
        In,
        Both
    }

    /// <summary>
    /// A property graph (SPEC §5.1, §5.4). Nodes are keyed by the node schema's primary key.
    /// Every edge has its own stable id, so several edges — of the same or different types — may
    /// join the same pair of nodes.
    /// </summary>
    public sealed class DataGraph : Dataset
    {
        internal const string NodesCollection = "nodes";
        internal const string EdgesCollection = "edges";

        public const string EdgeIdField = "id";
        public const string EdgeFromField = "from";
        public const string EdgeToField = "to";
        public const string EdgeTypeField = "type";

        internal DataGraph(DataContext context, string id, string name, long version, Schema nodeSchema, Schema edgeSchema)
            : base(context, id, name, version)
        {
            AddCollection(NodesCollection, nodeSchema);
            AddCollection(EdgesCollection, edgeSchema);
        }

        public override DatasetKind Kind => DatasetKind.Graph;

        public Schema NodeSchema => Context.ReadView(this, NodesCollection).Schema;
        public Schema EdgeSchema => Context.ReadView(this, EdgesCollection).Schema;

        /// <summary>Name of the node key field.</summary>
        public string NodeKeyField => NodeSchema.PrimaryKey[0];

        internal static Schema NormalizeNodeSchema(Schema nodeSchema)
        {
            if (nodeSchema == null) return Schema.Builder().Key("id", DataType.String).Build();
            if (nodeSchema.PrimaryKey.Count != 1)
                throw new ArgumentException("A node schema needs exactly one primary-key field (the node id).", nameof(nodeSchema));
            return nodeSchema;
        }

        internal static Schema BuildEdgeSchema(Schema properties)
        {
            var reserved = new[] { EdgeIdField, EdgeFromField, EdgeToField, EdgeTypeField };
            var b = Schema.Builder()
                .Key(EdgeIdField, DataType.String)
                .Add(new Field(EdgeFromField, DataType.String, nullable: false).AsIndexed())
                .Add(new Field(EdgeToField, DataType.String, nullable: false).AsIndexed())
                .Add(new Field(EdgeTypeField, DataType.String).AsIndexed());
            if (properties != null)
            {
                foreach (var f in properties.Fields)
                {
                    if (reserved.Contains(f.Name)) throw new ArgumentException($"Edge property '{f.Name}' is reserved.", nameof(properties));
                    b.Add(f);
                }
            }
            return b.Build();
        }

        // ── Nodes ──────────────────────────────────────────────────

        public int NodeCount => Context.ReadCommittedOrView(this, NodesCollection);
        public int EdgeCount => Context.ReadCommittedOrView(this, EdgesCollection);

        public DataRecord GetNode(object id)
        {
            var view = Context.ReadView(this, NodesCollection);
            return view.TryGet(RecordFactory.NormalizeKey(view.Schema, new[] { id }, Context.Types), out var r) ? r : null;
        }

        public bool HasNode(object id) => GetNode(id) != null;

        /// <summary>All nodes in key order (a snapshot).</summary>
        public IEnumerable<DataRecord> Nodes => Snapshot().Nodes;

        /// <summary>All edges in id order (a snapshot).</summary>
        public IEnumerable<DataRecord> Edges => Snapshot().Edges;

        /// <summary>Adds a node. The node id goes in the key field of <paramref name="properties"/>, or pass it as <paramref name="id"/>.</summary>
        public DataRecord AddNode(object id, IDictionary<string, object> properties = null, WriteOptions options = null)
            => AddNodes(new[] { (id, properties) }, options)[0];

        public IReadOnlyList<DataRecord> AddNodes(IEnumerable<(object Id, IDictionary<string, object> Properties)> nodes, WriteOptions options = null)
        {
            var batch = (nodes ?? throw new ArgumentNullException(nameof(nodes))).Select(n => (n.Id, n.Properties == null ? null : (IDictionary<string, object>)new Dictionary<string, object>(RecordFactory.ToFields(n.Properties).ToDictionary(x => x.Key, x => x.Value), StringComparer.Ordinal))).ToList();
            var result = new List<DataRecord>();
            Context.Write(this, ChangeOperation.Append, options, scope =>
            {
                result.Clear();
                var view = scope.View(NodesCollection);
                foreach (var (id, props) in batch)
                {
                    var record = BuildNode(view, id, props, null);
                    if (view.TryGet(record.Key, out _)) throw new ConstraintViolationException(Name, NodeKeyField, $"node {record.Key} already exists.");
                    RecordFactory.CheckUnique(view, record);
                    view.Put(record);
                    result.Add(record);
                }
            });
            return result;
        }

        /// <summary>Adds the node or replaces its properties entirely.</summary>
        public DataRecord UpsertNode(object id, IDictionary<string, object> properties = null, WriteOptions options = null)
        {
            DataRecord result = null;
            Context.Write(this, ChangeOperation.Upsert, options, scope =>
            {
                result = null;
                var view = scope.View(NodesCollection);
                result = BuildNode(view, id, properties, null);
                RecordFactory.CheckUnique(view, result);
                view.Put(result);
            });
            return result;
        }

        /// <summary>Changes some properties of an existing node.</summary>
        public DataRecord PatchNode(object id, IDictionary<string, object> changes, WriteOptions options = null)
        {
            DataRecord result = null;
            Context.Write(this, ChangeOperation.Patch, options, scope =>
            {
                result = null;
                var view = scope.View(NodesCollection);
                var key = RecordFactory.NormalizeKey(view.Schema, new[] { id }, Context.Types);
                if (!view.TryGet(key, out var current)) throw new ResourceNotFoundException("node", $"{Name}[{key}]");
                result = BuildNode(view, id, changes, current);
                RecordFactory.CheckUnique(view, result);
                view.Put(result);
            });
            return result;
        }

        /// <summary>Removes a node and every edge touching it, atomically.</summary>
        public bool RemoveNode(object id, WriteOptions options = null)
        {
            bool removed = false;
            Context.Write(this, ChangeOperation.Delete, options, scope =>
            {
                removed = false;
                var nodes = scope.View(NodesCollection);
                var key = RecordFactory.NormalizeKey(nodes.Schema, new[] { id }, Context.Types);
                if (!nodes.TryGet(key, out _)) return;
                string nodeId = NodeIdText(key);
                var edges = scope.View(EdgesCollection);
                foreach (var e in EdgesOf(edges, nodeId, EdgeDirection.Both, null).ToList()) edges.Delete(e.Key);
                nodes.Delete(key);
                removed = true;
            });
            return removed;
        }

        private DataRecord BuildNode(CollectionView view, object id, IDictionary<string, object> props, DataRecord existing)
        {
            var schema = view.Schema;
            string keyField = schema.PrimaryKey[0];
            var input = new Dictionary<string, object>(props != null ? RecordFactory.ToFields(props).ToDictionary(p => p.Key, p => p.Value) : new Dictionary<string, object>(), StringComparer.Ordinal);
            if (id != null)
            {
                if (input.TryGetValue(keyField, out var given) && !ValueEqualityComparer.Instance.Equals(
                        DataValues.Normalize(given, schema[keyField].Type, Context.Types), DataValues.Normalize(id, schema[keyField].Type, Context.Types)))
                    throw new ConstraintViolationException(Name, keyField, "the node id argument and the key property disagree.");
                input[keyField] = id;
            }
            var values = RecordFactory.BuildValues(Name, schema, input, existing, Context.Types);
            return new DataRecord(schema, RecordFactory.KeyFromValues(schema, values), values);
        }

        private static string NodeIdText(RowKey key) => DataValues.ToCanonicalString(key.Parts[0]);

        // ── Edges ──────────────────────────────────────────────────

        /// <summary>
        /// Adds an edge between existing nodes and returns it; its id is generated unless given in
        /// <paramref name="properties"/> under <c>"id"</c>.
        /// </summary>
        public DataRecord AddEdge(object from, object to, string type = null, IDictionary<string, object> properties = null, WriteOptions options = null)
            => AddEdges(new[] { (from, to, type, properties) }, options)[0];

        public IReadOnlyList<DataRecord> AddEdges(IEnumerable<(object From, object To, string Type, IDictionary<string, object> Properties)> edges, WriteOptions options = null)
        {
            var batch = (edges ?? throw new ArgumentNullException(nameof(edges))).Select(e => (e.From, e.To, e.Type, e.Properties == null ? null : (IDictionary<string, object>)new Dictionary<string, object>(RecordFactory.ToFields(e.Properties).ToDictionary(x => x.Key, x => x.Value), StringComparer.Ordinal))).ToList();
            var result = new List<DataRecord>();
            Context.Write(this, ChangeOperation.Append, options, scope =>
            {
                result.Clear();
                var nodes = scope.View(NodesCollection);
                var view = scope.View(EdgesCollection);
                foreach (var (from, to, type, props) in batch)
                {
                    var fromKey = RecordFactory.NormalizeKey(nodes.Schema, new[] { from }, Context.Types);
                    var toKey = RecordFactory.NormalizeKey(nodes.Schema, new[] { to }, Context.Types);
                    if (!nodes.TryGet(fromKey, out _)) throw new ConstraintViolationException(Name, EdgeFromField, $"node {fromKey} does not exist.");
                    if (!nodes.TryGet(toKey, out _)) throw new ConstraintViolationException(Name, EdgeToField, $"node {toKey} does not exist.");
                    var input = props != null ? RecordFactory.ToFields(props).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) : new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var reserved in new[] { EdgeFromField, EdgeToField, EdgeTypeField })
                        if (input.ContainsKey(reserved)) throw new ArgumentException($"Pass '{reserved}' as an argument, not as a property.");
                    if (!input.ContainsKey(EdgeIdField) || input[EdgeIdField] == null) input[EdgeIdField] = "e" + view.Committed.NextGeneratedKey().Value;
                    input[EdgeFromField] = NodeIdText(fromKey);
                    input[EdgeToField] = NodeIdText(toKey);
                    input[EdgeTypeField] = type;
                    var values = RecordFactory.BuildValues(Name, view.Schema, input, null, Context.Types);
                    var record = new DataRecord(view.Schema, RecordFactory.KeyFromValues(view.Schema, values), values);
                    if (view.TryGet(record.Key, out _)) throw new ConstraintViolationException(Name, EdgeIdField, $"edge {record.Key} already exists.");
                    RecordFactory.CheckUnique(view, record);
                    view.Put(record);
                    result.Add(record);
                }
            });
            return result;
        }

        public DataRecord GetEdge(string edgeId)
        {
            var view = Context.ReadView(this, EdgesCollection);
            return view.TryGet(new RowKey(edgeId), out var r) ? r : null;
        }

        /// <summary>Changes properties of an edge. Endpoints and type are fixed; remove and re-add to change them.</summary>
        public DataRecord PatchEdge(string edgeId, IDictionary<string, object> changes, WriteOptions options = null)
        {
            DataRecord result = null;
            Context.Write(this, ChangeOperation.Patch, options, scope =>
            {
                result = null;
                var view = scope.View(EdgesCollection);
                if (!view.TryGet(new RowKey(edgeId), out var current)) throw new ResourceNotFoundException("edge", $"{Name}[{edgeId}]");
                var fields = RecordFactory.ToFields(changes);
                foreach (var reserved in new[] { EdgeIdField, EdgeFromField, EdgeToField, EdgeTypeField })
                    if (fields.ContainsKey(reserved)) throw new ArgumentException($"'{reserved}' cannot be patched.");
                var values = RecordFactory.BuildValues(Name, view.Schema, fields, current, Context.Types);
                result = new DataRecord(view.Schema, current.Key, values);
                view.Put(result);
            });
            return result;
        }

        public bool RemoveEdge(string edgeId, WriteOptions options = null)
        {
            bool removed = false;
            Context.Write(this, ChangeOperation.Delete, options, scope =>
            {
                removed = false;
                var view = scope.View(EdgesCollection);
                var key = new RowKey(edgeId);
                if (view.TryGet(key, out _)) { view.Delete(key); removed = true; }
            });
            return removed;
        }

        /// <summary>Edges leaving, entering or touching a node, optionally of one type.</summary>
        public IReadOnlyList<DataRecord> EdgesOf(object node, EdgeDirection direction = EdgeDirection.Both, string type = null)
        {
            var nodes = Context.ReadView(this, NodesCollection);
            string id = NodeIdText(RecordFactory.NormalizeKey(nodes.Schema, new[] { node }, Context.Types));
            return EdgesOf(Context.ReadView(this, EdgesCollection), id, direction, type).ToList();
        }

        /// <summary>All edges from <paramref name="from"/> to <paramref name="to"/> (several, if multi-edges exist).</summary>
        public IReadOnlyList<DataRecord> EdgesBetween(object from, object to, string type = null)
        {
            string toId = DataValues.ToCanonicalString(DataValues.Normalize(to, NodeSchema[NodeKeyField].Type, Context.Types));
            return EdgesOf(from, EdgeDirection.Out, type).Where(e => (string)e[EdgeToField] == toId).ToList();
        }

        /// <summary>Ids of adjacent nodes (distinct, in id order).</summary>
        public IReadOnlyList<string> Neighbors(object node, EdgeDirection direction = EdgeDirection.Both, string type = null)
        {
            var nodes = Context.ReadView(this, NodesCollection);
            string id = NodeIdText(RecordFactory.NormalizeKey(nodes.Schema, new[] { node }, Context.Types));
            return EdgesOf(node, direction, type)
                .SelectMany(e => new[] { (string)e[EdgeFromField], (string)e[EdgeToField] })
                .Where(n => n != id || EdgesOf(node, direction, type).Any(e => (string)e[EdgeFromField] == id && (string)e[EdgeToField] == id))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }

        public int Degree(object node, EdgeDirection direction = EdgeDirection.Both, string type = null) => EdgesOf(node, direction, type).Count;

        private IEnumerable<DataRecord> EdgesOf(CollectionView view, string nodeId, EdgeDirection direction, string type)
        {
            IEnumerable<DataRecord> candidates;
            var tx = Context.CurrentTransaction;
            if (tx != null)
            {
                candidates = view.All();
            }
            else
            {
                candidates = Context.ReadCommitted(() =>
                {
                    var c = view.Committed;
                    var keys = new HashSet<RowKey>();
                    if (direction != EdgeDirection.In) keys.UnionWith(c.FindIndexed(EdgeFromField, nodeId));
                    if (direction != EdgeDirection.Out) keys.UnionWith(c.FindIndexed(EdgeToField, nodeId));
                    return keys.Select(k => c.TryGet(k, out var r) ? r : null).Where(r => r != null).OrderBy(r => r.Key).ToList();
                });
            }
            return candidates.Where(e =>
                (direction != EdgeDirection.In && (string)e[EdgeFromField] == nodeId || direction != EdgeDirection.Out && (string)e[EdgeToField] == nodeId)
                && (type == null || (string)e[EdgeTypeField] == type));
        }

        /// <summary>An immutable view of nodes and edges at one version.</summary>
        public GraphSnapshot Snapshot()
        {
            var tx = Context.CurrentTransaction;
            if (tx != null)
                return new GraphSnapshot(Version, Context.ReadView(this, NodesCollection).All().ToList(), Context.ReadView(this, EdgesCollection).All().ToList());
            return Context.ReadCommitted(() => new GraphSnapshot(Version, Collection(NodesCollection).Snapshot(), Collection(EdgesCollection).Snapshot()));
        }

        public void Rename(string newName)
        {
            if (string.IsNullOrWhiteSpace(newName)) throw new ArgumentException("A dataset needs a name.", nameof(newName));
            Context.UpdateDefinition(this, () => Name = newName);
        }
    }

    /// <summary>Immutable nodes and edges of a graph at one version.</summary>
    public sealed class GraphSnapshot
    {
        internal GraphSnapshot(long version, IReadOnlyCollection<DataRecord> nodes, IReadOnlyCollection<DataRecord> edges)
        {
            Version = version;
            Nodes = nodes;
            Edges = edges;
        }

        public long Version { get; }
        public IReadOnlyCollection<DataRecord> Nodes { get; }
        public IReadOnlyCollection<DataRecord> Edges { get; }
    }
}
