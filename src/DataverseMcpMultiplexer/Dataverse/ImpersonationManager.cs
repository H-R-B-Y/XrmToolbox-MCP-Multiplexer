using System;
using System.Collections.Generic;
using System.Linq;
using McTools.Xrm.Connection;
using Microsoft.Xrm.Tooling.Connector;
using DataverseMcpMultiplexer.Mcp;

namespace DataverseMcpMultiplexer.Dataverse
{
    public sealed class ImpersonationState
    {
        public string SessionId { get; set; }
        public string ConnectionId { get; set; }
        public string ConnectionName { get; set; }
        public Guid UserId { get; set; }
        public string UserName { get; set; }
        public string Email { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime ExpiresUtc { get; set; }
        internal CrmServiceClient Clone { get; set; }
        /// <summary>Tool calls currently using this impersonation (guarded by the manager's lock).</summary>
        internal int Leases;
        /// <summary>Ended/expired: no new calls may use it; the clone is disposed once the last running call finishes.</summary>
        internal bool Ended;

        public string Label { get { return string.IsNullOrEmpty(Email) ? UserName : UserName + " <" + Email + ">"; } }
    }

    /// <summary>
    /// Impersonation is per MCP session and per connection. It never touches the shared XrmToolBox client:
    /// calls run on a cloned CrmServiceClient with CallerId set (Web API adds MSCRMCallerID).
    /// </summary>
    public sealed class ImpersonationManager
    {
        private readonly object _lock = new object();
        private readonly Dictionary<string, ImpersonationState> _active = new Dictionary<string, ImpersonationState>();

        public event Action Changed;

        private static string Key(string sessionId, string connectionId) { return sessionId + "|" + connectionId; }

        public ImpersonationState GetActive(string sessionId, string connectionId)
        {
            ImpersonationState s;
            var expired = false;
            lock (_lock)
            {
                if (!_active.TryGetValue(Key(sessionId, connectionId), out s)) return null;
                if (s.ExpiresUtc <= DateTime.UtcNow)
                {
                    _active.Remove(Key(sessionId, connectionId));
                    expired = true;
                }
            }
            if (expired) { Retire(s); RaiseChanged(); return null; }
            return s;
        }

        public void Start(ImpersonationState state)
        {
            ImpersonationState old;
            lock (_lock)
            {
                _active.TryGetValue(Key(state.SessionId, state.ConnectionId), out old);
                _active[Key(state.SessionId, state.ConnectionId)] = state;
            }
            Retire(old);
            RaiseChanged();
        }

        public bool End(string sessionId, string connectionId)
        {
            ImpersonationState s;
            lock (_lock)
            {
                if (!_active.TryGetValue(Key(sessionId, connectionId), out s)) return false;
                _active.Remove(Key(sessionId, connectionId));
            }
            Retire(s);
            RaiseChanged();
            return true;
        }

        public void EndSession(string sessionId)
        {
            List<ImpersonationState> gone;
            lock (_lock)
            {
                gone = _active.Values.Where(v => v.SessionId == sessionId).ToList();
                foreach (var g in gone) _active.Remove(Key(g.SessionId, g.ConnectionId));
            }
            foreach (var g in gone) Retire(g);
            if (gone.Count > 0) RaiseChanged();
        }

        public void EndConnection(string connectionId)
        {
            List<ImpersonationState> gone;
            lock (_lock)
            {
                gone = _active.Values.Where(v => v.ConnectionId == connectionId).ToList();
                foreach (var g in gone) _active.Remove(Key(g.SessionId, g.ConnectionId));
            }
            foreach (var g in gone) Retire(g);
            if (gone.Count > 0) RaiseChanged();
        }

        public void EndAll()
        {
            List<ImpersonationState> gone;
            lock (_lock) { gone = _active.Values.ToList(); _active.Clear(); }
            foreach (var g in gone) Retire(g);
            if (gone.Count > 0) RaiseChanged();
        }

        /// <summary>Removes expired entries (called by a UI timer so the banner clears itself).</summary>
        public void Sweep()
        {
            List<ImpersonationState> gone;
            lock (_lock)
            {
                gone = _active.Values.Where(v => v.ExpiresUtc <= DateTime.UtcNow).ToList();
                foreach (var g in gone) _active.Remove(Key(g.SessionId, g.ConnectionId));
            }
            foreach (var g in gone) Retire(g);
            if (gone.Count > 0) RaiseChanged();
        }

