using System;
using Newtonsoft.Json.Linq;
using Xunit;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Tests
{
    public class EchoTool : IMcpTool
    {
        public string Name { get { return "echo"; } }
        public string Description { get { return "Echoes text."; } }
        public JObject InputSchema
        {
            get { return Schema.Object(new JObject { ["text"] = Schema.Str("Text") }, "text"); }
        }
        public ToolResult Execute(ToolContext context, JObject arguments)
        {
            return ToolResult.Ok(new JObject { ["echo"] = arguments.Str("text", true) });
        }
    }

    public class BoomTool : IMcpTool
    {
        public string Name { get { return "boom"; } }
        public string Description { get { return "Throws."; } }
        public JObject InputSchema { get { return Schema.Object(new JObject()); } }
        public ToolResult Execute(ToolContext context, JObject arguments) { throw new InvalidOperationException("kaboom"); }
    }

    public class BigTool : IMcpTool
    {
        public string Name { get { return "big"; } }
        public string Description { get { return "Big output."; } }
        public JObject InputSchema { get { return Schema.Object(new JObject()); } }
        public ToolResult Execute(ToolContext context, JObject arguments)
        {
            return ToolResult.Ok(new JObject { ["blob"] = new string('x', 300000) });
        }
    }

    public class EntityTool : IMcpTool
    {
        public string Name { get { return "retrieve"; } }
        public string Description { get { return "Shaped like retrieve."; } }
        public JObject InputSchema
        {
            get { return Schema.Object(new JObject { ["entity"] = Schema.EntityLogicalName("Table."), ["id"] = Schema.Str("Id") }, "entity", "id"); }
        }
        public ToolResult Execute(ToolContext context, JObject arguments)
        {
            return ToolResult.Ok(new JObject { ["entity"] = arguments.Str("entity", true) });
        }
    }

    public class McpHandlerTests
    {
        internal static McpHandler NewHandler(out SessionStore sessions)
        {
            sessions = new SessionStore();
            var tools = new ToolRegistry().Add(new EchoTool()).Add(new BoomTool()).Add(new BigTool()).Add(new EntityTool());
            return new McpHandler(tools, sessions, new ToolServices(), null, "test", "1.0", "hello");
        }

        private static string Init(McpHandler h, out string sessionId, string version = "2025-06-18")
        {
            var r = h.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"" + version +
                "\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"9\"}}}", null);
            sessionId = r.SessionId;
            return r.Body;
        }

        [Fact]
        public void Initialize_issues_session_and_negotiates_version()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid;
            var body = JObject.Parse(Init(h, out sid));
            Assert.False(string.IsNullOrEmpty(sid));
            Assert.Equal("2025-06-18", (string)body["result"]["protocolVersion"]);
            Assert.Equal("test", (string)body["result"]["serverInfo"]["name"]);
            Assert.Equal("t", s.Get(sid).ClientName);
        }

        [Fact]
        public void Initialize_echoes_older_supported_version_and_falls_back_for_unknown()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid;
            Assert.Equal("2024-11-05", (string)JObject.Parse(Init(h, out sid, "2024-11-05"))["result"]["protocolVersion"]);
            Assert.Equal("2025-06-18", (string)JObject.Parse(Init(h, out sid, "1999-01-01"))["result"]["protocolVersion"]);
        }

        [Fact]
        public void Calls_without_session_are_rejected()
        {
            SessionStore s; var h = NewHandler(out s);
            var r = h.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", null);
            Assert.Equal(400, r.Status);
            r = h.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", "deadbeef");
            Assert.Equal(404, r.Status);
        }

        [Fact]
        public void Notification_returns_202_and_no_body()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid; Init(h, out sid);
            var r = h.Handle("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", sid);
            Assert.Equal(202, r.Status);
            Assert.Null(r.Body);
        }

        [Fact]
        public void Ping_and_tools_list()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid; Init(h, out sid);
            var ping = JObject.Parse(h.Handle("{\"jsonrpc\":\"2.0\",\"id\":\"a\",\"method\":\"ping\"}", sid).Body);
            Assert.Equal("a", (string)ping["id"]);
            Assert.NotNull(ping["result"]);
            var list = JObject.Parse(h.Handle("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}", sid).Body);
            var tools = (JArray)list["result"]["tools"];
            Assert.Equal(4, tools.Count);
            Assert.Equal("echo", (string)tools[0]["name"]);
            Assert.Equal("object", (string)tools[0]["inputSchema"]["type"]);
        }

        [Fact]
        public void ToolCall_returns_text_and_structured_content()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid; Init(h, out sid);
            var res = JObject.Parse(h.Handle(
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"echo\",\"arguments\":{\"text\":\"hi\"}}}", sid).Body)["result"];
            Assert.False((bool)res["isError"]);
            Assert.Equal("hi", (string)res["structuredContent"]["echo"]);
            Assert.Contains("hi", (string)res["content"][0]["text"]);
        }

        [Fact]
        public void ToolException_and_crash_become_isError_not_protocol_errors()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid; Init(h, out sid);
            var missing = JObject.Parse(h.Handle(
                "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"echo\",\"arguments\":{}}}", sid).Body);
            Assert.Null(missing["error"]);
            Assert.True((bool)missing["result"]["isError"]);
            Assert.Contains("text", (string)missing["result"]["content"][0]["text"]);

            var boom = JObject.Parse(h.Handle(
                "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"boom\"}}", sid).Body);
            Assert.True((bool)boom["result"]["isError"]);
            Assert.Contains("kaboom", (string)boom["result"]["content"][0]["text"]);
        }

        private static JToken Call(McpHandler h, string sid, string tool, string argsJson)
        {
            return JObject.Parse(h.Handle(
                "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + argsJson + "}}", sid).Body)["result"];
        }

        [Fact]
        public void Unknown_argument_is_refused_with_valid_names_listed()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid; Init(h, out sid);
            var res = Call(h, sid, "echo", "{\"text\":\"hi\",\"txt\":\"x\"}");
            Assert.True((bool)res["isError"]);
            var msg = (string)res["content"][0]["text"];
            Assert.Contains("'txt'", msg);
            Assert.Contains("text", msg);
        }

        [Fact]
        public void EntitySet_passed_to_an_entity_tool_gets_a_naming_hint()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid; Init(h, out sid);
            var res = Call(h, sid, "retrieve", "{\"entitySet\":\"workflows\",\"id\":\"1\"}");
            Assert.True((bool)res["isError"]);
            var msg = (string)res["content"][0]["text"];
            Assert.Contains("'entitySet'", msg);
            Assert.Contains("Singular table logical name", msg);
            Assert.Contains("odata_query", msg);
        }

        [Fact]
        public void Valid_arguments_still_pass_and_entity_description_explains_naming()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid; Init(h, out sid);
            var res = Call(h, sid, "retrieve", "{\"entity\":\"workflow\",\"id\":\"1\"}");
            Assert.False((bool)res["isError"]);
            var d = (string)new EntityTool().InputSchema["properties"]["entity"]["description"];
            Assert.StartsWith("Table.", d);
            Assert.Contains("NOT the entity set name", d);
        }

        [Fact]
        public void Unknown_tool_and_method_are_protocol_errors()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid; Init(h, out sid);
            var t = JObject.Parse(h.Handle("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"nope\"}}", sid).Body);
            Assert.Equal(-32602, (int)t["error"]["code"]);
            var m = JObject.Parse(h.Handle("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"weird/thing\"}", sid).Body);
            Assert.Equal(-32601, (int)m["error"]["code"]);
        }

        [Fact]
        public void Malformed_json_is_parse_error()
        {
            SessionStore s; var h = NewHandler(out s);
            var r = JObject.Parse(h.Handle("{not json", null).Body);
            Assert.Equal(-32700, (int)r["error"]["code"]);
        }

        [Fact]
        public void Oversized_output_is_truncated_with_note_and_no_structured_content()
        {
            SessionStore s; var h = NewHandler(out s);
            string sid; Init(h, out sid);
            var res = JObject.Parse(h.Handle("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"big\"}}", sid).Body)["result"];
            var text = (string)res["content"][0]["text"];
            Assert.Contains("TRUNCATED", text);
            Assert.True(text.Length < ToolResult.MaxTextChars + 500);
            Assert.Null(res["structuredContent"]);
        }
    }
}
