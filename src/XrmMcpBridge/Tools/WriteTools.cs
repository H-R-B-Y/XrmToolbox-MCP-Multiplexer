using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using XrmMcpBridge.Dataverse;
using XrmMcpBridge.Guardrails;
using XrmMcpBridge.Mcp;
using XrmMcpBridge.Tools.Pure;

namespace XrmMcpBridge.Tools
{
    internal static class WriteSupport
    {
        public static JObject BeforeValues(Entity before, IEnumerable<string> attributes)
        {
            var o = new JObject();
            foreach (var a in attributes) o[a] = before != null && before.Contains(a) ? RecordJson.ValueToJson(before[a]) : JValue.CreateNull();
            return o;
        }

        public static JObject WriteBlockedNote(ToolCall call)
        {
            var p = call.Svc.Guard.GetPolicy(call.Connection);
            return new JObject
            {
                ["writeMode"] = p.Mode.ToString(),
                ["isProd"] = p.IsProd,
                ["wouldBeRefused"] = p.Mode == Settings.WriteMode.ReadOnly,
                ["note"] = p.Mode == Settings.WriteMode.ReadOnly
                    ? "This connection is read-only, so a real run would be refused until a human enables writes in the plugin."
                    : p.Mode == Settings.WriteMode.WriteWithConfirm ? "A real run will ask the user to approve in a dialog." : "A real run would execute immediately."
            };
        }

        public static void RestoreUpdate(ToolCall call, UndoEntry u)
        {
            var md = call.Svc.Metadata.GetEntity(call.Lease, u.Entity, false, false);
            var e = AttributeCoercer.BuildEntity(md, Guid.Parse(u.RecordId), u.Snapshot, false);
            call.Client.Update(e);
        }

        public static string RestoreDelete(ToolCall call, UndoEntry u)
        {
            var md = call.Svc.Metadata.GetEntity(call.Lease, u.Entity, false, false);
            var id = Guid.Parse(u.RecordId);
            var e = new Entity(md.LogicalName) { Id = id };
            var skipped = new List<string>();
            JToken stateCode = null, statusCode = null;
            foreach (var p in u.Snapshot.Properties())
            {
                var am = md.Attributes.FirstOrDefault(a => string.Equals(a.LogicalName, p.Name, StringComparison.OrdinalIgnoreCase));
                if (am == null || p.Name == md.PrimaryIdAttribute || p.Value.Type == JTokenType.Null) { skipped.Add(p.Name); continue; }
                // state/status are often not valid for create: capture them first and restore them with a follow-up update
                if (am.LogicalName == "statecode") { stateCode = p.Value; continue; }
                if (am.LogicalName == "statuscode") { statusCode = p.Value; continue; }
                if (am.IsValidForCreate == false) { skipped.Add(p.Name); continue; }
                try { e[am.LogicalName] = AttributeCoercer.Coerce(md, am, p.Value); }
                catch (ToolException) { skipped.Add(p.Name); }
            }
            // an active record keeps its original status reason straight away when the platform allows it on create
            var stateIsActive = stateCode == null || (int)stateCode == 0;
            if (stateIsActive && statusCode != null)
            {
                var sm = md.Attributes.FirstOrDefault(a => a.LogicalName == "statuscode");
                if (sm != null && sm.IsValidForCreate != false) e["statuscode"] = new OptionSetValue((int)statusCode);
            }
            call.Client.Create(e);

            var caveat = "";
            if (!stateIsActive)
            {
                try
                {
                    var st = new Entity(md.LogicalName) { Id = id };
                    st["statecode"] = new OptionSetValue((int)stateCode);
                    if (statusCode != null) st["statuscode"] = new OptionSetValue((int)statusCode);
                    call.Client.Update(st);
                }
                catch (Exception ex) { caveat += " Record recreated but its original state/status could not be restored: " + ex.Message; }
            }
            if (skipped.Count > 0) caveat += " Not restored (read-only/system or null): " + string.Join(", ", skipped) + ".";
            return caveat.Trim();
        }
    }

