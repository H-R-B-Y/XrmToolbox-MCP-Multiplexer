using System;
using System.Diagnostics;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Guardrails
{
    public sealed class AuditingInvoker : IToolInvoker
    {
        private readonly AuditLog _log;
        private readonly Func<McpSession, string, string> _impersonatedUser;

        public AuditingInvoker(AuditLog log, Func<McpSession, string, string> impersonatedUser)
        {
            _log = log;
            _impersonatedUser = impersonatedUser ?? ((s, c) => null);
        }

        public ToolResult Invoke(IMcpTool tool, ToolContext context, JObject arguments)
        {
            var sw = Stopwatch.StartNew();
            ToolResult result = null;
            string outcome = "ok";
            string summary = null;
            var connection = ConnectionOf(arguments);
            var impersonated = SafeImpersonated(context.Session, connection);
            try
            {
                result = tool.Execute(context, arguments);
                if (result.IsError) { outcome = "error"; summary = Trim(result.Text); }
                else summary = Trim(result.Text);
                return result;
            }
            catch (Exception ex)
            {
                outcome = "error";
                summary = ex.GetType().Name + ": " + ex.Message;
                throw;
            }
            finally
            {
                sw.Stop();
                _log.Add(new AuditEntry
                {
                    TimestampUtc = DateTime.UtcNow,
                    Session = context.Session == null ? null : context.Session.Id,
                    Client = context.Session == null ? null : context.Session.ClientName,
                    Tool = tool.Name,
                    Connection = connection,
                    ImpersonatedUser = impersonated,
                    Arguments = arguments,
                    Outcome = outcome,
                    Summary = summary,
                    DurationMs = sw.ElapsedMilliseconds
                });
            }
        }

        /// <summary>The connection(s) a call targets: 'connection', or 'source -> target' for the two-connection compare tools.</summary>
        internal static string ConnectionOf(JObject arguments)
        {
            if (arguments == null) return null;
            var c = arguments.Str("connection");
            if (!string.IsNullOrEmpty(c)) return c;
            var s = arguments.Str("sourceConnection");
            var t = arguments.Str("targetConnection");
            if (string.IsNullOrEmpty(s) && string.IsNullOrEmpty(t)) return null;
            return (s ?? "?") + " -> " + (t ?? "?");
        }

        private string SafeImpersonated(McpSession session, string connection)
        {
            try { return session == null || connection == null ? null : _impersonatedUser(session, connection); }
            catch { return null; }
        }

        private static string Trim(string s)
        {
            if (s == null) return null;
            return s.Length <= 500 ? s : s.Substring(0, 500) + "...";
        }
    }
}
