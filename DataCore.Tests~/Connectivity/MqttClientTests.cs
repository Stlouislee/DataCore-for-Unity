using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Streaming;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>
/// CHECKLIST 9C-02 and 9C-04 without a network: the MQTT client against an in-memory broker with
/// fault hooks (keep-alive, reconnect and resubscribe, QoS 1 resend and de-duplication, credentials
/// from the credential store, access_denied), and topics feeding a DataStream.
/// </summary>
public class MqttClientTests : IDisposable
{
    private readonly FakeMqttBroker _broker = new();
    private readonly InMemoryCredentialStore _secrets = new();
    private readonly DataContext _ctx;
    private readonly List<IDisposable> _cleanup = new();

    public MqttClientTests()
    {
        _ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(credentials: _secrets) });
        _ctx.Transports.Register(new MqttTransport(_ctx.Platform, (ep, p, ct) => _broker.Dial(ct)));
    }

    public void Dispose()
    {
        foreach (var d in _cleanup) d.Dispose();
        _ctx.Dispose();
    }

    private static bool Wait(Func<bool> c, int ms = 5000) => SpinWait.SpinUntil(c, ms);

    private MqttClient Client(MqttClientOptions o = null)
    {
        var c = new MqttClient(o ?? new MqttClientOptions(), _broker.Dial, _ctx.Platform);
        _cleanup.Add(c);
        return c;
    }

    private static MqttClientOptions Fast(string id = null, bool clean = true) => new()
    {
        ClientId = id ?? "c-" + Guid.NewGuid().ToString("N").Substring(0, 6), CleanSession = clean,
        Reconnect = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(20), MaxDelay = TimeSpan.FromMilliseconds(100) },
        ConnectTimeout = TimeSpan.FromSeconds(3)
    };

    [Fact]
    public async Task Subscribes_With_Wildcards_And_Receives()
    {
        var c = Client(Fast());
        var got = new ConcurrentQueue<string>();
        c.MessageReceived += m => got.Enqueue(m.Topic + "=" + Encoding.UTF8.GetString(m.Payload));
        await c.ConnectAsync();
        await c.SubscribeAsync("plant/+/temp", 1);
        await c.SubscribeAsync("alarms/#", 0);
        _broker.Publish("plant/m1/temp", "1");
        _broker.Publish("plant/m1/pressure", "2");   // not subscribed
        _broker.Publish("alarms", "3");               // '#' includes the parent level
        _broker.Publish("alarms/a/b", "4");
        Assert.True(Wait(() => got.Count == 3));
        Assert.Equal(new[] { "plant/m1/temp=1", "alarms=3", "alarms/a/b=4" }, got.ToArray());
        await c.UnsubscribeAsync("alarms/#");
        _broker.Publish("alarms/x", "5");
        _broker.Publish("plant/m2/temp", "6");
        Assert.True(Wait(() => got.Count == 4));
        Assert.Equal("plant/m2/temp=6", got.Last());
    }

    [Fact]
    public async Task Keep_Alive_Pings_And_A_Silent_Broker_Means_Reconnect()
    {
        var o = Fast(); o.KeepAlive = TimeSpan.FromMilliseconds(200);
        var c = Client(o);
        await c.ConnectAsync();
        Assert.True(Wait(() => _broker.PingsReceived >= 2));
        Assert.True(c.Stats.PingsSent >= 2);
        // The broker stops answering: no PINGRESP within the keep-alive → the connection is presumed dead and reopened.
        _broker.IgnorePings = true;
        int before = _broker.Connects;
        Assert.True(Wait(() => _broker.Connects > before));
        _broker.IgnorePings = false;
        Assert.True(Wait(() => c.IsConnected));
    }

    [Fact]
    public async Task Reconnects_And_Resubscribes_When_The_Broker_Kept_No_Session()
    {
        var c = Client(Fast(clean: true));
        var states = new ConcurrentQueue<ConnectionState>();
        c.StatusChanged += s => states.Enqueue(s.State);
        var got = new ConcurrentQueue<string>();
        c.MessageReceived += m => got.Enqueue(Encoding.UTF8.GetString(m.Payload));
        await c.ConnectAsync();
        await c.SubscribeAsync("t/#");
        _broker.DropAll();
        Assert.True(Wait(() => c.IsConnected && _broker.Connects == 2 && _broker.SubscriptionCount(c.Options.ClientId) == 1));
        Assert.False(c.SessionPresent);
        Assert.Contains(ConnectionState.Reconnecting, states);
        _broker.Publish("t/x", "after");
        Assert.True(Wait(() => got.Contains("after")));
        Assert.Equal(2, _broker.FromClients.OfType<MqttSubscribePacket>().Count());   // once, then again after the drop
    }

    [Fact]
    public async Task Persistent_Session_Gets_Messages_Queued_While_Offline()
    {
        var id = "persist-" + Guid.NewGuid().ToString("N").Substring(0, 6);
        var o = Fast(id, clean: false); o.Reconnect = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(300) };
        var c = Client(o);
        var got = new ConcurrentQueue<string>();
        c.MessageReceived += m => got.Enqueue(Encoding.UTF8.GetString(m.Payload));
        await c.ConnectAsync();
        await c.SubscribeAsync("q/1", 1);
        _broker.DropAll();
        _broker.Publish("q/1", "while-offline", qos: 1);   // queued in the session
        Assert.True(Wait(() => got.Contains("while-offline")));
        Assert.True(c.SessionPresent);
        Assert.Single(_broker.FromClients.OfType<MqttSubscribePacket>());               // the broker kept the subscription
    }

    [Fact]
    public async Task Qos1_Publish_Is_Resent_With_Dup_Until_Acknowledged()
    {
        var o = Fast(); o.RetryInterval = TimeSpan.FromMilliseconds(150);
        var c = Client(o);
        await c.ConnectAsync();
        _broker.WithholdPubAcks = 1;                        // the first transmission gets no PUBACK
        await c.PublishAsync("out/1", Encoding.UTF8.GetBytes("v"), qos: 1).WaitAsync(TimeSpan.FromSeconds(5));
        var sent = _broker.FromClients.OfType<MqttPublishPacket>().Where(p => p.Topic == "out/1").ToList();
        Assert.True(sent.Count >= 2);
        Assert.False(sent[0].Dup);
        Assert.True(sent[1].Dup);
        Assert.Equal(sent[0].PacketId, sent[1].PacketId);
        Assert.True(c.Stats.Retransmits >= 1);
        Assert.Equal(0, c.Stats.InFlight);
    }

    [Fact]
    public async Task Qos1_Publish_Survives_A_Dropped_Connection()
    {
        var o = Fast(); o.RetryInterval = TimeSpan.Zero;   // resend only on reconnect
        var c = Client(o);
        await c.ConnectAsync();
        _broker.WithholdPubAcks = 1;
        var pending = c.PublishAsync("out/2", Encoding.UTF8.GetBytes("v"), qos: 1);
        Assert.True(Wait(() => _broker.FromClients.OfType<MqttPublishPacket>().Any(p => p.Topic == "out/2")));
        Assert.False(pending.IsCompleted);
        _broker.DropAll();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));   // resent (DUP) after reconnecting, then acknowledged
        Assert.Contains(_broker.FromClients.OfType<MqttPublishPacket>(), p => p.Topic == "out/2" && p.Dup);
    }

    [Fact]
    public async Task Duplicate_Qos1_Deliveries_Are_Acknowledged_But_Delivered_Once()
    {
        var c = Client(Fast());
        var got = new ConcurrentQueue<string>();
        c.MessageReceived += m => got.Enqueue(Encoding.UTF8.GetString(m.Payload));
        await c.ConnectAsync();
        await c.SubscribeAsync("d/#");
        var first = new MqttPublishPacket { Topic = "d/1", Payload = Encoding.UTF8.GetBytes("a"), Qos = 1, PacketId = 77 };
        _broker.SendRaw(c.Options.ClientId, first);
        _broker.SendRaw(c.Options.ClientId, new MqttPublishPacket { Topic = "d/1", Payload = Encoding.UTF8.GetBytes("a"), Qos = 1, PacketId = 77, Dup = true });
        // Same identifier reused for a different message: delivered (QoS 1 never drops on doubt).
        _broker.SendRaw(c.Options.ClientId, new MqttPublishPacket { Topic = "d/1", Payload = Encoding.UTF8.GetBytes("b"), Qos = 1, PacketId = 77, Dup = true });
        Assert.True(Wait(() => got.Count == 2 && _broker.FromClients.OfType<MqttAckPacket>().Count(a => a.PacketId == 77) == 3));
        Assert.Equal(new[] { "a", "b" }, got.ToArray());
        Assert.Equal(1, c.Stats.DuplicatesDropped);
    }

    [Fact]
    public async Task Credentials_Come_From_The_Credential_Store()
    {
        _broker.Users["plant"] = "s3cret";
        _secrets.Set("mqtt-plant", "s3cret");
        var transport = new MqttTransport(_ctx.Platform, (ep, p, ct) => _broker.Dial(ct));
        var conn = await transport.ConnectAsync("mqtt://broker", new Dictionary<string, string> { ["username"] = "plant", [MqttTransport.CredentialKeyHeader] = "mqtt-plant", ["client_id"] = "dev1" }, CancellationToken.None);
        _cleanup.Add(conn);
        Assert.True(_broker.ConnectPackets.TryPeek(out var cp));
        Assert.Equal("plant", cp.Username);
        Assert.Equal("s3cret", Encoding.UTF8.GetString(cp.Password));
        Assert.Equal("dev1", cp.ClientId);
        Assert.False(cp.CleanSession);   // a stable client id keeps its session

        // A missing credential is reported, not sent empty.
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => transport.ConnectAsync("mqtt://broker", new Dictionary<string, string> { ["username"] = "plant", ["credential"] = "nope" }, CancellationToken.None));
    }

    [Fact]
    public async Task Refused_Credentials_Are_Access_Denied_And_Not_Retried()
    {
        _broker.Users["plant"] = "s3cret";
        _secrets.Set("wrong", "guess");
        var c = Client(new MqttClientOptions { Username = "plant", Password = "guess" });
        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => c.ConnectAsync());
        Assert.Equal("access_denied", ex.Code);
        Assert.Equal(ConnectionState.Failed, c.Status.State);

        // Through a live source: the subscription stops with Failed / access_denied instead of retrying forever.
        var opts = new ConnectionOptions { CredentialKey = "wrong", Retry = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(5) } };
        opts["endpoint"] = "mqtt://broker"; opts["username"] = "plant";
        int connectsBefore = _broker.Connects;
        var src = _ctx.Sources.Register("plant", "messages", new SourceOptions { Mode = SourceMode.LiveSubscription, Dataset = "plant/#", Connection = opts });
        Assert.True(Wait(() => src.Status.State == ConnectionState.Failed));
        Assert.StartsWith("access_denied", src.Status.Message);
        Thread.Sleep(100);
        Assert.Equal(connectsBefore + 1, _broker.Connects);
    }

    [Fact]
    public async Task Refused_Subscription_Is_Access_Denied()
    {
        var c = Client(Fast());
        await c.ConnectAsync();
        await Assert.ThrowsAsync<AccessDeniedException>(() => c.SubscribeAsync("forbidden/x"));
        Assert.Equal(0, c.Stats.Subscriptions);
    }

    [Fact]
    public async Task Qos0_Publish_While_Disconnected_Fails_Loudly()
    {
        var c = Client(Fast());
        await Assert.ThrowsAsync<System.IO.IOException>(() => c.PublishAsync("t", new byte[1], qos: 0));
    }

    // ── 9C-04: topics → DataStream ─────────────────────────────

    private static Schema Readings => Schema.Builder().Add("sensor", DataType.String).Add("temp", DataType.Float64).Add("ts", DataType.Timestamp).Build();

    private static StreamFeedOptions Feed(string topic, bool publish = false)
    {
        var o = new StreamFeedOptions { Topic = topic, AllowPublish = publish, Connection = new ConnectionOptions { Retry = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(10) } } };
        o.Connection["endpoint"] = "mqtt://broker";
        return o;
    }

    [Fact]
    public async Task Topic_Feeds_A_Stream_With_Event_Time_And_Key()
    {
        var s = _ctx.Streams.Create("temps", Readings, new StreamOptions { EventTimeField = "ts", KeyField = "sensor" });
        var feed = await s.ConnectAsync(Feed("plant/+/temp"));
        Assert.True(Wait(() => feed.Status.State == ConnectionState.Connected));
        _broker.Publish("plant/a/temp", "{\"sensor\":\"a\",\"temp\":20.5,\"ts\":\"2024-06-01T12:00:00Z\"}");
        _broker.Publish("plant/b/temp", "[{\"sensor\":\"b\",\"temp\":30,\"ts\":\"2024-06-01T12:00:01Z\"},{\"sensor\":\"a\",\"temp\":21,\"ts\":\"2024-06-01T12:00:02Z\"}]");
        _broker.Publish("plant/a/temp", "{\"sensor\":\"a\",\"temp\":5,\"ts\":\"2024-06-01T11:00:00Z\"}");   // older than the stored state
        _broker.Publish("plant/a/temp", "not json");                                                       // reported and skipped
        Assert.True(Wait(() => s.Stats.Received == 4 && s.Stats.Superseded >= 1 && s.Table.Count == 2));   // the 11:00 reading never rolls the state back
        Assert.Equal(21.0, s.Table.Find("a")["temp"]);
        Assert.Equal(new DateTimeOffset(2024, 6, 1, 12, 0, 2, TimeSpan.Zero), s.Table.Find("a")["ts"]);
        Assert.True(s.Table.Schema["ts"].HasRole(FieldRoles.EventTime));
        Assert.Equal(4, feed.Received);

        // Reconnect: the feed keeps going after the broker drops the connection.
        _broker.DropAll();
        Assert.True(Wait(() => _broker.Connects >= 2 && feed.Status.State == ConnectionState.Connected));
        _broker.Publish("plant/c/temp", "{\"sensor\":\"c\",\"temp\":1,\"ts\":\"2024-06-01T12:00:03Z\"}");
        Assert.True(Wait(() => s.Table.Count == 3));
    }

    [Fact]
    public async Task Feed_Honours_The_Overflow_Policy()
    {
        var s = _ctx.Streams.Create("bp", Readings, new StreamOptions { EventTimeField = "ts", Capacity = 2, Overflow = OverflowPolicy.Backpressure, ComputeInterval = TimeSpan.FromHours(1) });
        var feed = await s.ConnectAsync(Feed("bp/#"));
        Assert.True(Wait(() => feed.Status.State == ConnectionState.Connected));
        for (int i = 0; i < 5; i++) _broker.Publish("bp/x", "{\"sensor\":\"x\",\"temp\":" + i + ",\"ts\":\"2024-06-01T12:00:0" + i + "Z\"}");
        Assert.True(Wait(() => feed.Received == 5));
        Assert.Equal(3, feed.Refused);                 // the buffer holds two; a message source cannot be slowed, so the rest are refused and counted
        Assert.Equal(3, s.Stats.Rejected);
        s.Process();
        Assert.Equal(2, s.Table.Count);

        var drop = _ctx.Streams.Create("drop", Readings, new StreamOptions { EventTimeField = "ts", Capacity = 2, Overflow = OverflowPolicy.DropOldest, ComputeInterval = TimeSpan.FromHours(1) });
        var f2 = await drop.ConnectAsync(Feed("dr/#"));
        Assert.True(Wait(() => f2.Status.State == ConnectionState.Connected));
        for (int i = 0; i < 5; i++) _broker.Publish("dr/x", "{\"sensor\":\"x\",\"temp\":" + i + ",\"ts\":\"2024-06-01T12:00:0" + i + "Z\"}");
        Assert.True(Wait(() => f2.Received == 5));
        drop.Process();
        Assert.Equal(3, drop.Stats.Dropped);
        Assert.Equal(new object[] { 3.0, 4.0 }, drop.Table.Records.Select(r => r["temp"]).OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task Publishing_Back_Needs_Opt_In_And_Write_Back_Permission()
    {
        var s = _ctx.Streams.Create("setpoints", Readings, new StreamOptions { EventTimeField = "ts", KeyField = "sensor" });
        var readOnly = await s.ConnectAsync(Feed("sp/a"));
        await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => readOnly.PublishAsync(new Dictionary<string, object> { ["sensor"] = "a", ["temp"] = 1.0 }));
        readOnly.Dispose();

        var feed = await s.ConnectAsync(Feed("sp/a", publish: true));
        Assert.True(Wait(() => feed.Status.State == ConnectionState.Connected));
        var r = await feed.PublishAsync(new Dictionary<string, object> { ["sensor"] = "a", ["temp"] = 42.0, ["ts"] = new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero) });
        Assert.Equal(1, r.Written);
        var sent = _broker.FromClients.OfType<MqttPublishPacket>().Single(p => p.Topic == "sp/a");
        Assert.Equal(1, sent.Qos);
        Assert.Contains("\"temp\":42", Encoding.UTF8.GetString(sent.Payload));
        Assert.True(Wait(() => s.Table.Count == 1 && (double)s.Table.Find("a")["temp"] == 42.0));   // the broker echoes it to the subscription
        Assert.Contains(_ctx.Security.AuditLog, e => e.Action == DataAction.WriteBack && e.Resource == "setpoints" && e.Allowed);

        // A wildcard subscription has no single topic to publish to unless one is named.
        var wild = await _ctx.Streams.Create("w", Readings).ConnectAsync(Feed("sp/+", publish: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => wild.PublishAsync(new Dictionary<string, object> { ["sensor"] = "a" }));

        // A policy refusing write-back stops it before anything is sent.
        _ctx.Security.AddPolicy(new DenyWriteBack());
        await Assert.ThrowsAsync<AccessDeniedException>(() => feed.PublishAsync(new Dictionary<string, object> { ["sensor"] = "a", ["temp"] = 0.0 }));
        Assert.Single(_broker.FromClients.OfType<MqttPublishPacket>(), p => p.Topic == "sp/a");
    }

    private sealed class DenyWriteBack : IPolicyProvider
    {
        public AccessDecision Authorize(AccessRequest r) => r.Action == DataAction.WriteBack ? AccessDecision.Deny("read-only operator") : AccessDecision.Allow;
    }
}