    public sealed class CreateTool : ConnectionTool
    {
        public override string Name { get { return "create"; } }

        public override string Description
        {
            get
            {
                return "Creates a record. WRITE: refused unless a human enabled writes for this connection in the plugin (production connections also need the user to approve a dialog). " +
                    "Give 'attributes' as {logicalName: value}; lookups as {\"entity\":\"contact\",\"id\":\"<guid>\"}, option sets as their integer value, money/decimal as numbers, dates as ISO 8601. " +
                    "Values are converted using the entity's metadata. Use dryRun=true to validate and preview without writing. Returns the new id and an undo token (undo_last deletes it).";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entity"] = Schema.Str("Entity logical name."),
                    ["attributes"] = Schema.AnyObject("Attribute logical name -> value."),
                    ["dryRun"] = Schema.Bool("Validate and preview only; nothing is written.")
                }, "connection", "entity", "attributes");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var entity = call.Args.Str("entity", true).Trim().ToLowerInvariant();
            var attrs = call.Args.Obj("attributes", true);
            var md = call.Svc.Metadata.GetEntity(call.Lease, entity, false, false);
            var e = AttributeCoercer.BuildEntity(md, Guid.Empty, attrs, true);
            var planned = RecordJson.ToJson(e);

            if (call.Args.Bool("dryRun"))
                return ToolResult.Ok(new JObject { ["dryRun"] = true, ["wouldCreate"] = planned, ["policy"] = WriteSupport.WriteBlockedNote(call) });

