using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AroAro.DataCore.Connectivity
{
    /// <summary>MQTT 3.1.1 control packet types (spec §2.2.1).</summary>
    public enum MqttPacketType : byte
    {
        Connect = 1, ConnAck = 2, Publish = 3, PubAck = 4, PubRec = 5, PubRel = 6, PubComp = 7,
        Subscribe = 8, SubAck = 9, Unsubscribe = 10, UnsubAck = 11, PingReq = 12, PingResp = 13, Disconnect = 14
    }

    /// <summary>CONNACK return codes (spec §3.2.2.3).</summary>
    public enum MqttConnectReturnCode : byte
    {
        Accepted = 0,
        UnacceptableProtocolVersion = 1,
        IdentifierRejected = 2,
        ServerUnavailable = 3,
        BadUsernameOrPassword = 4,
        NotAuthorized = 5
    }

    /// <summary>An MQTT control packet. Encode with <see cref="MqttCodec.Encode"/>, decode with <see cref="MqttPacketReader"/>.</summary>
    public abstract class MqttPacket
    {
        public abstract MqttPacketType Type { get; }
    }

    public sealed class MqttConnectPacket : MqttPacket
    {
        public override MqttPacketType Type => MqttPacketType.Connect;
        public string ClientId { get; set; } = "";
        public bool CleanSession { get; set; } = true;
        /// <summary>Seconds; 0 turns keep-alive off.</summary>
        public ushort KeepAliveSeconds { get; set; } = 60;
        public string Username { get; set; }
        public byte[] Password { get; set; }
        public string WillTopic { get; set; }
        public byte[] WillPayload { get; set; }
        public int WillQos { get; set; }
        public bool WillRetain { get; set; }
    }

    public sealed class MqttConnAckPacket : MqttPacket
    {
        public override MqttPacketType Type => MqttPacketType.ConnAck;
        public bool SessionPresent { get; set; }
        public MqttConnectReturnCode ReturnCode { get; set; }
    }

    public sealed class MqttPublishPacket : MqttPacket
    {
        public override MqttPacketType Type => MqttPacketType.Publish;
        public string Topic { get; set; }
        public byte[] Payload { get; set; } = Array.Empty<byte>();
        public int Qos { get; set; }
        public bool Retain { get; set; }
        public bool Dup { get; set; }
        /// <summary>Only for QoS 1 and 2 (non-zero).</summary>
        public ushort PacketId { get; set; }
    }

    /// <summary>A packet that is only a packet identifier: PUBACK, PUBREC, PUBREL, PUBCOMP, UNSUBACK.</summary>
    public sealed class MqttAckPacket : MqttPacket
    {
        private readonly MqttPacketType _type;
        public MqttAckPacket(MqttPacketType type, ushort packetId)
        {
            if (type != MqttPacketType.PubAck && type != MqttPacketType.PubRec && type != MqttPacketType.PubRel && type != MqttPacketType.PubComp && type != MqttPacketType.UnsubAck)
                throw new ArgumentException("Not an identifier-only packet: " + type, nameof(type));
            _type = type; PacketId = packetId;
        }
        public override MqttPacketType Type => _type;
        public ushort PacketId { get; }
    }

    public sealed class MqttSubscribePacket : MqttPacket
    {
        public override MqttPacketType Type => MqttPacketType.Subscribe;
        public ushort PacketId { get; set; }
        public List<(string Filter, int Qos)> Filters { get; } = new List<(string, int)>();
    }

    public sealed class MqttSubAckPacket : MqttPacket
    {
        /// <summary>SUBACK return code for a refused filter.</summary>
        public const byte Failure = 0x80;
        public override MqttPacketType Type => MqttPacketType.SubAck;
        public ushort PacketId { get; set; }
        public List<byte> ReturnCodes { get; } = new List<byte>();
    }

    public sealed class MqttUnsubscribePacket : MqttPacket
    {
        public override MqttPacketType Type => MqttPacketType.Unsubscribe;
        public ushort PacketId { get; set; }
        public List<string> Filters { get; } = new List<string>();
    }

    /// <summary>PINGREQ, PINGRESP, DISCONNECT: a fixed header and nothing else.</summary>
    public sealed class MqttEmptyPacket : MqttPacket
    {
        public static readonly MqttEmptyPacket PingReq = new MqttEmptyPacket(MqttPacketType.PingReq);
        public static readonly MqttEmptyPacket PingResp = new MqttEmptyPacket(MqttPacketType.PingResp);
        public static readonly MqttEmptyPacket Disconnect = new MqttEmptyPacket(MqttPacketType.Disconnect);
        private readonly MqttPacketType _type;
        private MqttEmptyPacket(MqttPacketType type) { _type = type; }
        public override MqttPacketType Type => _type;
    }

    /// <summary>A packet or field that breaks the MQTT 3.1.1 rules (the connection must be closed).</summary>
    public sealed class MqttProtocolException : IOException
    {
        public MqttProtocolException(string message) : base("MQTT: " + message) { }
    }

    /// <summary>
    /// MQTT 3.1.1 encoding (OASIS standard, 2014): bytes only, no I/O. Remaining length is the
    /// variable-length integer of spec §2.2.3; strings are UTF-8 with a two-byte length (§1.5.3).
    /// </summary>
    public static class MqttCodec
    {
        /// <summary>The largest remaining length the encoding can carry (268,435,455).</summary>
        public const int MaxRemainingLength = 268_435_455;

        public static byte[] EncodeRemainingLength(int value)
        {
            if (value < 0 || value > MaxRemainingLength) throw new ArgumentOutOfRangeException(nameof(value), "MQTT remaining length must be 0…268435455.");
            var bytes = new List<byte>(4);
            do
            {
                byte b = (byte)(value % 128);
                value /= 128;
                if (value > 0) b |= 0x80;
                bytes.Add(b);
            } while (value > 0);
            return bytes.ToArray();
        }

        /// <summary>
        /// Decodes a remaining length at <paramref name="offset"/>. False when more bytes are needed;
        /// a fifth length byte is malformed (§2.2.3) and throws.
        /// </summary>
        public static bool TryDecodeRemainingLength(byte[] buffer, int offset, int count, out int value, out int consumed)
        {
            value = 0; consumed = 0;
            int multiplier = 1;
            for (int i = 0; i < 4; i++)
            {
                if (i >= count) return false;
                byte b = buffer[offset + i];
                value += (b & 0x7F) * multiplier;
                consumed = i + 1;
                if ((b & 0x80) == 0) return true;
                multiplier *= 128;
            }
            throw new MqttProtocolException("malformed remaining length (more than four bytes).");
        }

        public static byte[] Encode(MqttPacket packet)
        {
            if (packet == null) throw new ArgumentNullException(nameof(packet));
            var body = new MemoryStream();
            byte flags = 0;
            switch (packet)
            {
                case MqttConnectPacket c:
                    WriteString(body, "MQTT");
                    body.WriteByte(4);   // protocol level 3.1.1
                    if (c.WillQos < 0 || c.WillQos > 2) throw new ArgumentException("Will QoS must be 0, 1 or 2.");
                    if (c.Password != null && c.Username == null) throw new ArgumentException("MQTT 3.1.1 allows a password only with a user name (§3.1.2.9).");
                    bool will = c.WillTopic != null;
                    if (will) MqttTopic.ValidateName(c.WillTopic);
                    byte cf = 0;
                    if (c.CleanSession) cf |= 0x02;
                    if (will) cf |= (byte)(0x04 | (c.WillQos << 3) | (c.WillRetain ? 0x20 : 0));
                    if (c.Password != null) cf |= 0x40;
                    if (c.Username != null) cf |= 0x80;
                    body.WriteByte(cf);
                    WriteUInt16(body, c.KeepAliveSeconds);
                    if (string.IsNullOrEmpty(c.ClientId) && !c.CleanSession) throw new ArgumentException("An empty client id needs a clean session (§3.1.3.1).");
                    WriteString(body, c.ClientId ?? "");
                    if (will) { WriteString(body, c.WillTopic); WriteBinary(body, c.WillPayload ?? Array.Empty<byte>()); }
                    if (c.Username != null) WriteString(body, c.Username);
                    if (c.Password != null) WriteBinary(body, c.Password);
                    break;
                case MqttConnAckPacket a:
                    body.WriteByte((byte)(a.SessionPresent ? 1 : 0));
                    body.WriteByte((byte)a.ReturnCode);
                    break;
                case MqttPublishPacket p:
                    if (p.Qos < 0 || p.Qos > 2) throw new ArgumentException("QoS must be 0, 1 or 2.");
                    MqttTopic.ValidateName(p.Topic);
                    flags = (byte)((p.Dup ? 0x08 : 0) | (p.Qos << 1) | (p.Retain ? 0x01 : 0));
                    WriteString(body, p.Topic);
                    if (p.Qos > 0)
                    {
                        if (p.PacketId == 0) throw new ArgumentException("A QoS 1 or 2 PUBLISH needs a non-zero packet identifier.");
                        WriteUInt16(body, p.PacketId);
                    }
                    var payload = p.Payload ?? Array.Empty<byte>();
                    body.Write(payload, 0, payload.Length);
                    break;
                case MqttAckPacket k:
                    if (k.Type == MqttPacketType.PubRel) flags = 0x02;
                    WriteUInt16(body, k.PacketId);
                    break;
                case MqttSubscribePacket s:
                    flags = 0x02;
                    if (s.Filters.Count == 0) throw new ArgumentException("SUBSCRIBE needs at least one topic filter (§3.8.3).");
                    if (s.PacketId == 0) throw new ArgumentException("SUBSCRIBE needs a non-zero packet identifier.");
                    WriteUInt16(body, s.PacketId);
                    foreach (var (f, q) in s.Filters)
                    {
                        MqttTopic.ValidateFilter(f);
                        if (q < 0 || q > 2) throw new ArgumentException("QoS must be 0, 1 or 2.");
                        WriteString(body, f);
                        body.WriteByte((byte)q);
                    }
                    break;
                case MqttSubAckPacket sa:
                    WriteUInt16(body, sa.PacketId);
                    foreach (var rc in sa.ReturnCodes) body.WriteByte(rc);
                    break;
                case MqttUnsubscribePacket u:
                    flags = 0x02;
                    if (u.Filters.Count == 0) throw new ArgumentException("UNSUBSCRIBE needs at least one topic filter (§3.10.3).");
                    if (u.PacketId == 0) throw new ArgumentException("UNSUBSCRIBE needs a non-zero packet identifier.");
                    WriteUInt16(body, u.PacketId);
                    foreach (var f in u.Filters) { MqttTopic.ValidateFilter(f); WriteString(body, f); }
                    break;
                case MqttEmptyPacket _:
                    break;
                default:
                    throw new ArgumentException("Unknown packet " + packet.GetType().Name);
            }
            var len = EncodeRemainingLength((int)body.Length);
            var result = new byte[1 + len.Length + body.Length];
            result[0] = (byte)(((byte)packet.Type << 4) | flags);
            Buffer.BlockCopy(len, 0, result, 1, len.Length);
            body.Position = 0;
            body.Read(result, 1 + len.Length, (int)body.Length);
            return result;
        }

        /// <summary>Decodes one packet from its first header byte and its body (the remaining-length bytes).</summary>
        public static MqttPacket Decode(byte header, byte[] body)
        {
            var type = (MqttPacketType)(header >> 4);
            int flags = header & 0x0F;
            var r = new Reader(body);
            MqttPacket result;
            switch (type)
            {
                case MqttPacketType.Connect:
                {
                    Flags(flags, 0, type);
                    var protocol = r.String();
                    int level = r.Byte();
                    if (protocol != "MQTT" || level != 4) throw new MqttProtocolException($"unsupported protocol '{protocol}' level {level}.");
                    int cf = r.Byte();
                    if ((cf & 0x01) != 0) throw new MqttProtocolException("reserved CONNECT flag set.");
                    var c = new MqttConnectPacket { CleanSession = (cf & 0x02) != 0, KeepAliveSeconds = r.UInt16() };
                    c.ClientId = r.String();
                    if ((cf & 0x04) != 0)
                    {
                        c.WillQos = (cf >> 3) & 0x03;
                        if (c.WillQos == 3) throw new MqttProtocolException("will QoS 3.");
                        c.WillRetain = (cf & 0x20) != 0;
                        c.WillTopic = r.String();
                        c.WillPayload = r.Binary();
                    }
                    else if ((cf & 0x38) != 0) throw new MqttProtocolException("will QoS/retain set without a will.");
                    if ((cf & 0x80) != 0) c.Username = r.String();
                    if ((cf & 0x40) != 0) c.Password = r.Binary();
                    result = c;
                    break;
                }
                case MqttPacketType.ConnAck:
                {
                    Flags(flags, 0, type);
                    int ack = r.Byte();
                    if ((ack & 0xFE) != 0) throw new MqttProtocolException("reserved CONNACK flags set.");
                    result = new MqttConnAckPacket { SessionPresent = (ack & 1) != 0, ReturnCode = (MqttConnectReturnCode)r.Byte() };
                    break;
                }
                case MqttPacketType.Publish:
                {
                    int qos = (flags >> 1) & 0x03;
                    if (qos == 3) throw new MqttProtocolException("PUBLISH with QoS 3.");
                    var p = new MqttPublishPacket { Qos = qos, Dup = (flags & 0x08) != 0, Retain = (flags & 0x01) != 0, Topic = r.String() };
                    if (p.Topic.IndexOf('+') >= 0 || p.Topic.IndexOf('#') >= 0) throw new MqttProtocolException("wildcard in a PUBLISH topic name.");
                    if (qos > 0) { p.PacketId = r.UInt16(); if (p.PacketId == 0) throw new MqttProtocolException("packet identifier 0."); }
                    else if (p.Dup) throw new MqttProtocolException("DUP set on a QoS 0 PUBLISH.");
                    p.Payload = r.Rest();
                    result = p;
                    break;
                }
                case MqttPacketType.PubAck:
                case MqttPacketType.PubRec:
                case MqttPacketType.PubComp:
                case MqttPacketType.UnsubAck:
                    Flags(flags, 0, type);
                    result = new MqttAckPacket(type, r.UInt16());
                    break;
                case MqttPacketType.PubRel:
                    Flags(flags, 2, type);
                    result = new MqttAckPacket(type, r.UInt16());
                    break;
                case MqttPacketType.Subscribe:
                {
                    Flags(flags, 2, type);
                    var s = new MqttSubscribePacket { PacketId = r.UInt16() };
                    while (!r.End)
                    {
                        var f = r.String();
                        MqttTopic.ValidateFilter(f);
                        int q = r.Byte();
                        if ((q & 0xFC) != 0 || q == 3) throw new MqttProtocolException("bad requested QoS.");
                        s.Filters.Add((f, q));
                    }
                    if (s.Filters.Count == 0) throw new MqttProtocolException("SUBSCRIBE without topic filters.");
                    result = s;
                    break;
                }
                case MqttPacketType.SubAck:
                {
                    Flags(flags, 0, type);
                    var s = new MqttSubAckPacket { PacketId = r.UInt16() };
                    while (!r.End)
                    {
                        var rc = r.Byte();
                        if (rc > 2 && rc != MqttSubAckPacket.Failure) throw new MqttProtocolException("bad SUBACK return code " + rc + ".");
                        s.ReturnCodes.Add((byte)rc);
                    }
                    result = s;
                    break;
                }
                case MqttPacketType.Unsubscribe:
                {
                    Flags(flags, 2, type);
                    var u = new MqttUnsubscribePacket { PacketId = r.UInt16() };
                    while (!r.End) { var f = r.String(); MqttTopic.ValidateFilter(f); u.Filters.Add(f); }
                    if (u.Filters.Count == 0) throw new MqttProtocolException("UNSUBSCRIBE without topic filters.");
                    result = u;
                    break;
                }
                case MqttPacketType.PingReq: Flags(flags, 0, type); result = MqttEmptyPacket.PingReq; break;
                case MqttPacketType.PingResp: Flags(flags, 0, type); result = MqttEmptyPacket.PingResp; break;
                case MqttPacketType.Disconnect: Flags(flags, 0, type); result = MqttEmptyPacket.Disconnect; break;
                default: throw new MqttProtocolException("reserved packet type " + (int)type + ".");
            }
            if (!r.End) throw new MqttProtocolException($"{type} has {body.Length - r.Position} unexpected trailing bytes.");
            return result;
        }

        private static void Flags(int actual, int expected, MqttPacketType type)
        {
            if (actual != expected) throw new MqttProtocolException($"{type} with fixed-header flags {actual:X} (must be {expected:X}).");
        }

        private static void WriteUInt16(Stream s, int v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }

        private static void WriteString(Stream s, string v)
        {
            if (v.IndexOf('\0') >= 0) throw new ArgumentException("MQTT strings must not contain U+0000 (§1.5.3).");
            WriteBinary(s, Encoding.UTF8.GetBytes(v));
        }

        private static void WriteBinary(Stream s, byte[] v)
        {
            if (v.Length > 65535) throw new ArgumentException("MQTT strings and binary fields are at most 65535 bytes.");
            WriteUInt16(s, v.Length);
            s.Write(v, 0, v.Length);
        }

        private sealed class Reader
        {
            private readonly byte[] _b;
            public int Position;
            public Reader(byte[] b) { _b = b ?? Array.Empty<byte>(); }
            public bool End => Position >= _b.Length;
            private void Need(int n) { if (Position + n > _b.Length) throw new MqttProtocolException("packet shorter than its fields."); }
            public int Byte() { Need(1); return _b[Position++]; }
            public ushort UInt16() { Need(2); var v = (ushort)((_b[Position] << 8) | _b[Position + 1]); Position += 2; return v; }
            public byte[] Binary()
            {
                int n = UInt16(); Need(n);
                var v = new byte[n];
                Buffer.BlockCopy(_b, Position, v, 0, n);
                Position += n;
                return v;
            }
            public string String()
            {
                var bytes = Binary();
                string s;
                try { s = new UTF8Encoding(false, true).GetString(bytes); }
                catch (ArgumentException) { throw new MqttProtocolException("invalid UTF-8 in a string field."); }
                if (s.IndexOf('\0') >= 0) throw new MqttProtocolException("U+0000 in a string field.");
                return s;
            }
            public byte[] Rest()
            {
                var v = new byte[_b.Length - Position];
                Buffer.BlockCopy(_b, Position, v, 0, v.Length);
                Position = _b.Length;
                return v;
            }
        }
    }

    /// <summary>Reassembles packets from a byte stream that arrives in arbitrary chunks.</summary>
    public sealed class MqttPacketReader
    {
        private byte[] _buffer = new byte[1024];
        private int _start, _end;

        /// <param name="maxPacketSize">Packets larger than this are refused (protects memory; the spec allows up to 256 MB).</param>
        public MqttPacketReader(int maxPacketSize = 16 * 1024 * 1024) { MaxPacketSize = maxPacketSize; }

        public int MaxPacketSize { get; }

        /// <summary>Bytes received but not yet part of a whole packet.</summary>
        public int Buffered => _end - _start;

        public void Feed(byte[] data, int offset, int count)
        {
            if (count <= 0) return;
            if (_end + count > _buffer.Length)
            {
                int live = _end - _start;
                var target = live + count <= _buffer.Length ? _buffer : new byte[Math.Max(_buffer.Length * 2, live + count)];
                Buffer.BlockCopy(_buffer, _start, target, 0, live);
                _buffer = target; _start = 0; _end = live;
            }
            Buffer.BlockCopy(data, offset, _buffer, _end, count);
            _end += count;
        }

        public bool TryRead(out MqttPacket packet)
        {
            packet = null;
            int available = _end - _start;
            if (available < 2) return false;
            if (!MqttCodec.TryDecodeRemainingLength(_buffer, _start + 1, available - 1, out int length, out int lengthBytes)) return false;
            if (length > MaxPacketSize) throw new MqttProtocolException($"packet of {length} bytes exceeds the {MaxPacketSize}-byte limit.");
            int total = 1 + lengthBytes + length;
            if (available < total) return false;
            var body = new byte[length];
            Buffer.BlockCopy(_buffer, _start + 1 + lengthBytes, body, 0, length);
            byte header = _buffer[_start];
            _start += total;
            if (_start == _end) _start = _end = 0;
            packet = MqttCodec.Decode(header, body);
            return true;
        }
    }

    /// <summary>Topic names and filters (spec §4.7).</summary>
    public static class MqttTopic
    {
        /// <summary>A topic name to publish to: non-empty, no wildcards.</summary>
        public static void ValidateName(string topic)
        {
            if (string.IsNullOrEmpty(topic)) throw new ArgumentException("An MQTT topic name must not be empty (§4.7.3).");
            if (topic.IndexOf('+') >= 0 || topic.IndexOf('#') >= 0) throw new ArgumentException($"'{topic}': wildcards are not allowed in a topic name (§4.7.1).");
            if (topic.IndexOf('\0') >= 0) throw new ArgumentException("MQTT topics must not contain U+0000.");
        }

        /// <summary>A subscription filter: <c>+</c> fills one whole level, <c>#</c> is a whole last level.</summary>
        public static void ValidateFilter(string filter)
        {
            if (string.IsNullOrEmpty(filter)) throw new ArgumentException("An MQTT topic filter must not be empty (§4.7.3).");
            if (filter.IndexOf('\0') >= 0) throw new ArgumentException("MQTT topics must not contain U+0000.");
            var levels = filter.Split('/');
            for (int i = 0; i < levels.Length; i++)
            {
                var l = levels[i];
                if (l.IndexOf('#') >= 0 && (l != "#" || i != levels.Length - 1)) throw new ArgumentException($"'{filter}': '#' must be the whole last level (§4.7.1.2).");
                if (l.IndexOf('+') >= 0 && l != "+") throw new ArgumentException($"'{filter}': '+' must fill a whole level (§4.7.1.3).");
            }
        }

        public static bool IsFilter(string topic) => topic != null && (topic.IndexOf('+') >= 0 || topic.IndexOf('#') >= 0);

        /// <summary>
        /// Whether <paramref name="topic"/> matches <paramref name="filter"/>. <c>sport/#</c> also matches
        /// <c>sport</c>; topics starting with <c>$</c> are not matched by a leading wildcard (§4.7.2).
        /// </summary>
        public static bool Matches(string filter, string topic)
        {
            if (filter == null || topic == null) return false;
            if (topic.StartsWith("$", StringComparison.Ordinal) && (filter.StartsWith("+", StringComparison.Ordinal) || filter.StartsWith("#", StringComparison.Ordinal))) return false;
            var f = filter.Split('/'); var t = topic.Split('/');
            for (int i = 0; i < f.Length; i++)
            {
                if (f[i] == "#") return true;
                if (i >= t.Length) return false;
                if (f[i] != "+" && f[i] != t[i]) return false;
            }
            return f.Length == t.Length;
        }
    }
}
