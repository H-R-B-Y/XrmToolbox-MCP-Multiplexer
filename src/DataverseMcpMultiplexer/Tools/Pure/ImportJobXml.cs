using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace DataverseMcpMultiplexer.Tools.Pure
{
    public sealed class ImportComponentResult
    {
        public string Type;
        public string Name;
        public string Result;
        public string ErrorCode;
        public string ErrorText;
    }

    public sealed class ImportJobSummary
    {
        public string OverallResult;
        public int Total;
        public int Succeeded;
        public int Failed;
        public int Warnings;
        public List<ImportComponentResult> Problems = new List<ImportComponentResult>();
    }

    public static class ImportJobXml
    {
        /// <summary>
        /// Parses importjob.data. Every element named 'result' (any case) carrying a 'result' attribute is one component outcome;
        /// its parent element supplies the component type (element name) and name (attribute 'name', 'LocalizedName' or 'UniqueName').
        /// Overall result: the root's 'result' attribute when present, else 'failure' if any component failed, else 'success' (or 'warning').
        /// </summary>
        public static ImportJobSummary Parse(string xml, int maxProblems)
        {
            var sum = new ImportJobSummary();
            if (string.IsNullOrWhiteSpace(xml)) return sum;
            XDocument doc;
            try
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
                using (var r = XmlReader.Create(new StringReader(xml.TrimStart('﻿')), settings)) doc = XDocument.Load(r);
            }
            catch (XmlException) { sum.OverallResult = "unparseable"; return sum; }

            foreach (var el in doc.Descendants())
            {
                if (!string.Equals(el.Name.LocalName, "result", StringComparison.OrdinalIgnoreCase)) continue;
                var r = Attr(el, "result");
                if (r == null) continue;
                sum.Total++;
                var lower = r.ToLowerInvariant();
                if (lower == "success") { sum.Succeeded++; continue; }
                if (lower == "warning") sum.Warnings++; else sum.Failed++;
                if (sum.Problems.Count < maxProblems)
                {
                    var parent = el.Parent;
                    sum.Problems.Add(new ImportComponentResult
                    {
                        Type = parent == null ? null : parent.Name.LocalName,
                        Name = parent == null ? null : ComponentName(parent),
                        Result = r,
                        ErrorCode = Attr(el, "errorcode"),
                        ErrorText = Attr(el, "errortext")
                    });
                }
            }
            var rootResult = doc.Root == null ? null : Attr(doc.Root, "result");
            sum.OverallResult = !string.IsNullOrEmpty(rootResult) ? rootResult
                : sum.Failed > 0 ? "failure" : sum.Warnings > 0 ? "warning" : sum.Total > 0 ? "success" : "unknown";
            return sum;
        }

        private static string Attr(XElement e, string name)
        {
            foreach (var a in e.Attributes())
                if (string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)) return a.Value;
            return null;
        }

        private static string ComponentName(XElement parent)
        {
            var n = Attr(parent, "name") ?? Attr(parent, "LocalizedName") ?? Attr(parent, "UniqueName") ?? Attr(parent, "id");
            if (n != null) return n;
            foreach (var c in parent.Elements())
                if (c.Name.LocalName == "UniqueName" || c.Name.LocalName == "Name") return c.Value;
            return null;
        }
    }
}
