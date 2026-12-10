using System;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Tools
{
    public sealed class StartImpersonationTool : ConnectionTool
    {
        public override string Name { get { return "start_impersonation"; } }

        public override string Description
        {
            get
            {
                return "Makes all following SDK and Web API calls on THIS connection run as another Dataverse user (so you can reproduce what that user sees). " +
                    "Identify the user by email, domain name/UPN or systemuserid. Lasts ttlMinutes (default from plugin settings, 30) or until end_impersonation; " +
                    "it only affects this MCP session and this connection, and the plugin shows a red banner while it is active. " +
                    "Requires the signed-in user to hold the 'Act on Behalf of Another User' privilege (Delegate role). A HUMAN MUST APPROVE every start in a dialog (it shows the user's security roles); denied or unanswered = refused. Writes while impersonating still follow the connection's write mode.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["user"] = Schema.Str("Email address, domain name/UPN, or systemuserid (GUID) of the user to act as."),
                    ["ttlMinutes"] = Schema.Int("How long the impersonation lasts (1-480). Default from settings (30).", 1, 480)
                }, "connection", "user");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var who = call.Args.Str("user", true).Trim();
            var ttl = call.Args.Int("ttlMinutes") ?? call.Svc.Settings().ImpersonationTtlMinutes;
            ttl = Math.Max(1, Math.Min(480, ttl));

            var user = UserLookup.Resolve(call.Lease.BaseClient, who, call.Connection.Name);

            if (user.GetAttributeValue<bool>("isdisabled"))
                throw new ToolException("User '" + user.GetAttributeValue<string>("fullname") + "' is disabled and cannot be impersonated.");

            // A human approves every impersonation (whatever the write mode): it widens what the agent can read and do.
            var label = user.GetAttributeValue<string>("fullname") + " <" +
                (user.GetAttributeValue<string>("internalemailaddress") ?? user.GetAttributeValue<string>("domainname")) + ">";
            call.Svc.Guard.AuthorizeImpersonation(call.Connection, label, new JObject
            {
                ["user"] = label,
                ["systemuserid"] = user.Id.ToString(),
                ["securityRoles"] = RoleNames(call, user.Id),
                ["minutes"] = ttl,
                ["connectionWriteMode"] = call.Svc.Guard.GetPolicy(call.Connection).Mode.ToString()
            }, call.Lease);

            var state = new ImpersonationState
            {
                SessionId = call.Context.Session.Id,
                ConnectionId = call.Connection.Id,
                ConnectionName = call.Connection.Name,
                UserId = user.Id,
                UserName = user.GetAttributeValue<string>("fullname"),
                Email = user.GetAttributeValue<string>("internalemailaddress") ?? user.GetAttributeValue<string>("domainname"),
                StartedUtc = DateTime.UtcNow,
                ExpiresUtc = DateTime.UtcNow.AddMinutes(ttl)
            };

            var mgr = call.Svc.Impersonation;
            mgr.Start(state);
            try
            {
                var clone = mgr.GetOrCreateClone(state, call.Lease.BaseClient, call.Svc.Connections.FindDetail(call.Connection.Id));
                var check = (WhoAmIResponse)clone.Execute(new WhoAmIRequest());
                if (check.UserId != user.Id)
                    throw new ToolException("Impersonation check failed: Dataverse reports user " + check.UserId + " instead of " + user.Id + ".");
            }
            catch (ToolException) { mgr.End(state.SessionId, state.ConnectionId); throw; }
            catch (Exception ex)
            {
                mgr.End(state.SessionId, state.ConnectionId);
                throw Translate(call.Connection, ex);
            }

            return ToolResult.Ok(new JObject
            {
                ["impersonating"] = true,
                ["connection"] = call.Connection.Name,
                ["user"] = new JObject { ["id"] = user.Id.ToString(), ["name"] = state.UserName, ["email"] = state.Email },
                ["expiresUtc"] = state.ExpiresUtc.ToString("o"),
                ["note"] = "All further calls on this connection in this session run as this user until end_impersonation or expiry."
            });
        }

        /// <summary>The user's directly assigned security roles, so the approver sees e.g. "System Administrator". Best effort.</summary>
        private static JToken RoleNames(ToolCall call, Guid userId)
        {
            try
            {
                var q = new QueryExpression("role") { ColumnSet = new ColumnSet("name"), Distinct = true };
                var link = q.AddLink("systemuserroles", "roleid", "roleid");
                link.LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, userId);
                var names = call.Lease.BaseClient.RetrieveMultiple(q).Entities
                    .Select(e => e.GetAttributeValue<string>("name")).Where(n => !string.IsNullOrEmpty(n)).OrderBy(n => n).ToArray();
                return names.Length == 0 ? (JToken)"(no directly assigned roles; may inherit roles from teams)" : new JArray(names.Cast<object>().ToArray());
            }
            catch (Exception ex) { return "(could not read roles: " + ex.Message + ")"; }
        }
    }

    public sealed class EndImpersonationTool : ConnectionTool
    {
        public override string Name { get { return "end_impersonation"; } }

        public override string Description
        {
            get { return "Stops impersonating on this connection so calls run as the signed-in user again. Other connections are unaffected."; }
        }

        public override JObject InputSchema
        {
            get { return Schema.Object(new JObject { ["connection"] = ConnectionProp() }, "connection"); }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var was = call.Svc.Impersonation.End(call.Context.Session.Id, call.Connection.Id);
            return ToolResult.Ok(new JObject
            {
                ["impersonating"] = false,
                ["connection"] = call.Connection.Name,
                ["note"] = was ? "Impersonation ended." : "No impersonation was active on this connection."
            });
        }
    }
}
