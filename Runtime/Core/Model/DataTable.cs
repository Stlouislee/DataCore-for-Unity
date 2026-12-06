using System;
using System.Collections.Generic;
using System.Linq;

namespace AroAro.DataCore.Model
{
    /// <summary>
    /// A tabular dataset (SPEC §5.1): records with a <see cref="Schema"/>, identified by their
    /// primary key (or a generated key), never by position.
    /// </summary>
    /// <remarks>
    /// Every write is validated against the schema (types, nullability, uniqueness) and is atomic:
    /// a batch either applies completely or not at all. Writes outside a transaction commit
    /// immediately; inside <see cref="DataContext.BeginTransaction"/> they commit with it.
    /// </remarks>
    public sealed class DataTable : Dataset
    {
        internal const string RowsCollection = "rows";

        internal DataTable(DataContext context, string id, string name, long version, Schema schema)
            : base(context, id, name, version)
        {
            AddCollection(RowsCollection, schema);
        }

        public override DatasetKind Kind => DatasetKind.Table;

        /// <summary>The current schema (as seen by the current transaction, if any).</summary>
        public Schema Schema => Context.ReadView(this, RowsCollection).Schema;

        /// <summary>Number of records visible to the caller.</summary>
        public int Count
        {
            get
            {
                var tx = Context.CurrentTransaction;
                if (tx != null) return Context.ReadView(this, RowsCollection).All().Count();
                return Context.ReadCommitted(() => Collection(RowsCollection).Count);
            }
        }

        /// <summary>A query over this table, bound to its context (SPEC §4: <c>orders.Query().Where(…)</c>).</summary>
        public AroAro.DataCore.Plan.Query Query() => AroAro.DataCore.Plan.Query.From(Name).Bind(Context);

        // ── Reads ──────────────────────────────────────────────────

        /// <summary>Record with the given key (primary-key values in key order), or <c>null</c>.</summary>
        public DataRecord Find(params object[] key)
        {
            var view = Context.ReadView(this, RowsCollection);
            var k = RecordFactory.NormalizeKey(view.Schema, key, Context.Types);
            return view.TryGet(k, out var r) ? r : null;
        }

        public bool Contains(params object[] key) => Find(key) != null;

        /// <summary>
        /// A consistent, immutable view of the table at its current version. Later writes do not
        /// affect it; enumerate it at leisure, from any thread.
        /// </summary>
        public TableSnapshot Snapshot()
        {
            var tx = Context.CurrentTransaction;
            if (tx != null)
            {
                var view = Context.ReadView(this, RowsCollection);
                return new TableSnapshot(this, Version, view.Schema, view.All().ToList());
            }
            return Context.ReadCommitted(() =>
            {
                var c = Collection(RowsCollection);
                return new TableSnapshot(this, Version, c.Schema, c.Snapshot());
            });
        }

        /// <summary>All records in key order (a snapshot; safe to enumerate while others write).</summary>
        public IEnumerable<DataRecord> Records => Snapshot().Records;

        /// <summary>Records whose indexed (or any) field equals a value.</summary>
        public IEnumerable<DataRecord> FindBy(string field, object value)
        {
            var schema = Schema;
            var f = schema[field];
            var v = DataValues.Normalize(value, f.Type, Context.Types);
            var tx = Context.CurrentTransaction;
            if (tx == null && v != null)
            {
                var hit = Context.ReadCommitted(() =>
                {
                    var c = Collection(RowsCollection);
                    if (c.IsIndexed(field))
                        return c.FindIndexed(field, v).Select(k => c.TryGet(k, out var r) ? r : null).Where(r => r != null).OrderBy(r => r.Key).ToList();
                    if (f.Unique)
                        return c.TryFindUnique(field, v, out var key) && c.TryGet(key, out var r1) ? new List<DataRecord> { r1 } : new List<DataRecord>();
                    return null;
                });
                if (hit != null) return hit;
            }
            return Records.Where(r => ValueEqualityComparer.Instance.Equals(r[field], v)).ToList();
        }

        // ── Writes ─────────────────────────────────────────────────

        /// <summary>Adds a record. Fails if a record with the same key exists.</summary>
        public DataRecord Insert(IDictionary<string, object> record, WriteOptions options = null)
            => InsertMany(new[] { record }, options)[0];

