using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>
    /// A bidirectional byte stream: a TCP or TLS socket, a WebSocket's binary messages, a browser
    /// WebSocket on WebGL. Transports supply it; protocols such as MQTT run over it without knowing which.
    /// </summary>
    public interface IByteChannel : IDisposable
    {
        /// <summary>Reads at least one byte; 0 means the other side closed the stream.</summary>
        Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct);
        Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct);
    }

    /// <summary>The broker refused the connection for a reason other than credentials (CONNACK 1–3).</summary>
    public sealed class MqttConnectionRefusedException : DataCoreException
    {
        public MqttConnectionRefusedException(MqttConnectReturnCode code)
            : base($"The MQTT broker refused the connection: {code} (CONNACK {(int)code}).") { ReturnCode = code; }
        public MqttConnectReturnCode ReturnCode { get; }
        public override string Code => "connection_refused";
    }

    public sealed class MqttClientOptions
    {
        /// <summary>Client identifier; a persistent session (<see cref="CleanSession"/> false) needs a stable one.</summary>
        public string ClientId { get; set; } = "datacore-" + Guid.NewGuid().ToString("N").Substring(0, 12);

        /// <summary>False keeps the broker-side session (subscriptions, queued QoS 1 messages) across reconnects.</summary>
        public bool CleanSession { get; set; } = true;

        /// <summary>PINGREQ when idle this long; the connection is declared dead when no PINGRESP follows within it. Zero turns it off.</summary>
        public TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(30);

        public string Username { get; set; }
        public string Password { get; set; }

        public string WillTopic { get; set; }
        public byte[] WillPayload { get; set; }
        public int WillQos { get; set; }
        public bool WillRetain { get; set; }

        /// <summary>How long to wait for the broker to open the session (and for SUBACKs).</summary>
        public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>An unacknowledged QoS 1 PUBLISH is sent again (DUP) after this long. Zero: only on reconnect.</summary>
        public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>Reconnect, resubscribe and resend after the connection is lost (not after a refusal of credentials).</summary>
        public bool AutoReconnect { get; set; } = true;
        public RetryPolicy Reconnect { get; set; } = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(250), MaxDelay = TimeSpan.FromSeconds(30) };

        /// <summary>QoS 1 messages kept while waiting for acknowledgement or a connection; more are refused.</summary>
        public int MaxPendingPublishes { get; set; } = 10_000;
    }

    /// <summary>A message received on a subscription.</summary>
    public sealed class MqttMessage
    {
        public MqttMessage(string topic, byte[] payload, int qos, bool retain, bool dup) { Topic = topic; Payload = payload; Qos = qos; Retain = retain; Dup = dup; }
        public string Topic { get; }
        public byte[] Payload { get; }
        public int Qos { get; }
        public bool Retain { get; }
        public bool Dup { get; }
    }

    public sealed class MqttClientStats
    {
        public long Connects;
        public long Reconnects;
        public long Received;
        public long DuplicatesDropped;
        public long Retransmits;
        public long PingsSent;
        public int InFlight;
        public int Subscriptions;
    }

    /// <summary>
    /// An MQTT 3.1.1 client (QoS 0 and 1) over any <see cref="IByteChannel"/>. Keep-alive and
    /// retransmission run on the platform scheduler's timers, never on threads of their own, so it
    /// works on WebGL. After a lost connection it reconnects with backoff, subscribes again when the
    /// broker kept no session, and resends unacknowledged QoS 1 messages with DUP set; received QoS 1
    /// duplicates (DUP with an identifier already delivered) are acknowledged and not delivered twice.
    /// CONNACK 4/5 (bad credentials, not authorized) raises <see cref="AccessDeniedException"/> and is not retried.
    /// </summary>
    public sealed class MqttClient : IDisposable
    {
        private readonly MqttClientOptions _o;
        private readonly Func<CancellationToken, Task<IByteChannel>> _dial;
        private readonly IDataPlatform _platform;
        private readonly object _sync = new object();
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly List<KeyValuePair<string, int>> _subscriptions = new List<KeyValuePair<string, int>>();
        private readonly Dictionary<ushort, Outgoing> _inflight = new Dictionary<ushort, Outgoing>();
        private readonly Dictionary<ushort, TaskCompletionSource<MqttPacket>> _acks = new Dictionary<ushort, TaskCompletionSource<MqttPacket>>();
        private readonly Dictionary<ushort, ulong> _received = new Dictionary<ushort, ulong>();
        private readonly MqttClientStats _stats = new MqttClientStats();
        private IByteChannel _channel;
        private TaskCompletionSource<MqttConnAckPacket> _connAck;
        private IDataTimer _timer;
        private int _generation;
        private bool _connected, _disposed, _pingOutstanding;
        private int _lastSent, _pingSentAt;
        private ushort _nextId;

        private sealed class Outgoing
        {
            public MqttPublishPacket Packet;
            public TaskCompletionSource<bool> Done;
            public int SentAt;
            public bool Sent;
        }

        public MqttClient(MqttClientOptions options, Func<CancellationToken, Task<IByteChannel>> dial, IDataPlatform platform = null)
        {
            _o = options ?? new MqttClientOptions();
            _dial = dial ?? throw new ArgumentNullException(nameof(dial));
            _platform = platform ?? DataPlatform.Current;
        }

        public MqttClientOptions Options => _o;
        public ConnectionStatus Status { get; private set; } = new ConnectionStatus(ConnectionState.Disconnected);
        public bool IsConnected { get { lock (_sync) return _connected; } }

        /// <summary>Whether the broker resumed a stored session at the last connect.</summary>
        public bool SessionPresent { get; private set; }

        public MqttClientStats Stats
        {
            get
            {
                lock (_sync)
                    return new MqttClientStats
                    {
                        Connects = _stats.Connects, Reconnects = _stats.Reconnects, Received = _stats.Received, DuplicatesDropped = _stats.DuplicatesDropped,
                        Retransmits = _stats.Retransmits, PingsSent = _stats.PingsSent, InFlight = _inflight.Count, Subscriptions = _subscriptions.Count
                    };
            }
        }

        /// <summary>Raised for each delivered message (on the thread that read it).</summary>
        public event Action<MqttMessage> MessageReceived;
        public event Action<ConnectionStatus> StatusChanged;

        /// <summary>The client gave up for good: credentials refused, or disposed (null).</summary>
        public event Action<Exception> Stopped;

        private void SetStatus(ConnectionState s, string message = null)
        {
            var st = new ConnectionStatus(s, message);
            Status = st;
            try { StatusChanged?.Invoke(st); } catch (Exception ex) { DataCoreLog.Exception(ex); }
        }

        // ── Connecting ─────────────────────────────────────────────

        /// <summary>Opens the session. Failures throw (credentials: <see cref="AccessDeniedException"/>); later losses reconnect on their own.</summary>
        public async Task ConnectAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();
            SetStatus(ConnectionState.Connecting);
            try { await ConnectOnceAsync(ct).ConfigureAwait(false); }
            catch (Exception ex)
            {
                SetStatus(ex is AccessDeniedException ? ConnectionState.Failed : ConnectionState.Disconnected, Describe(ex));
                throw;
            }
        }

        private static string Describe(Exception ex) => ex is DataCoreException d ? d.Code + ": " + d.Message : ex.Message;

        private async Task ConnectOnceAsync(CancellationToken ct)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token))
            {
                var channel = await WithTimeout(_dial(linked.Token), linked.Token, "connecting").ConfigureAwait(false);
                int gen;
                var ack = new TaskCompletionSource<MqttConnAckPacket>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_sync)
                {
                    if (_disposed) { channel.Dispose(); throw new ObjectDisposedException(nameof(MqttClient)); }
                    gen = ++_generation;
                    _channel = channel;
                    _connAck = ack;
                    _connected = false;
                    _pingOutstanding = false;
                }
                _ = ReadLoop(channel, gen);
                MqttConnAckPacket reply;
                try
                {
                    await Send(channel, new MqttConnectPacket
                    {
                        ClientId = _o.ClientId ?? "", CleanSession = _o.CleanSession, KeepAliveSeconds = (ushort)Math.Min(65535, Math.Max(0, Math.Ceiling(_o.KeepAlive.TotalSeconds))),
                        Username = _o.Username, Password = _o.Password != null ? System.Text.Encoding.UTF8.GetBytes(_o.Password) : null,
                        WillTopic = _o.WillTopic, WillPayload = _o.WillPayload, WillQos = _o.WillQos, WillRetain = _o.WillRetain
                    }, linked.Token).ConfigureAwait(false);
                    reply = await WithTimeout(ack.Task, linked.Token, "waiting for CONNACK").ConfigureAwait(false);
                }
                catch
                {
                    Drop(gen, channel);
                    throw;
                }
                if (reply.ReturnCode != MqttConnectReturnCode.Accepted)
                {
                    Drop(gen, channel);
                    if (reply.ReturnCode == MqttConnectReturnCode.BadUsernameOrPassword || reply.ReturnCode == MqttConnectReturnCode.NotAuthorized)
                        throw new AccessDeniedException($"The MQTT broker refused the credentials: {reply.ReturnCode} (CONNACK {(int)reply.ReturnCode}).");
                    throw new MqttConnectionRefusedException(reply.ReturnCode);
                }
                List<KeyValuePair<string, int>> resubscribe;
                List<Outgoing> resend;
                lock (_sync)
                {
                    if (gen != _generation) throw new System.IO.IOException("MQTT connection lost while opening the session.");
                    _connected = true;
                    SessionPresent = reply.SessionPresent;
                    _stats.Connects++;
                    _lastSent = Environment.TickCount;
                    resubscribe = reply.SessionPresent ? new List<KeyValuePair<string, int>>() : _subscriptions.ToList();
                    resend = _inflight.Values.OrderBy(x => x.SentAt).ToList();
                }
                StartTimer();
                try
                {
                    // The broker kept no session: subscribe again (persistent sessions keep them broker-side).
                    if (resubscribe.Count > 0)
                    {
                        var refused = await SubscribeOnWire(resubscribe, linked.Token).ConfigureAwait(false);
                        if (refused.Count > 0) DataCoreLog.Warning("MQTT: broker refused re-subscription to " + string.Join(", ", refused));
                    }
                    // Unacknowledged QoS 1 messages are sent again, marked as duplicates if they went out before (§4.4).
                    foreach (var o in resend) await Transmit(o, channel, linked.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    // The session opened, so this is a lost connection: the reconnect logic takes over from here.
                    Lost(gen, ex);
                    return;
                }
                lock (_sync) if (gen != _generation) return;   // already lost again; Lost reported it
                SetStatus(ConnectionState.Connected);
            }
        }

        private async Task<T> WithTimeout<T>(Task<T> task, CancellationToken ct, string what)
        {
            if (_o.ConnectTimeout <= TimeSpan.Zero) return await task.ConfigureAwait(false);
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var delay = Async.Delay(_platform, _o.ConnectTimeout, cts.Token);
                var first = await Task.WhenAny(task, delay).ConfigureAwait(false);
                if (first != task)
                {
                    ct.ThrowIfCancellationRequested();
                    ObserveLater(task);
                    throw new TimeoutException($"MQTT: timed out after {_o.ConnectTimeout.TotalSeconds:0.#} s {what}.");
                }
                cts.Cancel();
                return await task.ConfigureAwait(false);
            }
        }

        /// <summary>A task abandoned on timeout: its exception is observed, a channel it still opens is closed.</summary>
        private static void ObserveLater(Task t)
        {
            t.ContinueWith(x =>
            {
                if (x.Status == TaskStatus.RanToCompletion && x is Task<IByteChannel> c) c.Result?.Dispose();
                else _ = x.Exception;
            }, TaskScheduler.Default);
        }

        // ── Reading ────────────────────────────────────────────────

        private async Task ReadLoop(IByteChannel channel, int gen)
        {
            var reader = new MqttPacketReader();
            var buffer = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    int n = await channel.ReadAsync(buffer, 0, buffer.Length, _stop.Token).ConfigureAwait(false);
                    if (n <= 0) throw new System.IO.EndOfStreamException("MQTT: the broker closed the connection.");
                    reader.Feed(buffer, 0, n);
                    while (reader.TryRead(out var packet)) Handle(packet, channel, gen);
                    lock (_sync) if (gen != _generation) return;
                }
            }
            catch (Exception ex)
            {
                Lost(gen, ex);
            }
        }

        private void Handle(MqttPacket packet, IByteChannel channel, int gen)
        {
            switch (packet)
            {
                case MqttConnAckPacket a:
                    TaskCompletionSource<MqttConnAckPacket> ack;
                    lock (_sync) ack = gen == _generation ? _connAck : null;
                    ack?.TrySetResult(a);
                    break;
                case MqttPublishPacket p:
                    // This client subscribes at QoS 0 or 1 only, so a broker never sends QoS 2.
                    if (p.Qos == 2) throw new MqttProtocolException("QoS 2 PUBLISH received; this client subscribes at QoS 0 or 1 only.");
                    bool deliver = true;
                    if (p.Qos == 1)
                    {
                        var fingerprint = Fingerprint(p);
                        lock (_sync)
                        {
                            // A DUP resend of the message last delivered under this identifier (same topic and
                            // payload) is acknowledged again but not delivered twice. Anything else is delivered:
                            // QoS 1 means at least once, so a doubt never drops a message.
                            if (p.Dup && _received.TryGetValue(p.PacketId, out var seen) && seen == fingerprint) { deliver = false; _stats.DuplicatesDropped++; }
                            else _received[p.PacketId] = fingerprint;
                        }
                        _ = SendQuiet(channel, new MqttAckPacket(MqttPacketType.PubAck, p.PacketId), gen);
                    }
                    if (!deliver) break;
                    lock (_sync) _stats.Received++;
                    try { MessageReceived?.Invoke(new MqttMessage(p.Topic, p.Payload, p.Qos, p.Retain, p.Dup)); }
                    catch (Exception ex) { DataCoreLog.Exception(ex); }   // a bad handler must not stop the session
                    break;
                case MqttAckPacket k when k.Type == MqttPacketType.PubAck:
                    Outgoing done;
                    lock (_sync) { if (_inflight.TryGetValue(k.PacketId, out done)) _inflight.Remove(k.PacketId); }
                    done?.Done.TrySetResult(true);
                    break;
                case MqttAckPacket k when k.Type == MqttPacketType.UnsubAck:
                    Complete(k.PacketId, k);
                    break;
                case MqttSubAckPacket s:
                    Complete(s.PacketId, s);
                    break;
                case MqttEmptyPacket e when e.Type == MqttPacketType.PingResp:
                    lock (_sync) _pingOutstanding = false;
                    break;
                default:
                    throw new MqttProtocolException($"unexpected {packet.Type} from the broker.");
            }
        }

        /// <summary>FNV-1a over topic and payload.</summary>
        private static ulong Fingerprint(MqttPublishPacket p)
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in p.Topic) { h ^= c; h *= 1099511628211UL; }
            h ^= 0xFF; h *= 1099511628211UL;
            foreach (byte b in p.Payload) { h ^= b; h *= 1099511628211UL; }
            return h;
        }

        private void Complete(ushort id, MqttPacket p)
        {
            TaskCompletionSource<MqttPacket> t;
            lock (_sync) { if (_acks.TryGetValue(id, out t)) _acks.Remove(id); }
            t?.TrySetResult(p);
        }

        private void Lost(int gen, Exception ex)
        {
            IByteChannel channel;
            List<TaskCompletionSource<MqttPacket>> waiting;
            TaskCompletionSource<MqttConnAckPacket> ack;
            bool wasConnected, reconnect;
            lock (_sync)
            {
                if (gen != _generation) return;
                _generation++;
                channel = _channel; _channel = null;
                wasConnected = _connected;
                _connected = false;
                ack = _connAck; _connAck = null;
                waiting = _acks.Values.ToList(); _acks.Clear();
                // _inflight is kept: unacknowledged QoS 1 messages are resent after reconnecting.
                reconnect = wasConnected && _o.AutoReconnect && !_disposed;
            }
            _timer?.Cancel();
            try { channel?.Dispose(); } catch (Exception) { }
            var error = ex as Exception ?? new System.IO.IOException("MQTT connection lost.");
            ack?.TrySetException(error);
            foreach (var w in waiting) w.TrySetException(new System.IO.IOException("MQTT connection lost before the broker replied.", error));
            if (_disposed) return;
            if (reconnect) { SetStatus(ConnectionState.Reconnecting, ex?.Message); _ = ReconnectLoop(); }
            else if (wasConnected) { SetStatus(ConnectionState.Disconnected, ex?.Message); RaiseStopped(error); }
        }

        private void Drop(int gen, IByteChannel channel)
        {
            lock (_sync) { if (gen == _generation) { _generation++; _channel = null; _connected = false; } }
            try { channel.Dispose(); } catch (Exception) { }
        }

        private async Task ReconnectLoop()
        {
            for (int attempt = 1; !_stop.IsCancellationRequested; attempt++)
            {
                try { await Async.Delay(_platform, _o.Reconnect.Delay(Math.Min(attempt, 12)), _stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                try
                {
                    lock (_sync) _stats.Reconnects++;
                    await ConnectOnceAsync(_stop.Token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is AccessDeniedException || (ex is MqttConnectionRefusedException r && r.ReturnCode != MqttConnectReturnCode.ServerUnavailable))
                {
                    // Refused credentials or identity: retrying would only repeat the refusal.
                    SetStatus(ConnectionState.Failed, Describe(ex));
                    RaiseStopped(ex);
                    return;
                }
                catch (Exception ex)
                {
                    SetStatus(ConnectionState.Reconnecting, ex.Message);
                }
            }
        }

        private void RaiseStopped(Exception ex)
        {
            try { Stopped?.Invoke(ex); } catch (Exception e) { DataCoreLog.Exception(e); }
        }

        // ── Writing ────────────────────────────────────────────────

        private async Task Send(IByteChannel channel, MqttPacket packet, CancellationToken ct)
        {
            var bytes = MqttCodec.Encode(packet);
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await channel.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                lock (_sync) _lastSent = Environment.TickCount;
            }
            finally { _writeLock.Release(); }
        }

        /// <summary>Sends without throwing; a failed write is a lost connection.</summary>
        private async Task SendQuiet(IByteChannel channel, MqttPacket packet, int gen)
        {
            try { await Send(channel, packet, _stop.Token).ConfigureAwait(false); }
            catch (Exception ex) { Lost(gen, ex); }
        }

        private async Task Transmit(Outgoing o, IByteChannel channel, CancellationToken ct)
        {
            MqttPublishPacket p;
            lock (_sync)
            {
                if (o.Sent) { o.Packet.Dup = true; _stats.Retransmits++; }
                o.Sent = true;
                o.SentAt = Environment.TickCount;
                p = o.Packet;
            }
            await Send(channel, p, ct).ConfigureAwait(false);
        }

        private ushort NextId()
        {
            // Called under _sync.
            for (int i = 0; i < 65535; i++)
            {
                _nextId = (ushort)(_nextId == 65535 ? 1 : _nextId + 1);
                if (!_inflight.ContainsKey(_nextId) && !_acks.ContainsKey(_nextId)) return _nextId;
            }
            throw new InvalidOperationException("MQTT: all 65535 packet identifiers are in use.");
        }

        /// <summary>
        /// Publishes a message. QoS 0 needs a connection and is sent once. QoS 1 completes when the broker
        /// acknowledges it; while disconnected it waits and is sent on reconnect.
        /// </summary>
        public async Task PublishAsync(string topic, byte[] payload, int qos = 0, bool retain = false, CancellationToken ct = default)
        {
            ThrowIfDisposed();
            MqttTopic.ValidateName(topic);
            if (qos < 0 || qos > 1) throw new ArgumentOutOfRangeException(nameof(qos), "This client publishes at QoS 0 or 1.");
            var packet = new MqttPublishPacket { Topic = topic, Payload = payload ?? Array.Empty<byte>(), Qos = qos, Retain = retain };
            IByteChannel channel; int gen;
            if (qos == 0)
            {
                lock (_sync) { channel = _connected ? _channel : null; gen = _generation; }
                if (channel == null) throw new System.IO.IOException("MQTT: not connected (QoS 0 messages are not queued).");
                try { await Send(channel, packet, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { Lost(gen, ex); throw; }
                return;
            }
            var o = new Outgoing { Packet = packet, Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
            lock (_sync)
            {
                if (_inflight.Count >= _o.MaxPendingPublishes) throw new InvalidOperationException($"MQTT: {_inflight.Count} QoS 1 messages are already waiting; refusing more.");
                packet.PacketId = NextId();
                _inflight[packet.PacketId] = o;
                channel = _connected ? _channel : null; gen = _generation;
            }
            if (channel != null)
            {
                try { await Transmit(o, channel, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { Lost(gen, ex); }   // kept; resent on reconnect
            }
            using (ct.Register(() => o.Done.TrySetCanceled()))
                await o.Done.Task.ConfigureAwait(false);
        }

        /// <summary>
        /// Subscribes (QoS 0 or 1) and remembers the subscription for reconnects. Throws
        /// <see cref="AccessDeniedException"/> when the broker refuses it (SUBACK 0x80, usually an ACL).
        /// </summary>
        public async Task SubscribeAsync(string filter, int qos = 1, CancellationToken ct = default)
        {
            ThrowIfDisposed();
            MqttTopic.ValidateFilter(filter);
            if (qos < 0 || qos > 1) throw new ArgumentOutOfRangeException(nameof(qos), "This client subscribes at QoS 0 or 1.");
            bool connected;
            lock (_sync)
            {
                _subscriptions.RemoveAll(s => s.Key == filter);
                _subscriptions.Add(new KeyValuePair<string, int>(filter, qos));
                connected = _connected;
            }
            if (!connected) return;   // sent when the session opens
            var refused = await SubscribeOnWire(new[] { new KeyValuePair<string, int>(filter, qos) }, ct).ConfigureAwait(false);
            if (refused.Count > 0) throw new AccessDeniedException($"The MQTT broker refused the subscription to '{filter}'.");
        }

        private async Task<List<string>> SubscribeOnWire(IReadOnlyList<KeyValuePair<string, int>> filters, CancellationToken ct)
        {
            var packet = new MqttSubscribePacket();
            foreach (var f in filters) packet.Filters.Add((f.Key, f.Value));
            var reply = (MqttSubAckPacket)await Request(packet, id => packet.PacketId = id, ct).ConfigureAwait(false);
            var refused = new List<string>();
            for (int i = 0; i < filters.Count; i++)
                if (i >= reply.ReturnCodes.Count || reply.ReturnCodes[i] == MqttSubAckPacket.Failure) refused.Add(filters[i].Key);
            if (refused.Count > 0) lock (_sync) _subscriptions.RemoveAll(s => refused.Contains(s.Key));
            return refused;
        }

        public async Task UnsubscribeAsync(string filter, CancellationToken ct = default)
        {
            ThrowIfDisposed();
            bool connected;
            lock (_sync) { _subscriptions.RemoveAll(s => s.Key == filter); connected = _connected; }
            if (!connected) return;
            var packet = new MqttUnsubscribePacket();
            packet.Filters.Add(filter);
            await Request(packet, id => packet.PacketId = id, ct).ConfigureAwait(false);
        }

        private async Task<MqttPacket> Request(MqttPacket packet, Action<ushort> setId, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<MqttPacket>(TaskCreationOptions.RunContinuationsAsynchronously);
            IByteChannel channel; int gen; ushort id;
            lock (_sync)
            {
                channel = _connected ? _channel : null;
                if (channel == null) throw new System.IO.IOException("MQTT: not connected.");
                gen = _generation;
                id = NextId();
                _acks[id] = tcs;
            }
            setId(id);
            try { await Send(channel, packet, ct).ConfigureAwait(false); }
            catch (Exception ex) when (!(ex is OperationCanceledException)) { Lost(gen, ex); throw; }
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token))
            {
                try { return await WithTimeout(tcs.Task, linked.Token, "waiting for " + (packet.Type == MqttPacketType.Subscribe ? "SUBACK" : "UNSUBACK")).ConfigureAwait(false); }
                finally { lock (_sync) _acks.Remove(id); }
            }
        }

        // ── Timers: keep-alive and retransmission ──────────────────

        private int TickMs
        {
            get
            {
                int t = int.MaxValue;
                if (_o.KeepAlive > TimeSpan.Zero) t = (int)Math.Min(t, _o.KeepAlive.TotalMilliseconds / 2);
                if (_o.RetryInterval > TimeSpan.Zero) t = (int)Math.Min(t, _o.RetryInterval.TotalMilliseconds / 2);
                return t == int.MaxValue ? 0 : Math.Max(20, t);
            }
        }

        private void StartTimer()
        {
            int tick = TickMs;
            if (tick == 0) return;
            lock (_sync) { if (_disposed) return; _timer ??= _platform.Scheduler.CreateTimer(OnTick); }
            _timer.Schedule(tick);
        }

        private void OnTick()
        {
            IByteChannel channel; int gen; bool ping = false, dead = false;
            List<Outgoing> resend = null;
            int now = Environment.TickCount;
            lock (_sync)
            {
                if (_disposed || !_connected) return;
                channel = _channel; gen = _generation;
                int keepAlive = (int)_o.KeepAlive.TotalMilliseconds;
                if (keepAlive > 0)
                {
                    if (_pingOutstanding && unchecked(now - _pingSentAt) >= keepAlive) dead = true;
                    else if (!_pingOutstanding && unchecked(now - _lastSent) >= keepAlive / 2)
                    {
                        ping = true; _pingOutstanding = true; _pingSentAt = now; _stats.PingsSent++;
                    }
                }
                if (!dead && _o.RetryInterval > TimeSpan.Zero)
                {
                    int retry = (int)_o.RetryInterval.TotalMilliseconds;
                    resend = _inflight.Values.Where(o => o.Sent && unchecked(now - o.SentAt) >= retry).ToList();
                }
            }
            if (dead) { Lost(gen, new TimeoutException("MQTT: no PINGRESP within the keep-alive interval; connection presumed dead.")); return; }
            if (ping) _ = SendQuiet(channel, MqttEmptyPacket.PingReq, gen);
            if (resend != null) foreach (var o in resend) _ = TransmitQuiet(o, channel, gen);
            lock (_sync) if (_disposed || !_connected || gen != _generation) return;
            _timer?.Schedule(TickMs);
        }

        private async Task TransmitQuiet(Outgoing o, IByteChannel channel, int gen)
        {
            try { await Transmit(o, channel, _stop.Token).ConfigureAwait(false); }
            catch (Exception ex) { Lost(gen, ex); }
        }

        // ── Closing ────────────────────────────────────────────────

        /// <summary>Sends DISCONNECT (the broker then discards the will) and closes.</summary>
        public async Task DisconnectAsync()
        {
            IByteChannel channel;
            lock (_sync) channel = _connected ? _channel : null;
            if (channel != null)
            {
                try { await Send(channel, MqttEmptyPacket.Disconnect, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { }
            }
            Dispose();
        }

        private void ThrowIfDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(MqttClient)); }

        public void Dispose()
        {
            IByteChannel channel;
            List<Outgoing> pending;
            List<TaskCompletionSource<MqttPacket>> waiting;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _generation++;
                channel = _channel; _channel = null; _connected = false;
                pending = _inflight.Values.ToList(); _inflight.Clear();
                waiting = _acks.Values.ToList(); _acks.Clear();
            }
            _stop.Cancel();
            _timer?.Dispose();
            try { channel?.Dispose(); } catch (Exception) { }
            foreach (var o in pending) o.Done.TrySetCanceled();
            foreach (var w in waiting) w.TrySetCanceled();
            SetStatus(ConnectionState.Disconnected);
            RaiseStopped(null);
        }
    }
}
