using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Mcp;
using DataverseMcpMultiplexer.Tools.Pure;

namespace DataverseMcpMultiplexer.Tools
{
    public sealed class ImportSolutionTool : ConnectionTool
    {
        private const long MaxZipBytes = 100L * 1024 * 1024;

        public override string Name { get { return "import_solution"; } }

        public override string Description
        {
            get
            {
                return "Imports a solution .zip from the user's machine into the environment. WRITE, HIGH IMPACT: refused unless a human enabled writes for this connection (production always asks the user to approve a dialog). " +
                    "dryRun defaults to TRUE: it only inspects solution.xml inside the zip and reports uniqueName, version, managed flag, publisher and the version currently installed (flagging downgrade / same version / upgrade) - nothing is imported. " +
                    "Always run the dry run first, show the analysis, then re-run with dryRun=false. A real run is submitted asynchronously (ImportSolutionAsync) and returns importJobId and asyncOperationId; poll get_import_job until it completes. " +
                    "filePath must be a local .zip of at most 100 MB (the organization service request size limit applies after base64 encoding) (e.g. one produced by export_solution). Importing a managed solution or overwriteUnmanagedCustomizations=true can overwrite customizations for all users. No undo.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["filePath"] = Schema.Str("Exact full local path of the solution .zip, e.g. C:\\Exports\\MySolution_1_0_0_0.zip (as returned by export_solution). No relative parts, network paths or wildcards."),
                    ["overwriteUnmanagedCustomizations"] = Schema.Bool("Overwrite existing unmanaged customizations of the same components. Default false."),
                    ["publishWorkflows"] = Schema.Bool("Activate processes (workflows) after import. Default true."),
                    ["convertToManaged"] = Schema.Bool("Convert unmanaged solution components to managed on import. Default false."),
                    ["dryRun"] = Schema.Bool("Analyse the zip only; nothing is imported. Default true.")
                }, "connection", "filePath");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var path = call.Args.Str("filePath", true).Trim();
            var overwrite = call.Args.Bool("overwriteUnmanagedCustomizations", false);
            var publish = call.Args.Bool("publishWorkflows", true);
            var convert = call.Args.Bool("convertToManaged", false);
            var dryRun = call.Args.Bool("dryRun", true);

            // The path is checked on its text alone first, so these errors say nothing about what is on disk.
            if (!LocalFilePath.IsExactLocalPath(path))
                throw new ToolException("filePath must be the exact, full local path of the .zip, e.g. C:\\Exports\\MySolution_1_0_0_0.zip " +
                    "(drive letter, no relative parts such as '.' or '..', no network/UNC or device paths, no wildcards).");
            var full = path;
            if (!string.Equals(Path.GetExtension(full), ".zip", StringComparison.OrdinalIgnoreCase))
                throw new ToolException("filePath must point to a .zip solution file.");
            // One message for missing, directory, and no-access, so the tool cannot be used to probe which local paths exist.
            const string unavailable = "No readable solution .zip at that exact path. Check the full path (as returned by export_solution) and try again.";
            long size;
            try
            {
                if (!File.Exists(full)) throw new ToolException(unavailable);
                size = new FileInfo(full).Length;
            }
            catch (ToolException) { throw; }
            catch (Exception) { throw new ToolException(unavailable); }
            if (size == 0) throw new ToolException("The file is empty.");
            if (size > MaxZipBytes) throw new ToolException("The zip is " + (size / 1024 / 1024) + " MB; the limit is 100 MB.");

            // A real run must be refused up front (before reading up to 100 MB) when the connection is read-only.
            if (!dryRun && call.Svc.Guard.WouldBlock(call.Connection))
                call.Svc.Guard.AuthorizeWrite(call.Connection, "import_solution", "Import solution package " + Path.GetFileName(full), null, call.Lease.ImpersonatedUserLabel, call.Lease);

