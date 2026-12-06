using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace AroAro.DataCore.Serialization
{
    /// <summary>Kind of a <see cref="JsonNode"/>.</summary>
    public enum JsonKind
    {
        Null,
        Boolean,
        Number,
        String,
        Array,
        Object
    }

    /// <summary>
    /// A JSON value. Core cannot rely on System.Text.Json (Unity does not ship it), and every
    /// portable artifact — schemas, query plans, project manifests — is JSON, so Core carries
    /// this small document model.
    /// </summary>
    /// <remarks>
    /// Numbers keep their original text, so 64-bit integers and decimals round-trip exactly;
    /// convert with <see cref="AsInt64"/>, <see cref="AsDecimal"/> or <see cref="AsDouble"/>.
    /// Object members keep insertion order, so output is deterministic.
    /// </remarks>
    public sealed class JsonNode
    {
        private readonly bool _bool;
        private readonly string _text;
        private readonly List<JsonNode> _items;
        private readonly List<KeyValuePair<string, JsonNode>> _members;

        private JsonNode(JsonKind kind, bool b = false, string text = null,
            List<JsonNode> items = null, List<KeyValuePair<string, JsonNode>> members = null)
        {
            Kind = kind;
            _bool = b;
            _text = text;
            _items = items;
            _members = members;
        }

        public JsonKind Kind { get; }

        public static readonly JsonNode Null = new JsonNode(JsonKind.Null);
        public static readonly JsonNode True = new JsonNode(JsonKind.Boolean, true);
        public static readonly JsonNode False = new JsonNode(JsonKind.Boolean, false);

        public static JsonNode From(bool value) => value ? True : False;
        public static JsonNode From(string value) => value == null ? Null : new JsonNode(JsonKind.String, text: value);
        public static JsonNode From(long value) => new JsonNode(JsonKind.Number, text: value.ToString(CultureInfo.InvariantCulture));
        public static JsonNode From(ulong value) => new JsonNode(JsonKind.Number, text: value.ToString(CultureInfo.InvariantCulture));
        public static JsonNode From(decimal value) => new JsonNode(JsonKind.Number, text: value.ToString(CultureInfo.InvariantCulture));

        /// <summary>A finite double. NaN and infinities have no JSON form and are rejected.</summary>
        public static JsonNode From(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new ArgumentException("JSON cannot represent NaN or infinity.", nameof(value));
            return new JsonNode(JsonKind.Number, text: value.ToString("R", CultureInfo.InvariantCulture));
        }

        /// <summary>Creates a number from already-valid JSON number text.</summary>
        public static JsonNode Number(string text)
        {
            if (!IsNumberText(text)) throw new FormatException($"'{text}' is not a JSON number.");
            return new JsonNode(JsonKind.Number, text: text);
        }

        public static JsonNode Array(IEnumerable<JsonNode> items = null)
            => new JsonNode(JsonKind.Array, items: items?.Select(i => i ?? Null).ToList() ?? new List<JsonNode>());

        public static JsonNode Object() => new JsonNode(JsonKind.Object, members: new List<KeyValuePair<string, JsonNode>>());

        // ── Reading ────────────────────────────────────────────────

        public bool IsNull => Kind == JsonKind.Null;

        public bool AsBoolean() => Kind == JsonKind.Boolean ? _bool : throw WrongKind(JsonKind.Boolean);

        public string AsString() => Kind == JsonKind.String ? _text : throw WrongKind(JsonKind.String);

        /// <summary>The number's original text.</summary>
        public string NumberText => Kind == JsonKind.Number ? _text : throw WrongKind(JsonKind.Number);

        public long AsInt64() => long.Parse(NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture);

        public int AsInt32() => int.Parse(NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture);

        public ulong AsUInt64() => ulong.Parse(NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture);

        public decimal AsDecimal() => decimal.Parse(NumberText, NumberStyles.Float, CultureInfo.InvariantCulture);

        public double AsDouble() => double.Parse(NumberText, NumberStyles.Float, CultureInfo.InvariantCulture);

        public IReadOnlyList<JsonNode> Items => Kind == JsonKind.Array ? _items : throw WrongKind(JsonKind.Array);

        public IReadOnlyList<KeyValuePair<string, JsonNode>> Members
            => Kind == JsonKind.Object ? _members : throw WrongKind(JsonKind.Object);

        /// <summary>Member value, or <c>null</c> (not <see cref="Null"/>) when absent.</summary>
        public JsonNode this[string name]
        {
            get
            {
                foreach (var m in Members)
                    if (m.Key == name) return m.Value;
                return null;
            }
        }

        public bool Has(string name) => this[name] != null;

        /// <summary>Member that must be present.</summary>
        public JsonNode Required(string name)
            => this[name] ?? throw new FormatException($"Missing required JSON member '{name}'.");

        public string GetString(string name, string fallback = null)
        {
            var n = this[name];
            return n == null || n.IsNull ? fallback : n.AsString();
        }

        public bool GetBoolean(string name, bool fallback = false)
        {
            var n = this[name];
            return n == null || n.IsNull ? fallback : n.AsBoolean();
        }

        public long GetInt64(string name, long fallback = 0)
        {
            var n = this[name];
            return n == null || n.IsNull ? fallback : n.AsInt64();
        }

        // ── Building ───────────────────────────────────────────────

        /// <summary>Adds or replaces a member; returns this object for chaining.</summary>
        public JsonNode Set(string name, JsonNode value)
        {
            var members = Members as List<KeyValuePair<string, JsonNode>>;
            value ??= Null;
            for (int i = 0; i < members.Count; i++)
            {
                if (members[i].Key == name)
                {
                    members[i] = new KeyValuePair<string, JsonNode>(name, value);
                    return this;
                }
            }
            members.Add(new KeyValuePair<string, JsonNode>(name, value));
            return this;
        }

        public JsonNode Set(string name, string value) => Set(name, From(value));
        public JsonNode Set(string name, bool value) => Set(name, From(value));
        public JsonNode Set(string name, long value) => Set(name, From(value));

        /// <summary>Sets the member only when the value is not null/default.</summary>
        public JsonNode SetIf(string name, string value) => value == null ? this : Set(name, value);

        public JsonNode Add(JsonNode item)
        {
            ((List<JsonNode>)Items).Add(item ?? Null);
            return this;
        }

        private InvalidOperationException WrongKind(JsonKind expected)
            => new InvalidOperationException($"JSON value is {Kind}, not {expected}.");

        // ── Text ───────────────────────────────────────────────────

        public override string ToString() => ToJson(indented: false);

        public string ToJson(bool indented = false)
        {
            var sb = new StringBuilder();
            Write(sb, indented, 0);
            return sb.ToString();
        }

        private void Write(StringBuilder sb, bool indented, int depth)
        {
            switch (Kind)
            {
                case JsonKind.Null: sb.Append("null"); break;
                case JsonKind.Boolean: sb.Append(_bool ? "true" : "false"); break;
                case JsonKind.Number: sb.Append(_text); break;
                case JsonKind.String: WriteString(sb, _text); break;
                case JsonKind.Array:
                    if (_items.Count == 0) { sb.Append("[]"); break; }
                    sb.Append('[');
                    for (int i = 0; i < _items.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        NewLine(sb, indented, depth + 1);
                        _items[i].Write(sb, indented, depth + 1);
                    }
                    NewLine(sb, indented, depth);
                    sb.Append(']');
                    break;
                case JsonKind.Object:
                    if (_members.Count == 0) { sb.Append("{}"); break; }
                    sb.Append('{');
                    for (int i = 0; i < _members.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        NewLine(sb, indented, depth + 1);
                        WriteString(sb, _members[i].Key);
                        sb.Append(indented ? ": " : ":");
                        _members[i].Value.Write(sb, indented, depth + 1);
                    }
                    NewLine(sb, indented, depth);
                    sb.Append('}');
                    break;
            }
        }

        private static void NewLine(StringBuilder sb, bool indented, int depth)
        {
            if (!indented) return;
            sb.Append('\n');
            sb.Append(' ', depth * 2);
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // ── Parsing ────────────────────────────────────────────────

        public static JsonNode Parse(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            var parser = new Parser(text);
            var node = parser.ParseValue(0);
            parser.SkipWhitespace();
            if (!parser.AtEnd) throw parser.Error("Unexpected text after the JSON value");
            return node;
        }

        private static bool IsNumberText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            var p = new Parser(text);
            try
            {
                var n = p.ParseValue(0);
                p.SkipWhitespace();
                return n.Kind == JsonKind.Number && p.AtEnd;
            }
            catch (FormatException) { return false; }
        }

        private sealed class Parser
        {
            private const int MaxDepth = 256;
            private readonly string _s;
            private int _i;

            public Parser(string s) { _s = s; }

            public bool AtEnd => _i >= _s.Length;

            public FormatException Error(string message) => new FormatException($"{message} at position {_i}.");

            public void SkipWhitespace()
            {
                while (_i < _s.Length && (_s[_i] == ' ' || _s[_i] == '\t' || _s[_i] == '\n' || _s[_i] == '\r')) _i++;
            }

            public JsonNode ParseValue(int depth)
            {
                if (depth > MaxDepth) throw Error("JSON nested too deeply");
                SkipWhitespace();
                if (AtEnd) throw Error("Unexpected end of JSON");
                char c = _s[_i];
                switch (c)
                {
                    case '{': return ParseObject(depth);
                    case '[': return ParseArray(depth);
                    case '"': return From(ParseString());
                    case 't': Expect("true"); return True;
                    case 'f': Expect("false"); return False;
                    case 'n': Expect("null"); return Null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                        throw Error($"Unexpected character '{c}'");
                }
            }

            private void Expect(string word)
            {
                if (string.CompareOrdinal(_s, _i, word, 0, word.Length) != 0) throw Error($"Expected '{word}'");
                _i += word.Length;
            }

            private JsonNode ParseObject(int depth)
            {
                _i++; // {
                var obj = Object();
                SkipWhitespace();
                if (!AtEnd && _s[_i] == '}') { _i++; return obj; }
                while (true)
                {
                    SkipWhitespace();
                    if (AtEnd || _s[_i] != '"') throw Error("Expected a member name");
                    string name = ParseString();
                    SkipWhitespace();
                    if (AtEnd || _s[_i] != ':') throw Error("Expected ':'");
                    _i++;
                    var value = ParseValue(depth + 1);
                    if (obj.Has(name)) throw Error($"Duplicate member '{name}'");
                    obj.Set(name, value);
                    SkipWhitespace();
                    if (AtEnd) throw Error("Unterminated object");
                    if (_s[_i] == ',') { _i++; continue; }
                    if (_s[_i] == '}') { _i++; return obj; }
                    throw Error("Expected ',' or '}'");
                }
            }

            private JsonNode ParseArray(int depth)
            {
                _i++; // [
                var arr = Array();
                SkipWhitespace();
                if (!AtEnd && _s[_i] == ']') { _i++; return arr; }
                while (true)
                {
                    arr.Add(ParseValue(depth + 1));
                    SkipWhitespace();
                    if (AtEnd) throw Error("Unterminated array");
                    if (_s[_i] == ',') { _i++; continue; }
                    if (_s[_i] == ']') { _i++; return arr; }
                    throw Error("Expected ',' or ']'");
                }
            }

            private string ParseString()
            {
                _i++; // opening quote
                var sb = new StringBuilder();
                while (true)
                {
                    if (AtEnd) throw Error("Unterminated string");
                    char c = _s[_i++];
                    if (c == '"') return sb.ToString();
                    if (c < 0x20) throw Error("Control character in string");
                    if (c != '\\') { sb.Append(c); continue; }
                    if (AtEnd) throw Error("Unterminated escape");
                    char e = _s[_i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (_i + 4 > _s.Length) throw Error("Bad \\u escape");
                            int code = 0;
                            for (int k = 0; k < 4; k++)
                            {
                                char h = _s[_i + k];
                                int hv = h >= '0' && h <= '9' ? h - '0' : h >= 'a' && h <= 'f' ? h - 'a' + 10 : h >= 'A' && h <= 'F' ? h - 'A' + 10 : -1;
                                if (hv < 0) throw Error("Bad \\u escape");
                                code = code * 16 + hv;
                            }
                            sb.Append((char)code);
                            _i += 4;
                            break;
                        default: throw Error($"Bad escape '\\{e}'");
                    }
                }
            }

            private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

            private JsonNode ParseNumber()
            {
                int start = _i;
                if (_s[_i] == '-') _i++;
                if (AtEnd) throw Error("Bad number");
                if (_s[_i] == '0') _i++;
                else if (_s[_i] >= '1' && _s[_i] <= '9') { while (!AtEnd && IsAsciiDigit(_s[_i])) _i++; }
                else throw Error("Bad number");
                if (!AtEnd && _s[_i] == '.')
                {
                    _i++;
                    if (AtEnd || !IsAsciiDigit(_s[_i])) throw Error("Bad number");
                    while (!AtEnd && IsAsciiDigit(_s[_i])) _i++;
                }
                if (!AtEnd && (_s[_i] == 'e' || _s[_i] == 'E'))
                {
                    _i++;
                    if (!AtEnd && (_s[_i] == '+' || _s[_i] == '-')) _i++;
                    if (AtEnd || !IsAsciiDigit(_s[_i])) throw Error("Bad number");
                    while (!AtEnd && IsAsciiDigit(_s[_i])) _i++;
                }
                return new JsonNode(JsonKind.Number, text: _s.Substring(start, _i - start));
            }
        }
    }
}
