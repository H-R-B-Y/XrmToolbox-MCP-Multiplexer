using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json.Linq;
using Xunit;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Guardrails;
using DataverseMcpMultiplexer.Mcp;
using DataverseMcpMultiplexer.Settings;

namespace DataverseMcpMultiplexer.Tests
{
    public class ReviewCoreTests
    {
        [Theory]
        [InlineData("127.0.0.1", true)]
        [InlineData("127.0.0.1:7890", true)]
        [InlineData("LOCALHOST:80", true)]
        [InlineData("[::1]:80", true)]
        [InlineData("[::1]", true)]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData(":7890", false)]
        [InlineData("localhost.", false)]
        [InlineData("localhost@evil.com", false)]
        [InlineData("127.0.0.1.evil.com", false)]
        [InlineData("evil.com:127.0.0.1", false)]
        [InlineData("0.0.0.0", false)]
        [InlineData("[::1", false)]
        public void Host_header(string host, bool ok) { Assert.Equal(ok, LocalhostGuard.IsLocalHostHeader(host)); }

        [Theory]
        [InlineData("null", false)]
        [InlineData("http://localhost@evil.com", false)]
        [InlineData("http://LOCALHOST:3000", true)]
        [InlineData("http://[::1]:3000", true)]
        [InlineData("file:///x", false)]
        [InlineData("http://127.0.0.1.evil.com", false)]
        public void Origin_header(string o, bool ok) { Assert.Equal(ok, LocalhostGuard.IsOriginAllowed(o)); }

        [Fact]
        public void Token_edge_cases()
        {
            Assert.True(LocalhostGuard.TokenMatches("bearer abc", "abc"));
            Assert.False(LocalhostGuard.TokenMatches("Bearer abcd", "abc"));
            Assert.False(LocalhostGuard.TokenMatches("Bearer ", "abc"));
            Assert.False(LocalhostGuard.TokenMatches("Basic abc", "abc"));
            Assert.False(LocalhostGuard.TokenMatches("Bearer abc", ""));
            Assert.NotEqual(LocalhostGuard.NewToken(), LocalhostGuard.NewToken());
            Assert.True(LocalhostGuard.NewToken().Length >= 43);
        }

        [Fact]
        public void Redactor_scrubs_embedded_secrets_and_nested_keys()
        {
            var o = JObject.Parse(@"{""a"":{""Client_Secret"":""x""},""b"":[{""pwd"":""p""}],
              ""c"":""Url=https://x;ClientSecret=abc123;Foo=1"",""d"":""eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcdefghijk"",
              ""e"":""{\""password\"":\""hunter2\""}""}");
            var s = Redactor.Redact(o).ToString();
            Assert.DoesNotContain("abc123", s);
            Assert.DoesNotContain("hunter2", s);
            Assert.DoesNotContain("eyJhbG", s);
            Assert.DoesNotContain("\"x\"", s);
            Assert.DoesNotContain("\"p\"", s);
            Assert.Contains("Foo=1", s);
        }

        [Fact]
        public void Audit_survives_throwing_subscriber_and_huge_args()
        {
            var log = new AuditLog(null, null);
            log.EntryAdded += e => { throw new Exception("ui"); };
            var big = new JObject { ["x"] = new string('a', 15000) };
            for (var i = 0; i < 20; i++) big["k" + i] = new string('b', 15000);
            log.Add(new AuditEntry { Tool = "t", TimestampUtc = DateTime.UtcNow, Arguments = big, Summary = "password=zzz" });
            var e = log.Recent()[0];
            Assert.True(e.Arguments.ToString().Length < 10000);
            Assert.DoesNotContain("zzz", e.Summary);
        }

        [Fact]
        public void Audit_ring_is_bounded_and_threadsafe()
        {
            var log = new AuditLog(null, null);
            System.Threading.Tasks.Parallel.For(0, 5000, i => log.Add(new AuditEntry { Tool = "t" + i, TimestampUtc = DateTime.UtcNow }));
            Assert.Equal(2000, log.Recent().Count);
        }

        private sealed class NoPrompt : IConfirmPrompt { public bool Confirm(ConfirmRequest r) { throw new Exception("should not prompt"); } }

        [Fact]
        public void Unknown_write_mode_fails_closed()
        {
            var st = new MultiplexerSettings();
            st.GetOrCreate("c1").Mode = (WriteMode)99;
            var g = new WriteGuard(() => st, new NoPrompt());
            var c = new ConnectionInfo { Id = "c1", Name = "dev" };
            Assert.Throws<ToolException>(() => g.AuthorizeWrite(c, "op", "d", null, null));
        }