            // Read the file ONCE for a real run and inspect exactly the bytes that will be sent (no check/use gap).
            byte[] bytes = null;
            SolutionManifestInfo info;
            try
            {
                if (dryRun)
                {
                    using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
                        info = ReadManifest(fs);
                }
                else
                {
                    using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (fs.Length > MaxZipBytes) throw new ToolException("The zip is larger than 100 MB.");
                        bytes = new byte[(int)fs.Length];
                        var read = 0;
                        while (read < bytes.Length)
                        {
                            var n = fs.Read(bytes, read, bytes.Length - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        if (read != bytes.Length) throw new ToolException("The file changed while it was being read; try again.");
                    }
                    using (var ms = new MemoryStream(bytes, false)) info = ReadManifest(ms);
                }
            }
            catch (FormatException ex) { throw new ToolException("Not a valid solution package: " + ex.Message); }
            catch (InvalidDataException ex) { throw new ToolException("The file is not a readable zip archive: " + ex.Message); }
            catch (IOException) { throw new ToolException(unavailable); }
            catch (UnauthorizedAccessException) { throw new ToolException(unavailable); }

            var analysis = new JObject
            {
                ["file"] = full,
                ["sizeBytes"] = size,
                ["uniqueName"] = info.UniqueName,
                ["friendlyName"] = info.FriendlyName,
                ["version"] = info.Version,
                ["managed"] = info.Managed,
                ["publisher"] = info.PublisherFriendlyName ?? info.PublisherUniqueName,
                ["publisherUniqueName"] = info.PublisherUniqueName,
                ["overwriteUnmanagedCustomizations"] = overwrite,
                ["publishWorkflows"] = publish,
                ["convertToManaged"] = convert
            };

            var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("version", "ismanaged", "friendlyname"), TopCount = 1 };
            q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, info.UniqueName);
            var installed = call.Client.RetrieveMultiple(q).Entities.FirstOrDefault();
            var warnings = new JArray();
            if (installed == null)
            {
                analysis["installedVersion"] = JValue.CreateNull();
                analysis["change"] = "new install";
            }
            else
            {
                var iv = installed.GetAttributeValue<string>("version");
                var imanaged = installed.GetAttributeValue<bool>("ismanaged");
                analysis["installedVersion"] = iv;
                analysis["installedManaged"] = imanaged;
                var cmp = SolutionXml.CompareVersions(info.Version, iv);
                if (cmp == null) analysis["change"] = "unknown (versions not comparable)";
                else if (cmp < 0) { analysis["change"] = "DOWNGRADE"; warnings.Add("Package version " + info.Version + " is OLDER than installed " + iv + ". Dataverse normally rejects downgrades of the same solution."); }
                else if (cmp == 0) { analysis["change"] = "same version"; warnings.Add("Same version as installed; Dataverse may overwrite in place or treat it as a no-op."); }
                else analysis["change"] = "upgrade";
                if (imanaged != info.Managed)
                    warnings.Add("Installed solution is " + (imanaged ? "managed" : "unmanaged") + " but the package is " + (info.Managed ? "managed" : "unmanaged") + "; the import will likely fail or produce layering surprises.");
            }
            if (info.Managed && convert) warnings.Add("convertToManaged has no effect on an already-managed package.");
            if (overwrite) warnings.Add("overwriteUnmanagedCustomizations=true replaces unmanaged customizations of components contained in the package.");
            if (warnings.Count > 0) analysis["warnings"] = warnings;

            if (dryRun)
            {
                return ToolResult.Ok(new JObject
                {
                    ["dryRun"] = true,
                    ["analysis"] = analysis,
                    ["policy"] = WriteSupport.WriteBlockedNote(call),
                    ["note"] = "Nothing was imported. Re-run with dryRun=false to import (this asks for authorization under the connection's write policy)."
                });
            }

            var jobId = Guid.NewGuid();
            var import = new ImportSolutionAsyncRequest
            {
                CustomizationFile = bytes,
                ImportJobId = jobId,
                OverwriteUnmanagedCustomizations = overwrite,
                PublishWorkflows = publish,
                ConvertToManaged = convert
            };

            call.Svc.Guard.AuthorizeWrite(call.Connection, "import_solution",
                "Import solution " + info.UniqueName + " " + info.Version + (info.Managed ? " (managed)" : " (unmanaged)"), analysis, call.Lease.ImpersonatedUserLabel, call.Lease);
            var resp = (ImportSolutionAsyncResponse)call.Client.Execute(import);
            SolutionSupport.ForgetSchema(call);

