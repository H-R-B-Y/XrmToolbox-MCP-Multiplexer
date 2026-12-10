using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Guardrails;
using DataverseMcpMultiplexer.Mcp;
using DataverseMcpMultiplexer.Settings;
using DataverseMcpMultiplexer.Tools.Pure;
using Xunit;

namespace DataverseMcpMultiplexer.Tests
{
    public class ApprovalScopeTests
    {
        private sealed class Prompt : IConfirmPrompt
        {
            public bool Answer; public int Calls; public ConfirmRequest Last; public Action During;
            public bool Confirm(ConfirmRequest r) { Calls++; Last = r; if (During != null) During(); return Answer; }
        }

        private sealed class Scope : IApprovalScope
        {
            public bool Released, Reacquired, Validated; public bool Invalid;
            public IDisposable ReleaseWhileWaiting() { Released = true; return new D(this); }
            public void EnsureStillValid() { Validated = true; if (Invalid) throw new ToolException("ended"); }
            private sealed class D : IDisposable { private readonly Scope _s; public D(Scope s) { _s = s; } public void Dispose() { _s.Reacquired = true; } }
        }

        private static ConnectionInfo Conn() { return new ConnectionInfo { Id = Guid.NewGuid().ToString(), Name = "Dev", OrgUrl = "https://x" }; }

        [Fact]
        public void Lock_is_released_during_the_dialog_and_validity_checked_after()
        {
            var s = new MultiplexerSettings(); var c = Conn();
            s.GetOrCreate(c.Id).Mode = WriteMode.WriteWithConfirm;
            var scope = new Scope();
            var p = new Prompt { Answer = true, During = () => Assert.True(scope.Released && !scope.Reacquired) };
            Assert.True(new WriteGuard(() => s, p).AuthorizeWrite(c, "update", "x", null, null, scope));
            Assert.True(scope.Reacquired);
            Assert.True(scope.Validated);
        }

        [Fact]
        public void Invalid_after_approval_refuses()
        {
            var s = new MultiplexerSettings(); var c = Conn();
            s.GetOrCreate(c.Id).Mode = WriteMode.WriteWithConfirm;
            var scope = new Scope { Invalid = true };
            Assert.Throws<ToolException>(() => new WriteGuard(() => s, new Prompt { Answer = true }).AuthorizeWrite(c, "update", "x", null, null, scope));
        }

        [Fact]
        public void Switching_to_read_only_while_dialog_open_refuses()
        {
            var s = new MultiplexerSettings(); var c = Conn();
            var cs = s.GetOrCreate(c.Id); cs.Mode = WriteMode.WriteWithConfirm;
            var p = new Prompt { Answer = true, During = () => cs.Mode = WriteMode.ReadOnly };
            var ex = Assert.Throws<ToolException>(() => new WriteGuard(() => s, p).AuthorizeWrite(c, "update", "x", null, null));
            Assert.Contains("read-only", ex.Message);
        }

        [Fact]
        public void Silent_write_reports_not_asked()
        {
            var s = new MultiplexerSettings(); var c = Conn();
            var cs = s.GetOrCreate(c.Id); cs.Mode = WriteMode.Write; cs.NotProdAcknowledgedUtc = DateTime.UtcNow;
            var p = new Prompt();
            Assert.False(new WriteGuard(() => s, p).AuthorizeWrite(c, "create", "x", null, null));
            Assert.Equal(0, p.Calls);
        }

        [Fact]
        public void Impersonation_always_needs_a_human_even_on_read_only_connections()
        {
            var s = new MultiplexerSettings(); var c = Conn(); // read-only by default
            Assert.Throws<ToolException>(() => new WriteGuard(() => s, null).AuthorizeImpersonation(c, "admin <a@x>", null));
            Assert.Throws<ToolException>(() => new WriteGuard(() => s, new Prompt { Answer = false }).AuthorizeImpersonation(c, "admin <a@x>", null));
            var p = new Prompt { Answer = true };
            new WriteGuard(() => s, p).AuthorizeImpersonation(c, "admin <a@x>", new JObject { ["securityRoles"] = new JArray("System Administrator") });
            Assert.Equal(1, p.Calls);
            Assert.Equal("Confirm impersonation", p.Last.Title);
            Assert.Contains("System Administrator", p.Last.PayloadJson);
        }
    }

