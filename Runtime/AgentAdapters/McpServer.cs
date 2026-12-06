using System;
using System.IO;
using AroAro.DataCore.Serialization;

namespace AroAro.DataCore.Agent
{
    /// <summary>
    /// Model Context Protocol adapter (SPEC §15.3): exposes an <see cref="AgentToolbox"/> as MCP
    /// tools over JSON-RPC 2.0. It is an external access protocol only — it forwards to the
    /// toolbox and is not used by DataCore itself. Not referenced automatically; apps without AI
    /// features never load it.
    /// </summary>
    public sealed class McpServer
    {
        public const string ProtocolVersion = "2025-06-18";

        private readonly AgentToolbox _toolbox;

        public McpServer(AgentToolbox toolbox, string name = "datacore", string version = "1.0.0")
        {
            _toolbox = toolbox ?? throw new ArgumentNullException(nameof(toolbox));
            Name = name;
            Version = version;
        }

        public string Name { get; }
        public string Version { get; }

        /// <summary>Handles one JSON-RPC message. Returns the response text, or null for notifications.</summary>
        public string Handle(string message)
        {
            try { return HandleCore(message); }
            catch (Exception ex) { return Fail(JsonNode.Null, -32603, "Internal error: " + ex.Message); }
        }

        private string HandleCore(string message)
        {
            JsonNode req;
            try { req = JsonNode.Parse(message); }
            catch (FormatException ex) { return Fail(JsonNode.Null, -32700, "Parse error: " + ex.Message); }
            if (req.Kind != JsonKind.Object) return Fail(JsonNode.Null, -32600, "Invalid request.");
            var id = req["id"];
            string method = req["method"]?.Kind == JsonKind.String ? req["method"].AsString() : null;
            if (method == null) return id == null ? null : Fail(id, -32600, "Invalid request: no method.");
            if (id == null) return null; // notification (e.g. notifications/initialized)
            var p = req["params"] ?? JsonNode.Object();
            if (p.Kind != JsonKind.Object) return Fail(id, -32602, "Invalid params: expected an object.");
            switch (method)
            {
                case "initialize":
                    return Ok(id, JsonNode.Object()
                        .Set("protocolVersion", ProtocolVersion)
                        .Set("capabilities", JsonNode.Object().Set("tools", JsonNode.Object().Set("listChanged", false)))
                        .Set("serverInfo", JsonNode.Object().Set("name", Name).Set("version", Version)));
                case "ping":
                    return Ok(id, JsonNode.Object());
                case "tools/list":
                    var tools = JsonNode.Array();
                    foreach (var t in _toolbox.Tools)
                        tools.Add(JsonNode.Object().Set("name", t.Name).Set("description", t.Description ?? "").Set("inputSchema", t.InputSchema)
                            .Set("annotations", JsonNode.Object().Set("readOnlyHint", t.Effect == ToolEffect.Read).Set("destructiveHint", t.Effect == ToolEffect.Mutate)));
                    return Ok(id, JsonNode.Object().Set("tools", tools));
                case "tools/call":
                    if (p["name"]?.Kind != JsonKind.String) return Fail(id, -32602, "Invalid params: name is required.");
                    if (p["arguments"] != null && p["arguments"].Kind != JsonKind.Object) return Fail(id, -32602, "Invalid params: arguments must be an object.");
                    string reply = _toolbox.InvokeJson(p["name"].AsString(), (p["arguments"] ?? JsonNode.Object()).ToJson());
                    var parsed = JsonNode.Parse(reply);
                    bool ok = parsed["ok"].AsBoolean();
                    var text = ok ? parsed["result"].ToJson() : parsed["error"].ToJson();
                    return Ok(id, JsonNode.Object()
                        .Set("content", JsonNode.Array(new[] { JsonNode.Object().Set("type", "text").Set("text", text) }))
                        .Set("isError", !ok));
                default:
                    return Fail(id, -32601, $"Method not found: {method}");
            }
        }

        /// <summary>Serves newline-delimited JSON-RPC (MCP stdio transport) until the input ends.</summary>
        public void Run(TextReader input, TextWriter output)
        {
            string line;
            while ((line = input.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                var response = Handle(line);
                if (response == null) continue;
                output.Write(response);
                output.Write('\n');
                output.Flush();
            }
        }

        private static string Ok(JsonNode id, JsonNode result)
            => JsonNode.Object().Set("jsonrpc", "2.0").Set("id", id).Set("result", result).ToJson();

        private static string Fail(JsonNode id, int code, string message)
            => JsonNode.Object().Set("jsonrpc", "2.0").Set("id", id).Set("error", JsonNode.Object().Set("code", (long)code).Set("message", message)).ToJson();
    }
}