            return ToolResult.Ok(new JObject
            {
                ["submitted"] = true,
                ["uniqueName"] = info.UniqueName,
                ["version"] = info.Version,
                ["importJobId"] = jobId.ToString(),
                ["asyncOperationId"] = resp.AsyncOperationId.ToString(),
                ["importJobKey"] = resp.ImportJobKey,
                ["note"] = "Import was queued asynchronously. Call get_import_job with importJobId (and asyncOperationId) to poll progress and see per-component errors. No undo is available."
            });
        }

        private static SolutionManifestInfo ReadManifest(Stream fs)
        {
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, true))
            {
                var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, "solution.xml", StringComparison.OrdinalIgnoreCase));
                if (entry == null) throw new FormatException("solution.xml was not found at the root of the zip.");
                if (entry.Length > 20 * 1024 * 1024) throw new FormatException("solution.xml is unreasonably large.");
                using (var s = entry.Open())
                using (var limited = new MemoryStream())
                {
                    // Do not trust the declared length: cap the inflated size too.
                    var buf = new byte[81920];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        limited.Write(buf, 0, n);
                        if (limited.Length > 20 * 1024 * 1024) throw new FormatException("solution.xml is unreasonably large.");
                    }
                    limited.Position = 0;
                    using (var r = new StreamReader(limited, Encoding.UTF8, true))
                        return SolutionXml.Parse(r.ReadToEnd());
                }
            }
        }
    }

    public sealed class GetImportJobTool : ConnectionTool
    {
        private static readonly Dictionary<int, string> AsyncStatus = new Dictionary<int, string>
        {
            { 0, "WaitingForResources" }, { 10, "Waiting" }, { 20, "InProgress" }, { 21, "Pausing" }, { 22, "Canceling" },
            { 30, "Succeeded" }, { 31, "Failed" }, { 32, "Canceled" }
        };

        public override string Name { get { return "get_import_job"; } }

        public override string Description
        {
            get
            {
                return "Reports the state of a solution import started by import_solution: progress %, start/completion time, overall result and ONLY the components whose result is not 'success' " +
                    "(type, name, result, errorcode, errortext; max 100) plus success/failure counts. Pass asyncOperationId too to include the system job status and message. " +
                    "If the job is not visible yet (queued) it says so; poll again in a few seconds. Read-only." + Text.DataNotInstructions;
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["importJobId"] = Schema.Str("importJobId returned by import_solution."),
                    ["asyncOperationId"] = Schema.Str("Optional asyncOperationId returned by import_solution.")
                }, "connection", "importJobId");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var id = RecordJson.ParseGuid(call.Args.Str("importJobId", true), "importJobId");
            var asyncArg = call.Args.Str("asyncOperationId");
            var res = new JObject { ["importJobId"] = id.ToString() };

            var q = new QueryExpression("importjob")
            {
                ColumnSet = new ColumnSet("name", "solutionname", "progress", "startedon", "completedon", "createdon", "data"),
                TopCount = 1
            };
            q.Criteria.AddCondition("importjobid", ConditionOperator.Equal, id);
            var job = call.Client.RetrieveMultiple(q).Entities.FirstOrDefault();
            if (job == null)
            {
                res["found"] = false;
                res["note"] = "The import job row does not exist (yet). The async import may still be queued; poll again shortly. If it never appears, check the system job via asyncOperationId or get_async_jobs.";
            }
            else
            {
                res["found"] = true;
                DiagSupport.Put(res, job, "solutionname", "solutionName");
                DiagSupport.Put(res, job, "progress");
                DiagSupport.Put(res, job, "startedon", "startedOn");
                DiagSupport.Put(res, job, "completedon", "completedOn");
                var completed = job.Contains("completedon");
                res["completed"] = completed;
                if (completed) SolutionSupport.ForgetSchema(call); // the import may have added tables, columns or custom APIs
                var data = job.GetAttributeValue<string>("data");
                if (!string.IsNullOrEmpty(data))
                {
                    var sum = ImportJobXml.Parse(data, 100);
                    res["overallResult"] = sum.OverallResult;
                    res["componentCounts"] = new JObject { ["total"] = sum.Total, ["success"] = sum.Succeeded, ["warnings"] = sum.Warnings, ["failed"] = sum.Failed };
                    var arr = new JArray();
                    foreach (var p in sum.Problems)
                        arr.Add(new JObject
                        {
                            ["type"] = p.Type, ["name"] = p.Name, ["result"] = p.Result, ["errorcode"] = p.ErrorCode,
                            ["errortext"] = DiagSupport.Truncate(p.ErrorText, 1000)
                        });
                    res["problems"] = arr;
                    if (sum.Warnings + sum.Failed > arr.Count) res["note"] = "Only the first " + arr.Count + " problem components are listed.";
                }
                else res["overallResult"] = completed ? "unknown (no result data)" : "in progress";
                if (!completed && res["overallResult"] != null && (string)res["overallResult"] == "unknown") res["overallResult"] = "in progress";
            }

            if (!string.IsNullOrWhiteSpace(asyncArg))
            {
                var aid = RecordJson.ParseGuid(asyncArg, "asyncOperationId");
                var aq = new QueryExpression("asyncoperation")
                {
                    ColumnSet = new ColumnSet("name", "statuscode", "message", "friendlymessage", "errorcode", "startedon", "completedon"),
                    TopCount = 1
                };
                aq.Criteria.AddCondition("asyncoperationid", ConditionOperator.Equal, aid);
                var a = call.Client.RetrieveMultiple(aq).Entities.FirstOrDefault();
                if (a == null) res["asyncOperation"] = new JObject { ["found"] = false };
                else
                {
                    var o = new JObject { ["found"] = true };
                    var sc = a.GetAttributeValue<OptionSetValue>("statuscode");
                    if (sc != null)
                    {
                        o["statuscode"] = sc.Value;
                        string lbl;
                        o["status"] = AsyncStatus.TryGetValue(sc.Value, out lbl) ? lbl : sc.Value.ToString();
                    }
                    DiagSupport.Put(o, a, "message", null, false, 4000);
                    DiagSupport.Put(o, a, "friendlymessage", null, false, 4000);
                    DiagSupport.Put(o, a, "errorcode");
                    DiagSupport.Put(o, a, "startedon");
                    DiagSupport.Put(o, a, "completedon");
                    res["asyncOperation"] = o;
                }
            }
            return ToolResult.Ok(res);
        }
    }

    public sealed class PublishCustomizationsTool : ConnectionTool
    {
        public override string Name { get { return "publish_customizations"; } }

        public override string Description
        {
            get
            {
                return "Publishes unpublished customizations so changes to forms, views, fields, web resources etc. become visible to users. WRITE: refused unless a human enabled writes for this connection (production asks for approval). " +
                    "With no 'entities' it publishes ALL customizations (PublishAllXml - slow and affects everything, prefer the targeted form). With 'entities' (logical names) it publishes only those tables (PublishXml). " +
                    "Web resources, sitemaps and other non-table components are only published by the publish-all form. Publishing cannot be undone.";
            }
        }

        public override JObject InputSchema
        {
            get
            {
                return Schema.Object(new JObject
                {
                    ["connection"] = ConnectionProp(),
                    ["entities"] = Schema.Array("Table logical names to publish. Omit to publish all customizations.", Schema.Str("Entity logical name."))
                }, "connection");
            }
        }

        protected override ToolResult Run(ToolCall call)
        {
            var names = new List<string>();
            var rawEntities = call.Args["entities"];
            if (rawEntities != null && rawEntities.Type != JTokenType.Null && !(rawEntities is JArray))
                throw new ToolException("entities must be an array of table logical names (omit it to publish ALL customizations).");
            var arr = rawEntities as JArray;
            if (arr != null)
                foreach (var t in arr)
                {
                    var s = ((string)t ?? "").Trim().ToLowerInvariant();
                    if (s.Length == 0) continue;
                    if (s.Length > 128) throw new ToolException("Entity name too long: " + s.Substring(0, 30) + "...");
                    if (!names.Contains(s)) names.Add(s);
                }
            if (names.Count > 100) throw new ToolException("Publish at most 100 entities per call.");

            if (names.Count == 0)
            {
                call.Svc.Guard.AuthorizeWrite(call.Connection, "publish_customizations", "Publish ALL customizations", new JObject { ["scope"] = "all" }, call.Lease.ImpersonatedUserLabel, call.Lease);
                call.Client.Execute(new PublishAllXmlRequest());
                SolutionSupport.ForgetSchema(call);
                return ToolResult.Ok(new JObject { ["published"] = true, ["scope"] = "all" });
            }

            var xml = TextScan.PublishEntitiesXml(names);
            call.Svc.Guard.AuthorizeWrite(call.Connection, "publish_customizations", "Publish customizations for: " + string.Join(", ", names),
                new JObject { ["scope"] = "entities", ["entities"] = new JArray(names.Cast<object>().ToArray()) }, call.Lease.ImpersonatedUserLabel, call.Lease);
            call.Client.Execute(new PublishXmlRequest { ParameterXml = xml });
            SolutionSupport.ForgetSchema(call);
            return ToolResult.Ok(new JObject { ["published"] = true, ["scope"] = "entities", ["entities"] = new JArray(names.Cast<object>().ToArray()) });
        }
    }

    internal static class SolutionSupport
    {
        /// <summary>Drops cached metadata and custom API names for the connection after schema-changing operations.</summary>
        public static void ForgetSchema(ToolCall call)
        {
            call.Svc.Metadata.Invalidate(call.Connection.Id);
            CustomApiCatalog.Invalidate(call.Connection.Id);
        }
    }
}
