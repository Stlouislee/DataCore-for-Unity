using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Plan
{
    /// <summary>Comparison operators for the fluent <c>Where(field, op, value)</c> form.</summary>
    public enum CompareOp
    {
        Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
        Like, StartsWith, EndsWith, Contains
    }

    /// <summary>Aggregate helpers: <c>Agg.Sum("revenue")</c>, <c>Agg.Count()</c>, …</summary>
    public static class Agg
    {
        public static AggregateCall Count(string alias = "count") => new AggregateCall("count", null, alias);
        public static AggregateCall Count(string field, string alias) => new AggregateCall("count", new ColumnExpr(field), alias);
        public static AggregateCall CountDistinct(string field, string alias = null) => new AggregateCall("count", new ColumnExpr(field), alias ?? "count_distinct_" + field, distinct: true);
        public static AggregateCall Sum(string field, string alias = null) => new AggregateCall("sum", new ColumnExpr(field), alias);
        public static AggregateCall Sum(ScalarExpr value, string alias) => new AggregateCall("sum", value, alias);
        public static AggregateCall Mean(string field, string alias = null) => new AggregateCall("mean", new ColumnExpr(field), alias);
        public static AggregateCall Min(string field, string alias = null) => new AggregateCall("min", new ColumnExpr(field), alias);
        public static AggregateCall Max(string field, string alias = null) => new AggregateCall("max", new ColumnExpr(field), alias);
        public static AggregateCall Variance(string field, string alias = null) => new AggregateCall("variance", new ColumnExpr(field), alias);
        public static AggregateCall StdDev(string field, string alias = null) => new AggregateCall("stddev", new ColumnExpr(field), alias);
        public static AggregateCall Median(string field, string alias = null) => new AggregateCall("median", new ColumnExpr(field), alias);
        public static AggregateCall Of(string function, string field, string alias = null) => new AggregateCall(function, field != null ? new ColumnExpr(field) : null, alias);
    }

    /// <summary>
    /// Fluent construction of query plans (SPEC §7.2 "Fluent C#" front end). Every method returns
    /// a new builder; <see cref="Plan"/> is the portable <see cref="PlanNode"/>.
    /// </summary>
    /// <example><code>
    /// var plan = Query.From("orders")
    ///     .Where("region", CompareOp.Equal, Query.Param("region"))
    ///     .GroupBy("category")
    ///     .Aggregate(Agg.Sum("revenue", "total_revenue"));
    /// var result = context.Queries.Execute(plan, new ParameterValues().Set("region", "Auckland"));
    /// </code></example>
    public sealed class Query
    {
        private Query(PlanNode plan) { Plan = plan ?? throw new ArgumentNullException(nameof(plan)); }

        public PlanNode Plan { get; }

        public static implicit operator PlanNode(Query q) => q.Plan;

        public static Query From(string dataset, string alias = null) => new Query(new ScanNode(dataset, null, alias));
        public static Query Nodes(string graph, string alias = null) => new Query(new ScanNode(graph, DataGraph.NodesCollection, alias));
        public static Query Edges(string graph, string alias = null) => new Query(new ScanNode(graph, DataGraph.EdgesCollection, alias));
        public static Query Of(PlanNode plan) => new Query(plan);
        public static Query Values(Schema schema, params object[][] rows) => new Query(new ValuesNode(schema, rows));

        public static ColumnExpr Col(string name) => new ColumnExpr(name);
        public static ParameterExpr Param(string name) => new ParameterExpr(name);
        public static LiteralExpr Lit(object value, DataType type = null) => new LiteralExpr(value, type);

        // ── Graph sources ──────────────────────────────────────────

        public static Query Neighbors(string graph, object start, EdgeDirection direction = EdgeDirection.Out, string edgeType = null,
            int minDepth = 1, int maxDepth = 1, TraversalOrder order = TraversalOrder.BreadthFirst)
            => new Query(new GraphNeighborsNode(graph, AsExpr(start), direction, edgeType, minDepth, maxDepth, order));

        public static Query ShortestPath(string graph, object from, object to, EdgeDirection direction = EdgeDirection.Out, string edgeType = null, string weightField = null)
            => new Query(new ShortestPathNode(graph, AsExpr(from), AsExpr(to), direction, edgeType, weightField));

        public static Query Match(string graph, IReadOnlyList<PatternNode> nodes, IReadOnlyList<PatternEdge> edges)
            => new Query(new PatternMatchNode(graph, nodes, edges));

        // ── Relational operators ───────────────────────────────────

        public Query Where(ScalarExpr predicate) => new Query(new FilterNode(Plan, predicate));

        /// <summary><c>Where("region", CompareOp.Equal, "Auckland")</c>; the value may be a literal, a <see cref="ParameterExpr"/> or any expression.</summary>
        public Query Where(string field, CompareOp op, object value)
        {
            var l = new ColumnExpr(field);
            var r = AsExpr(value);
            BinaryOperator b = op switch
            {
                CompareOp.Equal => BinaryOperator.Equal,
                CompareOp.NotEqual => BinaryOperator.NotEqual,
                CompareOp.Less => BinaryOperator.Less,
                CompareOp.LessOrEqual => BinaryOperator.LessOrEqual,
                CompareOp.Greater => BinaryOperator.Greater,
                CompareOp.GreaterOrEqual => BinaryOperator.GreaterOrEqual,
                CompareOp.Like => BinaryOperator.Like,
                CompareOp.StartsWith => BinaryOperator.StartsWith,
                CompareOp.EndsWith => BinaryOperator.EndsWith,
                _ => BinaryOperator.Contains
            };
            return Where(new BinaryExpr(b, l, r));
        }

        public Query WhereNull(string field) => Where(new UnaryExpr(UnaryOperator.IsNull, new ColumnExpr(field)));
        public Query WhereNotNull(string field) => Where(new UnaryExpr(UnaryOperator.IsNotNull, new ColumnExpr(field)));

        public Query WhereIn(string field, params object[] values) => Where(new InExpr(new ColumnExpr(field), values.Select(AsExpr).ToArray()));

        /// <summary>Membership in a list-valued parameter (e.g. a selection's ids, SPEC §9.2).</summary>
        public Query WhereInParameter(string field, string listParameter) => Where(new InExpr(new ColumnExpr(field), listParameter));

        public Query WhereIn(string field, Query subquery) => Where(new InSubqueryExpr(new ColumnExpr(field), subquery.Plan));

        public Query Select(params NamedExpr[] fields) => new Query(new ProjectNode(Plan, fields));
        public Query Select(params string[] fields) => Select(fields.Select(f => (NamedExpr)f).ToArray());

        /// <summary>Adds (or replaces) a computed field, keeping the others. Needs the input's field names.</summary>
        public Query WithColumn(string name, ScalarExpr value, IEnumerable<string> keep)
            => new Query(new ProjectNode(Plan, keep.Where(k => k != name).Select(k => (NamedExpr)k).Concat(new[] { new NamedExpr(name, value) }).ToArray()));

        public GroupedQuery GroupBy(params string[] fields) => new GroupedQuery(Plan, fields.Select(f => (NamedExpr)f).ToArray());
        public GroupedQuery GroupBy(params NamedExpr[] keys) => new GroupedQuery(Plan, keys);
        public Query Aggregate(params AggregateCall[] aggregates) => new Query(new AggregateNode(Plan, Array.Empty<NamedExpr>(), aggregates));

        public Query OrderBy(string field) => OrderBy(new SortKey(new ColumnExpr(field)));
        public Query OrderByDescending(string field) => OrderBy(new SortKey(new ColumnExpr(field), descending: true));

        /// <summary>Adds sort keys; consecutive calls build one multi-key sort.</summary>
        public Query OrderBy(params SortKey[] keys)
            => Plan is SortNode s ? new Query(new SortNode(s.Input, s.Keys.Concat(keys).ToArray())) : new Query(new SortNode(Plan, keys));

        public Query ThenBy(string field) => OrderBy(field);
        public Query ThenByDescending(string field) => OrderByDescending(field);

        public Query Limit(long count) => new Query(new LimitNode(Plan, count));
        public Query Skip(long offset) => new Query(new LimitNode(Plan, null, offset));

        /// <summary>Offset paging; page numbers start at 1.</summary>
        public Query Page(int page, int pageSize)
        {
            if (page < 1) throw new ArgumentOutOfRangeException(nameof(page));
            if (pageSize < 1) throw new ArgumentOutOfRangeException(nameof(pageSize));
            return new Query(new LimitNode(Plan, pageSize, (long)(page - 1) * pageSize));
        }

        /// <summary>
        /// Keyset (cursor) paging (SPEC §7.1 Pagination): orders by <paramref name="keys"/> and
        /// returns the page after <paramref name="after"/> (a cursor from <see cref="NextCursor"/>;
        /// <c>null</c> for the first page). Stable under inserts and deletes, unlike offsets.
        /// The keys must be non-missing and together unique (include the primary key).
        /// </summary>
        public Query PageAfter(IReadOnlyList<SortKey> keys, int pageSize, string after = null)
        {
            if (keys == null || keys.Count == 0) throw new ArgumentException("Keyset paging needs sort keys.", nameof(keys));
            var q = this;
            if (after != null)
            {
                // Cursor values are typed literals, so decimals, timestamps, dates and ids compare exactly.
                var values = JsonNode.Parse(after).Items.Select(i => i.Kind == JsonKind.Object && i.Has("expr") ? ScalarExpr.FromJson(i) : PlanNode.LiteralFromJson(i)).ToList();
                if (values.Count != keys.Count) throw new ArgumentException("The cursor does not match the sort keys.", nameof(after));
                ScalarExpr cond = null;
                for (int i = keys.Count - 1; i >= 0; i--)
                {
                    var cmp = new BinaryExpr(keys[i].Descending ? BinaryOperator.Less : BinaryOperator.Greater, keys[i].Expr, values[i]);
                    cond = cond == null ? cmp : new BinaryExpr(BinaryOperator.Or, cmp,
                        new BinaryExpr(BinaryOperator.And, new BinaryExpr(BinaryOperator.Equal, keys[i].Expr, values[i]), cond));
                }
                q = q.Where(cond);
            }
            return q.OrderBy(keys.ToArray()).Limit(pageSize);
        }

        /// <summary>Cursor for the page after <paramref name="page"/>, or <c>null</c> if it was the last.</summary>
        public static string NextCursor(QueryResult page, IReadOnlyList<string> keyFields, int pageSize)
        {
            if (page.Count < pageSize || page.Count == 0) return null;
            var last = page.Rows[page.Count - 1];
            return JsonNode.Array(keyFields.Select(f =>
            {
                int i = page.Schema.IndexOf(f);
                if (i < 0) throw new ArgumentException($"The page has no field '{f}'.", nameof(keyFields));
                return new LiteralExpr(last[i], page.Schema.Fields[i].Type).ToJson();
            })).ToString();
        }

        public Query Distinct() => new Query(new DistinctNode(Plan));

        public Query Join(Query right, ScalarExpr on, JoinKind kind = JoinKind.Inner) => new Query(new JoinNode(kind, Plan, right.Plan, on));
        public Query Join(Query right, string usingField, JoinKind kind = JoinKind.Inner) => new Query(new JoinNode(kind, Plan, right.Plan, null, new[] { usingField }));
        public Query Join(string dataset, string usingField, JoinKind kind = JoinKind.Inner) => Join(From(dataset), usingField, kind);
        public Query LeftJoin(Query right, ScalarExpr on) => Join(right, on, JoinKind.Left);
        public Query SemiJoin(Query right, ScalarExpr on) => Join(right, on, JoinKind.Semi);
        public Query AntiJoin(Query right, ScalarExpr on) => Join(right, on, JoinKind.Anti);

        public Query Union(Query other, bool all = false) => new Query(new SetOpNode(SetOperation.Union, Plan, other.Plan, all));
        public Query Intersect(Query other, bool all = false) => new Query(new SetOpNode(SetOperation.Intersect, Plan, other.Plan, all));
        public Query Except(Query other, bool all = false) => new Query(new SetOpNode(SetOperation.Difference, Plan, other.Plan, all));

        public Query Window(params WindowCall[] functions) => new Query(new WindowNode(Plan, functions));

        public Query Pivot(IReadOnlyList<string> rows, string column, IEnumerable<object> values, AggregateCall aggregate)
            => new Query(new PivotNode(Plan, rows, column, values.Select(v => new LiteralExpr(v)).ToArray(), aggregate));

        public Query Unpivot(IReadOnlyList<string> columns, string nameField = "name", string valueField = "value")
            => new Query(new UnpivotNode(Plan, columns, nameField, valueField));

        public Query Apply(string extensionOperator, JsonNode arguments = null)
            => new Query(new ExtensionOperatorNode(extensionOperator, new[] { Plan }, arguments));

        // ── Execution shortcuts ────────────────────────────────────

        public QueryResult Execute(DataContext context, ParameterValues parameters = null, QueryOptions options = null)
            => context.Queries.Execute(Plan, parameters, options);

        public string ToJson(bool indented = false) => Plan.ToJsonText(indented);

        public override string ToString() => ToJson();

        internal static ScalarExpr AsExpr(object value) => value as ScalarExpr ?? new LiteralExpr(value);
    }

    /// <summary>A query with group keys, waiting for its aggregates.</summary>
    public sealed class GroupedQuery
    {
        private readonly PlanNode _input;
        private readonly NamedExpr[] _keys;

        internal GroupedQuery(PlanNode input, NamedExpr[] keys) { _input = input; _keys = keys; }

        public Query Aggregate(params AggregateCall[] aggregates) => Query.Of(new AggregateNode(_input, _keys, aggregates));

        /// <summary>Distinct key combinations only.</summary>
        public Query Keys() => Query.Of(new AggregateNode(_input, _keys, Array.Empty<AggregateCall>()));
    }

    /// <summary>Window helpers: <c>Win.RowNumber("rn", partitionBy: …, orderBy: …)</c>.</summary>
    public static class Win
    {
        public static WindowCall RowNumber(string name, string[] partitionBy = null, SortKey[] orderBy = null) => Make(name, "row_number", null, partitionBy, orderBy);
        public static WindowCall Rank(string name, SortKey[] orderBy, string[] partitionBy = null) => Make(name, "rank", null, partitionBy, orderBy);
        public static WindowCall DenseRank(string name, SortKey[] orderBy, string[] partitionBy = null) => Make(name, "dense_rank", null, partitionBy, orderBy);
        public static WindowCall Lag(string name, string field, SortKey[] orderBy, int offset = 1, string[] partitionBy = null)
            => Make(name, "lag", new ScalarExpr[] { new ColumnExpr(field), new LiteralExpr((long)offset) }, partitionBy, orderBy);
        public static WindowCall Lead(string name, string field, SortKey[] orderBy, int offset = 1, string[] partitionBy = null)
            => Make(name, "lead", new ScalarExpr[] { new ColumnExpr(field), new LiteralExpr((long)offset) }, partitionBy, orderBy);

        /// <summary>Running aggregate from the partition start to the current row.</summary>
        public static WindowCall Cumulative(string name, string function, string field, SortKey[] orderBy, string[] partitionBy = null)
            => Make(name, function, new ScalarExpr[] { new ColumnExpr(field) }, partitionBy, orderBy);

        /// <summary>Aggregate over the current row and the <paramref name="preceding"/> rows before it.</summary>
        public static WindowCall Rolling(string name, string function, string field, int preceding, SortKey[] orderBy, string[] partitionBy = null)
            => new WindowCall(name, function, new ScalarExpr[] { new ColumnExpr(field) }, partitionBy?.Select(p => (ScalarExpr)new ColumnExpr(p)).ToArray(), orderBy, preceding, 0);

        private static WindowCall Make(string name, string fn, ScalarExpr[] args, string[] partitionBy, SortKey[] orderBy)
            => new WindowCall(name, fn, args, partitionBy?.Select(p => (ScalarExpr)new ColumnExpr(p)).ToArray(), orderBy);
    }
}
