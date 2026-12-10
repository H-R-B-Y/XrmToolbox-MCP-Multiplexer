using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json.Linq;
using Xunit;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Tests
{
    public class ServerTests : IDisposable
    {
        private const string Token = "test-token-123";
        private readonly McpServer _server;
        private readonly HttpClient _http = new HttpClient();
        private readonly int _port;

        public ServerTests()
        {
            SessionStore sessions;
            var handler = McpHandlerTests.NewHandler(out sessions);
            _server = new McpServer(handler, sessions, () => Token, null);
            _port = FreePort();
            _server.Start(_port);
        }

        public void Dispose() { _server.Stop(); _http.Dispose(); }

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        private HttpRequestMessage Post(string json, string token = Token, string session = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + _port + "/mcp")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            req.Headers.Accept.ParseAdd("application/json, text/event-stream");
            if (token != null) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            if (session != null) req.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
            return req;
        }

        [Fact]
        public void Missing_or_wrong_token_is_401()
        {
            Assert.Equal(HttpStatusCode.Unauthorized, _http.SendAsync(Post("{}", null)).Result.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, _http.SendAsync(Post("{}", "wrong")).Result.StatusCode);
        }

        [Fact]
        public void Foreign_origin_is_403_even_with_valid_token()
        {
            var req = Post("{}");
            req.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
            Assert.Equal(HttpStatusCode.Forbidden, _http.SendAsync(req).Result.StatusCode);
        }

        [Fact]
        public void Get_is_405()
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:" + _port + "/mcp");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, _http.SendAsync(req).Result.StatusCode);
        }

        [Fact]
        public void Full_flow_initialize_list_call_delete()
        {
            var init = _http.SendAsync(Post("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"clientInfo\":{\"name\":\"x\",\"version\":\"1\"}}}")).Result;
            Assert.Equal(HttpStatusCode.OK, init.StatusCode);
            var sid = string.Join("", init.Headers.GetValues("Mcp-Session-Id"));
            Assert.False(string.IsNullOrEmpty(sid));

            var note = _http.SendAsync(Post("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", Token, sid)).Result;
            Assert.Equal(HttpStatusCode.Accepted, note.StatusCode);

            var call = _http.SendAsync(Post("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"echo\",\"arguments\":{\"text\":\"yo\"}}}", Token, sid)).Result;
            var body = JObject.Parse(call.Content.ReadAsStringAsync().Result);
            Assert.Equal("yo", (string)body["result"]["structuredContent"]["echo"]);

            var del = new HttpRequestMessage(HttpMethod.Delete, "http://127.0.0.1:" + _port + "/mcp");
            del.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token);
            del.Headers.TryAddWithoutValidation("Mcp-Session-Id", sid);
            Assert.Equal(HttpStatusCode.OK, _http.SendAsync(del).Result.StatusCode);

            var after = _http.SendAsync(Post("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"ping\"}", Token, sid)).Result;
            Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
        }

        [Fact]
        public void Second_server_on_same_port_fails_with_clear_message()
        {
            SessionStore s2;
            var h2 = McpHandlerTests.NewHandler(out s2);
            var second = new McpServer(h2, s2, () => Token, null);
            var ex = Assert.Throws<InvalidOperationException>(() => second.Start(_port));
            Assert.Contains("in use", ex.Message);
        }

        [Fact]
        public void Stop_closes_the_listener()
        {
            _server.Stop();
            Assert.ThrowsAny<Exception>(() => _http.SendAsync(Post("{}")).Result);
        }
    }
}
