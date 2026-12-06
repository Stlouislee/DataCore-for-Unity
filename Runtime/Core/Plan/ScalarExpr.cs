using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Plan
{
    /// <summary>Operators of <see cref="BinaryExpr"/>.</summary>
    public enum BinaryOperator
    {
        Add, Subtract, Multiply, Divide, Modulo,
        Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
        And, Or,
        /// <summary>SQL LIKE with <c>%</c> and <c>_</c> (ordinal, case-sensitive).</summary>
        Like,
        StartsWith, EndsWith, Contains
    }

    /// <summary>Operators of <see cref="UnaryExpr"/>.</summary>
    public enum UnaryOperator
    {
        Not,
        Negate,
        IsNull,
        IsNotNull
    }

    /// <summary>
    /// A scalar expression of the query IR: evaluates to one value per row. Immutable and
    /// serializable (<see cref="ToJson"/>/<see cref="FromJson"/>); never contains code.
    /// </summary>
    public abstract class ScalarExpr
    {
        public abstract string Kind { get; }

        public abstract JsonNode ToJson();

        /// <summary>Child expressions (for traversal and rewriting).</summary>
        public virtual IEnumerable<ScalarExpr> Children => Enumerable.Empty<ScalarExpr>();

        /// <summary>Plans nested in this expression (IN / EXISTS subqueries).</summary>
        public virtual IEnumerable<PlanNode> Subqueries => Enumerable.Empty<PlanNode>();

        /// <summary>Returns a copy with children replaced (same order as <see cref="Children"/>).</summary>
        public virtual ScalarExpr WithChildren(IReadOnlyList<ScalarExpr> children) => this;

        /// <summary>This expression and all descendants, depth-first.</summary>
        public IEnumerable<ScalarExpr> Descendants()
        {
            yield return this;
            foreach (var c in Children)
                foreach (var d in c.Descendants())
                    yield return d;
        }

        public IEnumerable<string> ReferencedColumns() => Descendants().OfType<ColumnExpr>().Select(c => c.Name).Distinct();

        public IEnumerable<string> ReferencedParameters() => Descendants().OfType<ParameterExpr>().Select(p => p.Name)
            .Concat(Descendants().OfType<InExpr>().Where(i => i.ListParameter != null).Select(i => i.ListParameter)).Distinct();

        public override string ToString() => ToJson().ToString();

        // ── Construction helpers (also used by the fluent API) ──────

        public static ColumnExpr Col(string name) => new ColumnExpr(name);
        public static LiteralExpr Lit(object value, DataType type = null) => new LiteralExpr(value, type);
        public static ParameterExpr Param(string name) => new ParameterExpr(name);
        public static CallExpr Call(string function, params ScalarExpr[] args) => new CallExpr(function, args);

        public static ScalarExpr operator <(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.Less, a, b);
        public static ScalarExpr operator <=(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.LessOrEqual, a, b);
        public static ScalarExpr operator >(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.Greater, a, b);
        public static ScalarExpr operator >=(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.GreaterOrEqual, a, b);
        public static ScalarExpr operator +(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.Add, a, b);
        public static ScalarExpr operator -(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.Subtract, a, b);
        public static ScalarExpr operator *(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.Multiply, a, b);
        public static ScalarExpr operator /(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.Divide, a, b);
        public static ScalarExpr operator %(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.Modulo, a, b);
        public static ScalarExpr operator &(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.And, a, b);
        public static ScalarExpr operator |(ScalarExpr a, ScalarExpr b) => new BinaryExpr(BinaryOperator.Or, a, b);
        public static ScalarExpr operator !(ScalarExpr a) => new UnaryExpr(UnaryOperator.Not, a);
        public static ScalarExpr operator -(ScalarExpr a) => new UnaryExpr(UnaryOperator.Negate, a);

        public static implicit operator ScalarExpr(string value) => new LiteralExpr(value);
        public static implicit operator ScalarExpr(int value) => new LiteralExpr(value);
        public static implicit operator ScalarExpr(long value) => new LiteralExpr(value);
        public static implicit operator ScalarExpr(double value) => new LiteralExpr(value);
        public static implicit operator ScalarExpr(decimal value) => new LiteralExpr(value);
        public static implicit operator ScalarExpr(bool value) => new LiteralExpr(value);

        /// <summary>Equality (an operator overload would make <c>expr == null</c> build an expression).</summary>
        public ScalarExpr Eq(ScalarExpr other) => new BinaryExpr(BinaryOperator.Equal, this, other);
        public ScalarExpr Ne(ScalarExpr other) => new BinaryExpr(BinaryOperator.NotEqual, this, other);

        public ScalarExpr IsNull() => new UnaryExpr(UnaryOperator.IsNull, this);
        public ScalarExpr IsNotNull() => new UnaryExpr(UnaryOperator.IsNotNull, this);
        public ScalarExpr In(params object[] values) => new InExpr(this, values.Select(v => v as ScalarExpr ?? new LiteralExpr(v)).ToArray());
        public ScalarExpr Like(string pattern) => new BinaryExpr(BinaryOperator.Like, this, new LiteralExpr(pattern));
        public ScalarExpr StartsWith(string prefix) => new BinaryExpr(BinaryOperator.StartsWith, this, new LiteralExpr(prefix));
        public ScalarExpr EndsWith(string suffix) => new BinaryExpr(BinaryOperator.EndsWith, this, new LiteralExpr(suffix));
        public ScalarExpr Contains(string text) => new BinaryExpr(BinaryOperator.Contains, this, new LiteralExpr(text));
        public ScalarExpr CastTo(DataType type) => new CastExpr(this, type);

        public override bool Equals(object obj) => obj is ScalarExpr e && e.ToJson().ToString() == ToJson().ToString();
        public override int GetHashCode() => ToJson().ToString().GetHashCode();

        // ── JSON ────────────────────────────────────────────────────

        public static ScalarExpr FromJson(JsonNode n)
        {
            if (n == null || n.IsNull) throw new FormatException("Missing expression.");
            switch (n.Required("expr").AsString())
            {
                case "literal":
                    var type = DataType.FromJson(n.Required("type"));
                    return new LiteralExpr(DataValues.FromJson(n["value"], type), type);
                case "column": return new ColumnExpr(n.Required("name").AsString());
                case "parameter": return new ParameterExpr(n.Required("name").AsString());
                case "unary": return new UnaryExpr(ParseEnum<UnaryOperator>(n.Required("op").AsString()), FromJson(n.Required("operand")));
                case "binary": return new BinaryExpr(ParseEnum<BinaryOperator>(n.Required("op").AsString()), FromJson(n.Required("left")), FromJson(n.Required("right")));
                case "in":
                    return n.Has("parameter")
                        ? new InExpr(FromJson(n.Required("operand")), n["parameter"].AsString(), n.GetBoolean("negated"))
                        : new InExpr(FromJson(n.Required("operand")), n.Required("values").Items.Select(FromJson).ToArray(), n.GetBoolean("negated"));
                case "in_subquery": return new InSubqueryExpr(FromJson(n.Required("operand")), PlanNode.FromJson(n.Required("query")), n.GetBoolean("negated"));
                case "exists": return new ExistsExpr(PlanNode.FromJson(n.Required("query")), n.GetBoolean("negated"));
                case "call": return new CallExpr(n.Required("function").AsString(), n.Has("args") ? n["args"].Items.Select(FromJson).ToArray() : Array.Empty<ScalarExpr>());
                case "case":
                    return new CaseExpr(n.Required("when").Items.Select(w => (FromJson(w.Required("if")), FromJson(w.Required("then")))).ToArray(),
                        n.Has("else") ? FromJson(n["else"]) : null);
                case "cast": return new CastExpr(FromJson(n.Required("operand")), DataType.FromJson(n.Required("type")));
                case "selection": return new SelectionExpr(n.Required("name").AsString(), n.GetString("field"), n.GetBoolean("empty_matches", true));
                default: throw new FormatException($"Unknown expression kind '{n["expr"].AsString()}'.");
            }
        }

        internal static T ParseEnum<T>(string text) where T : struct
        {
            foreach (T v in Enum.GetValues(typeof(T)))
                if (string.Equals(Snake(v.ToString()), text, StringComparison.Ordinal) || string.Equals(v.ToString(), text, StringComparison.OrdinalIgnoreCase)) return v;
            throw new FormatException($"Unknown {typeof(T).Name} '{text}'.");
        }

        internal static string Snake(string pascal)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < pascal.Length; i++)
            {
                if (char.IsUpper(pascal[i]) && i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(pascal[i]));
            }
            return sb.ToString();
        }
    }

    public sealed class LiteralExpr : ScalarExpr
    {
        /// <param name="type">Type of the literal; inferred from the CLR value when omitted.</param>
        public LiteralExpr(object value, DataType type = null)
        {
            Type = type ?? InferType(value);
            Value = DataValues.Normalize(value, Type);
        }

        public object Value { get; }
        public DataType Type { get; }
        public override string Kind => "literal";

        public override JsonNode ToJson() => JsonNode.Object().Set("expr", "literal").Set("type", Type.ToJson()).Set("value", DataValues.ToJson(Value, Type));

        internal static DataType InferType(object value)
        {
            switch (value)
            {
                case null: return DataType.Null;
                case bool _: return DataType.Bool;
                case int _: case short _: case byte _: case sbyte _: case ushort _: return DataType.Int32;
                case long _: return DataType.Int64;
                case uint _: return DataType.UInt32;
                case ulong _: return DataType.UInt64;
                case float _: return DataType.Float32;
                case double _: return DataType.Float64;
                case decimal _: return DataType.Decimal;
                case string _: case char _: return DataType.String;
                case DcDate _: return DataType.Date;
                case DcTime _: return DataType.Time;
                case DateTimeOffset _: case DateTime _: return DataType.Timestamp;
                case TimeSpan _: return DataType.Duration;
                case Guid _: return DataType.Uuid;
                case EntityId _: return DataType.EntityId;
                case byte[] _: return DataType.Binary;
                case Coordinate _: return DataType.Coordinate;
                case AroAro.DataCore.Models.Geometry _: return DataType.Geometry;
                case BlobRef _: return DataType.BlobRef;
                case System.Collections.Generic.IEnumerable<object> list:
                    // A list's element type from its values (numbers widen to float64 when mixed).
                    var types = list.Where(x => x != null).Select(InferType).Distinct().ToList();
                    if (types.Count == 0) return DataType.ListOf(DataType.Null);
                    if (types.Count == 1) return DataType.ListOf(types[0]);
                    if (types.All(t => t.IsNumeric)) return DataType.ListOf(DataType.Float64);
                    throw new ArgumentException("A list literal mixes types; pass the type explicitly.");
                default: throw new ArgumentException($"Cannot infer a data type for {value.GetType().Name}; pass the type explicitly.");
            }
        }
    }

    /// <summary>Reference to an input field, by name (optionally qualified as <c>alias.field</c>).</summary>
    public sealed class ColumnExpr : ScalarExpr
    {
        public ColumnExpr(string name)
        {
            Name = string.IsNullOrEmpty(name) ? throw new ArgumentException("A column reference needs a name.", nameof(name)) : name;
        }

        public string Name { get; }
        public override string Kind => "column";
        public override JsonNode ToJson() => JsonNode.Object().Set("expr", "column").Set("name", Name);
    }

    /// <summary>A value supplied at execution time (SPEC §7.2 parameterized query; §8 DataParameter).</summary>
    public sealed class ParameterExpr : ScalarExpr
    {
        public ParameterExpr(string name)
        {
            Name = string.IsNullOrEmpty(name) ? throw new ArgumentException("A parameter needs a name.", nameof(name)) : name;
        }

        public string Name { get; }
        public override string Kind => "parameter";
        public override JsonNode ToJson() => JsonNode.Object().Set("expr", "parameter").Set("name", Name);
    }

    public sealed class UnaryExpr : ScalarExpr
    {
        public UnaryExpr(UnaryOperator op, ScalarExpr operand)
        {
            Operator = op;
            Operand = operand ?? throw new ArgumentNullException(nameof(operand));
        }

        public UnaryOperator Operator { get; }
        public ScalarExpr Operand { get; }
        public override string Kind => "unary";
        public override IEnumerable<ScalarExpr> Children => new[] { Operand };
        public override ScalarExpr WithChildren(IReadOnlyList<ScalarExpr> c) => new UnaryExpr(Operator, c[0]);
        public override JsonNode ToJson() => JsonNode.Object().Set("expr", "unary").Set("op", Snake(Operator.ToString())).Set("operand", Operand.ToJson());
    }

    public sealed class BinaryExpr : ScalarExpr
    {
        public BinaryExpr(BinaryOperator op, ScalarExpr left, ScalarExpr right)
        {
            Operator = op;
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Right = right ?? throw new ArgumentNullException(nameof(right));
        }

        public BinaryOperator Operator { get; }
        public ScalarExpr Left { get; }
        public ScalarExpr Right { get; }
        public override string Kind => "binary";
        public override IEnumerable<ScalarExpr> Children => new[] { Left, Right };
        public override ScalarExpr WithChildren(IReadOnlyList<ScalarExpr> c) => new BinaryExpr(Operator, c[0], c[1]);
        public override JsonNode ToJson() => JsonNode.Object().Set("expr", "binary").Set("op", Snake(Operator.ToString())).Set("left", Left.ToJson()).Set("right", Right.ToJson());

        /// <summary>Splits an AND chain into its conjuncts.</summary>
        public static IEnumerable<ScalarExpr> Conjuncts(ScalarExpr e)
        {
            if (e is BinaryExpr b && b.Operator == BinaryOperator.And)
                return Conjuncts(b.Left).Concat(Conjuncts(b.Right));
            return new[] { e };
        }

        public static ScalarExpr AndAll(IEnumerable<ScalarExpr> parts)
        {
            ScalarExpr result = null;
            foreach (var p in parts) result = result == null ? p : new BinaryExpr(BinaryOperator.And, result, p);
            return result;
        }
    }

    /// <summary><c>operand IN (values…)</c>, or IN a list-valued parameter (e.g. a selection's ids).</summary>
    public sealed class InExpr : ScalarExpr
    {
        public InExpr(ScalarExpr operand, IReadOnlyList<ScalarExpr> values, bool negated = false)
        {
            Operand = operand ?? throw new ArgumentNullException(nameof(operand));
            Values = values ?? throw new ArgumentNullException(nameof(values));
            Negated = negated;
        }

        public InExpr(ScalarExpr operand, string listParameter, bool negated = false)
        {
            Operand = operand ?? throw new ArgumentNullException(nameof(operand));
            Values = Array.Empty<ScalarExpr>();
            ListParameter = listParameter ?? throw new ArgumentNullException(nameof(listParameter));
            Negated = negated;
        }

        public ScalarExpr Operand { get; }
        public IReadOnlyList<ScalarExpr> Values { get; }

        /// <summary>Name of a parameter whose value is a list, used instead of <see cref="Values"/>.</summary>
        public string ListParameter { get; }
        public bool Negated { get; }
        public override string Kind => "in";
        public override IEnumerable<ScalarExpr> Children => new[] { Operand }.Concat(Values);

        public override ScalarExpr WithChildren(IReadOnlyList<ScalarExpr> c)
            => ListParameter != null ? new InExpr(c[0], ListParameter, Negated) : new InExpr(c[0], c.Skip(1).ToArray(), Negated);

        public override JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("expr", "in").Set("operand", Operand.ToJson());
            if (ListParameter != null) o.Set("parameter", ListParameter);
            else o.Set("values", JsonNode.Array(Values.Select(v => v.ToJson())));
            if (Negated) o.Set("negated", true);
            return o;
        }
    }

    public sealed class InSubqueryExpr : ScalarExpr
    {
        public InSubqueryExpr(ScalarExpr operand, PlanNode query, bool negated = false)
        {
            Operand = operand ?? throw new ArgumentNullException(nameof(operand));
            Query = query ?? throw new ArgumentNullException(nameof(query));
            Negated = negated;
        }

        public ScalarExpr Operand { get; }
        public PlanNode Query { get; }
        public bool Negated { get; }
        public override string Kind => "in_subquery";
        public override IEnumerable<ScalarExpr> Children => new[] { Operand };
        public override IEnumerable<PlanNode> Subqueries => new[] { Query };
        public override ScalarExpr WithChildren(IReadOnlyList<ScalarExpr> c) => new InSubqueryExpr(c[0], Query, Negated);
        public override JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("expr", "in_subquery").Set("operand", Operand.ToJson()).Set("query", Query.ToJson());
            if (Negated) o.Set("negated", true);
            return o;
        }
    }

    public sealed class ExistsExpr : ScalarExpr
    {
        public ExistsExpr(PlanNode query, bool negated = false)
        {
            Query = query ?? throw new ArgumentNullException(nameof(query));
            Negated = negated;
        }

        public PlanNode Query { get; }
        public bool Negated { get; }
        public override string Kind => "exists";
        public override IEnumerable<PlanNode> Subqueries => new[] { Query };
        public override JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("expr", "exists").Set("query", Query.ToJson());
            if (Negated) o.Set("negated", true);
            return o;
        }
    }

    /// <summary>A call of a registered scalar function (see <see cref="FunctionRegistry"/>).</summary>
    public sealed class CallExpr : ScalarExpr
    {
        public CallExpr(string function, IReadOnlyList<ScalarExpr> args)
        {
            Function = string.IsNullOrEmpty(function) ? throw new ArgumentException("A call needs a function name.", nameof(function)) : function.ToLowerInvariant();
            Args = args ?? Array.Empty<ScalarExpr>();
        }

        public string Function { get; }
        public IReadOnlyList<ScalarExpr> Args { get; }
        public override string Kind => "call";
        public override IEnumerable<ScalarExpr> Children => Args;
        public override ScalarExpr WithChildren(IReadOnlyList<ScalarExpr> c) => new CallExpr(Function, c.ToArray());
        public override JsonNode ToJson() => JsonNode.Object().Set("expr", "call").Set("function", Function).Set("args", JsonNode.Array(Args.Select(a => a.ToJson())));
    }

    public sealed class CaseExpr : ScalarExpr
    {
        public CaseExpr(IReadOnlyList<(ScalarExpr When, ScalarExpr Then)> branches, ScalarExpr otherwise = null)
        {
            if (branches == null || branches.Count == 0) throw new ArgumentException("CASE needs at least one branch.", nameof(branches));
            Branches = branches;
            Else = otherwise;
        }

        public IReadOnlyList<(ScalarExpr When, ScalarExpr Then)> Branches { get; }
        public ScalarExpr Else { get; }
        public override string Kind => "case";

        public override IEnumerable<ScalarExpr> Children
            => Branches.SelectMany(b => new[] { b.When, b.Then }).Concat(Else != null ? new[] { Else } : Array.Empty<ScalarExpr>());

        public override ScalarExpr WithChildren(IReadOnlyList<ScalarExpr> c)
        {
            var branches = new List<(ScalarExpr, ScalarExpr)>();
            for (int i = 0; i < Branches.Count; i++) branches.Add((c[2 * i], c[2 * i + 1]));
            return new CaseExpr(branches, Else != null ? c[c.Count - 1] : null);
        }

        public override JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("expr", "case")
                .Set("when", JsonNode.Array(Branches.Select(b => JsonNode.Object().Set("if", b.When.ToJson()).Set("then", b.Then.ToJson()))));
            if (Else != null) o.Set("else", Else.ToJson());
            return o;
        }
    }

    /// <summary>Explicit conversion with <see cref="DataValues.Cast"/> semantics.</summary>
    public sealed class CastExpr : ScalarExpr
    {
        public CastExpr(ScalarExpr operand, DataType type)
        {
            Operand = operand ?? throw new ArgumentNullException(nameof(operand));
            Type = type ?? throw new ArgumentNullException(nameof(type));
        }

        public ScalarExpr Operand { get; }
        public DataType Type { get; }
        public override string Kind => "cast";
        public override IEnumerable<ScalarExpr> Children => new[] { Operand };
        public override ScalarExpr WithChildren(IReadOnlyList<ScalarExpr> c) => new CastExpr(c[0], Type);
        public override JsonNode ToJson() => JsonNode.Object().Set("expr", "cast").Set("operand", Operand.ToJson()).Set("type", Type.ToJson());
    }

    /// <summary>
    /// True for rows in a context selection (SPEC §9.2 cross-filtering). <see cref="Field"/> names
    /// the row's identifying field for id-based selections; when omitted, an entity-typed selection
    /// uses the identity mapping of the scanned dataset. An empty selection matches every row
    /// (<see cref="EmptyMatches"/> = true, the usual cross-filter behaviour) or none.
    /// </summary>
    public sealed class SelectionExpr : ScalarExpr
    {
        public SelectionExpr(string selection, string field = null, bool emptyMatches = true)
        {
            Selection = string.IsNullOrEmpty(selection) ? throw new ArgumentException("A selection reference needs a name.", nameof(selection)) : selection;
            Field = field;
            EmptyMatches = emptyMatches;
        }

        public string Selection { get; }
        public string Field { get; }
        public bool EmptyMatches { get; }
        public override string Kind => "selection";

        public override JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("expr", "selection").Set("name", Selection).SetIf("field", Field);
            if (!EmptyMatches) o.Set("empty_matches", false);
            return o;
        }
    }
}
