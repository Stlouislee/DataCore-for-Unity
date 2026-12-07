using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>Well-known field roles (SPEC §5.3). Other roles are free-form strings.</summary>
    public static class FieldRoles
    {
        public const string PrimaryKey = "primary_key";
        public const string EventTime = "event_time";
        public const string EntityId = "entity_id";
        public const string Label = "label";
        public const string Measure = "measure";
        public const string Dimension = "dimension";
        public const string Geometry = "geometry";

        /// <summary>Personal or confidential data: masked unless the caller may read it, never put in error messages (SPEC §19 敏感字段).</summary>
        public const string Sensitive = "sensitive";
    }

    /// <summary>One field of a <see cref="Schema"/>. Immutable; use the <c>With…</c> methods.</summary>
    public sealed class Field
    {
        public Field(string name, DataType type, bool nullable = true)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A field needs a name.", nameof(name));
            for (int i = 0; i < name.Length; i++)
            {
                if (char.IsHighSurrogate(name[i]) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1])) { i++; continue; }
                if (char.IsSurrogate(name[i])) throw new ArgumentException("A field name cannot contain an unpaired surrogate.", nameof(name));
            }
            Name = name;
            Type = type ?? throw new ArgumentNullException(nameof(type));
            Nullable = nullable;
            Roles = Array.Empty<string>();
        }

        private Field(Field f)
        {
            Name = f.Name; Type = f.Type; Nullable = f.Nullable; DefaultValue = f.DefaultValue; HasDefault = f.HasDefault;
            Description = f.Description; Unit = f.Unit; SemanticType = f.SemanticType; Roles = f.Roles; Crs = f.Crs;
            Source = f.Source; Unique = f.Unique; Indexed = f.Indexed;
        }

        public string Name { get; private set; }
        public DataType Type { get; private set; }
        public bool Nullable { get; private set; }

        /// <summary>Value written when a new record omits the field.</summary>
        public object DefaultValue { get; private set; }
        public bool HasDefault { get; private set; }

        public string Description { get; private set; }

        /// <summary>Unit of measure, e.g. <c>celsius</c>.</summary>
        public string Unit { get; private set; }

        /// <summary>What the values mean, e.g. <c>temperature</c> (free-form; see <see cref="SemanticTypeRegistry"/>).</summary>
        public string SemanticType { get; private set; }

        public IReadOnlyList<string> Roles { get; private set; }

        /// <summary>Coordinate reference system for spatial fields, e.g. <c>EPSG:4326</c>.</summary>
        public string Crs { get; private set; }

        /// <summary>Where the values come from (lineage note, connector field, etc.).</summary>
        public string Source { get; private set; }

        /// <summary>No two records may hold the same non-missing value.</summary>
        public bool Unique { get; private set; }

        /// <summary>Storage should index this field.</summary>
        public bool Indexed { get; private set; }

        public bool HasRole(string role) => Roles.Contains(role, StringComparer.Ordinal);

        public Field WithDefault(object value) => new Field(this) { DefaultValue = DataValues.Normalize(value, Type), HasDefault = true };
        public Field WithDescription(string text) => new Field(this) { Description = text };
        public Field WithUnit(string unit) => new Field(this) { Unit = unit };
        public Field WithSemanticType(string semanticType) => new Field(this) { SemanticType = semanticType };
        public Field WithRole(string role) => HasRole(role) ? this : new Field(this) { Roles = Roles.Concat(new[] { role }).ToArray() };
        public Field WithCrs(string crs) => new Field(this) { Crs = crs };
        public Field WithSource(string source) => new Field(this) { Source = source };
        public Field AsUnique(bool unique = true) => new Field(this) { Unique = unique };
        public Field AsIndexed(bool indexed = true) => new Field(this) { Indexed = indexed };
        public Field AsNullable(bool nullable) => new Field(this) { Nullable = nullable };
        public Field WithType(DataType type) => new Field(this) { Type = type ?? throw new ArgumentNullException(nameof(type)) };

        public JsonNode ToJson(TypeResolver resolver = null)
        {
            var o = JsonNode.Object().Set("name", Name).Set("type", Type.ToJson());
            if (Type.Kind == DataTypeKind.Timestamp && Type.TimeZone != null) o.Set("timezone", Type.TimeZone);
            if (!Nullable) o.Set("nullable", false);
            if (HasDefault) o.Set("default", DataValues.ToJson(DefaultValue, Type, resolver));
            o.SetIf("description", Description).SetIf("unit", Unit).SetIf("semantic_type", SemanticType).SetIf("crs", Crs).SetIf("source", Source);
            if (Roles.Count == 1) o.Set("role", Roles[0]);
            else if (Roles.Count > 1) o.Set("roles", JsonNode.Array(Roles.Select(JsonNode.From)));
            if (Unique) o.Set("unique", true);
            if (Indexed) o.Set("indexed", true);
            return o;
        }

        public static Field FromJson(JsonNode node, TypeResolver resolver = null)
        {
            var type = DataType.FromJson(node.Required("type"));
            string tz = node.GetString("timezone");
            if (tz != null)
            {
                if (type.Kind != DataTypeKind.Timestamp) throw new FormatException($"Field '{node.GetString("name")}': only timestamps take a timezone.");
                type = DataType.TimestampIn(tz);
            }
            var f = new Field(node.Required("name").AsString(), type, node.GetBoolean("nullable", true))
            {
                Description = node.GetString("description"),
                Unit = node.GetString("unit"),
                SemanticType = node.GetString("semantic_type"),
                Crs = node.GetString("crs"),
                Source = node.GetString("source"),
                Unique = node.GetBoolean("unique"),
                Indexed = node.GetBoolean("indexed")
            };
            var roles = new List<string>();
            if (node.GetString("role") != null) roles.Add(node.GetString("role"));
            if (node.Has("roles")) roles.AddRange(node["roles"].Items.Select(r => r.AsString()));
            f.Roles = roles.Distinct(StringComparer.Ordinal).ToArray();
            if (node.Has("default"))
            {
                f.DefaultValue = DataValues.FromJson(node["default"], type, resolver);
                f.HasDefault = true;
            }
            return f;
        }

        public override string ToString() => $"{Name}: {Type}{(Nullable ? "" : " not null")}";
    }

    /// <summary>A reference from fields of one dataset to the key of another.</summary>
    public sealed class ForeignKey
    {
        public ForeignKey(IReadOnlyList<string> fields, string referencedDataset, IReadOnlyList<string> referencedFields = null)
        {
            if (fields == null || fields.Count == 0) throw new ArgumentException("A foreign key needs at least one field.", nameof(fields));
            Fields = fields.ToArray();
            ReferencedDataset = string.IsNullOrEmpty(referencedDataset) ? throw new ArgumentException("A foreign key needs a referenced dataset.", nameof(referencedDataset)) : referencedDataset;
            ReferencedFields = referencedFields?.ToArray();
        }

        public IReadOnlyList<string> Fields { get; }
        public string ReferencedDataset { get; }

        /// <summary>Referenced fields; <c>null</c> means the referenced dataset's primary key.</summary>
        public IReadOnlyList<string> ReferencedFields { get; }

        public JsonNode ToJson()
        {
            var o = JsonNode.Object().Set("fields", JsonNode.Array(Fields.Select(JsonNode.From))).Set("references", ReferencedDataset);
            if (ReferencedFields != null) o.Set("referenced_fields", JsonNode.Array(ReferencedFields.Select(JsonNode.From)));
            return o;
        }

        public static ForeignKey FromJson(JsonNode n) => new ForeignKey(
            n.Required("fields").Items.Select(i => i.AsString()).ToArray(),
            n.Required("references").AsString(),
            n.Has("referenced_fields") ? n["referenced_fields"].Items.Select(i => i.AsString()).ToArray() : null);
    }

    /// <summary>
    /// Structure, types, constraints and meaning of a dataset's records (SPEC §5.3). Immutable;
    /// build with <see cref="SchemaBuilder"/> or <see cref="FromJson"/>.
    /// </summary>
    public sealed class Schema
    {
        private readonly Dictionary<string, int> _index;

        internal Schema(IReadOnlyList<Field> fields, IReadOnlyList<string> primaryKey, IReadOnlyList<ForeignKey> foreignKeys,
            int version, string description, IReadOnlyDictionary<string, string> metadata)
        {
            Fields = fields;
            _index = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < fields.Count; i++)
            {
                if (_index.ContainsKey(fields[i].Name)) throw new ArgumentException($"Duplicate field '{fields[i].Name}'.");
                _index[fields[i].Name] = i;
            }
            foreach (var k in primaryKey)
            {
                if (!_index.ContainsKey(k)) throw new ArgumentException($"Primary key field '{k}' is not in the schema.");
                var f = fields[_index[k]];
                if (!f.Type.IsScalar || f.Type.Kind == DataTypeKind.Binary)
                    throw new ArgumentException($"Primary key field '{k}' must be a scalar, comparable type (is {f.Type}).");
            }
            foreach (var fk in foreignKeys)
                foreach (var name in fk.Fields)
                    if (!_index.ContainsKey(name)) throw new ArgumentException($"Foreign key field '{name}' is not in the schema.");
            PrimaryKey = primaryKey;
            ForeignKeys = foreignKeys;
            Version = version;
            Description = description;
            Metadata = metadata ?? new Dictionary<string, string>();
        }

        public IReadOnlyList<Field> Fields { get; }

        /// <summary>Primary key field names; empty means records get a generated <see cref="RowKey"/>.</summary>
        public IReadOnlyList<string> PrimaryKey { get; }

        public IReadOnlyList<ForeignKey> ForeignKeys { get; }

        /// <summary>Schema version; incremented by every schema change.</summary>
        public int Version { get; }

        public string Description { get; }

        public IReadOnlyDictionary<string, string> Metadata { get; }

        public bool HasPrimaryKey => PrimaryKey.Count > 0;

        public Field this[string name] => TryGetField(name, out var f) ? f : throw new KeyNotFoundException($"No field '{name}'.");

        public bool TryGetField(string name, out Field field)
        {
            if (name != null && _index.TryGetValue(name, out int i)) { field = Fields[i]; return true; }
            field = null;
            return false;
        }

        public int IndexOf(string name) => name != null && _index.TryGetValue(name, out int i) ? i : -1;

        public bool Contains(string name) => IndexOf(name) >= 0;

        /// <summary>Fields carrying a role, e.g. the event-time field.</summary>
        public IEnumerable<Field> WithRole(string role) => Fields.Where(f => f.HasRole(role));

        public static SchemaBuilder Builder() => new SchemaBuilder();

        /// <summary>Starts a builder from this schema (same version — the catalog bumps it on change).</summary>
        public SchemaBuilder ToBuilder() => new SchemaBuilder(this);

        internal Schema WithVersion(int version) => new Schema(Fields, PrimaryKey, ForeignKeys, version, Description, Metadata);

        // ── JSON (SPEC §5.3 example shape) ─────────────────────────

        public JsonNode ToJson(TypeResolver resolver = null)
        {
            var o = JsonNode.Object().Set("version", Version);
            o.SetIf("description", Description);
            o.Set("fields", JsonNode.Array(Fields.Select(f => f.ToJson(resolver))));
            if (PrimaryKey.Count > 1 || (PrimaryKey.Count == 1 && !Fields[_index[PrimaryKey[0]]].HasRole(FieldRoles.PrimaryKey)))
                o.Set("primary_key", JsonNode.Array(PrimaryKey.Select(JsonNode.From)));
            if (ForeignKeys.Count > 0) o.Set("foreign_keys", JsonNode.Array(ForeignKeys.Select(k => k.ToJson())));
            if (Metadata.Count > 0)
            {
                var m = JsonNode.Object();
                foreach (var kv in Metadata) m.Set(kv.Key, kv.Value);
                o.Set("metadata", m);
            }
            return o;
        }

        /// <summary>
        /// Reads a schema. A single field with <c>"role": "primary_key"</c> declares the key, as in
        /// SPEC §5.3; composite keys use a top-level <c>"primary_key"</c> array.
        /// </summary>
        public static Schema FromJson(JsonNode node, TypeResolver resolver = null)
        {
            var b = new SchemaBuilder();
            foreach (var f in node.Required("fields").Items) b.Add(Field.FromJson(f, resolver));
            if (node.Has("primary_key")) b.PrimaryKey(node["primary_key"].Items.Select(i => i.AsString()).ToArray());
            if (node.Has("foreign_keys")) foreach (var fk in node["foreign_keys"].Items) b.ForeignKey(ForeignKey.FromJson(fk));
            if (node.Has("metadata")) foreach (var kv in node["metadata"].Members) b.Metadata(kv.Key, kv.Value.AsString());
            b.Description(node.GetString("description"));
            return b.Build((int)node.GetInt64("version", 1));
        }

        public static Schema Parse(string json, TypeResolver resolver = null) => FromJson(JsonNode.Parse(json), resolver);

        /// <summary>
        /// Reads a schema written in YAML, in the shape of SPEC §5.3 (a top-level <c>fields</c> list;
        /// an optional <c>dataset</c> name is ignored here).
        /// </summary>
        public static Schema ParseYaml(string yaml, TypeResolver resolver = null) => FromJson(Yaml.Parse(yaml), resolver);

        public override string ToString() => "(" + string.Join(", ", Fields) + ")";
    }

    /// <summary>Fluent schema construction.</summary>
    public sealed class SchemaBuilder
    {
        private readonly List<Field> _fields = new List<Field>();
        private readonly List<ForeignKey> _foreignKeys = new List<ForeignKey>();
        private readonly Dictionary<string, string> _metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        private string[] _primaryKey;
        private string _description;
        private int _version = 1;

        internal SchemaBuilder() { }

        internal SchemaBuilder(Schema from)
        {
            _fields.AddRange(from.Fields);
            _foreignKeys.AddRange(from.ForeignKeys);
            foreach (var kv in from.Metadata) _metadata[kv.Key] = kv.Value;
            _primaryKey = from.PrimaryKey.ToArray();
            _description = from.Description;
            _version = from.Version;
        }

        public SchemaBuilder Add(Field field)
        {
            if (field == null) throw new ArgumentNullException(nameof(field));
            if (_fields.Any(f => f.Name == field.Name)) throw new ArgumentException($"Duplicate field '{field.Name}'.");
            _fields.Add(field);
            return this;
        }

        public SchemaBuilder Add(string name, DataType type, bool nullable = true) => Add(new Field(name, type, nullable));

        /// <summary>Adds a non-null field and makes it the (single) primary key.</summary>
        /// <summary>Adds a key field; calling it again adds another part (a composite key, in call order).</summary>
        public SchemaBuilder Key(string name, DataType type)
        {
            Add(new Field(name, type, nullable: false).WithRole(FieldRoles.PrimaryKey));
            return PrimaryKey((_primaryKey ?? Array.Empty<string>()).Concat(new[] { name }).ToArray());
        }

        public SchemaBuilder Replace(Field field)
        {
            int i = _fields.FindIndex(f => f.Name == field.Name);
            if (i < 0) throw new KeyNotFoundException($"No field '{field.Name}'.");
            _fields[i] = field;
            return this;
        }

        public SchemaBuilder Remove(string name)
        {
            if (_fields.RemoveAll(f => f.Name == name) == 0) throw new KeyNotFoundException($"No field '{name}'.");
            return this;
        }

        public SchemaBuilder PrimaryKey(params string[] fields) { _primaryKey = fields; return this; }
        public SchemaBuilder ForeignKey(ForeignKey key) { _foreignKeys.Add(key); return this; }
        public SchemaBuilder ForeignKey(string field, string referencedDataset) => ForeignKey(new ForeignKey(new[] { field }, referencedDataset));
        public SchemaBuilder Description(string text) { _description = text; return this; }
        public SchemaBuilder Metadata(string key, string value) { _metadata[key] = value; return this; }

        public Schema Build() => Build(_version);

        internal Schema Build(int version)
        {
            var pk = _primaryKey ?? _fields.Where(f => f.HasRole(FieldRoles.PrimaryKey)).Select(f => f.Name).ToArray();
            // Key fields are never null, whatever the declaration said.
            var fields = _fields.Select(f => pk.Contains(f.Name) && f.Nullable ? f.AsNullable(false) : f).ToArray();
            return new Schema(fields, pk, _foreignKeys.ToArray(), version, _description, new Dictionary<string, string>(_metadata));
        }
    }
}
