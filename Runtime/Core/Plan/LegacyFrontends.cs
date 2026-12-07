#pragma warning disable CS0618 // the legacy interfaces are obsolete; this file is their bridge to the IR
using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Plan
{
    /// <summary>
    /// The legacy fluent interface <see cref="ITabularQuery"/> as a front-end of the query IR (SPEC §7.2:
    /// 现有 ITabularQuery/IGraphQuery 改为 IR 前端). Every call adds a plan node; execution goes through
    /// the query engine (validation, pushdown, security, diagnostics); <see cref="Plan"/> is the IR, so a
    /// legacy query can be saved, explained or sent like any other.
    /// </summary>
    public sealed class IrTabularQuery : ITabularQuery
    {
        private readonly DataContext _context;
        private readonly string _dataset;
        private readonly PlanNode _plan;
        private readonly string[] _columns;
        private readonly long _skip;
        private readonly long? _limit;

        internal IrTabularQuery(DataContext context, string dataset, PlanNode plan, string[] columns = null, long skip = 0, long? limit = null)
        { _context = context; _dataset = dataset; _plan = plan; _columns = columns; _skip = skip; _limit = limit; }

        /// <summary>The IR this query stands for.</summary>
        public PlanNode Plan
        {
            get
            {
                var p = _plan;
                if (_skip > 0 || _limit.HasValue) p = new LimitNode(p, _limit, _skip);
                if (_columns != null) p = new ProjectNode(p, _columns.Select(c => (NamedExpr)c).ToArray());
                return p;
            }
        }

        private IrTabularQuery With(PlanNode p) => new IrTabularQuery(_context, _dataset, p, _columns, _skip, _limit);
        private IrTabularQuery Filter(ScalarExpr e)
        {
            if (_skip > 0 || _limit.HasValue) throw new InvalidOperationException("Add filters before Skip/Limit/Page.");
            return With(new FilterNode(_plan, e));
        }
        private static ScalarExpr Col(string c) => new ColumnExpr(c);
        private static ScalarExpr Lit(object v) => new LiteralExpr(v);
        private static ScalarExpr Bin(BinaryOperator op, string c, object v) => new BinaryExpr(op, Col(c), Lit(v));

        public ITabularQuery WhereEquals(string column, object value) => Filter(value == null ? new UnaryExpr(UnaryOperator.IsNull, Col(column)) : Bin(BinaryOperator.Equal, column, value));
        public ITabularQuery WhereNotEquals(string column, object value) => Filter(value == null ? new UnaryExpr(UnaryOperator.IsNotNull, Col(column)) : Bin(BinaryOperator.NotEqual, column, value));
        public ITabularQuery WhereGreaterThan(string column, double value) => Filter(Bin(BinaryOperator.Greater, column, value));
        public ITabularQuery WhereGreaterThanOrEqual(string column, double value) => Filter(Bin(BinaryOperator.GreaterOrEqual, column, value));
        public ITabularQuery WhereLessThan(string column, double value) => Filter(Bin(BinaryOperator.Less, column, value));
        public ITabularQuery WhereLessThanOrEqual(string column, double value) => Filter(Bin(BinaryOperator.LessOrEqual, column, value));
        public ITabularQuery WhereBetween(string column, double min, double max)
            => Filter(new BinaryExpr(BinaryOperator.And, Bin(BinaryOperator.GreaterOrEqual, column, min), Bin(BinaryOperator.LessOrEqual, column, max)));
        public ITabularQuery WhereContains(string column, string value) => Filter(Bin(BinaryOperator.Contains, column, value));
        public ITabularQuery WhereStartsWith(string column, string value) => Filter(Bin(BinaryOperator.StartsWith, column, value));
        public ITabularQuery WhereIn<T>(string column, IEnumerable<T> values) => Filter(new InExpr(Col(column), values.Select(v => Lit(v)).ToArray()));
        public ITabularQuery WhereIsNull(string column) => Filter(new UnaryExpr(UnaryOperator.IsNull, Col(column)));
        public ITabularQuery WhereIsNotNull(string column) => Filter(new UnaryExpr(UnaryOperator.IsNotNull, Col(column)));

        public ITabularQuery Where(string column, QueryOp op, object value)
        {
            switch (op)
            {
                case QueryOp.Eq: return WhereEquals(column, value);
                case QueryOp.Ne: return WhereNotEquals(column, value);
                case QueryOp.Gt: return Filter(Bin(BinaryOperator.Greater, column, value));
                case QueryOp.Ge: return Filter(Bin(BinaryOperator.GreaterOrEqual, column, value));
                case QueryOp.Lt: return Filter(Bin(BinaryOperator.Less, column, value));
                case QueryOp.Le: return Filter(Bin(BinaryOperator.LessOrEqual, column, value));
                case QueryOp.Contains: return Filter(Bin(BinaryOperator.Contains, column, Convert.ToString(value)));
                case QueryOp.StartsWith: return Filter(Bin(BinaryOperator.StartsWith, column, Convert.ToString(value)));
                case QueryOp.EndsWith: return Filter(Bin(BinaryOperator.EndsWith, column, Convert.ToString(value)));
                case QueryOp.IsNull: return WhereIsNull(column);
                case QueryOp.IsNotNull: return WhereIsNotNull(column);
                default: throw new ArgumentOutOfRangeException(nameof(op));
            }
        }

        public ITabularQuery OrderBy(string column) => With(new SortNode(_plan, new[] { new SortKey(Col(column)) }));
        public ITabularQuery OrderByDescending(string column) => With(new SortNode(_plan, new[] { new SortKey(Col(column), descending: true) }));
        public ITabularQuery Skip(int count) => SkipBy(Math.Max(0, count));
        private ITabularQuery SkipBy(int count) => new IrTabularQuery(_context, _dataset, _plan, _columns, _skip + Math.Max(0, count), _limit.HasValue ? Math.Max(0, _limit.Value - count) : (long?)null);
        public ITabularQuery Limit(int count) { count = Math.Max(0, count); return new IrTabularQuery(_context, _dataset, _plan, _columns, _skip, _limit.HasValue ? Math.Min(_limit.Value, count) : count); }
        public ITabularQuery Page(int pageNumber, int pageSize) => Skip((Math.Max(1, pageNumber) - 1) * pageSize).Limit(pageSize);
        public ITabularQuery Select(params string[] columns) => new IrTabularQuery(_context, _dataset, _plan, columns, _skip, _limit);

        private QueryResult Run() => _context.Queries.Execute(Plan);

        /// <summary>Positions of the matching records in the table's key order (the legacy "row index").</summary>
        public int[] ToRowIndices()
        {
            var t = _context.Datasets.GetTable(_dataset);
            var order = t.Records.Select((r, i) => (r.Key, i)).ToDictionary(x => x.Key, x => x.i);
            var keys = t.Schema.PrimaryKey;
            if (keys.Count == 0) throw new InvalidOperationException("Row indices need a table with a primary key.");
            var p = Plan is ProjectNode pr ? pr.Input : Plan;
            return _context.Queries.Execute(new ProjectNode(p, keys.Select(k => (NamedExpr)k).ToArray())).Rows
                .Select(r => order.TryGetValue(new RowKey(r), out var i) ? i : -1).Where(i => i >= 0).ToArray();
        }

        public List<Dictionary<string, object>> ToDictionaries() => Run().ToDictionaries().ToList();
        public int Count() => (int)(long)_context.Queries.Execute(new AggregateNode(Plan, Array.Empty<NamedExpr>(), new[] { Agg.Count("n") }))[0, "n"];
        public bool Any() => _context.Queries.Execute(new LimitNode(Plan, 1)).Count > 0;
        public Dictionary<string, object> FirstOrDefault() => _context.Queries.Execute(new LimitNode(Plan, 1)).ToDictionaries().FirstOrDefault();

        private double Aggregate(string fn, string column)
        {
            var v = _context.Queries.Execute(new AggregateNode(Plan, Array.Empty<NamedExpr>(), new[] { new AggregateCall(fn, Col(column), "v") }))[0, "v"];
            return v == null ? double.NaN : TypeRules.ToDouble(v);
        }

        public double Sum(string column) { var s = Aggregate("sum", column); return double.IsNaN(s) ? 0 : s; }
        public double Average(string column) => Aggregate("mean", column);
        public double Max(string column) => Aggregate("max", column);
        public double Min(string column) => Aggregate("min", column);
    }

    /// <summary>The legacy <see cref="IGraphQuery"/> as a front-end of the query IR over a <see cref="DataGraph"/>.</summary>
    public sealed class IrGraphQuery : IGraphQuery
    {
        private readonly DataContext _context;
        private readonly string _graph;
        private readonly List<ScalarExpr> _nodeFilters;
        private readonly List<ScalarExpr> _edgeFilters;
        private readonly string _start;
        private readonly EdgeDirection? _direction;
        private readonly int _depth;

        internal IrGraphQuery(DataContext context, string graph, List<ScalarExpr> nodeFilters = null, List<ScalarExpr> edgeFilters = null, string start = null, EdgeDirection? direction = null, int depth = 1)
        {
            _context = context; _graph = graph; _nodeFilters = nodeFilters ?? new List<ScalarExpr>(); _edgeFilters = edgeFilters ?? new List<ScalarExpr>();
            _start = start; _direction = direction; _depth = depth;
        }

        /// <summary>Always null: this query reads a <see cref="DataGraph"/>, not a legacy dataset.</summary>
        public IGraphDataset Source => null;

        private IrGraphQuery With(List<ScalarExpr> nodes = null, List<ScalarExpr> edges = null, string start = null, EdgeDirection? dir = null, int? depth = null)
            => new IrGraphQuery(_context, _graph, nodes ?? _nodeFilters, edges ?? _edgeFilters, start ?? _start, dir ?? _direction, depth ?? _depth);

        private static ScalarExpr Condition(string property, QueryOp op, object value)
        {
            ScalarExpr c = new ColumnExpr(property), v = new LiteralExpr(value);
            switch (op)
            {
                case QueryOp.Eq: return new BinaryExpr(BinaryOperator.Equal, c, v);
                case QueryOp.Ne: return new BinaryExpr(BinaryOperator.NotEqual, c, v);
                case QueryOp.Gt: return new BinaryExpr(BinaryOperator.Greater, c, v);
                case QueryOp.Ge: return new BinaryExpr(BinaryOperator.GreaterOrEqual, c, v);
                case QueryOp.Lt: return new BinaryExpr(BinaryOperator.Less, c, v);
                case QueryOp.Le: return new BinaryExpr(BinaryOperator.LessOrEqual, c, v);
                case QueryOp.Contains: return new BinaryExpr(BinaryOperator.Contains, c, new LiteralExpr(Convert.ToString(value)));
                case QueryOp.StartsWith: return new BinaryExpr(BinaryOperator.StartsWith, c, new LiteralExpr(Convert.ToString(value)));
                case QueryOp.EndsWith: return new BinaryExpr(BinaryOperator.EndsWith, c, new LiteralExpr(Convert.ToString(value)));
                case QueryOp.IsNull: return new UnaryExpr(UnaryOperator.IsNull, c);
                case QueryOp.IsNotNull: return new UnaryExpr(UnaryOperator.IsNotNull, c);
                default: throw new ArgumentOutOfRangeException(nameof(op));
            }
        }

        public IGraphQuery WhereNodeProperty(string property, QueryOp op, object value) => With(nodes: new List<ScalarExpr>(_nodeFilters) { Condition(property, op, value) });
        public IGraphQuery WhereNodeHasProperty(string property) => With(nodes: new List<ScalarExpr>(_nodeFilters) { new UnaryExpr(UnaryOperator.IsNotNull, new ColumnExpr(property)) });
        public IGraphQuery WhereEdgeProperty(string property, QueryOp op, object value) => With(edges: new List<ScalarExpr>(_edgeFilters) { Condition(property, op, value) });
        public IGraphQuery From(string nodeId) => With(start: nodeId);
        public IGraphQuery TraverseOut() => With(dir: EdgeDirection.Out);
        public IGraphQuery TraverseIn() => With(dir: EdgeDirection.In);
        public IGraphQuery MaxDepth(int depth) => With(depth: Math.Max(1, depth));

        private string IdField => _context.Datasets.GetGraph(_graph).NodeSchema.PrimaryKey[0];

        /// <summary>The IR for the nodes: a traversal from the start node (if any), then the node filters.</summary>
        public PlanNode NodesPlan
        {
            get
            {
                // Traversal gives node ids; the nodes themselves (with their properties) come from the graph.
                PlanNode p = new ScanNode(_graph);
                if (_start != null)
                    p = Query.Of(p).WhereIn(IdField, Query.Of(new GraphNeighborsNode(_graph, new LiteralExpr(_start), _direction ?? EdgeDirection.Out, null, 1, _depth)).Select("node_id")).Plan;
                foreach (var f in _nodeFilters) p = new FilterNode(p, f);
                return p;
            }
        }

        /// <summary>The IR for the edges between the selected nodes, with the edge filters.</summary>
        public PlanNode EdgesPlan
        {
            get
            {
                PlanNode p = new ScanNode(_graph, "edges");
                foreach (var f in _edgeFilters) p = new FilterNode(p, f);
                if (_start == null && _nodeFilters.Count == 0) return p;
                var ids = Query.Of(NodesPlan).Select(IdField);
                if (_start != null) ids = Query.Values(Schema.Builder().Add(IdField, DataType.String).Build(), new object[] { _start }).Union(ids);
                return Query.Of(p).WhereIn(DataGraph.EdgeFromField, ids).WhereIn(DataGraph.EdgeToField, ids).Plan;
            }
        }

        public IEnumerable<string> ToNodeIds() => _context.Queries.Execute(NodesPlan).Column(IdField).Select(DataValues.ToCanonicalString).Distinct().ToList();
        public IEnumerable<(string From, string To)> ToEdges()
            => _context.Queries.Execute(EdgesPlan).Rows.Select(r => (DataValues.ToCanonicalString(r[1]), DataValues.ToCanonicalString(r[2]))).ToList();
        public int CountNodes() => ToNodeIds().Count();
        public int CountEdges() => ToEdges().Count();
    }

    public static class LegacyQueryExtensions
    {
        /// <summary>The legacy fluent query interface over a table, built on the IR.</summary>
        public static ITabularQuery AsTabularQuery(this DataTable table) => new IrTabularQuery(table.Context, table.Name, new ScanNode(table.Name));

        /// <summary>The legacy graph query interface over a graph, built on the IR.</summary>
        public static IGraphQuery AsGraphQuery(this DataGraph graph) => new IrGraphQuery(graph.Context, graph.Name);
    }
}