    public class UndoStoreRound2Tests
    {
        [Fact]
        public void No_argument_undo_only_sees_the_callers_session()
        {
            var u = new UndoStore();
            u.Add(new UndoEntry { ConnectionId = "c", SessionId = "s1", Description = "mine" });
            u.Add(new UndoEntry { ConnectionId = "c", SessionId = "s2", Description = "theirs" });
            Assert.Equal("mine", u.Latest("c", "s1").Description);
            Assert.Null(u.Latest("c", "s3"));
        }

        [Fact]
        public void Evicted_batch_entries_are_counted()
        {
            var u = new UndoStore();
            for (var i = 0; i < 10; i++) u.Add(new UndoEntry { ConnectionId = "c", BatchId = "old" });
            for (var i = 0; i < UndoStore.Capacity - 3; i++) u.Add(new UndoEntry { ConnectionId = "c", BatchId = "new" });
            Assert.Equal(7, u.EvictedFromBatch("old"));
            Assert.Equal(3, u.FindBatch("old").Count);
            Assert.Equal(0, u.EvictedFromBatch("new"));
            Assert.Equal(0, u.EvictedFromBatch(null));
        }

        [Fact]
        public void A_maximum_size_batch_fits()
        {
            Assert.True(UndoStore.Capacity >= 1000);
        }
    }

    public class CustomApiCallTests
    {
        private static readonly HashSet<string> Apis = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "new_PurgeStale", "contoso_Recalc" };

        [Theory]
        [InlineData("new_PurgeStale()", true)]
        [InlineData("/api/data/v9.2/new_PurgeStale(Days=7)", true)]
        [InlineData("accounts(00000000-0000-0000-0000-000000000001)/Microsoft.Dynamics.CRM.contoso_Recalc()", true)]
        [InlineData("new_Purge%53tale()", true)]
        [InlineData("accounts?$top=5", false)]
        [InlineData("new_widgets(00000000-0000-0000-0000-000000000001)", false)]
        [InlineData("WhoAmI", false)]
        [InlineData("RetrieveVersion()", false)]
        [InlineData("accounts?$filter=name eq 'new_PurgeStale()'", false)]
        public void Known_custom_apis(string path, bool expected)
        {
            Assert.Equal(expected, WriteSafety.IsCustomApiCall(path, Apis));
        }

        [Theory]
        [InlineData("new_PurgeStale()", true)]
        [InlineData("new_widgets(00000000-0000-0000-0000-000000000001)", true)] // fail closed: indistinguishable without the list
        [InlineData("new_widgets?$top=5", false)]
        [InlineData("accounts(1)", false)]
        [InlineData("RetrieveVersion()", false)]
        public void Unknown_list_fails_closed_for_publisher_style_calls(string path, bool expected)
        {
            Assert.Equal(expected, WriteSafety.IsCustomApiCall(path, null));
        }
    }

    public class SmallFixTests
    {
        [Theory]
        [InlineData("form", 60)]
        [InlineData("Form", 60)]
        [InlineData("main form", 60)]
        [InlineData("systemform", 60)]
        [InlineData("24", 24)]
        public void Form_maps_to_system_form(string name, int expected)
        {
            int t;
            Assert.True(ComponentTypes.TryParse(name, out t));
            Assert.Equal(expected, t);
        }

        [Fact]
        public void Audit_records_both_compare_connections()
        {
            Assert.Equal("Dev", AuditingInvoker.ConnectionOf(new JObject { ["connection"] = "Dev" }));
            Assert.Equal("Dev -> Test", AuditingInvoker.ConnectionOf(new JObject { ["sourceConnection"] = "Dev", ["targetConnection"] = "Test" }));
            Assert.Null(AuditingInvoker.ConnectionOf(new JObject()));
        }
    }
}
