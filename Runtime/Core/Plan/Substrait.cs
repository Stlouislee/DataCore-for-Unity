using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Plan
{
    /// <summary>
    /// Maps the relational part of the query IR to and from Substrait plans in their JSON (proto3 JSON)
    /// form (SPEC §7.2: 关系部分与 Substrait 的映射). Relations: read (named table), filter, project
    /// (and extend), aggregate (and distinct), sort, fetch (limit/offset), join (inner, left, right, outer,
    /// semi, anti) and set (union, intersect, except). Expressions: field references, literals, comparisons,
    /// boolean logic, arithmetic, null tests, string matching, casts, IN lists, CASE and other functions by
    /// name. Field references are by position, as Substrait requires; names travel in the root relation.
    /// Graph, compute, window and other DataCore-specific nodes have no Substrait form and are refused.
    /// </summary>
    public static class Substrait
    {
        private const string Comparison = "https://github.com/substrait-io/substrait/blob/main/extensions/functions_comparison.yaml";
        private const string Boolean = "https://github.com/substrait-io/substrait/blob/main/extensions/functions_boolean.yaml";
        private const string Arithmetic = "https://github.com/substrait-io/substrait/blob/main/extensions/functions_arithmetic.yaml";
        private const string Strings = "https://github.com/substrait-io/substrait/blob/main/extensions/functions_string.yaml";
        private const string AggregateGeneric = "https://github.com/substrait-io/substrait/blob/main/extensions/functions_aggregate_generic.yaml";
        private const string DataCoreFunctions = "urn:aroaro:datacore:functions";

        private static readonly Dictionary<BinaryOperator, (string Name, string Uri)> Binary = new Dictionary<BinaryOperator, (string, string)>
        {
            [BinaryOperator.Equal] = ("equal", Comparison), [BinaryOperator.NotEqual] = ("not_equal", Comparison),
            [BinaryOperator.Less] = ("lt", Comparison), [BinaryOperator.LessOrEqual] = ("lte", Comparison),
            [BinaryOperator.Greater] = ("gt", Comparison), [BinaryOperator.GreaterOrEqual] = ("gte", Comparison),
            [BinaryOperator.And] = ("and", Boolean), [BinaryOperator.Or] = ("or", Boolean),
            [BinaryOperator.Add] = ("add", Arithmetic), [BinaryOperator.Subtract] = ("subtract", Arithmetic),
            [BinaryOperator.Multiply] = ("multiply", Arithmetic), [BinaryOperator.Divide] = ("divide", Arithmetic),
            [BinaryOperator.Modulo] = ("modulus", Arithmetic),
            [BinaryOperator.Like] = ("like", Strings), [BinaryOperator.Contains] = ("contains", Strings),
            [BinaryOperator.StartsWith] = ("starts_with", Strings), [BinaryOperator.EndsWith] = ("ends_with", Strings)
        };

        private static readonly Dictionary<UnaryOperator, (string Name, string Uri)> Unary = new Dictionary<UnaryOperator, (string, string)>
        {
            [UnaryOperator.Not] = ("not", Boolean), [UnaryOperator.Negate] = ("negate", Arithmetic),
            [UnaryOperator.IsNull] = ("is_null", Comparison), [UnaryOperator.IsNotNull] = ("is_not_null", Comparison)
        };

        private static readonly Dictionary<string, (string Name, string Uri)> Aggregates = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["count"] = ("count", AggregateGeneric), ["sum"] = ("sum", Arithmetic), ["mean"] = ("avg", Arithmetic), ["avg"] = ("avg", Arithmetic),
            ["min"] = ("min", Arithmetic), ["max"] = ("max", Arithmetic), ["stddev"] = ("std_dev", Arithmetic), ["variance"] = ("variance", Arithmetic),
            ["median"] = ("median", Arithmetic)
        };

        // ── Export ─────────────────────────────────────────────────

        private sealed class Exporter
        {
            public readonly DataContext Context;
            public readonly List<string> Uris = new List<string>();
            public readonly List<(string Uri, string Name)> Functions = new List<(string, string)>();
            public Exporter(DataContext c) { Context = c; }

            public int Function(string uri, string name)
            {
                int i = Functions.IndexOf((uri, name));
                if (i < 0) { Functions.Add((uri, name)); i = Functions.Count - 1; }
                if (!Uris.Contains(uri)) Uris.Add(uri);
                return i + 1;
            }

            public IReadOnlyList<string> Names(PlanNode p) => Context.Queries.Validate(p).Fields.Select(f => f.Name).ToList();

            public int Ordinal(IReadOnlyList<string> names, string column)
            {
                int i = names.ToList().IndexOf(column);
                if (i >= 0) return i;
                var hits = names.Select((n, k) => (n, k)).Where(x => x.n.EndsWith("." + column, StringComparison.Ordinal)).ToList();
                if (hits.Count == 1) return hits[0].k;
                throw new QueryValidationException($"Substrait export: cannot resolve column '{column}' among {string.Join(", ", names)}.");
            }
        }

        /// <summary>The plan as a Substrait <c>Plan</c> message in JSON form.</summary>
        public static JsonNode ToSubstrait(DataContext context, PlanNode plan)
        {
            var x = new Exporter(context);
            var rel = Rel(x, plan);
            var uris = JsonNode.Array(x.Uris.Select((u, i) => JsonNode.Object().Set("extensionUriAnchor", i + 1).Set("uri", u)));
            var fns = JsonNode.Array(x.Functions.Select((f, i) => JsonNode.Object().Set("extensionFunction", JsonNode.Object()
                .Set("extensionUriReference", x.Uris.IndexOf(f.Uri) + 1).Set("functionAnchor", i + 1).Set("name", f.Name))));
            var root = JsonNode.Object().Set("input", rel).Set("names", JsonNode.Array(x.Names(plan).Select(JsonNode.From)));
            return JsonNode.Object()
                .Set("version", JsonNode.Object().Set("minorNumber", 54).Set("producer", "AroAro DataCore " + Provenance.DataCoreInfo.Version))
                .Set("extensionUris", uris).Set("extensions", fns)
                .Set("relations", JsonNode.Array(new[] { JsonNode.Object().Set("root", root) }));
        }

        private static JsonNode Rel(Exporter x, PlanNode p)
        {
            switch (p)
            {
                case ScanNode s:
                {
                    if (s.Collection != null) throw new NotSupportedException("Substrait export: graph collections have no Substrait form.");
                    var schema = x.Context.Queries.Validate(new ScanNode(s.Dataset));
                    var types = JsonNode.Array(schema.Fields.Select(f => Type(f.Type, f.Nullable)));
                    return JsonNode.Object().Set("read", JsonNode.Object()
                        .Set("baseSchema", JsonNode.Object().Set("names", JsonNode.Array(schema.Fields.Select(f => JsonNode.From(f.Name))))
                            .Set("struct", JsonNode.Object().Set("types", types).Set("nullability", "NULLABILITY_REQUIRED")))
                        .Set("namedTable", JsonNode.Object().Set("names", JsonNode.Array(new[] { JsonNode.From(s.Dataset) }))));
                }
                case AliasNode a: return Rel(x, a.Input);
                case FilterNode f:
                    return JsonNode.Object().Set("filter", JsonNode.Object().Set("input", Rel(x, f.Input)).Set("condition", Expr(x, f.Predicate, x.Names(f.Input))));
                case ExtendNode e:
                {
                    var names = x.Names(e.Input);
                    return JsonNode.Object().Set("project", JsonNode.Object().Set("input", Rel(x, e.Input))
                        .Set("expressions", JsonNode.Array(e.Fields.Select(f => Expr(x, f.Expr, names)))));
                }
                case ProjectNode pr:
                {
                    var names = x.Names(pr.Input);
                    var emit = JsonNode.Array(Enumerable.Range(names.Count, pr.Fields.Count).Select(i => JsonNode.From(i)));
                    return JsonNode.Object().Set("project", JsonNode.Object()
                        .Set("common", JsonNode.Object().Set("emit", JsonNode.Object().Set("outputMapping", emit)))
                        .Set("input", Rel(x, pr.Input)).Set("expressions", JsonNode.Array(pr.Fields.Select(f => Expr(x, f.Expr, names)))));
                }
                case AggregateNode ag:
                {
                    var names = x.Names(ag.Input);
                    var groups = JsonNode.Array(ag.GroupBy.Select(g => Expr(x, g.Expr, names)));
                    var measures = JsonNode.Array(ag.Aggregates.Select(a =>
                    {
                        if (!Aggregates.TryGetValue(a.Function, out var fn)) fn = (a.Function, DataCoreFunctions);
                        var m = JsonNode.Object().Set("functionReference", x.Function(fn.Uri, fn.Name))
                            .Set("arguments", JsonNode.Array(a.Argument == null ? Array.Empty<JsonNode>() : new[] { JsonNode.Object().Set("value", Expr(x, a.Argument, names)) }))
                            .Set("phase", "AGGREGATION_PHASE_INITIAL_TO_RESULT")
                            .Set("invocation", a.Distinct ? "AGGREGATION_INVOCATION_DISTINCT" : "AGGREGATION_INVOCATION_ALL");
                        return JsonNode.Object().Set("measure", m);
                    }));
                    return JsonNode.Object().Set("aggregate", JsonNode.Object().Set("input", Rel(x, ag.Input))
                        .Set("groupings", JsonNode.Array(new[] { JsonNode.Object().Set("groupingExpressions", groups) })).Set("measures", measures));
                }
                case DistinctNode d:
                {
                    var names = x.Names(d.Input);
                    var groups = JsonNode.Array(names.Select((_, i) => FieldRef(i)));
                    return JsonNode.Object().Set("aggregate", JsonNode.Object().Set("input", Rel(x, d.Input))
                        .Set("groupings", JsonNode.Array(new[] { JsonNode.Object().Set("groupingExpressions", groups) })).Set("measures", JsonNode.Array()));
                }
                case SortNode so:
                {
                    var names = x.Names(so.Input);
                    return JsonNode.Object().Set("sort", JsonNode.Object().Set("input", Rel(x, so.Input)).Set("sorts", JsonNode.Array(so.Keys.Select(k =>
                        JsonNode.Object().Set("expr", Expr(x, k.Expr, names)).Set("direction",
                            "SORT_DIRECTION_" + (k.Descending ? "DESC" : "ASC") + (k.NullsFirst ? "_NULLS_FIRST" : "_NULLS_LAST"))))));
                }
                case LimitNode l:
                {
                    var f = JsonNode.Object().Set("input", Rel(x, l.Input)).Set("offset", l.Offset.ToString(CultureInfo.InvariantCulture));
                    if (l.Limit.HasValue) f.Set("count", l.Limit.Value.ToString(CultureInfo.InvariantCulture));
                    return JsonNode.Object().Set("fetch", f);
                }
                case JoinNode j:
                {
                    var left = x.Names(j.Left); var right = x.Names(j.Right);
                    var all = left.Concat(right).ToList();
                    ScalarExpr on = j.On;
                    if (on == null && j.Using != null && j.Using.Count > 0)
                    {
                        // USING: equality on positions (left i, right k), since both sides use the same names.
                        JsonNode eq = null;
                        foreach (var u in j.Using)
                        {
                            var e = Call(x, Comparison, "equal", FieldRef(x.Ordinal(left, u)), FieldRef(left.Count + x.Ordinal(right, u)));
                            eq = eq == null ? e : Call(x, Boolean, "and", eq, e);
                        }
                        return JoinRel(x, j, eq);
                    }
                    return JoinRel(x, j, on == null ? Literal(true, DataType.Bool) : Expr(x, on, all));
                }
                case SetOpNode s:
                {
                    string op = s.Kind == SetOperation.Union ? (s.All ? "SET_OP_UNION_ALL" : "SET_OP_UNION_DISTINCT")
                        : s.Kind == SetOperation.Intersect ? (s.All ? "SET_OP_INTERSECTION_PRIMARY" : "SET_OP_INTERSECTION_MULTISET") : (s.All ? "SET_OP_MINUS_PRIMARY_ALL" : "SET_OP_MINUS_PRIMARY");
                    return JsonNode.Object().Set("set", JsonNode.Object().Set("inputs", JsonNode.Array(new[] { Rel(x, s.Left), Rel(x, s.Right) })).Set("op", op));
                }
                default:
                    throw new NotSupportedException($"Substrait export: '{p.Operator}' is DataCore-specific and has no Substrait relation.");
            }
        }

        private static JsonNode JoinRel(Exporter x, JoinNode j, JsonNode expression)
        {
            string type = j.Kind switch
            {
                JoinKind.Inner => "JOIN_TYPE_INNER", JoinKind.Left => "JOIN_TYPE_LEFT", JoinKind.Right => "JOIN_TYPE_RIGHT",
                JoinKind.Full => "JOIN_TYPE_OUTER", JoinKind.Semi => "JOIN_TYPE_LEFT_SEMI", _ => "JOIN_TYPE_LEFT_ANTI"
            };
            return JsonNode.Object().Set("join", JsonNode.Object().Set("left", Rel(x, j.Left)).Set("right", Rel(x, j.Right))
                .Set("expression", expression).Set("type", type));
        }

        private static JsonNode FieldRef(int i)
            => JsonNode.Object().Set("selection", JsonNode.Object().Set("directReference", JsonNode.Object().Set("structField", JsonNode.Object().Set("field", i)))
                .Set("rootReference", JsonNode.Object()));

        private static JsonNode Call(Exporter x, string uri, string name, params JsonNode[] args)
            => JsonNode.Object().Set("scalarFunction", JsonNode.Object().Set("functionReference", x.Function(uri, name))
                .Set("arguments", JsonNode.Array(args.Select(a => JsonNode.Object().Set("value", a)))));

        private static JsonNode Expr(Exporter x, ScalarExpr e, IReadOnlyList<string> names)
        {
            switch (e)
            {
                case ColumnExpr c: return FieldRef(x.Ordinal(names, c.Name));
                case LiteralExpr l: return Literal(l.Value, l.Type);
                case BinaryExpr b: { var f = Binary[b.Operator]; return Call(x, f.Uri, f.Name, Expr(x, b.Left, names), Expr(x, b.Right, names)); }
                case UnaryExpr u: { var f = Unary[u.Operator]; return Call(x, f.Uri, f.Name, Expr(x, u.Operand, names)); }
                case CallExpr c: return Call(x, DataCoreFunctions, c.Function, c.Args.Select(a => Expr(x, a, names)).ToArray());
                case CastExpr c:
                    return JsonNode.Object().Set("cast", JsonNode.Object().Set("type", Type(c.Type, true)).Set("input", Expr(x, c.Operand, names))
                        .Set("failureBehavior", "FAILURE_BEHAVIOR_THROW_EXCEPTION"));
                case InExpr i when i.ListParameter == null:
                {
                    var list = JsonNode.Object().Set("singularOrList", JsonNode.Object().Set("value", Expr(x, i.Operand, names))
                        .Set("options", JsonNode.Array(i.Values.Select(v => Expr(x, v, names)))));
                    return i.Negated ? Call(x, Boolean, "not", list) : list;
                }
                case CaseExpr c:
                {
                    var ifs = JsonNode.Array(c.Branches.Select(b => JsonNode.Object().Set("if", Expr(x, b.When, names)).Set("then", Expr(x, b.Then, names))));
                    var o = JsonNode.Object().Set("ifs", ifs);
                    if (c.Else != null) o.Set("else", Expr(x, c.Else, names));
                    return JsonNode.Object().Set("ifThen", o);
                }
                default:
                    throw new NotSupportedException($"Substrait export: '{e.Kind}' expressions (parameters, subqueries, selections) must be bound before export.");
            }
        }

        private static JsonNode Literal(object v, DataType t)
        {
            if (v == null) return JsonNode.Object().Set("literal", JsonNode.Object().Set("null", Type(t ?? DataType.String, true)));
            JsonNode lit;
            switch (v)
            {
                case bool b: lit = JsonNode.Object().Set("boolean", b); break;
                case int i: lit = JsonNode.Object().Set("i32", i); break;
                case long l: lit = JsonNode.Object().Set("i64", l.ToString(CultureInfo.InvariantCulture)); break;
                case float f: lit = JsonNode.Object().Set("fp32", JsonNode.From((double)f)); break;
                case double d: lit = JsonNode.Object().Set("fp64", JsonNode.From(d)); break;
                case decimal m:
                {
                    int scale = (decimal.GetBits(m)[3] >> 16) & 0xFF;
                    var unscaled = new BigInteger(decimal.Truncate(m * Pow10(scale)));
                    var bytes = unscaled.ToByteArray();
                    var le16 = new byte[16];
                    for (int k = 0; k < 16; k++) le16[k] = k < bytes.Length ? bytes[k] : (byte)(unscaled.Sign < 0 ? 0xFF : 0);
                    lit = JsonNode.Object().Set("decimal", JsonNode.Object().Set("value", Convert.ToBase64String(le16)).Set("precision", 38).Set("scale", scale));
                    break;
                }
                case string s: lit = JsonNode.Object().Set("string", s); break;
                case DcDate d: lit = JsonNode.Object().Set("date", d.DaysSinceEpoch); break;
                case DateTimeOffset ts: lit = JsonNode.Object().Set("timestampTz", ((ts.UtcTicks - Epoch.UtcTicks) / 10).ToString(CultureInfo.InvariantCulture)); break;
                case byte[] bin: lit = JsonNode.Object().Set("binary", Convert.ToBase64String(bin)); break;
                case Guid g: lit = JsonNode.Object().Set("uuid", Convert.ToBase64String(UuidBytes(g))); break;
                default: lit = JsonNode.Object().Set("string", DataValues.ToCanonicalString(v)); break;   // DataCore-only values travel as text
            }
            return JsonNode.Object().Set("literal", lit);
        }

        private static readonly DateTimeOffset Epoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private static decimal Pow10(int n) { decimal p = 1; for (int i = 0; i < n; i++) p *= 10; return p; }
        private static byte[] UuidBytes(Guid g) { var h = g.ToString("N"); return Enumerable.Range(0, 16).Select(i => Convert.ToByte(h.Substring(i * 2, 2), 16)).ToArray(); }

        private static JsonNode Type(DataType t, bool nullable)
        {
            string n = nullable ? "NULLABILITY_NULLABLE" : "NULLABILITY_REQUIRED";
            JsonNode K(string kind) => JsonNode.Object().Set(kind, JsonNode.Object().Set("nullability", n));
            switch (t.Kind)
            {
                case DataTypeKind.Bool: return K("bool");
                case DataTypeKind.Int32: return K("i32");
                case DataTypeKind.Int64: case DataTypeKind.UInt32: return K("i64");
                case DataTypeKind.Float32: return K("fp32");
                case DataTypeKind.Float64: return K("fp64");
                case DataTypeKind.Decimal: return JsonNode.Object().Set("decimal", JsonNode.Object().Set("precision", 38).Set("scale", 10).Set("nullability", n));
                case DataTypeKind.Date: return K("date");
                case DataTypeKind.Timestamp: return K("timestampTz");
                case DataTypeKind.Binary: return K("binary");
                case DataTypeKind.Uuid: return K("uuid");
                default: return K("string");   // text, categorical, and DataCore types carried as their canonical text
            }
        }

        // ── Import ─────────────────────────────────────────────────

        private sealed class Importer
        {
            public readonly DataContext Context;
            public readonly Dictionary<int, string> Functions = new Dictionary<int, string>();
            public int Generated;
            public Importer(DataContext c) { Context = c; }
            public IReadOnlyList<string> Names(PlanNode p) => Context.Queries.Validate(p).Fields.Select(f => f.Name).ToList();
        }

        /// <summary>Reads a Substrait plan (JSON form) back into the IR; output columns take the root relation's names.</summary>
        public static PlanNode FromSubstrait(DataContext context, JsonNode plan)
        {
            var x = new Importer(context);
            foreach (var e in plan["extensions"]?.Items ?? Array.Empty<JsonNode>())
                if (e["extensionFunction"] is JsonNode f) x.Functions[(int)f.Required("functionAnchor").AsInt64()] = f.Required("name").AsString().Split(':')[0];
            var rel = plan.Required("relations").Items[0];
            var root = rel["root"];
            var node = Rel(x, root != null ? root.Required("input") : rel.Required("rel"));
            var names = root?["names"]?.Items.Select(n => n.AsString()).ToList();
            if (names == null) return node;
            var current = x.Names(node);
            if (names.Count != current.Count) throw new FormatException($"Substrait root has {names.Count} names for {current.Count} columns.");
            if (names.SequenceEqual(current)) return node;
            return new ProjectNode(node, current.Select((c, i) => new NamedExpr(names[i], new ColumnExpr(c))).ToArray());
        }

        private static PlanNode Rel(Importer x, JsonNode r)
        {
            var m = r.Members.First();
            var b = m.Value;
            switch (m.Key)
            {
                case "read": return new ScanNode(b.Required("namedTable").Required("names").Items.Last().AsString());
                case "filter": { var input = Rel(x, b.Required("input")); return new FilterNode(input, Expr(x, b.Required("condition"), x.Names(input))); }
                case "project":
                {
                    var input = Rel(x, b.Required("input"));
                    var names = x.Names(input);
                    var exprs = b.Required("expressions").Items.Select(e => new NamedExpr(NameFor(x, e, names), Expr(x, e, names))).ToList();
                    var emit = b["common"]?["emit"]?["outputMapping"]?.Items.Select(i => (int)i.AsInt64()).ToList();
                    if (emit == null) return new ExtendNode(input, exprs);
                    var all = names.Select(n => new NamedExpr(n, new ColumnExpr(n))).Concat(exprs).ToList();
                    return new ProjectNode(input, emit.Select(i => all[i]).ToArray());
                }
                case "aggregate":
                {
                    var input = Rel(x, b.Required("input"));
                    var names = x.Names(input);
                    var groups = (b["groupings"]?.Items.FirstOrDefault()?["groupingExpressions"]?.Items ?? Array.Empty<JsonNode>())
                        .Select(e => new NamedExpr(NameFor(x, e, names), Expr(x, e, names))).ToList();
                    var measures = (b["measures"]?.Items ?? Array.Empty<JsonNode>()).Select(mm =>
                    {
                        var f = mm.Required("measure");
                        string fn = x.Functions[(int)f.Required("functionReference").AsInt64()];
                        fn = fn == "avg" ? "mean" : fn == "std_dev" ? "stddev" : fn;
                        var args = f["arguments"]?.Items ?? Array.Empty<JsonNode>();
                        var arg = args.Count == 0 ? null : Expr(x, args[0].Required("value"), names);
                        return new AggregateCall(fn, arg, fn + "_" + (x.Generated++), f.GetString("invocation") == "AGGREGATION_INVOCATION_DISTINCT");
                    }).ToList();
                    if (measures.Count == 0 && groups.Count == names.Count && groups.Select(g => g.Expr).OfType<ColumnExpr>().Select(c => c.Name).SequenceEqual(names))
                        return new DistinctNode(input);
                    return new AggregateNode(input, groups, measures);
                }
                case "sort":
                {
                    var input = Rel(x, b.Required("input"));
                    var names = x.Names(input);
                    return new SortNode(input, b.Required("sorts").Items.Select(s =>
                    {
                        string d = s.GetString("direction") ?? "SORT_DIRECTION_ASC_NULLS_LAST";
                        return new SortKey(Expr(x, s.Required("expr"), names), d.Contains("DESC"), d.EndsWith("NULLS_FIRST"));
                    }).ToArray());
                }
                case "fetch":
                {
                    var input = Rel(x, b.Required("input"));
                    long offset = b["offset"] == null ? 0 : long.Parse(b["offset"].ToJson().Trim('"'), CultureInfo.InvariantCulture);
                    long? count = b["count"] == null ? (long?)null : long.Parse(b["count"].ToJson().Trim('"'), CultureInfo.InvariantCulture);
                    if (count < 0) count = null;
                    return new LimitNode(input, count, offset);
                }
                case "join":
                {
                    var left = Rel(x, b.Required("left")); var right = Rel(x, b.Required("right"));
                    var names = x.Names(left).Concat(x.Names(right)).ToList();
                    var kind = (b.GetString("type") ?? "JOIN_TYPE_INNER") switch
                    {
                        "JOIN_TYPE_LEFT" => JoinKind.Left, "JOIN_TYPE_RIGHT" => JoinKind.Right, "JOIN_TYPE_OUTER" => JoinKind.Full,
                        "JOIN_TYPE_LEFT_SEMI" or "JOIN_TYPE_SEMI" => JoinKind.Semi, "JOIN_TYPE_LEFT_ANTI" or "JOIN_TYPE_ANTI" => JoinKind.Anti, _ => JoinKind.Inner
                    };
                    return new JoinNode(kind, left, right, b["expression"] == null ? null : Expr(x, b["expression"], names));
                }
                case "set":
                {
                    var inputs = b.Required("inputs").Items.Select(i => Rel(x, i)).ToList();
                    string op = b.GetString("op");
                    (SetOperation kind, bool all) = op switch
                    {
                        "SET_OP_UNION_ALL" => (SetOperation.Union, true), "SET_OP_UNION_DISTINCT" => (SetOperation.Union, false),
                        "SET_OP_INTERSECTION_PRIMARY" => (SetOperation.Intersect, true), "SET_OP_INTERSECTION_MULTISET" => (SetOperation.Intersect, false),
                        "SET_OP_MINUS_PRIMARY_ALL" => (SetOperation.Difference, true), "SET_OP_MINUS_PRIMARY" => (SetOperation.Difference, false),
                        _ => throw new NotSupportedException($"Substrait import: set operation '{op}'.")
                    };
                    return inputs.Skip(1).Aggregate(inputs[0], (acc, next) => new SetOpNode(kind, acc, next, all));
                }
                default: throw new NotSupportedException($"Substrait import: relation '{m.Key}' is not supported.");
            }
        }

        private static string NameFor(Importer x, JsonNode e, IReadOnlyList<string> names)
        {
            var f = e["selection"]?["directReference"]?["structField"]?["field"];
            return f != null ? names[(int)f.AsInt64()] : "expr_" + (x.Generated++);
        }

        private static ScalarExpr Expr(Importer x, JsonNode e, IReadOnlyList<string> names)
        {
            var m = e.Members.First();
            var b = m.Value;
            switch (m.Key)
            {
                case "selection": return new ColumnExpr(names[(int)b.Required("directReference").Required("structField").Required("field").AsInt64()]);
                case "literal": return LiteralFrom(b);
                case "scalarFunction":
                {
                    string fn = x.Functions[(int)b.Required("functionReference").AsInt64()];
                    var args = (b["arguments"]?.Items ?? Array.Empty<JsonNode>()).Select(a => Expr(x, a.Required("value"), names)).ToList();
                    var bin = Binary.FirstOrDefault(kv => kv.Value.Name == fn);
                    if (bin.Value.Name != null && args.Count == 2) return new BinaryExpr(bin.Key, args[0], args[1]);
                    var un = Unary.FirstOrDefault(kv => kv.Value.Name == fn);
                    if (un.Value.Name != null && args.Count == 1) return new UnaryExpr(un.Key, args[0]);
                    if ((fn == "and" || fn == "or") && args.Count > 2)
                        return args.Skip(1).Aggregate(args[0], (acc, a) => new BinaryExpr(fn == "and" ? BinaryOperator.And : BinaryOperator.Or, acc, a));
                    return new CallExpr(fn, args);
                }
                case "cast": return new CastExpr(Expr(x, b.Required("input"), names), TypeFrom(b.Required("type")));
                case "singularOrList": return new InExpr(Expr(x, b.Required("value"), names), b.Required("options").Items.Select(o => Expr(x, o, names)).ToArray());
                case "ifThen":
                    return new CaseExpr(b.Required("ifs").Items.Select(i => (Expr(x, i.Required("if"), names), Expr(x, i.Required("then"), names))).ToList(),
                        b["else"] == null ? null : Expr(x, b["else"], names));
                default: throw new NotSupportedException($"Substrait import: expression '{m.Key}' is not supported.");
            }
        }

        private static ScalarExpr LiteralFrom(JsonNode l)
        {
            var m = l.Members.First();
            var v = m.Value;
            switch (m.Key)
            {
                case "null": return new LiteralExpr(null, TypeFrom(v));
                case "boolean": return new LiteralExpr(v.AsBoolean());
                case "i8": case "i16": case "i32": return new LiteralExpr((int)v.AsInt64());
                case "i64": return new LiteralExpr(long.Parse(v.ToJson().Trim('"'), CultureInfo.InvariantCulture));
                case "fp32": case "fp64": return new LiteralExpr(v.AsDouble());
                case "string": case "varChar": case "fixedChar": return new LiteralExpr(v.Kind == JsonKind.String ? v.AsString() : v.GetString("value"));
                case "decimal":
                {
                    var bytes = Convert.FromBase64String(v.Required("value").AsString());
                    var unscaled = new BigInteger(bytes);
                    return new LiteralExpr((decimal)unscaled / Pow10((int)v.Required("scale").AsInt64()));
                }
                case "date": return new LiteralExpr(new DcDate((int)v.AsInt64()));
                case "timestampTz": case "timestamp": return new LiteralExpr(Epoch.AddTicks(long.Parse(v.ToJson().Trim('"'), CultureInfo.InvariantCulture) * 10));
                case "binary": return new LiteralExpr(Convert.FromBase64String(v.AsString()));
                case "uuid": return new LiteralExpr(new Guid(BitConverter.ToString(Convert.FromBase64String(v.AsString())).Replace("-", "")));
                default: throw new NotSupportedException($"Substrait import: literal '{m.Key}'.");
            }
        }

        private static DataType TypeFrom(JsonNode t)
        {
            switch (t.Members.First().Key)
            {
                case "bool": return DataType.Bool;
                case "i8": case "i16": case "i32": return DataType.Int32;
                case "i64": return DataType.Int64;
                case "fp32": return DataType.Float32;
                case "fp64": return DataType.Float64;
                case "decimal": return DataType.Decimal;
                case "date": return DataType.Date;
                case "timestamp": case "timestampTz": case "precisionTimestamp": case "precisionTimestampTz": return DataType.Timestamp;
                case "binary": return DataType.Binary;
                case "uuid": return DataType.Uuid;
                default: return DataType.String;
            }
        }
    }
}
