using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Reactive;

namespace AroAro.DataCore.Models
{
    using Query = AroAro.DataCore.Plan.Query;

    /// <summary>One dataset's view of an entity.</summary>
    public sealed class EntityFacet
    {
        internal EntityFacet(string dataset, string model, string field, IReadOnlyList<DataRecord> records, IReadOnlyList<DataRecord> related = null)
        {
            Dataset = dataset; Model = model; Field = field; Records = records; Related = related ?? Array.Empty<DataRecord>();
        }

        public string Dataset { get; }

        /// <summary><c>tabular</c>, <c>graph</c>, <c>time-series</c> or <c>spatial</c>.</summary>
        public string Model { get; }

        /// <summary>The field the entity id is stored in.</summary>
        public string Field { get; }

        /// <summary>The entity's records here (rows; the node; the history, newest first).</summary>
        public IReadOnlyList<DataRecord> Records { get; }

        /// <summary>For graphs: the neighbouring nodes.</summary>
        public IReadOnlyList<DataRecord> Related { get; }
    }

    /// <summary>
    /// Everything known about one entity across datasets (SPEC §5.4: select <c>Machine-001</c> and
    /// reach its attributes, related devices, sensor history and location). Only explicit identity
    /// mappings are followed — equal strings in unrelated tables are not assumed to match.
    /// </summary>
    public sealed class EntityView
    {
        internal EntityView(string entityType, object id, IReadOnlyList<EntityFacet> facets) { EntityType = entityType; Id = id; Facets = facets; }

        public string EntityType { get; }
        public object Id { get; }
        public IReadOnlyList<EntityFacet> Facets { get; }

        public IEnumerable<DataRecord> Attributes => Facets.Where(f => f.Model == "tabular").SelectMany(f => f.Records);
        public IEnumerable<DataRecord> Related => Facets.Where(f => f.Model == "graph").SelectMany(f => f.Related);
        public IEnumerable<DataRecord> History => Facets.Where(f => f.Model == "time-series").SelectMany(f => f.Records);

        /// <summary>The entity's geometries (spatial facets).</summary>
        public IEnumerable<Geometry> Locations => Facets.Where(f => f.Model == "spatial").SelectMany(f => f.Records.SelectMany(r => r.Values.OfType<Geometry>()));

        public EntityFacet this[string dataset] => Facets.FirstOrDefault(f => f.Dataset == dataset);
    }

    public static class CrossModel
    {
        /// <summary>The entity <paramref name="id"/> of <paramref name="entityType"/> in every dataset mapped to that type.</summary>
        public static EntityView Entity(this DataContext context, string entityType, object id, int historyLimit = 1000)
        {
            var facets = new List<EntityFacet>();
            foreach (var m in context.Identity.For(entityType))
            {
                if (!context.Datasets.TryGet(m.Dataset, out var ds)) continue;
                var value = m.ToFieldValue != null ? m.ToFieldValue(id) : id;
                if (ds is DataGraph g)
                {
                    var node = g.GetNode(value);
                    if (node == null) continue;
                    var neighbours = g.EdgesOf(value).Select(e => DataValues.ToCanonicalString(e[DataGraph.EdgeFromField]) == DataValues.ToCanonicalString(value) ? e[DataGraph.EdgeToField] : e[DataGraph.EdgeFromField])
                        .Distinct(ValueEqualityComparer.Instance).Select(n => g.GetNode(n)).Where(n => n != null).ToList();
                    facets.Add(new EntityFacet(m.Dataset, "graph", m.Field, new[] { node }, neighbours));
                    continue;
                }
                var t = (DataTable)ds;
                var models = context.Models.Classify(t.Name);
                var wanted = DataValues.Normalize(value, t.Schema[m.Field].Type);
                var records = t.FindBy(m.Field, wanted).ToList();
                if (records.Count == 0) continue;
                string model = "tabular";
                // A dataset keyed by the entity holds its attributes; one with an event time where the entity repeats holds its history
                // (decided by the dataset's shape, not by how many rows this entity happens to have).
                var mf = t.Schema[m.Field];
                bool keyed = mf.Unique || (t.Schema.PrimaryKey.Count == 1 && t.Schema.PrimaryKey[0] == m.Field);
                if (models.TryGetValue("time-series", out var ts) && !keyed)
                {
                    model = "time-series";
                    var time = ts.Roles["time"];
                    records = records.OrderByDescending(r => r[time], Comparer<object>.Create(DataValues.Compare)).Take(historyLimit).ToList();
                }
                else if (models.ContainsKey("spatial")) model = "spatial";
                facets.Add(new EntityFacet(m.Dataset, model, m.Field, records));
            }
            return new EntityView(entityType, id, facets);
        }

        /// <summary>Joins two datasets on an entity type through their declared mappings (SPEC §7.1 Entity Join).</summary>
        public static Query EntityJoin(this DataContext context, string left, string right, string entityType, JoinKind kind = JoinKind.Inner)
        {
            var l = context.Identity.FieldFor(left, entityType) ?? throw new InvalidOperationException($"'{left}' has no mapping for entity type '{entityType}'.");
            var r = context.Identity.FieldFor(right, entityType) ?? throw new InvalidOperationException($"'{right}' has no mapping for entity type '{entityType}'.");
            return Query.From(left, "l").Join(Query.From(right, "r"), new BinaryExpr(BinaryOperator.Equal, new ColumnExpr("l." + l), new ColumnExpr("r." + r)), kind);
        }

        /// <summary>A spatial selection (SPEC §9.1 Spatial Selection): rows whose geometry intersects <paramref name="area"/>.</summary>
        public static void SetSpatial(this DataSelection selection, Geometry area, string field = null, string source = null)
            => selection.SetPredicate(new CallExpr("st_intersects", new ScalarExpr[] { new ColumnExpr(field ?? Scope.GeometryField), new LiteralExpr(area, DataType.Geometry) }), source);
    }
}
