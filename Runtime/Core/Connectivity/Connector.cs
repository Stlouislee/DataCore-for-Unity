using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>What a connector can do (SPEC §6: DataCore calls by capability, not by assumption).</summary>
    [Flags]
    public enum ConnectorCapabilities
    {
        None = 0,
        Read = 1,
        Write = 2,
        /// <summary>Reads come in pages (<see cref="ReadRequest.PageToken"/>).</summary>
        Paging = 4,
        /// <summary>Filters and limits run at the source (<see cref="ReadRequest.Filter"/>).</summary>
        Pushdown = 8,
        /// <summary>Live changes (<see cref="IDataConnector.Subscribe"/>).</summary>
        Subscribe = 16,
        /// <summary>Incremental reads from a cursor (<see cref="ReadRequest.Since"/>).</summary>
        Incremental = 32,
        /// <summary>Whole query plans run at the source (a remote execution engine).</summary>
        QueryExecution = 64
    }

    /// <summary>The consistency a connector guarantees for writes (SPEC §12.2: no simulated global ACID).</summary>
    public enum ConsistencyBoundary
    {
        /// <summary>Each write request is applied completely or not at all.</summary>
        PerRequest,
        /// <summary>Records of one request may be applied partly; <see cref="WriteResult"/> says which.</summary>
        PerRecord,
        /// <summary>Writes become visible eventually.</summary>
        Eventual
    }

    /// <summary>
    /// One connection property a connector reads (<see cref="ConnectionOptions.Properties"/>): what editors
    /// build forms from and what validation checks keys against (SPEC §16 Connection Manager).
    /// </summary>
    public sealed class ConnectorOptionDescriptor
    {
        public ConnectorOptionDescriptor() { }
        public ConnectorOptionDescriptor(string key, string description, string type = OptionTypes.String, bool required = false, string defaultValue = null, params string[] choices)
        {
            Key = key; Description = description; Type = type; Required = required; Default = defaultValue; Choices = choices ?? Array.Empty<string>();
        }

        public string Key { get; set; }

        /// <summary>One of <see cref="OptionTypes"/>.</summary>
        public string Type { get; set; } = OptionTypes.String;
        public string Description { get; set; }

        /// <summary>The value used when the property is not set (null: none).</summary>
        public string Default { get; set; }
        public bool Required { get; set; }

        /// <summary>
        /// The value is itself a secret: editors mask it and it is never saved in projects or definitions.
        /// Built-in connectors have none (they name a credential with <see cref="ConnectionOptions.CredentialKey"/> instead).
        /// </summary>
        public bool Secret { get; set; }

        /// <summary>Allowed values for <see cref="OptionTypes.Choice"/>.</summary>
        public IReadOnlyList<string> Choices { get; set; } = Array.Empty<string>();

        public JsonNode ToJson() => JsonNode.Object().Set("key", Key).Set("type", Type).SetIf("description", Description).SetIf("default", Default)
            .Set("required", Required).Set("secret", Secret).Set("choices", JsonNode.Array((Choices ?? Array.Empty<string>()).Select(JsonNode.From)));
    }

    /// <summary>Value types of <see cref="ConnectorOptionDescriptor.Type"/>.</summary>
    public static class OptionTypes
    {
        public const string String = "string";
        public const string Integer = "integer";
        public const string Boolean = "boolean";
        /// <summary>One of <see cref="ConnectorOptionDescriptor.Choices"/>.</summary>
        public const string Choice = "choice";
        /// <summary>A JSON document (e.g. a schema).</summary>
        public const string Json = "json";
    }

    public sealed class ConnectorDescriptor
    {
        public string Name { get; set; }
        public string Version { get; set; } = "1.0.0";
        public string Description { get; set; }
        public ConnectorCapabilities Capabilities { get; set; } = ConnectorCapabilities.Read;
        public ConsistencyBoundary Consistency { get; set; } = ConsistencyBoundary.PerRequest;

        /// <summary>True when data leaves or comes from outside the device (network, cloud).</summary>
        public bool IsRemote { get; set; }

        /// <summary>Platforms it runs on (<c>any</c>, <c>desktop</c>, <c>webgl</c> …); others reach the backend through a gateway.</summary>
        public IReadOnlyList<string> Platforms { get; set; } = new[] { "any" };

        /// <summary>The connection properties the connector reads (empty: none, or not described).</summary>
        public IReadOnlyList<ConnectorOptionDescriptor> Options { get; set; } = Array.Empty<ConnectorOptionDescriptor>();

        /// <summary>
        /// True when the registered factory cannot build the connector by itself (e.g. <c>sql</c> needs a
        /// connection factory): register a configured one in code with <see cref="ConnectorRegistry.Register(string, Func{IDataConnector}, ConnectorDescriptor)"/>.
        /// </summary>
        public bool RequiresCodeRegistration { get; set; }

        public bool Can(ConnectorCapabilities c) => (Capabilities & c) == c;

        public JsonNode ToJson() => JsonNode.Object().Set("name", Name).Set("version", Version).SetIf("description", Description)
            .Set("capabilities", JsonNode.Array(Enum.GetValues(typeof(ConnectorCapabilities)).Cast<ConnectorCapabilities>()
                .Where(c => c != ConnectorCapabilities.None && Can(c)).Select(c => JsonNode.From(c.ToString().ToLowerInvariant()))))
            .Set("consistency", Consistency.ToString()).Set("remote", IsRemote).Set("platforms", JsonNode.Array(Platforms.Select(JsonNode.From)))
            .Set("options", JsonNode.Array((Options ?? Array.Empty<ConnectorOptionDescriptor>()).Select(o => o.ToJson())))
            .Set("requires_code_registration", RequiresCodeRegistration);
    }

    /// <summary>Connection settings. Secrets are never put here: name a credential (<see cref="CredentialKey"/>) kept in the platform's <c>ICredentialStore</c>.</summary>
    public sealed class ConnectionOptions
    {
        public Dictionary<string, string> Properties { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public string CredentialKey { get; set; }
        public TimeSpan? Timeout { get; set; }
        public RetryPolicy Retry { get; set; } = RetryPolicy.Default;

        public string this[string key] { get => Properties.TryGetValue(key, out var v) ? v : null; set => Properties[key] = value; }
    }

    /// <summary>Exponential backoff for transient failures and reconnects (SPEC §6 HTTP 重试, §10 断线重连).</summary>
    public sealed class RetryPolicy
    {
        public static RetryPolicy Default => new RetryPolicy();
        public static RetryPolicy None => new RetryPolicy { MaxAttempts = 1 };
        public int MaxAttempts { get; set; } = 4;
        public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMilliseconds(200);
        public double Multiplier { get; set; } = 2;
        public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(30);
        public TimeSpan Delay(int attempt) => TimeSpan.FromMilliseconds(Math.Min(MaxDelay.TotalMilliseconds, InitialDelay.TotalMilliseconds * Math.Pow(Multiplier, Math.Max(0, attempt - 1))));
    }

    public enum ConnectionState
    {
        Disconnected, Connecting, Connected, Reconnecting, Failed,
        /// <summary>The source is unreachable and a source is serving its persistent cache or fallback snapshot (<see cref="SourceOptions.Fallback"/>); <see cref="ConnectionStatus.DataTime"/> says how old the data is.</summary>
        ServingFallback
    }

    public sealed class ConnectionStatus
    {
        public ConnectionStatus(ConnectionState state, string message = null) { State = state; Message = message; }
        public ConnectionStatus(ConnectionState state, string message, DateTimeOffset? dataTime) : this(state, message) { DataTime = dataTime; }
        public ConnectionState State { get; }
        public string Message { get; }

        /// <summary>When the data being served was fetched from the source, if known (set by sources; <c>null</c> from connectors).</summary>
        public DateTimeOffset? DataTime { get; }
        public static readonly ConnectionStatus Connected = new ConnectionStatus(ConnectionState.Connected);
    }

    /// <summary>A dataset at a source: its name there, and an optional path (file, table, endpoint).</summary>
    public sealed class DatasetRef
    {
        public DatasetRef(string name, string path = null) { Name = name; Path = path ?? name; }
        public string Name { get; }
        public string Path { get; }
        public override string ToString() => Name;
    }

    public sealed class DatasetDescriptor
    {
        public DatasetDescriptor(DatasetRef dataset, string kind = "table", long? estimatedRows = null, string description = null)
        {
            Dataset = dataset; Kind = kind; EstimatedRows = estimatedRows; Description = description;
        }
        public DatasetRef Dataset { get; }
        public string Kind { get; }
        public long? EstimatedRows { get; }
        public string Description { get; }
    }

    public sealed class ReadRequest
    {
        public ReadRequest(DatasetRef dataset) { Dataset = dataset; }
        public DatasetRef Dataset { get; }

        /// <summary>Fields wanted (null: all).</summary>
        public IReadOnlyList<string> Fields { get; set; }

        /// <summary>A filter the connector may evaluate (only when it declared <see cref="ConnectorCapabilities.Pushdown"/> and accepted it).</summary>
        public ScalarExpr Filter { get; set; }
        public long? Limit { get; set; }

        /// <summary>Continuation from a previous page (<see cref="DataResult.NextPageToken"/>).</summary>
        public string PageToken { get; set; }

        /// <summary>Incremental read: only changes after this cursor (<see cref="DataResult.Cursor"/>).</summary>
        public string Since { get; set; }

        /// <summary>A whole plan to run at the source (connectors with <see cref="ConnectorCapabilities.QueryExecution"/>).</summary>
        public PlanNode Plan { get; set; }
    }

    /// <summary>A page of rows.</summary>
    public sealed class DataResult
    {
        private IReadOnlyList<object[]> _rows;

        public DataResult(Schema schema, IReadOnlyList<object[]> rows, string nextPageToken = null, string cursor = null, bool filterApplied = false)
        {
            Schema = schema; _rows = rows; NextPageToken = nextPageToken; Cursor = cursor; FilterApplied = filterApplied;
        }

        private DataResult(Schema schema, IReadOnlyList<Plan.ColumnBatch> batches, string nextPageToken, string cursor, bool filterApplied)
        {
            Schema = schema; Batches = batches; NextPageToken = nextPageToken; Cursor = cursor; FilterApplied = filterApplied;
        }

        /// <summary>A result in columns (rows are built only if someone asks for <see cref="Rows"/>).</summary>
        public static DataResult FromBatches(Schema schema, IReadOnlyList<Plan.ColumnBatch> batches, string nextPageToken = null, string cursor = null, bool filterApplied = false)
            => new DataResult(schema, batches ?? throw new ArgumentNullException(nameof(batches)), nextPageToken, cursor, filterApplied);

        public Schema Schema { get; }
        public IReadOnlyList<object[]> Rows => _rows ??= Batches?.SelectMany(b => b.ToRows()).ToList();

        /// <summary>The result in columns, when the connector read it that way; otherwise null.</summary>
        public IReadOnlyList<Plan.ColumnBatch> Batches { get; }

        /// <summary>Set when more pages follow.</summary>
        public string NextPageToken { get; }

        /// <summary>Position to read changes from next time (incremental reads).</summary>
        public string Cursor { get; }

        /// <summary>True when the connector applied <see cref="ReadRequest.Filter"/> (otherwise DataCore filters).</summary>
        public bool FilterApplied { get; }
    }

    public sealed class SubscriptionRequest
    {
        public SubscriptionRequest(DatasetRef dataset) { Dataset = dataset; }
        public DatasetRef Dataset { get; }

        /// <summary>Resume after this cursor (reconnects continue where they stopped).</summary>
        public string Since { get; set; }
    }

    /// <summary>One incoming change: rows with an operation and event times (SPEC §10).</summary>
    public sealed class ChangeBatch
    {
        public ChangeBatch(Schema schema, ChangeOperation operation, IReadOnlyList<object[]> rows, IReadOnlyList<DateTimeOffset?> eventTimes = null, string cursor = null)
        {
            Schema = schema; Operation = operation; Rows = rows; EventTimes = eventTimes; Cursor = cursor;
        }
        public Schema Schema { get; }
        public ChangeOperation Operation { get; }
        public IReadOnlyList<object[]> Rows { get; }
        public IReadOnlyList<DateTimeOffset?> EventTimes { get; }
        public string Cursor { get; }
    }

    /// <summary>A live subscription. Changes and status arrive on any thread; dispose to stop.</summary>
    public interface IDataSubscription : IDisposable
    {
        event Action<ChangeBatch> Changed;
        event Action<ConnectionStatus> StatusChanged;
        ConnectionStatus Status { get; }
        void Start();
    }

    public sealed class WriteRequest
    {
        public WriteRequest(DatasetRef dataset, ChangeOperation operation, Schema schema, IReadOnlyList<object[]> rows)
        {
            Dataset = dataset; Operation = operation; Schema = schema; Rows = rows;
        }
        public DatasetRef Dataset { get; }
        public ChangeOperation Operation { get; }
        public Schema Schema { get; }
        public IReadOnlyList<object[]> Rows { get; }
    }

    public sealed class WriteResult
    {
        public WriteResult(int written, IReadOnlyList<int> failedRows = null, string message = null, IReadOnlyList<WrittenVersion> versions = null)
        {
            Written = written; FailedRows = failedRows ?? Array.Empty<int>(); Message = message; Versions = versions ?? Array.Empty<WrittenVersion>();
        }
        public int Written { get; }

        /// <summary>The version each written row has now at the source (connectors with a version field), so the local copy can follow.</summary>
        public IReadOnlyList<WrittenVersion> Versions { get; }

        /// <summary>Rows not applied (only for <see cref="ConsistencyBoundary.PerRecord"/> connectors).</summary>
        public IReadOnlyList<int> FailedRows { get; }
        public string Message { get; }
    }

    /// <summary>A row's key and the version it has at the source after a write.</summary>
    public sealed class WrittenVersion
    {
        public WrittenVersion(IReadOnlyList<object> key, object version) { Key = key; Version = version; }
        public IReadOnlyList<object> Key { get; }
        public object Version { get; }
    }

    /// <summary>
    /// A data connector (SPEC §6, §20 <c>IDataConnector</c>). Connectors declare capabilities;
    /// calls they do not support throw <see cref="CapabilityNotSupportedException"/>.
    /// </summary>
    public interface IDataConnector
    {
        ConnectorDescriptor Describe();
        Task<ConnectionStatus> ConnectAsync(ConnectionOptions options, CancellationToken ct);
        Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct);
        Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct);
        Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct);
        IDataSubscription Subscribe(SubscriptionRequest request);
        Task<WriteResult> WriteAsync(WriteRequest request, CancellationToken ct);
    }

    /// <summary>Base with defaults: unsupported operations refuse clearly.</summary>
    public abstract class DataConnectorBase : IDataConnector
    {
        protected ConnectionOptions Options { get; private set; } = new ConnectionOptions();
        protected Platform.IDataPlatform Platform { get; private set; }

        public abstract ConnectorDescriptor Describe();

        /// <summary>Called by DataCore when the connector joins a context.</summary>
        internal void Attach(Platform.IDataPlatform platform) => Platform = platform;

        public virtual Task<ConnectionStatus> ConnectAsync(ConnectionOptions options, CancellationToken ct)
        {
            Options = options ?? new ConnectionOptions();
            return Task.FromResult(ConnectionStatus.Connected);
        }

        public abstract Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct);
        public abstract Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct);

        public virtual Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
            => throw new CapabilityNotSupportedException("connector-read:" + Describe().Name, "this connector cannot read.");

        public virtual IDataSubscription Subscribe(SubscriptionRequest request)
            => throw new CapabilityNotSupportedException("connector-subscribe:" + Describe().Name, "this connector has no live changes.");

        public virtual Task<WriteResult> WriteAsync(WriteRequest request, CancellationToken ct)
            => throw new CapabilityNotSupportedException("connector-write:" + Describe().Name, "this connector is read-only.");

        /// <summary>The secret named by <see cref="ConnectionOptions.CredentialKey"/>, from the platform credential store.</summary>
        protected string Secret()
        {
            if (Options.CredentialKey == null) return null;
            var store = Platform?.Credentials ?? throw new CapabilityNotSupportedException("credential-store", "no credential store is installed on this platform.");
            return store.TryGet(Options.CredentialKey, out var s) ? s : throw new ResourceNotFoundException("credential", Options.CredentialKey);
        }
    }

    /// <summary>The connectors of a context (SPEC §6 Connector Registry); third parties register theirs here.</summary>
    public sealed class ConnectorRegistry
    {
        private readonly DataContext _context;
        private readonly Dictionary<string, Func<IDataConnector>> _factories = new Dictionary<string, Func<IDataConnector>>(StringComparer.Ordinal);
        private readonly Dictionary<string, ConnectorDescriptor> _descriptors = new Dictionary<string, ConnectorDescriptor>(StringComparer.Ordinal);

        internal ConnectorRegistry(DataContext context)
        {
            _context = context;
            Register("file", () => new FileConnector());
            Register("http", () => new HttpConnector());
            Register("gateway", () => new GatewayConnector());
            Register("sql", () => throw new InvalidOperationException(SqlNeedsCode), SqlConnector.Placeholder());
            Register("messages", () => new MessageConnector(context.Transports));
            Register("arrays", () => new ArrayConnector());
            _builtIn = new HashSet<string>(_factories.Keys, StringComparer.Ordinal);
        }

        private readonly HashSet<string> _builtIn;

        internal const string SqlNeedsCode = "The SQL connector needs a connection factory: register one in code, e.g. context.Connectors.Register(\"sql\", () => new SqlConnector(factory, SqlDialect.PostgreSql)).";

        /// <summary>Registers a connector type by name (replacing one of the same name); each source gets its own instance.</summary>
        public void Register(string name, Func<IDataConnector> factory) => Register(name, factory, null);

        /// <summary>
        /// Registers a connector type by name with its description (used by <see cref="Describe"/> without
        /// building an instance, e.g. when the factory needs configuration first).
        /// </summary>
        public void Register(string name, Func<IDataConnector> factory, ConnectorDescriptor descriptor)
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            if (_builtIn != null && _builtIn.Contains(name))
            {
                // Replacing a built-in type changes what every later source of that name gets; sources already registered keep their connector.
                var message = $"connector type '{name}' (built in) replaced by a registration in code; sources registered before keep the previous connector.";
                _context.Diagnostics.Record("connectors", message, name);
                if (name != "sql") Platform.DataCoreLog.Warning("[DataCore] " + message);   // 'sql' is meant to be replaced (it needs a connection factory)
            }
            lock (_factories)
            {
                _factories[name] = factory;
                if (descriptor != null) _descriptors[name] = descriptor; else _descriptors.Remove(name);
            }
            _context.Extensions.Unregister(ExtensionPoints.Connector, name);   // a later registration replaces an earlier one (e.g. sql with its connection factory)
            _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Connector, name, "1.0.0", "Connector type " + name), factory);
        }

        public IReadOnlyList<string> Names { get { lock (_factories) return _factories.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(); } }

        public bool Contains(string name) { lock (_factories) return name != null && _factories.ContainsKey(name); }

        public IDataConnector Create(string name)
        {
            Func<IDataConnector> f;
            lock (_factories) if (!_factories.TryGetValue(name, out f)) throw new ResourceNotFoundException("connector", name);
            return f();
        }

        /// <summary>
        /// What a registered connector type is and which options it reads (for forms and validation). A type
        /// whose factory cannot build a connector on its own is described with <see cref="ConnectorDescriptor.RequiresCodeRegistration"/>.
        /// </summary>
        public ConnectorDescriptor Describe(string name)
        {
            lock (_factories)
            {
                if (_descriptors.TryGetValue(name ?? "", out var d)) return d;
                if (!_factories.ContainsKey(name ?? "")) throw new ResourceNotFoundException("connector", name);
            }
            try { return Create(name).Describe(); }
            catch (InvalidOperationException ex)
            {
                return new ConnectorDescriptor { Name = name, Description = ex.Message, RequiresCodeRegistration = true, Capabilities = ConnectorCapabilities.None };
            }
        }
    }
}
