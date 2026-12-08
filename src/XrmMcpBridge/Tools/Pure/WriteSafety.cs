using System;

namespace XrmMcpBridge.Tools.Pure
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

        /// <summary>SDK message names are plain identifiers. Anything else (underscores of custom APIs, punctuation, whitespace) is never treated as read-only.</summary>
        public static bool IsPlainMessageName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (var c in name) if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return false;
            return true;
        }
    }
}
