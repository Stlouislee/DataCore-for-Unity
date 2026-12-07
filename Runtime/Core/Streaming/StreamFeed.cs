using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;

namespace AroAro.DataCore.Streaming
{
    /// <summary>What a stream is fed from: a topic on a message transport (MQTT, WebSocket, …) or any subscribing connector.</summary>
    public sealed class StreamFeedOptions
    {
        /// <summary>Endpoint, transport properties and credential (e.g. <c>endpoint=mqtts://broker</c>, <c>client_id</c>, <see cref="ConnectionOptions.CredentialKey"/>).</summary>
        public ConnectionOptions Connection { get; set; } = new ConnectionOptions();

        /// <summary>The topic to subscribe to; MQTT wildcards <c>+</c> and <c>#</c> allowed.</summary>
        public string Topic { get; set; }

        /// <summary>Where <see cref="StreamFeed.PublishAsync"/> writes (default: <see cref="Topic"/> when it has no wildcards).</summary>
        public string PublishTopic { get; set; }

        /// <summary>Publishing is write-back to an external system: off unless set, and it also needs write-back permission (SPEC §19).</summary>
        public bool AllowPublish { get; set; }

        /// <summary>Connector to use instead of the context's message connector (e.g. one with its own transport).</summary>
        public IDataConnector Connector { get; set; }
    }

    /// <summary>
    /// A stream fed from a live source: each message (a JSON object or array, converted to the stream's
    /// schema) is appended through <see cref="DataStream.TryAppend"/>, so de-duplication, late events,
    /// keys, retention and the <see cref="StreamOptions.Overflow"/> policy apply exactly as for local
    /// events. A message source cannot be slowed down, so under <see cref="OverflowPolicy.Backpressure"/>
    /// a full buffer refuses events (counted in <see cref="Refused"/> and <see cref="StreamStats.Rejected"/>).
    /// Optionally publishes records back (write-back).
    /// </summary>
    public sealed class StreamFeed : IDisposable
    {
        private readonly DataContext _context;
        private readonly IDataConnector _connector;
        private readonly StreamFeedOptions _options;
        private readonly Schema _schema;
        private IDataSubscription _subscription;
        private long _refused, _received;

        internal StreamFeed(DataContext context, DataStream stream, IDataConnector connector, StreamFeedOptions options, Schema schema)
        {
            _context = context; Stream = stream; _connector = connector; _options = options; _schema = schema;
        }

        public DataStream Stream { get; }
        public ConnectionStatus Status => _subscription?.Status ?? new ConnectionStatus(ConnectionState.Disconnected);

        /// <summary>Records received from the source.</summary>
        public long Received => Interlocked.Read(ref _received);

        /// <summary>Records the stream refused (backpressure with a full buffer, or unreadable event times).</summary>
        public long Refused => Interlocked.Read(ref _refused);

        public event Action<ConnectionStatus> StatusChanged;

        internal async Task StartAsync(CancellationToken ct)
        {
            await _connector.ConnectAsync(_options.Connection, ct).ConfigureAwait(false);
            _subscription = _connector.Subscribe(new SubscriptionRequest(new DatasetRef(_options.Topic)));
            _subscription.Changed += OnChanged;
            _subscription.StatusChanged += s => StatusChanged?.Invoke(s);
            _subscription.Start();
        }

        private void OnChanged(ChangeBatch batch)
        {
            if (batch.Operation == ChangeOperation.Delete) return;
            for (int r = 0; r < batch.Rows.Count; r++)
            {
                var row = batch.Rows[r];
                var record = new Dictionary<string, object>(StringComparer.Ordinal);
                for (int i = 0; i < batch.Schema.Fields.Count; i++)
                    if (row[i] != null && Stream.Table.Schema.Contains(batch.Schema.Fields[i].Name)) record[batch.Schema.Fields[i].Name] = row[i];
                Interlocked.Increment(ref _received);
                bool ok;
                try { ok = Stream.TryAppend(record, batch.EventTimes != null && r < batch.EventTimes.Count ? batch.EventTimes[r] : null); }
                catch (ObjectDisposedException) { return; }
                if (!ok) Interlocked.Increment(ref _refused);
            }
        }

        private string PublishTopic
            => _options.PublishTopic ?? (_options.Topic != null && !MqttTopic.IsFilter(_options.Topic) ? _options.Topic
                : throw new InvalidOperationException($"Stream '{Stream.Name}' subscribes to the pattern '{_options.Topic}'; set StreamFeedOptions.PublishTopic to publish."));

        /// <summary>
        /// Publishes records to the source (write-back): only with <see cref="StreamFeedOptions.AllowPublish"/>
        /// and the <c>WriteBack</c> permission on this stream; audited; never inside a transaction. Fields are the
        /// stream's declared fields. Bounded by the connection's <see cref="ConnectionOptions.Timeout"/> (default 30 s).
        /// </summary>
        public Task<WriteResult> PublishAsync(IEnumerable<IDictionary<string, object>> records, CancellationToken ct = default)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));
            if (!_options.AllowPublish) throw new CapabilityNotSupportedException("stream-publish:" + Stream.Name, "stream feeds are read-only unless StreamFeedOptions.AllowPublish is set.");
            _context.Security.Demand(Security.DataAction.WriteBack, "stream", Stream.Name, audit: true);
            if (_context.CurrentTransaction != null)
                throw new InvalidOperationException($"Publishing from stream '{Stream.Name}' cannot join a DataCore transaction: the broker has its own consistency boundary (a message once sent is not rolled back).");
            var topic = PublishTopic;
            var rows = records.Select(rec => _schema.Fields.Select(f => rec.TryGetValue(f.Name, out var v) ? DataValues.Normalize(v, f.Type) : null).ToArray()).ToList();
            return _connector.WriteAsync(new WriteRequest(new DatasetRef(topic), ChangeOperation.Append, _schema, rows), ct);
        }

        public Task<WriteResult> PublishAsync(IDictionary<string, object> record, CancellationToken ct = default) => PublishAsync(new[] { record }, ct);

        public void Dispose()
        {
            _subscription?.Dispose();
            Stream.Detach(this);
        }
    }
}
