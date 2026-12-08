using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;

namespace AroAro.DataCore.Connectivity
{
    // ── SQL databases (ADO.NET) ────────────────────────────────────

    /// <summary>
    /// SQL flavour differences that matter for generated statements: identifier quoting, parameter
    /// prefix, paging syntax, the catalog queries used for discovery and the native column type for
    /// each <see cref="DataTypeKind"/>. The presets cover SQLite, PostgreSQL, MySQL and SQL Server;
    /// a custom dialect is a copy of the closest preset with properties changed.
    /// </summary>
    /// <remarks>
    /// The catalog queries take the table name as the parameter <c>@t</c> (with <see cref="ParameterPrefix"/>)
    /// and return, in this column order: <see cref="ColumnsQuery"/> name, native type, nullable (YES/NO),
    /// numeric precision, numeric scale and, optionally, flags (<c>readonly</c>: generated, identity or
    /// computed, never written; <c>rowversion</c>: maintained by the database, compare-only);
    /// <see cref="PrimaryKeyQuery"/> column names in key order;
    /// <see cref="ForeignKeysQuery"/> constraint name, column, referenced table, referenced column.
    /// </remarks>
    public sealed class SqlDialect
    {
        private const string StdPk =
            "SELECT kcu.column_name FROM information_schema.table_constraints tc " +
            "JOIN information_schema.key_column_usage kcu ON kcu.constraint_name = tc.constraint_name AND kcu.constraint_schema = tc.constraint_schema AND kcu.table_name = tc.table_name " +
            "WHERE tc.constraint_type = 'PRIMARY KEY' AND tc.table_schema = {0} AND tc.table_name = @t ORDER BY kcu.ordinal_position";

        private const string StdFk =
            "SELECT kcu.constraint_name, kcu.column_name, ukcu.table_name, ukcu.column_name FROM information_schema.referential_constraints rc " +
            "JOIN information_schema.key_column_usage kcu ON kcu.constraint_schema = rc.constraint_schema AND kcu.constraint_name = rc.constraint_name " +
            "JOIN information_schema.key_column_usage ukcu ON ukcu.constraint_schema = rc.unique_constraint_schema AND ukcu.constraint_name = rc.unique_constraint_name AND ukcu.ordinal_position = kcu.ordinal_position " +
            "WHERE kcu.table_schema = {0} AND kcu.table_name = @t ORDER BY kcu.constraint_name, kcu.ordinal_position";

        private const string StdTables = "SELECT table_name FROM information_schema.tables WHERE table_schema = {0} AND table_type IN ('BASE TABLE', 'VIEW') ORDER BY table_name";

        public static readonly SqlDialect Sqlite = new SqlDialect
        {
            Name = "sqlite", CaseSensitiveStrings = true, IntegerIs64Bit = true, TypeAffinity = true, StrictTypes = false, UuidAsText = true, UnboundedLimit = "-1",
            StringCollation = "BINARY",
            TablesQuery = "SELECT name FROM sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite_%' ORDER BY name",
            ColumnsQuery = "SELECT name, type, CASE WHEN \"notnull\" <> 0 THEN 'NO' ELSE 'YES' END, NULL, NULL, CASE WHEN hidden IN (2, 3) THEN 'readonly' END FROM pragma_table_xinfo(@t) WHERE hidden <> 1 ORDER BY cid",
            PrimaryKeyQuery = "SELECT name FROM pragma_table_info(@t) WHERE pk > 0 ORDER BY pk",
            ForeignKeysQuery = "SELECT CAST(id AS TEXT), \"from\", \"table\", \"to\" FROM pragma_foreign_key_list(@t) ORDER BY id, seq",
            ColumnTypes = new Dictionary<DataTypeKind, string>
            {
                [DataTypeKind.Bool] = "BOOLEAN", [DataTypeKind.Int64] = "INTEGER", [DataTypeKind.Float64] = "REAL",
                [DataTypeKind.String] = "TEXT", [DataTypeKind.Categorical] = "TEXT", [DataTypeKind.Binary] = "BLOB",
                [DataTypeKind.Uuid] = "UUID", [DataTypeKind.Date] = "DATE", [DataTypeKind.Timestamp] = "TIMESTAMP"
            }
        };

        public static readonly SqlDialect PostgreSql = new SqlDialect
        {
            Name = "postgresql", QuoteOpen = "\"", QuoteClose = "\"", CaseSensitiveStrings = true, UnboundedLimit = "ALL",
            JsonParameterCast = "CAST({0} AS {1})", TextCast = "CAST({0} AS text)", ReadAsTextTypes = new[] { "enum", "citext" },
            // Only these compare exactly like DataCore (ordinal, no padding): char(n) pads, citext ignores case, enums are not text.
            StringPushdownTypes = new[] { "text", "character varying", "varchar" },
            TablesQuery = string.Format(StdTables, "current_schema()"),
            // data_type says 'USER-DEFINED' for enums, citext, hstore, PostGIS…: name them by udt_name (enums as 'enum').
            ColumnsQuery =
                "SELECT c.column_name, " +
                "CASE WHEN c.data_type = 'USER-DEFINED' THEN CASE WHEN t.typtype = 'e' THEN 'enum' ELSE c.udt_name END WHEN c.data_type = 'ARRAY' THEN 'array ' || c.udt_name ELSE c.data_type END, " +
                "c.is_nullable, c.numeric_precision, c.numeric_scale, " +
                "CASE WHEN c.is_generated = 'ALWAYS' OR c.identity_generation = 'ALWAYS' THEN 'readonly' END " +
                "FROM information_schema.columns c " +
                "LEFT JOIN pg_catalog.pg_namespace n ON n.nspname = c.udt_schema " +
                "LEFT JOIN pg_catalog.pg_type t ON t.typname = c.udt_name AND t.typnamespace = n.oid " +
                "WHERE c.table_schema = current_schema() AND c.table_name = @t ORDER BY c.ordinal_position",
            PrimaryKeyQuery = string.Format(StdPk, "current_schema()"),
            ForeignKeysQuery = string.Format(StdFk, "current_schema()"),
            ColumnTypes = new Dictionary<DataTypeKind, string>
            {
                [DataTypeKind.Bool] = "boolean", [DataTypeKind.Int32] = "integer", [DataTypeKind.Int64] = "bigint",
                [DataTypeKind.UInt32] = "bigint", [DataTypeKind.UInt64] = "numeric(20,0)",
                [DataTypeKind.Float32] = "real", [DataTypeKind.Float64] = "double precision", [DataTypeKind.Decimal] = "numeric",
                [DataTypeKind.String] = "text", [DataTypeKind.Categorical] = "text", [DataTypeKind.Date] = "date",
                [DataTypeKind.Time] = "time", [DataTypeKind.Timestamp] = "timestamptz", [DataTypeKind.Duration] = "interval",
                [DataTypeKind.Uuid] = "uuid", [DataTypeKind.Binary] = "bytea"
            }
        };

        public static readonly SqlDialect MySql = new SqlDialect
        {
            Name = "mysql", QuoteOpen = "`", QuoteClose = "`", SupportsUnsigned = true, UnboundedLimit = "18446744073709551615",
            TextCast = "CAST({0} AS CHAR)",
            // TIMESTAMP columns convert to and from the session time zone: work in UTC, like every other instant here.
            SessionSetup = "SET time_zone = '+00:00'",
            TablesQuery = string.Format(StdTables, "DATABASE()"),
            // COLUMN_TYPE (not DATA_TYPE): it carries tinyint(1), unsigned and char(36), which the drivers read as bool, unsigned and Guid.
            ColumnsQuery = "SELECT column_name, column_type, is_nullable, numeric_precision, numeric_scale, " +
                           "CASE WHEN extra LIKE '%VIRTUAL GENERATED%' OR extra LIKE '%STORED GENERATED%' THEN 'readonly' END " +
                           "FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = @t ORDER BY ordinal_position",
            PrimaryKeyQuery = string.Format(StdPk, "DATABASE()"),
            ForeignKeysQuery = "SELECT constraint_name, column_name, referenced_table_name, referenced_column_name FROM information_schema.key_column_usage WHERE table_schema = DATABASE() AND table_name = @t AND referenced_table_name IS NOT NULL ORDER BY constraint_name, ordinal_position",
            ColumnTypes = new Dictionary<DataTypeKind, string>
            {
                [DataTypeKind.Bool] = "tinyint(1)", [DataTypeKind.Int32] = "int", [DataTypeKind.Int64] = "bigint",
                [DataTypeKind.UInt32] = "int unsigned", [DataTypeKind.UInt64] = "bigint unsigned",
                [DataTypeKind.Float32] = "float", [DataTypeKind.Float64] = "double", [DataTypeKind.Decimal] = "decimal(38,18)",
                [DataTypeKind.String] = "longtext", [DataTypeKind.Categorical] = "longtext", [DataTypeKind.Date] = "date",
                [DataTypeKind.Time] = "time(6)", [DataTypeKind.Timestamp] = "datetime(6)",
                [DataTypeKind.Uuid] = "char(36)", [DataTypeKind.Binary] = "longblob"
            }
        };

