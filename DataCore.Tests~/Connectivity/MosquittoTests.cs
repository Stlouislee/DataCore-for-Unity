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

/// <summary>A fact that runs only when an environment variable names the service it needs.</summary>
public sealed class EnvFactAttribute : FactAttribute
{
    public EnvFactAttribute(params string[] variables)
    {
        var missing = variables.Where(v => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v))).ToList();
        if (missing.Count > 0) Skip = $"{string.Join(", ", missing)} not set: needs a live service (CI starts one; see .github/workflows/test.yml).";
    }
}

/// <summary>
/// CHECKLIST 9C-03 and 9C-05: the MQTT client against Eclipse Mosquitto over TCP and WebSocket —
/// subscribe, wildcards, QoS 1, recovery after a dropped connection and a broker restart, refused
/// credentials reported as access_denied, and topics feeding a DataStream end to end.
/// Broker URLs come from DATACORE_TEST_MQTT_TCP (mqtt://host:1883), DATACORE_TEST_MQTT_WS
/// (mqtt+ws://host:9001), DATACORE_TEST_MQTT_AUTH (a listener with a password file; user and
/// password in DATACORE_TEST_MQTT_USER / DATACORE_TEST_MQTT_PASSWORD) and DATACORE_TEST_MQTT_CONTAINER
/// (docker container name, for the restart test).
/// </summary>
public class MosquittoTests : IDisposable
{
    private const string Tcp = "DATACORE_TEST_MQTT_TCP", Ws = "DATACORE_TEST_MQTT_WS", Auth = "DATACORE_TEST_MQTT_AUTH", Container = "DATACORE_TEST_MQTT_CONTAINER";
    private readonly InMemoryCredentialStore _secrets = new();
    private readonly DataContext _ctx;
    private readonly List<IDisposable> _cleanup = new();
    private readonly string _prefix = "dc-test/" + Guid.NewGuid().ToString("N").Substring(0, 10);

