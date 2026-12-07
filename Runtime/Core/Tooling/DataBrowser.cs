using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Tooling
{
    using Query = AroAro.DataCore.Plan.Query;

    /// <summary>
    /// What the Data Inspector and Graph Inspector show, as an API (SPEC §16: every editor feature has a
    /// programmatic form): pages of a dataset sorted and searched through ordinary queries, and a graph
    /// node with its edges and neighbours.
    /// </summary>
    public static class DataBrowser
    {
        /// <summary>The query behind a page: optional case-insensitive search over text fields, sort, offset/limit.</summary>
        public static PlanNode PagePlan(DataContext context, string dataset, int page, int pageSize, string sortField = null, bool descending = false, string search = null, string collection = null)
        {
            if (pageSize <= 0) throw new ArgumentOutOfRangeException(nameof(pageSize));
            var q = Filtered(context, dataset, search, collection);
            var ds = context.Datasets[dataset];
            string sort = sortField ?? KeyField(ds, collection);
            if (sort != null) q = descending ? q.OrderByDescending(sort) : q.OrderBy(sort);
            return new LimitNode(q.Plan, pageSize, Math.Max(0, page) * (long)pageSize);
        }

        public static QueryResult Page(DataContext context, string dataset, int page, int pageSize, string sortField = null, bool descending = false, string search = null, string collection = null)
            => context.Queries.Execute(PagePlan(context, dataset, page, pageSize, sortField, descending, search, collection));

        /// <summary>How many rows match the search (for page counts).</summary>
        public static long Count(DataContext context, string dataset, string search = null, string collection = null)
            => (long)context.Queries.Execute(Filtered(context, dataset, search, collection).Aggregate(Agg.Count("n")).Plan)[0, "n"];

        private static Query Filtered(DataContext context, string dataset, string search, string collection)
        {
            var q = collection == null ? Query.From(dataset) : Query.Of(new ScanNode(dataset, collection));
            if (string.IsNullOrWhiteSpace(search)) return q;
            var ds = context.Datasets[dataset];
            var schema = ds is DataTable t ? t.Schema : collection == "edges" ? ((DataGraph)ds).EdgeSchema : ((DataGraph)ds).NodeSchema;
            string needle = search.Trim().ToLowerInvariant();
            ScalarExpr any = null;
            foreach (var f in schema.Fields)
            {
                ScalarExpr text = f.Type.IsText ? (ScalarExpr)new ColumnExpr(f.Name) : f.Type.IsNumeric || f.Type.Kind == DataTypeKind.Bool ? new CastExpr(new ColumnExpr(f.Name), DataType.String) : null;
                if (text == null) continue;
                var hit = new BinaryExpr(BinaryOperator.Contains, new CallExpr("lower", new[] { text }), new LiteralExpr(needle));
                any = any == null ? (ScalarExpr)hit : new BinaryExpr(BinaryOperator.Or, any, hit);
            }
            return any == null ? q : q.Where(any);
        }

        private static string KeyField(Dataset ds, string collection)
            => ds is DataTable t ? t.Schema.PrimaryKey.FirstOrDefault() : collection == "edges" ? DataGraph.EdgeIdField : ((DataGraph)ds).NodeSchema.PrimaryKey[0];

        /// <summary>
        /// A value typed in an editor field, as a value of <paramref name="type"/>: empty is null, text is
        /// read as JSON where it can be (numbers, booleans, GeoJSON …) and as a JSON string otherwise
        /// (timestamps, dates, ids).
        /// </summary>
        public static object ParseValue(string text, DataType type, TypeResolver types = null)
        {
            if (string.IsNullOrEmpty(text)) return null;
            if (type.IsText) return text;
            Serialization.JsonNode node;
            try { node = Serialization.JsonNode.Parse(text); }
            catch (FormatException) { node = Serialization.JsonNode.From(text); }
            try { return DataValues.FromJson(node, type, types); }
            catch (Exception ex) when (ex is FormatException || ex is DataTypeMismatchException || ex is InvalidOperationException)
            {
                return DataValues.FromJson(Serialization.JsonNode.From(text), type, types);
            }
        }

        /// <summary>A node, its properties, its edges both ways and its neighbours.</summary>
        public static GraphNodeView Node(DataContext context, string graph, object id)
        {
            var g = context.Datasets.GetGraph(graph);
            var node = g.GetNode(id) ?? throw new ResourceNotFoundException("node", $"{graph}[{id}]");
            var edges = g.EdgesOf(id).ToList();
            string key = DataValues.ToCanonicalString(id);
            return new GraphNodeView(node,
                edges.Where(e => DataValues.ToCanonicalString(e[DataGraph.EdgeFromField]) == key).ToList(),
                edges.Where(e => DataValues.ToCanonicalString(e[DataGraph.EdgeToField]) == key).ToList(),
                g.Neighbors(id));
        }
    }

    public sealed class GraphNodeView
    {
        internal GraphNodeView(DataRecord node, IReadOnlyList<DataRecord> outgoing, IReadOnlyList<DataRecord> incoming, IReadOnlyList<string> neighbours)
        { Node = node; Outgoing = outgoing; Incoming = incoming; Neighbours = neighbours; }
        public DataRecord Node { get; }
        public IReadOnlyList<DataRecord> Outgoing { get; }
        public IReadOnlyList<DataRecord> Incoming { get; }
        public IReadOnlyList<string> Neighbours { get; }
    }
}