        private const string MsObject = "OBJECT_ID(QUOTENAME(TABLE_SCHEMA) + '.' + QUOTENAME(TABLE_NAME))";

        public static readonly SqlDialect SqlServer = new SqlDialect
        {
            Name = "sqlserver", QuoteOpen = "[", QuoteClose = "]", LimitStyle = "top", TimestampsWithOffset = true,
            TextCast = "CONVERT(varchar(64), {0})",
            TablesQuery = string.Format(StdTables, "SCHEMA_NAME()"),
            // INFORMATION_SCHEMA calls rowversion 'timestamp': rename it so it is not taken for a date-time.
            ColumnsQuery = "SELECT COLUMN_NAME, CASE WHEN DATA_TYPE = 'timestamp' THEN 'rowversion' ELSE DATA_TYPE END, IS_NULLABLE, NUMERIC_PRECISION, NUMERIC_SCALE, " +
                           "CASE WHEN DATA_TYPE = 'timestamp' THEN 'readonly,rowversion' " +
                           $"WHEN COLUMNPROPERTY({MsObject}, COLUMN_NAME, 'IsIdentity') = 1 OR COLUMNPROPERTY({MsObject}, COLUMN_NAME, 'IsComputed') = 1 THEN 'readonly' END " +
                           "FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = SCHEMA_NAME() AND TABLE_NAME = @t ORDER BY ORDINAL_POSITION",
            PrimaryKeyQuery = string.Format(StdPk, "SCHEMA_NAME()"),
            ForeignKeysQuery = string.Format(StdFk, "SCHEMA_NAME()"),
            ColumnTypes = new Dictionary<DataTypeKind, string>
            {
                [DataTypeKind.Bool] = "bit", [DataTypeKind.Int32] = "int", [DataTypeKind.Int64] = "bigint",
                [DataTypeKind.UInt32] = "bigint", [DataTypeKind.UInt64] = "decimal(20,0)",
                [DataTypeKind.Float32] = "real", [DataTypeKind.Float64] = "float", [DataTypeKind.Decimal] = "decimal(38,18)",
                [DataTypeKind.String] = "nvarchar(max)", [DataTypeKind.Categorical] = "nvarchar(max)", [DataTypeKind.Date] = "date",
                [DataTypeKind.Time] = "time(7)", [DataTypeKind.Timestamp] = "datetimeoffset(7)",
                [DataTypeKind.Uuid] = "uniqueidentifier", [DataTypeKind.Binary] = "varbinary(max)"
            }
        };

        public string Name { get; set; } = "standard";
        public string QuoteOpen { get; set; } = "\"";
        public string QuoteClose { get; set; } = "\"";

        /// <summary><c>limit</c> (LIMIT n OFFSET m) or <c>top</c> (SELECT TOP (n) …, or ORDER BY … OFFSET m ROWS FETCH NEXT n ROWS ONLY).</summary>
        public string LimitStyle { get; set; } = "limit";

        /// <summary>The LIMIT value meaning "no limit" when only an offset is wanted (<c>ALL</c>, <c>-1</c>, or the largest integer).</summary>
        public string UnboundedLimit { get; set; } = "ALL";

        public string TablesQuery { get; set; } = string.Format(StdTables, "current_schema()");
        public string ColumnsQuery { get; set; }
        public string PrimaryKeyQuery { get; set; }
        public string ForeignKeysQuery { get; set; }

        /// <summary>Run on every new connection (e.g. to fix the session time zone).</summary>
        public string SessionSetup { get; set; }

        /// <summary>String comparisons are ordinal and case-sensitive by default (only then are string filters pushed down).</summary>
        public bool CaseSensitiveStrings { get; set; }

        /// <summary>
        /// Native column types whose string comparisons match DataCore's ordinal comparison (null: every
        /// column read as String). String filters on other columns are evaluated by DataCore.
        /// </summary>
        public IReadOnlyCollection<string> StringPushdownTypes { get; set; }

        /// <summary>A collation forced on pushed-down string comparisons (SQLite <c>BINARY</c>: overrides NOCASE/RTRIM columns).</summary>
        public string StringCollation { get; set; }

        public string ParameterPrefix { get; set; } = "@";

        /// <summary>Declared <c>INT</c>/<c>INTEGER</c> columns hold 64-bit values (SQLite).</summary>
        public bool IntegerIs64Bit { get; set; }

        /// <summary>Declared types follow SQLite's type-affinity rules; columns without a usable declared type are typed from their stored values.</summary>
        public bool TypeAffinity { get; set; }

        /// <summary>Columns of an unknown native type are an error (otherwise they are read as text).</summary>
        public bool StrictTypes { get; set; } = true;

        /// <summary>UUIDs are sent as text (databases without a UUID type).</summary>
        public bool UuidAsText { get; set; }

        /// <summary>
        /// Instants are sent as UTC <see cref="DateTimeOffset"/> values (otherwise as UTC <see cref="DateTime"/>).
        /// SQL Server needs it: its drivers send a DateTime as the legacy <c>datetime</c> type, rounding to 3.33 ms.
        /// </summary>
        public bool TimestampsWithOffset { get; set; }

        /// <summary>Unsigned integers can be sent as they are (otherwise widened: UInt32 to Int64, UInt64 to decimal).</summary>
        public bool SupportsUnsigned { get; set; }

        /// <summary>Wraps a text parameter written to a JSON column (<c>{0}</c> parameter, <c>{1}</c> native type), for databases that do not convert text to JSON implicitly.</summary>
        public string JsonParameterCast { get; set; }

        /// <summary>
        /// Reads a column as text (<c>{0}</c>: the quoted column). Used for decimal columns that may hold
        /// more digits than .NET's decimal (the text is then rounded to the nearest decimal, or refused if
        /// out of range) and for <see cref="ReadAsTextTypes"/>.
        /// </summary>
        public string TextCast { get; set; }

        /// <summary>Native types the driver may not read by itself (it depends on its type cache) but whose text form is the value (PostgreSQL enums, citext).</summary>
        public IReadOnlyCollection<string> ReadAsTextTypes { get; set; }

        /// <summary>The native column type used for each DataCore type (see <see cref="ColumnType"/>).</summary>
        public IReadOnlyDictionary<DataTypeKind, string> ColumnTypes { get; set; } = new Dictionary<DataTypeKind, string>();

        public string Quote(string id) => QuoteOpen + id.Replace(QuoteClose, QuoteClose + QuoteClose) + QuoteClose;

        /// <summary>The native column type for a DataCore type, for DDL; types the database cannot hold faithfully are refused.</summary>
        public string ColumnType(DataType type)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            if (ColumnTypes != null && ColumnTypes.TryGetValue(type.Kind, out var native)) return native;
            throw new CapabilityNotSupportedException("sql-type:" + type.Kind.ToString().ToLowerInvariant(),
                $"{Name} has no column type that holds {type.Kind} values faithfully; convert it (e.g. to String or Int64) before writing.");
        }

