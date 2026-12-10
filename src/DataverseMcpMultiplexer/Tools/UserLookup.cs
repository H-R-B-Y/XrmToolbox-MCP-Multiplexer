using System;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Tooling.Connector;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Tools
{
    public static class UserLookup
    {
        private static readonly string[] Columns = { "fullname", "internalemailaddress", "domainname", "isdisabled", "businessunitid" };

        /// <summary>Finds one systemuser by GUID, email, or domain name/UPN. Throws ToolException if none or ambiguous.</summary>
        public static Entity Resolve(CrmServiceClient client, string who, string connectionName)
        {
            who = (who ?? "").Trim();
            if (who.Length == 0) throw new ToolException("A user (email, domain name or systemuserid) is required.");

            Guid id;
            if (Guid.TryParse(who, out id))
            {
                try { return client.Retrieve("systemuser", id, new ColumnSet(Columns)); }
                catch (System.ServiceModel.FaultException) { throw new ToolException("No user with id " + id + " on '" + connectionName + "'."); }
            }

            var q = new QueryExpression("systemuser") { ColumnSet = new ColumnSet(Columns), TopCount = 5 };
            q.Criteria.FilterOperator = LogicalOperator.Or;
            q.Criteria.AddCondition("internalemailaddress", ConditionOperator.Equal, who);
            q.Criteria.AddCondition("domainname", ConditionOperator.Equal, who);
            var found = client.RetrieveMultiple(q).Entities;
            if (found.Count == 0) throw new ToolException("No user with email or domain name '" + who + "' on '" + connectionName + "'.");
            if (found.Count > 1)
                throw new ToolException("'" + who + "' matches " + found.Count + " users: " +
                    string.Join("; ", found.Select(u => u.GetAttributeValue<string>("fullname") + " (" + u.Id + ")")) + ". Use the systemuserid.");
            return found[0];
        }
    }
}
