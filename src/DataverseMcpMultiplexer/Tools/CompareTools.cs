using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Tools
{
    public sealed class TwoCall
    {
        public ToolContext Context { get; set; }
        public MultiplexerServices Svc { get; set; }
        public JObject Args { get; set; }
        public ClientLease Source { get; set; }
        public ClientLease Target { get; set; }
        public ConnectionInfo SourceInfo { get { return Source.Connection; } }
        public ConnectionInfo TargetInfo { get { return Target.Connection; } }

        /// <summary>Runs work against one side, naming the side in any failure.</summary>
        public T On<T>(bool source, Func<ClientLease, T> work)
        {
            var lease = source ? Source : Target;
            var side = source ? "source" : "target";
            try { return work(lease); }
            catch (ToolException ex) { throw new ToolException("[" + side + " '" + lease.Connection.Name + "'] " + ex.Message, ex); }
            catch (Exception ex)
            {
                var t = ConnectionTool.Translate(lease.Connection, ex);
                throw new ToolException("[" + side + " '" + lease.Connection.Name + "'] " + t.Message, ex);
            }
        }
    }

    /// <summary>Base for tools that compare two connections. Leases are taken in ordinal order of connection id to avoid deadlocks.</summary>
    public abstract class TwoConnectionTool : IMcpTool
    {
        public abstract string Name { get; }
        public abstract string Description { get; }
        public abstract JObject InputSchema { get; }
        protected abstract ToolResult Run(TwoCall call);

        protected static JObject SourceProp() { return Schema.Str("Name (or id) of the SOURCE saved connection (e.g. dev). Call list_connections to see them."); }
        protected static JObject TargetProp() { return Schema.Str("Name (or id) of the TARGET saved connection (e.g. prod)."); }

        public ToolResult Execute(ToolContext context, JObject arguments)
        {
            var svc = context.Services.Get<MultiplexerServices>();
            var src = svc.Connections.Resolve(arguments.Str("sourceConnection", true));
            var tgt = svc.Connections.Resolve(arguments.Str("targetConnection", true));
            var same = string.Equals(src.Id, tgt.Id, StringComparison.OrdinalIgnoreCase);

            var first = src;
            var second = tgt;
            if (!same && string.CompareOrdinal(src.Id, tgt.Id) > 0) { first = tgt; second = src; }

            ClientLease l1 = null, l2 = null;
            try
            {
                try { l1 = svc.Connections.Open(first, context.Session); }
                catch (ToolException ex) { throw new ToolException("[" + Side(first, src) + " '" + first.Name + "'] " + ex.Message, ex); }
                catch (Exception ex) { throw new ToolException("[" + Side(first, src) + " '" + first.Name + "'] " + ConnectionTool.Translate(first, ex).Message, ex); }
                if (!same)
                {
                    try { l2 = svc.Connections.Open(second, context.Session); }
                    catch (ToolException ex) { throw new ToolException("[" + Side(second, src) + " '" + second.Name + "'] " + ex.Message, ex); }
                    catch (Exception ex) { throw new ToolException("[" + Side(second, src) + " '" + second.Name + "'] " + ConnectionTool.Translate(second, ex).Message, ex); }
                }

                ClientLease sl, tl;
                if (same) { sl = l1; tl = l1; }
                else if (first == src) { sl = l1; tl = l2; }
                else { sl = l2; tl = l1; }

                return Run(new TwoCall { Context = context, Svc = svc, Args = arguments, Source = sl, Target = tl });
            }
            catch (ToolException) { throw; }
            catch (Exception ex) { throw ConnectionTool.Translate(src, ex); }
            finally
            {
                if (l2 != null) l2.Dispose();
                if (l1 != null) l1.Dispose();
            }
        }

        private static string Side(ConnectionInfo c, ConnectionInfo src) { return ReferenceEquals(c, src) ? "source" : "target"; }
    }

    // ------------------------------------------------------------------------------------------------------------

    public sealed class CompareMetadataTool : TwoConnectionTool
    {
        public override string Name { get { return "compare_metadata"; } }

        public override string Description
        {
            get
            {
                return "Compares one table's schema between two connections (e.g. dev vs prod) and returns DIFFERENCES ONLY: attributes missing on either side, type mismatches, required level, max length, lookup targets, " +
                    "option-set value/label differences (Picklist, Boolean, State, Status, MultiSelect), and main forms (systemform type 2) present on only one side or with different form XML " +
                    "(reported as lengths, hash prefixes and control counts, not the XML). Use it to find what a solution deployment missed. Read-only on both connections. Uses cached metadata (up to 10 minutes old).";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["sourceConnection"] = SourceProp(),
                    ["targetConnection"] = TargetProp(),
                    ["entity"] = Schema.EntityLogicalName("Table."),
                    ["includeForms"] = Schema.Bool("Also compare main forms. Default true.")
                }, "sourceConnection", "targetConnection", "entity");
            }
        }

        private static string TypeOf(AttributeMetadata a)
        {
            return a.AttributeTypeName != null ? a.AttributeTypeName.Value : a.AttributeType.ToString();
        }

        private static Dictionary<string, AttributeMetadata> Attrs(EntityMetadata m)
        {
            var d = new Dictionary<string, AttributeMetadata>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in m.Attributes ?? new AttributeMetadata[0])
            {
                if (a.AttributeOf != null) continue;
                if (a.AttributeType == AttributeTypeCode.Virtual && !(a is MultiSelectPicklistAttributeMetadata)) continue;
                d[a.LogicalName] = a;
            }
            return d;
        }

        private static Dictionary<int, string> Options(AttributeMetadata a)
        {
            OptionMetadataCollection opts = null;
            var en = a as EnumAttributeMetadata;
            if (en != null && en.OptionSet != null) opts = en.OptionSet.Options;
            var bo = a as BooleanAttributeMetadata;
            var d = new Dictionary<int, string>();
            if (bo != null && bo.OptionSet != null)
            {
                if (bo.OptionSet.FalseOption != null) d[bo.OptionSet.FalseOption.Value ?? 0] = MetadataService.Label(bo.OptionSet.FalseOption.Label);
                if (bo.OptionSet.TrueOption != null) d[bo.OptionSet.TrueOption.Value ?? 1] = MetadataService.Label(bo.OptionSet.TrueOption.Label);
                return d;
            }
            if (opts == null) return null;
            foreach (var o in opts) if (o.Value.HasValue) d[o.Value.Value] = MetadataService.Label(o.Label);
            return d;
        }

        private static int? MaxLen(AttributeMetadata a)
        {
            var s = a as StringAttributeMetadata; if (s != null) return s.MaxLength;
            var m = a as MemoAttributeMetadata; if (m != null) return m.MaxLength;
            return null;
        }

        protected override ToolResult Run(TwoCall call)
        {
            var entity = call.Args.Str("entity", true).Trim().ToLowerInvariant();
            var includeForms = call.Args.Bool("includeForms", true);
            var sm = call.On(true, l => call.Svc.Metadata.GetEntity(l, entity, false, false));
            var tm = call.On(false, l => call.Svc.Metadata.GetEntity(l, entity, false, false));
            var sa = Attrs(sm); var ta = Attrs(tm);

            var attrDiffs = new JArray();
            var osDiffs = new JArray();
            foreach (var name in sa.Keys.Union(ta.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal))
            {
                AttributeMetadata s, t;
                sa.TryGetValue(name, out s); ta.TryGetValue(name, out t);
                if (t == null) { attrDiffs.Add(new JObject { ["attribute"] = name, ["issue"] = "missingInTarget", ["type"] = TypeOf(s) }); continue; }
                if (s == null) { attrDiffs.Add(new JObject { ["attribute"] = name, ["issue"] = "missingInSource", ["type"] = TypeOf(t) }); continue; }

                if (TypeOf(s) != TypeOf(t))
                    attrDiffs.Add(new JObject { ["attribute"] = name, ["issue"] = "typeMismatch", ["source"] = TypeOf(s), ["target"] = TypeOf(t) });
                var rs = s.RequiredLevel == null ? null : s.RequiredLevel.Value.ToString();
                var rt = t.RequiredLevel == null ? null : t.RequiredLevel.Value.ToString();
                if (rs != rt) attrDiffs.Add(new JObject { ["attribute"] = name, ["issue"] = "requiredLevel", ["source"] = rs, ["target"] = rt });
                var ms = MaxLen(s); var mt = MaxLen(t);
                if (ms != mt) attrDiffs.Add(new JObject { ["attribute"] = name, ["issue"] = "maxLength", ["source"] = ms, ["target"] = mt });

                var ls = s as LookupAttributeMetadata; var lt = t as LookupAttributeMetadata;
                if (ls != null && lt != null)
                {
                    var a1 = (ls.Targets ?? new string[0]).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                    var a2 = (lt.Targets ?? new string[0]).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                    if (!a1.SequenceEqual(a2))
                        attrDiffs.Add(new JObject { ["attribute"] = name, ["issue"] = "lookupTargets", ["source"] = new JArray(a1), ["target"] = new JArray(a2) });
                }

                var os = Options(s); var ot = Options(t);
                if (os != null && ot != null)
                {
                    var onlyS = os.Where(k => !ot.ContainsKey(k.Key)).OrderBy(k => k.Key).Select(k => (object)new JObject { ["value"] = k.Key, ["label"] = k.Value }).ToArray();
                    var onlyT = ot.Where(k => !os.ContainsKey(k.Key)).OrderBy(k => k.Key).Select(k => (object)new JObject { ["value"] = k.Key, ["label"] = k.Value }).ToArray();
                    var lab = os.Where(k => ot.ContainsKey(k.Key) && !string.Equals(k.Value, ot[k.Key], StringComparison.Ordinal))
                        .OrderBy(k => k.Key).Select(k => (object)new JObject { ["value"] = k.Key, ["source"] = k.Value, ["target"] = ot[k.Key] }).ToArray();
                    if (onlyS.Length + onlyT.Length + lab.Length > 0)
                    {
                        var o = new JObject { ["attribute"] = name };
                        if (onlyS.Length > 0) o["onlyInSource"] = new JArray(onlyS);
                        if (onlyT.Length > 0) o["onlyInTarget"] = new JArray(onlyT);
                        if (lab.Length > 0) o["labelDifferences"] = new JArray(lab);
                        osDiffs.Add(o);
                    }
                }
            }

            var formDiffs = new JArray();
            string formNote = null;
            if (includeForms)
            {
                try
                {
                    var sf = LoadForms(call, true, entity);
                    var tf = LoadForms(call, false, entity);
                    foreach (var name in sf.Keys.Union(tf.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        if (!tf.ContainsKey(name)) { formDiffs.Add(new JObject { ["form"] = name, ["issue"] = "onlyInSource" }); continue; }
                        if (!sf.ContainsKey(name)) { formDiffs.Add(new JObject { ["form"] = name, ["issue"] = "onlyInTarget" }); continue; }
                        var x = Normalize(sf[name]); var y = Normalize(tf[name]);
                        if (x == y) continue;
                        formDiffs.Add(new JObject
                        {
                            ["form"] = name, ["issue"] = "formXmlDiffers",
                            ["source"] = new JObject { ["length"] = x.Length, ["sha256"] = Hash(x), ["controls"] = Controls(x) },
                            ["target"] = new JObject { ["length"] = y.Length, ["sha256"] = Hash(y), ["controls"] = Controls(y) }
                        });
                    }
                }
                catch (ToolException ex) { formNote = ex.Message; }
            }

            var res = new JObject
            {
                ["entity"] = entity,
                ["source"] = call.SourceInfo.Name,
                ["target"] = call.TargetInfo.Name,
                ["identical"] = attrDiffs.Count == 0 && osDiffs.Count == 0 && formDiffs.Count == 0 && formNote == null,
                ["attributeDifferences"] = attrDiffs,
                ["optionSetDifferences"] = osDiffs,
                ["formDifferences"] = formDiffs
            };
            if (formNote != null) res["formNote"] = "Forms could not be compared: " + formNote;
            if (ReferenceEquals(call.Source, call.Target)) res["note"] = "Source and target are the same connection.";
            return ToolResult.Ok(res);
        }

        private static Dictionary<string, string> LoadForms(TwoCall call, bool source, string entity)
        {
            return call.On(source, l =>
            {
                var q = new QueryExpression("systemform")
                {
                    ColumnSet = new ColumnSet("name", "formid", "formxml", "iscustomizable", "ismanaged", "formactivationstate"),
                    TopCount = 200
                };
                q.Criteria.AddCondition("objecttypecode", ConditionOperator.Equal, entity);
                q.Criteria.AddCondition("type", ConditionOperator.Equal, 2);
                q.AddOrder("name", OrderType.Ascending);
                var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in l.Client.RetrieveMultiple(q).Entities)
                {
                    var n = e.GetAttributeValue<string>("name") ?? e.Id.ToString();
                    var key = n; var i = 2;
                    while (d.ContainsKey(key)) key = n + " (#" + (i++) + ")";
                    d[key] = e.GetAttributeValue<string>("formxml") ?? "";
                }
                return d;
            });
        }

        private static string Normalize(string xml)
        {
            return Regex.Replace(Regex.Replace(xml ?? "", @">\s+<", "><"), @"\s+", " ").Trim();
        }

        private static string Hash(string s)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").ToLowerInvariant().Substring(0, 12);
        }

        private static int Controls(string s) { return Regex.Matches(s, "<control ").Count; }
    }

    // ------------------------------------------------------------------------------------------------------------

    public sealed class CompareRecordsTool : TwoConnectionTool
    {
        private static readonly HashSet<string> SystemFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "createdon", "createdby", "modifiedon", "modifiedby", "versionnumber", "owninguser", "owningbusinessunit", "owningteam", "ownerid",
            "createdonbehalfby", "modifiedonbehalfby", "overriddencreatedon", "importsequencenumber", "timezoneruleversionnumber", "utcconversiontimezonecode"
        };

        public override string Name { get { return "compare_records"; } }

        public override string Description
        {
            get
            {
                return "Compares record data between two connections (e.g. config/reference data in dev vs prod). Give 'id' to compare the same GUID on both sides, or 'fetchXml' to run the query on both " +
                    "and match rows by primary id (falling back to the primary name attribute). Reports records only in source / only in target and, for matched rows, only the differing attributes as {attribute, source, target}. " +
                    "System fields (created/modified/owner/version...) are ignored by default; lookup GUIDs that differ between environments are still reported. Max 100 records (default 25). Read-only." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["sourceConnection"] = SourceProp(),
                    ["targetConnection"] = TargetProp(),
                    ["entity"] = Schema.EntityLogicalName("Table."),
                    ["id"] = Schema.Str("Record GUID to compare on both sides (use this OR fetchXml)."),
                    ["fetchXml"] = Schema.Str("FetchXML for the entity, run on both sides (use this OR id). A top limit is applied automatically."),
                    ["columns"] = Schema.Array("Attributes to compare (default: all returned).", new JObject { ["type"] = "string" }),
                    ["ignoreSystemFields"] = Schema.Bool("Ignore createdon/modifiedon/owner/version etc. Default true."),
                    ["maxRecords"] = Schema.Int("Max records per side. Default 25, max 100.", 1, 100)
                }, "sourceConnection", "targetConnection", "entity");
            }
        }

        private static JToken Norm(object v)
        {
            var al = v as AliasedValue;
            if (al != null) return Norm(al.Value);
            var er = v as EntityReference;
            if (er != null) return new JObject { ["entity"] = er.LogicalName, ["id"] = er.Id.ToString() };
            return RecordJson.ValueToJson(v);
        }

        protected override ToolResult Run(TwoCall call)
        {
            var entity = call.Args.Str("entity", true).Trim().ToLowerInvariant();
            var id = call.Args.Str("id");
            var fetch = call.Args.Str("fetchXml");
            if (string.IsNullOrWhiteSpace(id) == string.IsNullOrWhiteSpace(fetch))
                throw new ToolException("Provide exactly one of 'id' or 'fetchXml'.");
            var max = DiagSupport.Clamp(call.Args.Int("maxRecords"), 25, 100);
            var ignoreSys = call.Args.Bool("ignoreSystemFields", true);
            var cols = ArgHelpers.StringList(call.Args, "columns");

            var md = call.On(true, l => call.Svc.Metadata.GetEntity(l, entity, false, false));
            var pk = md.PrimaryIdAttribute;
            var pn = md.PrimaryNameAttribute;

            List<Entity> src, tgt;
            if (!string.IsNullOrWhiteSpace(id))
            {
                var g = RecordJson.ParseGuid(id, "id");
                var cs = cols == null || cols.Count == 0 ? new ColumnSet(true) : new ColumnSet(cols.ToArray());
                src = call.On(true, l => RetrieveOne(l, entity, g, cs));
                tgt = call.On(false, l => RetrieveOne(l, entity, g, cs));
            }
            else
            {
                var xml = LimitFetch(fetch, max);
                var fe = XDocument.Parse(xml).Root.Element("entity");
                if (fe == null || !string.Equals((string)fe.Attribute("name"), entity, StringComparison.OrdinalIgnoreCase))
                    throw new ToolException("The <entity name=...> in fetchXml must match the 'entity' argument ('" + entity + "').");
                src = call.On(true, l => l.Client.RetrieveMultiple(new FetchExpression(xml)).Entities.ToList());
                tgt = call.On(false, l => l.Client.RetrieveMultiple(new FetchExpression(xml)).Entities.ToList());
            }

            // match rows
            var pairs = new List<Entity[]>();
            var matchedBy = new List<string>();
            var tLeft = tgt.ToList();
            var sLeft = new List<Entity>();
            foreach (var s in src)
            {
                var t = tLeft.FirstOrDefault(x => x.Id == s.Id && s.Id != Guid.Empty);
                if (t != null) { tLeft.Remove(t); pairs.Add(new[] { s, t }); matchedBy.Add("id"); }
                else sLeft.Add(s);
            }
            var onlyS = new List<Entity>();
            if (!string.IsNullOrEmpty(pn))
            {
                foreach (var s in sLeft)
                {
                    var name = s.GetAttributeValue<string>(pn);
                    var cands = string.IsNullOrEmpty(name) ? new List<Entity>() : tLeft.Where(x => string.Equals(x.GetAttributeValue<string>(pn), name, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (cands.Count == 1) { tLeft.Remove(cands[0]); pairs.Add(new[] { s, cands[0] }); matchedBy.Add(pn); }
                    else onlyS.Add(s);
                }
            }
            else onlyS = sLeft;

            var colSet = cols == null || cols.Count == 0 ? null : new HashSet<string>(cols, StringComparer.OrdinalIgnoreCase);
            var diffs = new JArray();
            var identical = 0;
            for (var i = 0; i < pairs.Count; i++)
            {
                var s = pairs[i][0]; var t = pairs[i][1];
                var names = s.Attributes.Keys.Union(t.Attributes.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal);
                var fields = new JArray();
                foreach (var n in names)
                {
                    if (string.Equals(n, pk, StringComparison.OrdinalIgnoreCase)) continue;
                    if (colSet != null && !colSet.Contains(n)) continue;
                    if (ignoreSys && SystemFields.Contains(n)) continue;
                    var a = s.Contains(n) ? Norm(s[n]) : JValue.CreateNull();
                    var b = t.Contains(n) ? Norm(t[n]) : JValue.CreateNull();
                    if (!JToken.DeepEquals(a, b)) fields.Add(new JObject { ["attribute"] = n, ["source"] = a, ["target"] = b });
                }
                if (fields.Count == 0) { identical++; continue; }
                var d = new JObject { ["sourceId"] = s.Id.ToString(), ["targetId"] = t.Id.ToString(), ["matchedBy"] = matchedBy[i] };
                if (!string.IsNullOrEmpty(pn) && s.Contains(pn)) d["name"] = RecordJson.ValueToJson(s[pn]);
                d["differences"] = fields;
                diffs.Add(d);
            }

            Func<Entity, object> brief = e =>
            {
                var o = new JObject { ["id"] = e.Id.ToString() };
                if (!string.IsNullOrEmpty(pn) && e.Contains(pn)) o["name"] = RecordJson.ValueToJson(e[pn]);
                return o;
            };
            var res = new JObject
            {
                ["entity"] = entity,
                ["source"] = call.SourceInfo.Name,
                ["target"] = call.TargetInfo.Name,
                ["sourceCount"] = src.Count,
                ["targetCount"] = tgt.Count,
                ["matched"] = pairs.Count,
                ["identicalCount"] = identical,
                ["onlyInSource"] = new JArray(onlyS.Select(brief).ToArray()),
                ["onlyInTarget"] = new JArray(tLeft.Select(brief).ToArray()),
                ["differingRecords"] = diffs
            };
            if (src.Count >= max || tgt.Count >= max) res["note"] = "Each side is limited to " + max + " records; results may be partial.";
            return ToolResult.Ok(res);
        }

        private static List<Entity> RetrieveOne(ClientLease l, string entity, Guid id, ColumnSet cs)
        {
            try { return new List<Entity> { l.Client.Retrieve(entity, id, cs) }; }
            catch (System.ServiceModel.FaultException ex)
            {
                if ((ex.Message ?? "").IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0) return new List<Entity>();
                throw;
            }
        }

        private static string LimitFetch(string fetch, int max)
        {
            XDocument doc;
            try { doc = XDocument.Parse(fetch); }
            catch (Exception ex) { throw new ToolException("fetchXml is not valid XML: " + ex.Message); }
            var root = doc.Root;
            if (root == null || root.Name.LocalName != "fetch") throw new ToolException("fetchXml must have a <fetch> root element.");
            var agg = root.Attribute("aggregate");
            if (agg != null && string.Equals(agg.Value, "true", StringComparison.OrdinalIgnoreCase))
                throw new ToolException("compare_records compares individual records, so aggregate FetchXML is not supported (it could not be limited to maxRecords). " +
                    "Run the aggregate with fetchxml_query on each connection instead.");
            int top;
            var ta = root.Attribute("top");
            if (ta != null && int.TryParse(ta.Value, out top) && top <= max) return doc.ToString(SaveOptions.DisableFormatting);
            var ca = root.Attribute("count");
            if (ca != null && int.TryParse(ca.Value, out top) && top <= max) return doc.ToString(SaveOptions.DisableFormatting);
            if (ca != null) ca.Remove();
            if (root.Attribute("page") != null) root.Attribute("page").Remove();
            root.SetAttributeValue("top", max);
            return doc.ToString(SaveOptions.DisableFormatting);
        }
    }
}
