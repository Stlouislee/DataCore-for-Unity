using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore.Connectivity;

namespace DataCore.Tests.Connectivity;

/// <summary>An in-memory duplex byte pipe: what one end writes, the other reads.</summary>
internal sealed class PipeEnd : IByteChannel
{
    private readonly BlockingBytes _in, _out;
    private readonly Action _close;
    /// <summary>When it returns true, writes never complete (a stalled network).</summary>
    public Func<bool> Stall = () => false;
    public PipeEnd(BlockingBytes @in, BlockingBytes @out, Action close) { _in = @in; _out = @out; _close = close; }
    public Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _in.ReadAsync(buffer, offset, count, ct);
    public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        if (Stall()) return new TaskCompletionSource<bool>().Task;
        if (!_out.Write(buffer, offset, count)) throw new System.IO.IOException("pipe closed");
        return Task.CompletedTask;
    }
    public void Dispose() => _close();

    public static (PipeEnd A, PipeEnd B) Create()
    {
        var ab = new BlockingBytes(); var ba = new BlockingBytes();
        void Close() { ab.Close(); ba.Close(); }
        return (new PipeEnd(ba, ab, Close), new PipeEnd(ab, ba, Close));
    }
}

internal sealed class BlockingBytes
{
    private readonly Queue<byte[]> _chunks = new();
    private readonly SemaphoreSlim _available = new(0);
    private byte[] _current; private int _pos;
    private bool _closed;

    public bool Write(byte[] b, int o, int n)
    {
        lock (_chunks)
        {
            if (_closed) return false;
            _chunks.Enqueue(b.Skip(o).Take(n).ToArray());
        }
        _available.Release();
        return true;
    }

    public void Close()
    {
        lock (_chunks) { if (_closed) return; _closed = true; }
        _available.Release();
    }

    public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        while (true)
        {
            if (_current != null && _pos < _current.Length)
            {
                int n = Math.Min(count, _current.Length - _pos);
                Buffer.BlockCopy(_current, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            await _available.WaitAsync(ct).ConfigureAwait(false);
            lock (_chunks)
            {
                if (_chunks.Count > 0) { _current = _chunks.Dequeue(); _pos = 0; continue; }
                if (_closed) { _available.Release(); return 0; }
            }
        }
    }
}

/// <summary>
/// A small MQTT 3.1.1 broker for tests (QoS 0/1, persistent sessions, wildcards) with fault hooks:
/// dropping connections, ignoring pings, withholding acknowledgements, resending duplicates.
/// </summary>
internal sealed class FakeMqttBroker
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Session> _sessions = new();
    private readonly List<Link> _links = new();

    public Dictionary<string, string> Users { get; } = new();
    /// <summary>Filters starting with this are refused (SUBACK 0x80), as an ACL would.</summary>
    public string ForbiddenPrefix { get; set; } = "forbidden";
    /// <summary>Connection attempts fail (the broker is down).</summary>
    public volatile bool RefuseDials;
    /// <summary>Client writes stall (never complete).</summary>
    public volatile bool StallWrites;
    public bool IgnorePings { get; set; }
    /// <summary>Client QoS 1 publishes to swallow without PUBACK (counts down).</summary>
    public int WithholdPubAcks;
    public ConcurrentQueue<MqttPacket> FromClients { get; } = new();
    public int Connects;
    public int PingsReceived;
    public ConcurrentQueue<MqttConnectPacket> ConnectPackets { get; } = new();

    public Task<IByteChannel> Dial(CancellationToken ct)
    {
        if (RefuseDials) return Task.FromException<IByteChannel>(new System.IO.IOException("broker unreachable"));
        var (client, server) = PipeEnd.Create();
        client.Stall = () => StallWrites;
        var link = new Link { Channel = server };
        lock (_sync) _links.Add(link);
        _ = Serve(link);
        return Task.FromResult<IByteChannel>(client);
    }

    public IReadOnlyList<string> SessionFilters(string clientId) { lock (_sync) return _sessions.TryGetValue(clientId, out var s) ? s.Filters.Keys.ToList() : new List<string>(); }

    /// <summary>The live connections stop sending anything (a half-dead network); new ones behave.</summary>
    public void SilenceAll() { lock (_sync) foreach (var l in _links) l.Silent = true; }

    public int SubscriptionCount(string clientId) { lock (_sync) return _sessions.TryGetValue(clientId, out var s) ? s.Filters.Count : 0; }

    /// <summary>Drops every live connection (as a network failure would).</summary>
    public void DropAll()
    {
        List<Link> all;
        lock (_sync) { all = _links.ToList(); _links.Clear(); }
        foreach (var l in all) l.Channel.Dispose();
    }

    public void Publish(string topic, string payload, int qos = 1) => Route(new MqttPublishPacket { Topic = topic, Payload = Encoding.UTF8.GetBytes(payload), Qos = qos });

    /// <summary>Sends a packet as is to a client's live connection (for duplicate tests).</summary>
    public void SendRaw(string clientId, MqttPacket p)
    {
        Link l;
        lock (_sync) l = _links.FirstOrDefault(x => x.ClientId == clientId);
        l?.Send(p);
    }

