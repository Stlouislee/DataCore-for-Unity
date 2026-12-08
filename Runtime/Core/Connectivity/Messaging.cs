using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Compute;
using AroAro.DataCore.Model;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>An open message connection (a WebSocket, an SSE stream, an MQTT session …).</summary>
    public interface IMessageConnection : IDisposable
    {
        /// <summary>Incoming message: topic (or event name / channel) and payload.</summary>
        event Action<string, byte[]> Message;

        /// <summary>The connection ended (null: closed normally).</summary>
        event Action<Exception> Closed;

        Task SubscribeAsync(string topic, CancellationToken ct);
        Task SendAsync(string topic, byte[] payload, CancellationToken ct);
    }

    /// <summary>
    /// A streaming transport (SPEC §20 <c>IDataTransport</c>, §6 Streaming API / IoT): WebSocket and
    /// SSE ship in the runtime assembly; MQTT, OPC UA and others plug in by implementing this.
    /// </summary>
    public interface IDataTransport
    {
        /// <summary>URI schemes it serves, e.g. <c>ws</c>, <c>wss</c>, <c>sse</c>, <c>mqtt</c>, <c>memory</c>.</summary>
        IReadOnlyList<string> Schemes { get; }
        Task<IMessageConnection> ConnectAsync(string endpoint, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
    }

    /// <summary>The transports of a context.</summary>
    public sealed class TransportRegistry
    {
        private readonly DataContext _context;
        private readonly List<IDataTransport> _items = new List<IDataTransport>();
        internal TransportRegistry(DataContext context) { _context = context; Register(InMemoryBroker.Shared); }

        public void Register(IDataTransport transport)
        {
            lock (_items) _items.Insert(0, transport);
            _context.Extensions.Register(new ExtensionDescriptor(ExtensionPoints.Transport, string.Join("/", transport.Schemes) + "#" + Guid.NewGuid().ToString("N").Substring(0, 8), "1.0.0",
                capabilities: transport.Schemes), transport);
        }

        public IReadOnlyList<IDataTransport> All { get { lock (_items) return _items.ToList(); } }

        public IDataTransport For(string endpoint)
        {
            var scheme = endpoint.Split(':')[0].ToLowerInvariant();
            lock (_items) return _items.FirstOrDefault(t => t.Schemes.Contains(scheme))
                ?? throw new CapabilityNotSupportedException("transport:" + scheme, $"no transport for '{scheme}://' is registered.");
        }
    }

    /// <summary>
    /// An in-process publish/subscribe broker (<c>memory://</c>): app, game and simulation events
    /// as a data source (SPEC §6 应用数据), and a stand-in broker for tests.
    /// </summary>
    public sealed class InMemoryBroker : IDataTransport
    {
        public static readonly InMemoryBroker Shared = new InMemoryBroker();
        private readonly List<Connection> _connections = new List<Connection>();

        public IReadOnlyList<string> Schemes { get; } = new[] { "memory" };

        /// <summary>Test hook: the next connection attempts fail.</summary>
        public int FailNextConnects { get; set; }

        public Task<IMessageConnection> ConnectAsync(string endpoint, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            lock (_connections)
            {
                if (FailNextConnects > 0) { FailNextConnects--; throw new System.IO.IOException("broker unreachable"); }
                var c = new Connection(this);
                _connections.Add(c);
                return Task.FromResult<IMessageConnection>(c);
            }
        }

        public void Publish(string topic, string json) => Publish(topic, Encoding.UTF8.GetBytes(json));

        public void Publish(string topic, byte[] payload)
        {
            List<Connection> targets;
            lock (_connections) targets = _connections.Where(c => c.Topics.Any(t => Match(t, topic))).ToList();
            foreach (var c in targets) c.Deliver(topic, payload);
        }

        /// <summary>Drops every connection (to exercise reconnects).</summary>
        public void DisconnectAll()
        {
            List<Connection> all;
            lock (_connections) { all = _connections.ToList(); _connections.Clear(); }
            foreach (var c in all) c.Close(new System.IO.IOException("connection lost"));
        }

        /// <summary>MQTT-style wildcards: <c>+</c> one level, <c>#</c> the rest.</summary>
        internal static bool Match(string pattern, string topic)
        {
            var p = pattern.Split('/'); var t = topic.Split('/');
            for (int i = 0; i < p.Length; i++)
            {
                if (p[i] == "#") return true;
                if (i >= t.Length || (p[i] != "+" && p[i] != t[i])) return false;
            }
            return p.Length == t.Length;
        }

        private sealed class Connection : IMessageConnection
        {
            private readonly InMemoryBroker _broker;
            public readonly List<string> Topics = new List<string>();
            public Connection(InMemoryBroker broker) { _broker = broker; }
            public event Action<string, byte[]> Message;
            public event Action<Exception> Closed;
            public Task SubscribeAsync(string topic, CancellationToken ct) { lock (_broker._connections) Topics.Add(topic); return Task.CompletedTask; }
            public Task SendAsync(string topic, byte[] payload, CancellationToken ct) { _broker.Publish(topic, payload); return Task.CompletedTask; }
            public void Deliver(string topic, byte[] payload) => Message?.Invoke(topic, payload);
            public void Close(Exception e) => Closed?.Invoke(e);
            public void Dispose() { lock (_broker._connections) _broker._connections.Remove(this); }
        }
    }

    /// <summary>
    /// Live JSON messages over any transport (SPEC §6 Streaming API, IoT): each dataset is a topic
    /// (wildcards allowed); each message is one JSON object or an array of them. Reconnects with
    /// backoff and re-subscribes (SPEC §10 断线重连). Properties: <c>endpoint</c> (e.g.
    /// <c>wss://host/feed</c>, <c>mqtt://broker</c>, <c>memory://plant</c>), <c>schema</c> (JSON, optional);
    /// the transport's own properties pass through (see <see cref="MqttTransport"/>), and
    /// <see cref="ConnectionOptions.CredentialKey"/> names the secret in the credential store.
    /// Writing publishes each row as a JSON object to the dataset's topic (no wildcards); a
    /// <see cref="DataSource"/> does so only with <see cref="SourceOptions.AllowWrite"/> and write-back permission.
    /// A refused credential stops the subscription with state Failed and an <c>access_denied</c> message.
    /// </summary>
    public sealed class MessageConnector : DataConnectorBase
    {
        private readonly TransportRegistry _transports;
        public MessageConnector(TransportRegistry transports) { _transports = transports ?? throw new ArgumentNullException(nameof(transports)); }

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor
        {
            Name = "messages", Description = "Live JSON messages over WebSocket, SSE, MQTT or other transports",
            Capabilities = ConnectorCapabilities.Read | ConnectorCapabilities.Subscribe | ConnectorCapabilities.Write, IsRemote = true,
            Consistency = ConsistencyBoundary.PerRecord, Options = OptionList
        };

        /// <summary>
        /// The properties this connector reads, and those it passes to the built-in transports
        /// (<see cref="MqttTransport"/>; <c>subscribe_message</c> for WebSocket transports).
        /// </summary>
        internal static readonly IReadOnlyList<ConnectorOptionDescriptor> OptionList = new[]
        {
            new ConnectorOptionDescriptor("endpoint", "Where to connect, e.g. wss://host/feed, mqtt://broker, memory://plant", required: true),
            new ConnectorOptionDescriptor("schema", "Fixed schema of the messages (JSON); default: inferred", OptionTypes.Json),
            new ConnectorOptionDescriptor("client_id", "MQTT client id; a stable one keeps a persistent session"),
            new ConnectorOptionDescriptor("clean_session", "MQTT: start a new session even with a client id", OptionTypes.Boolean, defaultValue: "false"),
            new ConnectorOptionDescriptor("username", "MQTT user name (the password comes from the credential store)"),
            new ConnectorOptionDescriptor("credential", "MQTT: credential key of the password, when Credential key is not used"),
            new ConnectorOptionDescriptor("keep_alive", "MQTT keep-alive (s)", OptionTypes.Integer, defaultValue: "30"),
            new ConnectorOptionDescriptor("connect_timeout", "MQTT connect timeout (s)", OptionTypes.Integer, defaultValue: "10"),
            new ConnectorOptionDescriptor("retry_interval", "MQTT resend interval for unacknowledged messages (s)", OptionTypes.Integer, defaultValue: "10"),
            new ConnectorOptionDescriptor("qos", "MQTT subscribe QoS", OptionTypes.Choice, false, "1", "0", "1", "2"),
            new ConnectorOptionDescriptor("publish_qos", "MQTT publish QoS", OptionTypes.Choice, false, "1", "0", "1", "2"),
            new ConnectorOptionDescriptor("retain", "MQTT: publish with the retain flag", OptionTypes.Boolean, defaultValue: "false"),
            new ConnectorOptionDescriptor("will_topic", "MQTT last-will topic"),
            new ConnectorOptionDescriptor("will_payload", "MQTT last-will payload"),
            new ConnectorOptionDescriptor("will_qos", "MQTT last-will QoS", OptionTypes.Choice, false, "0", "0", "1", "2"),
            new ConnectorOptionDescriptor("will_retain", "MQTT last-will retain flag", OptionTypes.Boolean, defaultValue: "false"),
            new ConnectorOptionDescriptor("subscribe_message", "WebSocket: text sent after connecting to subscribe")
        };

        /// <summary>Transport properties: the connection properties plus the credential key.</summary>
        internal IReadOnlyDictionary<string, string> Headers
        {
            get
            {
                if (Options.CredentialKey == null) return Options.Properties;
                return new Dictionary<string, string>(Options.Properties, StringComparer.Ordinal) { [MqttTransport.CredentialKeyHeader] = Options.CredentialKey };
            }
        }

        private string Endpoint => Options["endpoint"] ?? throw new ArgumentException("The message connector needs an 'endpoint'.");

        /// <summary>The connection of the newest live subscription (writes reuse it).</summary>
        private IMessageConnection _live;

        /// <summary>Default bound on a write when <see cref="ConnectionOptions.Timeout"/> is not set.</summary>
        public static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Publishes each row as one JSON object to the dataset's topic, in order. Bounded by
        /// <see cref="ConnectionOptions.Timeout"/> (default 30 s): with the broker unreachable it fails with
        /// <see cref="TimeoutException"/> instead of waiting forever.
        /// </summary>
        public override async Task<WriteResult> WriteAsync(WriteRequest request, CancellationToken ct)
        {
            if (request.Operation == ChangeOperation.Delete) throw new CapabilityNotSupportedException("connector-delete:messages", "a message topic has no records to delete.");
            var topic = request.Dataset.Path;
            if (string.IsNullOrEmpty(topic) || MqttTopic.IsFilter(topic)) throw new ArgumentException($"Cannot publish to '{topic}': a write needs one topic, without wildcards.");
            var timeout = Options.Timeout ?? DefaultWriteTimeout;
            using (var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var timer = Async.Delay(Platform, timeout, bounded.Token);
                _ = timer.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) try { bounded.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
                try { return await WriteCore(request, topic, bounded.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && timer.Status == TaskStatus.RanToCompletion)
                {
                    throw new TimeoutException($"Publishing to '{topic}' did not complete within {timeout.TotalSeconds:0.#} s (is the broker reachable?).");
                }
                finally { if (!bounded.IsCancellationRequested) bounded.Cancel(); }
            }
        }

        private async Task<WriteResult> WriteCore(WriteRequest request, string topic, CancellationToken ct)
        {
            var conn = _live;
            bool own = conn == null;
            if (own)
            {
                // A connection just for this write: never under the subscription's client id (the broker
                // would hand that session over and cut the live subscription), and without its will.
                var headers = Headers.Where(h => h.Key != "client_id" && h.Key != "clean_session" && !h.Key.StartsWith("will_", StringComparison.Ordinal))
                    .ToDictionary(h => h.Key, h => h.Value, StringComparer.Ordinal);
                conn = await _transports.For(Endpoint).ConnectAsync(Endpoint, headers, ct).ConfigureAwait(false);
            }
            try
            {
                int written = 0;
                foreach (var row in request.Rows)
                {
                    var o = JsonNode.Object();
                    for (int i = 0; i < request.Schema.Fields.Count; i++)
                        o.Set(request.Schema.Fields[i].Name, DataValues.ToJson(row[i], request.Schema.Fields[i].Type));
                    await conn.SendAsync(topic, Encoding.UTF8.GetBytes(o.ToJson()), ct).ConfigureAwait(false);
                    written++;
                }
                return new WriteResult(written);
            }
            finally { if (own) conn.Dispose(); }
        }

        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct)
            => Task.FromResult((IReadOnlyList<DatasetDescriptor>)Array.Empty<DatasetDescriptor>());

        public override Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct)
            => Task.FromResult(Options["schema"] != null ? Schema.Parse(Options["schema"]) : Schema.Builder().Build());

        /// <summary>A live stream has no stored state to read: the current state is empty until messages arrive.</summary>
        public override async Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
            => new DataResult(await GetSchemaAsync(request.Dataset, ct).ConfigureAwait(false), Array.Empty<object[]>());

        private int _subscriptions;

        /// <summary>
        /// A live subscription. With a fixed <c>client_id</c> only one at a time: two connections under one
        /// MQTT client id would take the session from each other endlessly (use one connector per topic, each with its own id).
        /// </summary>
        public override IDataSubscription Subscribe(SubscriptionRequest request)
        {
            if (Options["client_id"] != null)
            {
                if (Interlocked.Increment(ref _subscriptions) > 1)
                {
                    Interlocked.Decrement(ref _subscriptions);
                    throw new InvalidOperationException($"This message connector already has a live subscription under client_id '{Options["client_id"]}'; two would take the broker session from each other. Use a separate connector with its own client_id.");
                }
                return new MessageSubscription(this, request, () => Interlocked.Decrement(ref _subscriptions));
            }
            return new MessageSubscription(this, request, null);
        }

        private static string Describe(Exception ex) => ex is DataCoreException d ? d.Code + ": " + d.Message : ex.Message;

        internal Schema FixedSchema => Options["schema"] != null ? Schema.Parse(Options["schema"]) : null;

        private sealed class MessageSubscription : IDataSubscription
        {
            private readonly MessageConnector _c;
            private readonly SubscriptionRequest _r;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private IMessageConnection _conn;
            private Schema _schema;

            private Action _released;
            public MessageSubscription(MessageConnector c, SubscriptionRequest r, Action released) { _c = c; _r = r; _schema = c.FixedSchema; _released = released; }
            public event Action<ChangeBatch> Changed;
            public event Action<ConnectionStatus> StatusChanged;
            public ConnectionStatus Status { get; private set; } = new ConnectionStatus(ConnectionState.Disconnected);
            private void Set(ConnectionState s, string m = null) { Status = new ConnectionStatus(s, m); StatusChanged?.Invoke(Status); }

            public void Start() => _ = ConnectLoop(first: true);

            private async Task ConnectLoop(bool first)
            {
                var retry = _c.Options.Retry ?? RetryPolicy.Default;
                for (int attempt = 1; !_stop.IsCancellationRequested; attempt++)
                {
                    Set(first && attempt == 1 ? ConnectionState.Connecting : ConnectionState.Reconnecting);
                    try
                    {
                        var endpoint = _c.Endpoint;
                        var conn = await _c._transports.For(endpoint).ConnectAsync(endpoint, _c.Headers, _stop.Token).ConfigureAwait(false);
                        conn.Message += OnMessage;
                        try { await conn.SubscribeAsync(_r.Dataset.Path, _stop.Token).ConfigureAwait(false); }
                        catch { conn.Dispose(); throw; }
                        var old = Interlocked.Exchange(ref _conn, conn);
                        old?.Dispose();   // never two live connections
                        _c._live = conn;
                        if (conn is IConnectionStatusSource healing)
                            healing.StatusChanged += s => { if (!_stop.IsCancellationRequested && _conn == conn && s.State != ConnectionState.Disconnected) Set(s.State, s.Message); };
                        conn.Closed += e =>
                        {
                            if (_stop.IsCancellationRequested || Interlocked.CompareExchange(ref _conn, null, conn) != conn) return;
                            if (_c._live == conn) _c._live = null;
                            conn.Dispose();
                            if (e != null && MqttClient.IsPermanent(e)) { Set(ConnectionState.Failed, Describe(e)); return; }
                            _ = ConnectLoop(first: false);
                        };
                        Set(ConnectionState.Connected);
                        return;
                    }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                    catch (Exception ex) when (MqttClient.IsPermanent(ex))
                    {
                        // Refused credentials, a missing credential, bad settings: retrying would only repeat the failure.
                        Set(ConnectionState.Failed, Describe(ex));
                        return;
                    }
                    catch (Exception ex)
                    {
                        Set(ConnectionState.Reconnecting, ex.Message);
                        try { await Async.Delay(_c.Platform, retry.Delay(Math.Min(attempt, 10)), _stop.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { return; }
                    }
                }
            }

            private void OnMessage(string topic, byte[] payload)
            {
                // A bad message must never reach the publisher or stop delivery: it is reported and skipped.
                try
                {
                    var n = JsonNode.Parse(Encoding.UTF8.GetString(payload));
                    var objects = n.Kind == JsonKind.Array ? n.Items : new[] { n };
                    var r = Infer.FromObjects(objects.ToList(), new FormatOptions { Schema = _schema });
                    if (_schema == null)
                    {
                        // Undeclared feeds: JSON numbers are float64 (a later 1.5 after a 1 must still fit).
                        var b = Schema.Builder();
                        foreach (var f in r.Schema.Fields) b.Add(f.Type.Equals(DataType.Int64) ? new Field(f.Name, DataType.Float64) : f);
                        _schema = b.Build();
                        r = Infer.FromObjects(objects.ToList(), new FormatOptions { Schema = _schema });
                    }
                    Changed?.Invoke(new ChangeBatch(r.Schema, ChangeOperation.Upsert, r.Rows));
                }
                catch (Exception ex)
                {
                    StatusChanged?.Invoke(new ConnectionStatus(Status.State, "message skipped: " + ex.Message));
                }
            }

            public void Dispose()
            {
                _stop.Cancel();
                var conn = Interlocked.Exchange(ref _conn, null);
                if (conn != null && _c._live == conn) _c._live = null;
                conn?.Dispose();
                Interlocked.Exchange(ref _released, null)?.Invoke();
                Set(ConnectionState.Disconnected);
            }
        }
    }

    /// <summary>
    /// Results of computations — local jobs or remote compute services — as a data source
    /// (SPEC §6 Remote Compute): each dataset is a table output, produced on read by the function.
    /// </summary>
    public sealed class ComputeResultConnector : DataConnectorBase
    {
        private readonly Func<CancellationToken, Task<OperatorResult>> _produce;
        private OperatorResult _last;

        public ComputeResultConnector(Func<CancellationToken, Task<OperatorResult>> produce, bool remote = false)
        {
            _produce = produce ?? throw new ArgumentNullException(nameof(produce));
            Remote = remote;
        }

        /// <summary>A finished job's outputs.</summary>
        public ComputeResultConnector(DataJob job) : this(ct => job.Task) { }

        public bool Remote { get; }

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor
        {
            Name = "compute-results", Description = "Outputs of a computation", Capabilities = ConnectorCapabilities.Read, IsRemote = Remote
        };

        private async Task<OperatorResult> Result(CancellationToken ct) => _last ??= await _produce(ct).ConfigureAwait(false);

        public override async Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct)
            => (await Result(ct).ConfigureAwait(false)).Outputs.Where(o => o.Value.Kind == PortKind.Table)
                .Select(o => new DatasetDescriptor(new DatasetRef(o.Key), "table", o.Value.Table.Count)).ToList();

        public override async Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct) => (await Result(ct).ConfigureAwait(false)).Table(dataset.Path).Schema;

        public override async Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
        {
            var t = (await Result(ct).ConfigureAwait(false)).Table(request.Dataset.Path);
            return new DataResult(t.Schema, request.Limit.HasValue ? t.Rows.Take((int)request.Limit.Value).ToList() : t.Rows);
        }

        /// <summary>Forgets the cached result; the next read computes again.</summary>
        public void Reset() => _last = null;
    }

    /// <summary>In-memory rows as a source (SPEC §6 In-memory: arrays). POCO collections and DataFrames: see the runtime assembly.</summary>
    public sealed class ArrayConnector : DataConnectorBase
    {
        private readonly Dictionary<string, (Schema Schema, Func<IReadOnlyList<object[]>> Rows)> _tables = new Dictionary<string, (Schema, Func<IReadOnlyList<object[]>>)>(StringComparer.Ordinal);

        /// <summary>Adds a dataset whose rows are read from <paramref name="rows"/> each time (live arrays stay current).</summary>
        public ArrayConnector Add(string name, Schema schema, Func<IReadOnlyList<object[]>> rows) { _tables[name] = (schema, rows); return this; }
        public ArrayConnector Add(string name, Schema schema, IReadOnlyList<object[]> rows) => Add(name, schema, () => rows);

        public override ConnectorDescriptor Describe() => new ConnectorDescriptor { Name = "arrays", Description = "In-memory arrays", Capabilities = ConnectorCapabilities.Read };

        public override Task<IReadOnlyList<DatasetDescriptor>> DiscoverAsync(CancellationToken ct)
            => Task.FromResult((IReadOnlyList<DatasetDescriptor>)_tables.Keys.Select(k => new DatasetDescriptor(new DatasetRef(k))).ToList());

        private (Schema Schema, Func<IReadOnlyList<object[]>> Rows) Get(DatasetRef d)
            => _tables.TryGetValue(d.Path, out var t) ? t : throw new ResourceNotFoundException("array dataset", d.Path);

        public override Task<Schema> GetSchemaAsync(DatasetRef dataset, CancellationToken ct) => Task.FromResult(Get(dataset).Schema);

        public override Task<DataResult> ReadAsync(ReadRequest request, CancellationToken ct)
        {
            var (schema, rows) = Get(request.Dataset);
            var data = rows().Select(r => schema.Fields.Select((f, i) => DataValues.Normalize(r[i], f.Type)).ToArray());
            return Task.FromResult(new DataResult(schema, (request.Limit.HasValue ? data.Take((int)request.Limit.Value) : data).ToList()));
        }
    }
}
