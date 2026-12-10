using System;
using System.Collections.Generic;

namespace DataverseMcpMultiplexer.Tools.Pure
{
    /// <summary>SDK-free checks used by write tools to close classification/smuggling gaps.</summary>
    public static class WriteSafety
    {
        /// <summary>
        /// True when the path part (before '?'/'#') has no dot-segments, backslashes or control characters even after repeated percent-decoding.
        /// </summary>
        public static bool IsSafeWebApiPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var s = path;
            var cut = s.IndexOfAny(new[] { '?', '#' });
            if (cut >= 0) s = s.Substring(0, cut);
            for (var i = 0; i < 4; i++)
            {
                string next;
                try { next = Uri.UnescapeDataString(s); } catch (Exception) { return false; }
                if (next == s) break;
                s = next;
            }
            if (s.Contains("..") || s.Contains("\\") || s.Contains("://")) return false;
            foreach (var c in s) if (c < 0x20 || c == 0x7f) return false;
            return true;
        }

        /// <summary>True for headers some stacks use to turn a POST/GET into another verb (X-HTTP-Method, X-HTTP-Method-Override, X-Method-Override...).</summary>
        public static bool IsMethodOverrideHeader(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var n = name.Trim().ToLowerInvariant();
            return n.StartsWith("x-") && n.Contains("method");
        }

        // Messages whose response IS a file (a solution or translation zip). Through execute_request / webapi_call the whole
        // package would come back into the conversation, so they are refused there; export_solution saves to disk instead.
        private static readonly string[] FileExportMessages =
        {
            "ExportSolution", "ExportSolutionAsync", "DownloadSolutionExportData", "ExportCompressedSolution",
            "ExportTranslation", "ExportFieldTranslation"
        };

        public const string FileExportRefusal =
            "Solution/translation exports are not returned through execute_request or webapi_call, because the whole package would be sent back into the conversation. " +
            "Use export_solution, which saves the .zip on the user's machine and returns only its path, size and SHA-256.";

        /// <summary>True for SDK messages that return a solution/translation package (name with or without namespace/'Request' suffix).</summary>
        public static bool IsFileExportMessage(string requestName)
        {
            if (string.IsNullOrWhiteSpace(requestName)) return false;
            var n = requestName.Trim();
            var dot = n.LastIndexOf('.');
            if (dot >= 0) n = n.Substring(dot + 1);
            if (n.EndsWith("Request", StringComparison.OrdinalIgnoreCase) && n.Length > "Request".Length) n = n.Substring(0, n.Length - "Request".Length);
            foreach (var m in FileExportMessages)
                if (string.Equals(n, m, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// True when a Web API call would invoke a file-export action: the path's operation segment (e.g. "ExportSolution",
        /// "Microsoft.Dynamics.CRM.ExportSolution", "api/data/v9.2/ExportTranslation") or, for $batch, any mention in the body.
        /// </summary>
        public static bool IsFileExportWebApiCall(string path, string bodyText)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var s = path;
            for (var i = 0; i < 4; i++)
            {
                string next;
                try { next = Uri.UnescapeDataString(s); } catch (Exception) { break; }
                if (next == s) break;
                s = next;
            }
            var cut = s.IndexOfAny(new[] { '?', '#' });
            if (cut >= 0) s = s.Substring(0, cut);
            s = s.Trim().TrimStart('/');
            foreach (var seg in s.Split('/'))
            {
                var op = seg;
                var paren = op.IndexOf('(');
                if (paren >= 0) op = op.Substring(0, paren);
                if (IsFileExportMessage(op)) return true;
                if (string.Equals(op, "$batch", StringComparison.OrdinalIgnoreCase) && bodyText != null)
                    foreach (var m in FileExportMessages)
                        if (bodyText.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        /// <summary>
        /// Operation names in a Web API path: each segment percent-decoded, cut at '(' and stripped of a namespace
        /// ("accounts(1)/Microsoft.Dynamics.CRM.new_Fn()" gives "accounts", "new_Fn"). The second item says whether the segment used call syntax "(...)".
        /// </summary>
        public static List<Tuple<string, bool>> WebApiOperations(string path)
        {
            var list = new List<Tuple<string, bool>>();
            if (string.IsNullOrWhiteSpace(path)) return list;
            var s = path;
            for (var i = 0; i < 4; i++)
            {
                string next;
                try { next = Uri.UnescapeDataString(s); } catch (Exception) { break; }
                if (next == s) break;
                s = next;
            }
            var cut = s.IndexOfAny(new[] { '?', '#' });
            if (cut >= 0) s = s.Substring(0, cut);
            s = s.Trim().TrimStart('/');
            if (s.StartsWith("api/data/", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring("api/data/".Length);
                var slash = s.IndexOf('/');
                s = slash < 0 ? "" : s.Substring(slash + 1); // drop the version segment (v9.2)
            }
            foreach (var seg in s.Split('/'))
            {
                if (seg.Length == 0) continue;
                var paren = seg.IndexOf('(');
                var name = paren < 0 ? seg : seg.Substring(0, paren);
                var dot = name.LastIndexOf('.');
                if (dot >= 0) name = name.Substring(dot + 1);
                if (name.Length > 0) list.Add(Tuple.Create(name.Trim(), paren >= 0));
            }
            return list;
        }

        /// <summary>
        /// True when a GET would invoke a custom API (custom API functions can run plug-ins with side effects, so a GET is not
        /// necessarily a read). With the environment's custom API names known, any segment naming one matches. When they could not be
        /// read (customApiNames null), fail closed: any call-syntax segment whose name has a publisher-style underscore matches.
        /// </summary>
        public static bool IsCustomApiCall(string path, ICollection<string> customApiNames)
        {
            foreach (var op in WebApiOperations(path))
            {
                if (customApiNames != null)
                {
                    foreach (var n in customApiNames)
                        if (string.Equals(n, op.Item1, StringComparison.OrdinalIgnoreCase)) return true;
                }
                else if (op.Item2 && op.Item1.IndexOf('_') > 0) return true;
            }
            return false;
        }

        /// <summary>SDK message names are plain identifiers. Anything else (underscores of custom APIs, punctuation, whitespace) is never treated as read-only.</summary>
        public static bool IsPlainMessageName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (var c in name) if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return false;
            return true;
        }
    }
}
