using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Xunit;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Guardrails;
using DataverseMcpMultiplexer.Mcp;
using DataverseMcpMultiplexer.Settings;

namespace DataverseMcpMultiplexer.Tests
{
    public class WriteClassifierTests
    {
        [Theory]
        [InlineData("WhoAmIRequest", true)]
        [InlineData("WhoAmI", true)]
        [InlineData("RetrieveUserPrivilegesRequest", true)]
        [InlineData("Microsoft.Crm.Sdk.Messages.RetrievePrincipalAccessRequest", true)]
        [InlineData("RetrieveRecordChangeHistoryRequest", true)]
        [InlineData("ExportSolutionRequest", false)]
        [InlineData("new_RetrieveSecrets", false)]
        [InlineData("contoso_retrieve_Foo", false)]
        [InlineData("PublishAllXmlRequest", false)]
        [InlineData("ImportSolutionRequest", false)]
        [InlineData("DeleteRequest", false)]
        [InlineData("AssignRequest", false)]
        [InlineData("SetStateRequest", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Read_allowlist(string name, bool expected)
        {
            Assert.Equal(expected, WriteClassifier.IsReadMessage(name));
        }

        [Fact]
        public void Only_get_and_head_are_read_methods()
        {
            Assert.True(WriteClassifier.IsReadHttpMethod("get"));
            Assert.True(WriteClassifier.IsReadHttpMethod("HEAD"));
            Assert.False(WriteClassifier.IsReadHttpMethod("POST"));
            Assert.False(WriteClassifier.IsReadHttpMethod("PATCH"));
            Assert.False(WriteClassifier.IsReadHttpMethod("DELETE"));
            Assert.False(WriteClassifier.IsReadHttpMethod(null));
        }
    }

    public class ConnectionResolverTests
    {
        private static List<ConnectionInfo> Sample()
        {
            return new List<ConnectionInfo>
            {
                new ConnectionInfo { Id = "11111111-1111-1111-1111-111111111111", Name = "Contoso Dev" },
                new ConnectionInfo { Id = "22222222-2222-2222-2222-222222222222", Name = "Contoso Prod" },
                new ConnectionInfo { Id = "33333333-3333-3333-3333-333333333333", Name = "Fabrikam UAT" }
            };
        }

        [Fact]
        public void Exact_then_case_insensitive_then_id()
        {
            Assert.Equal("Contoso Dev", ConnectionNameResolver.Resolve(Sample(), "Contoso Dev").Match.Name);
            Assert.Equal("Contoso Dev", ConnectionNameResolver.Resolve(Sample(), "contoso dev").Match.Name);
            Assert.Equal("Fabrikam UAT", ConnectionNameResolver.Resolve(Sample(), "33333333-3333-3333-3333-333333333333").Match.Name);
        }

        [Fact]
        public void Unknown_gives_up_to_three_suggestions()
        {
            var r = ConnectionNameResolver.Resolve(Sample(), "contoso");
            Assert.Null(r.Match);
            Assert.InRange(r.Suggestions.Count, 1, 3);
            Assert.Contains("Contoso Dev", r.Suggestions);
            Assert.Contains("Did you mean", r.Error);
        }

        [Fact]
        public void Typo_still_suggests()
        {
            var r = ConnectionNameResolver.Resolve(Sample(), "Fabrikm UAT");
            Assert.Contains("Fabrikam UAT", r.Suggestions);
        }

        [Fact]
        public void Duplicate_names_are_ambiguous_and_point_to_ids()
        {
            var list = Sample();
            list.Add(new ConnectionInfo { Id = "44444444-4444-4444-4444-444444444444", Name = "Contoso Dev" });
            var r = ConnectionNameResolver.Resolve(list, "Contoso Dev");
            Assert.Null(r.Match);
            Assert.Contains("ambiguous", r.Error);
            Assert.Contains("44444444-4444-4444-4444-444444444444", r.Error);
        }

        [Fact]
        public void Empty_query_explains()
        {
            Assert.Contains("list_connections", ConnectionNameResolver.Resolve(Sample(), " ").Error);
        }
    }

    public class WriteGuardTests
    {
        private class FakePrompt : IConfirmPrompt
        {
            public bool Answer; public int Calls; public ConfirmRequest Last;
            public bool Confirm(ConfirmRequest r) { Calls++; Last = r; return Answer; }
        }

        private static ConnectionInfo Conn(string name) { return new ConnectionInfo { Id = Guid.NewGuid().ToString(), Name = name, OrgUrl = "https://x.crm.dynamics.com" }; }

        [Fact]
        public void New_connections_are_read_only_and_error_explains_how_to_enable()
        {
            var g = new WriteGuard(() => new MultiplexerSettings(), new FakePrompt());
            var ex = Assert.Throws<ToolException>(() => g.AuthorizeWrite(Conn("Dev"), "create", "x", null, null));
            Assert.Contains("read-only", ex.Message);
            Assert.Contains("plugin", ex.Message);
        }

        [Fact]
        public void Write_mode_on_non_prod_does_not_prompt()
        {
            var s = new MultiplexerSettings(); var c = Conn("Dev");
            var cs = s.GetOrCreate(c.Id); cs.Mode = WriteMode.Write; cs.NotProdAcknowledgedUtc = DateTime.UtcNow;
            var p = new FakePrompt();
            new WriteGuard(() => s, p).AuthorizeWrite(c, "create", "x", null, null);
            Assert.Equal(0, p.Calls);
        }

        [Fact]
        public void Prod_write_is_upgraded_to_confirm_and_deny_blocks()
        {
            var s = new MultiplexerSettings(); var c = Conn("Contoso PROD");
            s.GetOrCreate(c.Id).Mode = WriteMode.Write;
            var p = new FakePrompt { Answer = false };
            var g = new WriteGuard(() => s, p);
            Assert.Equal(WriteMode.WriteWithConfirm, g.GetPolicy(c).Mode);
            var ex = Assert.Throws<ToolException>(() => g.AuthorizeWrite(c, "update", "x", new JObject { ["a"] = 1 }, "bob@x.com"));
            Assert.Contains("denied", ex.Message);
            Assert.Equal(1, p.Calls);
            Assert.True(p.Last.IsProd);
            Assert.Equal("bob@x.com", p.Last.ImpersonatedUser);
        }

        [Fact]
        public void Confirm_allow_lets_write_through()
        {
            var s = new MultiplexerSettings(); var c = Conn("Dev");
            s.GetOrCreate(c.Id).Mode = WriteMode.WriteWithConfirm;
            var p = new FakePrompt { Answer = true };
            new WriteGuard(() => s, p).AuthorizeWrite(c, "delete", "x", null, null);
            Assert.Equal(1, p.Calls);
        }

        [Fact]
        public void Every_connection_is_prod_by_default_whatever_its_name()
        {
            foreach (var name in new[] { "Contoso DEV", "sandbox", "Non-Prod", "Contoso" })
            {
                var s = new MultiplexerSettings(); var c = Conn(name);
                s.GetOrCreate(c.Id).Mode = WriteMode.Write;
                var p = new FakePrompt { Answer = false };
                var g = new WriteGuard(() => s, p);
                Assert.True(g.GetPolicy(c).IsProd);
                Assert.Equal(WriteMode.WriteWithConfirm, g.GetPolicy(c).Mode);
                Assert.Throws<ToolException>(() => g.AuthorizeWrite(c, "create", "x", null, null));
                Assert.Equal(1, p.Calls);
            }
        }

        [Fact]
        public void Only_an_explicit_acknowledgement_removes_prod_protection()
        {
            var s = new MultiplexerSettings(); var c = Conn("Contoso PROD");
            var cs = s.GetOrCreate(c.Id); cs.Mode = WriteMode.Write; cs.NotProdAcknowledgedUtc = DateTime.UtcNow;
            Assert.Equal(WriteMode.Write, new WriteGuard(() => s, null).GetPolicy(c).Mode);
            cs.NotProdAcknowledgedUtc = null;
            Assert.Equal(WriteMode.WriteWithConfirm, new WriteGuard(() => s, null).GetPolicy(c).Mode);
        }

        [Fact]
        public void Legacy_ProdOverride_false_in_settings_file_does_not_remove_protection()
        {
            var dir = Path.Combine(Path.GetTempPath(), "xmb-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "s.json");
                File.WriteAllText(path, "{\"Connections\":{\"c1\":{\"Enabled\":true,\"Mode\":1,\"ProdOverride\":false}}}");
                var st = new SettingsStore(path, new PlainSecretProtector()).Load();
                var g = new WriteGuard(() => st, null);
                var pol = g.GetPolicy(new ConnectionInfo { Id = "c1", Name = "dev" });
                Assert.True(pol.IsProd);
                Assert.Equal(WriteMode.WriteWithConfirm, pol.Mode);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }

    public class AuditAndUndoTests
    {
        [Fact]
        public void Redactor_masks_secrets_recursively()
        {
            var src = JObject.Parse("{\"connection\":\"a\",\"password\":\"p\",\"nested\":{\"clientSecret\":\"s\",\"list\":[{\"accessToken\":\"t\"}]},\"h\":\"Bearer abc\"}");
            var r = Redactor.Redact(src);
            var text = r.ToString();
            Assert.DoesNotContain("\"p\"", text);
            Assert.DoesNotContain("abc", text);
            Assert.Equal("***", (string)r["nested"]["clientSecret"]);
            Assert.Equal("***", (string)r["nested"]["list"][0]["accessToken"]);
            Assert.Equal("a", (string)r["connection"]);
            Assert.Equal("p", (string)src["password"]);
        }

        [Fact]
        public void AuditLog_writes_jsonl_and_raises_event_and_never_logs_secrets()
        {
            var dir = Path.Combine(Path.GetTempPath(), "dvmcp-" + Guid.NewGuid().ToString("N"));
            try
            {
                var log = new AuditLog(dir, () => 30);
                AuditEntry seen = null;
                log.EntryAdded += e => seen = e;
                log.Add(new AuditEntry
                {
                    TimestampUtc = DateTime.UtcNow, Tool = "create", Connection = "Dev", Outcome = "ok",
                    Arguments = JObject.Parse("{\"password\":\"hunter2\",\"entity\":\"account\"}")
                });
                Assert.NotNull(seen);
                var file = Directory.GetFiles(dir, "audit-*.jsonl").Single();
                var text = File.ReadAllText(file);
                Assert.Contains("\"tool\":\"create\"", text);
                Assert.DoesNotContain("hunter2", text);
                Assert.Single(log.Recent());
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }

        [Fact]
        public void AuditingInvoker_records_success_and_failure()
        {
            var log = new AuditLog(null, () => 30);
            var inv = new AuditingInvoker(log, (s, c) => "imp@x.com");
            var ctx = new ToolContext { Session = new McpSession("s1") { ClientName = "cli" }, Services = new ToolServices() };
            inv.Invoke(new EchoTool(), ctx, JObject.Parse("{\"connection\":\"Dev\",\"text\":\"a\"}"));
            Assert.Throws<InvalidOperationException>(() => inv.Invoke(new BoomTool(), ctx, new JObject()));
            var entries = log.Recent();
            Assert.Equal(2, entries.Count);
            Assert.Equal("error", entries[0].Outcome);
            Assert.Equal("ok", entries[1].Outcome);
            Assert.Equal("Dev", entries[1].Connection);
            Assert.Equal("imp@x.com", entries[1].ImpersonatedUser);
        }

        [Fact]
        public void UndoStore_caps_at_capacity_and_finds_latest_per_connection()
        {
            var u = new UndoStore();
            var n = UndoStore.Capacity + 30;
            for (var i = 0; i < n; i++) u.Add(new UndoEntry { ConnectionId = i % 2 == 0 ? "A" : "B", SessionId = "s", Entity = "account", RecordId = i.ToString() });
            Assert.Equal(UndoStore.Capacity, u.Count);
            Assert.Equal((n - 1).ToString(), u.Latest("B", "s").RecordId);
            Assert.Equal((n - 2).ToString(), u.Latest("A", "s").RecordId);
            var tok = u.Latest("A", "s").Token;
            u.Remove(tok);
            Assert.Null(u.Find(tok));
        }
    }

    public class SettingsTests
    {
        [Fact]
        public void First_load_generates_persisted_token_and_defaults_read_only()
        {
            var path = Path.Combine(Path.GetTempPath(), "dvmcp-" + Guid.NewGuid().ToString("N"), "s.json");
            try
            {
                var store = new SettingsStore(path, new PlainSecretProtector());
                var s = store.Load();
                Assert.True(s.Token.Length >= 40);
                Assert.Equal(7890, s.Port);
                Assert.Equal(WriteMode.ReadOnly, s.ForConnection("anything").Mode);
                var again = store.Load();
                Assert.Equal(s.Token, again.Token);
                s.GetOrCreate("abc").Mode = WriteMode.Write;
                store.Save(s);
                Assert.Equal(WriteMode.Write, store.Load().ForConnection("ABC").Mode);
            }
            finally { var d = Path.GetDirectoryName(path); if (Directory.Exists(d)) Directory.Delete(d, true); }
        }

        [Fact]
        public void Connections_are_not_enabled_for_mcp_by_default_and_enable_persists()
        {
            var path = Path.Combine(Path.GetTempPath(), "dvmcp-" + Guid.NewGuid().ToString("N"), "s.json");
            try
            {
                var store = new SettingsStore(path, new PlainSecretProtector());
                var s = store.Load();
                Assert.False(s.ForConnection("abc").Enabled);
                s.GetOrCreate("abc").Enabled = true;
                store.Save(s);
                var again = store.Load();
                Assert.True(again.ForConnection("ABC").Enabled);
                Assert.False(again.ForConnection("other").Enabled);
            }
            finally { var d = Path.GetDirectoryName(path); if (Directory.Exists(d)) Directory.Delete(d, true); }
        }

        [Fact]
        public void Token_matching_is_exact_and_case_sensitive()
        {
            Assert.True(LocalhostGuard.TokenMatches("Bearer abc", "abc"));
            Assert.True(LocalhostGuard.TokenMatches("bearer abc", "abc"));
            Assert.False(LocalhostGuard.TokenMatches("Bearer ABC", "abc"));
            Assert.False(LocalhostGuard.TokenMatches("abc", "abc"));
            Assert.False(LocalhostGuard.TokenMatches(null, "abc"));
        }

        [Theory]
        [InlineData("127.0.0.1:7890", true)]
        [InlineData("localhost", true)]
        [InlineData("[::1]:80", true)]
        [InlineData("evil.com", false)]
        [InlineData("127.0.0.1.evil.com", false)]
        [InlineData(null, false)]
        public void Host_header(string host, bool ok) { Assert.Equal(ok, LocalhostGuard.IsLocalHostHeader(host)); }

        [Theory]
        [InlineData(null, true)]
        [InlineData("http://localhost:3000", true)]
        [InlineData("https://evil.com", false)]
        [InlineData("null", false)]
        public void Origin_header(string origin, bool ok) { Assert.Equal(ok, LocalhostGuard.IsOriginAllowed(origin)); }
    }
}