        /// <summary>Adds records atomically. Fails, adding none, if any key already exists or any record is invalid.</summary>
        public IReadOnlyList<DataRecord> InsertMany(IEnumerable<IDictionary<string, object>> records, WriteOptions options = null)
        {
            var batch = (records ?? throw new ArgumentNullException(nameof(records))).Select(r => new Dictionary<string, object>(RecordFactory.ToFields(r).ToDictionary(x => x.Key, x => x.Value), StringComparer.Ordinal)).ToList();
            var result = new List<DataRecord>();
            Context.Write(this, ChangeOperation.Append, options, scope =>
            {
                result.Clear();
                var view = scope.View(RowsCollection);
                var c = view.Committed;
                foreach (var input in batch)
                {
                    var fields = RecordFactory.ToFields(input);
                    var values = RecordFactory.BuildValues(Name, view.Schema, fields, null, Context.Types);
                    var key = view.Schema.HasPrimaryKey ? RecordFactory.KeyFromValues(view.Schema, values) : c.NextGeneratedKey();
                    if (view.TryGet(key, out _))
                        throw new ConstraintViolationException(Name, string.Join(",", view.Schema.PrimaryKey), $"a record with key {key} already exists.");
                    var record = new DataRecord(view.Schema, key, values);
                    RecordFactory.CheckUnique(view, record);
                    view.Put(record);
                    result.Add(record);
                }
            });
            return result;
        }

        /// <summary>Adds the record, or replaces the record with the same key entirely. Requires a primary key.</summary>
        public DataRecord Upsert(IDictionary<string, object> record, WriteOptions options = null)
            => UpsertMany(new[] { record }, options)[0];

        public IReadOnlyList<DataRecord> UpsertMany(IEnumerable<IDictionary<string, object>> records, WriteOptions options = null)
        {
            var batch = (records ?? throw new ArgumentNullException(nameof(records))).Select(r => new Dictionary<string, object>(RecordFactory.ToFields(r).ToDictionary(x => x.Key, x => x.Value), StringComparer.Ordinal)).ToList();
            var result = new List<DataRecord>();
            Context.Write(this, ChangeOperation.Upsert, options, scope =>
            {
                result.Clear();
                var view = scope.View(RowsCollection);
                if (!view.Schema.HasPrimaryKey)
                    throw new InvalidOperationException($"'{Name}' has no primary key, so records cannot be matched for upsert. Use Insert or Patch.");
                foreach (var input in batch)
                {
                    var values = RecordFactory.BuildValues(Name, view.Schema, RecordFactory.ToFields(input), null, Context.Types);
                    var record = new DataRecord(view.Schema, RecordFactory.KeyFromValues(view.Schema, values), values);
                    RecordFactory.CheckUnique(view, record);
                    view.Put(record);
                    result.Add(record);
                }
            });
            return result;
        }

        /// <summary>Changes some fields of an existing record (SPEC §10 Patch). Key fields cannot change.</summary>
        /// <returns>The updated record.</returns>
        /// <exception cref="ResourceNotFoundException">No record has the key.</exception>
        public DataRecord Patch(object key, IDictionary<string, object> changes, WriteOptions options = null)
            => PatchMany(new[] { (key, changes) }, options)[0];

        public IReadOnlyList<DataRecord> PatchMany(IEnumerable<(object Key, IDictionary<string, object> Changes)> patches, WriteOptions options = null)
        {
            var batch = (patches ?? throw new ArgumentNullException(nameof(patches))).Select(p => (p.Key, (IDictionary<string, object>)new Dictionary<string, object>(RecordFactory.ToFields(p.Changes).ToDictionary(x => x.Key, x => x.Value), StringComparer.Ordinal))).ToList();
            var result = new List<DataRecord>();
            Context.Write(this, ChangeOperation.Patch, options, scope =>
            {
                result.Clear();
                var view = scope.View(RowsCollection);
                foreach (var (keyInput, changes) in batch)
                {
                    var key = RecordFactory.NormalizeKey(view.Schema, keyInput is object[] parts ? parts : new[] { keyInput }, Context.Types);
                    if (!view.TryGet(key, out var current)) throw new ResourceNotFoundException("record", $"{Name}[{key}]");
                    var fields = RecordFactory.ToFields(changes);
                    foreach (var k in view.Schema.PrimaryKey)
                        if (fields.TryGetValue(k, out var nv) && !ValueEqualityComparer.Instance.Equals(DataValues.Normalize(nv, view.Schema[k].Type, Context.Types), current[k]))
                            throw new ConstraintViolationException(Name, k, "is part of the primary key and cannot be changed; delete and insert instead.");
                    var values = RecordFactory.BuildValues(Name, view.Schema, fields, current, Context.Types);
                    var record = new DataRecord(view.Schema, key, values);
                    RecordFactory.CheckUnique(view, record);
                    view.Put(record);
                    result.Add(record);
                }
            });
            return result;
        }

