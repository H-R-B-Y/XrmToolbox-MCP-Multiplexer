using System;
using System.Threading;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Mcp;
using DataverseMcpMultiplexer.Settings;

namespace DataverseMcpMultiplexer.Guardrails
{
    public sealed class ConfirmRequest
    {
        public string ConnectionName { get; set; }
        public string OrgUrl { get; set; }
        public bool IsProd { get; set; }
        public string ImpersonatedUser { get; set; }
        public string Operation { get; set; }
        public string Description { get; set; }
        public string PayloadJson { get; set; }
        public int TimeoutSeconds { get; set; }
        /// <summary>Optional dialog title; defaults to "Confirm write" / "PRODUCTION write - confirm".</summary>
        public string Title { get; set; }
    }

    /// <summary>
    /// Lets the guard wait for a human without holding the connection: the caller's per-connection lock is released while the
    /// dialog is open, and afterwards the guard checks that what was approved is still valid (connection still enabled,
    /// impersonation still the same). Implemented by ClientLease.
    /// </summary>
    public interface IApprovalScope
    {
        IDisposable ReleaseWhileWaiting();
        /// <summary>Throws ToolException when the call must not go ahead after the approval.</summary>
        void EnsureStillValid();
    }

    public interface IConfirmPrompt
    {
        /// <summary>Blocks the calling (background) thread until the user answers or the timeout elapses. Timeout = deny.</summary>
        bool Confirm(ConfirmRequest request);
    }

    public sealed class EffectivePolicy
    {
        public WriteMode Mode { get; set; }
        public bool IsProd { get; set; }
    }

    public sealed class WriteGuard
    {
        private readonly Func<MultiplexerSettings> _settings;
        private readonly IConfirmPrompt _prompt;

        public WriteGuard(Func<MultiplexerSettings> settings, IConfirmPrompt prompt)
        {
            _settings = settings;
            _prompt = prompt;
        }

        public EffectivePolicy GetPolicy(ConnectionInfo conn)
        {
            var cs = _settings().ForConnection(conn.Id);
            // Fail closed: every connection is production unless a human acknowledged otherwise in the plugin UI.
            var isProd = cs.IsProd;
            var mode = cs.Mode;
            // Fail closed: an unknown/corrupt enum value (e.g. hand-edited settings) is treated as read-only.
            if (mode != WriteMode.Write && mode != WriteMode.WriteWithConfirm) mode = WriteMode.ReadOnly;
            // Production can never be written silently.
            if (isProd && mode == WriteMode.Write) mode = WriteMode.WriteWithConfirm;
            return new EffectivePolicy { Mode = mode, IsProd = isProd };
        }

        /// <summary>
        /// Call immediately before any mutating operation. Throws ToolException (surfaced to the MCP client as isError) unless allowed.
        /// Returns true when a human was asked (so the caller should re-check anything it read before asking).
        /// </summary>
        public bool AuthorizeWrite(ConnectionInfo conn, string operation, string description, JToken payload, string impersonatedUser, IApprovalScope scope = null)
        {
            var policy = GetPolicy(conn);
            if (policy.Mode == WriteMode.ReadOnly)
                throw new ToolException("Connection '" + conn.Name + "' is read-only. A human must enable writes for it in the Dataverse MCP Multiplexer plugin " +
                    "(Connections tab > Write mode). This cannot be changed through MCP tools.");

            if (policy.Mode != WriteMode.WriteWithConfirm) return false;

            var seconds = Math.Max(5, Math.Min(3600, _settings().ConfirmTimeoutSeconds));
            var allowed = Ask(scope, new ConfirmRequest
            {
                ConnectionName = conn.Name,
                OrgUrl = conn.OrgUrl,
                IsProd = policy.IsProd,
                ImpersonatedUser = impersonatedUser,
                Operation = operation,
                Description = description,
                PayloadJson = payload == null ? null : payload.ToString(Newtonsoft.Json.Formatting.Indented),
                TimeoutSeconds = seconds
            });
            if (!allowed)
                throw new ToolException("Write to '" + conn.Name + "' was denied (or the " + seconds + "s confirmation timed out). Nothing was written.");
            // The policy may have been tightened while the dialog was open (e.g. switched to ReadOnly): honour the newer setting.
            if (GetPolicy(conn).Mode == WriteMode.ReadOnly)
                throw new ToolException("Connection '" + conn.Name + "' was made read-only while the approval was pending. Nothing was written.");
            return true;
        }

        /// <summary>
        /// Impersonation widens what the agent can read and do (possibly as an administrator), so a human must approve every start,
        /// whatever the connection's write mode. No prompt available = deny.
        /// </summary>
        public void AuthorizeImpersonation(ConnectionInfo conn, string userLabel, JToken details, IApprovalScope scope = null)
        {
            var seconds = Math.Max(5, Math.Min(3600, _settings().ConfirmTimeoutSeconds));
            var allowed = Ask(scope, new ConfirmRequest
            {
                Title = "Confirm impersonation",
                ConnectionName = conn.Name,
                OrgUrl = conn.OrgUrl,
                IsProd = GetPolicy(conn).IsProd,
                ImpersonatedUser = userLabel,
                Operation = "start_impersonation",
                Description = "The agent asks to act as " + userLabel + " on this connection. It will see and (if writes are enabled) change data with that user's permissions.",
                PayloadJson = details == null ? null : details.ToString(Newtonsoft.Json.Formatting.Indented),
                TimeoutSeconds = seconds
            });
            if (!allowed)
                throw new ToolException("Impersonation of " + userLabel + " on '" + conn.Name + "' was denied (or the " + seconds + "s confirmation timed out).");
        }

        private bool Ask(IApprovalScope scope, ConfirmRequest request)
        {
            if (_prompt == null) return false;
            bool allowed;
            using (scope == null ? null : scope.ReleaseWhileWaiting())
                allowed = _prompt.Confirm(request);
            if (allowed && scope != null) scope.EnsureStillValid();
            return allowed;
        }

        /// <summary>Read-only check without prompting; used so dry-runs can still explain that a real run would be refused.</summary>
        public bool WouldBlock(ConnectionInfo conn)
        {
            return GetPolicy(conn).Mode == WriteMode.ReadOnly;
        }
    }
}
