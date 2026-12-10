using System;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Tools
{
    public sealed class ListConnectionsTool : IMcpTool
    {
        public string Name { get { return "list_connections"; } }

        public string Description
        {
            get
            {
                return "Lists the Dataverse connections the user has enabled for MCP in the plugin (name, id, org URL, tenant, environment label, write mode, prod flag). " +
                    "Call this first: every other tool needs a 'connection' name from here. No secrets are returned. " +
                    "writeMode shows whether you may change data on that connection (ReadOnly by default; only a human can change it in the plugin). " +
                    "Optional 'filter' does a case-insensitive substring match on name, org URL or environment label.";
            }
        }

        public JObject InputSchema
        {
            get { return Schema.Object(new JObject { ["filter"] = Schema.Str("Optional substring to filter connections by name/URL/label.") }); }
        }

        public ToolResult Execute(ToolContext context, JObject arguments)
        {
            var svc = context.Services.Get<MultiplexerServices>();
            var filter = arguments.Str("filter");
            var items = svc.Connections.List().Where(c =>
                string.IsNullOrEmpty(filter) ||
                Contains(c.Name, filter) || Contains(c.OrgUrl, filter) || Contains(c.EnvironmentLabel, filter)).ToList();

            var arr = new JArray();
            foreach (var c in items)
            {
                var p = svc.Guard.GetPolicy(c);
                var imp = svc.Impersonation.GetActive(context.Session == null ? null : context.Session.Id, c.Id);
                arr.Add(new JObject
                {
                    ["name"] = c.Name,
                    ["id"] = c.Id,
                    ["orgUrl"] = c.OrgUrl,
                    ["tenantId"] = c.TenantId,
                    ["environmentLabel"] = c.EnvironmentLabel,
                    ["authType"] = c.AuthType,
                    ["writeMode"] = p.Mode.ToString(),
                    ["isProd"] = p.IsProd,
                    ["impersonating"] = imp == null ? null : imp.Label
                });
            }
            return ToolResult.Ok(new JObject { ["count"] = arr.Count, ["connections"] = arr });
        }

        private static bool Contains(string s, string f)
        {
            return s != null && s.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    public sealed class WhoAmITool : ConnectionTool
    {
        public override string Name { get { return "whoami"; } }

        public override string Description
        {
            get
            {
                return "Returns the identity Dataverse sees on this connection: user id, name, email, business unit and organization. " +
                    "If impersonation is active (start_impersonation) both the real signed-in user and the impersonated user are shown. " +
                    "Use it to confirm which tenant/user you are acting as before reading or changing data.";
            }
        }

        public override JObject InputSchema
        {
            get { return Schema.Object(new JObject { ["connection"] = ConnectionProp() }, "connection"); }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var result = new JObject
            {
                ["connection"] = call.Connection.Name,
                ["orgUrl"] = call.Lease.OrgBaseUrl,
                ["organizationName"] = call.Lease.BaseClient.ConnectedOrgFriendlyName,
                ["organizationVersion"] = call.Lease.BaseClient.ConnectedOrgVersion == null ? null : call.Lease.BaseClient.ConnectedOrgVersion.ToString()
            };

            result["signedInUser"] = Identity(call.Lease.BaseClient);
            if (call.Lease.Impersonation != null)
            {
                var imp = Identity(call.Lease.Client);
                imp["expiresUtc"] = call.Lease.Impersonation.ExpiresUtc.ToString("o");
                result["impersonatedUser"] = imp;
            }
            return ToolResult.Ok(result);
        }

        private static JObject Identity(Microsoft.Xrm.Tooling.Connector.CrmServiceClient client)
        {
            var who = (WhoAmIResponse)client.Execute(new WhoAmIRequest());
            var o = new JObject
            {
                ["userId"] = who.UserId.ToString(),
                ["businessUnitId"] = who.BusinessUnitId.ToString(),
                ["organizationId"] = who.OrganizationId.ToString()
            };
            try
            {
                var u = client.Retrieve("systemuser", who.UserId, new ColumnSet("fullname", "internalemailaddress", "domainname", "businessunitid"));
                o["name"] = u.GetAttributeValue<string>("fullname");
                o["email"] = u.GetAttributeValue<string>("internalemailaddress");
                o["domainName"] = u.GetAttributeValue<string>("domainname");
                var bu = u.GetAttributeValue<EntityReference>("businessunitid");
                if (bu != null) o["businessUnit"] = bu.Name;
            }
            catch { /* application users / restricted reads: id-only is fine */ }
            return o;
        }
    }
}
