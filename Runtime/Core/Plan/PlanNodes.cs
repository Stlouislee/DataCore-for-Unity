using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Plan
{
    /// <summary>
    /// A node of the logical query plan (SPEC §7.2): a serializable description of a computation
    /// over datasets, independent of how or where it runs. Plans are immutable trees.
    /// </summary>
    public abstract class PlanNode
    {
        /// <summary>Operator name as it appears in JSON (<c>scan</c>, <c>filter</c>, …).</summary>
        public abstract string Operator { get; }

        public virtual IReadOnlyList<PlanNode> Inputs => Array.Empty<PlanNode>();

        public virtual PlanNode WithInputs(IReadOnlyList<PlanNode> inputs) => this;

        /// <summary>Expressions this node evaluates (for traversal: parameters, columns, subqueries).</summary>
        public virtual IEnumerable<ScalarExpr> Expressions => Enumerable.Empty<ScalarExpr>();

        public abstract JsonNode ToJson();

        public string ToJsonText(bool indented = false) => ToJson().ToJson(indented);

        public override string ToString() => ToJsonText();

        /// <summary>This node and all nodes below it (including subqueries), depth-first.</summary>
        public IEnumerable<PlanNode> Descendants()
        {
            yield return this;
            foreach (var i in Inputs)
                foreach (var d in i.Descendants()) yield return d;
            foreach (var e in Expressions)
                foreach (var sub in e.Descendants().SelectMany(x => x.Subqueries))
                    foreach (var d in sub.Descendants()) yield return d;
        }

        /// <summary>Names of the parameters the plan needs.</summary>
        public IReadOnlyList<string> Parameters()
            => Descendants().SelectMany(n => n.Expressions).SelectMany(e => e.ReferencedParameters()).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList();

        /// <summary>Datasets the plan reads.</summary>
        public IReadOnlyList<string> Datasets()
            => Descendants().Select(n => n switch
            {
                ScanNode s => s.Dataset,
                GraphNeighborsNode g => g.Graph,
                ShortestPathNode p => p.Graph,
                PatternMatchNode m => m.Graph,
                _ => null
            }).Where(d => d != null).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();

        public override bool Equals(object obj) => obj is PlanNode p && p.ToJsonText() == ToJsonText();
        public override int GetHashCode() => ToJsonText().GetHashCode();

        // ── JSON ────────────────────────────────────────────────────

        protected JsonNode Head() => JsonNode.Object().Set("operator", Operator);

        public static PlanNode Parse(string json) => FromJson(JsonNode.Parse(json));

        public static PlanNode FromJson(JsonNode n)
        {
            if (n == null || n.IsNull) throw new FormatException("Missing plan node.");
            string op = n.Required("operator").AsString();
            switch (op)
            {
                case "scan": return new ScanNode(n.Required("dataset").AsString(), n.GetString("collection"), n.GetString("alias"));
                case "values":
                    var schema = Schema.FromJson(n.Required("schema"));
                    return new ValuesNode(schema, n.Required("rows").Items.Select(r => schema.Fields.Select(f => DataValues.FromJson(r[f.Name], f.Type)).ToArray()).ToArray());
                case "filter": return new FilterNode(Input(n), ReadPredicate(n.Required("predicate")));
                case "project": return new ProjectNode(Input(n), n.Required("fields").Items.Select(ReadNamed).ToArray());
                case "extend": return new ExtendNode(Input(n), n.Required("fields").Items.Select(NamedExpr.FromJson).ToArray());
                case "aggregate":
                    return new AggregateNode(Input(n),
                        n.Has("groupBy") ? n["groupBy"].Items.Select(ReadNamed).ToArray() : Array.Empty<NamedExpr>(),
                        n.Has("aggregations") ? n["aggregations"].Items.Select(AggregateCall.FromJson).ToArray() : Array.Empty<AggregateCall>());
                case "sort": return new SortNode(Input(n), n.Required("keys").Items.Select(SortKey.FromJson).ToArray());
                case "limit": return new LimitNode(Input(n), n.Has("limit") ? n["limit"].AsInt64() : (long?)null, n.GetInt64("offset"));
                case "distinct": return new DistinctNode(Input(n));
                case "alias": return new AliasNode(Input(n), n.Required("alias").AsString());
                case "join":
                    return new JoinNode(ScalarExpr.ParseEnum<JoinKind>(n.GetString("kind", "inner")), FromJson(n.Required("left")), FromJson(n.Required("right")),
                        n.Has("on") ? ReadPredicate(n["on"]) : null,
                        n.Has("using") ? n["using"].Items.Select(i => i.AsString()).ToArray() : null);
                case "set":
                    return new SetOpNode(ScalarExpr.ParseEnum<SetOperation>(n.Required("kind").AsString()), FromJson(n.Required("left")), FromJson(n.Required("right")), n.GetBoolean("all"));
                case "window": return new WindowNode(Input(n), n.Required("functions").Items.Select(WindowCall.FromJson).ToArray());
                case "pivot":
                    return new PivotNode(Input(n), n.Required("rows").Items.Select(i => i.AsString()).ToArray(), n.Required("column").AsString(),
                        n.Required("values").Items.Select(ScalarExpr.FromJson).Cast<LiteralExpr>().ToArray(), AggregateCall.FromJson(n.Required("aggregate")));
                case "unpivot":
                    return new UnpivotNode(Input(n), n.Required("columns").Items.Select(i => i.AsString()).ToArray(),
                        n.GetString("name_field", "name"), n.GetString("value_field", "value"));
                case "graph_neighbors":
                    return new GraphNeighborsNode(n.Required("graph").AsString(), ScalarExpr.FromJson(n.Required("start")),
                        ScalarExpr.ParseEnum<EdgeDirection>(n.GetString("direction", "out")), n.GetString("edge_type"),
                        (int)n.GetInt64("min_depth", 1), (int)n.GetInt64("max_depth", 1), ScalarExpr.ParseEnum<TraversalOrder>(n.GetString("order", "breadth_first")));
                case "shortest_path":
                    return new ShortestPathNode(n.Required("graph").AsString(), ScalarExpr.FromJson(n.Required("from")), ScalarExpr.FromJson(n.Required("to")),
                        ScalarExpr.ParseEnum<EdgeDirection>(n.GetString("direction", "out")), n.GetString("edge_type"), n.GetString("weight"));
                case "match":
                    return new PatternMatchNode(n.Required("graph").AsString(), n.Required("nodes").Items.Select(PatternNode.FromJson).ToArray(),
                        n.Required("edges").Items.Select(PatternEdge.FromJson).ToArray());
                case "compute":
                    return new ComputeNode(n.Required("name").AsString(),
                        n.Required("inputs").Members.ToDictionary(m => m.Key, m => m.Value.Kind == JsonKind.String ? (PlanNode)new ScanNode(m.Value.AsString()) : FromJson(m.Value)),
                        n["parameters"] ?? JsonNode.Object(), n.GetString("output"));
                case "sample":
                    return new SampleNode(FromJson(n.Required("input")), n.Has("count") ? n.GetInt64("count") : (long?)null,
                        n.Has("fraction") ? n["fraction"].AsDouble() : (double?)null, n.Has("seed") ? (int)n.GetInt64("seed") : (int?)null);
                case "explode":
                    return new ExplodeNode(FromJson(n.Required("input")), n.Required("field").AsString(), n.GetString("as"), n.GetBoolean("keep_empty"), n.GetString("ordinal"));
                case "operator":
                    return new ExtensionOperatorNode(n.Required("name").AsString(),
                        n.Has("inputs") ? n["inputs"].Items.Select(FromJson).ToArray() : Array.Empty<PlanNode>(), n["arguments"] ?? JsonNode.Object());
                default: throw new FormatException($"Unknown plan operator '{op}'.");
            }
        }

        private static PlanNode Input(JsonNode n) => FromJson(n.Required("input"));

        /// <summary>
        /// A predicate: either a full expression, or the compact comparison form of SPEC §7.2
        /// (<c>{"field":"region","op":"eq","parameter":"selected-region"}</c> or <c>"value": …</c>).
        /// </summary>
        internal static ScalarExpr ReadPredicate(JsonNode n)
        {
            if (n.Has("expr")) return ScalarExpr.FromJson(n);
            if (n.Has("and")) return BinaryExpr.AndAll(n["and"].Items.Select(ReadPredicate));
            if (n.Has("or")) return n["or"].Items.Select(ReadPredicate).Aggregate((a, b) => new BinaryExpr(BinaryOperator.Or, a, b));
            if (n.Has("not")) return new UnaryExpr(UnaryOperator.Not, ReadPredicate(n["not"]));
            var field = new ColumnExpr(n.Required("field").AsString());
            string op = n.Required("op").AsString();
            ScalarExpr operand = n.Has("parameter") ? new ParameterExpr(n["parameter"].AsString())
                : n.Has("value") ? LiteralFromJson(n["value"]) : null;
            switch (op)
            {
                case "eq": return new BinaryExpr(BinaryOperator.Equal, field, Need(operand, op));
                case "ne": return new BinaryExpr(BinaryOperator.NotEqual, field, Need(operand, op));
                case "lt": return new BinaryExpr(BinaryOperator.Less, field, Need(operand, op));
                case "le": return new BinaryExpr(BinaryOperator.LessOrEqual, field, Need(operand, op));
                case "gt": return new BinaryExpr(BinaryOperator.Greater, field, Need(operand, op));
                case "ge": return new BinaryExpr(BinaryOperator.GreaterOrEqual, field, Need(operand, op));
                case "like": return new BinaryExpr(BinaryOperator.Like, field, Need(operand, op));
                case "starts_with": return new BinaryExpr(BinaryOperator.StartsWith, field, Need(operand, op));
                case "ends_with": return new BinaryExpr(BinaryOperator.EndsWith, field, Need(operand, op));
                case "contains": return new BinaryExpr(BinaryOperator.Contains, field, Need(operand, op));
                case "is_null": return new UnaryExpr(UnaryOperator.IsNull, field);
                case "is_not_null": return new UnaryExpr(UnaryOperator.IsNotNull, field);
                case "in":
                case "not_in":
                    if (n.Has("parameter")) return new InExpr(field, n["parameter"].AsString(), op == "not_in");
                    return new InExpr(field, n.Required("values").Items.Select(LiteralFromJson).ToArray(), op == "not_in");
                default: throw new FormatException($"Unknown comparison '{op}'.");
            }
        }

        private static ScalarExpr Need(ScalarExpr e, string op) => e ?? throw new FormatException($"Comparison '{op}' needs a 'value' or a 'parameter'.");

        /// <summary>A plain JSON literal (number, string, bool) as a typed literal.</summary>
        internal static ScalarExpr LiteralFromJson(JsonNode v)
        {
            if (v.Kind == JsonKind.Object && v.Has("expr")) return ScalarExpr.FromJson(v);
            switch (v.Kind)
            {
                case JsonKind.Null: return new LiteralExpr(null);
                case JsonKind.Boolean: return new LiteralExpr(v.AsBoolean());
                case JsonKind.String: return new LiteralExpr(v.AsString());
                case JsonKind.Number:
                    var t = v.NumberText;
                    if (t.IndexOfAny(new[] { '.', 'e', 'E' }) < 0 && long.TryParse(t, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long l)) return new LiteralExpr(l);
                    return new LiteralExpr(v.AsDouble());
                default: throw new FormatException("A literal must be a JSON scalar.");
            }
        }

        private static NamedExpr ReadNamed(JsonNode n)
            => n.Kind == JsonKind.String ? new NamedExpr(n.AsString(), new ColumnExpr(n.AsString())) : NamedExpr.FromJson(n);
    }

    /// <summary>An output field computed by an expression.</summary>
    public sealed class NamedExpr
    {
        public NamedExpr(string name, ScalarExpr expr)
        {
            Name = string.IsNullOrEmpty(name) ? throw new ArgumentException("An output field needs a name.", nameof(name)) : name;
            Expr = expr ?? throw new ArgumentNullException(nameof(expr));
        }

        public string Name { get; }
        public ScalarExpr Expr { get; }

        public JsonNode ToJson() => Expr is ColumnExpr c && c.Name == Name ? JsonNode.From(Name) : JsonNode.Object().Set("as", Name).Set("value", Expr.ToJson());

        public static NamedExpr FromJson(JsonNode n)
            => n.Kind == JsonKind.String ? new NamedExpr(n.AsString(), new ColumnExpr(n.AsString())) : new NamedExpr(n.Required("as").AsString(), ScalarExpr.FromJson(n.Required("value")));

        public static implicit operator NamedExpr(string field) => new NamedExpr(field, new ColumnExpr(field));
    }

    // ── Relational operators ───────────────────────────────────────

    /// <summary>Reads a dataset (a table's rows; a graph's <c>nodes</c> or <c>edges</c>).</summary>
    public sealed class ScanNode : PlanNode
    {
        public ScanNode(string dataset, string collection = null, string alias = null)
        {
            Dataset = string.IsNullOrEmpty(dataset) ? throw new ArgumentException("A scan needs a dataset.", nameof(dataset)) : dataset;
            Collection = collection;
            Alias = alias;
        }

        public string Dataset { get; }
        public string Collection { get; }

        /// <summary>Qualifier for this input's fields in joins (<c>alias.field</c>); defaults to the dataset name.</summary>
        public string Alias { get; }

        public override string Operator => "scan";
        public override JsonNode ToJson() => Head().Set("dataset", Dataset).SetIf("collection", Collection).SetIf("alias", Alias);
    }

    /// <summary>Inline rows (for small inputs supplied by an application or agent).</summary>
    public sealed class ValuesNode : PlanNode
    {
        public ValuesNode(Schema schema, IReadOnlyList<object[]> rows)
        {
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            Rows = (rows ?? throw new ArgumentNullException(nameof(rows)))
                .Select(r => r.Length == schema.Fields.Count ? schema.Fields.Select((f, i) => DataValues.Normalize(r[i], f.Type)).ToArray()
                    : throw new ArgumentException("Each row needs one value per schema field.")).ToArray();
        }

        public Schema Schema { get; }
        public IReadOnlyList<object[]> Rows { get; }
        public override string Operator => "values";

        public override JsonNode ToJson()
        {
            var rows = JsonNode.Array();
            foreach (var r in Rows)
            {
                var o = JsonNode.Object();
                for (int i = 0; i < Schema.Fields.Count; i++) o.Set(Schema.Fields[i].Name, DataValues.ToJson(r[i], Schema.Fields[i].Type));
                rows.Add(o);
            }
            return Head().Set("schema", Schema.ToJson()).Set("rows", rows);
        }
    }

    public sealed class FilterNode : PlanNode
    {
        public FilterNode(PlanNode input, ScalarExpr predicate)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            Predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        }

        public PlanNode Input { get; }
        public ScalarExpr Predicate { get; }
        public override string Operator => "filter";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new FilterNode(i[0], Predicate);
        public override IEnumerable<ScalarExpr> Expressions => new[] { Predicate };
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson()).Set("predicate", Predicate.ToJson());
    }

    /// <summary>Selects, renames, computes and casts fields (SPEC §7.1 Projection, Computed Column, Cast).</summary>
    public sealed class ProjectNode : PlanNode
    {
        public ProjectNode(PlanNode input, IReadOnlyList<NamedExpr> fields)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            if (fields == null || fields.Count == 0) throw new ArgumentException("A projection needs at least one field.", nameof(fields));
            var dup = fields.GroupBy(f => f.Name).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) throw new ArgumentException($"Duplicate output field '{dup.Key}'.", nameof(fields));
            Fields = fields;
        }

        public PlanNode Input { get; }
        public IReadOnlyList<NamedExpr> Fields { get; }
        public override string Operator => "project";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new ProjectNode(i[0], Fields);
        public override IEnumerable<ScalarExpr> Expressions => Fields.Select(f => f.Expr);
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson()).Set("fields", JsonNode.Array(Fields.Select(f => f.ToJson())));
    }

    /// <summary>Keeps every input field and appends computed ones (replacing same-named fields).</summary>
    public sealed class ExtendNode : PlanNode
    {
        public ExtendNode(PlanNode input, IReadOnlyList<NamedExpr> fields)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            Fields = fields != null && fields.Count > 0 ? fields : throw new ArgumentException("Extend needs fields.", nameof(fields));
        }

        public PlanNode Input { get; }
        public IReadOnlyList<NamedExpr> Fields { get; }
        public override string Operator => "extend";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new ExtendNode(i[0], Fields);
        public override IEnumerable<ScalarExpr> Expressions => Fields.Select(f => f.Expr);
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson()).Set("fields", JsonNode.Array(Fields.Select(f => JsonNode.Object().Set("as", f.Name).Set("value", f.Expr.ToJson()))));
    }

    /// <summary>One aggregate in an <see cref="AggregateNode"/> or a window/pivot.</summary>
    public sealed class AggregateCall
    {
        public AggregateCall(string function, ScalarExpr argument, string name, bool distinct = false)
        {
            Function = string.IsNullOrEmpty(function) ? throw new ArgumentException("An aggregate needs a function.", nameof(function)) : function.ToLowerInvariant();
            Argument = argument;
            Name = name ?? DefaultName(Function, argument);
            Distinct = distinct;
        }

        public string Function { get; }

        /// <summary>Value aggregated; <c>null</c> for <c>count</c> of rows.</summary>
        public ScalarExpr Argument { get; }

        public string Name { get; }
        public bool Distinct { get; }

        private static string DefaultName(string f, ScalarExpr a) => a is ColumnExpr c ? f + "_" + c.Name : f;

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("function", Function);
            if (Argument is ColumnExpr c) o.Set("field", c.Name);
            else if (Argument != null) o.Set("value", Argument.ToJson());
            o.Set("as", Name);
            if (Distinct) o.Set("distinct", true);
            return o;
        }

        public static AggregateCall FromJson(JsonNode n)
        {
            ScalarExpr arg = n.Has("field") ? new ColumnExpr(n["field"].AsString()) : n.Has("value") ? ScalarExpr.FromJson(n["value"]) : null;
            return new AggregateCall(n.Required("function").AsString(), arg, n.GetString("as"), n.GetBoolean("distinct"));
        }
    }

    /// <summary>GroupBy with aggregates (SPEC §7.1). No group keys: one row over the whole input.</summary>
    public sealed class AggregateNode : PlanNode
    {
        public AggregateNode(PlanNode input, IReadOnlyList<NamedExpr> groupBy, IReadOnlyList<AggregateCall> aggregates)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            GroupBy = groupBy ?? Array.Empty<NamedExpr>();
            Aggregates = aggregates ?? Array.Empty<AggregateCall>();
            if (GroupBy.Count == 0 && Aggregates.Count == 0) throw new ArgumentException("An aggregation needs group keys or aggregates.");
        }

        public PlanNode Input { get; }
        public IReadOnlyList<NamedExpr> GroupBy { get; }
        public IReadOnlyList<AggregateCall> Aggregates { get; }
        public override string Operator => "aggregate";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new AggregateNode(i[0], GroupBy, Aggregates);
        public override IEnumerable<ScalarExpr> Expressions => GroupBy.Select(g => g.Expr).Concat(Aggregates.Where(a => a.Argument != null).Select(a => a.Argument));
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson())
            .Set("groupBy", JsonNode.Array(GroupBy.Select(g => g.ToJson())))
            .Set("aggregations", JsonNode.Array(Aggregates.Select(a => a.ToJson())));
    }

    public sealed class SortKey
    {
        public SortKey(ScalarExpr expr, bool descending = false, bool? nullsFirst = null)
        {
            Expr = expr ?? throw new ArgumentNullException(nameof(expr));
            Descending = descending;
            NullsFirst = nullsFirst ?? !descending; // missing sorts lowest by default
        }

        public ScalarExpr Expr { get; }
        public bool Descending { get; }
        public bool NullsFirst { get; }

        public JsonNode ToJson()
        {
            var o = JsonNode.Object();
            if (Expr is ColumnExpr c) o.Set("field", c.Name); else o.Set("value", Expr.ToJson());
            if (Descending) o.Set("descending", true);
            if (NullsFirst != !Descending) o.Set("nulls_first", NullsFirst);
            return o;
        }

        public static SortKey FromJson(JsonNode n)
        {
            if (n.Kind == JsonKind.String) return new SortKey(new ColumnExpr(n.AsString()));
            var e = n.Has("field") ? new ColumnExpr(n["field"].AsString()) : ScalarExpr.FromJson(n.Required("value"));
            bool desc = n.GetBoolean("descending") || string.Equals(n.GetString("direction"), "desc", StringComparison.OrdinalIgnoreCase);
            return new SortKey(e, desc, n.Has("nulls_first") ? n["nulls_first"].AsBoolean() : (bool?)null);
        }

        public static implicit operator SortKey(string field) => new SortKey(new ColumnExpr(field));
    }

    /// <summary>Orders rows; ties keep input order (stable).</summary>
    public sealed class SortNode : PlanNode
    {
        public SortNode(PlanNode input, IReadOnlyList<SortKey> keys)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            Keys = keys != null && keys.Count > 0 ? keys : throw new ArgumentException("A sort needs at least one key.", nameof(keys));
        }

        public PlanNode Input { get; }
        public IReadOnlyList<SortKey> Keys { get; }
        public override string Operator => "sort";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new SortNode(i[0], Keys);
        public override IEnumerable<ScalarExpr> Expressions => Keys.Select(k => k.Expr);
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson()).Set("keys", JsonNode.Array(Keys.Select(k => k.ToJson())));
    }

    public sealed class LimitNode : PlanNode
    {
        public LimitNode(PlanNode input, long? limit, long offset = 0)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            Limit = limit;
            Offset = offset;
        }

        public PlanNode Input { get; }
        public long? Limit { get; }
        public long Offset { get; }
        public override string Operator => "limit";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new LimitNode(i[0], Limit, Offset);
        public override JsonNode ToJson()
        {
            var o = Head().Set("input", Input.ToJson());
            if (Limit.HasValue) o.Set("limit", Limit.Value);
            if (Offset != 0) o.Set("offset", Offset);
            return o;
        }
    }

    /// <summary>Gives an input a qualifier (<c>alias.field</c>), e.g. a derived table in SQL.</summary>
    public sealed class AliasNode : PlanNode
    {
        public AliasNode(PlanNode input, string alias)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            Alias = string.IsNullOrEmpty(alias) ? throw new ArgumentException("An alias is required.", nameof(alias)) : alias;
        }

        public PlanNode Input { get; }
        public string Alias { get; }
        public override string Operator => "alias";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new AliasNode(i[0], Alias);
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson()).Set("alias", Alias);
    }

    public sealed class DistinctNode : PlanNode
    {
        public DistinctNode(PlanNode input) { Input = input ?? throw new ArgumentNullException(nameof(input)); }
        public PlanNode Input { get; }
        public override string Operator => "distinct";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new DistinctNode(i[0]);
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson());
    }

    public enum JoinKind
    {
        Inner, Left, Right, Full,
        /// <summary>Left rows that have a match (left fields only).</summary>
        Semi,
        /// <summary>Left rows that have no match (left fields only).</summary>
        Anti
    }

    /// <summary>
    /// Joins two inputs on a condition, or on equal values of the <see cref="Using"/> fields.
    /// Output fields keep their names; names present on both sides are qualified with each
    /// side's alias (<c>orders.id</c>, <c>items.id</c>).
    /// </summary>
    public sealed class JoinNode : PlanNode
    {
        public JoinNode(JoinKind kind, PlanNode left, PlanNode right, ScalarExpr on = null, IReadOnlyList<string> usingFields = null)
        {
            Kind = kind;
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Right = right ?? throw new ArgumentNullException(nameof(right));
            On = on;
            Using = usingFields;
            if (on == null && (usingFields == null || usingFields.Count == 0)) throw new ArgumentException("A join needs an 'on' condition or 'using' fields.");
        }

        public JoinKind Kind { get; }
        public PlanNode Left { get; }
        public PlanNode Right { get; }
        public ScalarExpr On { get; }
        public IReadOnlyList<string> Using { get; }
        public override string Operator => "join";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Left, Right };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new JoinNode(Kind, i[0], i[1], On, Using);
        public override IEnumerable<ScalarExpr> Expressions => On != null ? new[] { On } : Array.Empty<ScalarExpr>();

        public override JsonNode ToJson()
        {
            var o = Head().Set("kind", ScalarExpr.Snake(Kind.ToString())).Set("left", Left.ToJson()).Set("right", Right.ToJson());
            if (On != null) o.Set("on", On.ToJson());
            if (Using != null) o.Set("using", JsonNode.Array(Using.Select(JsonNode.From)));
            return o;
        }
    }

    public enum SetOperation
    {
        Union,
        Intersect,
        Difference
    }

    /// <summary>Union / intersect / difference of inputs with the same field names and types.</summary>
    public sealed class SetOpNode : PlanNode
    {
        public SetOpNode(SetOperation kind, PlanNode left, PlanNode right, bool all = false)
        {
            Kind = kind;
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Right = right ?? throw new ArgumentNullException(nameof(right));
            All = all;
        }

        public SetOperation Kind { get; }
        public PlanNode Left { get; }
        public PlanNode Right { get; }

        /// <summary>Keep duplicates (bag semantics).</summary>
        public bool All { get; }

        public override string Operator => "set";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Left, Right };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new SetOpNode(Kind, i[0], i[1], All);

        public override JsonNode ToJson()
        {
            var o = Head().Set("kind", ScalarExpr.Snake(Kind.ToString())).Set("left", Left.ToJson()).Set("right", Right.ToJson());
            if (All) o.Set("all", true);
            return o;
        }
    }

    /// <summary>A window function: ranking, offset, or an aggregate over a frame (SPEC §7.1 窗口计算).</summary>
    public sealed class WindowCall
    {
        /// <param name="function"><c>row_number</c>, <c>rank</c>, <c>dense_rank</c>, <c>lag</c>, <c>lead</c>, or an aggregate.</param>
        /// <param name="preceding">Rows before the current one in the frame; <c>null</c> = unbounded (cumulative).</param>
        /// <param name="following">Rows after the current one in the frame.</param>
        public WindowCall(string name, string function, IReadOnlyList<ScalarExpr> args, IReadOnlyList<ScalarExpr> partitionBy,
            IReadOnlyList<SortKey> orderBy, int? preceding = null, int following = 0)
        {
            Name = string.IsNullOrEmpty(name) ? throw new ArgumentException("A window function needs an output name.", nameof(name)) : name;
            Function = function?.ToLowerInvariant() ?? throw new ArgumentNullException(nameof(function));
            Args = args ?? Array.Empty<ScalarExpr>();
            PartitionBy = partitionBy ?? Array.Empty<ScalarExpr>();
            OrderBy = orderBy ?? Array.Empty<SortKey>();
            if (preceding < 0 || following < 0) throw new ArgumentOutOfRangeException(nameof(preceding), "Frame bounds cannot be negative.");
            Preceding = preceding;
            Following = following;
        }

        public string Name { get; }
        public string Function { get; }
        public IReadOnlyList<ScalarExpr> Args { get; }
        public IReadOnlyList<ScalarExpr> PartitionBy { get; }
        public IReadOnlyList<SortKey> OrderBy { get; }
        public int? Preceding { get; }
        public int Following { get; }

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("as", Name).Set("function", Function)
                .Set("args", JsonNode.Array(Args.Select(a => a.ToJson())))
                .Set("partition_by", JsonNode.Array(PartitionBy.Select(p => p.ToJson())))
                .Set("order_by", JsonNode.Array(OrderBy.Select(k => k.ToJson())));
            if (Preceding.HasValue) o.Set("preceding", Preceding.Value);
            if (Following != 0) o.Set("following", Following);
            return o;
        }

        public static WindowCall FromJson(JsonNode n) => new WindowCall(
            n.Required("as").AsString(), n.Required("function").AsString(),
            n.Has("args") ? n["args"].Items.Select(ScalarExpr.FromJson).ToArray() : null,
            n.Has("partition_by") ? n["partition_by"].Items.Select(p => p.Kind == JsonKind.String ? new ColumnExpr(p.AsString()) : ScalarExpr.FromJson(p)).ToArray() : null,
            n.Has("order_by") ? n["order_by"].Items.Select(SortKey.FromJson).ToArray() : null,
            n.Has("preceding") ? (int)n["preceding"].AsInt64() : (int?)null,
            (int)n.GetInt64("following"));
    }

    /// <summary>Adds window-function fields to each row; row order and count are unchanged.</summary>
    public sealed class WindowNode : PlanNode
    {
        public WindowNode(PlanNode input, IReadOnlyList<WindowCall> functions)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            Functions = functions != null && functions.Count > 0 ? functions : throw new ArgumentException("A window node needs functions.", nameof(functions));
        }

        public PlanNode Input { get; }
        public IReadOnlyList<WindowCall> Functions { get; }
        public override string Operator => "window";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new WindowNode(i[0], Functions);
        public override IEnumerable<ScalarExpr> Expressions => Functions.SelectMany(f => f.Args.Concat(f.PartitionBy).Concat(f.OrderBy.Select(k => k.Expr)));
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson()).Set("functions", JsonNode.Array(Functions.Select(f => f.ToJson())));
    }

    /// <summary>Turns the values of <see cref="Column"/> into fields, one per listed value (SPEC §7.1 Pivot).</summary>
    public sealed class PivotNode : PlanNode
    {
        public PivotNode(PlanNode input, IReadOnlyList<string> rows, string column, IReadOnlyList<LiteralExpr> values, AggregateCall aggregate)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            Rows = rows ?? Array.Empty<string>();
            Column = column ?? throw new ArgumentNullException(nameof(column));
            Values = values != null && values.Count > 0 ? values : throw new ArgumentException("Pivot needs the list of values that become fields (the output schema must be known before running).", nameof(values));
            Aggregate = aggregate ?? throw new ArgumentNullException(nameof(aggregate));
        }

        public PlanNode Input { get; }
        public IReadOnlyList<string> Rows { get; }
        public string Column { get; }
        public IReadOnlyList<LiteralExpr> Values { get; }
        public AggregateCall Aggregate { get; }
        public override string Operator => "pivot";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new PivotNode(i[0], Rows, Column, Values, Aggregate);
        public override IEnumerable<ScalarExpr> Expressions => Aggregate.Argument != null ? new[] { Aggregate.Argument } : Array.Empty<ScalarExpr>();
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson()).Set("rows", JsonNode.Array(Rows.Select(JsonNode.From)))
            .Set("column", Column).Set("values", JsonNode.Array(Values.Select(v => v.ToJson()))).Set("aggregate", Aggregate.ToJson());
    }

    /// <summary>Turns fields into rows of (name, value) (SPEC §7.1 Unpivot).</summary>
    public sealed class UnpivotNode : PlanNode
    {
        public UnpivotNode(PlanNode input, IReadOnlyList<string> columns, string nameField = "name", string valueField = "value")
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            Columns = columns != null && columns.Count > 0 ? columns : throw new ArgumentException("Unpivot needs columns.", nameof(columns));
            NameField = nameField;
            ValueField = valueField;
        }

        public PlanNode Input { get; }
        public IReadOnlyList<string> Columns { get; }
        public string NameField { get; }
        public string ValueField { get; }
        public override string Operator => "unpivot";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new UnpivotNode(i[0], Columns, NameField, ValueField);
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson()).Set("columns", JsonNode.Array(Columns.Select(JsonNode.From)))
            .Set("name_field", NameField).Set("value_field", ValueField);
    }

    // ── Graph operators (SPEC §7.1 图查询) ─────────────────────────

    public enum TraversalOrder
    {
        BreadthFirst,
        DepthFirst
    }

    /// <summary>
    /// Nodes reachable from start nodes within a depth range. Output: <c>node_id</c>,
    /// <c>depth</c>, <c>start_id</c>, <c>via_edge</c> (edge used to reach it), in traversal order.
    /// Each node is reported once, at its first-visited depth.
    /// </summary>
    public sealed class GraphNeighborsNode : PlanNode
    {
        public GraphNeighborsNode(string graph, ScalarExpr start, EdgeDirection direction = EdgeDirection.Out, string edgeType = null,
            int minDepth = 1, int maxDepth = 1, TraversalOrder order = TraversalOrder.BreadthFirst)
        {
            Graph = graph ?? throw new ArgumentNullException(nameof(graph));
            Start = start ?? throw new ArgumentNullException(nameof(start));
            if (minDepth < 0 || maxDepth < minDepth) throw new ArgumentOutOfRangeException(nameof(maxDepth), "Need 0 <= min_depth <= max_depth.");
            Direction = direction;
            EdgeType = edgeType;
            MinDepth = minDepth;
            MaxDepth = maxDepth;
            Order = order;
        }

        public string Graph { get; }

        /// <summary>A node id, a list literal/parameter of ids (via <see cref="InExpr"/> shape is not needed: a list parameter works).</summary>
        public ScalarExpr Start { get; }
        public EdgeDirection Direction { get; }
        public string EdgeType { get; }
        public int MinDepth { get; }
        public int MaxDepth { get; }
        public TraversalOrder Order { get; }
        public override string Operator => "graph_neighbors";
        public override IEnumerable<ScalarExpr> Expressions => new[] { Start };
        public override JsonNode ToJson() => Head().Set("graph", Graph).Set("start", Start.ToJson())
            .Set("direction", ScalarExpr.Snake(Direction.ToString())).SetIf("edge_type", EdgeType)
            .Set("min_depth", MinDepth).Set("max_depth", MaxDepth).Set("order", ScalarExpr.Snake(Order.ToString()));
    }

    /// <summary>
    /// Shortest path between two nodes (fewest edges, or least total <see cref="WeightField"/>
    /// with non-negative weights). Output rows: <c>step</c>, <c>node_id</c>, <c>edge_id</c>
    /// (edge into this node), <c>cost</c> (cumulative). No rows when unreachable.
    /// </summary>
    public sealed class ShortestPathNode : PlanNode
    {
        public ShortestPathNode(string graph, ScalarExpr from, ScalarExpr to, EdgeDirection direction = EdgeDirection.Out, string edgeType = null, string weightField = null)
        {
            Graph = graph ?? throw new ArgumentNullException(nameof(graph));
            From = from ?? throw new ArgumentNullException(nameof(from));
            To = to ?? throw new ArgumentNullException(nameof(to));
            Direction = direction;
            EdgeType = edgeType;
            WeightField = weightField;
        }

        public string Graph { get; }
        public ScalarExpr From { get; }
        public ScalarExpr To { get; }
        public EdgeDirection Direction { get; }
        public string EdgeType { get; }
        public string WeightField { get; }
        public override string Operator => "shortest_path";
        public override IEnumerable<ScalarExpr> Expressions => new[] { From, To };
        public override JsonNode ToJson() => Head().Set("graph", Graph).Set("from", From.ToJson()).Set("to", To.ToJson())
            .Set("direction", ScalarExpr.Snake(Direction.ToString())).SetIf("edge_type", EdgeType).SetIf("weight", WeightField);
    }

    /// <summary>A node variable of a <see cref="PatternMatchNode"/>, with an optional filter on its fields.</summary>
    public sealed class PatternNode
    {
        public PatternNode(string variable, ScalarExpr where = null)
        {
            Variable = variable ?? throw new ArgumentNullException(nameof(variable));
            Where = where;
        }

        public string Variable { get; }

        /// <summary>Predicate over the node's fields (unqualified names).</summary>
        public ScalarExpr Where { get; }

        public JsonNode ToJson() { var o = JsonNode.Object().Set("var", Variable); if (Where != null) o.Set("where", Where.ToJson()); return o; }
        public static PatternNode FromJson(JsonNode n) => new PatternNode(n.Required("var").AsString(), n.Has("where") ? PlanNode.ReadPredicate(n["where"]) : null);
    }

    /// <summary>An edge between two pattern variables.</summary>
    public sealed class PatternEdge
    {
        public PatternEdge(string from, string to, string type = null, string variable = null, EdgeDirection direction = EdgeDirection.Out, ScalarExpr where = null)
        {
            From = from ?? throw new ArgumentNullException(nameof(from));
            To = to ?? throw new ArgumentNullException(nameof(to));
            Type = type;
            Variable = variable;
            Direction = direction;
            Where = where;
        }

        public string From { get; }
        public string To { get; }
        public string Type { get; }
        public string Variable { get; }
        public EdgeDirection Direction { get; }
        public ScalarExpr Where { get; }

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("from", From).Set("to", To).SetIf("type", Type).SetIf("var", Variable)
                .Set("direction", ScalarExpr.Snake(Direction.ToString()));
            if (Where != null) o.Set("where", Where.ToJson());
            return o;
        }

        public static PatternEdge FromJson(JsonNode n) => new PatternEdge(n.Required("from").AsString(), n.Required("to").AsString(), n.GetString("type"),
            n.GetString("var"), ScalarExpr.ParseEnum<EdgeDirection>(n.GetString("direction", "out")), n.Has("where") ? PlanNode.ReadPredicate(n["where"]) : null);
    }

    /// <summary>
    /// Relationship pattern matching (SPEC §7.1 关系模式匹配): binds node and edge variables so
    /// that every listed edge exists. Output fields are <c>var.field</c> for every bound variable.
    /// Distinct node variables bind distinct nodes.
    /// </summary>
    public sealed class PatternMatchNode : PlanNode
    {
        public PatternMatchNode(string graph, IReadOnlyList<PatternNode> nodes, IReadOnlyList<PatternEdge> edges)
        {
            Graph = graph ?? throw new ArgumentNullException(nameof(graph));
            Nodes = nodes != null && nodes.Count > 0 ? nodes : throw new ArgumentException("A pattern needs node variables.", nameof(nodes));
            Edges = edges ?? Array.Empty<PatternEdge>();
            var vars = new HashSet<string>(Nodes.Select(x => x.Variable));
            if (vars.Count != Nodes.Count) throw new ArgumentException("Pattern node variables must be unique.");
            foreach (var e in Edges)
                if (!vars.Contains(e.From) || !vars.Contains(e.To)) throw new ArgumentException($"Edge {e.From}->{e.To} refers to an undeclared node variable.");
        }

        public string Graph { get; }
        public IReadOnlyList<PatternNode> Nodes { get; }
        public IReadOnlyList<PatternEdge> Edges { get; }
        public override string Operator => "match";
        public override IEnumerable<ScalarExpr> Expressions => Nodes.Where(n => n.Where != null).Select(n => n.Where).Concat(Edges.Where(e => e.Where != null).Select(e => e.Where));
        public override JsonNode ToJson() => Head().Set("graph", Graph).Set("nodes", JsonNode.Array(Nodes.Select(n => n.ToJson()))).Set("edges", JsonNode.Array(Edges.Select(e => e.ToJson())));
    }

    /// <summary>
    /// An explicit random sample (SPEC §18 显式采样): <see cref="Count"/> rows (reservoir) or each row
    /// with probability <see cref="Fraction"/>. With a seed the sample is reproducible; without one the
    /// result is marked non-deterministic. Results computed from samples are estimates.
    /// </summary>
    public sealed class SampleNode : PlanNode
    {
        public SampleNode(PlanNode input, long? count = null, double? fraction = null, int? seed = null)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            if (count.HasValue == fraction.HasValue) throw new ArgumentException("Give a count or a fraction.");
            if (count < 0 || fraction < 0 || fraction > 1) throw new ArgumentOutOfRangeException(nameof(count));
            Count = count; Fraction = fraction; Seed = seed;
        }
        public PlanNode Input { get; }
        public long? Count { get; }
        public double? Fraction { get; }
        public int? Seed { get; }
        public override string Operator => "sample";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new SampleNode(i[0], Count, Fraction, Seed);
        public override JsonNode ToJson()
        {
            var o = Head().Set("input", Input.ToJson());
            if (Count.HasValue) o.Set("count", Count.Value);
            if (Fraction.HasValue) o.Set("fraction", JsonNode.From(Fraction.Value));
            if (Seed.HasValue) o.Set("seed", (long)Seed.Value);
            return o;
        }
    }

    /// <summary>
    /// One row per element of a list field (SPEC §7.1 Explode; document arrays): the field — a list
    /// or JSON array text — is replaced by the element (as <see cref="As"/> if given). Rows with an
    /// empty or missing list disappear unless <see cref="KeepEmpty"/>; <see cref="Ordinal"/> adds the position.
    /// </summary>
    public sealed class ExplodeNode : PlanNode
    {
        public ExplodeNode(PlanNode input, string field, string @as = null, bool keepEmpty = false, string ordinal = null)
        {
            Input = input ?? throw new ArgumentNullException(nameof(input));
            Field = field ?? throw new ArgumentNullException(nameof(field));
            As = @as; KeepEmpty = keepEmpty; Ordinal = ordinal;
        }

        public PlanNode Input { get; }
        public string Field { get; }
        public string As { get; }
        public bool KeepEmpty { get; }
        public string Ordinal { get; }
        public override string Operator => "explode";
        public override IReadOnlyList<PlanNode> Inputs => new[] { Input };
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new ExplodeNode(i[0], Field, As, KeepEmpty, Ordinal);
        public override JsonNode ToJson() => Head().Set("input", Input.ToJson()).Set("field", Field).SetIf("as", As).Set("keep_empty", KeepEmpty).SetIf("ordinal", Ordinal);
    }

    /// <summary>
    /// Runs a registered data operator (SPEC §7.3) inside a plan, so operators compose with
    /// queries and views (SPEC §8 Dataflow). Table inputs are plans; a graph input is a scan of a
    /// graph dataset. The node's rows are one table output of the operator.
    /// </summary>
    public sealed class ComputeNode : PlanNode
    {
        public ComputeNode(string name, IReadOnlyDictionary<string, PlanNode> inputs, JsonNode parameters, string output = null)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            InputPorts = inputs ?? throw new ArgumentNullException(nameof(inputs));
            ParametersJson = parameters ?? JsonNode.Object();
            Output = output;
        }

        public string Name { get; }
        public IReadOnlyDictionary<string, PlanNode> InputPorts { get; }
        public JsonNode ParametersJson { get; }

        /// <summary>Output port; <c>null</c> for the operator's first table output.</summary>
        public string Output { get; }

        public override string Operator => "compute";
        public override IReadOnlyList<PlanNode> Inputs => InputPorts.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Value).ToList();

        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i)
        {
            var keys = InputPorts.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
            return new ComputeNode(Name, keys.Select((k, idx) => (k, i[idx])).ToDictionary(x => x.k, x => x.Item2), ParametersJson, Output);
        }

        public override JsonNode ToJson()
        {
            var ins = JsonNode.Object();
            foreach (var k in InputPorts.OrderBy(k => k.Key, StringComparer.Ordinal)) ins.Set(k.Key, k.Value.ToJson());
            return Head().Set("name", Name).Set("inputs", ins).Set("parameters", ParametersJson).SetIf("output", Output);
        }
    }

    /// <summary>A third-party query operator (SPEC §20 <c>IQueryOperator</c>), resolved by name at planning time.</summary>
    public sealed class ExtensionOperatorNode : PlanNode
    {
        public ExtensionOperatorNode(string name, IReadOnlyList<PlanNode> inputs, JsonNode arguments)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            InputNodes = inputs ?? Array.Empty<PlanNode>();
            Arguments = arguments ?? JsonNode.Object();
        }

        public string Name { get; }
        public IReadOnlyList<PlanNode> InputNodes { get; }
        public JsonNode Arguments { get; }
        public override string Operator => "operator";
        public override IReadOnlyList<PlanNode> Inputs => InputNodes;
        public override PlanNode WithInputs(IReadOnlyList<PlanNode> i) => new ExtensionOperatorNode(Name, i, Arguments);
        public override JsonNode ToJson() => Head().Set("name", Name).Set("inputs", JsonNode.Array(InputNodes.Select(i => i.ToJson()))).Set("arguments", Arguments);
    }
}
