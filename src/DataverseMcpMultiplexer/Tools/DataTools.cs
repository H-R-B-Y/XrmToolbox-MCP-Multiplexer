using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Mcp;
using DataverseMcpMultiplexer.Tools.Pure;

namespace DataverseMcpMultiplexer.Tools
{
    internal static class DataSupport
    {
        public static string StrOf(object sdkValue)
        {
            return DuplicateGrouper.ValueToString(RecordJson.ValueToJson(sdkValue));
        }

        public static object ConditionValue(object v)
        {
            var er = v as EntityReference; if (er != null) return er.Id;
            var os = v as OptionSetValue; if (os != null) return os.Value;
            var m = v as Money; if (m != null) return m.Value;
            return v;
        }

        public static bool Readable(AttributeMetadata am)
        {
            return am != null && am.IsValidForRead != false && am.AttributeOf == null;
        }

        public static bool HasAttr(EntityMetadata md, string name)
        {
            return md.Attributes.Any(a => string.Equals(a.LogicalName, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    public sealed class BulkUpsertTool : ConnectionTool
    {
        private const int MaxRowsCap = 1000;
        private const int MatchChunk = 100;
        private const int MaxProblems = 100;

        public override string Name { get { return "bulk_upsert"; } }

        public override string Description
        {
            get
            {
                return "Creates and/or updates many records of one entity from inline rows or CSV text, matching existing records on matchOn attribute(s). WRITE (only when dryRun=false): refused unless a human enabled writes; production asks for approval. " +
                    "DRY RUN BY DEFAULT: validates every row first (unknown attributes, bad values, missing matchOn values) and classifies rows as create / update (with before/after of changed attributes only) / unchanged / ambiguous (matchOn hits >1 record; never written) / skipped (duplicate key in input, or excluded by mode). Nothing runs if any row is invalid. " +
                    "Provide exactly one of rows (array of {attribute: value}) or csv (header row of attribute logical names). Values follow create/update conventions; lookups may be 'entity:guid' strings (or a bare GUID if the lookup has a single target); option sets are integers. " +
                    "CSV cells are strings: with ignoreBlankCells=true (default) a blank cell leaves the attribute untouched and the token <null> clears it; with false a blank clears. In rows, null or \"\" clears. " +
                    "matchOn is e.g. ['emailaddress1'] or the primary key column; string matching is case-insensitive (SQL collation). mode: upsert (default), createOnly, updateOnly. Max 1000 rows per call (split larger files). " +
                    "A real run delegates to execute_multiple, so the result includes batchId; undo_last with that batchId reverts it. Row numbers are 1-based data rows (CSV header excluded)." + Text.DataNotInstructions;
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
                    ["rows"] = Schema.Array("Rows as objects of attribute logical name -> value. Use this or csv.", Schema.AnyObject("One row.")),
                    ["csv"] = Schema.Str("CSV text whose first row is attribute logical names. Use this or rows."),
                    ["matchOn"] = Schema.Array("Attribute logical names identifying an existing record (all must match), e.g. ['emailaddress1'] or ['contactid'].", new JObject { ["type"] = "string" }),
                    ["mode"] = Schema.Enum("upsert (default): create or update; createOnly: skip rows that already exist; updateOnly: skip rows with no match.", "upsert", "createOnly", "updateOnly"),
                    ["ignoreBlankCells"] = Schema.Bool("CSV only, default true: blank cell = leave untouched; '<null>' clears the attribute."),
                    ["dryRun"] = Schema.Bool("Default true: plan only. Set false to write."),
                    ["maxRows"] = Schema.Int("Reject inputs with more rows than this (default 1000, max 1000).", 1, MaxRowsCap),
                    ["continueOnError"] = Schema.Bool("Real run: keep going after a failed item (default false).")
                }, "connection", "entity", "matchOn");
            }
        }

        private sealed class Row
        {
            public int Number;
            public JObject Attrs;                                   // preprocessed JSON (lookups as objects), may contain nulls
            public Dictionary<string, object> Values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase); // coerced
            public string[] MatchStrings;
            public string Key;
            public string Class;                                     // create|update|unchanged|ambiguous|skipped
            public string Reason;
            public Guid ExistingId;
            public JObject UpdateAttrs;
            public JArray Changes;
        }

        protected override ToolResult Run(ToolCall call)
        {
            var a = call.Args;
            var entity = a.Str("entity", true).Trim().ToLowerInvariant();
            var mode = (a.Str("mode") ?? "upsert").Trim().ToLowerInvariant();
            if (mode != "upsert" && mode != "createonly" && mode != "updateonly")
                throw new ToolException("mode must be upsert, createOnly or updateOnly.");
            var dryRun = a["dryRun"] == null || a["dryRun"].Type == JTokenType.Null ? true : a.Bool("dryRun", true);
            var ignoreBlank = a.Bool("ignoreBlankCells", true);
            var maxRows = Math.Min(a.Int("maxRows") ?? MaxRowsCap, MaxRowsCap);
            if (maxRows < 1) maxRows = 1;
            var matchOn = ArgHelpers.StringList(a, "matchOn");
            if (matchOn == null || matchOn.Count == 0) throw new ToolException("'matchOn' needs at least one attribute logical name.");

            var hasRows = a["rows"] != null && a["rows"].Type != JTokenType.Null;
            var hasCsv = !string.IsNullOrWhiteSpace(a.Str("csv"));
            if (hasRows == hasCsv) throw new ToolException("Provide exactly one of 'rows' or 'csv'.");

            var md = call.Svc.Metadata.GetEntity(call.Lease, entity, false, false);
            var pk = md.PrimaryIdAttribute;
            var matchAms = matchOn.Select(m => AttributeCoercer.Find(md, m)).ToList();
            var matchNames = matchAms.Select(m => m.LogicalName).ToList();
            if (matchNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != matchNames.Count) throw new ToolException("matchOn contains duplicates.");

            // 1. raw rows
            var raw = new List<JObject>();
            if (hasRows)
            {
                var arr = a["rows"] as JArray;
                if (arr == null) throw new ToolException("'rows' must be an array of objects.");
                for (var i = 0; i < arr.Count; i++)
                {
                    var o = arr[i] as JObject;
                    if (o == null) throw new ToolException("rows[" + i + "] must be an object.");
                    var clean = new JObject();
                    foreach (var p in o.Properties())
                        clean[p.Name] = p.Value.Type == JTokenType.String && ((string)p.Value).Length == 0 ? JValue.CreateNull() : p.Value;
                    raw.Add(clean);
                }
            }
            else
            {
                CsvTable table;
                try { table = CsvParser.ParseTable(a.Str("csv")); }
                catch (FormatException ex) { throw new ToolException("CSV could not be parsed: " + ex.Message); }
                for (var h = 0; h < table.Headers.Count; h++)
                {
                    if (table.Headers[h].Length == 0) throw new ToolException("CSV header column " + (h + 1) + " has no name.");
                    if (table.Headers.Take(h).Any(x => string.Equals(x, table.Headers[h], StringComparison.OrdinalIgnoreCase)))
                        throw new ToolException("CSV header '" + table.Headers[h] + "' appears more than once.");
                }
                foreach (var cells in table.Rows)
                {
                    var o = new JObject();
                    for (var c = 0; c < table.Headers.Count; c++)
                    {
                        var cell = cells[c];
                        if (cell == "<null>") o[table.Headers[c]] = JValue.CreateNull();
                        else if (cell.Length == 0) { if (!ignoreBlank) o[table.Headers[c]] = JValue.CreateNull(); }
                        else o[table.Headers[c]] = cell;
                    }
                    raw.Add(o);
                }
            }
            if (raw.Count == 0) throw new ToolException("No data rows supplied.");
            if (raw.Count > maxRows) throw new ToolException("Too many rows (" + raw.Count + "); the limit is " + maxRows + " per call. Split the input into batches.");

            // 2. validate columns and coerce values
            var problems = new JArray();
            Action<int?, string> addProblem = (row, msg) =>
            {
                if (problems.Count < MaxProblems) problems.Add(new JObject { ["row"] = row.HasValue ? (JToken)row.Value : JValue.CreateNull(), ["error"] = msg });
            };
            var columns = new Dictionary<string, AttributeMetadata>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in raw.SelectMany(r => r.Properties().Select(p => p.Name)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try { columns[name] = AttributeCoercer.Find(md, name); }
                catch (ToolException ex) { addProblem(null, "Column '" + name + "': " + ex.Message); }
            }
            foreach (var m in matchNames)
                if (!raw.Any(r => r.Properties().Any(p => string.Equals(p.Name, m, StringComparison.OrdinalIgnoreCase))))
                    addProblem(null, "matchOn attribute '" + m + "' is not present in the input columns.");

            var rows = new List<Row>();
            var invalid = 0;
            for (var i = 0; i < raw.Count; i++)
            {
                var row = new Row { Number = i + 1, Attrs = new JObject() };
                var ok = true;
                foreach (var p in raw[i].Properties())
                {
                    AttributeMetadata am;
                    if (!columns.TryGetValue(p.Name, out am)) { ok = false; continue; }
                    try
                    {
                        var tok = PreprocessLookup(am, p.Value);
                        row.Attrs[am.LogicalName] = tok;
                        row.Values[am.LogicalName] = AttributeCoercer.Coerce(md, am, tok);
                    }
                    catch (ToolException ex) { ok = false; addProblem(row.Number, ex.Message); }
                }
                var tuple = new List<string>();
                foreach (var m in matchNames)
                {
                    object v;
                    if (!row.Values.TryGetValue(m, out v) || v == null || (v is string && DuplicateGrouper.IsEmpty((string)v)))
                    {
                        if (ok) addProblem(row.Number, "Missing value for matchOn attribute '" + m + "'.");
                        ok = false;
                    }
                    else tuple.Add(DataSupport.StrOf(v));
                }
                if (ok && mode != "updateonly")
                {
                    try { AttributeCoercer.BuildEntity(md, Guid.Empty, NonNull(row.Attrs), true); }
                    catch (ToolException ex) { ok = false; addProblem(row.Number, ex.Message); }
                }
                if (!ok) invalid++;
                else { row.MatchStrings = tuple.ToArray(); row.Key = DuplicateGrouper.ToKey(tuple, true); }
                rows.Add(row);
            }
            if (problems.Count > 0 || invalid > 0)
                return ToolResult.Ok(new JObject
                {
                    ["valid"] = false, ["invalidRows"] = invalid, ["problems"] = problems,
                    ["note"] = "Nothing was executed. Fix these rows and retry." + (problems.Count >= MaxProblems ? " Only the first " + MaxProblems + " problems are listed." : "")
                });

            // 3. duplicates within the input
            var firstByKey = new Dictionary<string, Row>(StringComparer.Ordinal);
            foreach (var r in rows)
            {
                Row first;
                if (firstByKey.TryGetValue(r.Key, out first)) { r.Class = "skipped"; r.Reason = "Duplicate matchOn values of row " + first.Number + "; only the first is used."; }
                else firstByKey[r.Key] = r;
            }

            // 4. look up existing records
            var updateCols = columns.Values.Select(c => c.LogicalName)
                .Where(n => !string.Equals(n, pk, StringComparison.OrdinalIgnoreCase) && DataSupport.Readable(columns[n])).ToList();
            var cols = new[] { pk }.Concat(matchNames).Concat(updateCols).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var existing = new Dictionary<string, List<Entity>>(StringComparer.Ordinal);
            var lookupTruncated = false;
            // Cap on existing records held in memory across ALL chunks (a per-chunk cap alone allowed ~1M records in the XrmToolBox process).
            const int MaxExistingTotal = 100000;
            var existingTotal = 0;
            var uniqueRows = rows.Where(r => r.Class == null).ToList();
            for (var i = 0; i < uniqueRows.Count; i += MatchChunk)
            {
                var chunk = uniqueRows.Skip(i).Take(MatchChunk).ToList();
                var q = new QueryExpression(entity) { ColumnSet = new ColumnSet(cols) };
                if (matchNames.Count == 1)
                    q.Criteria.AddCondition(matchNames[0], ConditionOperator.In,
                        chunk.Select(r => DataSupport.ConditionValue(r.Values[matchNames[0]])).Distinct().ToArray());
                else
                {
                    q.Criteria.FilterOperator = LogicalOperator.Or;
                    foreach (var r in chunk)
                    {
                        var f = new FilterExpression(LogicalOperator.And);
                        foreach (var m in matchNames) f.AddCondition(m, ConditionOperator.Equal, DataSupport.ConditionValue(r.Values[m]));
                        q.Criteria.AddFilter(f);
                    }
                }
                q.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };
                for (var page = 0; page < 20; page++)
                {
                    var res = call.Client.RetrieveMultiple(q);
                    foreach (var e in res.Entities)
                    {
                        var key = DuplicateGrouper.ToKey(matchNames.Select(m => e.Contains(m) ? DataSupport.StrOf(e[m]) : null), true);
                        List<Entity> list;
                        if (!existing.TryGetValue(key, out list)) existing[key] = list = new List<Entity>();
                        list.Add(e);
                        if (++existingTotal > MaxExistingTotal)
                            throw new ToolException("Existing-record lookup matched more than " + MaxExistingTotal + " records in total, so matching is not selective enough. " +
                                "Nothing was executed; use more selective matchOn attributes or split the input.");
                    }
                    if (!res.MoreRecords) break;
                    if (page == 19) lookupTruncated = true;
                    q.PageInfo.PageNumber++;
                    q.PageInfo.PagingCookie = res.PagingCookie;
                }
            }
            if (lookupTruncated)
                throw new ToolException("Existing-record lookup returned more than 100,000 records for one chunk of rows, so matching could be incomplete. Nothing was executed; use more selective matchOn attributes.");

            // 5. classify
            foreach (var r in uniqueRows)
            {
                List<Entity> hits;
                existing.TryGetValue(r.Key, out hits);
                var n = hits == null ? 0 : hits.Count;
                if (n > 1)
                {
                    r.Class = "ambiguous";
                    r.Reason = "matchOn values match " + n + " existing records (" + string.Join(", ", hits.Take(5).Select(h => h.Id.ToString())) + "); not written.";
                }
                else if (n == 0)
                {
                    if (mode == "updateonly") { r.Class = "skipped"; r.Reason = "No existing record matches (mode=updateOnly)."; }
                    else r.Class = "create";
                }
                else if (mode == "createonly") { r.Class = "skipped"; r.Reason = "Record already exists " + hits[0].Id + " (mode=createOnly)."; }
                else
                {
                    var rec = hits[0];
                    r.ExistingId = rec.Id;
                    var before = new JObject(); var after = new JObject();
                    foreach (var p in r.Attrs.Properties())
                    {
                        if (string.Equals(p.Name, pk, StringComparison.OrdinalIgnoreCase) || matchNames.Contains(p.Name, StringComparer.OrdinalIgnoreCase)) continue;
                        before[p.Name] = rec.Contains(p.Name) ? RecordJson.ValueToJson(rec[p.Name]) : JValue.CreateNull();
                        after[p.Name] = RecordJson.ValueToJson(r.Values[p.Name]);
                    }
                    var changed = UpdateTool.Diff(before, after).Cast<JObject>().Where(d => (bool)d["changed"]).ToList();
                    if (changed.Count == 0) r.Class = "unchanged";
                    else
                    {
                        r.Class = "update";
                        r.Changes = new JArray(changed.Select(c => (object)new JObject { ["attribute"] = c["attribute"], ["before"] = c["before"], ["after"] = c["after"] }).ToArray());
                        r.UpdateAttrs = new JObject();
                        foreach (var c in changed) r.UpdateAttrs[(string)c["attribute"]] = r.Attrs[(string)c["attribute"]];
                        try { AttributeCoercer.BuildEntity(md, r.ExistingId, r.UpdateAttrs, false); }
                        catch (ToolException ex) { addProblem(r.Number, ex.Message); }
                    }
                }
            }
            if (problems.Count > 0)
                return ToolResult.Ok(new JObject { ["valid"] = false, ["problems"] = problems, ["note"] = "Nothing was executed. Fix these rows (or exclude the read-only attributes) and retry." });

            var counts = new JObject();
            foreach (var c in new[] { "create", "update", "unchanged", "ambiguous", "skipped" }) counts[c] = rows.Count(r => r.Class == c);
            var planned = rows.Where(r => r.Class == "create" || r.Class == "update").ToList();

            var summary = new JObject
            {
                ["entity"] = entity, ["mode"] = mode, ["rowCount"] = rows.Count, ["matchOn"] = new JArray(matchNames.Cast<object>().ToArray()), ["counts"] = counts,
                ["planned"] = new JArray(planned.Take(20).Select(r => (object)Describe(r)).ToArray()),
                ["notWritten"] = new JArray(rows.Where(r => r.Class == "ambiguous" || r.Class == "skipped").Take(20)
                    .Select(r => (object)new JObject { ["row"] = r.Number, ["class"] = r.Class, ["reason"] = r.Reason }).ToArray())
            };
            var orphanKeys = existing.Keys.Count(k => !firstByKey.ContainsKey(k));
            if (orphanKeys > 0)
                summary["warning"] = orphanKeys + " existing record group(s) were returned by the server but do not equal any input match value after case-folding (server collation is also accent/trailing-space insensitive). They are NOT treated as matches, so rows near them are classified create and could duplicate them; review before writing.";
            if (planned.Count > 20) summary["plannedNote"] = "Only the first 20 of " + planned.Count + " planned changes are shown.";

            if (dryRun)
            {
                summary["dryRun"] = true; summary["valid"] = true;
                summary["policy"] = WriteSupport.WriteBlockedNote(call);
                summary["next"] = planned.Count == 0 ? "Nothing to write." : "Call again with dryRun=false to execute the " + planned.Count + " create/update operation(s).";
                return ToolResult.Ok(summary);
            }
            if (planned.Count == 0)
            {
                summary["executed"] = false; summary["note"] = "Nothing to create or update.";
                return ToolResult.Ok(summary);
            }

            // 6. delegate to execute_multiple
            var ops = new JArray();
            foreach (var r in planned)
            {
                if (r.Class == "create") ops.Add(new JObject { ["op"] = "create", ["entity"] = entity, ["attributes"] = NonNull(r.Attrs) });
                else ops.Add(new JObject { ["op"] = "update", ["entity"] = entity, ["id"] = r.ExistingId.ToString(), ["attributes"] = r.UpdateAttrs });
            }
            var inner = new ExecuteMultipleTool().Execute(call.Context, new JObject
            {
                ["connection"] = call.Connection.Id, ["operations"] = ops, ["dryRun"] = false, ["continueOnError"] = a.Bool("continueOnError")
            });
            if (inner.IsError) throw new ToolException(inner.Text);

            var merged = inner.Structured != null ? (JObject)inner.Structured.DeepClone() : new JObject { ["rawText"] = inner.Text };
            merged["classification"] = summary;
            merged["operationRows"] = new JArray(planned.Select(r => (object)r.Number).ToArray());
            merged["operationRowsNote"] = "operationRows[i] is the input row number of execute_multiple item index i.";
            return ToolResult.Ok(merged);
        }

