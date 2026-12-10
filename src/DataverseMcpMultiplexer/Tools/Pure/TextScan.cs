using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace DataverseMcpMultiplexer.Tools.Pure
{
    public static class TextScan
    {
        /// <summary>Case-insensitive whole-word regex: identifier characters (letters, digits, underscore) may not touch the match.</summary>
        public static Regex WordRegex(string name)
        {
            return new Regex(@"(?<![A-Za-z0-9_])" + Regex.Escape(name) + @"(?![A-Za-z0-9_])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(5));
        }

        public static int CountMatches(Regex re, string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            return re.Matches(text).Count;
        }

        /// <summary>Short single-line snippet (max maxLen chars) around the first match, or null when there is none.</summary>
        public static string Snippet(Regex re, string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var m = re.Match(text);
            if (!m.Success) return null;
            var pad = Math.Max(0, (maxLen - m.Length) / 2);
            var start = Math.Max(0, m.Index - pad);
            var end = Math.Min(text.Length, start + maxLen);
            start = Math.Max(0, end - maxLen);
            var s = Regex.Replace(text.Substring(start, end - start), @"\s+", " ").Trim();
            return (start > 0 ? "..." : "") + s + (end < text.Length ? "..." : "");
        }

        /// <summary>True when name appears as a whole item of a comma-separated list (case-insensitive).</summary>
        public static bool CsvContains(string csv, string name)
        {
            if (string.IsNullOrEmpty(csv)) return false;
            foreach (var part in csv.Split(','))
                if (string.Equals(part.Trim(), name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Builds the ParameterXml for PublishXmlRequest with XML-escaped entity names.</summary>
        public static string PublishEntitiesXml(IEnumerable<string> entities)
        {
            var sb = new StringBuilder("<importexportxml><entities>");
            foreach (var e in entities)
                sb.Append("<entity>").Append(System.Security.SecurityElement.Escape(e)).Append("</entity>");
            sb.Append("</entities></importexportxml>");
            return sb.ToString();
        }
    }
}
