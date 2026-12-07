using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AroAro.DataCore;
using AroAro.DataCore.Connectivity;
using AroAro.DataCore.Model;
using AroAro.DataCore.Plan;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Security;
using AroAro.DataCore.Serialization;
using AroAro.DataCore.Streaming;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>
/// CHECKLIST 9C-06: OPC UA through the Gateway. The server side runs a bridge (here over a simulated
/// OPC UA address space) that publishes the browsed nodes as a gateway dataset, value changes of
/// monitored items as stream messages, and applies writes it receives. The client uses only the
/// existing <see cref="GatewayConnector"/> (browse) and the stream interface (subscribe, write) — no
/// OPC UA code in the package. The bridge's pattern is the one documented in the wiki
/// (Usage-Guides: "OPC UA through the Gateway").
/// </summary>
public class OpcUaGatewayTests : IDisposable
{
    private readonly FakeNetwork _net = new();
    private readonly InMemoryBroker _gatewayStreams = new();   // the gateway's streaming endpoint (MQTT or WebSocket in production)
    private readonly DataContext _server = DataContext.Create();
    private readonly DataContext _client;
    private readonly SimulatedOpcUaServer _plc = new();
    private readonly OpcUaBridge _bridge;

    public OpcUaGatewayTests()
    {
        _plc.Add("ns=2;s=Line1.Temperature", "Objects/Line1/Temperature", 20.0, writable: false);
        _plc.Add("ns=2;s=Line1.Setpoint", "Objects/Line1/Setpoint", 50.0, writable: true);
        _plc.Add("ns=2;s=Line2.Speed", "Objects/Line2/Speed", 1.5, writable: true);
        _bridge = new OpcUaBridge(_plc, _server, _gatewayStreams);

        var gw = new GatewayServer(_server);
        _net.Handler = req =>
        {
            var (status, body) = gw.Handle(req.Method, req.Url.Substring("https://gw".Length), req.Body == null ? null : Encoding.UTF8.GetString(req.Body));
            return FakeNetwork.Json(body, status);
        };
        _client = DataContext.Create(new DataContextOptions { Platform = new DataPlatform(network: _net) });
        _client.Transports.Register(_gatewayStreams);
    }

    public void Dispose()
    {
        _client.Dispose();
        _bridge.Dispose();
        _server.Dispose();
    }

    private static bool Wait(Func<bool> c, int ms = 5000) => SpinWait.SpinUntil(c, ms);

    private static readonly Schema Values = Schema.Builder()
        .Add("node_id", DataType.String).Add("value", DataType.Float64).Add("status", DataType.String).Add("source_timestamp", DataType.Timestamp).Build();

    private ConnectionOptions Gateway()
    {
        var c = new ConnectionOptions { Retry = RetryPolicy.None };
        c["url"] = "https://gw";
        return c;
    }

    private async Task<(DataStream Stream, StreamFeed Feed)> LiveValues(bool allowWrite)
    {
        var s = _client.Streams.Create("plant_live", Values, new StreamOptions { EventTimeField = "source_timestamp", KeyField = "node_id" });
        var o = new StreamFeedOptions { Topic = "opcua/values/#", PublishTopic = "opcua/write", AllowPublish = allowWrite };
        o.Connection["endpoint"] = "memory://gateway";
        var feed = await s.ConnectAsync(o);
        Assert.True(Wait(() => feed.Status.State == ConnectionState.Connected));
        return (s, feed);
    }