    private void Route(MqttPublishPacket p)
    {
        List<Session> targets;
        lock (_sync) targets = _sessions.Values.Where(s => s.Filters.Keys.Any(f => MqttTopic.Matches(f, p.Topic))).ToList();
        foreach (var s in targets)
        {
            int qos = Math.Min(p.Qos, s.Filters.Where(f => MqttTopic.Matches(f.Key, p.Topic)).Max(f => f.Value));
            var copy = new MqttPublishPacket { Topic = p.Topic, Payload = p.Payload, Qos = qos };
            Link link;
            lock (_sync)
            {
                if (qos == 1) { copy.PacketId = s.NextId(); s.Unacked[copy.PacketId] = copy; }
                link = s.Link;
            }
            if (link != null) link.Send(copy);
        }
    }

    private async Task Serve(Link link)
    {
        var reader = new MqttPacketReader();
        var buf = new byte[4096];
        try
        {
            while (true)
            {
                int n = await link.Channel.ReadAsync(buf, 0, buf.Length, CancellationToken.None);
                if (n == 0) break;
                reader.Feed(buf, 0, n);
                while (reader.TryRead(out var p)) Handle(link, p);
            }
        }
        catch (Exception) { }
        finally
        {
            lock (_sync)
            {
                _links.Remove(link);
                if (link.Session != null && link.Session.Link == link) link.Session.Link = null;
                if (link.Session != null && link.Session.Clean && _sessions.TryGetValue(link.ClientId, out var mine) && mine == link.Session) _sessions.Remove(link.ClientId);
            }
            link.Channel.Dispose();
        }
    }

    private void Handle(Link link, MqttPacket p)
    {
        FromClients.Enqueue(p);
        switch (p)
        {
            case MqttConnectPacket c:
                ConnectPackets.Enqueue(c);
                Interlocked.Increment(ref Connects);
                if (Users.Count > 0 && (c.Username == null || !Users.TryGetValue(c.Username, out var pw) || c.Password == null || Encoding.UTF8.GetString(c.Password) != pw))
                {
                    link.Send(new MqttConnAckPacket { ReturnCode = MqttConnectReturnCode.BadUsernameOrPassword });
                    link.Channel.Dispose();
                    return;
                }
                bool present;
                List<MqttPublishPacket> resend;
                lock (_sync)
                {
                    link.ClientId = c.ClientId;
                    present = !c.CleanSession && _sessions.ContainsKey(c.ClientId);
                    if (!present) _sessions[c.ClientId] = new Session { Clean = c.CleanSession };
                    var s = _sessions[c.ClientId];
                    s.Clean = c.CleanSession;
                    s.Link = link; link.Session = s;
                    resend = s.Unacked.Values.ToList();
                }
                link.Send(new MqttConnAckPacket { SessionPresent = present });
                foreach (var r in resend) { r.Dup = true; link.Send(r); }
                break;
            case MqttSubscribePacket s:
                lock (_sync) foreach (var (f, q) in s.Filters) link.Session.Filters[f] = Math.Min(q, 1);
                var ack = new MqttSubAckPacket { PacketId = s.PacketId };
                foreach (var (f, q) in s.Filters) ack.ReturnCodes.Add(f.StartsWith(ForbiddenPrefix, StringComparison.Ordinal) ? MqttSubAckPacket.Failure : (byte)Math.Min(q, 1));
                lock (_sync) foreach (var (f, _) in s.Filters) if (f.StartsWith(ForbiddenPrefix, StringComparison.Ordinal)) link.Session.Filters.Remove(f);
                link.Send(ack);
                break;
            case MqttUnsubscribePacket u:
                lock (_sync) foreach (var f in u.Filters) link.Session.Filters.Remove(f);
                link.Send(new MqttAckPacket(MqttPacketType.UnsubAck, u.PacketId));
                break;
            case MqttPublishPacket pub:
                if (pub.Qos == 1)
                {
                    if (Interlocked.Decrement(ref WithholdPubAcks) >= 0) return;
                    link.Send(new MqttAckPacket(MqttPacketType.PubAck, pub.PacketId));
                }
                Route(pub);
                break;
            case MqttAckPacket a when a.Type == MqttPacketType.PubAck:
                lock (_sync) link.Session?.Unacked.Remove(a.PacketId);
                break;
            case MqttEmptyPacket e when e.Type == MqttPacketType.PingReq:
                Interlocked.Increment(ref PingsReceived);
                if (!IgnorePings) link.Send(MqttEmptyPacket.PingResp);
                break;
            case MqttEmptyPacket e when e.Type == MqttPacketType.Disconnect:
                link.Channel.Dispose();
                break;
        }
    }

    private sealed class Session
    {
        public bool Clean;
        public Link Link;
        public readonly Dictionary<string, int> Filters = new();
        public readonly Dictionary<ushort, MqttPublishPacket> Unacked = new();
        private ushort _id;
        public ushort NextId() { _id = (ushort)(_id % 65535 + 1); return _id; }
    }

    private sealed class Link
    {
        public IByteChannel Channel;
        public string ClientId;
        public Session Session;
        public volatile bool Silent;
        public void Send(MqttPacket p)
        {
            if (Silent) return;
            var b = MqttCodec.Encode(p);
            try { Channel.WriteAsync(b, 0, b.Length, CancellationToken.None).GetAwaiter().GetResult(); } catch (Exception) { }
        }
    }
}