            call.Svc.Guard.AuthorizeWrite(call.Connection, "create", "Create " + entity + " record", planned, call.Lease.ImpersonatedUserLabel);
            var id = call.Client.Create(e);
            var token = call.Svc.Undo.Add(new UndoEntry
            {
                ConnectionId = call.Connection.Id, ConnectionName = call.Connection.Name, Entity = entity,
                RecordId = id.ToString(), Kind = UndoKind.RemoveCreate, Description = "Created " + entity + " " + id
            });
            return ToolResult.Ok(new JObject { ["created"] = true, ["entity"] = entity, ["id"] = id.ToString(), ["undoToken"] = token });
        }
    }

    public sealed class UpdateTool : ConnectionTool
    {
        public override string Name { get { return "update"; } }

        public override string Description
        {
            get
            {
                return "Updates attributes on one record. WRITE: refused unless writes are enabled for this connection by a human (production asks the user to approve). " +
                    "Same value conventions as create. Returns a before/after diff of the changed attributes and an undo token (undo_last restores the previous values). " +
                    "Use dryRun=true to preview the diff without writing. Set an attribute to null to clear it.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entity"] = Schema.Str("Entity logical name."),
                    ["id"] = Schema.Str("Record GUID."),
                    ["attributes"] = Schema.AnyObject("Attribute logical name -> new value."),
                    ["dryRun"] = Schema.Bool("Preview the before/after diff only; nothing is written.")
                }, "connection", "entity", "id", "attributes");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var entity = call.Args.Str("entity", true).Trim().ToLowerInvariant();
            var id = RecordJson.ParseGuid(call.Args.Str("id", true), "id");
            var attrs = call.Args.Obj("attributes", true);
            var md = call.Svc.Metadata.GetEntity(call.Lease, entity, false, false);
            var e = AttributeCoercer.BuildEntity(md, id, attrs, false);
            var names = e.Attributes.Keys.ToList();
            if (names.Count == 0) throw new ToolException("No attributes to update.");

            var before = call.Client.Retrieve(entity, id, new ColumnSet(names.ToArray()));
            var beforeJson = WriteSupport.BeforeValues(before, names);
            var plannedAfter = new JObject();
            foreach (var n in names) plannedAfter[n] = RecordJson.ValueToJson(e[n]);

            if (call.Args.Bool("dryRun"))
                return ToolResult.Ok(new JObject
                {
                    ["dryRun"] = true, ["entity"] = entity, ["id"] = id.ToString(),
                    ["changes"] = Diff(beforeJson, plannedAfter), ["policy"] = WriteSupport.WriteBlockedNote(call)
                });

            call.Svc.Guard.AuthorizeWrite(call.Connection, "update", "Update " + entity + " " + id,
                new JObject { ["id"] = id.ToString(), ["changes"] = Diff(beforeJson, plannedAfter) }, call.Lease.ImpersonatedUserLabel);

            call.Client.Update(e);
            // recorded only once the update succeeded (a failed update must not leave an undo entry that would overwrite untouched data)
            var token = call.Svc.Undo.Add(new UndoEntry
            {
                ConnectionId = call.Connection.Id, ConnectionName = call.Connection.Name, Entity = entity, RecordId = id.ToString(),
                Kind = UndoKind.RestoreUpdate, Snapshot = beforeJson, Description = "Updated " + entity + " " + id
            });

            var after = call.Client.Retrieve(entity, id, new ColumnSet(names.ToArray()));
            return ToolResult.Ok(new JObject
            {
                ["updated"] = true, ["entity"] = entity, ["id"] = id.ToString(),
                ["changes"] = Diff(beforeJson, WriteSupport.BeforeValues(after, names)), ["undoToken"] = token
            });
        }

        internal static JArray Diff(JObject before, JObject after)
        {
            var arr = new JArray();
            foreach (var p in after.Properties())
            {
                var b = before[p.Name] ?? JValue.CreateNull();
                arr.Add(new JObject
                {
                    ["attribute"] = p.Name, ["before"] = b, ["after"] = p.Value,
                    ["changed"] = !JToken.DeepEquals(Normalize(b), Normalize(p.Value))
                });
            }
            return arr;
        }

        // lookups compare by entity+id only (names are informational)
        private static JToken Normalize(JToken t)
        {
            var o = t as JObject;
            if (o != null && o["id"] != null && o["entity"] != null)
                return new JObject { ["entity"] = o["entity"], ["id"] = ((string)o["id"]).ToLowerInvariant() };
            return t;
        }
    }

    public sealed class DeleteTool : ConnectionTool
    {
        public override string Name { get { return "delete"; } }

        public override string Description
        {
            get
            {
                return "Deletes one record. WRITE: refused unless writes are enabled by a human for this connection (production asks the user to approve). " +
                    "A snapshot of the record is taken first and returned with an undo token (undo_last recreates it with the same id; read-only/system columns and cascaded deletes of child records are NOT restored). " +
                    "Use dryRun=true to see what would be deleted.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entity"] = Schema.Str("Entity logical name."),
                    ["id"] = Schema.Str("Record GUID."),
                    ["dryRun"] = Schema.Bool("Show the record that would be deleted; nothing is deleted.")
                }, "connection", "entity", "id");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var entity = call.Args.Str("entity", true).Trim().ToLowerInvariant();
            var id = RecordJson.ParseGuid(call.Args.Str("id", true), "id");
            var snapshot = call.Client.Retrieve(entity, id, new ColumnSet(true));
            var snapJson = RecordJson.ToJson(snapshot);

            if (call.Args.Bool("dryRun"))
                return ToolResult.Ok(new JObject { ["dryRun"] = true, ["wouldDelete"] = snapJson, ["policy"] = WriteSupport.WriteBlockedNote(call) });

            call.Svc.Guard.AuthorizeWrite(call.Connection, "delete", "Delete " + entity + " " + id, snapJson, call.Lease.ImpersonatedUserLabel);
            call.Client.Delete(entity, id);
            var token = call.Svc.Undo.Add(new UndoEntry
            {
                ConnectionId = call.Connection.Id, ConnectionName = call.Connection.Name, Entity = entity, RecordId = id.ToString(),
                Kind = UndoKind.RestoreDelete, Snapshot = (JObject)snapJson["attributes"], Description = "Deleted " + entity + " " + id
            });
            return ToolResult.Ok(new JObject { ["deleted"] = true, ["entity"] = entity, ["id"] = id.ToString(), ["snapshot"] = snapJson, ["undoToken"] = token });
        }
    }

    public sealed class UndoLastTool : ConnectionTool
    {
        public override string Name { get { return "undo_last"; } }

        public override string Description
        {
            get
            {
                return "Reverts a previous create/update/delete made through this server in the current plugin session (last 100 kept in memory). " +
                    "With no arguments it undoes the most recent change on the connection; pass undoToken for a specific one, or batchId (from execute_multiple) to undo a whole batch. " +
                    "WRITE: subject to the same write-mode rules as the original change.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["undoToken"] = Schema.Str("Token returned by create/update/delete/execute_multiple."),
                    ["batchId"] = Schema.Str("Batch id returned by execute_multiple; undoes every change in it, newest first.")
                }, "connection");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            List<UndoEntry> entries;
            var batch = call.Args.Str("batchId");
            var token = call.Args.Str("undoToken");
            if (!string.IsNullOrEmpty(batch)) entries = call.Svc.Undo.FindBatch(batch).ToList();
            else if (!string.IsNullOrEmpty(token))
            {
                var e = call.Svc.Undo.Find(token);
                entries = e == null ? new List<UndoEntry>() : new List<UndoEntry> { e };
            }
            else
            {
                var e = call.Svc.Undo.Latest(call.Connection.Id);
                entries = e == null ? new List<UndoEntry>() : new List<UndoEntry> { e };
            }

            if (entries.Count == 0) throw new ToolException("Nothing to undo (undo history is kept in memory for the last 100 changes and is cleared when the plugin closes).");
            var wrong = entries.FirstOrDefault(x => !string.Equals(x.ConnectionId, call.Connection.Id, StringComparison.OrdinalIgnoreCase));
            if (wrong != null) throw new ToolException("That change was made on connection '" + wrong.ConnectionName + "'. Call undo_last with that connection.");

            call.Svc.Guard.AuthorizeWrite(call.Connection, "undo", "Undo " + entries.Count + " change(s)",
                new JObject { ["changes"] = new JArray(entries.Select(x => (object)x.Description).ToArray()) }, call.Lease.ImpersonatedUserLabel);

            var results = new JArray();
            foreach (var u in entries)
            {
                var r = new JObject { ["undid"] = u.Description, ["entity"] = u.Entity, ["id"] = u.RecordId };
                try
                {
                    switch (u.Kind)
                    {
                        case UndoKind.RemoveCreate: call.Client.Delete(u.Entity, Guid.Parse(u.RecordId)); r["result"] = "deleted the created record"; break;
                        case UndoKind.RestoreUpdate: WriteSupport.RestoreUpdate(call, u); r["result"] = "restored previous values"; break;
                        case UndoKind.RestoreDelete:
                            var caveat = WriteSupport.RestoreDelete(call, u);
                            r["result"] = "recreated deleted record" + (caveat.Length > 0 ? ". " + caveat : "");
                            break;
                    }
                    call.Svc.Undo.Remove(u.Token);
                    r["ok"] = true;
                }
                catch (Exception ex)
                {
                    r["ok"] = false;
                    r["error"] = ConnectionTool.Translate(call.Connection, ex).Message;
                }
                results.Add(r);
            }
            return ToolResult.Ok(new JObject { ["restored"] = results });
        }
    }

    public sealed class ExecuteRequestTool : ConnectionTool
    {
        public override string Name { get { return "execute_request"; } }

        public override string Description
        {
            get
            {
                return "Executes any Dataverse SDK message by name, e.g. requestName='WhoAmI', 'RetrieveVersion', 'RetrieveUserPrivileges' with parameters {UserId: {\"$type\":\"Guid\",\"value\":\"...\"}}. " +
                    "Parameter JSON: plain strings/numbers/booleans map directly; use typed wrappers for exact types: {\"$type\":\"EntityReference\",\"entity\":\"account\",\"id\":\"<guid>\"}, " +
                    "{\"$type\":\"Guid\",\"value\":\"..\"}, {\"$type\":\"OptionSetValue\",\"value\":1}, {\"$type\":\"Money\",\"value\":1.5}, {\"$type\":\"DateTime\",\"value\":\"2026-01-01T00:00:00Z\"}, {\"$type\":\"Entity\",\"entity\":\"account\",\"attributes\":{}}. " +
                    "Read-only messages (WhoAmI, Retrieve*, ...) always run; ANY other message is treated as a WRITE and refused on read-only connections. Response fields are returned as JSON.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["requestName"] = Schema.Str("SDK message name, with or without the 'Request' suffix, e.g. 'WhoAmI' or 'PublishXmlRequest'."),
                    ["parameters"] = Schema.AnyObject("Request parameters as JSON (see description for typed wrappers).")
                }, "connection", "requestName");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var raw = call.Args.Str("requestName", true);
            var name = WriteClassifier.Normalize(raw);
            var prms = call.Args.Obj("parameters");
            var req = new OrganizationRequest(name);
            if (prms != null) foreach (var p in prms.Properties()) req[p.Name] = RecordJson.FromTypedJson(p.Value);

            // read only when allowlisted AND a plain identifier (custom API names such as 'retrieve_Foo' are never trusted as reads)
            if (!(WriteClassifier.IsReadMessage(name) && WriteSafety.IsPlainMessageName(name)))
                call.Svc.Guard.AuthorizeWrite(call.Connection, "execute_request", "Execute SDK message " + name,
                    new JObject { ["requestName"] = name, ["parameters"] = prms }, call.Lease.ImpersonatedUserLabel);

            var resp = call.Client.Execute(req);
            var results = new JObject();
            foreach (var kv in resp.Results) results[kv.Key] = RecordJson.ValueToJson(kv.Value);
            return ToolResult.Ok(new JObject { ["responseName"] = resp.ResponseName, ["results"] = results });
        }
    }

    public sealed class WebApiCallTool : ConnectionTool
    {
        public override string Name { get { return "webapi_call"; } }

        public override string Description
        {
            get
            {
                return "Calls the Dataverse Web API (v9.2) directly with the connection's own auth: any method, any path under /api/data/v9.2/ (relative path like 'accounts(<guid>)?$select=name' or 'WhoAmI'). " +
                    "GET/HEAD are reads and always allowed. POST/PATCH/PUT/DELETE (including actions and $batch) are WRITES: refused on read-only connections and confirmed on production. " +
                    "Optional 'body' (JSON) and 'headers' (e.g. Prefer, If-Match; Authorization is managed for you). Returns status, key response headers and the parsed body." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["method"] = Schema.Enum("HTTP method.", "GET", "POST", "PATCH", "PUT", "DELETE", "HEAD"),
                    ["path"] = Schema.Str("Relative path under /api/data/v9.2/, e.g. 'contacts?$top=3'."),
                    ["body"] = new JObject { ["description"] = "JSON body for POST/PATCH/PUT." },
                    ["headers"] = Schema.AnyObject("Extra request headers as {name: value}.")
                }, "connection", "method", "path");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var method = call.Args.Str("method", true).Trim().ToUpperInvariant();
            var path = call.Args.Str("path", true);
            var body = call.Args["body"];
            var headers = call.Args.Obj("headers");

            if (method != "GET" && method != "POST" && method != "PATCH" && method != "PUT" && method != "DELETE" && method != "HEAD")
                throw new ToolException("method must be one of GET, POST, PATCH, PUT, DELETE, HEAD.");
            if (!WriteSafety.IsSafeWebApiPath(path))
                throw new ToolException("'path' must be a relative Web API path such as \"accounts?$top=5\" (no scheme, host, backslashes, control characters or '..', including percent-encoded forms).");
            if (headers != null)
                foreach (var h in headers.Properties())
                    if (WriteSafety.IsMethodOverrideHeader(h.Name))
                        throw new ToolException("Header '" + h.Name + "' (HTTP method override) is not allowed; use the 'method' argument.");

            if (!WriteClassifier.IsReadHttpMethod(method))
                call.Svc.Guard.AuthorizeWrite(call.Connection, "webapi_call", method + " " + path,
                    new JObject { ["method"] = method, ["path"] = path, ["headers"] = headers, ["body"] = body }, call.Lease.ImpersonatedUserLabel);

            var r = WebApiClient.Send(call.Lease, method, path, body, headers);
            if (r.Status >= 400)
                throw new ToolException("Web API " + r.Status + " " + r.Reason + ": " + WebApiClient.ExtractError(r));

            var o = new JObject { ["status"] = r.Status, ["headers"] = r.Headers };
            if (r.Body != null) o["body"] = r.Body;
            else if (!string.IsNullOrEmpty(r.BodyText)) o["bodyText"] = r.BodyText;
            return ToolResult.Ok(o);
        }
    }

    public sealed class ExecuteMultipleTool : ConnectionTool
    {
        public const int MaxOperations = 1000;
        private const int ChunkSize = 100;

        public override string Name { get { return "execute_multiple"; } }

        public override string Description
        {
            get
            {
                return "Runs many create/update/delete operations in bulk (max 1000). DRY RUN BY DEFAULT: with dryRun=true (the default) it validates every operation against metadata and reports what would happen; " +
                    "set dryRun=false to execute. WRITE: refused on read-only connections; production asks the user to approve once for the whole batch. " +
                    "Each operation: {op:'create'|'update'|'delete', entity, id (update/delete), attributes (create/update)}. " +
                    "Returns per-item results and a batchId; undo_last with that batchId reverts the whole batch (last 100 changes are undoable).";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["operations"] = Schema.Array("Operations to run.", Schema.Object(new JObject
                    {
                        ["op"] = Schema.Enum("Operation.", "create", "update", "delete"),
                        ["entity"] = Schema.Str("Entity logical name."),
                        ["id"] = Schema.Str("Record GUID for update/delete."),
                        ["attributes"] = Schema.AnyObject("Attributes for create/update.")
                    }, "op", "entity")),
                    ["dryRun"] = Schema.Bool("Default true. Set false to actually execute."),
                    ["continueOnError"] = Schema.Bool("Keep going after a failed item (default false: stop at the first failure).")
                }, "connection", "operations");
            }
        }

        private sealed class Op
        {
            public int Index; public string Kind; public string Entity; public Guid Id; public Entity Data; public JObject Attrs; public string[] Names;
            public Entity Before; public bool Ok; public string Error; public bool Unknown; public Guid ResultId;
        }

        protected override ToolResult Run(ToolCall call)
        {
            var arr = call.Args["operations"] as JArray;
            if (arr == null || arr.Count == 0) throw new ToolException("'operations' must be a non-empty array.");
            if (arr.Count > MaxOperations) throw new ToolException("Too many operations (" + arr.Count + "). The limit is " + MaxOperations + " per call; split into batches.");
            var dryRun = call.Args["dryRun"] == null || call.Args["dryRun"].Type == JTokenType.Null ? true : call.Args.Bool("dryRun", true);
            var continueOnError = call.Args.Bool("continueOnError");

            var ops = new List<Op>();
            var problems = new JArray();
            for (var i = 0; i < arr.Count; i++)
            {
                try { ops.Add(Parse(call, i, arr[i] as JObject)); }
                catch (ToolException ex) { problems.Add(new JObject { ["index"] = i, ["error"] = ex.Message }); }
            }
            if (problems.Count > 0)
                return ToolResult.Ok(new JObject { ["valid"] = false, ["problems"] = problems, ["note"] = "Nothing was executed. Fix these operations and retry." });

            var summary = new JObject();
            foreach (var g in ops.GroupBy(o => o.Kind + " " + o.Entity)) summary[g.Key] = g.Count();

            if (dryRun)
            {
                return ToolResult.Ok(new JObject
                {
                    ["dryRun"] = true, ["valid"] = true, ["operationCount"] = ops.Count, ["summary"] = summary,
                    ["preview"] = new JArray(ops.Take(20).Select(o => (object)Describe(o)).ToArray()),
                    ["policy"] = WriteSupport.WriteBlockedNote(call),
                    ["next"] = "All operations validated. Call again with dryRun=false to execute."
                });
            }

            call.Svc.Guard.AuthorizeWrite(call.Connection, "execute_multiple", "Bulk write: " + ops.Count + " operation(s)",
                new JObject { ["summary"] = summary, ["preview"] = new JArray(ops.Take(20).Select(o => (object)Describe(o)).ToArray()) },
                call.Lease.ImpersonatedUserLabel);

            SnapshotBefore(call, ops);
            var batchId = Guid.NewGuid().ToString("N").Substring(0, 10);
            var stopped = false;
            foreach (var chunk in ops.Select((o, i) => new { o, i }).GroupBy(x => x.i / ChunkSize).Select(g => g.Select(x => x.o).ToList()))
            {
                if (stopped) break;
                var req = new ExecuteMultipleRequest
                {
                    Settings = new ExecuteMultipleSettings { ContinueOnError = continueOnError, ReturnResponses = true },
                    Requests = new OrganizationRequestCollection()
                };
                foreach (var o in chunk) req.Requests.Add(ToRequest(o));
                ExecuteMultipleResponse resp;
                try { resp = (ExecuteMultipleResponse)call.Client.Execute(req); }
                catch (Exception ex)
                {
                    // the call itself failed (timeout, connection loss): earlier chunks were applied and must still be reported/undoable
                    var msg = ConnectionTool.Translate(call.Connection, ex).Message;
                    foreach (var o in chunk) { o.Unknown = true; o.Error = "Outcome unknown, the request to Dataverse failed: " + msg; }
                    stopped = true;
                    break;
                }
                foreach (var item in resp.Responses)
                {
                    if (item.RequestIndex < 0 || item.RequestIndex >= chunk.Count) continue;
                    var o = chunk[item.RequestIndex];
                    if (item.Fault != null) { o.Ok = false; o.Error = "0x" + item.Fault.ErrorCode.ToString("X8") + ": " + item.Fault.Message; if (!continueOnError) stopped = true; }
                    else
                    {
                        o.Ok = true;
                        var cr = item.Response as CreateResponse;
                        if (cr != null) o.ResultId = cr.id;
                    }
                }
                // Unanswered requests (server stopped after a fault with continueOnError=false) stay 'not-executed'.
            }

            var results = new JArray();
            var okCount = 0;
            var undoRecorded = 0;
            foreach (var o in ops)
            {
                var r = new JObject { ["index"] = o.Index, ["op"] = o.Kind, ["entity"] = o.Entity };
                if (o.Ok)
                {
                    okCount++;
                    r["status"] = "ok";
                    var id = o.Kind == "create" ? o.ResultId : o.Id;
                    r["id"] = id.ToString();
                    if (RecordUndo(call, o, id, batchId)) undoRecorded++;
                    else r["undo"] = "not available: no snapshot of the previous state could be read";
                }
                else if (o.Unknown) { r["status"] = "unknown"; r["error"] = o.Error; }
                else if (o.Error != null) { r["status"] = "failed"; r["error"] = o.Error; }
                else { r["status"] = "not-executed"; }
                results.Add(r);
            }

            var outcome = new JObject
            {
                ["executed"] = true, ["batchId"] = batchId, ["succeeded"] = okCount, ["failed"] = ops.Count(o => o.Error != null && !o.Unknown),
                ["unknown"] = ops.Count(o => o.Unknown),
                ["notExecuted"] = ops.Count(o => !o.Ok && o.Error == null), ["results"] = results,
                ["undo"] = "Call undo_last with batchId='" + batchId + "' to revert (only the last " + UndoStore.Capacity + " changes are kept)."
            };
            if (undoRecorded < okCount)
                outcome["undoWarning"] = (okCount - undoRecorded) + " succeeded change(s) have no undo snapshot (snapshot could not be read).";
            if (undoRecorded > UndoStore.Capacity)
                outcome["undoCapWarning"] = "Only the last " + UndoStore.Capacity + " of " + undoRecorded + " undoable changes are kept; the earlier ones cannot be undone.";
            return ToolResult.Ok(outcome);
        }

        private Op Parse(ToolCall call, int index, JObject o)
        {
            if (o == null) throw new ToolException("Operation must be an object.");
            var kind = (o.Str("op") ?? "").ToLowerInvariant();
            var entity = (o.Str("entity") ?? "").Trim().ToLowerInvariant();
            if (kind != "create" && kind != "update" && kind != "delete") throw new ToolException("op must be create, update or delete.");
            if (entity.Length == 0) throw new ToolException("entity is required.");
            var op = new Op { Index = index, Kind = kind, Entity = entity };
            var md = call.Svc.Metadata.GetEntity(call.Lease, entity, false, false);

            if (kind == "create")
            {
                op.Attrs = o.Obj("attributes", true);
                op.Data = AttributeCoercer.BuildEntity(md, Guid.Empty, op.Attrs, true);
            }
            else
            {
                op.Id = RecordJson.ParseGuid(o.Str("id", true), "id");
                if (kind == "update")
                {
                    op.Attrs = o.Obj("attributes", true);
                    op.Data = AttributeCoercer.BuildEntity(md, op.Id, op.Attrs, false);
                    op.Names = op.Data.Attributes.Keys.ToArray();
                    if (op.Names.Length == 0) throw new ToolException("No attributes to update.");
                }
            }
            return op;
        }

        private static JObject Describe(Op o)
        {
            var d = new JObject { ["index"] = o.Index, ["op"] = o.Kind, ["entity"] = o.Entity };
            if (o.Kind != "create") d["id"] = o.Id.ToString();
            if (o.Data != null) d["attributes"] = RecordJson.ToJson(o.Data)["attributes"];
            return d;
        }

        private static OrganizationRequest ToRequest(Op o)
        {
            switch (o.Kind)
            {
                case "create": return new CreateRequest { Target = o.Data };
                case "update": return new UpdateRequest { Target = o.Data };
                default: return new DeleteRequest { Target = new EntityReference(o.Entity, o.Id) };
            }
        }

        private static void SnapshotBefore(ToolCall call, List<Op> ops)
        {
            var need = ops.Where(o => o.Kind != "create").ToList();
            for (var i = 0; i < need.Count; i += ChunkSize)
            {
                var chunk = need.Skip(i).Take(ChunkSize).ToList();
                var req = new ExecuteMultipleRequest
                {
                    Settings = new ExecuteMultipleSettings { ContinueOnError = true, ReturnResponses = true },
                    Requests = new OrganizationRequestCollection()
                };
                foreach (var o in chunk)
                    req.Requests.Add(new RetrieveRequest
                    {
                        Target = new EntityReference(o.Entity, o.Id),
                        ColumnSet = o.Kind == "delete" ? new ColumnSet(true) : new ColumnSet(o.Names)
                    });
                var resp = (ExecuteMultipleResponse)call.Client.Execute(req);
                foreach (var item in resp.Responses)
                {
                    var rr = item.Response as RetrieveResponse;
                    if (rr != null) chunk[item.RequestIndex].Before = rr.Entity;
                }
            }
        }

        private static bool RecordUndo(ToolCall call, Op o, Guid id, string batchId)
        {
            var e = new UndoEntry
            {
                ConnectionId = call.Connection.Id, ConnectionName = call.Connection.Name, Entity = o.Entity,
                RecordId = id.ToString(), BatchId = batchId, Description = o.Kind + " " + o.Entity + " " + id
            };
            if (o.Kind == "create") e.Kind = UndoKind.RemoveCreate;
            else if (o.Kind == "update")
            {
                if (o.Before == null) return false;
                e.Kind = UndoKind.RestoreUpdate; e.Snapshot = WriteSupport.BeforeValues(o.Before, o.Names);
            }
            else
            {
                if (o.Before == null) return false;
                e.Kind = UndoKind.RestoreDelete; e.Snapshot = (JObject)RecordJson.ToJson(o.Before)["attributes"];
            }
            call.Svc.Undo.Add(e);
            return true;
        }
    }
}
