using System;
using System.Collections.Generic;
using System.Globalization;

namespace AroAro.DataCore.Serialization
{
    /// <summary>
    /// Reads the block-style YAML subset used for hand-written definitions such as the schema in
    /// SPEC §5.3: nested mappings, sequences (<c>- </c>), sequences of mappings, plain and quoted
    /// scalars, inline <c>[a, b]</c> lists and <c>#</c> comments. Anchors, tags, multi-document
    /// streams, flow mappings and block scalars are rejected rather than misread.
    /// </summary>
    public static class Yaml
    {
        private sealed class Line
        {
            public int Number;
            public int Indent;
            public string Text;
        }

        public static JsonNode Parse(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            var lines = new List<Line>();
            var raw = text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < raw.Length; i++)
            {
                string l = StripComment(raw[i]);
                if (l.Trim().Length == 0) continue;
                if (l.IndexOf('\t') >= 0 && l.TrimStart(' ').StartsWith("\t", StringComparison.Ordinal)) throw Error(i + 1, "tabs are not allowed for indentation");
                string trimmed = l.TrimStart(' ');
                if (trimmed == "---" || trimmed == "...") { if (lines.Count == 0) continue; throw Error(i + 1, "multiple documents are not supported"); }
                if (trimmed.StartsWith("&", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal) || trimmed.StartsWith("!", StringComparison.Ordinal))
                    throw Error(i + 1, "anchors, aliases and tags are not supported");
                lines.Add(new Line { Number = i + 1, Indent = l.Length - trimmed.Length, Text = trimmed.TrimEnd() });
            }
            if (lines.Count == 0) return JsonNode.Null;
            int pos = 0;
            var node = ParseBlock(lines, ref pos, lines[0].Indent);
            if (pos < lines.Count) throw Error(lines[pos].Number, "unexpected indentation");
            return node;
        }

        private static JsonNode ParseBlock(List<Line> lines, ref int pos, int indent)
        {
            return lines[pos].Text.StartsWith("- ", StringComparison.Ordinal) || lines[pos].Text == "-"
                ? ParseSequence(lines, ref pos, indent)
                : ParseMapping(lines, ref pos, indent);
        }

        private static JsonNode ParseSequence(List<Line> lines, ref int pos, int indent)
        {
            var arr = JsonNode.Array();
            while (pos < lines.Count && lines[pos].Indent == indent && (lines[pos].Text.StartsWith("- ", StringComparison.Ordinal) || lines[pos].Text == "-"))
            {
                var line = lines[pos];
                string rest = line.Text.Length > 1 ? line.Text.Substring(2).TrimStart() : "";
                if (rest.Length == 0)
                {
                    pos++;
                    if (pos < lines.Count && lines[pos].Indent > indent) arr.Add(ParseBlock(lines, ref pos, lines[pos].Indent));
                    else arr.Add(JsonNode.Null);
                    continue;
                }
                int childIndent = indent + (line.Text.Length - rest.Length);
                if (IsKeyValue(rest))
                {
                    // "- key: value" starts a mapping whose further keys are indented to the first key.
                    lines[pos] = new Line { Number = line.Number, Indent = childIndent, Text = rest };
                    arr.Add(ParseMapping(lines, ref pos, childIndent));
                }
                else
                {
                    arr.Add(Scalar(rest, line.Number));
                    pos++;
                }
            }
            return arr;
        }

        private static JsonNode ParseMapping(List<Line> lines, ref int pos, int indent)
        {
            var obj = JsonNode.Object();
            while (pos < lines.Count && lines[pos].Indent == indent)
            {
                var line = lines[pos];
                if (line.Text.StartsWith("- ", StringComparison.Ordinal)) break;
                int colon = KeyColon(line.Text);
                if (colon < 0) throw Error(line.Number, "expected 'key: value'");
                string key = Unquote(line.Text.Substring(0, colon).Trim(), line.Number);
                string value = line.Text.Substring(colon + 1).Trim();
                if (obj.Has(key)) throw Error(line.Number, $"duplicate key '{key}'");
                pos++;
                if (value.Length > 0)
                {
                    if (value == "|" || value == ">" || value.StartsWith("|", StringComparison.Ordinal) || value.StartsWith(">", StringComparison.Ordinal))
                        throw Error(line.Number, "block scalars are not supported");
                    obj.Set(key, Scalar(value, line.Number));
                }
                else if (pos < lines.Count && (lines[pos].Indent > indent || (lines[pos].Indent == indent && lines[pos].Text.StartsWith("- ", StringComparison.Ordinal))))
                {
                    obj.Set(key, ParseBlock(lines, ref pos, lines[pos].Indent));
                }
                else
                {
                    obj.Set(key, JsonNode.Null);
                }
            }
            return obj;
        }

