using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using XrmMcpBridge.Dataverse;
using XrmMcpBridge.Mcp;
using XrmMcpBridge.Tools.Pure;

namespace XrmMcpBridge.Tools
{
    internal static class ArgHelpers
    {
        /// <summary>Accepts an array of strings or a comma-separated string.</summary>
        public static List<string> StringList(JObject a, string name)
        {
            var t = a == null ? null : a[name];
            if (t == null || t.Type == JTokenType.Null) return null;
            var arr = t as JArray;
            if (arr != null) return arr.Select(x => (string)x).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();
            return ((string)t).Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        }
    }

    public sealed class FetchXmlQueryTool : ConnectionTool
    {
        public override string Name { get { return "fetchxml_query"; } }

        public override string Description
        {
            get
            {
                return "Runs a FetchXML query (read-only) and returns records with raw values plus formatted labels (option-set labels, lookup names). " +
                    "Default 50 rows, up to maxRows 5000. For large results the response includes moreRecords/pagingCookie: call again with page=<nextPage> and the same pagingCookie. " +
                    "Aggregate queries (aggregate=\"true\") are not paged. Select only the columns you need (<attribute name=.../>) to keep responses small. " +
                    "Use get_metadata first if unsure of logical names." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["fetchXml"] = Schema.Str("A complete <fetch> XML document."),
                    ["maxRows"] = Schema.Int("Rows per page (default 50, max 5000).", 1, 5000),
                    ["page"] = Schema.Int("Page number for paging (1-based). Use the nextPage value from a previous response.", 1),
                    ["pagingCookie"] = Schema.Str("The pagingCookie returned by the previous page (pass unchanged).")
                }, "connection", "fetchXml");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var xml = call.Args.Str("fetchXml", true);
            XDocument doc;
            try { doc = XDocument.Parse(xml); }
            catch (System.Xml.XmlException ex) { throw new ToolException("fetchXml is not valid XML: " + ex.Message); }
            var root = doc.Root;
            if (root == null || root.Name.LocalName != "fetch") throw new ToolException("fetchXml must have a <fetch> root element.");

            var maxRows = call.Svc.ClampRows(call.Args.Int("maxRows"));
            var page = call.Args.Int("page") ?? 1;
            var cookie = call.Args.Str("pagingCookie");
            var aggregate = string.Equals((string)root.Attribute("aggregate"), "true", StringComparison.OrdinalIgnoreCase);

            var topAttr = root.Attribute("top");
            if (topAttr != null)
            {
                int top;
                if (int.TryParse(topAttr.Value, out top) && top > maxRows) topAttr.Value = maxRows.ToString();
                // 'top' is mutually exclusive with count/page/paging-cookie (the server rejects the combination).
                var c = root.Attribute("count"); if (c != null) c.Remove();
                var pg = root.Attribute("page"); if (pg != null) pg.Remove();
                var pc = root.Attribute("paging-cookie"); if (pc != null) pc.Remove();
            }
            else if (!aggregate)
            {
                root.SetAttributeValue("count", maxRows);
                root.SetAttributeValue("page", page);
                if (!string.IsNullOrEmpty(cookie)) root.SetAttributeValue("paging-cookie", cookie);
            }

            var result = call.Client.RetrieveMultiple(new FetchExpression(root.ToString(SaveOptions.DisableFormatting)));
            var records = new JArray();
            foreach (var e in result.Entities) records.Add(RecordJson.ToJson(e));

