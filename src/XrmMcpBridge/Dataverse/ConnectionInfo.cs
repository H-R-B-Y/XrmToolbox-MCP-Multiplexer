using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace XrmMcpBridge.Dataverse
{
    /// <summary>Plain description of a saved XrmToolBox connection. Never contains secrets.</summary>
    public sealed class ConnectionInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string OrgUrl { get; set; }
        public string TenantId { get; set; }
        public string EnvironmentLabel { get; set; }
        public string AuthType { get; set; }
        public string FileName { get; set; }
    }

    public static class ProdHeuristic
    {
        private static readonly Regex NonProd = new Regex(@"(non|pre|not)[\s_\-]*prod", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Prod = new Regex(@"(?<![a-z])(prod|production|prd|live)(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// XrmToolBox does not store the Power Platform environment type on a saved connection, so this guesses
        /// from the names/labels. Users can override per connection in the plugin UI.
        /// </summary>
        public static bool Guess(params string[] texts)
        {
            foreach (var t in texts)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                var cleaned = NonProd.Replace(t, " ");
                if (Prod.IsMatch(cleaned)) return true;
            }
            return false;
        }
    }

    public sealed class NameMatch
    {
        public ConnectionInfo Match { get; set; }
        public List<string> Suggestions { get; set; }
        public string Error { get; set; }
    }

    public static class ConnectionNameResolver
    {
        public static NameMatch Resolve(IEnumerable<ConnectionInfo> all, string query)
        {
            var list = all.ToList();
            if (string.IsNullOrWhiteSpace(query))
                return new NameMatch { Error = "Argument 'connection' is required. Call list_connections to see available names.", Suggestions = new List<string>() };

            query = query.Trim();
            var exact = list.Where(c => string.Equals(c.Name, query, StringComparison.Ordinal)).ToList();
            if (exact.Count == 1) return new NameMatch { Match = exact[0] };
            if (exact.Count > 1) return Ambiguous(query, exact);

            var ci = list.Where(c => string.Equals(c.Name, query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (ci.Count == 1) return new NameMatch { Match = ci[0] };
            if (ci.Count > 1) return Ambiguous(query, ci);

            var byId = list.Where(c => string.Equals(c.Id, query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byId.Count == 1) return new NameMatch { Match = byId[0] };

            var suggestions = list
                .Select(c => new { c.Name, Score = Score(c.Name, query) })
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .Select(x => x.Name)
                .ToList();

            return new NameMatch
            {
                Suggestions = suggestions,
                Error = "Unknown connection '" + query + "'." +
                    (suggestions.Count > 0 ? " Did you mean: " + string.Join(", ", suggestions.Select(s => "'" + s + "'")) + "?" : "") +
                    " Call list_connections to see all names."
            };
        }

        private static NameMatch Ambiguous(string query, List<ConnectionInfo> hits)
        {
            return new NameMatch
            {
                Suggestions = hits.Select(h => h.Id).ToList(),
                Error = "Connection name '" + query + "' is ambiguous (" + hits.Count + " saved connections share it). Use the connection id instead: " +
                    string.Join(", ", hits.Select(h => h.Id))
            };
        }

        /// <summary>Loose similarity score: substring/token overlap plus shared-prefix and edit-distance closeness.</summary>
        internal static int Score(string name, string query)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            var n = name.ToLowerInvariant();
            var q = query.ToLowerInvariant();
            var score = 0;
            if (n.Contains(q)) score += 50;
            if (q.Contains(n)) score += 30;
            var tokens = Regex.Split(q, @"[^a-z0-9]+").Where(t => t.Length >= 2).ToList();
            foreach (var t in tokens) if (n.Contains(t)) score += 10;
            var d = Levenshtein(n, q);
            var max = Math.Max(n.Length, q.Length);
            if (max > 0 && d <= Math.Max(2, max / 3)) score += 20 - Math.Min(19, d);
            return score;
        }

        private static int Levenshtein(string a, string b)
        {
            var d = new int[a.Length + 1, b.Length + 1];
            for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (var j = 0; j <= b.Length; j++) d[0, j] = j;
            for (var i = 1; i <= a.Length; i++)
                for (var j = 1; j <= b.Length; j++)
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            return d[a.Length, b.Length];
        }
    }
}
