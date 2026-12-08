using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using McTools.Xrm.Connection;
using Microsoft.Xrm.Tooling.Connector;
using XrmMcpBridge.Mcp;

namespace XrmMcpBridge.Dataverse
{
    /// <summary>
    /// Enumerates the user's saved XrmToolBox connections and hands out live clients for any of them by name.
    /// Uses the host's ConnectionManager singleton (same AppDomain) and ConnectionDetail.GetCrmServiceClient();
    /// deliberately never calls ConnectionManager.ConnectToServer, which would hijack the host's main connection.
    /// </summary>
    public sealed class ConnectionRegistry
    {
        private readonly object _gatesLock = new object();
        private readonly Dictionary<string, object> _gates = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private readonly ImpersonationManager _impersonation;
        private readonly Func<string, bool> _isEnabled;

        public ConnectionRegistry(ImpersonationManager impersonation, Func<string, bool> isEnabled)
        {
            _impersonation = impersonation;
            _isEnabled = isEnabled;
        }

        public bool IsEnabled(string connectionId) { return _isEnabled(connectionId); }

        public ImpersonationManager Impersonation { get { return _impersonation; } }

        /// <summary>Every saved connection (for the plugin UI only; never expose to MCP clients).</summary>
        public IList<ConnectionInfo> ListAll()
        {
            return Details().Select(d => ToInfo(d.Key, d.Value)).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Only the connections a human explicitly enabled for MCP.</summary>
        public IList<ConnectionInfo> List()
        {
            return ListAll().Where(c => _isEnabled(c.Id)).ToList();
        }

        public ConnectionInfo Resolve(string nameOrId)
        {
            var match = ConnectionNameResolver.Resolve(List(), nameOrId);
            if (match.Match == null)
                throw new ToolException(match.Error + " Only connections a human has enabled for MCP in the plugin's Connections tab are available.");
            return match.Match;
        }

        /// <summary>
        /// Opens a serialized lease on a connection. Calls to one connection run one at a time; different connections run in parallel.
        /// If the MCP session has an active impersonation for this connection, the lease's Client is an impersonating clone.
        /// </summary>
        public ClientLease Open(ConnectionInfo info, McpSession session)
        {
            if (!_isEnabled(info.Id))
                throw new ToolException("Connection '" + info.Name + "' is not enabled for MCP. A human must enable it in the plugin's Connections tab.");
            var gate = GateFor(info.Id);
            Monitor.Enter(gate);
            try
            {
                var detail = FindDetail(info.Id);
                var baseClient = GetBaseClient(detail, info);
                var imp = session == null ? null : _impersonation.GetActive(session.Id, info.Id);
                CrmServiceClient client = baseClient;
                if (imp != null) client = _impersonation.GetOrCreateClone(imp, baseClient, detail);
                return new ClientLease(this, gate, info, baseClient, client, imp, OrgBaseUrl(baseClient, detail));
            }
            catch
            {
                Monitor.Exit(gate);
                throw;
            }
        }

        internal void Release(object gate) { Monitor.Exit(gate); }

        internal ConnectionDetail FindDetail(string id)
        {
            ConnectionDetail d;
            if (!Details().TryGetValue(id, out d))
                throw new ToolException("Connection is no longer saved in XrmToolBox. Call list_connections again.");
            return d;
        }

        private object GateFor(string id)
        {
            lock (_gatesLock)
            {
                object g;
                if (!_gates.TryGetValue(id, out g)) { g = new object(); _gates[id] = g; }
                return g;
            }
        }

        private static CrmServiceClient GetBaseClient(ConnectionDetail detail, ConnectionInfo info)
        {
            CrmServiceClient client;
            try
            {
                client = detail.GetCrmServiceClient(false);
            }
            catch (Exception ex)
            {
                throw new ToolException("Could not connect to '" + info.Name + "': " + ex.Message +
                    ". If this connection needs an interactive sign-in or a saved password, connect to it once in XrmToolBox (or re-enter the password) and try again.", ex);
            }

            if (client == null || !client.IsReady)
            {
                var why = client == null ? "no client was created" : (client.LastCrmError ?? "not ready");
                throw new ToolException("Connection '" + info.Name + "' is not ready: " + why +
                    ". Reconnect to it in XrmToolBox (sign-in may have expired) and try again.");
            }
            return client;
        }

        private static string OrgBaseUrl(CrmServiceClient client, ConnectionDetail detail)
        {
            Uri uri = client.CrmConnectOrgUriActual;
            if (uri == null)
            {
                var s = detail.OrganizationServiceUrl ?? detail.OriginalUrl ?? detail.WebApplicationUrl;
                if (string.IsNullOrEmpty(s) || !Uri.TryCreate(s, UriKind.Absolute, out uri)) return null;
            }
            return uri.GetLeftPart(UriPartial.Authority);
        }

        // ---- enumeration ------------------------------------------------------------------------------------

        private static Dictionary<string, ConnectionDetail> Details()
        {
            var result = new Dictionary<string, ConnectionDetail>(StringComparer.OrdinalIgnoreCase);
            var mgr = ConnectionManager.Instance;

            var files = mgr.ConnectionsFilesList == null ? null : mgr.ConnectionsFilesList.Files;
            if (files != null)
            {
                foreach (var f in files.ToList())
                {
                    try
                    {
                        if (f.Connections == null) f.Reload();
                        AddAll(result, f.Connections == null ? null : f.Connections.Connections);
                    }
                    catch { /* one unreadable connection file must not hide the others */ }
                }
            }

            // Active file (may not be represented in the files list on older layouts).
            try { AddAll(result, mgr.ConnectionsList == null ? null : mgr.ConnectionsList.Connections); } catch { }
            return result;
        }

        private static void AddAll(Dictionary<string, ConnectionDetail> into, IEnumerable<ConnectionDetail> details)
        {
            if (details == null) return;
            foreach (var d in details.ToList())
            {
                if (d == null || !d.ConnectionId.HasValue) continue;
                var id = d.ConnectionId.Value.ToString();
                if (!into.ContainsKey(id)) into[id] = d;
            }
        }

        private static ConnectionInfo ToInfo(string id, ConnectionDetail d)
        {
            string org = d.OriginalUrl;
            if (string.IsNullOrEmpty(org)) org = d.WebApplicationUrl;
            if (string.IsNullOrEmpty(org)) org = d.OrganizationServiceUrl;
            Uri u;
            if (!string.IsNullOrEmpty(org) && Uri.TryCreate(org, UriKind.Absolute, out u)) org = u.GetLeftPart(UriPartial.Authority);

            string auth;
            try { auth = d.NewAuthType.ToString(); } catch { auth = null; }

            string label = d.EnvironmentText;
            if (string.IsNullOrEmpty(label) && d.EnvironmentHighlightingInfo != null) label = d.EnvironmentHighlightingInfo.Text;

            return new ConnectionInfo
            {
                Id = id,
                Name = d.ConnectionName,
                OrgUrl = org,
                TenantId = d.TenantId == Guid.Empty ? null : d.TenantId.ToString(),
                EnvironmentLabel = label,
                AuthType = auth,
                FileName = d.ParentConnectionFile == null ? null : d.ParentConnectionFile.Name
            };
        }
    }

    public sealed class ClientLease : IDisposable
    {
        private readonly ConnectionRegistry _owner;
        private readonly object _gate;
        private bool _released;

        public ConnectionInfo Connection { get; private set; }
        /// <summary>Client to use for calls: an impersonating clone when impersonation is active, else the shared base client.</summary>
        public CrmServiceClient Client { get; private set; }
        public CrmServiceClient BaseClient { get; private set; }
        public ImpersonationState Impersonation { get; private set; }
        public string OrgBaseUrl { get; private set; }

        internal ClientLease(ConnectionRegistry owner, object gate, ConnectionInfo info, CrmServiceClient baseClient,
            CrmServiceClient client, ImpersonationState imp, string orgBaseUrl)
        {
            _owner = owner; _gate = gate; Connection = info; BaseClient = baseClient; Client = client;
            Impersonation = imp; OrgBaseUrl = orgBaseUrl;
        }

        public string ImpersonatedUserLabel { get { return Impersonation == null ? null : Impersonation.Label; } }

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            _owner.Release(_gate);
        }
    }
}
