using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Model;
using System.Threading;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Reactive
{
    /// <summary>A declared link between an entity type and the field of a dataset that identifies it.</summary>
    public sealed class EntityMapping
    {
        internal EntityMapping(string entityType, string dataset, string field, Func<object, object> toFieldValue, string origin)
        {
            EntityType = entityType;
            Dataset = dataset;
            Field = field;
            ToFieldValue = toFieldValue;
            Origin = origin;
        }

        public string EntityType { get; }
        public string Dataset { get; }
        public string Field { get; }

        /// <summary>Converts an entity key to this field's value (e.g. <c>EntityId</c> → its string key); identity when null.</summary>
        public Func<object, object> ToFieldValue { get; }

        /// <summary><c>schema</c> (declared by a field role) or <c>registered</c> (by application code).</summary>
        public string Origin { get; }

        public override string ToString() => $"{EntityType} ↔ {Dataset}.{Field} ({Origin})";
    }

    /// <summary>
    /// Explicit entity identity across datasets (SPEC §5.4): which field of which dataset
    /// identifies which kind of real-world entity. Identity is never inferred from equal values —
    /// a mapping exists only if a schema declares it (a field with role <c>entity_id</c> and a
    /// <c>semantic_type</c> naming the entity type) or the application registers it.
    /// </summary>
    public sealed class EntityIdentity
    {
        private readonly DataContext _context;
        private readonly List<EntityMapping> _registered = new List<EntityMapping>();

        internal EntityIdentity(DataContext context) { _context = context; }

        private long _stamp = DataStamp.Next();

        /// <summary>Global stamp of the registered mappings; changes with every Map/Unmap.</summary>
        public long Stamp => Interlocked.Read(ref _stamp);

        /// <summary>Raised after mappings change (views using entity-typed selections are invalidated).</summary>
        public event Action Changed;

        private void Touch()
        {
            Interlocked.Exchange(ref _stamp, DataStamp.Next());
            Changed?.Invoke();
        }

        /// <summary>Declares that <paramref name="field"/> of <paramref name="dataset"/> identifies entities of <paramref name="entityType"/>.</summary>
        public EntityMapping Map(string entityType, string dataset, string field, Func<object, object> toFieldValue = null)
        {
            if (string.IsNullOrEmpty(entityType)) throw new ArgumentException("An entity type is required.", nameof(entityType));
            if (!_context.Datasets.TryGet(dataset, out var ds)) throw new ResourceNotFoundException("dataset", dataset);
            if (!SchemaOf(ds).Contains(field)) throw new ArgumentException($"'{dataset}' has no field '{field}'.", nameof(field));
            var m = new EntityMapping(entityType, dataset, field, toFieldValue, "registered");
            lock (_registered)
            {
                _registered.RemoveAll(x => x.EntityType == entityType && x.Dataset == dataset);
                _registered.Add(m);
            }
            Touch();
            return m;
        }

        public bool Unmap(string entityType, string dataset)
        {
            bool removed;
            lock (_registered) removed = _registered.RemoveAll(x => x.EntityType == entityType && x.Dataset == dataset) > 0;
            if (removed) Touch();
            return removed;
        }

        /// <summary>All mappings: registered ones and those declared by schemas.</summary>
        public IReadOnlyList<EntityMapping> Mappings
        {
            get
            {
                List<EntityMapping> registered;
                lock (_registered) registered = _registered.ToList();
                var declared = _context.Datasets.All.SelectMany(d => SchemaOf(d).Fields
                        .Where(f => f.HasRole(FieldRoles.EntityId) && f.SemanticType != null)
                        .Select(f => new EntityMapping(f.SemanticType, d.Name, f.Name, null, "schema")))
                    .Where(m => !registered.Any(r => r.EntityType == m.EntityType && r.Dataset == m.Dataset));
                return registered.Concat(declared).ToList();
            }
        }

        public IReadOnlyList<EntityMapping> For(string entityType) => Mappings.Where(m => m.EntityType == entityType).ToList();

        /// <summary>The field of <paramref name="dataset"/> mapped to <paramref name="entityType"/>, or null.</summary>
        public string FieldFor(string dataset, string entityType) => Mapping(dataset, entityType)?.Field;

        public EntityMapping Mapping(string dataset, string entityType)
            => Mappings.FirstOrDefault(m => m.Dataset == dataset && m.EntityType == entityType);

        /// <summary>
        /// Everything known about one entity across mapped datasets (SPEC §5.4: select
        /// <c>Machine-001</c>, reach its properties, relations, history and location).
        /// </summary>
        public IReadOnlyList<(string Dataset, IReadOnlyList<DataRecord> Records)> Resolve(string entityType, object key)
        {
            var result = new List<(string, IReadOnlyList<DataRecord>)>();
            foreach (var m in For(entityType))
            {
                var value = m.ToFieldValue != null ? m.ToFieldValue(key) : key;
                if (!_context.Datasets.TryGet(m.Dataset, out var ds)) continue;
                IReadOnlyList<DataRecord> records = ds switch
                {
                    DataTable t => t.FindBy(m.Field, value).ToList(),
                    DataGraph g => g.Nodes.Where(n => ValueEqualityComparer.Instance.Equals(n[m.Field], DataValues.Normalize(value, g.NodeSchema[m.Field].Type, _context.Types))).ToList(),
                    _ => Array.Empty<DataRecord>()
                };
                if (records.Count > 0) result.Add((m.Dataset, records));
            }
            return result;
        }

        private static Schema SchemaOf(Dataset d) => d is DataTable t ? t.Schema : d is DataGraph g ? g.NodeSchema : Schema.Builder().Build();
    }
}
