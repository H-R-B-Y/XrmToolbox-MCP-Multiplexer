using System;
using System.Threading;
using Newtonsoft.Json.Linq;
using XrmMcpBridge.Dataverse;
using XrmMcpBridge.Mcp;
using XrmMcpBridge.Settings;

namespace XrmMcpBridge.Guardrails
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
        private readonly Func<BridgeSettings> _settings;
        private readonly IConfirmPrompt _prompt;

        public WriteGuard(Func<BridgeSettings> settings, IConfirmPrompt prompt)
        {
            _settings = settings;
            _prompt = prompt;
        }

        public EffectivePolicy GetPolicy(ConnectionInfo conn)
        {
            var cs = _settings().ForConnection(conn.Id);
            var isProd = cs.ProdOverride ?? ProdHeuristic.Guess(conn.Name, conn.EnvironmentLabel, conn.OrgUrl);
            var mode = cs.Mode;
            // Fail closed: an unknown/corrupt enum value (e.g. hand-edited settings) is treated as read-only.
            if (mode != WriteMode.Write && mode != WriteMode.WriteWithConfirm) mode = WriteMode.ReadOnly;
            // Production can never be written silently.
            if (isProd && mode == WriteMode.Write) mode = WriteMode.WriteWithConfirm;
            return new EffectivePolicy { Mode = mode, IsProd = isProd };
        }

        /// <summary>
        /// Call immediately before any mutating operation. Throws ToolException (surfaced to Claude as isError) unless allowed.
        /// </summary>
        public void AuthorizeWrite(ConnectionInfo conn, string operation, string description, JToken payload, string impersonatedUser)
        {
            var policy = GetPolicy(conn);
            if (policy.Mode == WriteMode.ReadOnly)
                throw new ToolException("Connection '" + conn.Name + "' is read-only. A human must enable writes for it in the XrmToolBox MCP Bridge plugin " +
                    "(Connections tab > Write mode). This cannot be changed through MCP tools.");

            if (policy.Mode == WriteMode.WriteWithConfirm)
            {
                var seconds = Math.Max(5, Math.Min(3600, _settings().ConfirmTimeoutSeconds));
                var allowed = _prompt != null && _prompt.Confirm(new ConfirmRequest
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
            }
        }

        /// <summary>Read-only check without prompting; used so dry-runs can still explain that a real run would be refused.</summary>
        public bool WouldBlock(ConnectionInfo conn)
        {
            return GetPolicy(conn).Mode == WriteMode.ReadOnly;
        }
    }
}
