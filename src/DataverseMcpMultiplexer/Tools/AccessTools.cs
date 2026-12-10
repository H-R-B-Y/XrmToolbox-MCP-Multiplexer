using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Tooling.Connector;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Tools
{
    internal static class AccessSupport
    {
        public static readonly string[] PrivilegePrefixes =
        {
            "prvAppendTo", "prvAppend", "prvAssign", "prvCreate", "prvDelete", "prvRead", "prvShare", "prvWrite"
        };

        /// <summary>Roles as (roleid, name, teamid?) rows. teamIds null => roles of the user directly.</summary>
        public static List<Entity> DirectRoles(CrmServiceClient c, Guid userId)
        {
            var q = new QueryExpression("role") { ColumnSet = new ColumnSet("roleid", "name", "businessunitid") };
            var link = q.AddLink("systemuserroles", "roleid", "roleid", JoinOperator.Inner);
            link.LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, userId);
            return c.RetrieveMultiple(q).Entities.ToList();
        }

        public static List<Entity> Teams(CrmServiceClient c, Guid userId)
        {
            var q = new QueryExpression("team") { ColumnSet = new ColumnSet("teamid", "name", "teamtype", "businessunitid") };
            var link = q.AddLink("teammembership", "teamid", "teamid", JoinOperator.Inner);
            link.LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, userId);
            return c.RetrieveMultiple(q).Entities.ToList();
        }

        /// <summary>Roles assigned to teams, each row carrying alias "tr.teamid".</summary>
        public static List<Entity> TeamRoles(CrmServiceClient c, IEnumerable<Guid> teamIds)
        {
            var ids = teamIds.Cast<object>().ToArray();
            if (ids.Length == 0) return new List<Entity>();
            var q = new QueryExpression("role") { ColumnSet = new ColumnSet("roleid", "name") };
            var link = q.AddLink("teamroles", "roleid", "roleid", JoinOperator.Inner);
            link.EntityAlias = "tr";
            link.Columns = new ColumnSet("teamid");
            link.LinkCriteria.AddCondition("teamid", ConditionOperator.In, ids);
            return c.RetrieveMultiple(q).Entities.ToList();
        }

        public static string RightsNames(AccessRights r)
        {
            return string.Join(", ", RightsList(r));
        }

        public static List<string> RightsList(AccessRights r)
        {
            var list = new List<string>();
            foreach (AccessRights v in Enum.GetValues(typeof(AccessRights)))
            {
                if (v == AccessRights.None) continue;
                if ((r & v) == v) list.Add(v.ToString());
            }
            return list;
        }

        public static string NameOf(CrmServiceClient c, EntityReference er)
        {
            if (er == null) return null;
            if (!string.IsNullOrEmpty(er.Name)) return er.Name;
            try
            {
                var attr = er.LogicalName == "systemuser" ? "fullname" : "name";
                var e = c.Retrieve(er.LogicalName, er.Id, new ColumnSet(attr));
                return e.GetAttributeValue<string>(attr);
            }
            catch { return null; }
        }
    }

    public sealed class GetUserAccessTool : ConnectionTool
    {
        public override string Name { get { return "get_user_access"; } }

        public override string Description
        {
            get
            {
                return "Explains what a Dataverse user is allowed to do: the user, their business unit, direct security roles, teams they belong to (with each team's roles, and which roles arrive via which team), " +
                    "and their effective privileges with depth (Basic/Local/Deep/Global) from RetrieveUserPrivileges. " +
                    "Use it to answer 'why can't this user do X' or 'what roles give access to entity Y'. Pass 'entity' (logical name, e.g. 'account') to keep only that entity's privileges grouped by create/read/write/delete/append/appendto/assign/share; " +
                    "without it the privilege list is capped at 300 entries. Read-only; always uses the signed-in identity, not any active impersonation." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["user"] = Schema.Str("User email (internalemailaddress), domain name/UPN, or systemuserid GUID."),
                    ["entity"] = Schema.EntityLogicalName("Optional; only privileges for this table are returned."),
                    ["includePrivileges"] = Schema.Bool("Include the effective privilege list. Default true.")
                }, "connection", "user");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var client = call.Lease.BaseClient;
            var user = UserLookup.Resolve(client, call.Args.Str("user", true), call.Connection.Name);
            var entity = call.Args.Str("entity");
            var includePriv = call.Args.Bool("includePrivileges", true);

            var result = new JObject
            {
                ["user"] = new JObject
                {
                    ["id"] = user.Id.ToString(),
                    ["name"] = user.GetAttributeValue<string>("fullname"),
                    ["email"] = user.GetAttributeValue<string>("internalemailaddress"),
                    ["domainName"] = user.GetAttributeValue<string>("domainname"),
                    ["disabled"] = user.GetAttributeValue<bool>("isdisabled")
                }
            };

            var bu = user.GetAttributeValue<EntityReference>("businessunitid");
            if (bu != null) result["businessUnit"] = new JObject { ["id"] = bu.Id.ToString(), ["name"] = AccessSupport.NameOf(client, bu) };

            var direct = AccessSupport.DirectRoles(client, user.Id);
            result["directRoles"] = new JArray(direct.OrderBy(r => r.GetAttributeValue<string>("name"), StringComparer.OrdinalIgnoreCase)
                .Select(r => (object)new JObject { ["id"] = r.Id.ToString(), ["name"] = r.GetAttributeValue<string>("name") }).ToArray());

            var teams = AccessSupport.Teams(client, user.Id);
            var teamRoleRows = AccessSupport.TeamRoles(client, teams.Select(t => t.Id));
            var teamName = teams.ToDictionary(t => t.Id, t => t.GetAttributeValue<string>("name"));
            var rolesByTeam = new Dictionary<Guid, List<string>>();
            var teamsByRole = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in teamRoleRows)
            {
                AliasedValue av;
                if (!r.Attributes.Contains("tr.teamid")) continue;
                av = (AliasedValue)r["tr.teamid"];
                var tid = (Guid)av.Value;
                var rn = r.GetAttributeValue<string>("name") ?? r.Id.ToString();
                List<string> l;
                if (!rolesByTeam.TryGetValue(tid, out l)) rolesByTeam[tid] = l = new List<string>();
                l.Add(rn);
                string tn;
                if (!teamName.TryGetValue(tid, out tn)) tn = tid.ToString();
                if (!teamsByRole.TryGetValue(rn, out l)) teamsByRole[rn] = l = new List<string>();
                l.Add(tn);
            }
            result["teams"] = new JArray(teams.OrderBy(t => t.GetAttributeValue<string>("name"), StringComparer.OrdinalIgnoreCase).Select(t =>
            {
                List<string> roles;
                rolesByTeam.TryGetValue(t.Id, out roles);
                var o = new JObject { ["id"] = t.Id.ToString(), ["name"] = t.GetAttributeValue<string>("name") };
                var tt = t.GetAttributeValue<OptionSetValue>("teamtype");
                if (tt != null) o["teamType"] = tt.Value == 0 ? "Owner" : tt.Value == 1 ? "Access" : tt.Value == 2 ? "AAD security group" : tt.Value == 3 ? "AAD office group" : tt.Value.ToString();
                o["roles"] = new JArray((roles ?? new List<string>()).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Cast<object>().ToArray());
                return (object)o;
            }).ToArray());
            result["rolesViaTeams"] = new JArray(teamsByRole.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                .Select(k => (object)new JObject { ["role"] = k.Key, ["viaTeams"] = new JArray(k.Value.Distinct().Cast<object>().ToArray()) }).ToArray());

            if (includePriv) result["privileges"] = Privileges(client, user.Id, entity);
            return ToolResult.Ok(result);
        }

        private static JToken Privileges(CrmServiceClient client, Guid userId, string entity)
        {
            var resp = (RetrieveUserPrivilegesResponse)client.Execute(new RetrieveUserPrivilegesRequest { UserId = userId });
            var best = new Dictionary<Guid, PrivilegeDepth>();
            foreach (var rp in resp.RolePrivileges ?? new RolePrivilege[0])
            {
                PrivilegeDepth d;
                if (!best.TryGetValue(rp.PrivilegeId, out d) || rp.Depth > d) best[rp.PrivilegeId] = rp.Depth;
            }

            var names = new Dictionary<Guid, string>();
            var ids = best.Keys.ToList();
            for (var i = 0; i < ids.Count; i += 100)
            {
                var chunk = ids.Skip(i).Take(100).Cast<object>().ToArray();
                var q = new QueryExpression("privilege") { ColumnSet = new ColumnSet("privilegeid", "name") };
                q.Criteria.AddCondition("privilegeid", ConditionOperator.In, chunk);
                foreach (var p in client.RetrieveMultiple(q).Entities) names[p.Id] = p.GetAttributeValue<string>("name");
            }

            var all = best.Select(kv => new { Name = names.ContainsKey(kv.Key) ? names[kv.Key] : kv.Key.ToString(), Depth = kv.Value })
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();

            if (!string.IsNullOrWhiteSpace(entity))
            {
                var ent = entity.Trim();
                var matched = all.Where(x => x.Name.IndexOf(ent, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                var grouped = new JObject();
                var other = new JArray();
                foreach (var m in matched)
                {
                    var prefix = AccessSupport.PrivilegePrefixes.FirstOrDefault(p => m.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(m.Name.Substring(p.Length), ent, StringComparison.OrdinalIgnoreCase));
                    if (prefix == null)
                    {
                        other.Add(new JObject { ["name"] = m.Name, ["depth"] = m.Depth.ToString() });
                        continue;
                    }
                    grouped[prefix.Substring(3).ToLowerInvariant()] = m.Depth.ToString();
                }
                var o = new JObject { ["entity"] = ent, ["byAccess"] = grouped };
                if (other.Count > 0) o["otherMatching"] = other;
                if (matched.Count == 0)
                    o["note"] = "No privileges matching '" + ent + "'. The user has no access to this entity through roles/teams, or the logical name is wrong (privilege names use the schema name, e.g. prvReadAccount).";
                else
                    o["note"] = "Depth: Basic = own records, Local = business unit, Deep = business unit and children, Global = organization. A missing access type means the user has no such privilege.";
                return o;
            }

            var res = new JObject { ["total"] = all.Count };
            res["items"] = new JArray(all.Take(300).Select(x => (object)new JObject { ["name"] = x.Name, ["depth"] = x.Depth.ToString() }).ToArray());
            if (all.Count > 300) res["note"] = "Showing the first 300 of " + all.Count + " privileges (alphabetical). Pass 'entity' to filter.";
            return res;
        }
    }

    public sealed class CheckRecordAccessTool : ConnectionTool
    {
        public override string Name { get { return "check_record_access"; } }

        public override string Description
        {
            get
            {
                return "Explains why a user can or cannot see/edit one specific record. Returns the user's effective access rights on the record (Read/Write/Append/AppendTo/Create/Delete/Share/Assign from RetrievePrincipalAccess), " +
                    "the record's owner and business unit, principals it is shared with, and a short human-readable 'explanation' list (ownership, team membership, business unit, sharing). " +
                    "Use after get_user_access when a user reports missing access to a record. Read-only; uses the signed-in identity, not any active impersonation." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["user"] = Schema.Str("User email, domain name/UPN, or systemuserid GUID."),
                    ["entity"] = Schema.EntityLogicalName("The record's table."),
                    ["id"] = Schema.Str("Record GUID.")
                }, "connection", "user", "entity", "id");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var client = call.Lease.BaseClient;
            var entity = call.Args.Str("entity", true).Trim().ToLowerInvariant();
            var id = RecordJson_Parse(call.Args.Str("id", true));
            var user = UserLookup.Resolve(client, call.Args.Str("user", true), call.Connection.Name);
            var userName = user.GetAttributeValue<string>("fullname") ?? user.Id.ToString();

            var md = call.Svc.Metadata.GetEntity(call.Lease, entity, false, false);
            var explanation = new List<string>();
            var result = new JObject
            {
                ["user"] = new JObject { ["id"] = user.Id.ToString(), ["name"] = userName, ["disabled"] = user.GetAttributeValue<bool>("isdisabled") },
                ["entity"] = entity,
                ["id"] = id.ToString()
            };
            if (user.GetAttributeValue<bool>("isdisabled")) explanation.Add("The user account is disabled.");

            // 1. access rights
            var rights = AccessRights.None;
            var userRef = new EntityReference("systemuser", user.Id);
            var target = new EntityReference(entity, id);
            try
            {
                var pa = (RetrievePrincipalAccessResponse)client.Execute(new RetrievePrincipalAccessRequest { Principal = userRef, Target = target });
                rights = pa.AccessRights;
                result["accessRights"] = new JArray(AccessSupport.RightsList(rights).Cast<object>().ToArray());
            }
            catch (System.ServiceModel.FaultException ex)
            {
                result["accessRightsError"] = ex.Message;
                explanation.Add("Access rights could not be determined: " + ex.Message);
            }

            // 2. owner information (only columns that exist)
            var teamIds = new HashSet<Guid>();
            try { foreach (var t in AccessSupport.Teams(client, user.Id)) teamIds.Add(t.Id); }
            catch (Exception ex) { result["teamsError"] = ex.Message; }

            var ownerCols = new[] { "ownerid", "owningbusinessunit", "owningteam", "owninguser" }
                .Where(c => md.Attributes != null && md.Attributes.Any(a => a.LogicalName == c)).ToArray();
            Entity rec = null;
            if (ownerCols.Length == 0)
            {
                result["ownership"] = md.OwnershipType == null ? null : md.OwnershipType.ToString();
                explanation.Add("Entity '" + entity + "' is not user/team owned (" + md.OwnershipType + "); access follows organization-level privileges only.");
            }
            else
            {
                try { rec = client.Retrieve(entity, id, new ColumnSet(ownerCols)); }
                catch (System.ServiceModel.FaultException ex)
                {
                    result["recordError"] = ex.Message;
                    explanation.Add("The record could not be read with the signed-in identity (" + ex.Message + "). It may not exist or the connection user cannot read it.");
                }
            }

            if (rec != null)
            {
                var owner = rec.GetAttributeValue<EntityReference>("ownerid");
                var obu = rec.GetAttributeValue<EntityReference>("owningbusinessunit");
                var ot = rec.GetAttributeValue<EntityReference>("owningteam");
                var ou = rec.GetAttributeValue<EntityReference>("owninguser");
                var oj = new JObject();
                if (owner != null) oj["owner"] = new JObject { ["entity"] = owner.LogicalName, ["id"] = owner.Id.ToString(), ["name"] = AccessSupport.NameOf(client, owner) };
                if (obu != null) oj["owningBusinessUnit"] = new JObject { ["id"] = obu.Id.ToString(), ["name"] = AccessSupport.NameOf(client, obu) };
                if (ot != null) oj["owningTeam"] = new JObject { ["id"] = ot.Id.ToString(), ["name"] = AccessSupport.NameOf(client, ot) };
                if (ou != null) oj["owningUser"] = new JObject { ["id"] = ou.Id.ToString(), ["name"] = AccessSupport.NameOf(client, ou) };
                result["ownership"] = oj;

                if (owner != null)
                {
                    if (owner.LogicalName == "systemuser")
                    {
                        if (owner.Id == user.Id) explanation.Add("User owns the record.");
                        else explanation.Add("Record is owned by another user (" + (AccessSupport.NameOf(client, owner) ?? owner.Id.ToString()) + ").");
                    }
                    else if (owner.LogicalName == "team")
                    {
                        var tn = AccessSupport.NameOf(client, owner) ?? owner.Id.ToString();
                        if (teamIds.Contains(owner.Id)) explanation.Add("Record is owned by team " + tn + " which the user belongs to.");
                        else explanation.Add("Record is owned by team " + tn + ", which the user is NOT a member of.");
                    }
                }

                var userBu = user.GetAttributeValue<EntityReference>("businessunitid");
                if (obu != null && userBu != null)
                {
                    if (obu.Id == userBu.Id)
                        explanation.Add("Record is in the user's business unit (a Local, Deep or Global depth privilege applies; Basic covers only own/team-owned records).");
                    else
                        explanation.Add("Record is in a different business unit than the user's (" + (AccessSupport.NameOf(client, obu) ?? obu.Id.ToString()) +
                            " vs " + (AccessSupport.NameOf(client, userBu) ?? userBu.Id.ToString()) + "): only a Deep privilege (if it is a parent) or Global depth, or sharing, grants access.");
                }
            }

            // 3. sharing
            var shared = new JArray();
            var sharedWithUser = false;
            try
            {
                var sr = (RetrieveSharedPrincipalsAndAccessResponse)client.Execute(new RetrieveSharedPrincipalsAndAccessRequest { Target = target });
                foreach (var pa in (sr.PrincipalAccesses ?? new PrincipalAccess[0]).Take(50))
                {
                    var p = pa.Principal;
                    var viaUser = p.LogicalName == "systemuser" && p.Id == user.Id;
                    var viaTeam = p.LogicalName == "team" && teamIds.Contains(p.Id);
                    if (viaUser || viaTeam)
                    {
                        sharedWithUser = true;
                        explanation.Add("Record is shared " + (viaUser ? "directly with the user" : "with team " + (AccessSupport.NameOf(client, p) ?? p.Id.ToString()) + " which the user belongs to") +
                            " (" + AccessSupport.RightsNames(pa.AccessMask) + ").");
                    }
                    shared.Add(new JObject
                    {
                        ["principal"] = new JObject { ["entity"] = p.LogicalName, ["id"] = p.Id.ToString(), ["name"] = AccessSupport.NameOf(client, p) },
                        ["rights"] = new JArray(AccessSupport.RightsList(pa.AccessMask).Cast<object>().ToArray()),
                        ["appliesToUser"] = viaUser || viaTeam
                    });
                }
                result["sharedWith"] = shared;
                if (sr.PrincipalAccesses != null && sr.PrincipalAccesses.Length > 50) result["sharedWithNote"] = "Showing 50 of " + sr.PrincipalAccesses.Length + " principals.";
            }
            catch (System.ServiceModel.FaultException ex) { result["sharedWithError"] = ex.Message; }

            if (rights == AccessRights.None && result["accessRightsError"] == null)
                explanation.Add("No access rights found for this user on the record: check role privileges with get_user_access (entity='" + entity + "'), ownership and sharing.");
            else if (rights != AccessRights.None)
                explanation.Add("Effective rights: " + AccessSupport.RightsNames(rights) + ".");
            if (!sharedWithUser && shared.Count == 0 && result["sharedWithError"] == null) explanation.Add("The record is not shared with anyone.");

            result["explanation"] = new JArray(explanation.Cast<object>().ToArray());
            return ToolResult.Ok(result);
        }

        private static Guid RecordJson_Parse(string s)
        {
            Guid g;
            if (Guid.TryParse(s, out g)) return g;
            throw new ToolException("Argument 'id' must be a GUID.");
        }
    }
}