        private static bool IsKeyValue(string text) => KeyColon(text) > 0;

        /// <summary>Index of the ':' that separates key and value (followed by a space or the end), outside quotes.</summary>
        private static int KeyColon(string text)
        {
            if (text.StartsWith("[", StringComparison.Ordinal) || text.StartsWith("{", StringComparison.Ordinal)) return -1;
            char quote = '\0';
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c == '"' || c == '\'') { if (i == 0) quote = c; continue; }
                if (c == ':' && (i + 1 == text.Length || text[i + 1] == ' ')) return i;
            }
            return -1;
        }

        private static JsonNode Scalar(string text, int line)
        {
            if (text.StartsWith("{", StringComparison.Ordinal)) throw Error(line, "flow mappings are not supported");
            if (text.StartsWith("&", StringComparison.Ordinal) || text.StartsWith("*", StringComparison.Ordinal) || text.StartsWith("!", StringComparison.Ordinal))
                throw Error(line, "anchors, aliases and tags are not supported");
            if (text.StartsWith("[", StringComparison.Ordinal))
            {
                if (!text.EndsWith("]", StringComparison.Ordinal)) throw Error(line, "unterminated list");
                var arr = JsonNode.Array();
                string inner = text.Substring(1, text.Length - 2).Trim();
                if (inner.Length == 0) return arr;
                foreach (var part in SplitFlow(inner, line)) arr.Add(Scalar(part.Trim(), line));
                return arr;
            }
            if (text.StartsWith("\"", StringComparison.Ordinal) || text.StartsWith("'", StringComparison.Ordinal)) return JsonNode.From(Unquote(text, line));
            switch (text)
            {
                case "null": case "~": case "Null": case "NULL": return JsonNode.Null;
                case "true": case "True": case "TRUE": return JsonNode.True;
                case "false": case "False": case "FALSE": return JsonNode.False;
            }
            if (IsNumber(text)) return JsonNode.Number(text.StartsWith("+", StringComparison.Ordinal) ? text.Substring(1) : text);
            return JsonNode.From(text);
        }

        private static IEnumerable<string> SplitFlow(string text, int line)
        {
            var parts = new List<string>();
            int start = 0;
            char quote = '\0';
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c == '"' || c == '\'') quote = c;
                else if (c == '[' || c == '{') throw Error(line, "nested flow collections are not supported");
                else if (c == ',') { parts.Add(text.Substring(start, i - start)); start = i + 1; }
            }
            parts.Add(text.Substring(start));
            return parts;
        }

        private static bool IsNumber(string t)
        {
            var s = t.StartsWith("+", StringComparison.Ordinal) ? t.Substring(1) : t;
            if (s.Length == 0) return false;
            try { return JsonNode.Parse(s).Kind == JsonKind.Number; }
            catch (FormatException) { return false; }
        }

        private static string Unquote(string text, int line)
        {
            if (text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"') return JsonNode.Parse(text).AsString();
            if (text.Length >= 2 && text[0] == '\'' && text[text.Length - 1] == '\'') return text.Substring(1, text.Length - 2).Replace("''", "'");
            if (text.Length > 0 && (text[0] == '"' || text[0] == '\'')) throw Error(line, "unterminated quote");
            return text;
        }

        /// <summary>
        /// Removes a <c># comment</c>. A quote only opens a quoted scalar where a scalar starts
        /// (after <c>: </c>, <c>- </c>, <c>[</c>, <c>,</c> or at the start), so the apostrophe in
        /// <c>it's hot # note</c> does not hide the comment; <c>\"</c> does not end a double-quoted string.
        /// </summary>
        private static string StripComment(string line)
        {
            char quote = '\0';
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quote != '\0')
                {
                    if (quote == '"' && c == '\\') { i++; continue; }
                    if (c == quote)
                    {
                        if (quote == '\'' && i + 1 < line.Length && line[i + 1] == '\'') { i++; continue; } // '' escape
                        quote = '\0';
                    }
                    continue;
                }
                if ((c == '"' || c == '\'') && AtScalarStart(line, i)) quote = c;
                else if (c == '#' && (i == 0 || line[i - 1] == ' ')) return line.Substring(0, i);
            }
            return line;
        }

        private static bool AtScalarStart(string line, int i)
        {
            int j = i - 1;
            while (j >= 0 && line[j] == ' ') j--;
            if (j < 0) return true;
            char p = line[j];
            return p == ':' || p == '-' || p == '[' || p == ',' || p == '?';
        }

        private static FormatException Error(int line, string message)
            => new FormatException(string.Format(CultureInfo.InvariantCulture, "YAML line {0}: {1}.", line, message));
    }
}
