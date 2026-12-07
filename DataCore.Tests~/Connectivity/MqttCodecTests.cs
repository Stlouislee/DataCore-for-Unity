using System;
using System.Linq;
using System.Text;
using AroAro.DataCore.Connectivity;
using Xunit;

namespace DataCore.Tests.Connectivity;

/// <summary>
/// CHECKLIST 9C-01: MQTT 3.1.1 encoding checked against the byte sequences and rules of the OASIS
/// MQTT 3.1.1 specification (section numbers in the comments).
/// </summary>
public class MqttCodecTests
{
    private static byte[] B(params int[] b) => b.Select(x => (byte)x).ToArray();
    private static byte[] Utf(string s) => Encoding.UTF8.GetBytes(s);

    private static MqttPacket RoundTrip(byte[] wire)
    {
        var r = new MqttPacketReader();
        r.Feed(wire, 0, wire.Length);
        Assert.True(r.TryRead(out var p));
        Assert.Equal(0, r.Buffered);
        return p;
    }

    // §2.2.3 Table 2.4: the boundaries of each encoded length.
    [Theory]
    [InlineData(0, new byte[] { 0x00 })]
    [InlineData(127, new byte[] { 0x7F })]
    [InlineData(128, new byte[] { 0x80, 0x01 })]
    [InlineData(16383, new byte[] { 0xFF, 0x7F })]
    [InlineData(16384, new byte[] { 0x80, 0x80, 0x01 })]
    [InlineData(2097151, new byte[] { 0xFF, 0xFF, 0x7F })]
    [InlineData(2097152, new byte[] { 0x80, 0x80, 0x80, 0x01 })]
    [InlineData(268435455, new byte[] { 0xFF, 0xFF, 0xFF, 0x7F })]
    public void Remaining_Length_Matches_Spec_Table(int value, byte[] encoded)
    {
        Assert.Equal(encoded, MqttCodec.EncodeRemainingLength(value));
        Assert.True(MqttCodec.TryDecodeRemainingLength(encoded, 0, encoded.Length, out int v, out int used));
        Assert.Equal(value, v);
        Assert.Equal(encoded.Length, used);
        // Any prefix of a multi-byte length is "need more bytes", not an error.
        for (int n = 0; n < encoded.Length; n++) Assert.False(MqttCodec.TryDecodeRemainingLength(encoded, 0, n, out _, out _));
    }