        /// <summary>A SELECT with paging in this dialect's syntax (<paramref name="orderBy"/> is required when paging).</summary>
        internal string Select(string columns, string from, string where, string orderBy, long? take, long offset)
        {
            var sb = new StringBuilder("SELECT ");
            bool top = LimitStyle == "top";
            if (top && take.HasValue && offset == 0) sb.Append("TOP (").Append(take.Value.ToString(CultureInfo.InvariantCulture)).Append(") ");
            sb.Append(columns).Append(" FROM ").Append(from);
            if (!string.IsNullOrEmpty(where)) sb.Append(" WHERE ").Append(where);
            if (!string.IsNullOrEmpty(orderBy)) sb.Append(" ORDER BY ").Append(orderBy);
            if (top)
            {
                if (offset > 0)
                {
                    sb.Append(" OFFSET ").Append(offset.ToString(CultureInfo.InvariantCulture)).Append(" ROWS");
                    if (take.HasValue) sb.Append(" FETCH NEXT ").Append(take.Value.ToString(CultureInfo.InvariantCulture)).Append(" ROWS ONLY");
                }
            }
            else if (take.HasValue || offset > 0)
            {
                sb.Append(" LIMIT ").Append(take.HasValue ? take.Value.ToString(CultureInfo.InvariantCulture) : UnboundedLimit);
                if (offset > 0) sb.Append(" OFFSET ").Append(offset.ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        /// <summary>
        /// The DataCore type for a native column type, or null when there is none. With
        /// <see cref="TypeAffinity"/>, null means "type it from the stored values" (<paramref name="fromValues"/>).
        /// </summary>
        internal DataType Map(string native, long? precision, out bool json, out bool fromValues)
        {
            json = false;
            fromValues = false;
            var full = (native ?? "").Trim().ToLowerInvariant();
            int paren = full.IndexOf('(');
            if (TypeAffinity) return MapAffinity(full, paren >= 0 ? full.Substring(0, paren).Trim() : full, out json, out fromValues);
            bool unsigned = full.Contains("unsigned");
            var d = (paren >= 0 ? full.Substring(0, paren) : full.Replace(" unsigned", "")).Trim();
            if (IntegerIs64Bit && d.Contains("int") && d != "interval") return DataType.Int64;
            switch (d)
            {
                case "bool": case "boolean": return DataType.Bool;
                case "bit": return Name == "sqlserver" ? DataType.Bool : Name == "mysql" ? DataType.UInt64 : null;
                case "tinyint": return full.StartsWith("tinyint(1)", StringComparison.Ordinal) && Name == "mysql" ? DataType.Bool : DataType.Int32;
                case "smallint": case "int2": case "mediumint": case "year": case "smallserial": return DataType.Int32;
                case "int": case "integer": case "int4": case "serial":
                    return unsigned ? DataType.UInt32 : DataType.Int32;
                case "bigint": case "int8": case "bigserial": return unsigned ? DataType.UInt64 : DataType.Int64;
                case "real": case "float4": return DataType.Float32;
                case "float": return precision.HasValue && precision.Value <= 24 ? DataType.Float32 : DataType.Float64;
                case "double": case "double precision": case "float8": return DataType.Float64;
                case "numeric": case "decimal": case "money": case "smallmoney": case "number": return DataType.Decimal;
                case "char": return Name == "mysql" && full == "char(36)" ? DataType.Uuid : DataType.String;
                case "varchar": case "character varying": case "character": case "nchar": case "nvarchar": case "text": case "ntext":
                case "tinytext": case "mediumtext": case "longtext": case "citext": case "name": case "enum": case "set": case "xml":
                case "clob": case "string": case "bpchar":
                    return DataType.String;
                case "json": case "jsonb": json = true; return DataType.String;
                case "uuid": case "uniqueidentifier": return DataType.Uuid;
                case "date": return DataType.Date;
                case "time": case "time without time zone": return DataType.Time;
                case "timestamp": case "timestamp without time zone": case "timestamp with time zone": case "timestamptz":
                case "datetime": case "datetime2": case "smalldatetime": case "datetimeoffset":
                    return DataType.Timestamp;
                case "interval": return DataType.Duration;
                case "bytea": case "binary": case "varbinary": case "blob": case "tinyblob": case "mediumblob": case "longblob":
                case "image": case "rowversion":
                    return DataType.Binary;
                default: return StrictTypes ? null : DataType.String;
            }
        }

        /// <summary>SQLite: well-known names first, then the affinity rules of §3.1 of the SQLite datatype documentation.</summary>
        private static DataType MapAffinity(string full, string d, out bool json, out bool fromValues)
        {
            json = false;
            fromValues = false;
            switch (d)
            {
                case "bool": case "boolean": case "bit": return DataType.Bool;
                case "date": return DataType.Date;
                case "time": return DataType.Time;
                case "datetime": case "timestamp": case "timestamptz": case "datetime2": return DataType.Timestamp;
                case "uuid": case "guid": case "uniqueidentifier": return DataType.Uuid;
                case "json": case "jsonb": json = true; return DataType.String;
                case "decimal": case "numeric": case "money": return DataType.Decimal;
            }
            if (full.Contains("int")) return DataType.Int64;                                              // rule 1: INTEGER affinity
            if (full.Contains("char") || full.Contains("clob") || full.Contains("text")) return DataType.String;   // rule 2: TEXT
            if (full.Contains("blob")) return DataType.Binary;                                              // rule 3: BLOB
            if (full.Length == 0) { fromValues = true; return null; }                                       // rule 3: no type, anything goes
            if (full.Contains("real") || full.Contains("floa") || full.Contains("doub")) return DataType.Float64;   // rule 4: REAL
            fromValues = true;                                                                              // rule 5: NUMERIC (integer or real)
            return null;
        }
    }

    /// <summary>A write-back found the database row changed (or removed) since it was read: nothing in the request was applied.</summary>
    public sealed class WriteConflictException : DataCoreException
    {
        public WriteConflictException(string dataset, IReadOnlyList<object> key, string reason)
            : base($"'{dataset}' row ({string.Join(", ", key.Select(k => k == null ? "null" : Convert.ToString(k, CultureInfo.InvariantCulture)))}) {reason}; the write was rolled back.")
        {
            Dataset = dataset; Key = key;
        }
        public string Dataset { get; }
        public IReadOnlyList<object> Key { get; }
        public override string Code => "version_conflict";
    }

    /// <summary>A connector that applies several write requests as one unit (all or nothing).</summary>
    public interface ITransactionalWriteConnector
    {
        Task<WriteResult> WriteAllAsync(IReadOnlyList<WriteRequest> requests, CancellationToken ct);
    }

    /// <summary>
    /// Relational databases through ADO.NET (SPEC §6 数据库): SQLite, PostgreSQL, MySQL, SQL Server —
    /// pass the provider's connection factory (e.g. <c>() => new NpgsqlConnection(cs)</c>) and its
    /// dialect. Discovery reads the catalog (columns, primary and foreign keys); filters that keep
    /// DataCore's semantics and limits run in the database; every value is sent as a parameter and
    /// every identifier is quoted. Writes (only when allowed) run in one database transaction per request:
    /// appends, upserts and deletes by primary key, with an optional version column for optimistic
    /// concurrency (property <c>version_field</c>; a numeric column, or a SQL Server rowversion).
    /// Generated, identity, computed and rowversion columns are never written. Cancellation reaches the
    /// driver through <see cref="DbCommand.Cancel"/>; <see cref="ConnectionOptions.Timeout"/> (or property
    /// <c>command_timeout</c>, seconds) becomes <see cref="DbCommand.CommandTimeout"/>.
    /// Timestamps without a time zone are read and written as UTC wall-clock values, whatever the session time zone.
    /// </summary>
    public sealed class SqlConnector : DataConnectorBase, IPushdownConnector, ITransactionalWriteConnector, Platform.IPlatformRequirements
    {
        private readonly Func<DbConnection> _factory;
        private readonly SqlDialect _dialect;
        private readonly Dictionary<string, TableInfo> _tables = new Dictionary<string, TableInfo>(StringComparer.Ordinal);

        private sealed class TableInfo
        {
            public Schema Schema;
            public bool FromCatalog;
            public Dictionary<string, string> Native = new Dictionary<string, string>(StringComparer.Ordinal);
            public Dictionary<string, string> Unsupported = new Dictionary<string, string>(StringComparer.Ordinal);
            public HashSet<string> ReadOnly = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> RowVersion = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> Naive = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> WideDecimal = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> AsText = new HashSet<string>(StringComparer.Ordinal);
            public Dictionary<string, (int Precision, int Scale)> DecimalShape = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        }

        public SqlConnector(Func<DbConnection> connectionFactory, SqlDialect dialect = null)
        {
            _factory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _dialect = dialect ?? SqlDialect.Sqlite;
        }

        public SqlDialect Dialect => _dialect;

        /// <summary>Raised with every command just before it runs (logging, auditing, tests).</summary>
        public event Action<DbCommand> Executing;

        /// <summary>Database drivers open sockets: not in WebGL (reach the database through a gateway there).</summary>
        public IReadOnlyList<string> Requires { get; } = new[] { AroAro.DataCore.Platform.PlatformRequirement.RawSockets };

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor
        {
            Name = "sql:" + _dialect.Name, Description = "SQL database via ADO.NET (" + _dialect.Name + ")",
            Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Write | ConnectorCapabilities.Paging | ConnectorCapabilities.Pushdown | ConnectorCapabilities.Incremental | ConnectorCapabilities.Subscribe,
            Consistency = ConsistencyBoundary.PerRequest, IsRemote = Options["remote"] == "true", Options = OptionList
        };

        /// <summary>The properties this connector reads (<see cref="ConnectorDescriptor.Options"/>).</summary>
        internal static readonly IReadOnlyList<ConnectorOptionDescriptor> OptionList = new[]
        {
            new ConnectorOptionDescriptor("remote", "The database is outside the device (sensitive data checks)", OptionTypes.Boolean, defaultValue: "false"),
            new ConnectorOptionDescriptor("command_timeout", "Command timeout (s) when no connection timeout is set", OptionTypes.Integer),
            new ConnectorOptionDescriptor("page_size", "Rows per page (paged reads)", OptionTypes.Integer),
            new ConnectorOptionDescriptor("cursor_field", "Column whose largest value is the incremental cursor"),
            new ConnectorOptionDescriptor("version_field", "Optimistic-concurrency column (numeric, or SQL Server rowversion)"),
            new ConnectorOptionDescriptor("poll_ms", "Polling interval of live subscriptions (ms)", OptionTypes.Integer, defaultValue: "5000")
        };

        /// <summary>How the <c>sql</c> registry entry is described before code registers a configured connector.</summary>
        internal static ConnectorDescriptor Placeholder() => new ConnectorDescriptor
        {
            Name = "sql", Description = "SQL database via ADO.NET: register a connection factory in code", RequiresCodeRegistration = true,
            Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Write | ConnectorCapabilities.Paging | ConnectorCapabilities.Pushdown | ConnectorCapabilities.Incremental | ConnectorCapabilities.Subscribe,
            Options = OptionList
        };

        private DbConnection Open()
        {
            var c = _factory();
            if (c.State != System.Data.ConnectionState.Open) c.Open();
            if (_dialect.SessionSetup != null)
                using (var cmd = c.CreateCommand()) { cmd.CommandText = _dialect.SessionSetup; cmd.ExecuteNonQuery(); }
            return c;
        }

        private DbCommand Command(DbConnection c, string sql, DbTransaction tx = null)
        {
            var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            if (tx != null) cmd.Transaction = tx;
            if (Options.Timeout.HasValue) cmd.CommandTimeout = Math.Max(1, (int)Math.Ceiling(Options.Timeout.Value.TotalSeconds));
            else if (int.TryParse(Options["command_timeout"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s >= 0) cmd.CommandTimeout = s;
            return cmd;
        }

        private string Param(int i) => _dialect.ParameterPrefix + "p" + i.ToString(CultureInfo.InvariantCulture);

        /// <summary>A NULL that keeps its column type: some drivers otherwise send NULL as text, which binary columns refuse (SQL Server).</summary>
        private sealed class TypedNull
        {
            public TypedNull(DataType type) { Type = type; }
            public DataType Type { get; }
        }

        /// <summary>An instant bound to a column without time zone: its UTC wall-clock time, sent as a plain date-time.</summary>
        private sealed class NaiveTimestamp
        {
            public NaiveTimestamp(DateTimeOffset value) { Value = DateTime.SpecifyKind(value.UtcDateTime, DateTimeKind.Unspecified); }
            public DateTime Value { get; }
        }

        private static DbType? DbTypeOf(DataType t)
        {
            switch (t?.Kind)
            {
                case DataTypeKind.Binary: return DbType.Binary;
                case DataTypeKind.Bool: return DbType.Boolean;
                case DataTypeKind.Int32: return DbType.Int32;
                case DataTypeKind.Int64: return DbType.Int64;
                case DataTypeKind.Float32: return DbType.Single;
                case DataTypeKind.Float64: return DbType.Double;
                case DataTypeKind.Decimal: return DbType.Decimal;
                case DataTypeKind.Date: return DbType.Date;
                case DataTypeKind.Time: return DbType.Time;
                case DataTypeKind.Uuid: return DbType.Guid;
                default: return null;
            }
        }

        private void Bind(DbCommand cmd, string name, object value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            switch (value)
            {
                case TypedNull tn:
                    if (DbTypeOf(tn.Type) is DbType dbt && !(dbt == DbType.Guid && _dialect.UuidAsText)) p.DbType = dbt;
                    p.Value = DBNull.Value;
                    break;
                case NaiveTimestamp nt:
                    p.DbType = DbType.DateTime2;
                    p.Value = nt.Value;
                    break;
                default:
                    var v = ToDb(value);
                    if (value is DcDate) p.DbType = DbType.Date;
                    else if (value is DateTimeOffset && _dialect.TimestampsWithOffset) p.DbType = DbType.DateTimeOffset;
                    else if (value is DcTime) p.DbType = DbType.Time;
                    p.Value = v ?? DBNull.Value;
                    break;
            }
            cmd.Parameters.Add(p);
        }

        /// <summary>Runs a command with cancellation passed to the driver (<see cref="DbCommand.Cancel"/>).</summary>
        private T Run<T>(DbCommand cmd, Func<DbCommand, T> exec, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Executing?.Invoke(cmd);
            var reg = ct.CanBeCanceled ? ct.Register(() => { try { cmd.Cancel(); } catch (Exception) { } }) : default;
            try { return exec(cmd); }
            catch (Exception ex) when (ct.IsCancellationRequested && !(ex is OperationCanceledException))
            {
                throw new OperationCanceledException("The database command was cancelled.", ex, ct);
            }
            finally { reg.Dispose(); }
        }

        /// <summary>A value as the driver takes it; types with no SQL counterpart are refused.</summary>
        private object ToDb(object v)
        {
            switch (v)
            {
                case null: return null;
                case DBNull _: return null;
                case DateTimeOffset dto: return _dialect.TimestampsWithOffset ? (object)dto.ToUniversalTime() : dto.UtcDateTime;
                case DcDate dd: return dd.ToDateTime();
                case DcTime dt: return dt.ToTimeSpan();
                case Guid g: return _dialect.UuidAsText ? (object)g.ToString("D") : g;
                case uint u: return _dialect.SupportsUnsigned ? (object)u : (long)u;
                case ulong ul: return _dialect.SupportsUnsigned ? (object)ul : (decimal)ul;
                case string _: case bool _: case int _: case long _: case short _: case byte _: case double _: case float _: case decimal _: case byte[] _:
                    return v;
                case TimeSpan ts:
                    if (!_dialect.ColumnTypes.ContainsKey(DataTypeKind.Duration))
                        throw new CapabilityNotSupportedException("sql-type:duration", $"{_dialect.Name} has no interval type; store durations as Int64 ticks or seconds.");
                    return ts;
                default:
                    throw new CapabilityNotSupportedException("sql-value", $"this value (list, struct, map, geometry, entity id or other non-scalar) cannot be sent to {_dialect.Name}; convert it to a scalar first.");
            }
        }

        /// <summary>A driver value as a DataCore value of the column's type.</summary>
        private static object FromDb(object v, DataType type)
        {
            if (v == null || v is DBNull) return null;
            switch (type.Kind)
            {
                case DataTypeKind.Timestamp:
                    // Columns without a time zone hold UTC wall-clock values (that is how they are written).
                    if (v is DateTime dt) return new DateTimeOffset(dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc));
                    if (v is DateTimeOffset dto) return dto.ToUniversalTime();
                    if (v is string ts0 && DateTimeOffset.TryParse(ts0, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) return parsed.ToUniversalTime();
                    break;
                case DataTypeKind.Date:
                    if (v is DateTime d) return DcDate.FromDateTime(d);
                    if (v is string ds && DateTime.TryParse(ds, CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd) && pd.TimeOfDay == TimeSpan.Zero) return DcDate.FromDateTime(pd);
                    break;
                case DataTypeKind.Time:
                    if (v is TimeSpan ts && ts.Ticks >= 0 && ts.Ticks < TimeSpan.TicksPerDay) return new DcTime(ts.Ticks);
                    break;
                case DataTypeKind.Uuid:
                    if (v is string s && Guid.TryParse(s, out var g)) return g;
                    if (v is byte[] b && b.Length == 16) return new Guid(b);
                    break;
                case DataTypeKind.String:
                case DataTypeKind.Categorical:
                    if (v is Guid gs) return gs.ToString("D");
                    break;
                case DataTypeKind.Bool:
                    if (v is long || v is int || v is short || v is byte || v is sbyte || v is ulong) return Convert.ToInt64(v, CultureInfo.InvariantCulture) != 0;
                    break;
                case DataTypeKind.Decimal:
                    if (v is string text)
                    {
                        // Wide decimals arrive as text: extra fractional digits round to the nearest decimal; larger magnitudes are refused.
                        try { return decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture); }
                        catch (OverflowException) { throw new DataTypeMismatchException($"{text} is outside the range of a .NET decimal (about ±7.9e28); cast it to double precision or text in a view."); }
                        catch (FormatException) { throw new DataTypeMismatchException($"'{text}' is not a decimal number (NaN and infinities have no decimal value)."); }
                    }
                    break;
            }
            return DataValues.TryNormalize(v, type, out var r, out _) ? r : DataValues.Cast(v, type);
        }

        // ── Discovery ──────────────────────────────────────────────

        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct)
        {
            using (var c = Open())
            using (var cmd = Command(c, _dialect.TablesQuery))
            {
                var list = new List<DatasetDescriptor>();
                Run(cmd, x => { using (var r = x.ExecuteReader()) while (r.Read()) list.Add(new DatasetDescriptor(new DatasetRef(r.GetString(0)))); return 0; }, ct);
                return Task.FromResult((IReadOnlyList<DatasetDescriptor>)list);
            }
        }

        /// <summary>Columns (type, nullability), primary key and foreign keys from the database catalog.</summary>
        public override Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct)
        {
            var info = Catalog(dataset.Path, ct, refresh: true);
            ThrowIfUnsupported(dataset.Path, info, info.Schema.Fields.Select(f => f.Name));
            return Task.FromResult(info.Schema);
        }

        private void ThrowIfUnsupported(string table, TableInfo info, IEnumerable<string> fields)
        {
            foreach (var f in fields)
                if (info.Unsupported.TryGetValue(f, out var native))
                    throw new CapabilityNotSupportedException("sql-type:" + native,
                        $"column '{table}.{f}' has the native type '{native}', which DataCore cannot read faithfully; read other fields, or expose the column through a view that casts it (for example to text).");
        }

        private static bool HasZone(string native)
        {
            var n = (native ?? "").ToLowerInvariant();
            return n.Contains("with time zone") || n.Contains("timestamptz") || n.Contains("datetimeoffset");
        }

        private TableInfo Catalog(string table, CancellationToken ct, bool refresh = false)
        {
            lock (_tables) if (!refresh && _tables.TryGetValue(table, out var cached)) return cached;
            var info = new TableInfo();
            using (var c = Open())
            {
                var b = Schema.Builder();
                var sample = new List<string>();
                if (_dialect.ColumnsQuery != null)
                {
                    using (var cmd = Command(c, _dialect.ColumnsQuery))
                    {
                        Bind(cmd, _dialect.ParameterPrefix + "t", table);
                        Run(cmd, x =>
                        {
                            using (var r = x.ExecuteReader())
                                while (r.Read())
                                {
                                    var name = r.GetString(0);
                                    var native = r.IsDBNull(1) ? "" : Convert.ToString(r.GetValue(1), CultureInfo.InvariantCulture);
                                    bool nullable = r.IsDBNull(2) || !string.Equals(Convert.ToString(r.GetValue(2), CultureInfo.InvariantCulture), "NO", StringComparison.OrdinalIgnoreCase);
                                    long? precision = r.IsDBNull(3) ? (long?)null : Convert.ToInt64(r.GetValue(3), CultureInfo.InvariantCulture);
                                    long? scale = r.IsDBNull(4) ? (long?)null : Convert.ToInt64(r.GetValue(4), CultureInfo.InvariantCulture);
                                    var flags = r.FieldCount > 5 && !r.IsDBNull(5) ? Convert.ToString(r.GetValue(5), CultureInfo.InvariantCulture) : "";
                                    var type = _dialect.Map(native, precision, out bool json, out bool fromValues);
                                    info.Native[name] = native;
                                    if (fromValues) { sample.Add(name); type = DataType.String; }
                                    else if (type == null) { info.Unsupported[name] = native; type = DataType.String; }
                                    if (flags.Contains("readonly")) info.ReadOnly.Add(name);
                                    if (flags.Contains("rowversion")) info.RowVersion.Add(name);
                                    if (type.Kind == DataTypeKind.Timestamp && !HasZone(native)) info.Naive.Add(name);
                                    if (_dialect.TextCast != null && _dialect.ReadAsTextTypes != null && _dialect.ReadAsTextTypes.Contains(native.Trim().ToLowerInvariant())) info.AsText.Add(name);
                                    if (type.Kind == DataTypeKind.Decimal)
                                    {
                                        if (precision.HasValue && scale.HasValue && !_dialect.TypeAffinity) info.DecimalShape[name] = ((int)precision.Value, (int)scale.Value);
                                        if (_dialect.TextCast != null && (!precision.HasValue || precision.Value > 28) && (native.StartsWith("numeric", StringComparison.OrdinalIgnoreCase) || native.StartsWith("decimal", StringComparison.OrdinalIgnoreCase))) info.WideDecimal.Add(name);
                                    }
                                    var f = new Field(name, type, nullable);
                                    if (json) f = f.WithSemanticType("json");
                                    b.Add(f);
                                }
                            return 0;
                        }, ct);
                    }
                }
                info.FromCatalog = info.Native.Count > 0;
                if (!info.FromCatalog)
                {
                    // No catalog rows (a custom dialect, or a name the catalog query does not see): ask the driver.
                    using (var cmd = Command(c, $"SELECT * FROM {_dialect.Quote(table)} WHERE 1=0"))
                        Run(cmd, x => { using (var r = x.ExecuteReader()) for (int i = 0; i < r.FieldCount; i++) b.Add(r.GetName(i), TypeOf(r.GetFieldType(i), r.GetDataTypeName(i))); return 0; }, ct);
                }
                else
                {
                    // SQLite columns without a usable declared type: type them from what they store.
                    foreach (var name in sample)
                    {
                        string storage = null;
                        using (var cmd = Command(c, $"SELECT typeof({_dialect.Quote(name)}) FROM {_dialect.Quote(table)} WHERE {_dialect.Quote(name)} IS NOT NULL LIMIT 1"))
                            storage = Run(cmd, x => x.ExecuteScalar(), ct) as string;
                        var t = storage == "integer" ? DataType.Int64 : storage == "real" ? DataType.Float64 : storage == "blob" ? DataType.Binary : DataType.String;
                        b.Replace(new Field(name, t, b.Build()[name].Nullable));
                    }
                    var built = b.Build();
                    if (_dialect.PrimaryKeyQuery != null)
                    {
                        var pk = new List<string>();
                        using (var cmd = Command(c, _dialect.PrimaryKeyQuery))
                        {
                            Bind(cmd, _dialect.ParameterPrefix + "t", table);
                            Run(cmd, x => { using (var r = x.ExecuteReader()) while (r.Read()) pk.Add(r.GetString(0)); return 0; }, ct);
                        }
                        if (pk.Count > 0 && pk.All(built.Contains))
                        {
                            foreach (var k in pk) b.Replace(built[k].AsNullable(false));
                            b.PrimaryKey(pk.ToArray());
                        }
                    }
                    if (_dialect.ForeignKeysQuery != null)
                    {
                        var fks = new List<(string Name, string Col, string RefTable, string RefCol)>();
                        using (var cmd = Command(c, _dialect.ForeignKeysQuery))
                        {
                            Bind(cmd, _dialect.ParameterPrefix + "t", table);
                            Run(cmd, x =>
                            {
                                using (var r = x.ExecuteReader())
                                    while (r.Read())
                                        fks.Add((Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
                                return 0;
                            }, ct);
                        }
                        foreach (var g in fks.GroupBy(f => f.Name))
                        {
                            var refCols = g.Select(f => f.RefCol).ToList();
                            b.ForeignKey(new ForeignKey(g.Select(f => f.Col).ToList(), g.First().RefTable, refCols.Any(x => x == null) ? null : refCols));
                        }
                    }
                }
                info.Schema = b.Build();
            }
            lock (_tables) _tables[table] = info;
            return info;
        }

        /// <summary>Type from the driver's metadata when the catalog has nothing.</summary>
        private DataType TypeOf(Type t, string declared)
        {
            var mapped = _dialect.Map(declared, null, out _, out _);
            if (mapped != null && !(mapped.Kind == DataTypeKind.String && !_dialect.StrictTypes && t != typeof(string))) return mapped;
            if (t == typeof(long)) return DataType.Int64;
            if (t == typeof(int) || t == typeof(short) || t == typeof(byte) || t == typeof(sbyte)) return DataType.Int32;
            if (t == typeof(double)) return DataType.Float64;
            if (t == typeof(float)) return DataType.Float32;
            if (t == typeof(decimal)) return DataType.Decimal;
            if (t == typeof(bool)) return DataType.Bool;
            if (t == typeof(DateTime) || t == typeof(DateTimeOffset)) return DataType.Timestamp;
            if (t == typeof(byte[])) return DataType.Binary;
            if (t == typeof(Guid)) return DataType.Uuid;
            return DataType.String;
        }

        // ── Pushdown ───────────────────────────────────────────────

        /// <summary>
        /// Whether a predicate can run in the database. String comparisons also depend on the column's
        /// native type, which is checked when the read runs (a declined filter is evaluated by DataCore).
        /// </summary>
        public bool CanFilter(ScalarExpr e) => Translate(e, new List<object>(), null) != null;

        private bool Sendable(object v)
        {
            if (v == null || v is DateTimeOffset) return false;
            if (v is string) return _dialect.CaseSensitiveStrings;
            try { ToDb(v); return true; } catch (CapabilityNotSupportedException) { return false; }
        }

        /// <summary>The column compares strings exactly like DataCore (ordinal, no padding, case-sensitive).</summary>
        private bool StringExact(TableInfo info, string column)
        {
            if (!_dialect.CaseSensitiveStrings) return false;
            if (info == null) return true;
            if (!info.Schema.TryGetField(column, out var f) || f.Type.Kind != DataTypeKind.String && f.Type.Kind != DataTypeKind.Categorical) return false;
            if (_dialect.StringPushdownTypes == null) return true;
            return info.Native.TryGetValue(column, out var native) && _dialect.StringPushdownTypes.Contains(native.Trim().ToLowerInvariant());
        }

        private string StringColumn(string column) => _dialect.StringCollation == null ? _dialect.Quote(column) : $"{_dialect.Quote(column)} COLLATE {_dialect.StringCollation}";

        /// <summary>SQL for a predicate, or null if it cannot be expressed with the same meaning. Values become parameters.</summary>
        private string Translate(ScalarExpr e, List<object> args, TableInfo info)
        {
            string P(object v) { args.Add(v); return Param(args.Count - 1); }
            switch (e)
            {
                case ColumnExpr c when c.Name.IndexOf('.') < 0: return _dialect.Quote(c.Name);
                case LiteralExpr l when Sendable(l.Value): return P(l.Value);
                case UnaryExpr u when u.Operator == UnaryOperator.IsNull || u.Operator == UnaryOperator.IsNotNull:
                    var col = Translate(u.Operand, args, info);
                    return u.Operand is ColumnExpr && col != null ? $"({col} IS {(u.Operator == UnaryOperator.IsNull ? "" : "NOT ")}NULL)" : null;
                case UnaryExpr u when u.Operator == UnaryOperator.Not:
                    var inner = Translate(u.Operand, args, info);
                    return inner == null ? null : $"(NOT {inner})";
                case BinaryExpr b:
                    string op;
                    switch (b.Operator)
                    {
                        case BinaryOperator.Equal: op = "="; break;
                        case BinaryOperator.NotEqual: op = "<>"; break;
                        case BinaryOperator.Less: op = "<"; break;
                        case BinaryOperator.LessOrEqual: op = "<="; break;
                        case BinaryOperator.Greater: op = ">"; break;
                        case BinaryOperator.GreaterOrEqual: op = ">="; break;
                        case BinaryOperator.And: op = "AND"; break;
                        case BinaryOperator.Or: op = "OR"; break;
                        default: return null;
                    }
                    if (op == "AND" || op == "OR")
                    {
                        var la = Translate(b.Left, args, info);
                        var ra = la == null ? null : Translate(b.Right, args, info);
                        return la == null || ra == null ? null : $"({la} {op} {ra})";
                    }
                    // Only column-vs-literal comparisons: no type coercion surprises.
                    var column = b.Left as ColumnExpr ?? b.Right as ColumnExpr;
                    var literal = b.Left as LiteralExpr ?? b.Right as LiteralExpr;
                    if (column == null || literal == null || column.Name.IndexOf('.') >= 0) return null;
                    if (literal.Value is string)
                    {
                        // String ordering follows the database collation, not DataCore's ordinal order: only (in)equality, on exact columns.
                        if (op != "=" && op != "<>" || !StringExact(info, column.Name) || !Sendable(literal.Value)) return null;
                        var cs = StringColumn(column.Name);
                        var ps = P(literal.Value);
                        return b.Left is ColumnExpr ? $"({cs} {op} {ps})" : $"({ps} {op} {cs})";
                    }
                    if (!Sendable(literal.Value)) return null;
                    var lsql = b.Left is ColumnExpr ? _dialect.Quote(column.Name) : P(literal.Value);
                    var rsql = b.Left is ColumnExpr ? P(literal.Value) : _dialect.Quote(column.Name);
                    return $"({lsql} {op} {rsql})";
                case InExpr i when i.ListParameter == null && i.Operand is ColumnExpr ic && ic.Name.IndexOf('.') < 0 && i.Values.Count > 0 && i.Values.All(v => v is LiteralExpr lv && Sendable(lv.Value)):
                    bool strings = i.Values.Any(v => ((LiteralExpr)v).Value is string);
                    if (strings && !StringExact(info, ic.Name)) return null;
                    var operand = strings ? StringColumn(ic.Name) : _dialect.Quote(ic.Name);
                    return $"({operand} {(i.Negated ? "NOT IN" : "IN")} ({string.Join(", ", i.Values.Select(v => P(((LiteralExpr)v).Value)))}))";
                default: return null;
            }
        }

        // ── Reads ──────────────────────────────────────────────────

        public override Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
        {
            var table = request.Dataset.Path;
            var info = Catalog(table, ct);
            var fields = request.Fields ?? (IReadOnlyList<string>)info.Schema.Fields.Select(f => f.Name).ToList();
            ThrowIfUnsupported(table, info, fields);
            int pageSize = int.MaxValue;
            if (Options["page_size"] is string psText && (!int.TryParse(psText, NumberStyles.Integer, CultureInfo.InvariantCulture, out pageSize) || pageSize <= 0))
                throw new ArgumentException($"page_size must be a positive number of rows (was '{psText}').");
            using (var c = Open())
            {
                var args = new List<object>();
                string where = request.Filter != null ? Translate(request.Filter, args, info) : null;
                var clauses = new List<string>();
                if (where != null) clauses.Add(where);
                var cursorField = Options["cursor_field"];
                if (request.Since != null && cursorField != null)
                {
                    clauses.Add($"{_dialect.Quote(cursorField)} > {Param(args.Count)}");
                    // Bind the cursor with the field's type (a text cursor against a number column fails on strict databases).
                    var cfType = info.Schema.Contains(cursorField) ? info.Schema[cursorField].Type : DataType.String;
                    var since = DataValues.Cast(request.Since, cfType);
                    args.Add(since is DateTimeOffset sdto && info.Naive.Contains(cursorField) ? new NaiveTimestamp(sdto) : since);
                }
                bool incremental = request.Since != null;
                bool paging = !incremental && (request.PageToken != null || Options["page_size"] != null);
                long offset = request.PageToken != null ? long.Parse(request.PageToken, CultureInfo.InvariantCulture) : 0;
                // Incremental reads take everything after the cursor: a limit inside equal cursor values would lose rows.
                long take = incremental ? long.MaxValue : Math.Min(request.Limit ?? long.MaxValue, paging ? pageSize : long.MaxValue);
                bool paged = take != long.MaxValue || offset > 0;
                string cols = info.FromCatalog
                    ? string.Join(", ", fields.Select(f => info.WideDecimal.Contains(f) || info.AsText.Contains(f) ? string.Format(CultureInfo.InvariantCulture, _dialect.TextCast, _dialect.Quote(f)) + " AS " + _dialect.Quote(f) : _dialect.Quote(f)))
                    : request.Fields == null ? "*" : string.Join(", ", request.Fields.Select(_dialect.Quote));
                // A total order: the cursor first, then the key (or every selected column), so pages neither skip nor repeat rows.
                var order = new List<string>();
                if (cursorField != null) order.Add(_dialect.Quote(cursorField));
                if (paged || cursorField != null)
                {
                    if (info.Schema.PrimaryKey.Count > 0) order.AddRange(info.Schema.PrimaryKey.Where(k => k != cursorField).Select(_dialect.Quote));
                    else if (info.FromCatalog) order.AddRange(fields.Where(f => f != cursorField).Select(_dialect.Quote));
                    else order.AddRange(Enumerable.Range(1, Math.Max(1, info.Schema.Fields.Count)).Select(i => i.ToString(CultureInfo.InvariantCulture)));
                }
                var sql = _dialect.Select(cols, _dialect.Quote(table), clauses.Count > 0 ? string.Join(" AND ", clauses) : null, order.Count > 0 ? string.Join(", ", order) : null,
                    take != long.MaxValue ? take + 1 : (long?)null, offset);
                var rows = new List<object[]>();
                Schema schema = null;
                using (var cmd = Command(c, sql))
                {
                    for (int i = 0; i < args.Count; i++) Bind(cmd, Param(i), args[i]);
                    Run(cmd, x =>
                    {
                        using (var r = x.ExecuteReader())
                        {
                            schema = ResultSchema(info, r);
                            while (r.Read())
                            {
                                ct.ThrowIfCancellationRequested();
                                var v = new object[r.FieldCount];
                                for (int i = 0; i < v.Length; i++)
                                {
                                    try { v[i] = r.IsDBNull(i) ? null : FromDb(r.GetValue(i), schema.Fields[i].Type); }
                                    catch (Exception ex) when (!(ex is OperationCanceledException))
                                    {
                                        throw new ConnectorException("sql:" + _dialect.Name, null, $"column '{table}.{schema.Fields[i].Name}' ({(info.Native.TryGetValue(schema.Fields[i].Name, out var nt) ? nt : "?")}): {ex.Message}", ex);
                                    }
                                }
                                rows.Add(v);
                            }
                        }
                        return 0;
                    }, ct);
                }
                string next = null;
                if (take != long.MaxValue && rows.Count > take) { rows.RemoveAt(rows.Count - 1); next = (offset + take).ToString(CultureInfo.InvariantCulture); }
                string cursor = request.Since;
                if (cursorField != null && schema.Contains(cursorField))
                {
                    int ci = schema.IndexOf(cursorField);
                    var last = rows.Select(x => x[ci]).Where(x => x != null).LastOrDefault();
                    if (last != null) cursor = DataValues.ToCanonicalString(last);
                }
                return Task.FromResult(new DataResult(schema, rows, paging ? next : null, cursor, filterApplied: where != null || request.Filter == null));
            }
        }

        /// <summary>The catalog schema for the columns the reader returned (keys kept when all their fields are there).</summary>
        private Schema ResultSchema(TableInfo info, DbDataReader r)
        {
            var names = Enumerable.Range(0, r.FieldCount).Select(r.GetName).ToList();
            if (names.SequenceEqual(info.Schema.Fields.Select(f => f.Name))) return info.Schema;
            var b = Schema.Builder();
            for (int i = 0; i < names.Count; i++)
                b.Add(info.Schema.TryGetField(names[i], out var f) ? f : new Field(names[i], TypeOf(r.GetFieldType(i), r.GetDataTypeName(i))));
            if (info.Schema.PrimaryKey.Count > 0 && info.Schema.PrimaryKey.All(names.Contains)) b.PrimaryKey(info.Schema.PrimaryKey.ToArray());
            return b.Build();
        }

        // ── Writes ─────────────────────────────────────────────────

        public override Task<WriteResult> WriteAsync(WriteRequest request, CancellationToken ct) => WriteAllAsync(new[] { request }, ct);

        /// <summary>
        /// Applies the requests in order in one database transaction: if any row fails (a constraint,
        /// a version conflict, a value that does not fit, cancellation), nothing is applied. Appends
        /// insert; upserts update by primary key (inserting when the row is missing); deletes remove by
        /// key; replace empties the table first. With <c>version_field</c> set, an update or delete only
        /// applies when the database row still has the version the row carries (the one that was read),
        /// and numeric versions are incremented; the new versions come back in <see cref="WriteResult.Versions"/>.
        /// </summary>
        public Task<WriteResult> WriteAllAsync(IReadOnlyList<WriteRequest> requests, CancellationToken ct)
        {
            int written = 0;
            var versions = new List<WrittenVersion>();
            using (var c = Open())
            using (var tx = c.BeginTransaction())
            {
                foreach (var request in requests) written += Write(c, tx, request, versions, ct);
                ct.ThrowIfCancellationRequested();
                tx.Commit();
            }
            return Task.FromResult(new WriteResult(written, versions: versions));
        }

        private int Write(DbConnection c, DbTransaction tx, WriteRequest request, List<WrittenVersion> versions, CancellationToken ct)
        {
            var table = request.Dataset.Path;
            var info = Catalog(table, ct);
            var names = request.Schema.Fields.Select(f => f.Name).ToList();
            var versionField = Options["version_field"];
            int vIndex = versionField != null ? names.IndexOf(versionField) : -1;
            bool rowVersion = versionField != null && info.RowVersion.Contains(versionField);
            var writable = names.Where(n => !info.ReadOnly.Contains(n)).ToList();
            string Value(int i, string column)
            {
                var p = Param(i);
                return _dialect.JsonParameterCast != null && info.Native.TryGetValue(column, out var nt) && info.Schema.TryGetField(column, out var f) && f.SemanticType == "json"
                    ? string.Format(CultureInfo.InvariantCulture, _dialect.JsonParameterCast, p, nt) : p;
            }
            IReadOnlyList<string> Key()
            {
                var k = request.Schema.PrimaryKey.Count > 0 ? request.Schema.PrimaryKey : info.Schema.PrimaryKey;
                if (k.Count == 0) throw new CapabilityNotSupportedException("sql-write:" + request.Operation, $"'{table}' has no primary key; updates and deletes need one.");
                return k;
            }
            int Exec(string sql, IReadOnlyList<object> values)
            {
                using (var cmd = Command(c, sql, tx))
                {
                    for (int i = 0; i < values.Count; i++) Bind(cmd, Param(i), values[i]);
                    return Run(cmd, x => x.ExecuteNonQuery(), ct);
                }
            }
            object Scalar(string sql, IReadOnlyList<object> values)
            {
                using (var cmd = Command(c, sql, tx))
                {
                    for (int i = 0; i < values.Count; i++) Bind(cmd, Param(i), values[i]);
                    var v = Run(cmd, x => x.ExecuteScalar(), ct);
                    return v is DBNull ? null : v;
                }
            }
            string KeyWhere(IReadOnlyList<string> key, int first = 0) => string.Join(" AND ", key.Select((k, i) => $"{_dialect.Quote(k)} = {Param(first + i)}"));
            List<object> KeyValues(IReadOnlyList<string> key, object[] row) => key.Select(k => Out(row, names.IndexOf(k))).ToList();
            bool Exists(IReadOnlyList<string> key, object[] row)
                => Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM {_dialect.Quote(table)} WHERE {KeyWhere(key)}", KeyValues(key, row)), CultureInfo.InvariantCulture) > 0;
            // The value as bound for its column: typed NULLs, naive timestamps, decimals checked against the column.
            object Out(object[] row, int i)
            {
                var v = row[i];
                var col = names[i];
                if (v == null) return new TypedNull(request.Schema.Fields[i].Type);
                if (v is DateTimeOffset dto && info.Naive.Contains(col)) return new NaiveTimestamp(dto);
                if (info.DecimalShape.TryGetValue(col, out var shape) && (v is decimal || v is long || v is ulong || v is int || v is uint)) Fits(table, col, Convert.ToDecimal(v, CultureInfo.InvariantCulture), shape, info.Native[col]);
                return v;
            }
            void ReadVersion(IReadOnlyList<string> key, object[] row)
            {
                if (versionField == null || !info.Schema.Contains(versionField) || key.Any(k => info.ReadOnly.Contains(k))) return;
                var v = Scalar($"SELECT {_dialect.Quote(versionField)} FROM {_dialect.Quote(table)} WHERE {KeyWhere(key)}", KeyValues(key, row));
                if (v != null) versions.Add(new WrittenVersion(key.Select(k => row[names.IndexOf(k)]).ToList(), FromDb(v, info.Schema[versionField].Type)));
            }
            int Insert(object[] row)
            {
                var cols = writable.Where(n => !(n == versionField && row[names.IndexOf(n)] == null && info.Schema.Contains(n) && !info.Schema[n].Nullable)).ToList();
                return Exec($"INSERT INTO {_dialect.Quote(table)} ({string.Join(", ", cols.Select(_dialect.Quote))}) VALUES ({string.Join(", ", cols.Select((n, i) => Value(i, n)))})",
                    cols.Select(n => Out(row, names.IndexOf(n))).ToArray());
            }

            int n = 0;
            switch (request.Operation)
            {
                case ChangeOperation.Append:
                {
                    var key = request.Schema.PrimaryKey.Count > 0 ? request.Schema.PrimaryKey : info.Schema.PrimaryKey;
                    foreach (var row in request.Rows) { n += Insert(row); if (key.Count > 0) ReadVersion(key, row); }
                    return n;
                }
                case ChangeOperation.Replace:
                    Exec($"DELETE FROM {_dialect.Quote(table)}", Array.Empty<object>());
                    foreach (var row in request.Rows) n += Insert(row);
                    return n;
                case ChangeOperation.Upsert:
                case ChangeOperation.Patch:
                {
                    var key = Key();
                    var set = writable.Where(x => !key.Contains(x) && x != versionField).ToList();
                    foreach (var row in request.Rows)
                    {
                        var values = new List<object>();
                        var assignments = set.Select(col => { values.Add(Out(row, names.IndexOf(col))); return $"{_dialect.Quote(col)} = {Value(values.Count - 1, col)}"; }).ToList();
                        bool versioned = vIndex >= 0 && row[vIndex] != null;
                        if (versioned && !rowVersion) assignments.Add($"{_dialect.Quote(versionField)} = {_dialect.Quote(versionField)} + 1");
                        var conditions = new List<string> { KeyWhere(key, values.Count) };
                        values.AddRange(KeyValues(key, row));
                        if (versioned) { values.Add(Out(row, vIndex)); conditions.Add($"{_dialect.Quote(versionField)} = {Param(values.Count - 1)}"); }
                        var where = string.Join(" AND ", conditions);
                        int changed = assignments.Count == 0
                            ? (Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM {_dialect.Quote(table)} WHERE {where}", values), CultureInfo.InvariantCulture) > 0 ? 1 : 0)
                            : Exec($"UPDATE {_dialect.Quote(table)} SET {string.Join(", ", assignments)} WHERE {where}", values);
                        if (changed == 0)
                        {
                            bool exists = Exists(key, row);
                            if (versioned)
                                throw new WriteConflictException(table, key.Select(k => row[names.IndexOf(k)]).ToList(),
                                    exists ? $"was changed in the database since it was read (expected {versionField} = {Show(row[vIndex])})" : "was deleted in the database since it was read");
                            // Drivers that report changed rather than matched rows (MySQL UseAffectedRows) say 0 for an unchanged row.
                            if (!exists) Insert(row);
                        }
                        n += 1;
                        ReadVersion(key, row);
                    }
                    return n;
                }
                case ChangeOperation.Delete:
                {
                    var key = Key();
                    foreach (var row in request.Rows)
                    {
                        var values = KeyValues(key, row);
                        var conditions = new List<string> { KeyWhere(key) };
                        bool versioned = vIndex >= 0 && row[vIndex] != null;
                        if (versioned) { values.Add(Out(row, vIndex)); conditions.Add($"{_dialect.Quote(versionField)} = {Param(values.Count - 1)}"); }
                        int removed = Exec($"DELETE FROM {_dialect.Quote(table)} WHERE {string.Join(" AND ", conditions)}", values);
                        if (removed == 0 && versioned && Exists(key, row))
                            throw new WriteConflictException(table, key.Select(k => row[names.IndexOf(k)]).ToList(), $"was changed in the database since it was read (expected {versionField} = {Show(row[vIndex])})");
                        n += removed;
                    }
                    return n;
                }
                default:
                    throw new CapabilityNotSupportedException("sql-write:" + request.Operation, "SQL sources accept appends, upserts, deletes and replace.");
            }
        }

        private static string Show(object v) => v is byte[] b ? "0x" + string.Concat(b.Select(x => x.ToString("X2", CultureInfo.InvariantCulture))) : Convert.ToString(v, CultureInfo.InvariantCulture);

        /// <summary>Refuses a decimal the column would round or reject (DECIMAL(p,s) holds p−s integer and s fractional digits).</summary>
        private static void Fits(string table, string column, decimal value, (int Precision, int Scale) shape, string native)
        {
            var normalized = value / 1.0000000000000000000000000000m;   // drops trailing zeros
            int scale = (decimal.GetBits(normalized)[3] >> 16) & 0xFF;
            var whole = decimal.Truncate(Math.Abs(normalized));
            int digits = whole == 0 ? 0 : whole.ToString(CultureInfo.InvariantCulture).Length;
            if (scale > shape.Scale)
                throw new ConstraintViolationException(table, column, $"{value.ToString(CultureInfo.InvariantCulture)} has {scale} decimal places; the column ({native}) keeps {shape.Scale}, so the database would round it. Round it first or widen the column.");
            if (digits > shape.Precision - shape.Scale)
                throw new ConstraintViolationException(table, column, $"{value.ToString(CultureInfo.InvariantCulture)} has {digits} integer digits; the column ({native}) holds {shape.Precision - shape.Scale}.");
        }

        public override IDataSubscription Subscribe(SubscriptionRequest request)
            => new PollingSubscription(this, Platform, request, TimeSpan.FromMilliseconds(int.TryParse(Options["poll_ms"], out var ms) ? ms : 5000), Options.Retry ?? RetryPolicy.Default);
    }
}