        /// <summary>Removes the record with the key. Returns false if there was none.</summary>
        public bool Delete(params object[] key)
        {
            bool removed = false;
            Context.Write(this, ChangeOperation.Delete, null, scope =>
            {
                removed = false;
                var view = scope.View(RowsCollection);
                var k = RecordFactory.NormalizeKey(view.Schema, key, Context.Types);
                if (view.TryGet(k, out _)) { view.Delete(k); removed = true; }
            });
            return removed;
        }

        /// <summary>Removes the record with the key, tagging the change (e.g. its source). Returns false if there was none.</summary>
        internal bool DeleteWith(object[] key, WriteOptions options)
        {
            bool removed = false;
            Context.Write(this, ChangeOperation.Delete, options, scope =>
            {
                removed = false;
                var view = scope.View(RowsCollection);
                var k = RecordFactory.NormalizeKey(view.Schema, key, Context.Types);
                if (view.TryGet(k, out _)) { view.Delete(k); removed = true; }
            });
            return removed;
        }

        /// <summary>Removes every record matching <paramref name="predicate"/>; returns how many.</summary>
        public int DeleteWhere(Func<DataRecord, bool> predicate, WriteOptions options = null)
        {
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));
            int count = 0;
            Context.Write(this, ChangeOperation.Delete, options, scope =>
            {
                count = 0;
                var view = scope.View(RowsCollection);
                foreach (var r in view.All().Where(predicate).ToList()) { view.Delete(r.Key); count++; }
            });
            return count;
        }

        /// <summary>Replaces the entire content (SPEC §10 Replace), atomically.</summary>
        public void Replace(IEnumerable<IDictionary<string, object>> records, WriteOptions options = null)
        {
            var batch = (records ?? throw new ArgumentNullException(nameof(records))).Select(r => new Dictionary<string, object>(RecordFactory.ToFields(r).ToDictionary(x => x.Key, x => x.Value), StringComparer.Ordinal)).ToList();
            Context.Write(this, ChangeOperation.Replace, options, scope =>
            {
                var view = scope.View(RowsCollection);
                view.Truncate();
                var c = view.Committed;
                foreach (var input in batch)
                {
                    var values = RecordFactory.BuildValues(Name, view.Schema, RecordFactory.ToFields(input), null, Context.Types);
                    var key = view.Schema.HasPrimaryKey ? RecordFactory.KeyFromValues(view.Schema, values) : c.NextGeneratedKey();
                    if (view.TryGet(key, out _))
                        throw new ConstraintViolationException(Name, string.Join(",", view.Schema.PrimaryKey), $"duplicate key {key} in the replacement content.");
                    var record = new DataRecord(view.Schema, key, values);
                    RecordFactory.CheckUnique(view, record);
                    view.Put(record);
                }
            });
        }

        /// <summary>
        /// Changes the schema (SPEC §5.3, §10 Schema Change). Existing records are migrated:
        /// new fields get their default (or null), and type changes must be lossless widenings
        /// (<see cref="SchemaCompatibility.IsLosslessWidening"/>). Removing a field drops its data.
        /// The new schema's version is the old version plus one.
        /// </summary>
        /// <returns>The changes that were applied.</returns>
        /// <exception cref="ConstraintViolationException">A record does not fit the new schema; nothing changes.</exception>
        public IReadOnlyList<SchemaChange> AlterSchema(Schema newSchema, WriteOptions options = null)
        {
            if (newSchema == null) throw new ArgumentNullException(nameof(newSchema));
            IReadOnlyList<SchemaChange> changes = null;
            Context.Write(this, ChangeOperation.SchemaChange, options, scope =>
            {
                changes = null;
                var view = scope.View(RowsCollection);
                var old = view.Schema;
                if (!old.PrimaryKey.SequenceEqual(newSchema.PrimaryKey))
                    throw new ConstraintViolationException(Name, null, "the primary key cannot change (record identities would change); create a new dataset and copy the records.");
                changes = SchemaCompatibility.Compare(old, newSchema);
                foreach (var c in changes)
                {
                    if (c.Field != null && old.TryGetField(c.Field, out var of) && newSchema.TryGetField(c.Field, out var nf)
                        && !of.Type.Equals(nf.Type) && !SchemaCompatibility.IsLosslessWidening(of.Type, nf.Type))
                        throw new ConstraintViolationException(Name, c.Field, $"type {of.Type} → {nf.Type} is not a lossless widening; add a new field and convert explicitly.");
                }
                // The new schema reaches the transaction only if every record migrates (it is part of the pending batch).
                var versioned = newSchema.WithVersion(old.Version + 1);
                var records = view.All().ToList();
                view.SetPendingSchema(versioned);
                foreach (var r in records)
                {
                    var input = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var f in versioned.Fields)
                        if (r.TryGetValue(f.Name, out var v)) input[f.Name] = v;
                    var values = RecordFactory.BuildValues(Name, versioned, input, null, Context.Types);
                    var migrated = new DataRecord(versioned, r.Key, values);
                    RecordFactory.CheckUnique(view, migrated);
                    view.Put(migrated);
                }
            });
            return changes;
        }

        /// <summary>
        /// Applies an explicit migration (SPEC §5.3 Schema 迁移): the new schema and every migrated
        /// record are committed together, or nothing changes. The migration's name is recorded in
        /// the dataset metadata <c>schema.migrations</c>; applying the same migration twice is refused.
        /// Not allowed inside a transaction.
        /// </summary>
        public IReadOnlyList<SchemaChange> Migrate(SchemaMigration migration, WriteOptions options = null)
        {
            if (migration == null) throw new ArgumentNullException(nameof(migration));
            if (Context.CurrentTransaction != null)
                throw new InvalidOperationException("Run migrations outside transactions: the schema change and its record in the dataset metadata are committed by the migration itself.");
            var applied = Metadata.TryGetValue("schema.migrations", out var m) ? m.Split('|').ToList() : new List<string>();
            if (applied.Contains(migration.Name)) throw new InvalidOperationException($"Migration '{migration.Name}' was already applied to '{Name}'.");
            IReadOnlyList<SchemaChange> changes = null;
            Context.Write(this, ChangeOperation.SchemaChange, options, scope =>
            {
                var view = scope.View(RowsCollection);
                var old = view.Schema;
                var (schema, transform) = migration.Plan(Context, Name, old);
                changes = SchemaCompatibility.Compare(old, schema);
                var records = view.All().ToList();
                view.SetPendingSchema(schema);
                foreach (var r in records)
                {
                    var values = RecordFactory.BuildValues(Name, schema, transform(r.ToDictionary()), null, Context.Types);
                    var migrated = new DataRecord(schema, r.Key, values);
                    RecordFactory.CheckUnique(view, migrated);
                    view.Put(migrated);
                }
            });
            applied.Add(migration.Name);
            var meta = new Dictionary<string, string>(Metadata) { ["schema.migrations"] = string.Join("|", applied.Where(x => x.Length > 0)) };
            Describe(Description, meta);
            return changes;
        }

        /// <summary>Renames the dataset. Committed immediately.</summary>
        public void Rename(string newName)
        {
            if (string.IsNullOrWhiteSpace(newName)) throw new ArgumentException("A dataset needs a name.", nameof(newName));
            Context.UpdateDefinition(this, () => Name = newName);
        }

        /// <summary>Sets description and metadata. Committed immediately.</summary>
        public void Describe(string description, IReadOnlyDictionary<string, string> metadata = null)
        {
            Context.UpdateDefinition(this, () =>
            {
                Description = description;
                if (metadata != null) foreach (var kv in metadata) _metadata[kv.Key] = kv.Value;
            });
        }
    }

    /// <summary>An immutable view of a table at one version (SPEC §4 DataSnapshot).</summary>
    public sealed class TableSnapshot
    {
        private readonly IReadOnlyCollection<DataRecord> _records;
        private Dictionary<RowKey, DataRecord> _byKey;

        internal TableSnapshot(DataTable table, long version, Schema schema, IReadOnlyCollection<DataRecord> records)
        {
            Table = table;
            Version = version;
            Schema = schema;
            _records = records;
        }

        public DataTable Table { get; }
        public long Version { get; }
        public Schema Schema { get; }
        public int Count => _records.Count;

        /// <summary>Records in key order.</summary>
        public IEnumerable<DataRecord> Records => _records;

        public DataRecord Find(RowKey key)
        {
            _byKey ??= _records.ToDictionary(r => r.Key);
            return _byKey.TryGetValue(key, out var r) ? r : null;
        }
    }
}
