using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Guardrails;
using Xunit;

namespace DataverseMcpMultiplexer.Tests
{
    public class UndoSafetyTests
    {
        private static UndoEntry Entry(string actedAsId, string label = null)
        {
            return new UndoEntry { Description = "Updated account 1", ActedAsUserId = actedAsId, ActedAsLabel = label };
        }

        [Fact]
        public void Unchanged_record_has_no_differences()
        {
            var written = JObject.Parse("{\"name\":\"A\",\"revenue\":10,\"parentaccountid\":{\"entity\":\"account\",\"id\":\"AAAA\",\"name\":\"Old name\"},\"x\":null}");
            var now = JObject.Parse("{\"name\":\"A\",\"revenue\":10.0,\"parentaccountid\":{\"entity\":\"account\",\"id\":\"aaaa\",\"name\":\"Renamed\"},\"x\":null}");
            Assert.Empty(UndoSafety.Differences(written, now));
        }

        [Fact]
        public void Later_edit_is_reported_with_both_values()
        {
            var written = JObject.Parse("{\"name\":\"A\",\"telephone1\":\"1\"}");
            var now = JObject.Parse("{\"name\":\"B\",\"telephone1\":\"1\"}");
            var d = Assert.Single(UndoSafety.Differences(written, now));
            Assert.Equal("name", d.Attribute);
            Assert.Equal("A", (string)d.WhenWritten);
            Assert.Equal("B", (string)d.Now);
        }

        [Fact]
        public void Cleared_value_and_changed_lookup_are_differences()
        {
            var written = JObject.Parse("{\"a\":\"x\",\"l\":{\"entity\":\"contact\",\"id\":\"1\"}}");
            var now = JObject.Parse("{\"a\":null,\"l\":{\"entity\":\"contact\",\"id\":\"2\"}}");
            Assert.Equal(2, UndoSafety.Differences(written, now).Count);
        }

        [Fact]
        public void Modifiedon_change_is_detected_for_created_records()
        {
            var written = JObject.Parse("{\"modifiedon\":\"2026-12-08T10:00:00.000Z\"}");
            Assert.Empty(UndoSafety.Differences(written, JObject.Parse("{\"modifiedon\":\"2026-12-08T10:00:00.000Z\"}")));
            Assert.Single(UndoSafety.Differences(written, JObject.Parse("{\"modifiedon\":\"2026-12-08T10:05:00.000Z\"}")));
        }

        [Fact]
        public void Same_identity_passes_ignoring_guid_case()
        {
            Assert.Null(UndoSafety.IdentityMismatch(Entry(null), null, null));
            Assert.Null(UndoSafety.IdentityMismatch(Entry(""), null, null));
            Assert.Null(UndoSafety.IdentityMismatch(Entry("ABC-1", "bob"), "abc-1", "bob"));
        }

        [Fact]
        public void Different_identity_is_refused_with_a_fix()
        {
            var m1 = UndoSafety.IdentityMismatch(Entry(null), "u2", "alice");
            Assert.Contains("end_impersonation", m1);
            Assert.Contains("alice", m1);

            var m2 = UndoSafety.IdentityMismatch(Entry("u1", "bob <bob@x.com>"), null, null);
            Assert.Contains("start_impersonation as bob <bob@x.com>", m2);

            Assert.NotNull(UndoSafety.IdentityMismatch(Entry("u1", "bob"), "u2", "alice"));
        }
    }
}
