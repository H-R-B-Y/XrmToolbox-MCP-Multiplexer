using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace XrmMcpBridge.Guardrails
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
    }

    /// <summary>In-memory undo snapshots, last 100 overall. Lost when the plugin closes (by design).</summary>
    public sealed class UndoStore
    {
        public const int Capacity = 100;
        private readonly object _lock = new object();
        private readonly LinkedList<UndoEntry> _entries = new LinkedList<UndoEntry>();

        public string Add(UndoEntry e)
        {
            lock (_lock)
            {
                e.Token = Guid.NewGuid().ToString("N").Substring(0, 12);
                e.CreatedUtc = DateTime.UtcNow;
                _entries.AddFirst(e);
                while (_entries.Count > Capacity) _entries.RemoveLast();
                return e.Token;
            }
        }

        public UndoEntry Find(string token)
        {
            lock (_lock) return _entries.FirstOrDefault(x => x.Token == token);
        }

        public UndoEntry Latest(string connectionId)
        {
            lock (_lock) return _entries.FirstOrDefault(x => string.Equals(x.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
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
