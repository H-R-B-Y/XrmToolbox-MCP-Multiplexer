using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace DataverseMcpMultiplexer.Mcp
{
    public sealed class McpSession
    {
        public string Id { get; private set; }
        public DateTime CreatedUtc { get; private set; }
        private long _lastSeenTicks;
        /// <summary>Atomic even in a 32-bit process (DateTime writes can tear there).</summary>
        public DateTime LastSeenUtc
        {
            get { return new DateTime(System.Threading.Interlocked.Read(ref _lastSeenTicks), DateTimeKind.Utc); }
            set { System.Threading.Interlocked.Exchange(ref _lastSeenTicks, value.Ticks); }
        }
        public string ClientName { get; set; }
        public string ClientVersion { get; set; }
        public string ProtocolVersion { get; set; }

        /// <summary>Free-form per-session state for tools (e.g. impersonation).</summary>
        public ConcurrentDictionary<string, object> State { get; private set; }

        public McpSession(string id)
        {
            Id = id;
            CreatedUtc = DateTime.UtcNow;
            LastSeenUtc = CreatedUtc;
            State = new ConcurrentDictionary<string, object>();
        }
    }

    public sealed class SessionStore
    {
        private readonly ConcurrentDictionary<string, McpSession> _sessions = new ConcurrentDictionary<string, McpSession>();
        private readonly TimeSpan _idleTimeout;
        private const int MaxSessions = 100;

        public event Action<McpSession> SessionEnded;
        public event Action<McpSession> SessionStarted;

        public SessionStore(TimeSpan? idleTimeout = null)
        {
            _idleTimeout = idleTimeout ?? TimeSpan.FromHours(8);
        }

        public McpSession Create()
        {
            Prune();
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var id = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            var s = new McpSession(id);
            _sessions[id] = s;
            var h = SessionStarted; if (h != null) h(s);
            return s;
        }

        public McpSession Get(string id)
        {
            McpSession s;
            if (string.IsNullOrEmpty(id) || !_sessions.TryGetValue(id, out s)) return null;
            s.LastSeenUtc = DateTime.UtcNow;
            return s;
        }

        public bool Remove(string id)
        {
            McpSession s;
            if (id != null && _sessions.TryRemove(id, out s))
            {
                var h = SessionEnded; if (h != null) h(s);
                return true;
            }
            return false;
        }

        public void Clear()
        {
            foreach (var id in _sessions.Keys.ToList()) Remove(id);
        }

        public int Count { get { return _sessions.Count; } }

        public IEnumerable<McpSession> All { get { return _sessions.Values.ToList(); } }

        private void Prune()
        {
            var cutoff = DateTime.UtcNow - _idleTimeout;
            foreach (var s in _sessions.Values.Where(x => x.LastSeenUtc < cutoff).ToList()) Remove(s.Id);
            if (_sessions.Count >= MaxSessions)
            {
                foreach (var s in _sessions.Values.OrderBy(x => x.LastSeenUtc).Take(_sessions.Count - MaxSessions + 1).ToList())
                    Remove(s.Id);
            }
        }
    }
}
