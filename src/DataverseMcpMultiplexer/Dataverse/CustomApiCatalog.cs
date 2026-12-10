using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk.Query;

namespace DataverseMcpMultiplexer.Dataverse
{
    /// <summary>
    /// Unique names of the environment's custom APIs, cached per connection for 10 minutes. Used to treat GET calls to custom API
    /// functions as writes (their plug-ins may change data). Null = could not be read; callers then fail closed.
    /// </summary>
    public static class CustomApiCatalog
    {
        private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
        private sealed class Entry { public DateTime AtUtc; public HashSet<string> Names; }
        private static readonly ConcurrentDictionary<string, Entry> Cache = new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public static ICollection<string> Names(ClientLease lease)
        {
            Entry e;
            if (Cache.TryGetValue(lease.Connection.Id, out e) && DateTime.UtcNow - e.AtUtc < Ttl) return e.Names;
            HashSet<string> names = null;
            try
            {
                names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var q = new QueryExpression("customapi") { ColumnSet = new ColumnSet("uniquename"), PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 } };
                for (var page = 0; page < 20; page++)
                {
                    // Base client: the list must not depend on what an impersonated user may read.
                    var res = lease.BaseClient.RetrieveMultiple(q);
                    foreach (var n in res.Entities.Select(x => x.GetAttributeValue<string>("uniquename")).Where(n => !string.IsNullOrEmpty(n))) names.Add(n);
                    if (!res.MoreRecords) break;
                    q.PageInfo.PageNumber++;
                    q.PageInfo.PagingCookie = res.PagingCookie;
                }
            }
            catch { names = null; }
            if (names != null) Cache[lease.Connection.Id] = new Entry { AtUtc = DateTime.UtcNow, Names = names };
            return names;
        }

        public static void Invalidate(string connectionId)
        {
            Entry e; Cache.TryRemove(connectionId, out e);
        }
    }
}