    [Fact]
    public void Remaining_Length_Out_Of_Range_Or_Five_Bytes_Is_Refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MqttCodec.EncodeRemainingLength(268435456));
        Assert.Throws<ArgumentOutOfRangeException>(() => MqttCodec.EncodeRemainingLength(-1));
        Assert.Throws<MqttProtocolException>(() => MqttCodec.TryDecodeRemainingLength(B(0xFF, 0xFF, 0xFF, 0xFF, 0x01), 0, 5, out _, out _));
    }

    [Fact]
    public void Connect_Variable_Header_Matches_Spec_Example()
    {
        // §3.1.2.10 Figure 3.6: protocol "MQTT", level 4, flags 0xCE (user, password, will QoS 1, will, clean), keep alive 10.
        var wire = MqttCodec.Encode(new MqttConnectPacket
        {
            ClientId = "c1", CleanSession = true, KeepAliveSeconds = 10, Username = "u", Password = Utf("p"),
            WillTopic = "w/t", WillPayload = Utf("bye"), WillQos = 1
        });
        Assert.Equal(0x10, wire[0]);
        var expectedBody = B(0x00, 0x04, 'M', 'Q', 'T', 'T', 0x04, 0xCE, 0x00, 0x0A)
            .Concat(B(0x00, 0x02, 'c', '1'))                  // client id
            .Concat(B(0x00, 0x03, 'w', '/', 't'))             // will topic
            .Concat(B(0x00, 0x03, 'b', 'y', 'e'))             // will message
            .Concat(B(0x00, 0x01, 'u'))                       // user name
            .Concat(B(0x00, 0x01, 'p')).ToArray();            // password
        Assert.Equal(expectedBody.Length, wire[1]);
        Assert.Equal(expectedBody, wire.Skip(2).ToArray());

        var c = (MqttConnectPacket)RoundTrip(wire);
        Assert.Equal("c1", c.ClientId);
        Assert.True(c.CleanSession);
        Assert.Equal(10, c.KeepAliveSeconds);
        Assert.Equal("u", c.Username);
        Assert.Equal(Utf("p"), c.Password);
        Assert.Equal("w/t", c.WillTopic);
        Assert.Equal(1, c.WillQos);
        Assert.False(c.WillRetain);
    }

    [Fact]
    public void Connect_Minimal_And_Rules()
    {
        // No will, no credentials, persistent session: flags 0x00.
        var wire = MqttCodec.Encode(new MqttConnectPacket { ClientId = "x", CleanSession = false, KeepAliveSeconds = 60 });
        Assert.Equal(B(0x10, 13, 0, 4, 'M', 'Q', 'T', 'T', 4, 0x00, 0, 60, 0, 1, 'x'), wire);
        // §3.1.2.9: a password needs a user name; §3.1.3.1: an empty client id needs a clean session.
        Assert.Throws<ArgumentException>(() => MqttCodec.Encode(new MqttConnectPacket { ClientId = "x", Password = Utf("p") }));
        Assert.Throws<ArgumentException>(() => MqttCodec.Encode(new MqttConnectPacket { ClientId = "", CleanSession = false }));
        // §3.1.2.3: the reserved flag must be zero.
        var bad = (byte[])wire.Clone(); bad[9] = 0x01;
        Assert.Throws<MqttProtocolException>(() => RoundTrip(bad));
    }

    [Theory]
    [InlineData(false, 0, new byte[] { 0x20, 0x02, 0x00, 0x00 })]
    [InlineData(true, 0, new byte[] { 0x20, 0x02, 0x01, 0x00 })]
    [InlineData(false, 4, new byte[] { 0x20, 0x02, 0x00, 0x04 })]
    [InlineData(false, 5, new byte[] { 0x20, 0x02, 0x00, 0x05 })]
    public void ConnAck_Bytes(bool sessionPresent, int code, byte[] wire)
    {
        // §3.2: session present flag and return code (4 = bad user name or password, 5 = not authorized).
        Assert.Equal(wire, MqttCodec.Encode(new MqttConnAckPacket { SessionPresent = sessionPresent, ReturnCode = (MqttConnectReturnCode)code }));
        var a = (MqttConnAckPacket)RoundTrip(wire);
        Assert.Equal(sessionPresent, a.SessionPresent);
        Assert.Equal((MqttConnectReturnCode)code, a.ReturnCode);
    }

    [Fact]
    public void Publish_Matches_Spec_Example()
    {
        // §3.3.2.3 Figure 3.11: topic "a/b", packet identifier 10, QoS 1 → header 0x32.
        var wire = MqttCodec.Encode(new MqttPublishPacket { Topic = "a/b", PacketId = 10, Qos = 1, Payload = Utf("hi") });
        Assert.Equal(B(0x32, 9, 0x00, 0x03, 'a', '/', 'b', 0x00, 0x0A, 'h', 'i'), wire);
        var p = (MqttPublishPacket)RoundTrip(wire);
        Assert.Equal("a/b", p.Topic); Assert.Equal(10, p.PacketId); Assert.Equal(1, p.Qos); Assert.Equal(Utf("hi"), p.Payload);

        // QoS 0 has no packet identifier; DUP (0x08) and RETAIN (0x01) flags.
        Assert.Equal(B(0x31, 5, 0, 3, 'a', '/', 'b'), MqttCodec.Encode(new MqttPublishPacket { Topic = "a/b", Retain = true }));
        Assert.Equal(0x3A, MqttCodec.Encode(new MqttPublishPacket { Topic = "a/b", Qos = 1, PacketId = 1, Dup = true })[0]);
    }

    [Fact]
    public void Publish_Rules_Are_Enforced()
    {
        Assert.Throws<ArgumentException>(() => MqttCodec.Encode(new MqttPublishPacket { Topic = "a/+" }));        // §3.3.2.1 no wildcards
        Assert.Throws<ArgumentException>(() => MqttCodec.Encode(new MqttPublishPacket { Topic = "a", Qos = 1 }));  // QoS 1 needs an id
        Assert.Throws<MqttProtocolException>(() => RoundTrip(B(0x36, 3, 0, 1, 'a')));                               // §3.3.1.2 QoS 3
        Assert.Throws<MqttProtocolException>(() => RoundTrip(B(0x38, 3, 0, 1, 'a')));                               // §3.3.1.1 DUP on QoS 0
        Assert.Throws<MqttProtocolException>(() => RoundTrip(B(0x30, 3, 0, 1, '#')));                               // wildcard on the wire
        Assert.Throws<MqttProtocolException>(() => RoundTrip(B(0x32, 5, 0, 1, 'a', 0, 0)));                         // packet id 0
    }

    [Fact]
    public void Large_Payload_Uses_Multi_Byte_Length()
    {
        var payload = new byte[20000];
        new Random(1).NextBytes(payload);
        var wire = MqttCodec.Encode(new MqttPublishPacket { Topic = "t", Payload = payload });
        int remaining = 2 + 1 + payload.Length;                       // 20003 → three length bytes
        Assert.Equal(MqttCodec.EncodeRemainingLength(remaining), wire.Skip(1).Take(3).ToArray());
        Assert.Equal(payload, ((MqttPublishPacket)RoundTrip(wire)).Payload);
    }

    [Fact]
    public void Acks_Match_Spec()
    {
        Assert.Equal(B(0x40, 0x02, 0x00, 0x0A), MqttCodec.Encode(new MqttAckPacket(MqttPacketType.PubAck, 10)));    // §3.4
        Assert.Equal(B(0xB0, 0x02, 0x00, 0x0A), MqttCodec.Encode(new MqttAckPacket(MqttPacketType.UnsubAck, 10)));  // §3.11
        Assert.Equal(B(0x62, 0x02, 0x00, 0x0A), MqttCodec.Encode(new MqttAckPacket(MqttPacketType.PubRel, 10)));    // §3.6 flags 0010
        Assert.Equal(10, ((MqttAckPacket)RoundTrip(B(0x40, 0x02, 0x00, 0x0A))).PacketId);
        Assert.Throws<MqttProtocolException>(() => RoundTrip(B(0x60, 0x02, 0x00, 0x0A)));                            // PUBREL with flags 0
    }

    [Fact]
    public void Subscribe_Matches_Spec_Example()
    {
        // §3.8.3.1 Figure 3.22: packet id 10, "a/b" QoS 1, "c/d" QoS 2; fixed header flags 0010 (§3.8.1).
        var s = new MqttSubscribePacket { PacketId = 10 };
        s.Filters.Add(("a/b", 1)); s.Filters.Add(("c/d", 2));
        var wire = MqttCodec.Encode(s);
        Assert.Equal(B(0x82, 14, 0x00, 0x0A, 0x00, 0x03, 'a', '/', 'b', 0x01, 0x00, 0x03, 'c', '/', 'd', 0x02), wire);
        var d = (MqttSubscribePacket)RoundTrip(wire);
        Assert.Equal(new[] { ("a/b", 1), ("c/d", 2) }, d.Filters);
        // Reserved flags other than 0010 are malformed (§3.8.1).
        var bad = (byte[])wire.Clone(); bad[0] = 0x80;
        Assert.Throws<MqttProtocolException>(() => RoundTrip(bad));
    }

    [Fact]
    public void SubAck_Matches_Spec_Example()
    {
        // §3.9.3 Figure 3.26: success QoS 0, 1, 2 and failure 0x80.
        var a = new MqttSubAckPacket { PacketId = 10 };
        a.ReturnCodes.AddRange(new byte[] { 0x00, 0x01, 0x02, 0x80 });
        var wire = MqttCodec.Encode(a);
        Assert.Equal(B(0x90, 6, 0x00, 0x0A, 0x00, 0x01, 0x02, 0x80), wire);
        Assert.Equal(new byte[] { 0, 1, 2, 0x80 }, ((MqttSubAckPacket)RoundTrip(wire)).ReturnCodes);
        Assert.Throws<MqttProtocolException>(() => RoundTrip(B(0x90, 3, 0, 10, 0x03)));                 // §3.9.3 reserved code
    }

    [Fact]
    public void Unsubscribe_Matches_Spec_Example()
    {
        // §3.10.3.1 Figure 3.30: packet id 10, "a/b", "c/d".
        var u = new MqttUnsubscribePacket { PacketId = 10 };
        u.Filters.Add("a/b"); u.Filters.Add("c/d");
        var wire = MqttCodec.Encode(u);
        Assert.Equal(B(0xA2, 12, 0x00, 0x0A, 0x00, 0x03, 'a', '/', 'b', 0x00, 0x03, 'c', '/', 'd'), wire);
        Assert.Equal(new[] { "a/b", "c/d" }, ((MqttUnsubscribePacket)RoundTrip(wire)).Filters);
    }

    [Fact]
    public void Ping_And_Disconnect_Are_Two_Bytes()
    {
        Assert.Equal(B(0xC0, 0x00), MqttCodec.Encode(MqttEmptyPacket.PingReq));      // §3.12
        Assert.Equal(B(0xD0, 0x00), MqttCodec.Encode(MqttEmptyPacket.PingResp));     // §3.13
        Assert.Equal(B(0xE0, 0x00), MqttCodec.Encode(MqttEmptyPacket.Disconnect));   // §3.14
        Assert.Same(MqttEmptyPacket.PingResp, RoundTrip(B(0xD0, 0x00)));
        Assert.Throws<MqttProtocolException>(() => RoundTrip(B(0xD0, 0x01, 0x00)));  // trailing byte
        Assert.Throws<MqttProtocolException>(() => RoundTrip(B(0x00, 0x00)));        // reserved type 0
    }

    [Fact]
    public void Reader_Reassembles_Packets_Split_Anywhere()
    {
        var p1 = MqttCodec.Encode(new MqttPublishPacket { Topic = "x/y", Qos = 1, PacketId = 7, Payload = new byte[300] });
        var p2 = MqttCodec.Encode(MqttEmptyPacket.PingResp);
        var all = p1.Concat(p2).ToArray();
        var r = new MqttPacketReader();
        var got = new System.Collections.Generic.List<MqttPacket>();
        foreach (var b in all)
        {
            r.Feed(new[] { b }, 0, 1);
            while (r.TryRead(out var p)) got.Add(p);
        }
        Assert.Equal(2, got.Count);
        Assert.Equal(300, ((MqttPublishPacket)got[0]).Payload.Length);
        Assert.Equal(MqttPacketType.PingResp, got[1].Type);
    }

    [Fact]
    public void Reader_Refuses_Oversized_Packets()
    {
        var r = new MqttPacketReader(maxPacketSize: 100);
        var wire = MqttCodec.Encode(new MqttPublishPacket { Topic = "t", Payload = new byte[200] });
        r.Feed(wire, 0, 4);
        Assert.Throws<MqttProtocolException>(() => r.TryRead(out _));
    }

    [Theory]
    // §4.7.1.2 and §4.7.1.3 examples.
    [InlineData("sport/tennis/player1/#", "sport/tennis/player1", true)]
    [InlineData("sport/tennis/player1/#", "sport/tennis/player1/ranking", true)]
    [InlineData("sport/tennis/player1/#", "sport/tennis/player1/score/wimbledon", true)]
    [InlineData("sport/#", "sport", true)]
    [InlineData("#", "any/thing", true)]
    [InlineData("sport/tennis/+", "sport/tennis/player1", true)]
    [InlineData("sport/tennis/+", "sport/tennis/player1/ranking", false)]
    [InlineData("sport/+", "sport", false)]
    [InlineData("sport/+", "sport/", true)]
    [InlineData("+/+", "/finance", true)]
    [InlineData("/+", "/finance", true)]
    [InlineData("+", "/finance", false)]
    // §4.7.2: $-topics are not matched by a leading wildcard.
    [InlineData("#", "$SYS/broker/load", false)]
    [InlineData("+/monitor/Clients", "$SYS/monitor/Clients", false)]
    [InlineData("$SYS/#", "$SYS/broker/load", true)]
    [InlineData("$SYS/monitor/+", "$SYS/monitor/Clients", true)]
    public void Topic_Matching_Follows_Spec_Examples(string filter, string topic, bool matches)
        => Assert.Equal(matches, MqttTopic.Matches(filter, topic));

    [Theory]
    [InlineData("sport/tennis#")]
    [InlineData("sport/tennis/#/ranking")]
    [InlineData("sport+")]
    [InlineData("")]
    public void Invalid_Filters_Are_Refused(string filter)
        => Assert.Throws<ArgumentException>(() => MqttTopic.ValidateFilter(filter));

    [Theory]
    [InlineData("+")]
    [InlineData("#")]
    [InlineData("+/tennis/#")]
    [InlineData("sport/+/player1")]
    public void Valid_Filters_Are_Accepted(string filter) => MqttTopic.ValidateFilter(filter);

    [Fact]
    public void Endpoints_Parse_With_Default_Ports()
    {
        var a = MqttEndpoint.Parse("mqtt://broker");
        Assert.Equal(("broker", 1883, false, false), (a.Host, a.Port, a.Tls, a.WebSocket));
        var b = MqttEndpoint.Parse("mqtts://broker:9999");
        Assert.Equal(("broker", 9999, true), (b.Host, b.Port, b.Tls));
        var c = MqttEndpoint.Parse("mqtt+ws://localhost:9001");
        Assert.Equal("ws://localhost:9001/mqtt", c.WebSocketUrl);
        Assert.Equal("wss://h:443/ws", MqttEndpoint.Parse("mqtt+wss://h/ws").WebSocketUrl);
        Assert.Throws<ArgumentException>(() => MqttEndpoint.Parse("mqtt://user:pw@broker"));   // secrets belong in the credential store
    }
}
