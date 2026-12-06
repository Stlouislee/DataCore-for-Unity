using System;
using System.Collections.Generic;
using System.Linq;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Model
{
    /// <summary>The logical type families DataCore understands (SPEC §5.2).</summary>
    public enum DataTypeKind
    {
        Bool,
        Int32,
        Int64,
        UInt32,
        UInt64,
        Float32,
        Float64,
        Decimal,
        String,
        /// <summary>A string drawn from a small set of categories.</summary>
        Categorical,
        /// <summary>A calendar date with no time or zone (<see cref="DcDate"/>).</summary>
        Date,
        /// <summary>A time of day with no date or zone (<see cref="DcTime"/>).</summary>
        Time,
        /// <summary>An instant, stored as UTC (<see cref="DateTimeOffset"/>); the field's time zone is interpretation metadata.</summary>
        Timestamp,
        /// <summary>An elapsed time (<see cref="TimeSpan"/>).</summary>
        Duration,
        Uuid,
        /// <summary>A stable identity of a real-world entity (<see cref="EntityId"/>).</summary>
        EntityId,
        List,
        Struct,
        Map,
        Coordinate,
        Geometry,
        Binary,
        BlobRef,
        /// <summary>A logical type contributed by an <see cref="IDataTypeProvider"/>.</summary>
        Extension,
        /// <summary>The type of an untyped <c>NULL</c> literal or an unknown parameter: compatible with every type.</summary>
        Null
    }

    /// <summary>A named, typed member of a <see cref="DataTypeKind.Struct"/> type.</summary>
    public sealed class StructMember
    {
        public StructMember(string name, DataType type)
        {
            Name = string.IsNullOrEmpty(name) ? throw new ArgumentException("A struct member needs a name.", nameof(name)) : name;
            Type = type ?? throw new ArgumentNullException(nameof(type));
        }

        public string Name { get; }
        public DataType Type { get; }
    }

    /// <summary>
    /// A logical data type. Immutable; compare with <see cref="Equals(DataType)"/>.
    /// </summary>
    /// <remarks>
    /// Every type has exactly one CLR representation for its values — see
    /// <see cref="DataValues"/> — so that comparison, hashing, serialization and storage agree.
    /// </remarks>
    public sealed class DataType : IEquatable<DataType>
    {
        private DataType(DataTypeKind kind, string timeZone = null, DataType element = null,
            DataType key = null, IReadOnlyList<StructMember> members = null, string extension = null)
        {
            Kind = kind;
            TimeZone = timeZone;
            Element = element;
            Key = key;
            Members = members;
            ExtensionName = extension;
        }

        public DataTypeKind Kind { get; }

        /// <summary>For <see cref="DataTypeKind.Timestamp"/>: IANA/Windows zone id used to read
        /// zone-less input and to present values. <c>null</c> means UTC.</summary>
        public string TimeZone { get; }

        /// <summary>Element type of a list, or value type of a map.</summary>
        public DataType Element { get; }

        /// <summary>Key type of a map.</summary>
        public DataType Key { get; }

        /// <summary>Members of a struct.</summary>
        public IReadOnlyList<StructMember> Members { get; }

        /// <summary>Registered name of an extension type.</summary>
        public string ExtensionName { get; }

        public static readonly DataType Bool = new DataType(DataTypeKind.Bool);
        public static readonly DataType Int32 = new DataType(DataTypeKind.Int32);
        public static readonly DataType Int64 = new DataType(DataTypeKind.Int64);
        public static readonly DataType UInt32 = new DataType(DataTypeKind.UInt32);
        public static readonly DataType UInt64 = new DataType(DataTypeKind.UInt64);
        public static readonly DataType Float32 = new DataType(DataTypeKind.Float32);
        public static readonly DataType Float64 = new DataType(DataTypeKind.Float64);
        public static readonly DataType Decimal = new DataType(DataTypeKind.Decimal);
        public static readonly DataType String = new DataType(DataTypeKind.String);
        public static readonly DataType Categorical = new DataType(DataTypeKind.Categorical);
        public static readonly DataType Date = new DataType(DataTypeKind.Date);
        public static readonly DataType Time = new DataType(DataTypeKind.Time);
        public static readonly DataType Timestamp = new DataType(DataTypeKind.Timestamp);
        public static readonly DataType Duration = new DataType(DataTypeKind.Duration);
        public static readonly DataType Uuid = new DataType(DataTypeKind.Uuid);
        public static readonly DataType EntityId = new DataType(DataTypeKind.EntityId);
        public static readonly DataType Coordinate = new DataType(DataTypeKind.Coordinate);
        public static readonly DataType Geometry = new DataType(DataTypeKind.Geometry);
        public static readonly DataType Binary = new DataType(DataTypeKind.Binary);
        public static readonly DataType BlobRef = new DataType(DataTypeKind.BlobRef);

        /// <summary>The type of an untyped null (SQL <c>NULL</c>); only the missing value has it.</summary>
        public static readonly DataType Null = new DataType(DataTypeKind.Null);

        /// <summary>A timestamp read and presented in the given zone (values are still UTC instants).</summary>
        public static DataType TimestampIn(string timeZone)
            => string.IsNullOrEmpty(timeZone) || IsUtc(timeZone) ? Timestamp : new DataType(DataTypeKind.Timestamp, timeZone: timeZone);

        public static DataType ListOf(DataType element)
            => new DataType(DataTypeKind.List, element: element ?? throw new ArgumentNullException(nameof(element)));

        public static DataType MapOf(DataType key, DataType value)
        {
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (!key.IsScalar) throw new ArgumentException("Map keys must be a scalar type.", nameof(key));
            return new DataType(DataTypeKind.Map, key: key, element: value ?? throw new ArgumentNullException(nameof(value)));
        }

        public static DataType StructOf(params StructMember[] members)
        {
            if (members == null || members.Length == 0) throw new ArgumentException("A struct needs at least one member.", nameof(members));
            var dup = members.GroupBy(m => m.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) throw new ArgumentException($"Duplicate struct member '{dup.Key}'.", nameof(members));
            return new DataType(DataTypeKind.Struct, members: members.ToArray());
        }

        public static DataType Extension(string name)
            => new DataType(DataTypeKind.Extension, extension: string.IsNullOrEmpty(name) ? throw new ArgumentException("Extension type needs a name.", nameof(name)) : name);

        internal static bool IsUtc(string zone)
            => string.Equals(zone, "UTC", StringComparison.OrdinalIgnoreCase) || string.Equals(zone, "Etc/UTC", StringComparison.OrdinalIgnoreCase);

        public bool IsInteger => Kind == DataTypeKind.Int32 || Kind == DataTypeKind.Int64 || Kind == DataTypeKind.UInt32 || Kind == DataTypeKind.UInt64;

        public bool IsFloatingPoint => Kind == DataTypeKind.Float32 || Kind == DataTypeKind.Float64;

        public bool IsNumeric => IsInteger || IsFloatingPoint || Kind == DataTypeKind.Decimal;

        public bool IsText => Kind == DataTypeKind.String || Kind == DataTypeKind.Categorical;

        public bool IsTemporal => Kind == DataTypeKind.Date || Kind == DataTypeKind.Time || Kind == DataTypeKind.Timestamp || Kind == DataTypeKind.Duration;

        /// <summary>Not a list, map or struct.</summary>
        public bool IsScalar => Kind != DataTypeKind.List && Kind != DataTypeKind.Map && Kind != DataTypeKind.Struct;

        /// <summary>Values have a total order usable for sorting, ranges and keys.</summary>
        public bool IsOrderable => IsNumeric || IsText || IsTemporal || Kind == DataTypeKind.Bool
            || Kind == DataTypeKind.Uuid || Kind == DataTypeKind.EntityId;

        public bool Equals(DataType other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other == null || Kind != other.Kind) return false;
            if (!string.Equals(TimeZone, other.TimeZone, StringComparison.Ordinal)) return false;
            if (!string.Equals(ExtensionName, other.ExtensionName, StringComparison.Ordinal)) return false;
            if (!Equals(Element, other.Element) || !Equals(Key, other.Key)) return false;
            if (Members == null || other.Members == null) return Members == null && other.Members == null;
            if (Members.Count != other.Members.Count) return false;
            for (int i = 0; i < Members.Count; i++)
                if (Members[i].Name != other.Members[i].Name || !Members[i].Type.Equals(other.Members[i].Type)) return false;
            return true;
        }

        public override bool Equals(object obj) => obj is DataType t && Equals(t);

        public override int GetHashCode() => HashCode.Combine(Kind, TimeZone, ExtensionName, Element, Key, Members?.Count ?? 0);

        public override string ToString() => Kind switch
        {
            DataTypeKind.Timestamp when TimeZone != null => $"timestamp[{TimeZone}]",
            DataTypeKind.List => $"list<{Element}>",
            DataTypeKind.Map => $"map<{Key},{Element}>",
            DataTypeKind.Struct => "struct<" + string.Join(",", Members.Select(m => m.Name + ":" + m.Type)) + ">",
            DataTypeKind.Extension => $"ext:{ExtensionName}",
            _ => KindName(Kind)
        };

        internal static string KindName(DataTypeKind kind) => kind switch
        {
            DataTypeKind.Bool => "bool",
            DataTypeKind.Int32 => "int32",
            DataTypeKind.Int64 => "int64",
            DataTypeKind.UInt32 => "uint32",
            DataTypeKind.UInt64 => "uint64",
            DataTypeKind.Float32 => "float32",
            DataTypeKind.Float64 => "float64",
            DataTypeKind.Decimal => "decimal",
            DataTypeKind.String => "string",
            DataTypeKind.Categorical => "categorical",
            DataTypeKind.Date => "date",
            DataTypeKind.Time => "time",
            DataTypeKind.Timestamp => "timestamp",
            DataTypeKind.Duration => "duration",
            DataTypeKind.Uuid => "uuid",
            DataTypeKind.EntityId => "entity_id",
            DataTypeKind.List => "list",
            DataTypeKind.Struct => "struct",
            DataTypeKind.Map => "map",
            DataTypeKind.Coordinate => "coordinate",
            DataTypeKind.Geometry => "geometry",
            DataTypeKind.Binary => "binary",
            DataTypeKind.BlobRef => "blob_ref",
            DataTypeKind.Extension => "extension",
            DataTypeKind.Null => "null",
            _ => kind.ToString()
        };

        // ── JSON ───────────────────────────────────────────────────

        /// <summary>
        /// Serialized form: a bare name (<c>"int64"</c>) for simple types, an object for
        /// parameterized ones (<c>{"type":"list","element":"string"}</c>).
        /// </summary>
        public JsonNode ToJson()
        {
            switch (Kind)
            {
                case DataTypeKind.Timestamp when TimeZone != null:
                    return JsonNode.Object().Set("type", "timestamp").Set("timezone", TimeZone);
                case DataTypeKind.List:
                    return JsonNode.Object().Set("type", "list").Set("element", Element.ToJson());
                case DataTypeKind.Map:
                    return JsonNode.Object().Set("type", "map").Set("key", Key.ToJson()).Set("value", Element.ToJson());
                case DataTypeKind.Struct:
                    var arr = JsonNode.Array();
                    foreach (var m in Members) arr.Add(JsonNode.Object().Set("name", m.Name).Set("type", m.Type.ToJson()));
                    return JsonNode.Object().Set("type", "struct").Set("members", arr);
                case DataTypeKind.Extension:
                    return JsonNode.Object().Set("type", "extension").Set("name", ExtensionName);
                default:
                    return JsonNode.From(KindName(Kind));
            }
        }

        public static DataType FromJson(JsonNode node)
        {
            if (node == null) throw new ArgumentNullException(nameof(node));
            if (node.Kind == JsonKind.String) return Parse(node.AsString());
            string type = node.Required("type").AsString();
            switch (type)
            {
                case "timestamp": return TimestampIn(node.GetString("timezone"));
                case "list": return ListOf(FromJson(node.Required("element")));
                case "map": return MapOf(FromJson(node.Required("key")), FromJson(node.Required("value")));
                case "struct":
                    return StructOf(node.Required("members").Items
                        .Select(m => new StructMember(m.Required("name").AsString(), FromJson(m.Required("type")))).ToArray());
                case "extension": return Extension(node.Required("name").AsString());
                default: return Parse(type);
            }
        }

        /// <summary>Parses a simple type name such as <c>int64</c> or <c>float64</c>.</summary>
        public static DataType Parse(string name)
        {
            switch ((name ?? "").Trim().ToLowerInvariant())
            {
                case "bool": case "boolean": return Bool;
                case "int32": case "int": return Int32;
                case "int64": case "long": return Int64;
                case "uint32": return UInt32;
                case "uint64": return UInt64;
                case "float32": case "float": return Float32;
                case "float64": case "double": return Float64;
                case "decimal": return Decimal;
                case "string": case "text": return String;
                case "categorical": case "category": return Categorical;
                case "date": return Date;
                case "time": return Time;
                case "timestamp": case "datetime": return Timestamp;
                case "duration": return Duration;
                case "uuid": case "guid": return Uuid;
                case "entity_id": case "entityid": return EntityId;
                case "coordinate": return Coordinate;
                case "geometry": return Geometry;
                case "binary": case "bytes": return Binary;
                case "blob_ref": case "blobref": return BlobRef;
                case "null": return Null;
                default: throw new FormatException($"Unknown data type '{name}'.");
            }
        }
    }
}
