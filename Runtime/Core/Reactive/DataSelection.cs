using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Reactive
{
    /// <summary>How a selection is defined (SPEC §9.1).</summary>
    public enum SelectionKind
    {
        /// <summary>Nothing selected yet.</summary>
        Empty,
        /// <summary>Specific entities, by stable id.</summary>
        Point,
        /// <summary>Everything matching a condition.</summary>
        Predicate,
        /// <summary>A numeric or temporal interval of one field.</summary>
        Range,
        /// <summary>Graph nodes, edges, a path or a subgraph (by node and edge ids).</summary>
        Graph,
        /// <summary>Union, intersection or difference of other selections.</summary>
        Composite
    }

    public enum CompositeOperator
    {
        Union,
        Intersect,
        Difference
    }

    /// <summary>One recorded change of a selection (SPEC §16 Selection Inspector: "当前选择及其来源").</summary>
    public sealed class SelectionChange
    {
        internal SelectionChange(long version, SelectionKind kind, string source, DateTimeOffset at, string description)
        {
            Version = version;
            Kind = kind;
            Source = source;
            At = at;
            Description = description;
        }

        public long Version { get; }
        public SelectionKind Kind { get; }

        /// <summary>Who made it: a component, <c>user</c>, <c>agent:…</c>, a binding.</summary>
        public string Source { get; }
        public DateTimeOffset At { get; }
        public string Description { get; }
    }

    /// <summary>
    /// A selection of data objects shared across the whole context (SPEC §4, §9): views, scene
    /// bindings and agents read and change the same selection. It refers to data by stable ids or
    /// by an executable condition — never by row position or GameObject instance id.
    /// </summary>
    public sealed class DataSelection
    {
        private readonly object _sync = new object();
        private readonly List<SelectionChange> _history = new List<SelectionChange>();
        private State _state = State.Empty;
        private long _version;

        internal DataSelection(DataContext context, string name, string entityType, string description)
        {
            Context = context;
            Name = name;
            EntityType = entityType;
            Description = description;
        }

        public DataContext Context { get; }
        public string Name { get; }

        /// <summary>
        /// Kind of entity the ids identify (e.g. <c>machine</c>). With identity mappings
        /// (<see cref="EntityIdentity"/>) the selection then applies to every dataset that maps that
        /// entity type, through the mapped field.
        /// </summary>
        public string EntityType { get; }

        public string Description { get; }

        public long Version { get { lock (_sync) return _version; } }

        private long _stamp = DataStamp.Next();

        /// <summary>Global stamp of the current state (see <see cref="DataStamp"/>).</summary>
        public long Stamp { get { lock (_sync) return _stamp; } }
        public SelectionKind Kind { get { lock (_sync) return _state.Kind; } }

        /// <summary>Selected ids (point selections; for graph selections, nodes and edges together).</summary>
        public IReadOnlyCollection<object> Ids { get { lock (_sync) return _state.Ids.Concat(_state.EdgeIds).ToList(); } }

        /// <summary>Selected node ids (graph selections; the ids of a point selection).</summary>
        public IReadOnlyCollection<object> NodeIds { get { lock (_sync) return _state.Ids.ToList(); } }

        /// <summary>Selected edge ids (graph selections).</summary>
        public IReadOnlyCollection<object> EdgeIds { get { lock (_sync) return _state.EdgeIds.ToList(); } }

        public ScalarExpr Predicate { get { lock (_sync) return _state.Predicate; } }
        public string RangeField { get { lock (_sync) return _state.RangeField; } }
        public object RangeMin { get { lock (_sync) return _state.Min; } }
        public object RangeMax { get { lock (_sync) return _state.Max; } }
        public CompositeOperator? Operator { get { lock (_sync) return _state.Kind == SelectionKind.Composite ? _state.Operator : (CompositeOperator?)null; } }
        public IReadOnlyList<DataSelection> Operands { get { lock (_sync) return _state.Operands; } }

        public bool IsEmpty { get { lock (_sync) return _state.Kind == SelectionKind.Empty || ((_state.Kind == SelectionKind.Point || _state.Kind == SelectionKind.Graph) && _state.Ids.Count == 0 && _state.EdgeIds.Count == 0); } }

        public IReadOnlyList<SelectionChange> History { get { lock (_sync) return _history.ToList(); } }

        /// <summary>Raised after every change.</summary>
        public event Action<DataSelection, SelectionChange> Changed;

        // ── Changing the selection ─────────────────────────────────

        /// <summary>Selects exactly these ids (point selection).</summary>
        public void SetIds(params object[] ids) => SetIds((IEnumerable<object>)ids);

        public void SetIds(IEnumerable<object> ids, string source = null)
            => Update(new State(SelectionKind.Point) { Ids = Normalize(ids) }, source, "set ids");

        public void Add(object id, string source = null)
        {
            SelectionChange change;
            lock (_sync)
            {
                var s = _state.Kind == SelectionKind.Point ? _state.CopyIds() : new State(SelectionKind.Point);
                s.Ids.Add(NormalizeId(id));
                change = Apply(s, source, "add " + DataValues.ToCanonicalString(id));
            }
            Raise(change);
        }

        public void Remove(object id, string source = null)
        {
            SelectionChange change;
            lock (_sync)
            {
                if (_state.Kind != SelectionKind.Point) return;
                var s = _state.CopyIds();
                if (!s.Ids.Remove(NormalizeId(id))) return;
                change = Apply(s, source, "remove " + DataValues.ToCanonicalString(id));
            }
            Raise(change);
        }

        /// <summary>Adds the id if absent, removes it if present (click-to-toggle).</summary>
        public void Toggle(object id, string source = null)
        {
            bool present;
            lock (_sync) present = _state.Kind == SelectionKind.Point && _state.Ids.Contains(NormalizeId(id));
            if (present) Remove(id, source); else Add(id, source);
        }

        /// <summary>Everything matching a condition over the selected data's fields.</summary>
        public void SetPredicate(ScalarExpr predicate, string source = null)
            => Update(new State(SelectionKind.Predicate) { Predicate = predicate ?? throw new ArgumentNullException(nameof(predicate)) }, source, "predicate");

        /// <summary>Values of <paramref name="field"/> within [min, max] (either bound may be null: open).</summary>
        public void SetRange(string field, object min, object max, string source = null)
        {
            if (string.IsNullOrEmpty(field)) throw new ArgumentException("A range needs a field.", nameof(field));
            if (min != null && max != null && DataValues.Compare(min, max) > 0) throw new ArgumentException("The range minimum is above its maximum.");
            Update(new State(SelectionKind.Range) { RangeField = field, Min = min, Max = max }, source, $"range {field}");
        }

        /// <summary>Graph nodes and/or edges (a path is its node and edge ids).</summary>
        public void SetGraph(IEnumerable<object> nodeIds, IEnumerable<object> edgeIds = null, string source = null)
            => Update(new State(SelectionKind.Graph) { Ids = Normalize(nodeIds), EdgeIds = Normalize(edgeIds) }, source, "graph");

        /// <summary>Combines other selections; follows their changes.</summary>
        public void SetComposite(CompositeOperator op, IReadOnlyList<DataSelection> operands, string source = null)
        {
            if (operands == null || operands.Count < 2) throw new ArgumentException("A composite needs at least two selections.", nameof(operands));
            if (operands.Any(o => o == this || o.DependsOn(this))) throw new InvalidOperationException("A selection cannot contain itself.");
            foreach (var o in Operands ?? Array.Empty<DataSelection>()) o.Changed -= OnOperandChanged;
            Update(new State(SelectionKind.Composite) { Operator = op, Operands = operands.ToArray() }, source, op.ToString().ToLowerInvariant());
            foreach (var o in operands.Distinct()) o.Changed += OnOperandChanged;
        }

        public void Clear(string source = null) => Update(State.Empty, source, "clear");

        private void OnOperandChanged(DataSelection operand, SelectionChange change)
        {
            bool still;
            lock (_sync) still = _state.Kind == SelectionKind.Composite && _state.Operands.Contains(operand);
            if (!still) { operand.Changed -= OnOperandChanged; return; }
            SelectionChange mine;
            lock (_sync) mine = Apply(_state, change.Source, $"operand '{operand.Name}' changed");
            Raise(mine);
        }

        internal bool DependsOn(DataSelection other)
        {
            var ops = Operands;
            return ops != null && ops.Any(o => o == other || o.DependsOn(other));
        }

        private void Update(State next, string source, string description)
        {
            SelectionChange change;
            lock (_sync) change = Apply(next, source, description);
            Raise(change);
        }

        private SelectionChange Apply(State next, string source, string description)
        {
            _state = next;
            _version++;
            _stamp = DataStamp.Next();
            var change = new SelectionChange(_version, next.Kind, source, DateTimeOffset.UtcNow, description);
            _history.Add(change);
            if (_history.Count > 64) _history.RemoveAt(0);
            return change;
        }

        private void Raise(SelectionChange change)
        {
            var h = Changed;
            if (h == null) return;
            foreach (Action<DataSelection, SelectionChange> d in h.GetInvocationList())
            {
                try { d(this, change); }
                catch (Exception ex) { DataCoreLog.Exception(ex); }
            }
        }

        private static HashSet<object> Normalize(IEnumerable<object> ids)
            => new HashSet<object>((ids ?? Enumerable.Empty<object>()).Where(i => i != null).Select(NormalizeId), ValueEqualityComparer.Instance);

        private static object NormalizeId(object id)
        {
            if (id == null) throw new ArgumentNullException(nameof(id));
            return id is int i ? (long)i : id; // ints and longs are one id space
        }

        // ── Membership ─────────────────────────────────────────────

        /// <summary>
        /// A condition equivalent to "the row is selected", for rows whose identifying field is
        /// <paramref name="field"/> (point/graph/composite) — predicate and range selections use
        /// their own fields. <c>null</c> for an empty selection.
        /// </summary>
        public ScalarExpr ToPredicate(string field, string dataset = null)
        {
            State s;
            lock (_sync) s = _state;
            switch (s.Kind)
            {
                case SelectionKind.Empty: return null;
                case SelectionKind.Point:
                case SelectionKind.Graph:
                    if (field == null) throw new QueryValidationException($"Selection '{Name}' selects ids; say which field holds them.");
                    var all = s.Ids.Concat(s.EdgeIds).ToList();
                    if (all.Count == 0) return null;
                    var convert = EntityType != null && dataset != null ? Context.Identity.Mapping(dataset, EntityType)?.ToFieldValue : null;
                    return new InExpr(new ColumnExpr(field), all.Select(i => (ScalarExpr)new LiteralExpr(convert != null ? convert(i) : i)).ToArray());
                case SelectionKind.Predicate: return s.Predicate;
                case SelectionKind.Range:
                    {
                        ScalarExpr lo = s.Min != null ? new BinaryExpr(BinaryOperator.GreaterOrEqual, new ColumnExpr(s.RangeField), new LiteralExpr(s.Min)) : null;
                        ScalarExpr hi = s.Max != null ? new BinaryExpr(BinaryOperator.LessOrEqual, new ColumnExpr(s.RangeField), new LiteralExpr(s.Max)) : null;
                        return lo == null ? hi ?? new UnaryExpr(UnaryOperator.IsNotNull, new ColumnExpr(s.RangeField)) : hi == null ? lo : new BinaryExpr(BinaryOperator.And, lo, hi);
                    }
                case SelectionKind.Composite:
                    {
                        // An empty operand means "no constraint" (the cross-filter reading of an unbrushed view):
                        // it is the identity of intersection, absorbs union, and as the first operand of a
                        // difference stands for everything.
                        var parts = s.Operands.Select(o => o.ToPredicate(field, dataset)).ToList();
                        switch (s.Operator)
                        {
                            case CompositeOperator.Union:
                                return parts.Any(p => p == null) ? null : parts.Aggregate((a, b) => new BinaryExpr(BinaryOperator.Or, a, b));
                            case CompositeOperator.Intersect:
                                var constrained = parts.Where(p => p != null).ToList();
                                return constrained.Count == 0 ? null : BinaryExpr.AndAll(constrained);
                            default:
                                var rest = parts.Skip(1).Where(p => p != null).Select(p => (ScalarExpr)new UnaryExpr(UnaryOperator.Not, Coalesce(p))).ToList();
                                var head = parts[0] == null ? Enumerable.Empty<ScalarExpr>() : new[] { parts[0] };
                                var all2 = head.Concat(rest).ToList();
                                return all2.Count == 0 ? null : BinaryExpr.AndAll(all2);
                        }
                    }
                default: return null;
            }
        }

        /// <summary>Missing counts as "not matched", so NOT(p) keeps rows where p is missing.</summary>
        private static ScalarExpr Coalesce(ScalarExpr p) => new CallExpr("coalesce", new[] { p, new LiteralExpr(false) });

        // ── Serialization (Named Selection, SPEC §9.1) ─────────────

        public JsonNode ToJson()
        {
            State s;
            lock (_sync) s = _state;
            var o = JsonNode.Object().Set("name", Name).SetIf("entity_type", EntityType).SetIf("description", Description)
                .Set("kind", s.Kind.ToString().ToLowerInvariant());
            switch (s.Kind)
            {
                case SelectionKind.Point:
                    o.Set("ids", Ordered(s.Ids)); break;
                case SelectionKind.Graph:
                    o.Set("nodes", Ordered(s.Ids)).Set("edges", Ordered(s.EdgeIds)); break;
                case SelectionKind.Predicate: o.Set("predicate", s.Predicate.ToJson()); break;
                case SelectionKind.Range:
                    o.Set("field", s.RangeField);
                    if (s.Min != null) o.Set("min", new LiteralExpr(s.Min).ToJson());
                    if (s.Max != null) o.Set("max", new LiteralExpr(s.Max).ToJson());
                    break;
                case SelectionKind.Composite:
                    o.Set("operator", s.Operator.ToString().ToLowerInvariant()).Set("operands", JsonNode.Array(s.Operands.Select(x => JsonNode.From(x.Name)))); break;
            }
            return o;
        }

        /// <summary>Restores state saved by <see cref="ToJson"/> (operands of composites are looked up by name).</summary>
        public void Restore(JsonNode json, string source = "restore")
        {
            switch (json.Required("kind").AsString())
            {
                case "empty": Clear(source); break;
                case "point": SetIds(json.Required("ids").Items.Select(i => ((LiteralExpr)ScalarExpr.FromJson(i)).Value), source); break;
                case "graph":
                    SetGraph(json.Required("nodes").Items.Select(i => ((LiteralExpr)ScalarExpr.FromJson(i)).Value),
                        json.Required("edges").Items.Select(i => ((LiteralExpr)ScalarExpr.FromJson(i)).Value), source);
                    break;
                case "predicate": SetPredicate(ScalarExpr.FromJson(json.Required("predicate")), source); break;
                case "range":
                    SetRange(json.Required("field").AsString(),
                        json.Has("min") ? ((LiteralExpr)ScalarExpr.FromJson(json["min"])).Value : null,
                        json.Has("max") ? ((LiteralExpr)ScalarExpr.FromJson(json["max"])).Value : null, source);
                    break;
                case "composite":
                    SetComposite(ScalarExpr.ParseEnum<CompositeOperator>(json.Required("operator").AsString()),
                        json.Required("operands").Items.Select(n => Context.Selections[n.AsString()]).ToArray(), source);
                    break;
                default: throw new FormatException("Unknown selection kind.");
            }
        }

        private static Serialization.JsonNode Ordered(IEnumerable<object> ids)
            => Serialization.JsonNode.Array(ids.OrderBy(i => i, Comparer<object>.Create(DataValues.Compare)).Select(i => new LiteralExpr(i).ToJson()));

        public override string ToString() => $"{Name}: {Kind} v{Version}";

        private sealed class State
        {
            public static readonly State Empty = new State(SelectionKind.Empty);
            public State(SelectionKind kind) { Kind = kind; }
            public SelectionKind Kind;
            public HashSet<object> Ids = new HashSet<object>(ValueEqualityComparer.Instance);
            public HashSet<object> EdgeIds = new HashSet<object>(ValueEqualityComparer.Instance);
            public ScalarExpr Predicate;
            public string RangeField;
            public object Min, Max;
            public CompositeOperator Operator;
            public DataSelection[] Operands = Array.Empty<DataSelection>();
            public State CopyIds() => new State(SelectionKind.Point) { Ids = new HashSet<object>(Ids, ValueEqualityComparer.Instance) };
        }
    }

    /// <summary>The selections of a context (shared by every view, binding and agent).</summary>
    public sealed class SelectionCollection
    {
        private readonly DataContext _context;
        private readonly Dictionary<string, DataSelection> _items = new Dictionary<string, DataSelection>(StringComparer.Ordinal);

        internal SelectionCollection(DataContext context) { _context = context; }

        /// <summary>Raised after any selection of the context changes.</summary>
        public event Action<DataSelection> AnyChanged;

        public DataSelection Create(string name, string entityType = null, string description = null)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A selection needs a name.", nameof(name));
            if (_context.Parameters.TryGet(name, out _)) throw new InvalidOperationException($"'{name}' is already a parameter; parameters and selections share one namespace in queries.");
            var s = new DataSelection(_context, name, entityType, description);
            s.Changed += (x, _) => AnyChanged?.Invoke(x);
            lock (_items)
            {
                if (_items.ContainsKey(name)) throw new InvalidOperationException($"A selection named '{name}' already exists.");
                _items[name] = s;
            }
            _context.Catalog.Register(new CatalogEntry(ResourceKinds.Selection, "selection:" + name, name, s, description,
                metadata: entityType != null ? new Dictionary<string, string> { ["entity_type"] = entityType } : null));
            return s;
        }

        public bool TryGet(string name, out DataSelection s) { lock (_items) return _items.TryGetValue(name ?? "", out s); }

        public DataSelection this[string name] => TryGet(name, out var s) ? s : throw new ResourceNotFoundException("selection", name);

        public IReadOnlyList<DataSelection> All { get { lock (_items) return _items.Values.OrderBy(s => s.Name, StringComparer.Ordinal).ToList(); } }
    }
}
