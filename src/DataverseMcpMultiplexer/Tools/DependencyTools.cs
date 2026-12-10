using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Mcp;
using DataverseMcpMultiplexer.Tools.Pure;

namespace DataverseMcpMultiplexer.Tools
{
    internal sealed class DepItem
    {
        public int Type;
        public Guid Id;
        public int DependencyType;
        public string Name;
        public string Where;
        public int Matches;
        public bool FromDependency;
        public bool FromScan;
    }

    internal static class DepSupport
    {
        private sealed class NameSpec
        {
            public string Table, IdCol;
            public string[] Cols;
            public Func<Entity, string> Namer;
        }

        private static string S(Entity e, string a) { return e.GetAttributeValue<string>(a); }

        private static int Num(Entity e, string a, int def = -1)
        {
            object v;
            if (!e.Attributes.TryGetValue(a, out v) || v == null) return def;
            var o = v as OptionSetValue;
            if (o != null) return o.Value;
            if (v is int) return (int)v;
            return def;
        }

        private static readonly Dictionary<int, NameSpec> Specs = BuildSpecs();

        private static Dictionary<int, NameSpec> BuildSpecs()
        {
            var d = new Dictionary<int, NameSpec>();
            d[26] = new NameSpec { Table = "savedquery", IdCol = "savedqueryid", Cols = new[] { "name", "returnedtypecode" }, Namer = e => S(e, "name") + " (view of " + S(e, "returnedtypecode") + ")" };
            var form = new NameSpec { Table = "systemform", IdCol = "formid", Cols = new[] { "name", "objecttypecode" }, Namer = e => S(e, "name") + " (form of " + S(e, "objecttypecode") + ")" };
            d[60] = form; d[24] = form;
            d[29] = new NameSpec { Table = "workflow", IdCol = "workflowid", Cols = new[] { "name", "category" }, Namer = e => S(e, "name") + " [" + ComponentTypes.WorkflowCategory(Num(e, "category")) + "]" };
            d[61] = new NameSpec { Table = "webresource", IdCol = "webresourceid", Cols = new[] { "name" }, Namer = e => S(e, "name") };
            d[92] = new NameSpec { Table = "sdkmessageprocessingstep", IdCol = "sdkmessageprocessingstepid", Cols = new[] { "name" }, Namer = e => S(e, "name") };
            d[90] = new NameSpec { Table = "plugintype", IdCol = "plugintypeid", Cols = new[] { "name", "typename" }, Namer = e => S(e, "typename") ?? S(e, "name") };
            d[20] = new NameSpec { Table = "role", IdCol = "roleid", Cols = new[] { "name" }, Namer = e => S(e, "name") };
            d[31] = new NameSpec { Table = "report", IdCol = "reportid", Cols = new[] { "name" }, Namer = e => S(e, "name") };
            d[59] = new NameSpec { Table = "savedqueryvisualization", IdCol = "savedqueryvisualizationid", Cols = new[] { "name" }, Namer = e => S(e, "name") };
            return d;
        }

        public static int Int(Entity e, string a)
        {
            return Num(e, a, 0);
        }

        public static Guid GuidOf(Entity e, string a)
        {
            object v;
            if (!e.Attributes.TryGetValue(a, out v) || v == null) return Guid.Empty;
            if (v is Guid) return (Guid)v;
            var er = v as EntityReference;
            return er != null ? er.Id : Guid.Empty;
        }

