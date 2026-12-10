using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace DataverseMcpMultiplexer.Guardrails
{
    public enum UndoKind { RestoreUpdate, RestoreDelete, RemoveCreate }

    public sealed class UndoEntry
    {
        public string Token { get; set; }
        public string ConnectionId { get; set; }
        public string ConnectionName { get; set; }
        public string Entity { get; set; }
        public string RecordId { get; set; }
        public UndoKind Kind { get; set; }
        /// <summary>Serialized record snapshot (attribute logical name -> typed JSON value).</summary>
        public JObject Snapshot { get; set; }
        public DateTime CreatedUtc { get; set; }
        public string Description { get; set; }
        public string BatchId { get; set; }

        /// <summary>
        /// The record's values as read back right after our write (created record: its modifiedon; update: the changed attributes;
        /// plugin step: its new state). Undo refuses, unless forced, when the record no longer matches, i.e. someone changed it since.
        /// Null when they could not be read; undo then also needs force. Not used for RestoreDelete.
        /// </summary>
        public JObject Written { get; set; }
        /// <summary>Why Written is null, shown when undo asks for force (e.g. "table has no modifiedon column").</summary>
        public string WrittenNote { get; set; }

        /// <summary>systemuserid the change was made as (impersonation), or null when made as the connection's own user.</summary>
        public string ActedAsUserId { get; set; }
        /// <summary>MCP session that made the change; undo_last with no token/batch only picks the caller's own session's changes.</summary>
        public string SessionId { get; set; }
        public string ActedAsLabel { get; set; }
    }

    /// <summary>
    /// In-memory undo snapshots, newest first, up to Capacity overall (room for two maximum-size execute_multiple/bulk_upsert batches).
    /// Lost when the plugin closes (by design). Remembers how many entries of each batch were pushed out, so a batch undo can say so.
    /// </summary>
    public sealed class UndoStore
    {
        public const int Capacity = 2000;
        private readonly object _lock = new object();
        private readonly LinkedList<UndoEntry> _entries = new LinkedList<UndoEntry>();
        private readonly Dictionary<string, int> _evictedByBatch = new Dictionary<string, int>(StringComparer.Ordinal);

        public string Add(UndoEntry e)
        {
            lock (_lock)
            {
                e.Token = Guid.NewGuid().ToString("N").Substring(0, 12);
                e.CreatedUtc = DateTime.UtcNow;
                _entries.AddFirst(e);
                while (_entries.Count > Capacity)
                {
                    var gone = _entries.Last.Value;
                    _entries.RemoveLast();
                    if (!string.IsNullOrEmpty(gone.BatchId))
                    {
                        int n; _evictedByBatch.TryGetValue(gone.BatchId, out n);
                        _evictedByBatch[gone.BatchId] = n + 1;
                    }
                }
                return e.Token;
            }
        }

        public UndoEntry Find(string token)
        {
            lock (_lock) return _entries.FirstOrDefault(x => x.Token == token);
        }

        /// <summary>Newest change on the connection made by the given MCP session (never another session's).</summary>
        public UndoEntry Latest(string connectionId, string sessionId)
        {
            lock (_lock) return _entries.FirstOrDefault(x => string.Equals(x.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.SessionId, sessionId, StringComparison.Ordinal));
        }

        /// <summary>How many changes of this batch were pushed out of the store (and so can no longer be undone).</summary>
        public int EvictedFromBatch(string batchId)
        {
            if (string.IsNullOrEmpty(batchId)) return 0;
            lock (_lock) { int n; return _evictedByBatch.TryGetValue(batchId, out n) ? n : 0; }
        }

        public IList<UndoEntry> FindBatch(string batchId)
        {
            lock (_lock) return _entries.Where(x => x.BatchId == batchId).ToList();
        }

        public void Remove(string token)
        {
            lock (_lock)
            {
                var n = _entries.First;
                while (n != null)
                {
                    if (n.Value.Token == token) { _entries.Remove(n); return; }
                    n = n.Next;
                }
            }
        }

        public int Count { get { lock (_lock) return _entries.Count; } }
    }
}
