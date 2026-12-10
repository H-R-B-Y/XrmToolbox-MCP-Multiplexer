using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DataverseMcpMultiplexer.Guardrails
{
    public sealed class AuditEntry
    {
        public DateTime TimestampUtc { get; set; }
        public string Session { get; set; }
        public string Client { get; set; }
        public string Tool { get; set; }
        public string Connection { get; set; }
        public string ImpersonatedUser { get; set; }
        public JObject Arguments { get; set; }
        public string Outcome { get; set; }       // "ok" | "error" | "denied"
        public string Summary { get; set; }
        public long DurationMs { get; set; }
    }

    public static class Redactor
    {
        // Keys are compared after lower-casing and dropping '_', '-', '.' and spaces, so "Client_Secret", "client-secret" and "clientSecret" are the same key.
        // Whole-name matches only: a plain substring test used to mask harmless keys such as "undoToken", "assignedto" or "designation".
        private static readonly HashSet<string> SensitiveExact = new HashSet<string>(StringComparer.Ordinal)
        {
            "token", "bearer", "pwd", "sig", "signature", "cookie", "setcookie", "authorization", "proxyauthorization",
            "credential", "credentials", "xapikey", "sastoken", "sharedaccesssignature"
        };

        // Compound names ending in these are secrets too: "new_password", "clientSecret", "refresh_token", "sharepointApiKey"...
        private static readonly string[] SensitiveSuffixes =
        {
            "password", "passwd", "secret", "passphrase", "privatekey", "apikey", "connectionstring",
            "accesstoken", "refreshtoken", "idtoken", "authtoken", "bearertoken", "securitytoken", "sessiontoken", "authorization"
        };
        private static readonly Regex JwtLike = new Regex(@"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]*", RegexOptions.Compiled);
        private static readonly Regex KeyValueSecret = new Regex(
            @"(?i)(password|pwd|client_?secret|access_?token|refresh_?token|api_?key|secret|authorization)([""']?\s*[:=]\s*[""']?)(?:Bearer\s+)?[^;&\s"",']+",
            RegexOptions.Compiled);

        /// <summary>Scrubs secrets embedded inside free text (connection strings, JWTs, "password=..." fragments).</summary>
        public static string ScrubText(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            s = JwtLike.Replace(s, "***");
            return KeyValueSecret.Replace(s, "$1$2***");
        }
        private const int MaxStringLength = 20000;

        public static JObject Redact(JObject source)
        {
            if (source == null) return null;
            return (JObject)RedactToken(source.DeepClone());
        }

        private static JToken RedactToken(JToken t)
        {
            var o = t as JObject;
            if (o != null)
            {
                foreach (var p in o.Properties().ToList())
                {
                    if (IsSensitive(p.Name)) p.Value = "***";
                    else p.Value = RedactToken(p.Value);
                }
                return o;
            }
            var a = t as JArray;
            if (a != null)
            {
                for (var i = 0; i < a.Count; i++) a[i] = RedactToken(a[i]);
                return a;
            }
            if (t.Type == JTokenType.String)
            {
                var s = (string)t;
                if (s.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return "Bearer ***";
                s = ScrubText(s);
                if (s.Length > MaxStringLength) s = s.Substring(0, MaxStringLength) + "...[truncated]";
                return s;
            }
            return t;
        }

        public static bool IsSensitive(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            var sb = new StringBuilder(key.Length);
            foreach (var c in key)
                if (c != '_' && c != '-' && c != '.' && !char.IsWhiteSpace(c)) sb.Append(char.ToLowerInvariant(c));
            var k = sb.ToString();
            return SensitiveExact.Contains(k) || SensitiveSuffixes.Any(s => k.EndsWith(s, StringComparison.Ordinal));
        }
    }

    public sealed class AuditLog
    {
        private const int RingSize = 2000;
        private const int MaxArgsChars = 64 * 1024;
        private readonly object _lock = new object();
        private readonly LinkedList<AuditEntry> _ring = new LinkedList<AuditEntry>();
        private readonly string _folder;
        private readonly Func<int> _retentionDays;

        public event Action<AuditEntry> EntryAdded;

        public AuditLog(string folder, Func<int> retentionDays)
        {
            _folder = folder;
            _retentionDays = retentionDays ?? (() => 30);
        }

        public void Add(AuditEntry entry)
        {
            try
            {
                entry.Arguments = Redactor.Redact(entry.Arguments);
                if (entry.Arguments != null)
                {
                    var txt = entry.Arguments.ToString(Formatting.None);
                    if (txt.Length > MaxArgsChars)
                        entry.Arguments = new JObject { ["_truncated"] = true, ["_length"] = txt.Length, ["_preview"] = txt.Substring(0, 2000) };
                }
            }
            catch { entry.Arguments = new JObject { ["_redaction_failed"] = true }; }
            entry.Summary = Redactor.ScrubText(entry.Summary);
            lock (_lock)
            {
                _ring.AddFirst(entry);
                while (_ring.Count > RingSize) _ring.RemoveLast();
                WriteLine(entry);
            }
            var h = EntryAdded;
            if (h != null)
            {
                // A faulty UI subscriber must never turn a completed tool call into a failure.
                foreach (Action<AuditEntry> d in h.GetInvocationList())
                    try { d(entry); } catch { }
            }
        }

        public IList<AuditEntry> Recent()
        {
            lock (_lock) return _ring.ToList();
        }

        private void WriteLine(AuditEntry e)
        {
            if (string.IsNullOrEmpty(_folder)) return;
            try
            {
                Directory.CreateDirectory(_folder);
                var file = Path.Combine(_folder, "audit-" + e.TimestampUtc.ToString("yyyy-MM-dd") + ".jsonl");
                var line = JsonConvert.SerializeObject(new
                {
                    ts = e.TimestampUtc.ToString("o"),
                    session = e.Session,
                    client = e.Client,
                    tool = e.Tool,
                    connection = e.Connection,
                    impersonated = e.ImpersonatedUser,
                    args = e.Arguments,
                    outcome = e.Outcome,
                    summary = e.Summary,
                    ms = e.DurationMs
                }, Formatting.None);
                File.AppendAllText(file, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { /* auditing must never break a tool call; UI grid still has the entry */ }
        }

        public void PurgeOld()
        {
            try
            {
                if (string.IsNullOrEmpty(_folder) || !Directory.Exists(_folder)) return;
                var cutoff = DateTime.UtcNow.AddDays(-_retentionDays());
                foreach (var f in Directory.GetFiles(_folder, "audit-*.jsonl"))
                {
                    try { if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f); } catch { }
                }
            }
            catch { }
        }
    }
}