        /// <summary>Executes one of the three dependency requests and returns the dependency rows.</summary>
        public static List<Entity> Retrieve(ToolCall call, string mode, Guid objectId, int componentType)
        {
            EntityCollection ec;
            switch (mode)
            {
                case "delete": ec = ((RetrieveDependenciesForDeleteResponse)call.Client.Execute(new RetrieveDependenciesForDeleteRequest { ObjectId = objectId, ComponentType = componentType })).EntityCollection; break;
                case "dependents": ec = ((RetrieveDependentComponentsResponse)call.Client.Execute(new RetrieveDependentComponentsRequest { ObjectId = objectId, ComponentType = componentType })).EntityCollection; break;
                case "required": ec = ((RetrieveRequiredComponentsResponse)call.Client.Execute(new RetrieveRequiredComponentsRequest { ObjectId = objectId, ComponentType = componentType })).EntityCollection; break;
                default: throw new ToolException("mode must be 'delete', 'dependents' or 'required'.");
            }
            return ec == null ? new List<Entity>() : ec.Entities.ToList();
        }

        /// <summary>Fills Name for items whose type has a resolver; failures are reported through errors and leave Name null.</summary>
        public static void ResolveNames(ToolCall call, IEnumerable<DepItem> items, List<string> errors)
        {
            var list = items.Where(i => i.Name == null).ToList();
            foreach (var grp in list.GroupBy(i => i.Type))
            {
                NameSpec spec;
                if (Specs.TryGetValue(grp.Key, out spec))
                {
                    var byId = grp.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.ToList());
                    var ids = byId.Keys.ToList();
                    try
                    {
                        for (var i = 0; i < ids.Count; i += 100)
                        {
                            var chunk = ids.Skip(i).Take(100).Cast<object>().ToArray();
                            var q = new QueryExpression(spec.Table) { ColumnSet = new ColumnSet(spec.Cols) };
                            q.Criteria.AddCondition(spec.IdCol, ConditionOperator.In, chunk);
                            foreach (var e in call.Client.RetrieveMultiple(q).Entities)
                            {
                                List<DepItem> targets;
                                if (!byId.TryGetValue(e.Id, out targets)) continue;
                                var n = spec.Namer(e);
                                foreach (var t in targets) t.Name = n;
                            }
                        }
                    }
                    catch (Exception ex) { errors.Add("name lookup for " + ComponentTypes.Label(grp.Key) + ": " + ex.Message); }
                }
                else if (grp.Key == 1)
                {
                    try
                    {
                        var all = call.Svc.Metadata.ListEntities(call.Lease, false);
                        var map = new Dictionary<Guid, string>();
                        foreach (var m in all) if (m.MetadataId.HasValue) map[m.MetadataId.Value] = m.LogicalName;
                        foreach (var it in grp) { string n; if (map.TryGetValue(it.Id, out n)) it.Name = n; }
                    }
                    catch (Exception ex) { errors.Add("entity name lookup: " + ex.Message); }
                }
            }
        }

        public static List<DepItem> ToItems(List<Entity> rows, bool dependentSide)
        {
            var res = new List<DepItem>();
            var typeCol = dependentSide ? "dependentcomponenttype" : "requiredcomponenttype";
            var idCol = dependentSide ? "dependentcomponentobjectid" : "requiredcomponentobjectid";
            foreach (var r in rows)
                res.Add(new DepItem { Type = Int(r, typeCol), Id = GuidOf(r, idCol), DependencyType = Int(r, "dependencytype"), FromDependency = true });
            return res;
        }

        public static JObject ItemJson(DepItem i)
        {
            var o = new JObject { ["type"] = ComponentTypes.Label(i.Type), ["componentType"] = i.Type, ["id"] = i.Id.ToString() };
            if (i.Name != null) o["name"] = i.Name;
            return o;
        }

