using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Plan
{
    /// <summary>
    /// Translates a SQL SELECT subset into the query IR (SPEC §7.2 "SQL / DSL" front end). The
    /// result is an ordinary <see cref="PlanNode"/>: it is validated, optimized and executed like
    /// any other plan, and never passed to a database as text.
    /// </summary>
    /// <remarks>
    /// Supported: <c>SELECT [DISTINCT] … FROM t [AS a] [[INNER|LEFT|RIGHT|FULL] JOIN … ON … | USING (…)]
    /// [WHERE …] [GROUP BY …] [HAVING …] [UNION|INTERSECT|EXCEPT [ALL] …] [ORDER BY … [ASC|DESC]]
    /// [LIMIT n [OFFSET m]]</c>; subqueries in FROM, IN and EXISTS; CASE, CAST, BETWEEN, LIKE,
    /// IS [NOT] NULL, <c>:name</c> parameters, function calls and aggregates (with DISTINCT).
    /// Identifiers may be double-quoted; strings use single quotes.
    /// </remarks>
    public static class SqlParser
    {
        public static PlanNode Parse(string sql, FunctionRegistry functions = null)
        {
            if (string.IsNullOrWhiteSpace(sql)) throw new QueryValidationException("Empty SQL.");
            var p = new Parser(Tokenize(sql), functions ?? new FunctionRegistry());
            var plan = p.ParseQuery();
            if (!p.AtEnd) throw p.Error("unexpected text after the query");
            return plan;
        }

        // ── Tokens ─────────────────────────────────────────────────

        private enum T { Ident, QuotedIdent, Number, String, Param, Symbol, End }

        private sealed class Token
        {
            public T Kind;
            public string Text;
            public int Pos;
            public override string ToString() => Text;
        }

        private static List<Token> Tokenize(string s)
        {
            var list = new List<Token>();
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '-' && i + 1 < s.Length && s[i + 1] == '-') { while (i < s.Length && s[i] != '\n') i++; continue; }
                int start = i;
                if (char.IsLetter(c) || c == '_')
                {
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                    list.Add(new Token { Kind = T.Ident, Text = s.Substring(start, i - start), Pos = start });
                }
                else if (c >= '0' && c <= '9' || (c == '.' && i + 1 < s.Length && s[i + 1] >= '0' && s[i + 1] <= '9'))
                {
                    while (i < s.Length && (s[i] >= '0' && s[i] <= '9' || s[i] == '.')) i++;
                    if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
                    {
                        i++;
                        if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                        while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                    }
                    var text = s.Substring(start, i - start);
                    if (text.Count(ch => ch == '.') > 1) throw new QueryValidationException($"Bad number '{text}' at position {start}.");
                    list.Add(new Token { Kind = T.Number, Text = text, Pos = start });
                }
                else if (c == '\'' || c == '"')
                {
                    var sb = new StringBuilder();
                    i++;
                    while (true)
                    {
                        if (i >= s.Length) throw new QueryValidationException($"Unterminated {(c == '"' ? "identifier" : "string")} at position {start}.");
                        if (s[i] == c) { if (i + 1 < s.Length && s[i + 1] == c) { sb.Append(c); i += 2; continue; } i++; break; }
                        sb.Append(s[i++]);
                    }
                    list.Add(new Token { Kind = c == '"' ? T.QuotedIdent : T.String, Text = sb.ToString(), Pos = start });
                }
                else if (c == ':' && i + 1 < s.Length && (char.IsLetter(s[i + 1]) || s[i + 1] == '_'))
                {
                    i++;
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                    list.Add(new Token { Kind = T.Param, Text = s.Substring(start + 1, i - start - 1), Pos = start });
                }
                else
                {
                    string two = i + 1 < s.Length ? s.Substring(i, 2) : null;
                    if (two == "<=" || two == ">=" || two == "<>" || two == "!=" || two == "||") { list.Add(new Token { Kind = T.Symbol, Text = two, Pos = i }); i += 2; }
                    else if ("(),.*=<>+-/%".IndexOf(c) >= 0) { list.Add(new Token { Kind = T.Symbol, Text = c.ToString(), Pos = i }); i++; }
                    else throw new QueryValidationException($"Unexpected character '{c}' at position {i}.");
                }
            }
            list.Add(new Token { Kind = T.End, Text = "", Pos = s.Length });
            return list;
        }

        // ── Parser ─────────────────────────────────────────────────

        private sealed class SelectItem
        {
            public ScalarExpr Expr;
            public string Alias;
            public bool Star;
        }

        private sealed class Parser
        {
            private static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "select", "from", "where", "group", "by", "having", "order", "limit", "offset", "union", "intersect", "except",
                "join", "inner", "left", "right", "full", "outer", "on", "using", "as", "and", "or", "not", "in", "is", "null",
                "like", "between", "case", "when", "then", "else", "end", "distinct", "all", "asc", "desc", "exists", "cast", "true", "false"
            };

            private readonly List<Token> _t;
            private readonly FunctionRegistry _fn;
            private int _i;
            private int _aggCounter;

            public Parser(List<Token> tokens, FunctionRegistry fn) { _t = tokens; _fn = fn; }

            public bool AtEnd => _t[_i].Kind == T.End;
            private Token Peek(int k = 0) => _t[Math.Min(_i + k, _t.Count - 1)];
            private Token Next() => _t[_i++];

            public QueryValidationException Error(string message) => new QueryValidationException($"SQL: {message} at position {Peek().Pos} (near '{Peek().Text}').");

            private bool IsKw(string kw, int k = 0) => Peek(k).Kind == T.Ident && string.Equals(Peek(k).Text, kw, StringComparison.OrdinalIgnoreCase);
            private bool AcceptKw(string kw) { if (!IsKw(kw)) return false; _i++; return true; }
            private void ExpectKw(string kw) { if (!AcceptKw(kw)) throw Error($"expected {kw.ToUpperInvariant()}"); }
            private bool IsSym(string s) => Peek().Kind == T.Symbol && Peek().Text == s;
            private bool AcceptSym(string s) { if (!IsSym(s)) return false; _i++; return true; }
            private void ExpectSym(string s) { if (!AcceptSym(s)) throw Error($"expected '{s}'"); }

            private string Identifier()
            {
                var t = Peek();
                if (t.Kind == T.QuotedIdent || (t.Kind == T.Ident && !Reserved.Contains(t.Text))) { _i++; return t.Text; }
                throw Error("expected a name");
            }

            // query := core { setop core } [ORDER BY] [LIMIT]
            public PlanNode ParseQuery()
            {
                // INTERSECT binds tighter than UNION and EXCEPT (SQL standard); same level is left-associative.
                var (plan, outputs) = ParseIntersect();
                while (IsKw("union") || IsKw("except"))
                {
                    var kind = AcceptKw("union") ? SetOperation.Union : Consume(SetOperation.Difference);
                    bool all = AcceptKw("all");
                    var (right, _) = ParseIntersect();
                    plan = new SetOpNode(kind, plan, right, all);
                }
                if (AcceptKw("order"))
                {
                    ExpectKw("by");
                    var keys = new List<SortKey>();
                    do
                    {
                        var e = ParseExpr();
                        if (e is LiteralExpr pos && pos.Value is long n)
                        {
                            if (outputs == null) throw Error("ORDER BY position needs an explicit select list");
                            if (n < 1 || n > outputs.Count) throw Error($"ORDER BY position {n} is out of range");
                            e = new ColumnExpr(outputs[(int)n - 1]);
                        }
                        bool desc = AcceptKw("desc");
                        if (!desc) AcceptKw("asc");
                        bool? nullsFirst = null;
                        if (AcceptKw("nulls")) { nullsFirst = AcceptKw("first") ? true : Consume(false); if (nullsFirst == false) ExpectKw("last"); }
                        keys.Add(new SortKey(e, desc, nullsFirst));
                    } while (AcceptSym(","));
                    plan = PlaceSort(plan, keys, outputs);
                }
                if (AcceptKw("limit"))
                {
                    long limit = IntLiteral();
                    long offset = AcceptKw("offset") ? IntLiteral() : 0;
                    plan = new LimitNode(plan, limit, offset);
                }
                else if (AcceptKw("offset")) plan = new LimitNode(plan, null, IntLiteral());
                return plan;
            }

            private T2 Consume<T2>(T2 value) { _i++; return value; }

            private (PlanNode, List<string>) ParseIntersect()
            {
                var (plan, outputs) = ParseCore();
                while (IsKw("intersect"))
                {
                    _i++;
                    bool all = AcceptKw("all");
                    var (right, _) = ParseCore();
                    plan = new SetOpNode(SetOperation.Intersect, plan, right, all);
                }
                return (plan, outputs);
            }

            private long IntLiteral()
            {
                var t = Next();
                if (t.Kind != T.Number || !long.TryParse(t.Text, NumberStyles.None, CultureInfo.InvariantCulture, out long n)) throw Error("expected a whole number");
                return n;
            }

            /// <summary>Sort after the projection when keys use output names; otherwise sort its input.</summary>
            private static PlanNode PlaceSort(PlanNode plan, List<SortKey> keys, List<string> outputs)
            {
                bool allOutputs = outputs == null || keys.All(k => k.Expr.ReferencedColumns().All(outputs.Contains));
                if (allOutputs || !(plan is ProjectNode p)) return new SortNode(plan, keys);
                // Sorting below the projection: names that are output aliases mean the aliased
                // expression (output names take precedence over input columns, as in SQL).
                var byName = p.Fields.ToDictionary(f => f.Name, f => f.Expr, StringComparer.Ordinal);
                ScalarExpr Sub(ScalarExpr e)
                {
                    if (e is ColumnExpr c && byName.TryGetValue(c.Name, out var x)) return x;
                    var ch = e.Children.ToList();
                    return ch.Count == 0 ? e : e.WithChildren(ch.Select(Sub).ToList());
                }
                var rewritten = keys.Select(k => new SortKey(Sub(k.Expr), k.Descending, k.NullsFirst)).ToList();
                return new ProjectNode(new SortNode(p.Input, rewritten), p.Fields);
            }

            private (PlanNode Plan, List<string> Outputs) ParseCore()
            {
                ExpectKw("select");
                bool distinct = AcceptKw("distinct");
                if (!distinct) AcceptKw("all");
                var items = new List<SelectItem>();
                do
                {
                    if (AcceptSym("*")) { items.Add(new SelectItem { Star = true }); continue; }
                    var e = ParseExpr();
                    string alias = null;
                    if (AcceptKw("as")) alias = Identifier();
                    else if (Peek().Kind == T.QuotedIdent || (Peek().Kind == T.Ident && !Reserved.Contains(Peek().Text))) alias = Identifier();
                    items.Add(new SelectItem { Expr = e, Alias = alias });
                } while (AcceptSym(","));

                ExpectKw("from");
                var plan = ParseFrom();
                if (AcceptKw("where")) plan = new FilterNode(plan, ParseExpr());

                var groupBy = new List<ScalarExpr>();
                if (AcceptKw("group"))
                {
                    ExpectKw("by");
                    do { groupBy.Add(ParseExpr()); } while (AcceptSym(","));
                }
                ScalarExpr having = AcceptKw("having") ? ParseExpr() : null;

                bool aggregating = groupBy.Count > 0 || having != null || items.Any(it => !it.Star && ContainsAggregate(it.Expr));
                List<string> outputs;
                if (aggregating)
                {
                    if (items.Any(it => it.Star)) throw Error("SELECT * cannot be combined with GROUP BY or aggregates");
                    var keys = new List<NamedExpr>();
                    for (int k = 0; k < groupBy.Count; k++)
                    {
                        var g = groupBy[k];
                        var match = items.FirstOrDefault(it => it.Expr.Equals(g));
                        string name = g is ColumnExpr c ? BaseName(c.Name) : match?.Alias ?? "_group" + (k + 1);
                        keys.Add(new NamedExpr(name, g));
                    }
                    var aggs = new List<AggregateCall>();
                    var fields = new List<NamedExpr>();
                    foreach (var it in items)
                    {
                        var rewritten = Rewrite(it.Expr, keys, aggs);
                        string name = it.Alias ?? (it.Expr is ColumnExpr c ? BaseName(c.Name) : it.Expr is CallExpr call && aggs.Count > 0 && rewritten is ColumnExpr rc ? rc.Name : "_expr" + (fields.Count + 1));
                        fields.Add(new NamedExpr(name, rewritten));
                    }
                    var havingRewritten = having != null ? Rewrite(having, keys, aggs) : null;
                    plan = new AggregateNode(plan, keys, aggs);
                    if (havingRewritten != null) plan = new FilterNode(plan, havingRewritten);
                    plan = new ProjectNode(plan, fields);
                    outputs = fields.Select(f => f.Name).ToList();
                }
                else if (items.Count == 1 && items[0].Star)
                {
                    outputs = null;
                }
                else
                {
                    if (items.Any(it => it.Star)) throw Error("SELECT * must be the only item");
                    var fields = items.Select((it, k) => new NamedExpr(it.Alias ?? (it.Expr is ColumnExpr c ? BaseName(c.Name) : "_expr" + (k + 1)), it.Expr)).ToList();
                    plan = new ProjectNode(plan, fields);
                    outputs = fields.Select(f => f.Name).ToList();
                }
                if (distinct) plan = new DistinctNode(plan);
                return (plan, outputs);
            }

            private static string BaseName(string name) { int d = name.LastIndexOf('.'); return d >= 0 ? name.Substring(d + 1) : name; }

            private bool ContainsAggregate(ScalarExpr e) => e.Descendants().OfType<CallExpr>().Any(c => IsAggregate(c.Function));

            private bool IsAggregate(string name) => _fn.TryGetAggregate(name, out _) && !_fn.TryGetScalar(name, out _);

            /// <summary>Replaces aggregate calls with references to aggregate outputs and group expressions with key names.</summary>
            private ScalarExpr Rewrite(ScalarExpr e, List<NamedExpr> keys, List<AggregateCall> aggs)
            {
                foreach (var k in keys) if (k.Expr.Equals(e)) return new ColumnExpr(k.Name);
                if (e is CallExpr call && IsAggregate(call.Function))
                {
                    bool distinct = call.Args.Count == 1 && call.Args[0] is CallExpr marker && marker.Function == "__distinct";
                    var arg = call.Args.Count == 0 || (call.Args.Count == 1 && call.Args[0] is CallExpr star && star.Function == "__star") ? null
                        : distinct ? ((CallExpr)call.Args[0]).Args[0] : call.Args[0];
                    if (call.Args.Count > 1 && !distinct) throw new QueryValidationException($"SQL: aggregate {call.Function} takes one argument.");
                    var existing = aggs.FirstOrDefault(a => a.Function == call.Function && a.Distinct == distinct && Equals(a.Argument, arg));
                    if (existing == null)
                    {
                        string name = arg is ColumnExpr c ? $"{call.Function}_{BaseName(c.Name)}" : call.Function + "_" + (++_aggCounter);
                        if (distinct) name = call.Function + "_distinct_" + (arg is ColumnExpr dc ? BaseName(dc.Name) : (++_aggCounter).ToString(CultureInfo.InvariantCulture));
                        while (aggs.Any(a => a.Name == name)) name += "_" + (++_aggCounter);
                        existing = new AggregateCall(call.Function, arg, name, distinct);
                        aggs.Add(existing);
                    }
                    return new ColumnExpr(existing.Name);
                }
                if (e is ColumnExpr col)
                    throw new QueryValidationException($"SQL: '{col.Name}' must appear in GROUP BY or be used inside an aggregate.");
                var children = e.Children.ToList();
                return children.Count == 0 ? e : e.WithChildren(children.Select(x => Rewrite(x, keys, aggs)).ToList());
            }

            private PlanNode ParseFrom()
            {
                var plan = ParseFromItem();
                while (true)
                {
                    JoinKind kind;
                    if (AcceptKw("join")) kind = JoinKind.Inner;
                    else if (IsKw("inner") && IsKw("join", 1)) { _i += 2; kind = JoinKind.Inner; }
                    else if (IsKw("left") || IsKw("right") || IsKw("full"))
                    {
                        kind = AcceptKw("left") ? JoinKind.Left : AcceptKw("right") ? JoinKind.Right : Consume(JoinKind.Full);
                        AcceptKw("outer");
                        ExpectKw("join");
                    }
                    else break;
                    var right = ParseFromItem();
                    if (AcceptKw("using"))
                    {
                        ExpectSym("(");
                        var cols = new List<string>();
                        do { cols.Add(Identifier()); } while (AcceptSym(","));
                        ExpectSym(")");
                        plan = new JoinNode(kind, plan, right, null, cols);
                    }
                    else
                    {
                        ExpectKw("on");
                        plan = new JoinNode(kind, plan, right, ParseExpr());
                    }
                }
                return plan;
            }

            private PlanNode ParseFromItem()
            {
                if (AcceptSym("("))
                {
                    var sub = ParseQuery();
                    ExpectSym(")");
                    AcceptKw("as");
                    if (Peek().Kind == T.Ident && !Reserved.Contains(Peek().Text) || Peek().Kind == T.QuotedIdent)
                        return new AliasNode(sub, Identifier());
                    return sub;
                }
                string name = Identifier();
                string collection = null;
                if (AcceptSym(".")) collection = Identifier(); // graph.nodes / graph.edges
                string alias = null;
                if (AcceptKw("as")) alias = Identifier();
                else if (Peek().Kind == T.QuotedIdent || (Peek().Kind == T.Ident && !Reserved.Contains(Peek().Text))) alias = Identifier();
                return new ScanNode(name, collection, alias);
            }

            // ── Expressions ────────────────────────────────────────

            public ScalarExpr ParseExpr() => ParseOr();

            private ScalarExpr ParseOr()
            {
                var e = ParseAnd();
                while (AcceptKw("or")) e = new BinaryExpr(BinaryOperator.Or, e, ParseAnd());
                return e;
            }

            private ScalarExpr ParseAnd()
            {
                var e = ParseNot();
                while (AcceptKw("and")) e = new BinaryExpr(BinaryOperator.And, e, ParseNot());
                return e;
            }

            private ScalarExpr ParseNot()
            {
                if (AcceptKw("not")) return new UnaryExpr(UnaryOperator.Not, ParseNot());
                return ParseComparison();
            }

            private ScalarExpr ParseComparison()
            {
                if (AcceptKw("exists"))
                {
                    ExpectSym("(");
                    var q = ParseQuery();
                    ExpectSym(")");
                    return new ExistsExpr(q);
                }
                var left = ParseAdditive();
                while (true)
                {
                    if (Peek().Kind == T.Symbol && new[] { "=", "<>", "!=", "<", "<=", ">", ">=" }.Contains(Peek().Text))
                    {
                        var op = Next().Text switch
                        {
                            "=" => BinaryOperator.Equal,
                            "<>" => BinaryOperator.NotEqual,
                            "!=" => BinaryOperator.NotEqual,
                            "<" => BinaryOperator.Less,
                            "<=" => BinaryOperator.LessOrEqual,
                            ">" => BinaryOperator.Greater,
                            _ => BinaryOperator.GreaterOrEqual
                        };
                        left = new BinaryExpr(op, left, ParseAdditive());
                        continue;
                    }
                    if (AcceptKw("is"))
                    {
                        bool not = AcceptKw("not");
                        ExpectKw("null");
                        left = new UnaryExpr(not ? UnaryOperator.IsNotNull : UnaryOperator.IsNull, left);
                        continue;
                    }
                    bool negated = false;
                    int save = _i;
                    if (AcceptKw("not")) negated = true;
                    if (AcceptKw("like"))
                    {
                        ScalarExpr like = new BinaryExpr(BinaryOperator.Like, left, ParseAdditive());
                        left = negated ? new UnaryExpr(UnaryOperator.Not, like) : like;
                        continue;
                    }
                    if (AcceptKw("between"))
                    {
                        var lo = ParseAdditive();
                        ExpectKw("and");
                        var hi = ParseAdditive();
                        ScalarExpr between = new BinaryExpr(BinaryOperator.And, new BinaryExpr(BinaryOperator.GreaterOrEqual, left, lo), new BinaryExpr(BinaryOperator.LessOrEqual, left, hi));
                        left = negated ? new UnaryExpr(UnaryOperator.Not, between) : between;
                        continue;
                    }
                    if (AcceptKw("in"))
                    {
                        if (Peek().Kind == T.Param) { left = new InExpr(left, Next().Text, negated); continue; }
                        ExpectSym("(");
                        if (IsKw("select"))
                        {
                            var q = ParseQuery();
                            ExpectSym(")");
                            left = new InSubqueryExpr(left, q, negated);
                            continue;
                        }
                        var values = new List<ScalarExpr>();
                        do { values.Add(ParseExpr()); } while (AcceptSym(","));
                        ExpectSym(")");
                        left = new InExpr(left, values, negated);
                        continue;
                    }
                    _i = save;
                    return left;
                }
            }

            private ScalarExpr ParseAdditive()
            {
                var e = ParseMultiplicative();
                while (true)
                {
                    if (AcceptSym("+")) e = new BinaryExpr(BinaryOperator.Add, e, ParseMultiplicative());
                    else if (AcceptSym("-")) e = new BinaryExpr(BinaryOperator.Subtract, e, ParseMultiplicative());
                    else if (AcceptSym("||")) e = new CallExpr("concat_strict", new[] { e, ParseMultiplicative() });
                    else return e;
                }
            }

            private ScalarExpr ParseMultiplicative()
            {
                var e = ParseUnary();
                while (true)
                {
                    if (AcceptSym("*")) e = new BinaryExpr(BinaryOperator.Multiply, e, ParseUnary());
                    else if (AcceptSym("/")) e = new BinaryExpr(BinaryOperator.Divide, e, ParseUnary());
                    else if (AcceptSym("%")) e = new BinaryExpr(BinaryOperator.Modulo, e, ParseUnary());
                    else return e;
                }
            }

            private ScalarExpr ParseUnary()
            {
                if (AcceptSym("-"))
                {
                    var inner = ParseUnary();
                    if (inner is LiteralExpr l && l.Type.IsNumeric)
                        return l.Value switch
                        {
                            long v => new LiteralExpr(-v),
                            decimal m => new LiteralExpr(-m),
                            double d => new LiteralExpr(-d),
                            _ => new UnaryExpr(UnaryOperator.Negate, inner)
                        };
                    return new UnaryExpr(UnaryOperator.Negate, inner);
                }
                AcceptSym("+");
                return ParsePrimary();
            }

            private ScalarExpr ParsePrimary()
            {
                var t = Peek();
                switch (t.Kind)
                {
                    case T.Number:
                        _i++;
                        if (t.Text.IndexOfAny(new[] { 'e', 'E' }) >= 0) return new LiteralExpr(double.Parse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture));
                        if (t.Text.IndexOf('.') >= 0) return new LiteralExpr(decimal.Parse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture)); // exact, like SQL
                        if (long.TryParse(t.Text, NumberStyles.None, CultureInfo.InvariantCulture, out long l)) return new LiteralExpr(l);
                        return new LiteralExpr(decimal.Parse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture));
                    case T.String: _i++; return new LiteralExpr(t.Text);
                    case T.Param: _i++; return new ParameterExpr(t.Text);
                    case T.Symbol when t.Text == "(":
                        {
                            _i++;
                            if (IsKw("select")) throw Error("scalar subqueries are not supported; use IN or EXISTS");
                            var e = ParseExpr();
                            ExpectSym(")");
                            return e;
                        }
                }
                if (AcceptKw("null")) return new LiteralExpr(null);
                if (AcceptKw("true")) return new LiteralExpr(true);
                if (AcceptKw("false")) return new LiteralExpr(false);
                if (AcceptKw("case")) return ParseCase();
                if (AcceptKw("cast"))
                {
                    ExpectSym("(");
                    var e = ParseExpr();
                    ExpectKw("as");
                    var typeName = Identifier();
                    ExpectSym(")");
                    try { return new CastExpr(e, DataType.Parse(typeName)); }
                    catch (FormatException ex) { throw Error(ex.Message); }
                }
                string name = Identifier();
                if (AcceptSym("("))
                {
                    var args = new List<ScalarExpr>();
                    if (AcceptSym("*")) args.Add(new CallExpr("__star", Array.Empty<ScalarExpr>()));
                    else if (!IsSym(")"))
                    {
                        bool distinct = AcceptKw("distinct");
                        do { args.Add(ParseExpr()); } while (AcceptSym(","));
                        if (distinct)
                        {
                            if (args.Count != 1) throw Error("DISTINCT aggregates take one argument");
                            args = new List<ScalarExpr> { new CallExpr("__distinct", new[] { args[0] }) };
                        }
                    }
                    ExpectSym(")");
                    if (IsKw("over")) throw Error("window functions are available in the query IR and the fluent API, not in SQL");
                    if (args.Count == 1 && args[0] is CallExpr marker && marker.Function == "__star" && !string.Equals(name, "count", StringComparison.OrdinalIgnoreCase))
                        throw Error("only COUNT accepts *");
                    return new CallExpr(name, args);
                }
                if (AcceptSym(".")) return new ColumnExpr(name + "." + Identifier());
                return new ColumnExpr(name);
            }

            private ScalarExpr ParseCase()
            {
                ScalarExpr subject = IsKw("when") ? null : ParseExpr();
                var branches = new List<(ScalarExpr, ScalarExpr)>();
                while (AcceptKw("when"))
                {
                    var w = ParseExpr();
                    ExpectKw("then");
                    var then = ParseExpr();
                    branches.Add((subject != null ? new BinaryExpr(BinaryOperator.Equal, subject, w) : w, then));
                }
                if (branches.Count == 0) throw Error("CASE needs WHEN");
                ScalarExpr otherwise = AcceptKw("else") ? ParseExpr() : null;
                ExpectKw("end");
                return new CaseExpr(branches, otherwise);
            }
        }
    }
}