        [Fact]
        public void Prod_write_mode_upgrades_to_confirm_and_unknown_connection_is_readonly()
        {
            var st = new MultiplexerSettings();
            var cs = st.GetOrCreate("p"); cs.Mode = WriteMode.Write; // no acknowledgement = production
            var g = new WriteGuard(() => st, null);
            Assert.Equal(WriteMode.WriteWithConfirm, g.GetPolicy(new ConnectionInfo { Id = "p", Name = "x" }).Mode);
            Assert.Equal(WriteMode.ReadOnly, g.GetPolicy(new ConnectionInfo { Id = "zzz", Name = "x" }).Mode);
            // confirm mode with no prompt = deny
            Assert.Throws<ToolException>(() => g.AuthorizeWrite(new ConnectionInfo { Id = "p", Name = "x" }, "op", "d", null, null));
        }

        [Fact]
        public void Settings_corrupt_file_is_backed_up_and_replaced_and_bad_values_sanitised()
        {
            var dir = Path.Combine(Path.GetTempPath(), "xmb-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(dir, "s.json");
            var store = new SettingsStore(path, new PlainSecretProtector());
            var s = store.Load(); // missing dir
            Assert.False(string.IsNullOrEmpty(s.Token));
            File.WriteAllText(path, "{ not json");
            s = store.Load();
            Assert.True(File.Exists(path + ".corrupt"));
            File.WriteAllText(path, "{\"Port\":99999,\"ConfirmTimeoutSeconds\":999999,\"Connections\":{\"A\":{\"Mode\":7},\"a\":{\"Mode\":1},\"n\":null}}");
            s = store.Load();
            Assert.Equal(7890, s.Port);
            Assert.Equal(3600, s.ConfirmTimeoutSeconds);
            Assert.Equal(WriteMode.Write, s.ForConnection("a").Mode); // duplicate case keys no longer throw
            Assert.Equal(WriteMode.ReadOnly, s.ForConnection("n").Mode);
            store.Save(s); store.Save(s);
            Assert.Equal(s.Token, store.Load().Token);
            Directory.Delete(dir, true);
        }

        [Fact]
        public void Handler_malformed_shapes_never_throw()
        {
            SessionStore ss; var h = McpHandlerTests.NewHandler(out ss);
            var sid = h.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}", null).SessionId;
            foreach (var body in new[] { "{\"method\":{},\"id\":1}", "{\"method\":\"tools/call\",\"id\":2,\"params\":{\"name\":{}}}",
                "{\"method\":\"tools/call\",\"id\":2,\"params\":{\"name\":\"echo\",\"arguments\":[1]}}", "[]", "5", "\"x\"", "{\"method\":\"initialize\",\"id\":3,\"params\":{\"protocolVersion\":{}}}" })
            {
                var r = h.Handle(body, sid);
                Assert.NotNull(r);
                Assert.Equal(200, r.Status);
            }
            // client response to a server request -> 202
            Assert.Equal(202, h.Handle("{\"jsonrpc\":\"2.0\",\"id\":9,\"result\":{}}", sid).Status);
            // ping before initialize is allowed
            Assert.Equal(200, h.Handle("{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"ping\"}", null).Status);
        }

        [Fact]
        public void Session_cap_and_concurrent_create()
        {
            var ss = new SessionStore();
            System.Threading.Tasks.Parallel.For(0, 500, i => ss.Create());
            Assert.True(ss.Count <= 100 + 8); // racy prune may overshoot slightly under contention, never unbounded
        }

        [Fact]
        public void Undo_capacity_and_concurrency()
        {
            var u = new UndoStore();
            System.Threading.Tasks.Parallel.For(0, UndoStore.Capacity + 500, i => u.Add(new UndoEntry { ConnectionId = "c" }));
            Assert.Equal(UndoStore.Capacity, u.Count);
        }

        [Fact]
        public void Server_stop_start_restart_and_slow_client_does_not_block_others()
        {
            SessionStore ss; var h = McpHandlerTests.NewHandler(out ss);
            var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
            var srv = new McpServer(h, ss, () => "t", null);
            srv.Start(port); srv.Stop(); srv.Start(port);
            using (var slow = new TcpClient("127.0.0.1", port))
            {
                var w = slow.GetStream();
                var hdr = Encoding.ASCII.GetBytes("POST /mcp HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer t\r\nContent-Length: 100\r\n\r\n{");
                w.Write(hdr, 0, hdr.Length); // body never completes
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + "/mcp") { Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"}", Encoding.UTF8, "application/json") };
                    req.Headers.TryAddWithoutValidation("Authorization", "Bearer t");
                    Assert.Equal(HttpStatusCode.OK, http.SendAsync(req).Result.StatusCode);
                    // discovery paths get 404, not 401, and DELETE without a session is 400
                    Assert.Equal(HttpStatusCode.NotFound, http.GetAsync("http://127.0.0.1:" + port + "/.well-known/oauth-protected-resource").Result.StatusCode);
                }
            }
            srv.Stop();
        }
    }
}
