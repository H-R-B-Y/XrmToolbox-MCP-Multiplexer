using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Guardrails;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Tools
{
    internal static class DiagSupport
    {
        public const string TraceHint = "Plugin trace logging may be off: Settings > Administration > System Settings > Customization > Plugin and custom workflow activity tracing (set to All or Exception).";

        /// <summary>ISO datetime or relative '30m', '2h', '1d', '1w' (ago) to UTC.</summary>
        public static DateTime? ParseSince(string s, string argName)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            var m = Regex.Match(s, @"^(\d+)\s*(m|h|d|w)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                int n;
                // Overflowing or absurd values would throw raw .NET exceptions: cap at 10 years back.
                if (!int.TryParse(m.Groups[1].Value, out n) || n > 5300000)
                    throw new ToolException("Argument '" + argName + "' is too large; use at most about 10 years (e.g. '520w', '3650d').");
                switch (char.ToLowerInvariant(m.Groups[2].Value[0]))
                {
                    case 'm': return DateTime.UtcNow.AddMinutes(-Math.Min(n, 5256000));
                    case 'h': return DateTime.UtcNow.AddHours(-Math.Min(n, 87600));
                    case 'd': return DateTime.UtcNow.AddDays(-Math.Min(n, 3650));
                    default: return DateTime.UtcNow.AddDays(-7 * Math.Min(n, 522));
                }
            }
            DateTime dt;
            if (DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out dt))
                return dt;
            throw new ToolException("Argument '" + argName + "' must be an ISO 8601 datetime or a relative value like '30m', '2h', '1d'.");
        }

        public static string Truncate(string s, int max)
        {
            if (s == null || s.Length <= max) return s;
            return s.Substring(0, max) + "...[truncated, " + s.Length + " chars]";
        }

        public static string EscapeLike(string s)
        {
            return s.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
        }

        public static int Clamp(int? v, int def, int max)
        {
            var n = v ?? def;
            if (n < 1) n = 1;
            return Math.Min(n, max);
        }

        /// <summary>Sets a property from an entity value (null-skipping) plus its formatted label as name+"Label".</summary>
        public static void Put(JObject o, Entity e, string attr, string jsonName = null, bool label = false, int truncate = 0)
        {
            if (!e.Contains(attr)) return;
            var name = jsonName ?? attr;
            var v = e[attr];
            var s = v as string;
            if (s != null && truncate > 0) o[name] = Truncate(s, truncate);
            else o[name] = RecordJson.ValueToJson(v);
            string f;
            if (label && e.FormattedValues.TryGetValue(attr, out f)) o[name + "Label"] = f;
        }

        public static bool IsMissingTable(Exception ex)
        {
            var m = ex.Message ?? "";
            return m.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   m.IndexOf("Invalid table", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   m.IndexOf("Could not find", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   m.IndexOf("EntityName", StringComparison.OrdinalIgnoreCase) >= 0 && m.IndexOf("Invalid", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (var ch in s ?? "")
                sb.Append(char.IsLetterOrDigit(ch) && ch < 128 || ch == '-' || ch == '_' || ch == '.' ? ch : '_');
            var r = sb.ToString().Replace("..", "_").Trim('.', ' ');
            if (r.Length > 60) r = r.Substring(0, 60).TrimEnd('.', ' ');
            return r.Length == 0 ? "x" : r;
        }
    }

    public sealed class GetPluginTracesTool : ConnectionTool
    {
        public override string Name { get { return "get_plugin_traces"; } }

        public override string Description
        {
            get
            {
                return "Reads Plugin Trace Log rows (plugintracelog), newest first: type name, message, entity, mode, depth, duration, exception details and trace text (messageblock, truncated to 4000 chars). " +
                    "Use it to debug a failing plugin or workflow activity: filter by entity, message (e.g. 'Create'), time window and onlyErrors. Default 20 rows, max 200. " +
                    "If nothing comes back, tracing may be off (Settings > Administration > System Settings > Customization > Plugin and custom workflow activity tracing). Read-only." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entity"] = Schema.EntityLogicalName("Filter by primary table (primaryentity)."),
                    ["message"] = Schema.Str("Filter by message name (e.g. Create, Update)."),
                    ["since"] = Schema.Str("Only traces created after this: ISO 8601 datetime or relative like '30m', '2h', '1d'."),
                    ["top"] = Schema.Int("Rows to return. Default 20, max 200.", 1, 200),
                    ["onlyErrors"] = Schema.Bool("Only traces that have exception details.")
                }, "connection");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var top = DiagSupport.Clamp(call.Args.Int("top"), 20, 200);
            var q = new QueryExpression("plugintracelog")
            {
                ColumnSet = new ColumnSet("typename", "messagename", "primaryentity", "operationtype", "mode", "depth", "performanceexecutionduration",
                    "exceptiondetails", "messageblock", "createdon", "correlationid", "requestid"),
                TopCount = top
            };
            q.AddOrder("createdon", OrderType.Descending);
            var entity = call.Args.Str("entity");
            var message = call.Args.Str("message");
            var since = DiagSupport.ParseSince(call.Args.Str("since"), "since");
            if (!string.IsNullOrWhiteSpace(entity)) q.Criteria.AddCondition("primaryentity", ConditionOperator.Equal, entity.Trim().ToLowerInvariant());
            if (!string.IsNullOrWhiteSpace(message)) q.Criteria.AddCondition("messagename", ConditionOperator.Equal, message.Trim());
            if (since.HasValue) q.Criteria.AddCondition("createdon", ConditionOperator.GreaterEqual, since.Value);
            if (call.Args.Bool("onlyErrors")) q.Criteria.AddCondition("exceptiondetails", ConditionOperator.NotNull);

            EntityCollection ec;
            try { ec = call.Client.RetrieveMultiple(q); }
            catch (System.ServiceModel.FaultException ex)
            {
                if (DiagSupport.IsMissingTable(ex))
                    throw new ToolException("The plugintracelog table is not available on this environment or the user cannot read it (" + ex.Message + "). " + DiagSupport.TraceHint);
                throw;
            }

            var rows = new JArray();
            foreach (var e in ec.Entities)
            {
                var o = new JObject();
                DiagSupport.Put(o, e, "createdon");
                DiagSupport.Put(o, e, "typename");
                DiagSupport.Put(o, e, "messagename");
                DiagSupport.Put(o, e, "primaryentity");
                DiagSupport.Put(o, e, "operationtype", null, true);
                DiagSupport.Put(o, e, "mode", null, true);
                DiagSupport.Put(o, e, "depth");
                DiagSupport.Put(o, e, "performanceexecutionduration", "durationMs");
                DiagSupport.Put(o, e, "exceptiondetails", "exceptionDetails", false, 4000);
                DiagSupport.Put(o, e, "messageblock", "trace", false, 4000);
                DiagSupport.Put(o, e, "correlationid");
                DiagSupport.Put(o, e, "requestid");
                rows.Add(o);
            }
            var res = new JObject { ["count"] = rows.Count, ["traces"] = rows };
            if (rows.Count == 0)
                res["hint"] = "No trace rows matched. " + DiagSupport.TraceHint + " Also try widening 'since' or removing filters.";
            else if (rows.Count == top) res["note"] = "Result limited to " + top + " rows; raise 'top' (max 200) or narrow filters.";
            return ToolResult.Ok(res);
        }
    }

    public sealed class GetAuditHistoryTool : ConnectionTool
    {
        public override string Name { get { return "get_audit_history"; } }

        public override string Description
        {
            get
            {
                return "Shows the audit change history of ONE record (RetrieveRecordChangeHistory): when, by whom, the operation (Create/Update/Delete/...), and for updates each changed attribute with old and new value. " +
                    "Also summarizes relationship, share and access audit entries. Newest first, default 20 entries, max 100. Use it to answer 'who changed this field and when'. " +
                    "Empty results mean auditing is not enabled for the org/table/column (or history was purged). Read-only." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entity"] = Schema.EntityLogicalName("Table."),
                    ["id"] = Schema.Str("Record GUID."),
                    ["top"] = Schema.Int("Max audit entries. Default 20, max 100.", 1, 100)
                }, "connection", "entity", "id");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var entity = call.Args.Str("entity", true).Trim().ToLowerInvariant();
            var id = RecordJson.ParseGuid(call.Args.Str("id", true), "id");
            var top = DiagSupport.Clamp(call.Args.Int("top"), 20, 100);

            var req = new RetrieveRecordChangeHistoryRequest
            {
                Target = new EntityReference(entity, id),
                PagingInfo = new PagingInfo { Count = top, PageNumber = 1 }
            };
            var resp = (RetrieveRecordChangeHistoryResponse)call.Client.Execute(req);
            var details = resp.AuditDetailCollection;
            var entries = new JArray();
            if (details != null)
            {
                foreach (var d in details.AuditDetails)
                {
                    var o = new JObject();
                    var rec = d.AuditRecord;
                    if (rec != null)
                    {
                        DiagSupport.Put(o, rec, "createdon", "when");
                        var user = rec.GetAttributeValue<EntityReference>("userid");
                        if (user != null) o["user"] = new JObject { ["id"] = user.Id.ToString(), ["name"] = user.Name };
                        DiagSupport.Put(o, rec, "operation", null, true);
                        DiagSupport.Put(o, rec, "action", null, true);
                    }
                    var attr = d as AttributeAuditDetail;
                    var rel = d as RelationshipAuditDetail;
                    var share = d as ShareAuditDetail;
                    var access = d as UserAccessAuditDetail;
                    if (attr != null)
                    {
                        var oldV = attr.OldValue;
                        var newV = attr.NewValue;
                        var names = new SortedSet<string>(StringComparer.Ordinal);
                        if (oldV != null) foreach (var k in oldV.Attributes.Keys) names.Add(k);
                        if (newV != null) foreach (var k in newV.Attributes.Keys) names.Add(k);
                        var changes = new JArray();
                        foreach (var n in names)
                        {
                            var c = new JObject
                            {
                                ["attribute"] = n,
                                ["old"] = oldV != null && oldV.Contains(n) ? RecordJson.ValueToJson(oldV[n]) : JValue.CreateNull(),
                                ["new"] = newV != null && newV.Contains(n) ? RecordJson.ValueToJson(newV[n]) : JValue.CreateNull()
                            };
                            string f;
                            if (oldV != null && oldV.FormattedValues.TryGetValue(n, out f)) c["oldLabel"] = f;
                            if (newV != null && newV.FormattedValues.TryGetValue(n, out f)) c["newLabel"] = f;
                            changes.Add(c);
                        }
                        o["changes"] = changes;
                    }
                    else if (rel != null)
                    {
                        o["type"] = "relationship";
                        o["relationship"] = rel.RelationshipName;
                        o["targets"] = new JArray((rel.TargetRecords ?? new EntityReferenceCollection()).Select(t => (object)RecordJson.ValueToJson(t)).ToArray());
                    }
                    else if (share != null)
                    {
                        o["type"] = "share";
                        o["principal"] = RecordJson.ValueToJson(share.Principal);
                        o["oldRights"] = AccessSupport.RightsNames(share.OldPrivileges);
                        o["newRights"] = AccessSupport.RightsNames(share.NewPrivileges);
                    }
                    else if (access != null)
                    {
                        o["type"] = "userAccess";
                        o["accessTime"] = RecordJson.ValueToJson(access.AccessTime);
                        o["intervalMinutes"] = access.Interval;
                    }
                    else o["type"] = d.GetType().Name + " (details not expanded)";
                    entries.Add(o);
                }
            }
            var res = new JObject { ["entity"] = entity, ["id"] = id.ToString(), ["count"] = entries.Count, ["entries"] = entries };
            if (details != null && details.MoreRecords) res["note"] = "More audit entries exist than the " + top + " returned; raise 'top' (max 100).";
            if (entries.Count == 0)
                res["hint"] = "No audit history returned. Auditing may be disabled for the organization (Settings > Auditing), for this table (table settings > Auditing), or for the changed columns; or the record has never been changed since auditing was enabled.";
            return ToolResult.Ok(res);
        }
    }

    public sealed class GetAsyncJobsTool : ConnectionTool
    {
        private static readonly Dictionary<int, string> StatusLabels = new Dictionary<int, string>
        {
            { 0, "WaitingForResources" }, { 10, "Waiting" }, { 20, "InProgress" }, { 21, "Pausing" }, { 22, "Canceling" },
            { 30, "Succeeded" }, { 31, "Failed" }, { 32, "Canceled" }
        };

        public override string Name { get { return "get_async_jobs"; } }

        public override string Description
        {
            get
            {
                return "Lists system jobs (asyncoperation), newest first, with status, error message and timings; defaults to FAILED jobs. " +
                    "Use it to diagnose failed workflows, async plugins, imports and bulk operations. Filter by status (failed|waiting|inProgress|succeeded|canceled|any), time window ('since': ISO or '30m','2h','1d') and name substring. " +
                    "Default 25 rows, max 200; messages truncated to 4000 chars. Read-only." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["status"] = Schema.Enum("Job status filter. Default failed.", "failed", "waiting", "inProgress", "succeeded", "canceled", "any"),
                    ["since"] = Schema.Str("Only jobs created after this: ISO 8601 datetime or relative like '30m', '2h', '1d'."),
                    ["top"] = Schema.Int("Rows to return. Default 25, max 200.", 1, 200),
                    ["nameContains"] = Schema.Str("Only jobs whose name contains this text.")
                }, "connection");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var top = DiagSupport.Clamp(call.Args.Int("top"), 25, 200);
            var status = (call.Args.Str("status") ?? "failed").Trim();
            var q = new QueryExpression("asyncoperation")
            {
                ColumnSet = new ColumnSet("name", "operationtype", "statuscode", "message", "friendlymessage", "errorcode", "createdon", "startedon",
                    "completedon", "regardingobjectid", "correlationid", "retrycount"),
                TopCount = top
            };
            q.AddOrder("createdon", OrderType.Descending);
            int[] codes;
            switch (status.ToLowerInvariant())
            {
                case "failed": codes = new[] { 31 }; break;
                case "waiting": codes = new[] { 0, 10 }; break;
                case "inprogress": codes = new[] { 20, 21, 22 }; break;
                case "succeeded": codes = new[] { 30 }; break;
                case "canceled": codes = new[] { 32 }; break;
                case "any": codes = null; break;
                default: throw new ToolException("status must be one of failed, waiting, inProgress, succeeded, canceled, any.");
            }
            if (codes != null) q.Criteria.AddCondition("statuscode", ConditionOperator.In, codes.Cast<object>().ToArray());
            var since = DiagSupport.ParseSince(call.Args.Str("since"), "since");
            if (since.HasValue) q.Criteria.AddCondition("createdon", ConditionOperator.GreaterEqual, since.Value);
            var name = call.Args.Str("nameContains");
            if (!string.IsNullOrWhiteSpace(name)) q.Criteria.AddCondition("name", ConditionOperator.Like, "%" + DiagSupport.EscapeLike(name.Trim()) + "%");

            var ec = call.Client.RetrieveMultiple(q);
            var rows = new JArray();
            foreach (var e in ec.Entities)
            {
                var o = new JObject { ["id"] = e.Id.ToString() };
                DiagSupport.Put(o, e, "name");
                DiagSupport.Put(o, e, "operationtype", null, true);
                var sc = e.GetAttributeValue<OptionSetValue>("statuscode");
                if (sc != null)
                {
                    o["statuscode"] = sc.Value;
                    string lbl;
                    o["status"] = StatusLabels.TryGetValue(sc.Value, out lbl) ? lbl : sc.Value.ToString();
                }
                DiagSupport.Put(o, e, "message", null, false, 4000);
                DiagSupport.Put(o, e, "friendlymessage", null, false, 4000);
                DiagSupport.Put(o, e, "errorcode");
                DiagSupport.Put(o, e, "createdon");
                DiagSupport.Put(o, e, "startedon");
                DiagSupport.Put(o, e, "completedon");
                DiagSupport.Put(o, e, "regardingobjectid");
                DiagSupport.Put(o, e, "correlationid");
                DiagSupport.Put(o, e, "retrycount");
                rows.Add(o);
            }
            var res = new JObject { ["count"] = rows.Count, ["jobs"] = rows };
            if (rows.Count == top) res["note"] = "Result limited to " + top + " rows; raise 'top' (max 200) or narrow filters.";
            return ToolResult.Ok(res);
        }
    }

    public sealed class ListSolutionsTool : ConnectionTool
    {
        public override string Name { get { return "list_solutions"; } }

        public override string Description
        {
            get
            {
                return "Lists visible solutions in the environment: unique name, friendly name, version, managed/unmanaged, publisher, install and modified dates. " +
                    "Use it to find the uniqueName needed by export_solution or to see what is installed. Default 100 rows, max 200. Read-only.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["includeManaged"] = Schema.Bool("Include managed solutions. Default true."),
                    ["nameContains"] = Schema.Str("Only solutions whose unique or friendly name contains this text."),
                    ["top"] = Schema.Int("Max rows. Default 100, max 200.", 1, 200)
                }, "connection");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var top = DiagSupport.Clamp(call.Args.Int("top"), 100, 200);
            var q = new QueryExpression("solution")
            {
                ColumnSet = new ColumnSet("uniquename", "friendlyname", "version", "ismanaged", "installedon", "modifiedon", "publisherid"),
                TopCount = top
            };
            q.Criteria.AddCondition("isvisible", ConditionOperator.Equal, true);
            if (!call.Args.Bool("includeManaged", true)) q.Criteria.AddCondition("ismanaged", ConditionOperator.Equal, false);
            var name = call.Args.Str("nameContains");
            if (!string.IsNullOrWhiteSpace(name))
            {
                var like = "%" + DiagSupport.EscapeLike(name.Trim()) + "%";
                var f = new FilterExpression(LogicalOperator.Or);
                f.AddCondition("uniquename", ConditionOperator.Like, like);
                f.AddCondition("friendlyname", ConditionOperator.Like, like);
                q.Criteria.AddFilter(f);
            }
            q.AddOrder("friendlyname", OrderType.Ascending);
            var pub = q.AddLink("publisher", "publisherid", "publisherid", JoinOperator.LeftOuter);
            pub.EntityAlias = "pub";
            pub.Columns = new ColumnSet("friendlyname", "uniquename");

            var ec = call.Client.RetrieveMultiple(q);
            var rows = new JArray();
            foreach (var e in ec.Entities)
            {
                var o = new JObject
                {
                    ["uniqueName"] = e.GetAttributeValue<string>("uniquename"),
                    ["friendlyName"] = e.GetAttributeValue<string>("friendlyname"),
                    ["version"] = e.GetAttributeValue<string>("version"),
                    ["managed"] = e.GetAttributeValue<bool>("ismanaged")
                };
                DiagSupport.Put(o, e, "installedon", "installedOn");
                DiagSupport.Put(o, e, "modifiedon", "modifiedOn");
                var pn = e.Contains("pub.friendlyname") ? RecordJson.ValueToJson(e["pub.friendlyname"]) : null;
                if (pn != null && pn.Type != JTokenType.Null) o["publisher"] = pn;
                rows.Add(o);
            }
            var res = new JObject { ["count"] = rows.Count, ["solutions"] = rows };
            if (rows.Count == top) res["note"] = "Result limited to " + top + " rows; use nameContains or raise 'top' (max 200).";
            return ToolResult.Ok(res);
        }
    }

    public sealed class ExportSolutionTool : ConnectionTool
    {
        public override string Name { get { return "export_solution"; } }

        public override string Description
        {
            get
            {
                return "Exports a solution as a .zip file saved on the user's machine (in the multiplexer export folder) and returns its path, size and SHA-256; the file contents are never returned. " +
                    "Use list_solutions first for the uniqueName. managed=false (default) exports the unmanaged solution. Large solutions can take minutes and may time out. " +
                    "This only reads from Dataverse (no change to the environment) so it works on read-only connections.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["uniqueName"] = Schema.Str("Solution unique name (see list_solutions)."),
                    ["managed"] = Schema.Bool("Export as managed. Default false (unmanaged).")
                }, "connection", "uniqueName");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var unique = call.Args.Str("uniqueName", true).Trim();
            var managed = call.Args.Bool("managed", false);

            var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("uniquename", "version"), TopCount = 1 };
            q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, unique);
            var found = call.Client.RetrieveMultiple(q).Entities.FirstOrDefault();
            if (found == null) throw new ToolException("Solution '" + unique + "' was not found. Call list_solutions for valid unique names.");
            var version = found.GetAttributeValue<string>("version");

            var req = new ExportSolutionRequest { SolutionName = found.GetAttributeValue<string>("uniquename"), Managed = managed };
            var resp = (ExportSolutionResponse)call.Client.Execute(req);
            var bytes = resp.ExportSolutionFile;
            if (bytes == null || bytes.Length == 0) throw new ToolException("Dataverse returned an empty export for '" + unique + "'.");

            var folder = Path.GetFullPath(call.Svc.ExportFolder());
            Directory.CreateDirectory(folder);
            var file = DiagSupport.Sanitize(call.Connection.Name) + "_" + DiagSupport.Sanitize(unique) +
                (string.IsNullOrEmpty(version) ? "" : "_" + DiagSupport.Sanitize(version)) +
                "_" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + (managed ? "_managed" : "") + ".zip";
            var full = Path.GetFullPath(Path.Combine(folder, file));
            var prefix = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            // Compare directories in one normal form: a drive-root folder ("D:\\") has a trailing separator that a plain TrimEnd would mangle into "D:".
            var dirOfFile = Path.GetDirectoryName(full);
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || dirOfFile == null ||
                !string.Equals(EnsureSep(dirOfFile), EnsureSep(folder), StringComparison.OrdinalIgnoreCase))
                throw new ToolException("Refusing to write outside the export folder.");
            // CreateNew: never overwrite (or write through a pre-planted link to) an existing file.
            using (var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.Write(bytes, 0, bytes.Length);

            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            return ToolResult.Ok(new JObject
            {
                ["path"] = full, ["sizeBytes"] = bytes.Length, ["sha256"] = hash,
                ["uniqueName"] = unique, ["version"] = version, ["managed"] = managed
            });
        }

        private static string EnsureSep(string dir)
        {
            return dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }
    }

    public sealed class TogglePluginStepTool : ConnectionTool
    {
        public override string Name { get { return "toggle_plugin_step"; } }

        public override string Description
        {
            get
            {
                return "Enables or disables one plugin step (sdkmessageprocessingstep). WRITE: refused unless a human enabled writes for this connection in the plugin (production connections also need the user to approve a dialog). " +
                    "WARNING: disabling or enabling a step changes system behaviour for ALL users of the environment immediately (validation, integrations, auto-numbering...). " +
                    "Find stepIds via query on sdkmessageprocessingstep. If the step is already in the requested state nothing is changed. Returns the new state and an undo token (undo_last restores the previous state).";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["stepId"] = Schema.Str("sdkmessageprocessingstepid GUID."),
                    ["enabled"] = Schema.Bool("true to enable, false to disable.")
                }, "connection", "stepId", "enabled");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var id = RecordJson.ParseGuid(call.Args.Str("stepId", true), "stepId");
            if (call.Args["enabled"] == null || call.Args["enabled"].Type == JTokenType.Null) throw new ToolException("Missing required argument 'enabled'.");
            var enabled = call.Args.Bool("enabled");

            Entity step;
            try { step = call.Client.Retrieve("sdkmessageprocessingstep", id, new ColumnSet("name", "statecode", "statuscode", "sdkmessageid", "plugintypeid")); }
            catch (System.ServiceModel.FaultException ex) { throw new ToolException("Plugin step " + id + " could not be read: " + ex.Message); }

            var name = step.GetAttributeValue<string>("name") ?? id.ToString();
            var state = step.GetAttributeValue<OptionSetValue>("statecode");
            var status = step.GetAttributeValue<OptionSetValue>("statuscode");
            var wantState = enabled ? 0 : 1;
            var wantStatus = enabled ? 1 : 2;
            var info = new JObject
            {
                ["stepId"] = id.ToString(), ["name"] = name,
                ["message"] = step.GetAttributeValue<EntityReference>("sdkmessageid") == null ? null : step.GetAttributeValue<EntityReference>("sdkmessageid").Name,
                ["pluginType"] = step.GetAttributeValue<EntityReference>("plugintypeid") == null ? null : step.GetAttributeValue<EntityReference>("plugintypeid").Name
            };

            if (state != null && state.Value == wantState)
            {
                info["enabled"] = enabled; info["changed"] = false;
                info["note"] = "Step is already " + (enabled ? "enabled" : "disabled") + "; nothing changed.";
                return ToolResult.Ok(info);
            }

            call.Svc.Guard.AuthorizeWrite(call.Connection, "update", (enabled ? "Enable" : "Disable") + " plugin step " + name,
                new JObject { ["stepId"] = id.ToString(), ["name"] = name, ["statecode"] = wantState, ["statuscode"] = wantStatus },
                call.Lease.ImpersonatedUserLabel, call.Lease);

            var token = call.Svc.Undo.Add(new UndoEntry
            {
                ConnectionId = call.Connection.Id, ConnectionName = call.Connection.Name, Entity = "sdkmessageprocessingstep", RecordId = id.ToString(),
                Kind = UndoKind.RestoreUpdate,
                Snapshot = new JObject { ["statecode"] = state == null ? (enabled ? 1 : 0) : state.Value, ["statuscode"] = status == null ? (enabled ? 2 : 1) : status.Value },
                Description = (enabled ? "Enabled" : "Disabled") + " plugin step " + name,
                // Undo checks that nobody re-toggled the step since (statecode/statuscode read back as their integer values).
                Written = new JObject { ["statecode"] = wantState, ["statuscode"] = wantStatus }
            }.Actor(call));
            var upd = new Entity("sdkmessageprocessingstep") { Id = id };
            upd["statecode"] = new OptionSetValue(wantState);
            upd["statuscode"] = new OptionSetValue(wantStatus);
            try { call.Client.Update(upd); }
            catch { call.Svc.Undo.Remove(token); throw; }

            info["enabled"] = enabled; info["changed"] = true; info["statecode"] = wantState; info["statuscode"] = wantStatus;
            info["undoToken"] = token;
            return ToolResult.Ok(info);
        }
    }
}