        public IList<ImpersonationState> Active()
        {
            lock (_lock) return _active.Values.Where(v => v.ExpiresUtc > DateTime.UtcNow).ToList();
        }

        public CrmServiceClient GetOrCreateClone(ImpersonationState state, CrmServiceClient baseClient, ConnectionDetail detail)
        {
            lock (_lock)
            {
                if (state.Ended) throw new ToolException("Impersonation on '" + state.ConnectionName + "' has ended. Call start_impersonation again.");
                if (state.Clone != null) return state.Clone;
            }

            CrmServiceClient clone = null;
            Exception cloneError = null;
            try { clone = baseClient.Clone(); } catch (Exception ex) { cloneError = ex; }

            if (clone == null || !clone.IsReady)
            {
                // Clone() only supports OAuth-style connections; fall back to a fresh client from the saved connection string.
                try
                {
                    // GetConnectionString() masks secrets ("****") and uses LoginPrompt=Auto for MFA (would pop UI from a worker
                    // thread), so only use it when it is a complete, non-interactive string (e.g. certificate). Never logged/returned.
                    var cs = detail.GetConnectionString();
                    if (!string.IsNullOrEmpty(cs) && cs.IndexOf("****", StringComparison.Ordinal) < 0 &&
                        cs.IndexOf("LoginPrompt", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        if (clone != null) { try { clone.Dispose(); } catch { } }
                        clone = new CrmServiceClient(cs);
                    }
                }
                catch (Exception ex) { cloneError = cloneError ?? ex; }
            }

            if (clone == null || !clone.IsReady)
                throw new ToolException("Could not create a separate client to impersonate on '" + state.ConnectionName + "'" +
                    (cloneError == null ? "" : " (" + cloneError.Message + ")") +
                    ". Impersonation works with OAuth, client-secret and certificate connections.");

            clone.CallerId = state.UserId;
            lock (_lock)
            {
                ImpersonationState cur;
                if (_active.TryGetValue(Key(state.SessionId, state.ConnectionId), out cur) && ReferenceEquals(cur, state))
                {
                    state.Clone = clone;
                    return clone;
                }
            }
            // Impersonation was ended/expired while the clone was being created: do not leak it.
            try { clone.Dispose(); } catch { }
            throw new ToolException("Impersonation on '" + state.ConnectionName + "' ended before it could be used. Call start_impersonation again.");
        }

        /// <summary>
        /// Marks an impersonation as ended. Its clone is disposed now if no call is using it, otherwise when the last one finishes,
        /// so ending impersonation (TTL, End button, disabling the connection) never pulls the client out from under a running call.
        /// </summary>
        private void Retire(ImpersonationState s)
        {
            if (s == null) return;
            CrmServiceClient dispose = null;
            lock (_lock)
            {
                s.Ended = true;
                if (s.Leases == 0) { dispose = s.Clone; s.Clone = null; }
            }
            if (dispose != null) { try { dispose.Dispose(); } catch { } }
        }

        /// <summary>Registers a call that will use this impersonation. False when it has already ended.</summary>
        public bool Acquire(ImpersonationState s)
        {
            lock (_lock)
            {
                if (s.Ended || s.ExpiresUtc <= DateTime.UtcNow) return false;
                s.Leases++;
                return true;
            }
        }

        public void Release(ImpersonationState s)
        {
            CrmServiceClient dispose = null;
            lock (_lock)
            {
                if (s.Leases > 0) s.Leases--;
                if (s.Leases == 0 && s.Ended) { dispose = s.Clone; s.Clone = null; }
            }
            if (dispose != null) { try { dispose.Dispose(); } catch { } }
        }

        /// <summary>True while this exact impersonation is still the active, unexpired one for its session and connection.</summary>
        public bool IsActive(ImpersonationState s)
        {
            if (s == null) return false;
            lock (_lock)
            {
                ImpersonationState cur;
                return !s.Ended && s.ExpiresUtc > DateTime.UtcNow &&
                    _active.TryGetValue(Key(s.SessionId, s.ConnectionId), out cur) && ReferenceEquals(cur, s);
            }
        }

        private void RaiseChanged()
        {
            var h = Changed; if (h != null) h();
        }
    }
}
