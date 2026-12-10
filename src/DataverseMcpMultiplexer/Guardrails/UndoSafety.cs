using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace DataverseMcpMultiplexer.Guardrails
{
    /// <summary>SDK-free checks run by undo_last before it touches a record.</summary>
    public static class UndoSafety
    {
        public sealed class Difference
        {
            public string Attribute { get; set; }
            public JToken WhenWritten { get; set; }
            public JToken Now { get; set; }
        }

        /// <summary>
        /// Attributes whose current value no longer matches what was there right after our write.
        /// Lookups compare by entity + id (display names are ignored); numbers compare by value whatever their JSON type.
        /// </summary>
        public static List<Difference> Differences(JObject written, JObject current)
        {
            var list = new List<Difference>();
            if (written == null) return list;
            foreach (var p in written.Properties())
            {
                var now = current == null ? null : current[p.Name];
                if (now == null) now = JValue.CreateNull();
                if (!JToken.DeepEquals(Normalize(p.Value), Normalize(now)))
                    list.Add(new Difference { Attribute = p.Name, WhenWritten = p.Value, Now = now });
            }
            return list;
        }

        public static JToken Normalize(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return JValue.CreateNull();
            var o = t as JObject;
            if (o != null && o["id"] != null && o["entity"] != null)
                return new JObject { ["entity"] = ((string)o["entity"] ?? "").ToLowerInvariant(), ["id"] = ((string)o["id"] ?? "").ToLowerInvariant() };
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float)
            {
                try { return new JValue(Convert.ToDecimal(((JValue)t).Value, CultureInfo.InvariantCulture)); }
                catch (OverflowException) { return t; }
            }
            var a = t as JArray;
            if (a != null)
            {
                var n = new JArray();
                foreach (var x in a) n.Add(Normalize(x));
                return n;
            }
            return t;
        }

        /// <summary>
        /// Null when undo may run as the current identity; otherwise a message explaining the mismatch.
        /// An undo must run as the same user (impersonated or not) that made the change, so ownership, auditing and security match.
        /// </summary>
        public static string IdentityMismatch(UndoEntry e, string currentUserId, string currentLabel)
        {
            var made = string.IsNullOrEmpty(e.ActedAsUserId) ? null : e.ActedAsUserId;
            var now = string.IsNullOrEmpty(currentUserId) ? null : currentUserId;
            if (string.Equals(made, now, StringComparison.OrdinalIgnoreCase)) return null;
            var madeAs = made == null ? "the connection's own user (no impersonation)" : "impersonated user " + (e.ActedAsLabel ?? made);
            var nowAs = now == null ? "the connection's own user (no impersonation)" : "impersonated user " + (currentLabel ?? now);
            var fix = made == null
                ? "Call end_impersonation on this connection, then undo again."
                : "Call start_impersonation as " + (e.ActedAsLabel ?? made) + " (or end the current one first), then undo again.";
            return "'" + e.Description + "' was made as " + madeAs + ", but this session is now acting as " + nowAs + ". " + fix;
        }
    }
}
