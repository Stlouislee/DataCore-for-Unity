using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore
{
    /// <summary>
    /// A query plan (or a subtree) as one DuckDB SQL statement over uploaded copies of the tables it
    /// scans (SPEC §20 <c>IExecutionProvider</c>, §17.2). Only plans whose meaning DuckDB keeps are
    /// translated — row order included: every intermediate result carries the managed engine's order
    /// key, so sorts stay stable, groups come in order of first appearance and joins in probe order.
    /// </summary>
    /// <remarks>
    /// Supported: scans of tables whose fields are bool, int32, int64, float64 or string (no masked
    /// fields); filter, project, extend, aggregate (count, count_distinct, sum, mean/avg, min and max of
    /// numbers, variance, stddev, median; distinct), sort by non-text keys, limit/offset, distinct, alias
    /// and joins (inner, left, right, full, semi, anti) of scans or aliased inputs. Expressions: literals,
    /// columns, parameters, arithmetic (integer modulo only), comparison of same-family values (text only
    /// for equality), logic, null tests, IN lists, LIKE with '%' only, starts_with / ends_with / contains,
    /// CASE, numeric casts to float64, and abs, floor, ceil.
    /// Declined because DuckDB gives different answers: ordering text (UTF-8 byte order vs UTF-16 code
    /// unit order), lower/upper/length (case mapping, code points), LIKE '_', float modulo (fmod), and
    /// integer-vs-float comparisons (DuckDB compares as DOUBLE). Anything declined is reported by
    /// <see cref="TryCompile"/> and runs in the managed engine.
    /// Floating-point sums may differ from the managed engine's compensated sums in the last bits.
    /// </remarks>
    public sealed class DuckDbSql
    {
        /// <summary>The DuckDB flavour of SQL (identifiers in double quotes, ordinal case-sensitive strings).</summary>
        public static readonly SqlDialect Dialect = new SqlDialect
        {
            Name = "duckdb", QuoteOpen = "\"", QuoteClose = "\"", CaseSensitiveStrings = true, ParameterPrefix = "$",
            TablesQuery = "SELECT table_name FROM information_schema.tables WHERE table_schema = 'main'"
        };

        /// <summary>Name of the order-key column every uploaded table and intermediate result carries.</summary>
        public const string OrderColumn = "__o";

        private DuckDbSql(string sql, Schema schema, IReadOnlyDictionary<string, string> tables)
        {
            Sql = sql;
            Schema = schema;
            Tables = tables;
        }

        public string Sql { get; }

        /// <summary>Output fields, as the managed engine validates them.</summary>
        public Schema Schema { get; }

        /// <summary>SQL table name → dataset it is a copy of (see <see cref="Upload"/>).</summary>
        public IReadOnlyDictionary<string, string> Tables { get; }

        public override string ToString() => Sql;

        /// <summary>Translates <paramref name="plan"/>, or says why it cannot be translated with the same meaning.</summary>
        public static bool TryCompile(DataContext context, PlanNode plan, ParameterValues parameters, out DuckDbSql sql, out string reason)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            sql = null;
            reason = null;
            try
            {
                var c = new Compiler(context, parameters ?? ParameterValues.None);
                var rel = c.Node(plan);
                var schema = c.Validate(plan);
                var cols = rel.Cols.Select((col, i) => $"CAST(t.{col.Id} AS {SqlType(schema.Fields[i].Type)}) AS {Dialect.Quote(schema.Fields[i].Name)}");
                sql = new DuckDbSql($"SELECT {string.Join(", ", cols)} FROM ({rel.Sql}) AS t ORDER BY t.{OrderColumn}", schema, c.Tables);
                return true;
            }
            catch (Unsupported u) { reason = u.Message; return false; }
            catch (QueryException q) { reason = "the plan does not validate: " + q.Message; return false; }
        }

        /// <summary>
        /// The copy of a scanned table that the statement reads: fields <c>f0…fn</c> in schema order,
        /// plus <see cref="OrderColumn"/> (the row's position). Reads the table's current snapshot.
        /// </summary>
        public static RowSet Upload(DataTable table)
        {
            var snap = table.Snapshot();
            var b = Schema.Builder();
            for (int i = 0; i < snap.Schema.Fields.Count; i++) b.Add("f" + i, snap.Schema.Fields[i].Type);
            b.Add(OrderColumn, DataType.Int64);
            long n = 0;
            return new RowSet(b.Build(), snap.Records.Select(r => r.Values.Concat(new object[] { n++ }).ToArray()).ToList());
        }

        internal static string SqlType(DataType t)
        {
            switch (t.Kind)
            {
                case DataTypeKind.Bool: return "BOOLEAN";
                case DataTypeKind.Int32: return "INTEGER";
                case DataTypeKind.Int64: return "BIGINT";
                case DataTypeKind.Float64: return "DOUBLE";
                case DataTypeKind.String: return "VARCHAR";
                default: throw new Unsupported($"type {t} is not translated");
            }
        }

        private static bool Supported(DataType t) => t.Kind == DataTypeKind.Bool || t.Kind == DataTypeKind.Int32 || t.Kind == DataTypeKind.Int64 || t.Kind == DataTypeKind.Float64 || t.Kind == DataTypeKind.String;

        private sealed class Unsupported : Exception
        {
            public Unsupported(string message) : base(message) { }
        }

        private sealed class Col
        {
            public Col(string name, string qualifier, DataType type, string id) { Name = name; Qualifier = qualifier; Type = type; Id = id; }
            public string Name { get; }
            public string Qualifier { get; }
            public DataType Type { get; }
            public string Id { get; }
            public string BaseName => Qualifier != null && Name.StartsWith(Qualifier + ".", StringComparison.Ordinal) ? Name.Substring(Qualifier.Length + 1) : Name;
            public Col With(string name = null, string qualifier = "\0", DataType type = null, string id = null)
                => new Col(name ?? Name, qualifier == "\0" ? Qualifier : qualifier, type ?? Type, id ?? Id);
        }

        /// <summary>A SQL query with columns <c>c0…cn</c> (in field order) and the order key.</summary>
        private sealed class Rel
        {
            public Rel(string sql, List<Col> cols) { Sql = sql; Cols = cols; }
            public string Sql { get; }
            public List<Col> Cols { get; }
        }

        /// <summary>Where a column reference points: SQL text and type.</summary>
        private delegate (string Sql, DataType Type) Resolver(string name);

        private sealed class Compiler
        {
            private readonly DataContext _ctx;
            private readonly ParameterValues _params;
            private readonly Dictionary<string, string> _tables = new Dictionary<string, string>(StringComparer.Ordinal);

            public Compiler(DataContext ctx, ParameterValues p) { _ctx = ctx; _params = p; }

            public IReadOnlyDictionary<string, string> Tables => _tables;

            public Schema Validate(PlanNode n) => _ctx.Queries.Validate(n, _params);

            private static string Ids(IEnumerable<Col> cols, string alias) => string.Join(", ", cols.Select(c => $"{alias}.{c.Id}").Concat(new[] { $"{alias}.{OrderColumn}" }));

            public Rel Node(PlanNode n)
            {
                var rel = NodeUnchecked(n);
                // The managed engine is the reference: names, order and types of the fields must match it exactly.
                var schema = Validate(n);
                if (schema.Fields.Count != rel.Cols.Count || schema.Fields.Select(f => f.Name).Where((name, i) => name != rel.Cols[i].Name).Any())
                    throw new Unsupported($"'{n.Operator}' fields would be named differently ({string.Join(", ", rel.Cols.Select(c => c.Name))} vs {string.Join(", ", schema.Fields.Select(f => f.Name))})");
                for (int i = 0; i < rel.Cols.Count; i++)
                {
                    var want = schema.Fields[i].Type;
                    if (!Supported(want)) throw new Unsupported($"field '{schema.Fields[i].Name}' is {want}");
                    if (!Same(want, rel.Cols[i].Type)) throw new Unsupported($"field '{schema.Fields[i].Name}' would be {rel.Cols[i].Type}, not {want}");
                    rel.Cols[i] = rel.Cols[i].With(type: want);
                }
                return rel;
            }

            private static bool Same(DataType a, DataType b) => a.Kind == b.Kind || (a.IsInteger && b.IsInteger);

            private Rel NodeUnchecked(PlanNode n)
            {
                switch (n)
                {
                    case ScanNode s: return Scan(s);
                    case FilterNode f:
                        {
                            var input = Node(f.Input);
                            var (pred, type) = Expr(f.Predicate, Single(input));
                            if (type.Kind != DataTypeKind.Bool) throw new Unsupported("a filter condition is not boolean");
                            return new Rel($"SELECT {Ids(input.Cols, "t")} FROM ({input.Sql}) AS t WHERE {pred}", input.Cols.ToList());
                        }
                    case ProjectNode p:
                        {
                            var input = Node(p.Input);
                            var res = Single(input);
                            var cols = new List<Col>();
                            var sql = new List<string>();
                            for (int i = 0; i < p.Fields.Count; i++)
                            {
                                var (e, type) = Expr(p.Fields[i].Expr, res);
                                cols.Add(new Col(p.Fields[i].Name, null, type, "c" + i));
                                sql.Add($"{e} AS c{i}");
                            }
                            return new Rel($"SELECT {string.Join(", ", sql)}, t.{OrderColumn} FROM ({input.Sql}) AS t", cols);
                        }
                    case ExtendNode x:
                        {
                            var input = Node(x.Input);
                            var res = Single(input);
                            var cols = new List<Col>();
                            var sql = new List<string>();
                            foreach (var c in input.Cols)
                            {
                                if (x.Fields.Any(a => a.Name == c.Name || a.Name == c.BaseName)) continue;
                                sql.Add($"t.{c.Id} AS c{cols.Count}");
                                cols.Add(c.With(id: "c" + cols.Count));
                            }
                            foreach (var a in x.Fields)
                            {
                                var (e, type) = Expr(a.Expr, res);
                                sql.Add($"{e} AS c{cols.Count}");
                                cols.Add(new Col(a.Name, null, type, "c" + cols.Count));
                            }
                            return new Rel($"SELECT {string.Join(", ", sql)}, t.{OrderColumn} FROM ({input.Sql}) AS t", cols);
                        }
                    case AggregateNode a: return Aggregate(a);
                    case SortNode s:
                        {
                            var input = Node(s.Input);
                            var res = Single(input);
                            var keys = s.Keys.Select(k =>
                            {
                                var (e, kt) = Expr(k.Expr, res);
                                NoTextOrder(kt, "a sort key");
                                return $"{e} {(k.Descending ? "DESC" : "ASC")} NULLS {(k.NullsFirst ? "FIRST" : "LAST")}";
                            }).ToList();
                            // Ties keep input order, as the managed sort is stable.
                            return new Rel($"SELECT {string.Join(", ", input.Cols.Select(c => "t." + c.Id))}{(input.Cols.Count > 0 ? ", " : "")}" +
                                $"ROW_NUMBER() OVER (ORDER BY {string.Join(", ", keys)}, t.{OrderColumn}) AS {OrderColumn} FROM ({input.Sql}) AS t", input.Cols.ToList());
                        }
                    case LimitNode l:
                        {
                            var input = Node(l.Input);
                            string lim = (l.Limit.HasValue ? $" LIMIT {l.Limit.Value.ToString(CultureInfo.InvariantCulture)}" : "") + (l.Offset > 0 ? $" OFFSET {l.Offset.ToString(CultureInfo.InvariantCulture)}" : "");
                            return new Rel($"SELECT {Ids(input.Cols, "t")} FROM ({input.Sql}) AS t ORDER BY t.{OrderColumn}{lim}", input.Cols.ToList());
                        }
                    case DistinctNode d:
                        {
                            var input = Node(d.Input);
                            if (input.Cols.Any(c => c.Type.Kind == DataTypeKind.Float64)) throw new Unsupported("distinct over float64 fields (-0 and NaN compare differently)");
                            var ids = string.Join(", ", input.Cols.Select(c => "t." + c.Id));
                            return new Rel($"SELECT {ids}, MIN(t.{OrderColumn}) AS {OrderColumn} FROM ({input.Sql}) AS t GROUP BY {ids}", input.Cols.ToList());
                        }
                    case AliasNode al:
                        {
                            var input = Node(al.Input);
                            return new Rel(input.Sql, input.Cols.Select(c => c.With(name: c.BaseName, qualifier: al.Alias)).ToList());
                        }
                    case JoinNode j: return Join(j);
                    default: throw new Unsupported($"operator '{n.Operator}' is not translated");
                }
            }

            private Rel Scan(ScanNode s)
            {
                if (!_ctx.Datasets.TryGet(s.Dataset, out var ds) || !(ds is DataTable t))
                    throw new Unsupported($"'{s.Dataset}' is not a table of this context");
                if (s.Collection != null && s.Collection != DataTable.RowsCollection) throw new Unsupported($"collection '{s.Collection}'");
                var schema = t.Schema;
                if (_ctx.Security.MaskedFields(t.Name, schema).Count > 0) throw new Unsupported($"'{t.Name}' has masked fields for this caller");
                foreach (var f in schema.Fields) if (!Supported(f.Type)) throw new Unsupported($"field '{t.Name}.{f.Name}' is {f.Type}");
                var name = _tables.FirstOrDefault(kv => kv.Value == t.Name).Key;
                if (name == null) { name = "t" + _tables.Count; _tables[name] = t.Name; }
                string q = s.Alias ?? s.Dataset;
                var cols = schema.Fields.Select((f, i) => new Col(f.Name, q, f.Type, "c" + i)).ToList();
                // Integers are BIGINT inside the statement (the managed engine computes in int64).
                var sel = schema.Fields.Select((f, i) => (f.Type.IsInteger ? $"CAST(f{i} AS BIGINT)" : $"f{i}") + $" AS c{i}");
                return new Rel($"SELECT {string.Join(", ", sel.Concat(new[] { OrderColumn }))} FROM {Dialect.Quote(name)}", cols);
            }

            private Rel Aggregate(AggregateNode a)
            {
                var input = Node(a.Input);
                var res = Single(input);
                var cols = new List<Col>();
                var sql = new List<string>();
                var groups = new List<string>();
                foreach (var g in a.GroupBy)
                {
                    var (e, type) = Expr(g.Expr, res);
                    if (type.Kind == DataTypeKind.Float64) throw new Unsupported("grouping by a float64 value");
                    groups.Add(e);
                    sql.Add($"{e} AS c{cols.Count}");
                    cols.Add(new Col(g.Name, null, type, "c" + cols.Count));
                }
                foreach (var call in a.Aggregates)
                {
                    string arg = null;
                    DataType at = null;
                    if (call.Argument != null) (arg, at) = Expr(call.Argument, res);
                    string d = call.Distinct ? "DISTINCT " : "";
                    string e;
                    DataType type;
                    bool numeric = at != null && at.IsNumeric;
                    switch (call.Function)
                    {
                        case "count" when arg == null && !call.Distinct: e = "COUNT(*)"; type = DataType.Int64; break;
                        case "count" when arg != null: e = $"COUNT({d}{arg})"; type = DataType.Int64; break;
                        case "count_distinct" when arg != null: e = $"COUNT(DISTINCT {arg})"; type = DataType.Int64; break;
                        case "sum" when numeric: e = $"SUM({d}{arg})"; type = at.IsInteger ? DataType.Int64 : DataType.Float64; break;
                        case "mean" when numeric:
                        case "avg" when numeric: e = $"AVG({d}{arg})"; type = DataType.Float64; break;
                        case "min" when at != null && at.Kind != DataTypeKind.Bool && !at.IsText: e = $"MIN({arg})"; type = at; break;
                        case "max" when at != null && at.Kind != DataTypeKind.Bool && !at.IsText: e = $"MAX({arg})"; type = at; break;
                        case "variance" when numeric && !call.Distinct: e = $"VAR_SAMP({arg})"; type = DataType.Float64; break;
                        case "stddev" when numeric && !call.Distinct: e = $"STDDEV_SAMP({arg})"; type = DataType.Float64; break;
                        case "median" when numeric && !call.Distinct: e = $"MEDIAN({arg})"; type = DataType.Float64; break;
                        default: throw new Unsupported($"aggregate '{call.Function}'{(call.Distinct ? " distinct" : "")} over {at?.ToString() ?? "rows"}");
                    }
                    if (call.Distinct && at != null && at.Kind == DataTypeKind.Float64) throw new Unsupported("distinct aggregate over float64");
                    sql.Add($"CAST({e} AS {(type.IsInteger ? "BIGINT" : SqlType(type))}) AS c{cols.Count}");
                    cols.Add(new Col(call.Name, null, type, "c" + cols.Count));
                }
                // Groups in order of first appearance; a global aggregate is one row (also over no rows).
                string order = groups.Count > 0 ? $"MIN(t.{OrderColumn})" : "0";
                return new Rel($"SELECT {string.Join(", ", sql.Concat(new[] { $"{order} AS {OrderColumn}" }))} FROM ({input.Sql}) AS t" +
                    (groups.Count > 0 ? $" GROUP BY {string.Join(", ", groups)}" : ""), cols);
            }

            private static string QualifierOf(PlanNode n, string fallback) => n switch
            {
                ScanNode s => s.Alias ?? s.Dataset,
                AliasNode a => a.Alias,
                FilterNode f => QualifierOf(f.Input, fallback),
                _ => fallback
            };

            private Rel Join(JoinNode j)
            {
                var left = Node(j.Left);
                var right = Node(j.Right);
                string lq = QualifierOf(j.Left, "left"), rq = QualifierOf(j.Right, "right");
                var lf = left.Cols.Select(c => c.Qualifier == null ? c.With(qualifier: lq) : c).ToList();
                var rf = right.Cols.Select(c => c.Qualifier == null ? c.With(qualifier: rq) : c).ToList();
                if (lf.Where(c => c.Qualifier != null).Select(c => c.Qualifier).Intersect(rf.Where(c => c.Qualifier != null).Select(c => c.Qualifier)).Any())
                    throw new Unsupported("both join inputs have the same alias");
                var combined = lf.Select(c => (Col: c, Side: "l")).Concat(rf.Select(c => (Col: c, Side: "r"))).ToList();
                (string, DataType) Both(string name)
                {
                    int i = Resolve(combined.Select(x => x.Col).ToList(), name);
                    return ($"{combined[i].Side}.{combined[i].Col.Id}", combined[i].Col.Type);
                }
                var conds = new List<string>();
                var coalesce = new List<(int L, int R)>();
                if (j.Using != null)
                {
                    foreach (var u in j.Using)
                    {
                        int li = Resolve(lf, u), ri = Resolve(rf, u);
                        if (!KeyCompatible(lf[li].Type, rf[ri].Type)) throw new Unsupported($"join field '{u}' has types {lf[li].Type} and {rf[ri].Type}");
                        conds.Add($"l.{lf[li].Id} = r.{rf[ri].Id}");
                        coalesce.Add((li, ri));
                    }
                }
                if (j.On != null)
                {
                    // Equality of a left and a right field is a hash key in the managed engine: same-family types only.
                    foreach (var c in BinaryExpr.Conjuncts(j.On))
                        if (c is BinaryExpr b && b.Operator == BinaryOperator.Equal && b.Left is ColumnExpr x && b.Right is ColumnExpr y)
                        {
                            var (_, tx) = Both(x.Name);
                            var (_, ty) = Both(y.Name);
                            if (!KeyCompatible(tx, ty)) throw new Unsupported($"join key types {tx} and {ty}");
                        }
                    var (on, type) = Expr(j.On, Both);
                    if (type.Kind != DataTypeKind.Bool) throw new Unsupported("a join condition is not boolean");
                    conds.Add(on);
                }
                string cond = conds.Count == 0 ? "TRUE" : string.Join(" AND ", conds.Select(c => "(" + c + ")"));
                if (j.Kind == JoinKind.Semi || j.Kind == JoinKind.Anti)
                {
                    var keep = lf.Select((c, i) => (Sql: $"l.{c.Id} AS c{i}", Col: c.With(id: "c" + i))).ToList();
                    var lcols = Rename(keep.Select(k => k.Col).ToList(), coalesce.Select(k => k.L).ToHashSet());
                    return new Rel($"SELECT {string.Join(", ", keep.Select(k => k.Sql))}{(keep.Count > 0 ? ", " : "")}l.{OrderColumn} FROM ({left.Sql}) AS l " +
                        $"WHERE {(j.Kind == JoinKind.Anti ? "NOT " : "")}EXISTS (SELECT 1 FROM ({right.Sql}) AS r WHERE {cond})", lcols);
                }
                // Output: left fields, then right fields; using fields once (coalesced for right/full joins).
                var outSql = new List<string>();
                var outCols = new List<Col>();
                var usingLeft = new HashSet<int>(coalesce.Select(k => k.L));
                for (int i = 0; i < lf.Count; i++)
                {
                    int k = coalesce.FindIndex(x => x.L == i);
                    string e = k >= 0 && (j.Kind == JoinKind.Right || j.Kind == JoinKind.Full) ? $"COALESCE(l.{lf[i].Id}, r.{rf[coalesce[k].R].Id})" : $"l.{lf[i].Id}";
                    outSql.Add($"{e} AS c{outCols.Count}");
                    outCols.Add(lf[i].With(id: "c" + outCols.Count));
                }
                var usingRight = new HashSet<int>(coalesce.Select(k => k.R));
                for (int i = 0; i < rf.Count; i++)
                {
                    if (usingRight.Contains(i)) continue;
                    outSql.Add($"r.{rf[i].Id} AS c{outCols.Count}");
                    outCols.Add(rf[i].With(id: "c" + outCols.Count));
                }
                string kind = j.Kind switch { JoinKind.Inner => "JOIN", JoinKind.Left => "LEFT JOIN", JoinKind.Right => "RIGHT JOIN", _ => "FULL JOIN" };
                // Probe order: each left row's matches in right order; unmatched right rows last (right/full).
                return new Rel($"SELECT {string.Join(", ", outSql)}{(outSql.Count > 0 ? ", " : "")}ROW_NUMBER() OVER (ORDER BY (l.{OrderColumn} IS NULL), l.{OrderColumn}, r.{OrderColumn}) AS {OrderColumn} " +
                    $"FROM ({left.Sql}) AS l {kind} ({right.Sql}) AS r ON {cond}", Rename(outCols, usingLeft, lf.Count));
            }

            /// <summary>The managed join's names: using fields unqualified; others bare unless they collide, then alias-qualified.</summary>
            private static List<Col> Rename(List<Col> cols, HashSet<int> usingLeft, int leftCount = int.MaxValue)
            {
                var adjusted = cols.Select((c, i) => i < leftCount && usingLeft.Contains(i) ? c.With(name: c.BaseName, qualifier: null) : c).ToList();
                var counts = adjusted.GroupBy(c => c.BaseName).ToDictionary(g => g.Key, g => g.Count());
                return adjusted.Select(c => counts[c.BaseName] > 1 && c.Qualifier != null ? c.With(name: c.Qualifier + "." + c.BaseName) : c.With(name: c.BaseName)).ToList();
            }

            private static bool KeyCompatible(DataType a, DataType b) => (a.IsInteger && b.IsInteger) || a.Kind == b.Kind;

            private static Resolver Single(Rel input) => name =>
            {
                int i = Resolve(input.Cols, name);
                return ($"t.{input.Cols[i].Id}", input.Cols[i].Type);
            };

            /// <summary>The managed engine's field resolution (exact name, then alias.field, then unique base name).</summary>
            private static int Resolve(List<Col> cols, string name)
            {
                if (name.StartsWith("$", StringComparison.Ordinal)) throw new Unsupported($"role reference '{name}'");
                var exact = Enumerable.Range(0, cols.Count).Where(i => cols[i].Name == name).ToList();
                if (exact.Count == 1) return exact[0];
                if (exact.Count > 1) throw new Unsupported($"ambiguous field '{name}'");
                int dot = name.IndexOf('.');
                if (dot > 0)
                {
                    string q = name.Substring(0, dot), n = name.Substring(dot + 1);
                    var hits = Enumerable.Range(0, cols.Count).Where(i => cols[i].Qualifier == q && cols[i].BaseName == n).ToList();
                    if (hits.Count == 1) return hits[0];
                    if (hits.Count > 1) throw new Unsupported($"ambiguous field '{name}'");
                }
                var byBase = Enumerable.Range(0, cols.Count).Where(i => cols[i].BaseName == name).ToList();
                if (byBase.Count == 1) return byBase[0];
                throw new Unsupported($"field '{name}' does not resolve");
            }

            // ── Expressions ────────────────────────────────────────

            private (string Sql, DataType Type) Expr(ScalarExpr e, Resolver col)
            {
                switch (e)
                {
                    case ColumnExpr c: return col(c.Name);
                    case LiteralExpr l: return Literal(l.Value, l.Type);
                    case ParameterExpr p:
                        {
                            if (!_params.TryGet(p.Name, out var v, out var t, out var has) || !has) throw new Unsupported($"parameter '{p.Name}' has no value");
                            return Literal(v, t ?? (v == null ? DataType.Null : LiteralExpr.InferType(v)));
                        }
                    case UnaryExpr u:
                        {
                            var (a, t) = Expr(u.Operand, col);
                            switch (u.Operator)
                            {
                                case UnaryOperator.IsNull: return ($"({a} IS NULL)", DataType.Bool);
                                case UnaryOperator.IsNotNull: return ($"({a} IS NOT NULL)", DataType.Bool);
                                case UnaryOperator.Not when t.Kind == DataTypeKind.Bool: return ($"(NOT {a})", DataType.Bool);
                                case UnaryOperator.Negate when t.IsInteger: return ($"(-{a})", DataType.Int64);
                                case UnaryOperator.Negate when t.Kind == DataTypeKind.Float64: return ($"(-{a})", DataType.Float64);
                            }
                            throw new Unsupported($"{u.Operator} of {t}");
                        }
                    case BinaryExpr b: return Binary(b, col);
                    case InExpr i:
                        {
                            if (i.ListParameter != null) throw new Unsupported("IN with a list parameter");
                            var (a, t) = Expr(i.Operand, col);
                            var items = i.Values.Select(v => Expr(v, col)).ToList();
                            if (items.Count == 0) throw new Unsupported("empty IN list");
                            foreach (var it in items) if (!Comparable(t, it.Type)) throw new Unsupported($"IN list of {it.Type} for {t}");
                            return ($"({a} {(i.Negated ? "NOT IN" : "IN")} ({string.Join(", ", items.Select(x => x.Sql))}))", DataType.Bool);
                        }
                    case CaseExpr cs:
                        {
                            var parts = new List<string>();
                            DataType type = null;
                            foreach (var (w, th) in cs.Branches)
                            {
                                var (ws, wt) = Expr(w, col);
                                if (wt.Kind != DataTypeKind.Bool) throw new Unsupported("CASE condition is not boolean");
                                var (ts, tt) = Expr(th, col);
                                type = Common(type, tt);
                                parts.Add($"WHEN {ws} THEN {ts}");
                            }
                            if (cs.Else != null) { var (es, et) = Expr(cs.Else, col); type = Common(type, et); parts.Add($"ELSE {es}"); }
                            return ($"(CASE {string.Join(" ", parts)} END)", type);
                        }
                    case CastExpr c:
                        {
                            var (a, t) = Expr(c.Operand, col);
                            if (c.Type.Kind == DataTypeKind.Float64 && t.IsNumeric && Supported(t)) return ($"CAST({a} AS DOUBLE)", DataType.Float64);
                            if (c.Type.Kind == DataTypeKind.Int64 && t.IsInteger) return (a, DataType.Int64);
                            throw new Unsupported($"cast of {t} to {c.Type}");
                        }
                    case CallExpr call: return Call(call, col);
                    default: throw new Unsupported($"expression '{e.Kind}'");
                }
            }

            private static DataType Common(DataType a, DataType b)
            {
                if (b.Kind == DataTypeKind.Null) return a ?? b;
                if (a == null || a.Kind == DataTypeKind.Null) return b;
                if (!TypeRules.TryCommon(a, b, out var c) || !Supported(c)) throw new Unsupported($"no common type of {a} and {b}");
                return c;
            }

            /// <summary>
            /// Pairs whose comparison means the same in both engines. Integers against floats are not: DuckDB
            /// converts the integer to DOUBLE (2^53 + 1 = 2^53.0), the managed engine compares exactly.
            /// </summary>
            private static bool Comparable(DataType a, DataType b)
                => a.Kind == DataTypeKind.Null || b.Kind == DataTypeKind.Null || (a.IsInteger && b.IsInteger) || (a.Kind == DataTypeKind.Float64 && b.Kind == DataTypeKind.Float64)
                   || (a.IsText && b.IsText) || (a.Kind == DataTypeKind.Bool && b.Kind == DataTypeKind.Bool);

            /// <summary>
            /// Text order differs: .NET compares UTF-16 code units, DuckDB UTF-8 bytes (U+FF61 and U+1F600 sort the
            /// other way round). Equality, grouping and substring tests agree; ordering of text does not.
            /// </summary>
            private static void NoTextOrder(DataType t, string what)
            {
                if (t.IsText) throw new Unsupported($"{what} orders text (UTF-16 vs UTF-8 order)");
            }

            private (string, DataType) Literal(object v, DataType t)
            {
                switch (v)
                {
                    case null: return t != null && Supported(t) ? ($"CAST(NULL AS {SqlType(t)})", t) : ("NULL", DataType.Null);
                    case bool b: return (b ? "TRUE" : "FALSE", DataType.Bool);
                    case int i: return ($"CAST({i.ToString(CultureInfo.InvariantCulture)} AS BIGINT)", DataType.Int32);
                    case long l: return ($"CAST({l.ToString(CultureInfo.InvariantCulture)} AS BIGINT)", DataType.Int64);
                    case double d when !double.IsNaN(d) && !double.IsInfinity(d): return ($"CAST('{d.ToString("R", CultureInfo.InvariantCulture)}' AS DOUBLE)", DataType.Float64);
                    case string s: return ("'" + s.Replace("'", "''") + "'", DataType.String);
                    default: throw new Unsupported($"literal of type {v.GetType().Name}");
                }
            }

            private (string, DataType) Binary(BinaryExpr b, Resolver col)
            {
                var (l, lt) = Expr(b.Left, col);
                var (r, rt) = Expr(b.Right, col);
                switch (b.Operator)
                {
                    case BinaryOperator.And:
                    case BinaryOperator.Or:
                        if (lt.Kind != DataTypeKind.Bool || rt.Kind != DataTypeKind.Bool) throw new Unsupported($"{b.Operator} of {lt} and {rt}");
                        return ($"({l} {(b.Operator == BinaryOperator.And ? "AND" : "OR")} {r})", DataType.Bool);
                    case BinaryOperator.Equal:
                    case BinaryOperator.NotEqual:
                    case BinaryOperator.Less:
                    case BinaryOperator.LessOrEqual:
                    case BinaryOperator.Greater:
                    case BinaryOperator.GreaterOrEqual:
                        {
                            if (lt.Kind == DataTypeKind.Null || rt.Kind == DataTypeKind.Null) return ("CAST(NULL AS BOOLEAN)", DataType.Bool);
                            if (!Comparable(lt, rt)) throw new Unsupported($"comparison of {lt} and {rt}");
                            if (b.Operator != BinaryOperator.Equal && b.Operator != BinaryOperator.NotEqual) NoTextOrder(lt, "a comparison");
                            string op = b.Operator switch
                            {
                                BinaryOperator.Equal => "=", BinaryOperator.NotEqual => "<>", BinaryOperator.Less => "<",
                                BinaryOperator.LessOrEqual => "<=", BinaryOperator.Greater => ">", _ => ">="
                            };
                            return ($"({l} {op} {r})", DataType.Bool);
                        }
                    case BinaryOperator.Like:
                        // '_' is one UTF-16 code unit in the managed engine but one code point in DuckDB.
                        if (!lt.IsText || !(b.Right is LiteralExpr pl && pl.Value is string pattern) || pattern.IndexOf('\\') >= 0 || pattern.IndexOf('_') >= 0)
                            throw new Unsupported("LIKE needs a text operand and a literal pattern without '_' or backslashes");
                        return ($"({l} LIKE {r})", DataType.Bool);
                    case BinaryOperator.StartsWith:
                    case BinaryOperator.EndsWith:
                    case BinaryOperator.Contains:
                        if (!lt.IsText || !rt.IsText) throw new Unsupported($"{b.Operator} of {lt} and {rt}");
                        string fn = b.Operator == BinaryOperator.StartsWith ? "starts_with" : b.Operator == BinaryOperator.EndsWith ? "suffix" : "contains";
                        return ($"{fn}({l}, {r})", DataType.Bool);
                }
                if (lt.Kind == DataTypeKind.Null || rt.Kind == DataTypeKind.Null) throw new Unsupported("arithmetic with a null literal");
                if (b.Operator == BinaryOperator.Add && lt.IsText && rt.IsText) return ($"({l} || {r})", DataType.String);
                if (!lt.IsNumeric || !rt.IsNumeric || !Supported(lt) || !Supported(rt)) throw new Unsupported($"{b.Operator} of {lt} and {rt}");
                bool ints = lt.IsInteger && rt.IsInteger;
                switch (b.Operator)
                {
                    case BinaryOperator.Add: return ints ? ($"({l} + {r})", DataType.Int64) : (Finite($"({l} + {r})"), DataType.Float64);
                    case BinaryOperator.Subtract: return ints ? ($"({l} - {r})", DataType.Int64) : (Finite($"({l} - {r})"), DataType.Float64);
                    case BinaryOperator.Multiply: return ints ? ($"({l} * {r})", DataType.Int64) : (Finite($"({l} * {r})"), DataType.Float64);
                    // Division by zero is missing in the managed engine; integer / integer is float64.
                    case BinaryOperator.Divide: return (Finite($"(CAST({l} AS DOUBLE) / NULLIF(CAST({r} AS DOUBLE), 0))"), DataType.Float64);
                    case BinaryOperator.Modulo:
                        if (!ints) throw new Unsupported("float modulo (DuckDB's differs from .NET's for negative operands)");
                        return ($"({l} % NULLIF({r}, 0))", DataType.Int64);
                }
                throw new Unsupported($"operator {b.Operator}");
            }

            /// <summary>NaN and infinities are missing in the managed engine.</summary>
            private static string Finite(string e) => $"(CASE WHEN isfinite({e}) THEN {e} END)";

            private (string, DataType) Call(CallExpr call, Resolver col)
            {
                var args = call.Args.Select(a => Expr(a, col)).ToList();
                string f = call.Function.ToLowerInvariant();
                if (args.Count == 1)
                {
                    var (a, t) = args[0];
                    switch (f)
                    {
                        // lower, upper and length are not translated: case mappings differ (ß, İ) and length counts
                        // UTF-16 code units in the managed engine but code points in DuckDB.
                        case "abs" when t.IsInteger: return ($"abs({a})", t);
                        case "abs" when t.Kind == DataTypeKind.Float64: return ($"abs({a})", DataType.Float64);
                        case "floor" when t.Kind == DataTypeKind.Float64 || t.IsInteger: return ($"floor(CAST({a} AS DOUBLE))", DataType.Float64);
                        case "ceil" when t.Kind == DataTypeKind.Float64 || t.IsInteger: return ($"ceil(CAST({a} AS DOUBLE))", DataType.Float64);
                    }
                }
                throw new Unsupported($"function {call.Function}({string.Join(", ", args.Select(a => a.Type))})");
            }
        }
    }

    /// <summary>
    /// DuckDB as a query execution provider (SPEC §20): plans that <see cref="DuckDbSql"/> can translate
    /// run as one SQL statement in DuckDB, with copies of the scanned tables sent as Arrow. DuckDB
    /// itself runs behind an <see cref="IOperatorExecutor"/> that implements the
    /// <see cref="OperatorName"/> operator — in WebGL, DuckDB-Wasm in a Web Worker
    /// (<c>WebWorkerExecutor</c>; loaded from a URL the app configures, never bundled).
    /// </summary>
    /// <remarks>
    /// Register it with <c>context.Queries.RegisterProvider</c> where waiting for the executor is
    /// allowed (a platform with threads); there the engine hands it whole plans. On platforms
    /// without threads a query cannot wait for a worker, so <see cref="CanExecute"/> declines and
    /// <see cref="QueryAsync"/> is the way in.
    /// </remarks>
    public sealed class DuckDbExecutionProvider : IExecutionProvider
    {
        /// <summary>The operator the executor must implement: inputs are tables named as in <see cref="DuckDbSql.Tables"/>, parameter <c>sql</c>, output table <c>result</c>.</summary>
        public const string OperatorName = "duckdb.query";

        [ThreadStatic] private static int _compiling;
        private readonly DataContext _context;
        private readonly IOperatorExecutor _executor;

        public DuckDbExecutionProvider(DataContext context, IOperatorExecutor executor)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            AllowBlocking = context.Platform.Scheduler.UsesBackgroundThreads;
        }

        public string Name => "duckdb";

        public bool IsRemote => _executor.IsRemote;

        /// <summary>Whether synchronous queries may wait for the executor. Default: when the platform has threads.</summary>
        public bool AllowBlocking { get; set; }

        /// <summary>Statements sent so far (diagnostics).</summary>
        public int Statements => _statements;
        private int _statements;

        public bool CanExecute(PlanNode plan)
        {
            if (!AllowBlocking || _compiling > 0) return false;
            return Compile(plan, ParameterValues.None, out _, out _);
        }

        /// <summary>Translates a plan (not re-entrantly: validating inside the engine would ask this provider again).</summary>
        public bool Compile(PlanNode plan, ParameterValues parameters, out DuckDbSql sql, out string reason)
        {
            _compiling++;
            try { return DuckDbSql.TryCompile(_context, plan, parameters, out sql, out reason); }
            finally { _compiling--; }
        }

        public IEnumerable<object[]> Execute(PlanNode plan, IReadOnlyList<QueryField> fields, ParameterValues parameters, CancellationToken ct)
        {
            if (!Compile(plan, parameters, out var sql, out var reason)) throw new CapabilityNotSupportedException("duckdb", reason);
            return RunAsync(sql, ct).GetAwaiter().GetResult().Rows;
        }

        /// <summary>Runs a plan in DuckDB and returns its rows (fields and order as the managed engine gives them). Works without threads.</summary>
        public Task<RowSet> QueryAsync(PlanNode plan, ParameterValues parameters = null, CancellationToken ct = default)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (!Compile(plan, parameters ?? ParameterValues.None, out var sql, out var reason))
                throw new CapabilityNotSupportedException("duckdb", $"the plan cannot run in DuckDB: {reason}.");
            _context.Queries.Authorizer?.Authorize(new QueryAccess(plan, sql.Tables.Values.ToList(), IsRemote, new[] { Name }));
            return RunAsync(sql, ct);
        }

        public Task<RowSet> QueryAsync(Plan.Query query, ParameterValues parameters = null, CancellationToken ct = default) => QueryAsync(query.Plan, parameters, ct);

        private async Task<RowSet> RunAsync(DuckDbSql sql, CancellationToken ct)
        {
            var inputs = new Dictionary<string, OperatorValue>(StringComparer.Ordinal);
            foreach (var kv in sql.Tables)
            {
                _context.Security.Demand(Security.DataAction.Read, "dataset", kv.Value);
                inputs[kv.Key] = OperatorValue.Of(DuckDbSql.Upload(_context.Datasets.GetTable(kv.Value)));
            }
            Interlocked.Increment(ref _statements);
            var result = await _executor.ExecuteAsync(OperatorName, inputs, new Dictionary<string, object> { ["sql"] = sql.Sql }, ct).ConfigureAwait(false);
            var table = result.Table("result");
            if (table.Schema.Fields.Count != sql.Schema.Fields.Count)
                throw new QueryExecutionException($"DuckDB returned {table.Schema.Fields.Count} fields, expected {sql.Schema.Fields.Count}.");
            var types = sql.Schema.Fields.Select(f => f.Type).ToArray();
            return new RowSet(sql.Schema, table.Rows.Select(r => r.Select((v, i) => DataValues.Normalize(v, types[i])).ToArray()).ToList());
        }
    }
}