        public static JArray Groups(IEnumerable<DepItem> items)
        {
            var arr = new JArray();
            foreach (var g in items.GroupBy(i => i.Type).OrderByDescending(g => g.Count()))
                arr.Add(new JObject { ["type"] = ComponentTypes.Label(g.Key), ["componentType"] = g.Key, ["count"] = g.Count() });
            return arr;
        }
    }

    public sealed class CheckDependenciesTool : ConnectionTool
    {
        public override string Name { get { return "check_dependencies"; } }

        public override string Description
        {
            get
            {
                return "Uses the Dataverse dependency tracker for ONE component. mode='delete' lists what BLOCKS deleting it (answers 'can I delete this table/column?' and returns blocked true/false); " +
                    "'dependents' lists everything that depends on it; 'required' lists what it needs. Identify the component with either entity (+ optional attribute) logical names, or raw componentType (number or name like 'savedquery', 'webresource', 'workflow') plus componentId GUID. " +
                    "Results are grouped by component type with counts, friendly names resolved for views, forms, workflows, web resources, plugin steps/types, roles, reports and charts (others show type+id), max 200 items. " +
                    "Only tracked dependencies are found; unpublished and string-built references may be missing. Read-only." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["mode"] = Schema.Enum("delete = what blocks deletion; dependents = what depends on it; required = what it needs.", "delete", "dependents", "required"),
                    ["entity"] = Schema.EntityLogicalName("Table (component type 1, or 2 when 'attribute' is also given)."),
                    ["attribute"] = Schema.Str("Column logical name on 'entity'."),
                    ["componentType"] = Schema.Str("Raw component type as a number (e.g. 26) or name (e.g. 'savedquery', 'systemform', 'workflow', 'webresource', 'role'). Use with componentId."),
                    ["componentId"] = Schema.Str("Component GUID (used with componentType).")
                }, "connection", "mode");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var mode = (call.Args.Str("mode", true) ?? "").Trim().ToLowerInvariant();
            if (mode != "delete" && mode != "dependents" && mode != "required") throw new ToolException("mode must be 'delete', 'dependents' or 'required'.");

            var entity = call.Args.Str("entity");
            var attribute = call.Args.Str("attribute");
            var ctArg = call.Args.Str("componentType");
            var cidArg = call.Args.Str("componentId");
            Guid id;
            int type;
            string target;
            if (!string.IsNullOrWhiteSpace(entity))
            {
                entity = entity.Trim().ToLowerInvariant();
                var md = call.Svc.Metadata.GetEntity(call.Lease, entity, false, false);
                if (!string.IsNullOrWhiteSpace(attribute))
                {
                    var an = attribute.Trim().ToLowerInvariant();
                    var am = md.Attributes.FirstOrDefault(a => a.LogicalName == an);
                    if (am == null) throw new ToolException("Attribute '" + an + "' not found on '" + entity + "'. Use get_entity_metadata to see valid names.");
                    if (!am.MetadataId.HasValue) throw new ToolException("No MetadataId available for " + entity + "." + an + ".");
                    id = am.MetadataId.Value; type = 2; target = entity + "." + an;
                }
                else
                {
                    if (!md.MetadataId.HasValue) throw new ToolException("No MetadataId available for '" + entity + "'.");
                    id = md.MetadataId.Value; type = 1; target = entity;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(ctArg) || string.IsNullOrWhiteSpace(cidArg))
                    throw new ToolException("Provide either 'entity' (and optionally 'attribute'), or both 'componentType' and 'componentId'.");
                if (!ComponentTypes.TryParse(ctArg, out type)) throw new ToolException("Unknown componentType '" + ctArg + "'. Use a number (e.g. 26) or a name like 'savedquery'.");
                id = RecordJson.ParseGuid(cidArg, "componentId");
                target = ComponentTypes.Label(type) + " " + id;
            }

            var rows = DepSupport.Retrieve(call, mode, id, type);
            var items = DepSupport.ToItems(rows, mode != "required");
            var total = items.Count;
            var shown = items.Take(200).ToList();
            var errors = new List<string>();
            DepSupport.ResolveNames(call, shown, errors);

            var res = new JObject
            {
                ["mode"] = mode,
                ["target"] = target,
                ["targetComponentType"] = type,
                ["targetComponentTypeLabel"] = ComponentTypes.Label(type),
                ["targetId"] = id.ToString(),
                ["count"] = total,
                ["groups"] = DepSupport.Groups(items)
            };
            if (mode == "delete")
            {
                res["blocked"] = total > 0;
                res["blockedBy"] = total > 0 ? "Deletion is blocked by the components listed in 'items'; remove or change them first." : "Nothing blocks deletion according to the dependency tracker.";
            }
            var arr = new JArray();
            foreach (var i in shown)
            {
                var o = DepSupport.ItemJson(i);
                o["dependencyType"] = ComponentTypes.DependencyType(i.DependencyType);
                arr.Add(o);
            }
            res["items"] = arr;
            if (total > shown.Count) res["truncated"] = "Showing " + shown.Count + " of " + total + " dependencies; group counts cover all rows.";
            if (errors.Count > 0) res["nameLookupErrors"] = new JArray(errors.Cast<object>().ToArray());
            return ToolResult.Ok(res);
        }
    }

    public sealed class WhereIsFieldUsedTool : ConnectionTool
    {
        private const int PreviewLen = 120;

        public override string Name { get { return "where_is_field_used"; } }

        public override string Description
        {
            get
            {
                return "Answers 'where is this column used?' for one table column. Combines (a) the Dataverse dependency tracker (what depends on the attribute) with (b) a case-insensitive whole-word content scan of view FetchXML/layout, form XML of that table, workflow/business-rule/flow definitions, JS/HTML/XML web resources and plugin step filtering attributes / image attributes. " +
                    "Returns hits grouped by type with counts plus a flat list (type, id, name, source, short snippet, match count), capped by maxResults (default 100, max 300). includeContentScan=false uses only the dependency tracker (fast). " +
                    "The scan reads many rows (up to thousands of views/flows/web resources) and can take a while. Limits: field names built dynamically in JS, plugin C# code and Power Automate string expressions cannot be detected reliably; flows may be in the workflow table (category 5) or absent on some orgs; other tables' forms are not scanned. Read-only." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entity"] = Schema.EntityLogicalName("Table that owns the column."),
                    ["attribute"] = Schema.Str("Column logical name."),
                    ["includeContentScan"] = Schema.Bool("Also scan view/form/workflow/web resource/plugin step content. Default true."),
                    ["maxResults"] = Schema.Int("Max distinct usages to return. Default 100, max 300.", 1, 300)
                }, "connection", "entity", "attribute");
            }
        }

        private sealed class Ctx
        {
            public ToolCall Call;
            public System.Text.RegularExpressions.Regex Re, EntityRe;
            public string Entity, Attr;
            public int Max;
            public Dictionary<string, DepItem> Hits = new Dictionary<string, DepItem>();
            public JArray SourceErrors = new JArray();
            public JObject Scanned = new JObject();
            public List<string> Notes = new List<string>();
            public bool Full { get { return Hits.Count >= Max; } }
            public bool Truncated;

            public void Add(int type, Guid id, string name, string content, int matches, bool scan)
            {
                var key = type + ":" + id;
                DepItem it;
                if (!Hits.TryGetValue(key, out it))
                {
                    if (Full) { Truncated = true; return; }
                    it = new DepItem { Type = type, Id = id };
                    Hits[key] = it;
                }
                if (name != null && it.Name == null) it.Name = name;
                if (scan)
                {
                    it.FromScan = true;
                    it.Matches += matches;
                    if (it.Where == null) it.Where = TextScan.Snippet(Re, content, PreviewLen);
                }
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var entity = call.Args.Str("entity", true).Trim().ToLowerInvariant();
            var attr = call.Args.Str("attribute", true).Trim().ToLowerInvariant();
            var scan = call.Args.Bool("includeContentScan", true);
            var max = DiagSupport.Clamp(call.Args.Int("maxResults"), 100, 300);

            var md = call.Svc.Metadata.GetEntity(call.Lease, entity, false, false);
            var am = md.Attributes.FirstOrDefault(a => a.LogicalName == attr);
            if (am == null) throw new ToolException("Attribute '" + attr + "' not found on '" + entity + "'. Use get_entity_metadata to see valid names.");

            var ctx = new Ctx { Call = call, Entity = entity, Attr = attr, Max = max, Re = TextScan.WordRegex(attr), EntityRe = TextScan.WordRegex(entity) };

            // a. dependency tracker
            try
            {
                if (!am.MetadataId.HasValue) throw new InvalidOperationException("attribute has no MetadataId");
                var deps = DepSupport.ToItems(DepSupport.Retrieve(call, "dependents", am.MetadataId.Value, 2), true);
                foreach (var d in deps)
                {
                    ctx.Add(d.Type, d.Id, null, null, 0, false);
                    DepItem it;
                    if (ctx.Hits.TryGetValue(d.Type + ":" + d.Id, out it)) it.FromDependency = true;
                }
                ctx.Scanned["dependency"] = deps.Count;
            }
            catch (Exception ex) { ctx.SourceErrors.Add(new JObject { ["source"] = "dependency", ["error"] = ex.Message }); }

            // b. content scan
            if (scan)
            {
                RunSource(ctx, "views", ScanViews);
                RunSource(ctx, "forms", ScanForms);
                RunSource(ctx, "workflows", ScanWorkflows);
                RunSource(ctx, "webresources", ScanWebResources);
                RunSource(ctx, "pluginSteps", ScanSteps);
                RunSource(ctx, "pluginStepImages", ScanImages);
            }

            var items = ctx.Hits.Values.ToList();
            var errs = new List<string>();
            DepSupport.ResolveNames(call, items, errs);
            foreach (var e in errs) ctx.SourceErrors.Add(new JObject { ["source"] = "names", ["error"] = e });

            var flat = new JArray();
            foreach (var i in items.OrderBy(x => x.Type).ThenBy(x => x.Name))
            {
                var o = DepSupport.ItemJson(i);
                o["source"] = i.FromDependency && i.FromScan ? "dependency+scan" : i.FromDependency ? "dependency" : "scan";
                if (i.Where != null) o["where"] = i.Where;
                if (i.FromScan) o["matches"] = i.Matches;
                flat.Add(o);
            }
            var res = new JObject
            {
                ["entity"] = entity,
                ["attribute"] = attr,
                ["totalUsages"] = items.Count,
                ["groups"] = DepSupport.Groups(items),
                ["usages"] = flat,
                ["scanned"] = ctx.Scanned,
                ["sourceErrors"] = ctx.SourceErrors,
                ["notes"] = new JArray(new object[]
                {
                    "Dynamic field names in JS, plugin/custom-workflow C# code and Power Automate expressions built from strings cannot be detected reliably; treat an empty result as 'no static references found', not proof of no use.",
                    "Cloud flows normally live in the workflow table with category 5 (Modern Flow); on some environments they are not readable there, in which case they are not scanned.",
                    "Forms of OTHER tables and unsaved/unpublished customizations may not be covered. Views and workflows are scanned across all tables but only kept when they belong to, or mention, this table."
                })
            };
            foreach (var n in ctx.Notes) ((JArray)res["notes"]).Add(n);
            if (ctx.Truncated || ctx.Full) res["truncated"] = "maxResults (" + max + ") reached; some usages may be missing. Raise maxResults (max 300).";
            return ToolResult.Ok(res);
        }

        private static void RunSource(Ctx ctx, string name, Action<Ctx> scan)
        {
            if (ctx.Full) return;
            try { scan(ctx); }
            catch (Exception ex)
            {
                ctx.SourceErrors.Add(new JObject { ["source"] = name, ["error"] = ex.Message });
            }
        }

        /// <summary>Pages a query; visit returns false to stop. Returns rows visited and whether the row cap cut it short.</summary>
        private static int Page(ToolCall call, QueryExpression q, int pageSize, int cap, Func<Entity, bool> visit, out bool capped)
        {
            capped = false;
            q.PageInfo = new PagingInfo { Count = pageSize, PageNumber = 1 };
            var n = 0;
            while (true)
            {
                var ec = call.Client.RetrieveMultiple(q);
                foreach (var e in ec.Entities)
                {
                    if (n >= cap) { capped = true; return n; }
                    n++;
                    if (!visit(e)) return n;
                }
                if (!ec.MoreRecords) return n;
                q.PageInfo.PageNumber++;
                q.PageInfo.PagingCookie = ec.PagingCookie;
            }
        }

        private static void ScanViews(Ctx c)
        {
            var q = new QueryExpression("savedquery") { ColumnSet = new ColumnSet("name", "returnedtypecode", "fetchxml", "layoutxml") };
            bool capped;
            var n = Page(c.Call, q, 250, 5000, e =>
            {
                var fx = e.GetAttributeValue<string>("fetchxml");
                var lx = e.GetAttributeValue<string>("layoutxml");
                // Only views of this table, or views that join it (link-entity), can reference its column: avoids
                // false hits for common names such as 'name' or 'statecode' in every other table's views.
                var vrt = e.GetAttributeValue<string>("returnedtypecode");
                if (!string.Equals(vrt, c.Entity, StringComparison.OrdinalIgnoreCase) && TextScan.CountMatches(c.EntityRe, fx) == 0) return !c.Full;
                var m = TextScan.CountMatches(c.Re, fx) + TextScan.CountMatches(c.Re, lx);
                if (m > 0)
                {
                    var rt = e.GetAttributeValue<string>("returnedtypecode");
                    c.Add(26, e.Id, e.GetAttributeValue<string>("name") + " (view of " + rt + ")", TextScan.CountMatches(c.Re, fx) > 0 ? fx : lx, m, true);
                }
                return !c.Full;
            }, out capped);
            c.Scanned["views"] = new JObject { ["scanned"] = n, ["capped"] = capped };
        }

        private static void ScanForms(Ctx c)
        {
            var q = new QueryExpression("systemform") { ColumnSet = new ColumnSet("name", "objecttypecode", "formxml") };
            q.Criteria.AddCondition("objecttypecode", ConditionOperator.Equal, c.Entity);
            bool capped;
            var n = Page(c.Call, q, 100, 1000, e =>
            {
                var xml = e.GetAttributeValue<string>("formxml");
                var m = TextScan.CountMatches(c.Re, xml);
                if (m > 0) c.Add(60, e.Id, e.GetAttributeValue<string>("name") + " (form of " + c.Entity + ")", xml, m, true);
                return !c.Full;
            }, out capped);
            c.Scanned["forms"] = new JObject { ["scanned"] = n, ["capped"] = capped };
        }

        private static void ScanWorkflows(Ctx c)
        {
            var q = new QueryExpression("workflow") { ColumnSet = new ColumnSet("name", "category", "primaryentity", "xaml", "clientdata") };
            q.Criteria.AddCondition("type", ConditionOperator.Equal, 1); // definitions, not activations/templates
            bool capped;
            var n = Page(c.Call, q, 50, 2000, e =>
            {
                var xaml = e.GetAttributeValue<string>("xaml");
                var cd = e.GetAttributeValue<string>("clientdata");
                var pe = e.GetAttributeValue<string>("primaryentity");
                if (!string.Equals(pe, c.Entity, StringComparison.OrdinalIgnoreCase) && TextScan.CountMatches(c.EntityRe, xaml) + TextScan.CountMatches(c.EntityRe, cd) == 0) return !c.Full;
                var m1 = TextScan.CountMatches(c.Re, xaml);
                var m2 = TextScan.CountMatches(c.Re, cd);
                if (m1 + m2 > 0)
                {
                    var cat = e.GetAttributeValue<OptionSetValue>("category");
                    var nm = e.GetAttributeValue<string>("name") + " [" + ComponentTypes.WorkflowCategory(cat == null ? -1 : cat.Value) + "]";
                    c.Add(29, e.Id, nm, m1 > 0 ? xaml : cd, m1 + m2, true);
                }
                return !c.Full;
            }, out capped);
            c.Scanned["workflows"] = new JObject { ["scanned"] = n, ["capped"] = capped };
        }

        private static void ScanWebResources(Ctx c)
        {
            var q = new QueryExpression("webresource") { ColumnSet = new ColumnSet("name", "webresourcetype", "content") };
            q.Criteria.AddCondition("webresourcetype", ConditionOperator.In, new object[] { 1, 3, 4 });
            var skipped = 0;
            bool capped;
            var n = Page(c.Call, q, 50, 1000, e =>
            {
                var b64 = e.GetAttributeValue<string>("content");
                if (string.IsNullOrEmpty(b64)) return true;
                if (b64.Length > 2 * 1024 * 1024 * 4 / 3) { skipped++; return true; }
                string text;
                try { text = Encoding.UTF8.GetString(Convert.FromBase64String(b64)); }
                catch (FormatException) { return true; }
                var m = TextScan.CountMatches(c.Re, text);
                if (m > 0) c.Add(61, e.Id, e.GetAttributeValue<string>("name"), text, m, true);
                return !c.Full;
            }, out capped);
            c.Scanned["webresources"] = new JObject { ["scanned"] = n, ["capped"] = capped, ["skippedOver2MB"] = skipped };
        }

        private static void ScanSteps(Ctx c)
        {
            var q = new QueryExpression("sdkmessageprocessingstep") { ColumnSet = new ColumnSet("name", "filteringattributes") };
            q.Criteria.AddCondition("filteringattributes", ConditionOperator.Like, "%" + DiagSupport.EscapeLike(c.Attr) + "%");
            var f = q.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid", JoinOperator.Inner);
            f.LinkCriteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, c.Entity);
            bool capped;
            var n = Page(c.Call, q, 250, 2000, e =>
            {
                var csv = e.GetAttributeValue<string>("filteringattributes");
                if (TextScan.CsvContains(csv, c.Attr))
                    c.Add(92, e.Id, e.GetAttributeValue<string>("name"), "filteringattributes: " + csv, 1, true);
                return !c.Full;
            }, out capped);
            c.Scanned["pluginSteps"] = new JObject { ["scanned"] = n, ["capped"] = capped };
        }

        private static void ScanImages(Ctx c)
        {
            var q = new QueryExpression("sdkmessageprocessingstepimage") { ColumnSet = new ColumnSet("name", "attributes") };
            q.Criteria.AddCondition("attributes", ConditionOperator.Like, "%" + DiagSupport.EscapeLike(c.Attr) + "%");
            var step = q.AddLink("sdkmessageprocessingstep", "sdkmessageprocessingstepid", "sdkmessageprocessingstepid", JoinOperator.Inner);
            step.EntityAlias = "s";
            step.Columns = new ColumnSet("name");
            var f = step.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid", JoinOperator.Inner);
            f.LinkCriteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, c.Entity);
            bool capped;
            var n = Page(c.Call, q, 250, 2000, e =>
            {
                var csv = e.GetAttributeValue<string>("attributes");
                if (TextScan.CsvContains(csv, c.Attr))
                {
                    var sn = e.Contains("s.name") ? RecordJson.ValueToJson(e["s.name"]).ToString() : null;
                    c.Add(93, e.Id, e.GetAttributeValue<string>("name") + (sn == null ? "" : " (step: " + sn + ")"), "attributes: " + csv, 1, true);
                }
                return !c.Full;
            }, out capped);
            c.Scanned["pluginStepImages"] = new JObject { ["scanned"] = n, ["capped"] = capped };
        }
    }
}
