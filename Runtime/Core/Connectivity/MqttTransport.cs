using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>Where an MQTT connection goes: host, port, TLS, and a WebSocket path when carried over WebSocket.</summary>
    public sealed class MqttEndpoint
    {
        public string Scheme { get; private set; }
        public string Host { get; private set; }
        public int Port { get; private set; }
        public bool Tls { get; private set; }
        public bool WebSocket { get; private set; }

        /// <summary>For WebSocket endpoints: the URL to open (<c>ws://host:port/path</c>).</summary>
        public string WebSocketUrl { get; private set; }

        /// <summary>
        /// <c>mqtt://host[:1883]</c>, <c>mqtts://host[:8883]</c>, <c>mqtt+ws://host[:80]/path</c>,
        /// <c>mqtt+wss://host[:443]/path</c> (path defaults to <c>/mqtt</c>).
        /// </summary>
        public static MqttEndpoint Parse(string endpoint)
        {
            if (string.IsNullOrEmpty(endpoint)) throw new ArgumentException("An MQTT endpoint is required.");
            int sep = endpoint.IndexOf("://", StringComparison.Ordinal);
            if (sep <= 0) throw new ArgumentException($"'{endpoint}' is not an MQTT URL (mqtt://, mqtts://, mqtt+ws://, mqtt+wss://).");
            var scheme = endpoint.Substring(0, sep).ToLowerInvariant();
            var rest = endpoint.Substring(sep + 3);
            int slash = rest.IndexOf('/');
            var authority = slash < 0 ? rest : rest.Substring(0, slash);
            var path = slash < 0 ? "" : rest.Substring(slash);
            if (authority.IndexOf('@') >= 0) throw new ArgumentException("Put MQTT credentials in the credential store, not in the URL.");
            var e = new MqttEndpoint { Scheme = scheme };
            switch (scheme)
            {
                case "mqtt": case "tcp": e.Port = 1883; break;
                case "mqtts": case "ssl": e.Port = 8883; e.Tls = true; break;
                case "mqtt+ws": e.Port = 80; e.WebSocket = true; break;
                case "mqtt+wss": e.Port = 443; e.WebSocket = true; e.Tls = true; break;
                default: throw new ArgumentException($"'{scheme}://' is not an MQTT scheme.");
            }
            string host = authority;
            if (authority.StartsWith("[", StringComparison.Ordinal))
            {
                int close = authority.IndexOf(']');
                host = authority.Substring(1, close - 1);
                if (close + 1 < authority.Length && authority[close + 1] == ':') e.Port = int.Parse(authority.Substring(close + 2), CultureInfo.InvariantCulture);
            }
            else
            {
                int colon = authority.LastIndexOf(':');
                if (colon >= 0) { host = authority.Substring(0, colon); e.Port = int.Parse(authority.Substring(colon + 1), CultureInfo.InvariantCulture); }
            }
            if (string.IsNullOrEmpty(host)) throw new ArgumentException($"'{endpoint}' has no host.");
            e.Host = host;
            if (e.WebSocket)
            {
                var h = host.IndexOf(':') >= 0 ? "[" + host + "]" : host;
                e.WebSocketUrl = (e.Tls ? "wss://" : "ws://") + h + ":" + e.Port.ToString(CultureInfo.InvariantCulture) + (path.Length == 0 ? "/mqtt" : path);
            }
            return e;
        }
    }

    /// <summary>
    /// MQTT as a message transport (SPEC §6 IoT, §20 <c>IDataTransport</c>): the protocol is
    /// <see cref="MqttClient"/>; the bytes go through a dialer the host supplies — TCP/TLS and
    /// WebSocket in the runtime assembly, the browser's WebSocket on WebGL. Connection properties:
    /// <c>client_id</c> (a stable id makes the session persistent unless <c>clean_session=true</c>),
    /// <c>username</c>, the password from the credential store (<see cref="ConnectionOptions.CredentialKey"/>
    /// or property <c>credential</c>), <c>keep_alive</c> (s), <c>qos</c> (subscribe, default 1),
    /// <c>publish_qos</c> (default 1), <c>retain</c>, <c>will_topic</c>, <c>will_payload</c>,
    /// <c>will_qos</c>, <c>will_retain</c>, <c>connect_timeout</c> (s), <c>retry_interval</c> (s).
    /// </summary>
    public sealed class MqttTransport : IDataTransport, IPlatformRequirements
    {
        private readonly IDataPlatform _platform;
        private readonly Func<MqttEndpoint, IReadOnlyDictionary<string, string>, CancellationToken, Task<IByteChannel>> _dial;

        /// <summary>Header name under which <see cref="MessageConnector"/> passes <see cref="ConnectionOptions.CredentialKey"/>.</summary>
        public const string CredentialKeyHeader = "credential_key";

        public MqttTransport(IDataPlatform platform, Func<MqttEndpoint, IReadOnlyDictionary<string, string>, CancellationToken, Task<IByteChannel>> dial,
            IReadOnlyList<string> schemes = null, IReadOnlyList<string> requires = null)
        {
            _platform = platform ?? DataPlatform.Current;
            _dial = dial ?? throw new ArgumentNullException(nameof(dial));
            Schemes = schemes ?? new[] { "mqtt", "mqtts", "mqtt+ws", "mqtt+wss" };
            Requires = requires ?? Array.Empty<string>();
        }

        public IReadOnlyList<string> Schemes { get; }
        public IReadOnlyList<string> Requires { get; }

        /// <summary>Client options from connection properties (secrets from the platform credential store).</summary>
        public MqttClientOptions OptionsFrom(IReadOnlyDictionary<string, string> p)
        {
            p = p ?? new Dictionary<string, string>();
            string Get(string k) => p.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v) ? v : null;
            double Num(string k, double d) => Get(k) is string s ? double.Parse(s, CultureInfo.InvariantCulture) : d;
            bool Flag(string k, bool d) => Get(k) is string s ? s == "true" || s == "1" : d;
            var o = new MqttClientOptions();
            if (Get("client_id") is string id) { o.ClientId = id; o.CleanSession = Flag("clean_session", false); }
            else o.CleanSession = true;   // a random id cannot resume a session
            o.KeepAlive = TimeSpan.FromSeconds(Num("keep_alive", 30));
            o.ConnectTimeout = TimeSpan.FromSeconds(Num("connect_timeout", 10));
            o.RetryInterval = TimeSpan.FromSeconds(Num("retry_interval", 10));
            o.Username = Get("username");
            var key = Get(CredentialKeyHeader) ?? Get("credential");
            if (key != null)
            {
                var store = _platform.Credentials ?? throw new CapabilityNotSupportedException("credential-store", "no credential store is installed on this platform.");
                o.Password = store.TryGet(key, out var secret) ? secret : throw new ResourceNotFoundException("credential", key);
                if (o.Username == null) throw new ArgumentException("MQTT 3.1.1 sends a password only with a user name: set the 'username' property.");
            }
            o.WillTopic = Get("will_topic");
            if (o.WillTopic != null)
            {
                o.WillPayload = Encoding.UTF8.GetBytes(Get("will_payload") ?? "");
                o.WillQos = (int)Num("will_qos", 0);
                o.WillRetain = Flag("will_retain", false);
            }
            return o;
        }

        /// <summary>A client for this endpoint, not yet connected (for applications using MQTT directly).</summary>
        public MqttClient CreateClient(string endpoint, IReadOnlyDictionary<string, string> properties = null)
        {
            var ep = MqttEndpoint.Parse(endpoint);
            return new MqttClient(OptionsFrom(properties), ct => _dial(ep, properties ?? new Dictionary<string, string>(), ct), _platform);
        }

        public async Task<IMessageConnection> ConnectAsync(string endpoint, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            var client = CreateClient(endpoint, headers);
            string Get(string k) => headers != null && headers.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v) ? v : null;
            int qos = Get("qos") is string q ? int.Parse(q, CultureInfo.InvariantCulture) : 1;
            int publishQos = Get("publish_qos") is string pq ? int.Parse(pq, CultureInfo.InvariantCulture) : 1;
            bool retain = Get("retain") == "true";
            var c = new Connection(client, qos, publishQos, retain);
            try { await client.ConnectAsync(ct).ConfigureAwait(false); }
            catch { client.Dispose(); throw; }
            return c;
        }

        /// <summary>An MQTT session as a message connection; drops are healed inside (reconnect, resubscribe, resend).</summary>
        private sealed class Connection : IMessageConnection, IConnectionStatusSource
        {
            private readonly MqttClient _client;
            private readonly int _qos, _publishQos;
            private readonly bool _retain;

            public Connection(MqttClient client, int qos, int publishQos, bool retain)
            {
                _client = client; _qos = qos; _publishQos = publishQos; _retain = retain;
                client.MessageReceived += m => Message?.Invoke(m.Topic, m.Payload);
                client.StatusChanged += s => StatusChanged?.Invoke(s);
                client.Stopped += e => { if (e != null) Closed?.Invoke(e); };
                // A subscription refused after a reconnect ends this connection's purpose: report it as access_denied.
                client.SubscriptionRefused += (filter, denied) => Closed?.Invoke(denied);
            }

            public event Action<string, byte[]> Message;
            public event Action<Exception> Closed;
            public event Action<ConnectionStatus> StatusChanged;

            public Task SubscribeAsync(string topic, CancellationToken ct) => _client.SubscribeAsync(topic, _qos, ct);
            public Task SendAsync(string topic, byte[] payload, CancellationToken ct) => _client.PublishAsync(topic, payload, _publishQos, _retain, ct);

            public void Dispose() => _ = _client.DisconnectAsync();
        }
    }

    /// <summary>
    /// A message connection that heals itself (reconnects inside) and reports its state, so a
    /// subscription can show Reconnecting/Connected without tearing the connection down.
    /// </summary>
    public interface IConnectionStatusSource
    {
        event Action<ConnectionStatus> StatusChanged;
    }
}