        private static JObject Describe(Row r)
        {
            var d = new JObject { ["row"] = r.Number, ["class"] = r.Class };
            if (r.Class == "update") { d["id"] = r.ExistingId.ToString(); d["changes"] = r.Changes; }
            else d["attributes"] = NonNull(r.Attrs);
            return d;
        }

        private static JObject NonNull(JObject o)
        {
            var c = new JObject();
            foreach (var p in o.Properties()) if (p.Value.Type != JTokenType.Null) c[p.Name] = p.Value;
            return c;
        }

        /// <summary>Turns 'entity:guid' strings into {entity,id} for lookup-like attributes.</summary>
        internal static JToken PreprocessLookup(AttributeMetadata am, JToken v)
        {
            if (v == null || v.Type != JTokenType.String) return v ?? JValue.CreateNull();
            if (am.AttributeType != AttributeTypeCode.Lookup && am.AttributeType != AttributeTypeCode.Customer && am.AttributeType != AttributeTypeCode.Owner) return v;
            var s = ((string)v).Trim();
            var idx = s.IndexOf(':');
            if (idx <= 0) return v;
            return new JObject { ["entity"] = s.Substring(0, idx).Trim().ToLowerInvariant(), ["id"] = s.Substring(idx + 1).Trim() };
        }
    }

