using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace DataverseMcpMultiplexer.Tools.Pure
{
    public sealed class DuplicateGroup
    {
        public Dictionary<string, string> Values = new Dictionary<string, string>();
        public long Count;
    }

    /// <summary>SDK-free grouping and normalisation for duplicate detection and upsert matching.</summary>
    public static class DuplicateGrouper
    {
        /// <summary>Canonical string for a JSON attribute value: lookups -> lower-case id, booleans -> 1/0, null -> null.</summary>
        public static string ValueToString(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null || t.Type == JTokenType.Undefined) return null;
            var o = t as JObject;
            if (o != null)
            {
                var id = o["id"];
                if (id != null && id.Type != JTokenType.Null) return ((string)id).ToLowerInvariant();
                var v = o["value"];
                return v == null ? o.ToString(Newtonsoft.Json.Formatting.None) : ValueToString(v);
            }
            if (t.Type == JTokenType.Boolean) return (bool)t ? "1" : "0";
            if (t.Type == JTokenType.Float) return ((double)t).ToString("R", CultureInfo.InvariantCulture);
            if (t.Type == JTokenType.Integer) return ((long)t).ToString(CultureInfo.InvariantCulture);
            if (t.Type == JTokenType.String) return (string)t;
            return t.ToString(Newtonsoft.Json.Formatting.None);
        }

        public static bool IsEmpty(string s)
        {
            return s == null || s.Trim().Length == 0;
        }

        /// <summary>Composite key for a tuple of values. Case-folds when ci is true.</summary>
        public static string ToKey(IEnumerable<string> values, bool ci)
        {
            return string.Join("\u0001", values.Select(v => v == null ? "\u0002" : (ci ? v.ToLowerInvariant() : v)));
        }

        public static bool HasEmpty(IDictionary<string, string> values, IEnumerable<string> attrs)
        {
            foreach (var a in attrs)
            {
                string v;
                if (!values.TryGetValue(a, out v) || IsEmpty(v)) return true;
            }
            return false;
        }

        /// <summary>Groups in-memory rows; returns only groups with more than one member and no empty match value, largest first.</summary>
        public static List<DuplicateGroup> GroupRows(IEnumerable<IDictionary<string, string>> rows, IList<string> attrs, bool ci)
        {
            return Build(rows.Select(r => Tuple.Create(r, 1L)), attrs, ci);
        }

        /// <summary>Filters/merges pre-aggregated (values, count) rows: drops count &lt;= 1 and empty values, largest first.</summary>
        public static List<DuplicateGroup> FromCounts(IEnumerable<Tuple<IDictionary<string, string>, long>> rows, IList<string> attrs, bool ci)
        {
            return Build(rows, attrs, ci);
        }

        private static List<DuplicateGroup> Build(IEnumerable<Tuple<IDictionary<string, string>, long>> rows, IList<string> attrs, bool ci)
        {
            var map = new Dictionary<string, DuplicateGroup>(StringComparer.Ordinal);
            foreach (var r in rows)
            {
                if (HasEmpty(r.Item1, attrs)) continue;
                var key = ToKey(attrs.Select(a => r.Item1[a]), ci);
                DuplicateGroup g;
                if (!map.TryGetValue(key, out g))
                {
                    g = new DuplicateGroup();
                    foreach (var a in attrs) g.Values[a] = r.Item1[a];
                    map[key] = g;
                }
                g.Count += r.Item2;
            }
            return map.Where(kv => kv.Value.Count > 1)
                .OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Value).ToList();
        }

        /// <summary>Approximate number of surplus records: sum(count - 1).</summary>
        public static long SurplusRecords(IEnumerable<DuplicateGroup> groups)
        {
            return groups.Sum(g => g.Count - 1);
        }
    }
}
