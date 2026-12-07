using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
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

/// <summary>Review findings on PR #180 (MQTT): each test failed before its fix.</summary>
public class MqttRegressionTests : IDisposable
{
    private readonly FakeMqttBroker _broker = new();
    private readonly InMemoryCredentialStore _secrets = new();
    private readonly DataContext _ctx;
    private readonly List<IDisposable> _cleanup = new();

    public MqttRegressionTests()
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

    private MqttClient Client(string id = null, bool clean = true, Action<MqttClientOptions> tune = null)
    {
        var o = new MqttClientOptions
        {
            ClientId = id ?? "c-" + Guid.NewGuid().ToString("N").Substring(0, 6), CleanSession = clean,
            Reconnect = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(20), MaxDelay = TimeSpan.FromMilliseconds(100) },
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        tune?.Invoke(o);
        var c = new MqttClient(o, _broker.Dial, _ctx.Platform);
        _cleanup.Add(c);
        return c;
    }

    private static string Text(MqttMessage m) => Encoding.UTF8.GetString(m.Payload);

    // 1 ─ subscribe/unsubscribe while offline must reach a persistent session
    [Fact]
    public async Task Subscription_Changes_While_Offline_Reach_A_Persistent_Session()
    {
        var c = Client("persist-1", clean: false, o => o.Reconnect = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(400), MaxDelay = TimeSpan.FromMilliseconds(400) });
        var got = new ConcurrentQueue<string>();
        c.MessageReceived += m => got.Enqueue(Text(m));
        await c.ConnectAsync();
        await c.SubscribeAsync("old/#");
        _broker.DropAll();
        Assert.True(Wait(() => !c.IsConnected));
        await c.SubscribeAsync("new/#");       // offline
        await c.UnsubscribeAsync("old/#");     // offline
        Assert.True(Wait(() => c.IsConnected && c.SessionPresent));
        Assert.True(Wait(() => _broker.SessionFilters("persist-1").SequenceEqual(new[] { "new/#" })), string.Join(",", _broker.SessionFilters("persist-1")));
        _broker.Publish("new/a", "n");
        _broker.Publish("old/a", "o");
        Assert.True(Wait(() => got.Contains("n")));
        Thread.Sleep(100);
        Assert.DoesNotContain("o", got);
    }

    // 2 ─ messages for filters the client no longer has are not delivered
    [Fact]
    public async Task Messages_Outside_Current_Subscriptions_Are_Not_Delivered()
    {
        var c = Client();
        var got = new ConcurrentQueue<string>();
        c.MessageReceived += m => got.Enqueue(m.Topic);
        await c.ConnectAsync();
        await c.SubscribeAsync("mine/#");
        // A persistent session can still hold an old subscription or queued message for another filter.
        _broker.SendRaw(c.Options.ClientId, new MqttPublishPacket { Topic = "stale/x", Payload = Encoding.UTF8.GetBytes("1"), Qos = 1, PacketId = 9 });
        _broker.SendRaw(c.Options.ClientId, new MqttPublishPacket { Topic = "mine/x", Payload = Encoding.UTF8.GetBytes("2"), Qos = 0 });
        Assert.True(Wait(() => got.Count == 1 && c.Stats.Unsolicited == 1));
        Assert.Equal(new[] { "mine/x" }, got.ToArray());
        Assert.True(Wait(() => _broker.FromClients.OfType<MqttAckPacket>().Any(a => a.PacketId == 9)));   // still acknowledged
    }

    // 3 ─ SUBACK 0x80 when resubscribing after a reconnect is access_denied, not a log line
    [Fact]
    public async Task Resubscription_Refused_After_Reconnect_Fails_The_Source_With_Access_Denied()
    {
        var conn = new ConnectionOptions { Retry = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(10) } };
        conn["endpoint"] = "mqtt://broker";
        var src = _ctx.Sources.Register("acl", "messages", new SourceOptions { Mode = SourceMode.LiveSubscription, Dataset = "acl/t", Connection = conn });
        Assert.True(Wait(() => src.Status.State == ConnectionState.Connected));
        _broker.ForbiddenPrefix = "acl/";       // the ACL changes while the client is away
        _broker.DropAll();
        Assert.True(Wait(() => src.Status.State == ConnectionState.Failed), src.Status.State + " " + src.Status.Message);
        Assert.StartsWith("access_denied", src.Status.Message);
    }

    // 4 ─ DisconnectAsync must not hang on a stalled write, and must always dispose
    [Fact]
    public async Task Disconnect_Is_Bounded_And_Always_Disposes()
    {
        var c = Client(tune: o => { o.DisconnectTimeout = TimeSpan.FromMilliseconds(200); o.KeepAlive = TimeSpan.Zero; });
        await c.ConnectAsync();
        _broker.StallWrites = true;
        var sw = Stopwatch.StartNew();
        await c.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sw.ElapsedMilliseconds < 3000);
        Assert.Throws<ObjectDisposedException>(() => { c.SubscribeAsync("x").GetAwaiter().GetResult(); });
    }

    // 5a ─ a broker that goes silent is detected even while the client keeps sending
    [Fact]
    public async Task Silent_Broker_Is_Detected_While_The_Client_Keeps_Sending()
    {
        var c = Client(tune: o => o.KeepAlive = TimeSpan.FromMilliseconds(300));
        await c.ConnectAsync();
        _broker.SilenceAll();                   // reads still work broker-side, nothing comes back
        var sw = Stopwatch.StartNew();
        while (_broker.Connects < 2 && sw.ElapsedMilliseconds < 4000)
        {
            try { await c.PublishAsync("busy", new byte[1], qos: 0); } catch (Exception) { }
            await Task.Delay(20);
        }
        Assert.True(_broker.Connects >= 2, "the half-dead connection was never detected");
    }

    // 5b ─ writes have a timeout
    [Fact]
    public async Task Stalled_Write_Times_Out()
    {
        var c = Client(tune: o => { o.WriteTimeout = TimeSpan.FromMilliseconds(200); o.KeepAlive = TimeSpan.Zero; });
        await c.ConnectAsync();
        _broker.StallWrites = true;
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => c.PublishAsync("t", new byte[1], qos: 0).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.StartsWith("MQTT", ex.Message);  // the client's own timeout, not the test's
    }

    // 6a ─ a cancelled, never-sent QoS 1 publish is withdrawn
    [Fact]
    public async Task Cancelled_Unsent_Qos1_Publish_Is_Withdrawn()
    {
        var c = Client(tune: o => o.Reconnect = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(50), MaxDelay = TimeSpan.FromMilliseconds(50) });
        await c.ConnectAsync();
        _broker.RefuseDials = true;
        _broker.DropAll();
        Assert.True(Wait(() => !c.IsConnected));
        using var cts = new CancellationTokenSource(150);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.PublishAsync("withdrawn", new byte[1], qos: 1, ct: cts.Token));
        Assert.Equal(0, c.Stats.InFlight);
        _broker.RefuseDials = false;
        Assert.True(Wait(() => c.IsConnected));
        Thread.Sleep(100);
        Assert.DoesNotContain(_broker.FromClients.OfType<MqttPublishPacket>(), p => p.Topic == "withdrawn");
    }

    // 6b ─ a write with the default token does not hang while the broker is down
    [Fact]
    public async Task Write_While_The_Broker_Is_Down_Times_Out()
    {
        var conn = new ConnectionOptions { Timeout = TimeSpan.FromMilliseconds(300), Retry = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(10) } };
        conn["endpoint"] = "mqtt://broker";
        var src = _ctx.Sources.Register("cmd", "messages", new SourceOptions { Mode = SourceMode.LiveSubscription, Dataset = "cmd/out", AllowWrite = true, Connection = conn });
        Assert.True(Wait(() => src.Status.State == ConnectionState.Connected));
        _broker.RefuseDials = true;
        _broker.DropAll();
        var schema = Schema.Builder().Add("v", DataType.Int32).Build();
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => src.WriteAsync(schema, new[] { new object[] { 1 } }).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(sw.ElapsedMilliseconds < 5000);
    }

    // 7 ─ two subscriptions under one client id would fight over the session
    [Fact]
    public async Task Second_Subscription_With_A_Fixed_Client_Id_Is_Refused()
    {
        var connector = new MessageConnector(_ctx.Transports);
        var conn = new ConnectionOptions();
        conn["endpoint"] = "mqtt://broker"; conn["client_id"] = "one-id";
        await connector.ConnectAsync(conn, CancellationToken.None);
        var first = connector.Subscribe(new SubscriptionRequest(new DatasetRef("a/#")));
        first.Start();
        Assert.True(Wait(() => first.Status.State == ConnectionState.Connected));
        Assert.Throws<InvalidOperationException>(() => connector.Subscribe(new SubscriptionRequest(new DatasetRef("b/#"))));
        Thread.Sleep(200);
        Assert.Equal(1, _broker.Connects);     // no session ping-pong
        first.Dispose();
        var again = connector.Subscribe(new SubscriptionRequest(new DatasetRef("b/#")));   // allowed once the first is gone
        again.Dispose();
    }

    // 8 ─ the dedup memory belongs to a session, and is bounded
    [Fact]
    public async Task Dedup_Memory_Is_Cleared_For_A_New_Session_And_Bounded()
    {
        var c = Client(tune: o => o.DedupWindow = 2);
        var got = new ConcurrentQueue<string>();
        c.MessageReceived += m => got.Enqueue(Text(m));
        await c.ConnectAsync();
        await c.SubscribeAsync("d/#");
        MqttPublishPacket P(ushort id, string v, bool dup = false) => new() { Topic = "d/1", Payload = Encoding.UTF8.GetBytes(v), Qos = 1, PacketId = id, Dup = dup };
        _broker.SendRaw(c.Options.ClientId, P(5, "a"));
        Assert.True(Wait(() => got.Count == 1));
        // A new session (SessionPresent = false): identifier 5 now belongs to a new message, even with identical content.
        _broker.DropAll();
        Assert.True(Wait(() => c.IsConnected && c.Stats.Connects == 2 && !c.SessionPresent));
        _broker.SendRaw(c.Options.ClientId, P(5, "a", dup: true));
        Assert.True(Wait(() => got.Count == 2), "a message of the new session was dropped as a duplicate of the old one");

        // Bounded: with a window of 2, identifier 1 is forgotten after 2 and 3 arrive.
        _broker.SendRaw(c.Options.ClientId, P(1, "x"));
        _broker.SendRaw(c.Options.ClientId, P(2, "y"));
        _broker.SendRaw(c.Options.ClientId, P(3, "z"));
        _broker.SendRaw(c.Options.ClientId, P(1, "x", dup: true));
        Assert.True(Wait(() => got.Count == 6));
        _broker.SendRaw(c.Options.ClientId, P(3, "z", dup: true));   // still remembered
        Thread.Sleep(150);
        Assert.Equal(6, got.Count);
        Assert.Equal(1, c.Stats.DuplicatesDropped);
    }

    // ── nits ───────────────────────────────────────────────────

    [Fact]
    public async Task Second_Connect_Is_Refused_And_Leaks_No_Channel()
    {
        var c = Client();
        await c.ConnectAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.ConnectAsync());
        Assert.Equal(1, _broker.Connects);
    }

    [Theory]
    [InlineData(true, "username")]     // password without user name
    [InlineData(false, "not_found")]   // credential key not in the store
    public void Configuration_Errors_Fail_Instead_Of_Retrying(bool storeSecret, string expected)
    {
        if (storeSecret) _secrets.Set("k", "pw");
        var conn = new ConnectionOptions { CredentialKey = "k", Retry = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(5) } };
        conn["endpoint"] = "mqtt://broker";
        var src = _ctx.Sources.Register("cfg", "messages", new SourceOptions { Mode = SourceMode.LiveSubscription, Dataset = "t", Connection = conn });
        Assert.True(Wait(() => src.Status.State == ConnectionState.Failed), src.Status.State + " " + src.Status.Message);
        Assert.Contains(expected, src.Status.Message);
        Assert.Equal(0, _broker.Connects);
    }

    [Fact]
    public async Task Publish_Refuses_To_Join_A_Transaction()
    {
        var s = _ctx.Streams.Create("tx", Schema.Builder().Add("v", DataType.Float64).Build());
        var o = new StreamFeedOptions { Topic = "tx/a", AllowPublish = true };
        o.Connection["endpoint"] = "mqtt://broker";
        var feed = await s.ConnectAsync(o);
        Exception refused = null;
        _ctx.Transact(() =>
        {
            try { feed.PublishAsync(new Dictionary<string, object> { ["v"] = 1.0 }); }   // refused before any task starts
            catch (InvalidOperationException ex) { refused = ex; }
        });
        Assert.NotNull(refused);
        Assert.Contains("transaction", refused.Message);
        Assert.DoesNotContain(_broker.FromClients.OfType<MqttPublishPacket>(), p => p.Topic == "tx/a");
    }

    [Fact]
    public async Task Untrusted_Tls_Logs_A_Warning()
    {
        var logged = new ConcurrentQueue<string>();
        DataCoreLog.SetSink((level, m) => { if (level == LogLevel.Warning) logged.Enqueue(m); });
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            _ = Task.Run(async () => { using var s = await listener.AcceptTcpClientAsync(); });   // accepts and hangs up: the handshake fails
            var ep = MqttEndpoint.Parse("mqtts://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port);
            await Assert.ThrowsAnyAsync<Exception>(() => MqttChannels.OpenTcpAsync(ep, new Dictionary<string, string> { ["tls_allow_untrusted"] = "true" }, CancellationToken.None));
            Assert.Contains(logged, m => m.Contains("tls_allow_untrusted"));
        }
        finally { listener.Stop(); DataCoreLog.SetSink(null); }
    }

    [Fact]
    public async Task Text_WebSocket_Frame_Closes_The_Mqtt_Connection()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
        using var http = new HttpListener();
        http.Prefixes.Add($"http://localhost:{port}/");
        http.Start();
        var server = Task.Run(async () =>
        {
            var ctx = await http.GetContextAsync();
            var ws = (await ctx.AcceptWebSocketAsync("mqtt")).WebSocket;
            await ws.SendAsync(Encoding.UTF8.GetBytes("hello"), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
            try { await ws.ReceiveAsync(new byte[16], CancellationToken.None); } catch (Exception) { }
        });
        var channel = await MqttChannels.OpenWebSocketAsync(MqttEndpoint.Parse($"mqtt+ws://localhost:{port}/mqtt"), null, CancellationToken.None);
        using (channel)
            await Assert.ThrowsAsync<MqttProtocolException>(() => channel.ReadAsync(new byte[64], 0, 64, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