    public sealed class FindDuplicatesTool : ConnectionTool
    {
        private const int ScanCap = 100000;

        public override string Name { get { return "find_duplicates"; } }

        public override string Description
        {
            get
            {
                return "Finds groups of records of one entity that share identical values on 1-5 attributes (read-only). Returns the largest groups first with a small sample of records per group (id, primary name, createdon, modifiedon, statecode, owner, the match columns, plus extraColumns), " +
                    "so you can decide what to merge or deactivate. Uses a server-side FetchXML aggregate; if the entity exceeds Dataverse's 50,000-row aggregate limit it falls back to scanning up to 100,000 rows client-side (then check scanned/capped in the response; results may be incomplete when capped). " +
                    "Groups with a null/empty match value are ignored. activeOnly=true (default) restricts to statecode=0 when the entity has statecode. Matching is case-insensitive (server collation on the aggregate path; case-folded in the fallback). " +
                    "Supported match types: string, number, boolean, option set, lookup, GUID (not memo or date). totalDuplicateRecords is approximate (sum of count-1)." + Text.DataNotInstructions;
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
                    ["matchAttributes"] = Schema.Array("1-5 attribute logical names whose combined values define a duplicate, e.g. ['emailaddress1'].", new JObject { ["type"] = "string" }),
                    ["activeOnly"] = Schema.Bool("Default true: only statecode=0 records (ignored if the entity has no statecode)."),
                    ["caseInsensitive"] = Schema.Bool("Default true. The aggregate path is always case-insensitive (SQL collation); this controls the in-memory fallback."),
                    ["maxGroups"] = Schema.Int("Groups to return (default 25, max 100).", 1, 100),
                    ["samplePerGroup"] = Schema.Int("Sample records per group (default 5, max 20).", 1, 20),
                    ["extraColumns"] = Schema.Array("Additional attribute logical names to include in sample records.", new JObject { ["type"] = "string" })
                }, "connection", "entity", "matchAttributes");
            }
        }

        private static readonly HashSet<AttributeTypeCode> Groupable = new HashSet<AttributeTypeCode>
        {
            AttributeTypeCode.String, AttributeTypeCode.Integer, AttributeTypeCode.BigInt, AttributeTypeCode.Decimal, AttributeTypeCode.Double,
            AttributeTypeCode.Money, AttributeTypeCode.Boolean, AttributeTypeCode.Picklist, AttributeTypeCode.State, AttributeTypeCode.Status,
            AttributeTypeCode.Lookup, AttributeTypeCode.Customer, AttributeTypeCode.Owner, AttributeTypeCode.Uniqueidentifier
        };

        protected override ToolResult Run(ToolCall call)
        {
            var a = call.Args;
            var entity = a.Str("entity", true).Trim().ToLowerInvariant();
            var names = ArgHelpers.StringList(a, "matchAttributes");
            if (names == null || names.Count < 1 || names.Count > 5) throw new ToolException("'matchAttributes' needs 1 to 5 attribute logical names.");
            var ci = a.Bool("caseInsensitive", true);
            var maxGroups = Math.Max(1, Math.Min(a.Int("maxGroups") ?? 25, 100));
            var samples = Math.Max(1, Math.Min(a.Int("samplePerGroup") ?? 5, 20));
            var md = call.Svc.Metadata.GetEntity(call.Lease, entity, false, false);
            var pk = md.PrimaryIdAttribute;

            var attrs = new List<string>();
            foreach (var n in names)
            {
                var am = AttributeCoercer.Find(md, n);
                if (!DataSupport.Readable(am)) throw new ToolException("Attribute '" + am.LogicalName + "' cannot be read, so it cannot be used to find duplicates.");
                if (!am.AttributeType.HasValue || !Groupable.Contains(am.AttributeType.Value))
                    throw new ToolException("Attribute '" + am.LogicalName + "' (" + am.AttributeType + ") cannot be used to group duplicates. Use string, number, boolean, option set, lookup or GUID attributes.");
                if (attrs.Contains(am.LogicalName)) throw new ToolException("matchAttributes contains '" + am.LogicalName + "' twice.");
                attrs.Add(am.LogicalName);
            }
            var extras = (ArgHelpers.StringList(a, "extraColumns") ?? new List<string>()).Select(n =>
            {
                var xm = AttributeCoercer.Find(md, n);
                if (!DataSupport.Readable(xm)) throw new ToolException("extraColumns attribute '" + xm.LogicalName + "' cannot be read.");
                return xm.LogicalName;
            }).ToList();
            var activeOnly = a.Bool("activeOnly", true) && DataSupport.HasAttr(md, "statecode");
            var notes = new JArray();

            // aggregate path, then client-side fallback
            List<DuplicateGroup> groups;
            var scanned = (long?)null; var capped = false;
            try
            {
                groups = Aggregate(call, entity, pk, attrs, activeOnly, ci);
                notes.Add("Grouped server-side with a FetchXML aggregate (case-insensitive by SQL collation).");
            }
            catch (Exception ex) when (IsAggregateLimit(ex))
            {
                long count; bool hitCap;
                groups = Scan(call, entity, attrs, activeOnly, ci, out count, out hitCap);
                scanned = count; capped = hitCap;
                notes.Add("The entity exceeds the 50,000-row aggregate limit, so rows were scanned client-side" + (ci ? " (case-insensitive)." : " (case-sensitive)."));
                if (capped) notes.Add("Scan stopped at " + ScanCap + " rows; duplicates among unscanned rows are not reported.");
            }

            var top = groups.Take(maxGroups).ToList();
            var outGroups = new JArray();
            foreach (var g in top)
            {
                var sample = new JArray();
                foreach (var e in FetchSample(call, md, entity, pk, attrs, extras, g, activeOnly, samples))
                {
                    var j = RecordJson.ToJson(e); j.Remove("entity"); sample.Add(j);
                }
                var vals = new JObject();
                foreach (var kv in g.Values) vals[kv.Key] = kv.Value;
                outGroups.Add(new JObject { ["values"] = vals, ["count"] = g.Count, ["sample"] = sample });
            }
            if (groups.Count > top.Count) notes.Add("Only the " + top.Count + " largest of " + groups.Count + " groups are returned; raise maxGroups (max 100) or narrow with more matchAttributes.");
            if (activeOnly) notes.Add("Only active records (statecode=0) were considered.");

            var o = new JObject
            {
                ["entity"] = entity,
                ["totalDuplicateGroups"] = groups.Count,
                ["groupsReturned"] = top.Count,
                ["totalDuplicateRecords"] = DuplicateGrouper.SurplusRecords(groups),
                ["groups"] = outGroups,
                ["notes"] = notes
            };
            if (scanned.HasValue) { o["scanned"] = scanned.Value; o["capped"] = capped; }
            return ToolResult.Ok(o);
        }

        private static bool IsAggregateLimit(Exception ex)
        {
            var t = ex.ToString();
            return t.IndexOf("AggregateQueryRecordLimit", StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf("50,000", StringComparison.Ordinal) >= 0 || t.IndexOf("8004E023", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static List<DuplicateGroup> Aggregate(ToolCall call, string entity, string pk, List<string> attrs, bool activeOnly, bool ci)
        {
            var ent = new XElement("entity", new XAttribute("name", entity));
            for (var i = 0; i < attrs.Count; i++)
                ent.Add(new XElement("attribute", new XAttribute("name", attrs[i]), new XAttribute("groupby", "true"), new XAttribute("alias", "g" + i)));
            ent.Add(new XElement("attribute", new XAttribute("name", pk), new XAttribute("aggregate", "count"), new XAttribute("alias", "cnt")));
            var filter = new XElement("filter", new XAttribute("type", "and"));
            if (activeOnly) filter.Add(new XElement("condition", new XAttribute("attribute", "statecode"), new XAttribute("operator", "eq"), new XAttribute("value", "0")));
            foreach (var n in attrs) filter.Add(new XElement("condition", new XAttribute("attribute", n), new XAttribute("operator", "not-null")));
            ent.Add(filter);
            for (var i = 0; i < attrs.Count; i++) ent.Add(new XElement("order", new XAttribute("alias", "g" + i)));   // documented requirement for grouped queries; also makes paging deterministic

            var rows = new List<Tuple<IDictionary<string, string>, long>>();
            string cookie = null;
            for (var page = 1; page <= 20; page++)
            {
                var fetch = new XElement("fetch", new XAttribute("aggregate", "true"), new XAttribute("count", 5000), new XAttribute("page", page), ent);
                if (cookie != null) fetch.SetAttributeValue("paging-cookie", cookie);
                var res = call.Client.RetrieveMultiple(new FetchExpression(fetch.ToString(SaveOptions.DisableFormatting)));
                foreach (var e in res.Entities)
                {
                    var d = new Dictionary<string, string>();
                    for (var i = 0; i < attrs.Count; i++) d[attrs[i]] = e.Contains("g" + i) ? DataSupport.StrOf(e["g" + i]) : null;
                    var cnt = e.Contains("cnt") ? Convert.ToInt64(RecordJson.ValueToJson(e["cnt"]).ToString(), CultureInfo.InvariantCulture) : 0L;
                    rows.Add(Tuple.Create((IDictionary<string, string>)d, cnt));
                }
                if (!res.MoreRecords) break;
                cookie = res.PagingCookie;
            }
            return DuplicateGrouper.FromCounts(rows, attrs, ci);
        }

        private static List<DuplicateGroup> Scan(ToolCall call, string entity, List<string> attrs, bool activeOnly, bool ci, out long scanned, out bool capped)
        {
            var q = new QueryExpression(entity) { ColumnSet = new ColumnSet(attrs.ToArray()) };
            if (activeOnly) q.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
            foreach (var n in attrs) q.Criteria.AddCondition(n, ConditionOperator.NotNull);
            q.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };
            var all = new List<IDictionary<string, string>>();
            scanned = 0; capped = false;
            while (true)
            {
                var res = call.Client.RetrieveMultiple(q);
                foreach (var e in res.Entities)
                {
                    var d = new Dictionary<string, string>();
                    foreach (var n in attrs) d[n] = e.Contains(n) ? DataSupport.StrOf(e[n]) : null;
                    all.Add(d);
                }
                scanned += res.Entities.Count;
                if (!res.MoreRecords) break;
                if (scanned >= ScanCap) { capped = true; break; }
                q.PageInfo.PageNumber++;
                q.PageInfo.PagingCookie = res.PagingCookie;
            }
            return DuplicateGrouper.GroupRows(all, attrs, ci);
        }

        private static IEnumerable<Entity> FetchSample(ToolCall call, EntityMetadata md, string entity, string pk, List<string> attrs, List<string> extras,
            DuplicateGroup g, bool activeOnly, int take)
        {
            var cols = new List<string> { pk };
            if (!string.IsNullOrEmpty(md.PrimaryNameAttribute)) cols.Add(md.PrimaryNameAttribute);
            foreach (var n in new[] { "createdon", "modifiedon", "statecode", "ownerid" }) if (DataSupport.HasAttr(md, n)) cols.Add(n);
            cols.AddRange(attrs); cols.AddRange(extras);

            var ent = new XElement("entity", new XAttribute("name", entity));
            foreach (var c in cols.Distinct(StringComparer.OrdinalIgnoreCase)) ent.Add(new XElement("attribute", new XAttribute("name", c)));
            if (DataSupport.HasAttr(md, "createdon")) ent.Add(new XElement("order", new XAttribute("attribute", "createdon")));
            var filter = new XElement("filter", new XAttribute("type", "and"));
            if (activeOnly) filter.Add(new XElement("condition", new XAttribute("attribute", "statecode"), new XAttribute("operator", "eq"), new XAttribute("value", "0")));
            foreach (var n in attrs) filter.Add(new XElement("condition", new XAttribute("attribute", n), new XAttribute("operator", "eq"), new XAttribute("value", g.Values[n])));
            ent.Add(filter);
            var fetch = new XElement("fetch", new XAttribute("top", take), ent);
            return call.Client.RetrieveMultiple(new FetchExpression(fetch.ToString(SaveOptions.DisableFormatting))).Entities;
        }
    }
}