    [Fact]
    public async Task Browse_Goes_Through_The_Gateway_Connector()
    {
        var gateway = new GatewayConnector();
        await _client.Sources.TestAsync(gateway, Gateway());
        var datasets = await _client.Sources.DiscoverAsync(gateway);
        Assert.Contains(datasets, d => d.Dataset.Name == "opcua_nodes" && d.EstimatedRows == 3);

        // The address space is an ordinary remote dataset: query it (filters run at the gateway).
        _client.Sources.Register("nodes", new GatewayConnector(), new SourceOptions { Dataset = "opcua_nodes", Connection = Gateway() });
        var writable = _client.Queries.Execute(Query.From("nodes").Where("writable", CompareOp.Equal, true).OrderBy("browse_path").Plan);
        Assert.Equal(new object[] { "Objects/Line1/Setpoint", "Objects/Line2/Speed" }, writable.Rows.Select(r => r[writable.Schema.IndexOf("browse_path")]).ToArray());
        Assert.Contains(_net.Requests, r => r.Url.EndsWith("/datasets/opcua_nodes/read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Monitored_Items_Arrive_As_A_Stream()
    {
        var (s, _) = await LiveValues(allowWrite: false);
        var t0 = new DateTimeOffset(2024, 6, 1, 8, 0, 0, TimeSpan.Zero);
        _plc.Change("ns=2;s=Line1.Temperature", 21.5, t0);
        _plc.Change("ns=2;s=Line2.Speed", 1.75, t0.AddSeconds(1));
        _plc.Change("ns=2;s=Line1.Temperature", 22.0, t0.AddSeconds(2));
        Assert.True(Wait(() => s.Table.Count == 2 && s.Table.Find("ns=2;s=Line1.Temperature") is DataRecord r && (double)r["value"] == 22.0));
        Assert.Equal(t0.AddSeconds(2), s.Table.Find("ns=2;s=Line1.Temperature")["source_timestamp"]);   // OPC UA SourceTimestamp is the event time
        Assert.Equal("Good", s.Table.Find("ns=2;s=Line2.Speed")["status"]);
        // The gateway dataset is kept current too, for clients that only read.
        Assert.Equal(22.0, _server.Datasets.GetTable("opcua_nodes").Find("ns=2;s=Line1.Temperature")["value"]);
    }

    [Fact]
    public async Task Writes_Go_Through_The_Stream_With_Write_Back_Permission()
    {
        var (s, feed) = await LiveValues(allowWrite: true);
        var results = _client.Streams.Create("write_results", Schema.Builder().Add("node_id", DataType.String).Add("status", DataType.String).Build());
        var ro = new StreamFeedOptions { Topic = "opcua/write-results" };
        ro.Connection["endpoint"] = "memory://gateway";
        await results.ConnectAsync(ro);

        await feed.PublishAsync(new Dictionary<string, object> { ["node_id"] = "ns=2;s=Line1.Setpoint", ["value"] = 55.0 });
        Assert.Equal(55.0, _plc.Value("ns=2;s=Line1.Setpoint"));                                           // written on the OPC UA server
        Assert.True(Wait(() => s.Table.Find("ns=2;s=Line1.Setpoint") is DataRecord r && (double)r["value"] == 55.0));   // and the change comes back as data
        Assert.Contains(_client.Security.AuditLog, e => e.Action == DataAction.WriteBack && e.Resource == "plant_live" && e.Allowed);

        // The server refuses what the address space does not allow, and says so.
        await feed.PublishAsync(new Dictionary<string, object> { ["node_id"] = "ns=2;s=Line1.Temperature", ["value"] = 99.0 });
        Assert.Equal(20.0, _plc.Value("ns=2;s=Line1.Temperature"));
        Assert.True(Wait(() => results.Table.Records.Any(r => (string)r["node_id"] == "ns=2;s=Line1.Temperature" && (string)r["status"] == "BadNotWritable")));

        // Client-side policy: no write-back permission, nothing leaves the client.
        int writes = _plc.Writes;
        _client.Security.AddPolicy(new NoWriteBack());
        await Assert.ThrowsAsync<AccessDeniedException>(() => feed.PublishAsync(new Dictionary<string, object> { ["node_id"] = "ns=2;s=Line1.Setpoint", ["value"] = 1.0 }));
        Assert.Equal(writes, _plc.Writes);
        Assert.Equal(55.0, _plc.Value("ns=2;s=Line1.Setpoint"));
    }

    [Fact]
    public async Task Streams_Are_Read_Only_Unless_Writing_Is_Enabled()
    {
        var (_, feed) = await LiveValues(allowWrite: false);
        await Assert.ThrowsAsync<CapabilityNotSupportedException>(() => feed.PublishAsync(new Dictionary<string, object> { ["node_id"] = "ns=2;s=Line1.Setpoint", ["value"] = 1.0 }));
        Assert.Equal(0, _plc.Writes);
    }

    private sealed class NoWriteBack : IPolicyProvider
    {
        public AccessDecision Authorize(AccessRequest r) => r.Action == DataAction.WriteBack ? AccessDecision.Deny("operators may not change the plant") : AccessDecision.Allow;
    }

    /// <summary>A stand-in for an OPC UA server: variable nodes with values, access levels and data-change notifications.</summary>
    private sealed class SimulatedOpcUaServer
    {
        private readonly Dictionary<string, (string Path, double Value, bool Writable, DateTimeOffset At)> _nodes = new();
        public event Action<string, double, DateTimeOffset> DataChange;
        public int Writes;

        public void Add(string nodeId, string path, double value, bool writable) => _nodes[nodeId] = (path, value, writable, DateTimeOffset.UtcNow);
        public IEnumerable<(string NodeId, string Path, double Value, bool Writable, DateTimeOffset At)> Browse() => _nodes.Select(n => (n.Key, n.Value.Path, n.Value.Value, n.Value.Writable, n.Value.At));
        public double Value(string nodeId) => _nodes[nodeId].Value;

        /// <summary>A value change in the plant (a monitored item notification follows).</summary>
        public void Change(string nodeId, double value, DateTimeOffset at)
        {
            var n = _nodes[nodeId];
            _nodes[nodeId] = (n.Path, value, n.Writable, at);
            DataChange?.Invoke(nodeId, value, at);
        }

        /// <summary>OPC UA Write: a status code, as the service would return it.</summary>
        public string Write(string nodeId, double value)
        {
            Writes++;
            if (!_nodes.TryGetValue(nodeId, out var n)) return "BadNodeIdUnknown";
            if (!n.Writable) return "BadNotWritable";
            Change(nodeId, value, DateTimeOffset.UtcNow);
            return "Good";
        }
    }

    /// <summary>
    /// The gateway-side bridge: browse → dataset <c>opcua_nodes</c>; monitored items → messages on
    /// <c>opcua/values/{node}</c>; messages on <c>opcua/write</c> → OPC UA Write, status on <c>opcua/write-results</c>.
    /// </summary>
    private sealed class OpcUaBridge : IDisposable
    {
        private readonly SimulatedOpcUaServer _ua;
        private readonly InMemoryBroker _broker;
        private readonly DataTable _nodes;
        private readonly IMessageConnection _writes;

        public OpcUaBridge(SimulatedOpcUaServer ua, DataContext gateway, InMemoryBroker broker)
        {
            _ua = ua; _broker = broker;
            _nodes = gateway.Datasets.CreateTable("opcua_nodes", Schema.Builder().Key("node_id", DataType.String).Add("browse_path", DataType.String)
                .Add("data_type", DataType.String).Add("writable", DataType.Bool).Add("value", DataType.Float64).Add("source_timestamp", DataType.Timestamp).Build(), "OPC UA address space (bridged)");
            foreach (var n in ua.Browse())
                _nodes.Upsert(new Dictionary<string, object> { ["node_id"] = n.NodeId, ["browse_path"] = n.Path, ["data_type"] = "Double", ["writable"] = n.Writable, ["value"] = n.Value, ["source_timestamp"] = n.At });
            ua.DataChange += OnDataChange;
            _writes = broker.ConnectAsync("memory://gateway", null, CancellationToken.None).GetAwaiter().GetResult();
            _writes.Message += OnWrite;
            _writes.SubscribeAsync("opcua/write", CancellationToken.None).GetAwaiter().GetResult();
        }

        private void OnDataChange(string nodeId, double value, DateTimeOffset at)
        {
            var n = _ua.Browse().First(x => x.NodeId == nodeId);
            _nodes.Upsert(new Dictionary<string, object> { ["node_id"] = nodeId, ["browse_path"] = n.Path, ["data_type"] = "Double", ["writable"] = n.Writable, ["value"] = value, ["source_timestamp"] = at });
            var msg = JsonNode.Object().Set("node_id", nodeId).Set("value", JsonNode.From(value)).Set("status", "Good").Set("source_timestamp", at.ToString("o", CultureInfo.InvariantCulture));
            _broker.Publish("opcua/values/" + nodeId.Replace('/', '_'), msg.ToJson());
        }

        private void OnWrite(string topic, byte[] payload)
        {
            var m = JsonNode.Parse(Encoding.UTF8.GetString(payload));
            var nodeId = m.GetString("node_id", null);
            var status = nodeId == null || m["value"] == null || m["value"].IsNull ? "BadInvalidArgument" : _ua.Write(nodeId, m["value"].AsDouble());
            _broker.Publish("opcua/write-results", JsonNode.Object().Set("node_id", nodeId).Set("status", status).ToJson());
        }

        public void Dispose() => _writes.Dispose();
    }
}