            var o = new JObject
            {
                ["count"] = result.Entities.Count,
                ["moreRecords"] = result.MoreRecords,
                ["records"] = records
            };
            if (result.MoreRecords)
            {
                o["nextPage"] = page + 1;
                o["pagingCookie"] = result.PagingCookie;
                o["hint"] = "More rows exist. Call again with page=" + (page + 1) + " and this pagingCookie, or narrow the query.";
            }
            return ToolResult.Ok(o);
        }
    }

    public sealed class ODataQueryTool : ConnectionTool
    {
        public override string Name { get { return "odata_query"; } }

        public override string Description
        {
            get
            {
                return "Runs a Dataverse Web API (OData v4) GET query and returns the records. Give the entity SET name (plural, e.g. 'accounts', 'contacts'), " +
                    "and optional $select, $filter, $expand, $orderby, $top. Formatted values and lookup logical names are included as OData annotations. " +
                    "If more rows exist the response has nextLink: pass it back as 'nextLink' to continue. Default 50 rows, max 5000. " +
                    "For anything OData cannot express use fetchxml_query or webapi_call." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entitySet"] = Schema.Str("Entity set name, e.g. 'accounts'. Use get_metadata to find it."),
                    ["select"] = Schema.Str("Comma-separated column logical names for $select (lookups are _<name>_value)."),
                    ["filter"] = Schema.Str("OData $filter expression, e.g. \"statecode eq 0 and contains(name,'Contoso')\"."),
                    ["expand"] = Schema.Str("OData $expand expression."),
                    ["orderBy"] = Schema.Str("OData $orderby expression, e.g. 'createdon desc'."),
                    ["top"] = Schema.Int("Maximum rows (default 50, max 5000).", 1, 5000),
                    ["nextLink"] = Schema.Str("The nextLink returned by a previous call, to fetch the next page. When given, other query arguments are ignored.")
                }, "connection");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var rows = call.Svc.ClampRows(call.Args.Int("top"));
            string path;
            var headers = new JObject();
            var nextLink = call.Args.Str("nextLink");
            var prefer = "odata.include-annotations=\"OData.Community.Display.V1.FormattedValue,Microsoft.Dynamics.CRM.lookuplogicalname\"";

            if (!string.IsNullOrEmpty(nextLink))
            {
                var prefix = call.Lease.OrgBaseUrl.TrimEnd('/') + "/api/data/";
                if (!nextLink.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new ToolException("nextLink must be a value returned by a previous odata_query for this connection.");
                path = nextLink.Substring(call.Lease.OrgBaseUrl.TrimEnd('/').Length);
                prefer += ",odata.maxpagesize=" + rows;
            }
            else
            {
                var set = call.Args.Str("entitySet", true).Trim().Trim('/');
                var q = new List<string>();
                Add(q, "$select", call.Args.Str("select"));
                Add(q, "$filter", call.Args.Str("filter"));
                Add(q, "$expand", call.Args.Str("expand"));
                Add(q, "$orderby", call.Args.Str("orderBy"));
                if (call.Args.Int("top").HasValue) q.Add("$top=" + rows);
                else prefer += ",odata.maxpagesize=" + rows;
                path = set + (q.Count > 0 ? "?" + string.Join("&", q) : "");
            }
            headers["Prefer"] = prefer;

            // odata_query is read-only: never let it invoke a custom API function (a GET whose plug-ins may write).
            if (!WriteSafety.IsSafeWebApiPath(path))
                throw new ToolException("entitySet must be a plain entity set name such as 'accounts' (no '..', backslashes or encoded tricks).");
            if (WriteSafety.IsCustomApiCall(path, CustomApiCatalog.Names(call.Lease)))
                throw new ToolException("odata_query only reads entity sets; that path calls a custom API function, which can change data. Use webapi_call (it asks for write approval) if this is intended.");

            var r = WebApiClient.Send(call.Lease, "GET", path, null, headers, false);
            if (r.Status >= 400) throw new ToolException("Web API " + r.Status + " " + r.Reason + ": " + WebApiClient.ExtractError(r));

            var body = r.Body as JObject;
            var value = body == null ? null : body["value"] as JArray;
            var o = new JObject { ["count"] = value == null ? (body == null ? 0 : 1) : value.Count };
            if (value != null) { StripEtags(value); o["records"] = value; }
            else if (body != null) { o["records"] = new JArray(body); }
            var next = body == null ? null : (string)body["@odata.nextLink"];
            if (!string.IsNullOrEmpty(next))
            {
                o["nextLink"] = next;
                o["hint"] = "More rows exist. Call again with nextLink to continue.";
            }
            return ToolResult.Ok(o);
        }

        private static void Add(List<string> q, string name, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) q.Add(name + "=" + Uri.EscapeDataString(value.Trim()));
        }

        private static void StripEtags(JArray rows)
        {
            foreach (var r in rows.OfType<JObject>()) r.Remove("@odata.etag");
        }
    }

    public sealed class RetrieveTool : ConnectionTool
    {
        public override string Name { get { return "retrieve"; } }

        public override string Description
        {
            get
            {
                return "Retrieves one record by entity logical name and id (read-only). Pass 'columns' to limit fields (recommended); omitting it returns ALL columns, which can be large. " +
                    "Returns raw values plus formatted labels." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entity"] = Schema.Str("Entity logical name, e.g. 'account'."),
                    ["id"] = Schema.Str("Record GUID."),
                    ["columns"] = Schema.Array("Column logical names to return. Omit for all columns.", new JObject { ["type"] = "string" })
                }, "connection", "entity", "id");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var entity = call.Args.Str("entity", true).Trim().ToLowerInvariant();
            var id = RecordJson.ParseGuid(call.Args.Str("id", true), "id");
            var cols = ArgHelpers.StringList(call.Args, "columns");
            var colSet = cols == null || cols.Count == 0 ? new ColumnSet(true) : new ColumnSet(cols.ToArray());
            var e = call.Client.Retrieve(entity, id, colSet);
            return ToolResult.Ok(RecordJson.ToJson(e));
        }
    }

    public sealed class GetMetadataTool : ConnectionTool
    {
        public override string Name { get { return "get_metadata"; } }

        public override string Description
        {
            get
            {
                return "Reads Dataverse metadata so you can write correct queries. Without 'entity' it lists entities (logical name, display name, entity set name, primary id/name) — use 'filter' to search. " +
                    "With 'entity' it returns attributes (logical name, display name, type, required level, lookup targets) and, via 'include', relationships and option-set values. " +
                    "Cached for 10 minutes per connection; pass refresh=true after schema changes.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entity"] = Schema.Str("Entity logical name. Omit to list entities."),
                    ["include"] = Schema.Array("What to include for an entity: any of 'attributes' (default), 'relationships', 'optionsets'.", new JObject { ["type"] = "string", ["enum"] = new JArray("attributes", "relationships", "optionsets") }),
                    ["filter"] = Schema.Str("When listing entities: case-insensitive substring on logical or display name. When describing an entity: substring on attribute name."),
                    ["maxResults"] = Schema.Int("Max entities to list (default 200).", 1, 2000),
                    ["refresh"] = Schema.Bool("Bypass the 10-minute cache.")
                }, "connection");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var refresh = call.Args.Bool("refresh");
            var filter = call.Args.Str("filter");
            var entity = call.Args.Str("entity");

            if (string.IsNullOrWhiteSpace(entity))
            {
                var max = call.Args.Int("maxResults") ?? 200;
                var all = call.Svc.Metadata.ListEntities(call.Lease, refresh)
                    .Where(m => !string.IsNullOrEmpty(m.LogicalName))
                    .Where(m => string.IsNullOrEmpty(filter) ||
                        m.LogicalName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (MetadataService.Label(m.DisplayName) ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(m => m.LogicalName, StringComparer.Ordinal).ToList();
                var arr = new JArray(all.Take(max).Select(m => (object)MetadataService.EntitySummary(m)).ToArray());
                var o = new JObject { ["total"] = all.Count, ["returned"] = arr.Count, ["entities"] = arr };
                if (all.Count > max) o["hint"] = "Truncated; narrow with 'filter' or raise maxResults.";
                return ToolResult.Ok(o);
            }

            var include = ArgHelpers.StringList(call.Args, "include") ?? new List<string> { "attributes" };
            var wantRel = include.Contains("relationships", StringComparer.OrdinalIgnoreCase);
            var wantOs = include.Contains("optionsets", StringComparer.OrdinalIgnoreCase);
            var wantAttrs = include.Contains("attributes", StringComparer.OrdinalIgnoreCase) || wantOs;

            var md = call.Svc.Metadata.GetEntity(call.Lease, entity, wantRel, refresh);
            var detail = MetadataService.EntityDetail(md, wantAttrs, wantRel, wantOs);
            if (!string.IsNullOrEmpty(filter) && detail["attributes"] != null)
            {
                var kept = ((JArray)detail["attributes"]).Where(a =>
                    ((string)a["logicalName"] ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ((string)a["displayName"] ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                detail["attributes"] = new JArray(kept);
            }
            return ToolResult.Ok(detail);
        }
    }
}