    public MosquittoTests()
    {
        _ctx = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(credentials: _secrets) });
        _ctx.UseRuntimeConnectivity();
    }

    public void Dispose()
    {
        foreach (var d in Enumerable.Reverse(_cleanup)) { try { d.Dispose(); } catch (Exception) { } }
        _ctx.Dispose();
    }

    private static string Env(string name) => Environment.GetEnvironmentVariable(name);
    private static bool Wait(Func<bool> c, int ms = 15000) => SpinWait.SpinUntil(c, ms);
    private MqttTransport Transport => (MqttTransport)_ctx.Transports.For("mqtt://x");

    private MqttClient Client(string endpoint, Dictionary<string, string> props = null, Action<MqttClientOptions> tune = null)
    {
        var c = Transport.CreateClient(endpoint, props);
        c.Options.Reconnect = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(100), MaxDelay = TimeSpan.FromSeconds(1) };
        tune?.Invoke(c.Options);
        _cleanup.Add(c);
        return c;
    }

    private async Task Subscribe_Wildcards_And_Qos1(string endpoint)
    {
        var sub = Client(endpoint);
        var got = new ConcurrentQueue<MqttMessage>();
        sub.MessageReceived += got.Enqueue;
        await sub.ConnectAsync();
        await sub.SubscribeAsync(_prefix + "/+/temp", 1);
        await sub.SubscribeAsync(_prefix + "/alarm/#", 1);

        var pub = Client(endpoint);
        await pub.ConnectAsync();
        await pub.PublishAsync(_prefix + "/m1/temp", Encoding.UTF8.GetBytes("21.5"), qos: 1);      // completes on PUBACK
        await pub.PublishAsync(_prefix + "/m1/pressure", Encoding.UTF8.GetBytes("1"), qos: 1);     // no filter matches
        await pub.PublishAsync(_prefix + "/alarm", Encoding.UTF8.GetBytes("a0"), qos: 1);          // '#' includes the parent
        await pub.PublishAsync(_prefix + "/alarm/zone1/door", Encoding.UTF8.GetBytes("a1"), qos: 0);
        Assert.True(Wait(() => got.Count == 3));
        Thread.Sleep(200);
        var list = got.ToList();
        Assert.Equal(new[] { "/m1/temp", "/alarm", "/alarm/zone1/door" }, list.Select(m => m.Topic.Substring(_prefix.Length)));
        Assert.Equal(new[] { 1, 1, 0 }, list.Select(m => m.Qos));                                   // QoS 1 end to end
        Assert.Equal("21.5", Encoding.UTF8.GetString(list[0].Payload));
        Assert.Equal(0, pub.Stats.InFlight);

        await sub.UnsubscribeAsync(_prefix + "/alarm/#");
        await pub.PublishAsync(_prefix + "/alarm/x", Encoding.UTF8.GetBytes("gone"), qos: 1);
        await pub.PublishAsync(_prefix + "/m2/temp", Encoding.UTF8.GetBytes("after"), qos: 1);
        Assert.True(Wait(() => got.Count == 4));
        Assert.Equal("after", Encoding.UTF8.GetString(got.Last().Payload));
    }

    [EnvFact(Tcp)]
    public Task Tcp_Subscribe_Wildcards_And_Qos1() => Subscribe_Wildcards_And_Qos1(Env(Tcp));

    [EnvFact(Ws)]
    public Task WebSocket_Subscribe_Wildcards_And_Qos1() => Subscribe_Wildcards_And_Qos1(Env(Ws));

    [EnvFact(Auth)]
    public async Task Credentials_From_The_Store_Are_Accepted_And_Wrong_Ones_Are_Access_Denied()
    {
        var user = Env("DATACORE_TEST_MQTT_USER") ?? "datacore";
        _secrets.Set("broker", Env("DATACORE_TEST_MQTT_PASSWORD") ?? "s3cret");
        _secrets.Set("bad", "not-the-password");
        var ok = Client(Env(Auth), new Dictionary<string, string> { ["username"] = user, ["credential"] = "broker" });
        await ok.ConnectAsync();
        Assert.True(ok.IsConnected);

        var wrong = Client(Env(Auth), new Dictionary<string, string> { ["username"] = user, ["credential"] = "bad" });
        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => wrong.ConnectAsync());
        Assert.Equal("access_denied", ex.Code);

        var anonymous = Client(Env(Auth));
        Assert.Equal("access_denied", (await Assert.ThrowsAsync<AccessDeniedException>(() => anonymous.ConnectAsync())).Code);

        // As a live source: the subscription reports Failed / access_denied and does not retry.
        var conn = new ConnectionOptions { CredentialKey = "bad", Retry = new RetryPolicy { InitialDelay = TimeSpan.FromMilliseconds(10) } };
        conn["endpoint"] = Env(Auth); conn["username"] = user;
        var src = _ctx.Sources.Register("denied", "messages", new SourceOptions { Mode = SourceMode.LiveSubscription, Dataset = _prefix + "/#", Connection = conn });
        Assert.True(Wait(() => src.Status.State == ConnectionState.Failed));
        Assert.StartsWith("access_denied", src.Status.Message);
    }

    [EnvFact(Tcp)]
    public async Task Dropped_Connection_Reconnects_And_Resubscribes()
    {
        using var proxy = new TcpProxy(MqttEndpoint.Parse(Env(Tcp)));
        var via = "mqtt://127.0.0.1:" + proxy.Port;
        var sub = Client(via);   // clean session: the broker forgets it, so the client must subscribe again
        var got = new ConcurrentQueue<string>();
        sub.MessageReceived += m => got.Enqueue(Encoding.UTF8.GetString(m.Payload));
        await sub.ConnectAsync();
        await sub.SubscribeAsync(_prefix + "/drop/#", 1);
        var pub = Client(Env(Tcp));
        await pub.ConnectAsync();
        await pub.PublishAsync(_prefix + "/drop/a", Encoding.UTF8.GetBytes("before"), qos: 1);
        Assert.True(Wait(() => got.Contains("before")));

        proxy.DropAll();
        Assert.True(Wait(() => sub.Stats.Connects >= 2 && sub.IsConnected), $"connects {sub.Stats.Connects}, reconnects {sub.Stats.Reconnects}, status {sub.Status.State} {sub.Status.Message}");
        Assert.False(sub.SessionPresent);
        await pub.PublishAsync(_prefix + "/drop/a", Encoding.UTF8.GetBytes("after"), qos: 1);
        Assert.True(Wait(() => got.Contains("after")));
    }

    [EnvFact(Tcp)]
    public async Task Persistent_Session_Receives_Qos1_Messages_Sent_During_An_Outage()
    {
        using var proxy = new TcpProxy(MqttEndpoint.Parse(Env(Tcp)));
        var id = "dc-" + Guid.NewGuid().ToString("N").Substring(0, 12);
        var sub = Client("mqtt://127.0.0.1:" + proxy.Port, new Dictionary<string, string> { ["client_id"] = id },
            o => o.Reconnect = new RetryPolicy { InitialDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(1) });
        var got = new ConcurrentQueue<string>();
        sub.MessageReceived += m => got.Enqueue(Encoding.UTF8.GetString(m.Payload));
        await sub.ConnectAsync();
        Assert.False(sub.Options.CleanSession);
        await sub.SubscribeAsync(_prefix + "/persist", 1);

        var pub = Client(Env(Tcp));
        await pub.ConnectAsync();
        proxy.DropAll();
        proxy.Paused = true;                                      // the client cannot get back in for now
        await pub.PublishAsync(_prefix + "/persist", Encoding.UTF8.GetBytes("queued"), qos: 1);
        Thread.Sleep(500);
        proxy.Paused = false;
        Assert.True(Wait(() => got.Contains("queued")));
        Assert.True(sub.SessionPresent);
        // Clean up the broker-side session.
        await sub.DisconnectAsync();
        var cleaner = Client(Env(Tcp), new Dictionary<string, string> { ["client_id"] = id, ["clean_session"] = "true" });
        await cleaner.ConnectAsync();
    }

    [EnvFact(Tcp, Container)]
    public async Task Broker_Restart_Reconnects_And_Resubscribes()
    {
        var sub = Client(Env(Tcp));
        var got = new ConcurrentQueue<string>();
        sub.MessageReceived += m => got.Enqueue(Encoding.UTF8.GetString(m.Payload));
        await sub.ConnectAsync();
        await sub.SubscribeAsync(_prefix + "/restart", 1);
        Docker("restart " + Env(Container));
        Assert.True(Wait(() => sub.Stats.Connects >= 2 && sub.IsConnected, 30000));
        var pub = Client(Env(Tcp));
        await pub.ConnectAsync();
        await pub.PublishAsync(_prefix + "/restart", Encoding.UTF8.GetBytes("back"), qos: 1);
        Assert.True(Wait(() => got.Contains("back")));
    }

    private static void Docker(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("docker", args) { RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.True(p.WaitForExit(60000), "docker " + args + " timed out");
        Assert.True(p.ExitCode == 0, "docker " + args + ": " + p.StandardError.ReadToEnd());
    }

    [EnvFact(Tcp, Ws)]
    public async Task Topics_Feed_A_Stream_And_Write_Back_Publishes()
    {
        var schema = Schema.Builder().Add("machine", DataType.String).Add("temp", DataType.Float64).Add("at", DataType.Timestamp).Build();
        var s = _ctx.Streams.Create("plant", schema, new StreamOptions { EventTimeField = "at", KeyField = "machine" });
        var options = new StreamFeedOptions { Topic = _prefix + "/plant/+/temp", PublishTopic = _prefix + "/plant/setpoints", AllowPublish = true };
        options.Connection["endpoint"] = Env(Ws);                 // the stream over WebSocket, the device over TCP
        var feed = await s.ConnectAsync(options);
        Assert.True(Wait(() => feed.Status.State == ConnectionState.Connected));

        var device = Client(Env(Tcp));
        var setpoints = new ConcurrentQueue<string>();
        device.MessageReceived += m => setpoints.Enqueue(Encoding.UTF8.GetString(m.Payload));
        await device.ConnectAsync();
        await device.SubscribeAsync(_prefix + "/plant/setpoints", 1);
        await device.PublishAsync(_prefix + "/plant/m1/temp", Encoding.UTF8.GetBytes("{\"machine\":\"m1\",\"temp\":70.5,\"at\":\"2024-06-01T12:00:00Z\"}"), qos: 1);
        await device.PublishAsync(_prefix + "/plant/m2/temp", Encoding.UTF8.GetBytes("[{\"machine\":\"m2\",\"temp\":80,\"at\":\"2024-06-01T12:00:01Z\"},{\"machine\":\"m1\",\"temp\":71,\"at\":\"2024-06-01T12:00:02Z\"}]"), qos: 1);
        Assert.True(Wait(() => s.Table.Count == 2 && s.Table.Find("m1") is DataRecord r && (double)r["temp"] == 71.0));
        Assert.Equal(new DateTimeOffset(2024, 6, 1, 12, 0, 2, TimeSpan.Zero), s.Table.Find("m1")["at"]);

        await feed.PublishAsync(new Dictionary<string, object> { ["machine"] = "m1", ["temp"] = 65.0 });
        Assert.True(Wait(() => setpoints.Any(x => x.Contains("\"temp\":65"))));
        Assert.Contains(_ctx.Security.AuditLog, e => e.Action == DataAction.WriteBack && e.Resource == "plant");
    }

    /// <summary>A TCP relay whose connections the test can cut, to simulate a network failure.</summary>
    private sealed class TcpProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly MqttEndpoint _target;
        private readonly List<TcpClient> _open = new();
        private volatile bool _stopped;
        public volatile bool Paused;

        public TcpProxy(MqttEndpoint target)
        {
            _target = target;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(Accept);
        }

        public int Port { get; }

        private async Task Accept()
        {
            while (!_stopped)
            {
                TcpClient inbound;
                try { inbound = await _listener.AcceptTcpClientAsync(); } catch (Exception) { return; }
                if (Paused) { inbound.Dispose(); continue; }
                var outbound = new TcpClient();
                try { await outbound.ConnectAsync(_target.Host, _target.Port); }
                catch (Exception) { inbound.Dispose(); outbound.Dispose(); continue; }
                lock (_open) { _open.Add(inbound); _open.Add(outbound); }
                _ = Pump(inbound, outbound);
                _ = Pump(outbound, inbound);
            }
        }

        private static async Task Pump(TcpClient from, TcpClient to)
        {
            var buf = new byte[8192];
            try
            {
                var a = from.GetStream(); var b = to.GetStream();
                int n;
                while ((n = await a.ReadAsync(buf)) > 0) await b.WriteAsync(buf.AsMemory(0, n));
            }
            catch (Exception) { }
            from.Dispose(); to.Dispose();
        }

        public void DropAll()
        {
            List<TcpClient> all;
            lock (_open) { all = _open.ToList(); _open.Clear(); }
            foreach (var c in all)
            {
                // Shutdown wakes reads pending on other threads and sends FIN on every OS; then close.
                try { c.Client.Shutdown(SocketShutdown.Both); } catch (Exception) { }
                try { c.Client.LingerState = new LingerOption(true, 0); } catch (Exception) { }
                c.Dispose();
            }
        }

        public void Dispose()
        {
            _stopped = true;
            _listener.Stop();
            DropAll();
        }
    }
}
