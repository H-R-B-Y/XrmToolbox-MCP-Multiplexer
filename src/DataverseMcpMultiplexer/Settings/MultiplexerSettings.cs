using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace DataverseMcpMultiplexer.Settings
{
    public enum WriteMode
    {
        ReadOnly,
        Write,
        WriteWithConfirm
    }

    public sealed class ConnectionSettings
    {
        /// <summary>Only connections a human ticked in the plugin are visible to MCP clients. Default: off.</summary>
        public bool Enabled { get; set; }
        public WriteMode Mode { get; set; }
        /// <summary>
        /// Every connection is treated as PRODUCTION (each write needs approval in a dialog) until a human, in the plugin UI,
        /// explicitly acknowledges that it is not production and accepts that the agent may then write without asking.
        /// Null = production. There is deliberately no MCP tool that can set this.
        /// (Replaces the old name-guessing "ProdOverride" setting, which is ignored when an old settings file is loaded.)
        /// </summary>
        public DateTime? NotProdAcknowledgedUtc { get; set; }
        /// <summary>Windows account that gave the acknowledgement, for the record.</summary>
        public string NotProdAcknowledgedBy { get; set; }

        [JsonIgnore]
        public bool IsProd { get { return NotProdAcknowledgedUtc == null; } }
    }

    public interface ISecretProtector
    {
        string Protect(string plain);
        string Unprotect(string protectedValue);
    }

    public sealed class PlainSecretProtector : ISecretProtector
    {
        public string Protect(string plain) { return plain; }
        public string Unprotect(string protectedValue) { return protectedValue; }
    }

    public sealed class MultiplexerSettings
    {
        public int Port { get; set; }
        public string TokenProtected { get; set; }
        public int ImpersonationTtlMinutes { get; set; }
        public int DefaultMaxRows { get; set; }
        public int MaxRowsCap { get; set; }
        public int LogRetentionDays { get; set; }
        public int ConfirmTimeoutSeconds { get; set; }
        public string ExportFolder { get; set; }
        public Dictionary<string, ConnectionSettings> Connections { get; set; }

        [JsonIgnore]
        public string Token { get; set; }

        [JsonIgnore]
        public object SyncRoot { get { return _sync; } }
        private readonly object _sync = new object();

        public MultiplexerSettings()
        {
            Port = 7890;
            ImpersonationTtlMinutes = 30;
            DefaultMaxRows = 50;
            MaxRowsCap = 5000;
            LogRetentionDays = 30;
            ConfirmTimeoutSeconds = 60;
            Connections = new Dictionary<string, ConnectionSettings>(StringComparer.OrdinalIgnoreCase);
        }

        public ConnectionSettings ForConnection(string connectionId)
        {
            lock (_sync)
            {
                ConnectionSettings cs;
                if (connectionId != null && Connections.TryGetValue(connectionId, out cs)) return cs;
                return new ConnectionSettings { Mode = WriteMode.ReadOnly };
            }
        }

        public ConnectionSettings GetOrCreate(string connectionId)
        {
            lock (_sync)
            {
                ConnectionSettings cs;
                if (!Connections.TryGetValue(connectionId, out cs))
                {
                    cs = new ConnectionSettings { Mode = WriteMode.ReadOnly };
                    Connections[connectionId] = cs;
                }
                return cs;
            }
        }
    }

    public sealed class SettingsStore
    {
        private readonly string _path;
        private readonly ISecretProtector _protector;
        private readonly object _lock = new object();

        public SettingsStore(string path, ISecretProtector protector)
        {
            _path = path;
            _protector = protector;
        }

        public MultiplexerSettings Load()
        {
            lock (_lock)
            {
                MultiplexerSettings s = null;
                try
                {
                    if (File.Exists(_path))
                        s = JsonConvert.DeserializeObject<MultiplexerSettings>(File.ReadAllText(_path));
                }
                catch { s = null; }

                if (s == null)
                {
                    BackupCorrupt();
                    s = new MultiplexerSettings();
                }
                var conns = new Dictionary<string, ConnectionSettings>(StringComparer.OrdinalIgnoreCase);
                if (s.Connections != null)
                {
                    foreach (var kv in s.Connections)
                    {
                        if (kv.Key == null || kv.Value == null) continue;
                        // Unknown enum values and duplicate keys (differing only by case) fail closed / last-wins.
                        if (!Enum.IsDefined(typeof(WriteMode), kv.Value.Mode)) kv.Value.Mode = WriteMode.ReadOnly;
                        conns[kv.Key] = kv.Value;
                    }
                }
                s.Connections = conns;

                if (s.Port < 1 || s.Port > 65535) s.Port = 7890;
                if (s.MaxRowsCap < 1) s.MaxRowsCap = 5000;
                if (s.DefaultMaxRows < 1) s.DefaultMaxRows = 50;
                if (s.ImpersonationTtlMinutes < 1) s.ImpersonationTtlMinutes = 30;
                if (s.ConfirmTimeoutSeconds < 5) s.ConfirmTimeoutSeconds = 60;
                if (s.ConfirmTimeoutSeconds > 3600) s.ConfirmTimeoutSeconds = 3600;
                if (s.LogRetentionDays < 1) s.LogRetentionDays = 30;

                try
                {
                    if (!string.IsNullOrEmpty(s.TokenProtected)) s.Token = _protector.Unprotect(s.TokenProtected);
                }
                catch { s.Token = null; }

                if (string.IsNullOrEmpty(s.Token))
                {
                    s.Token = Mcp.LocalhostGuard.NewToken();
                    Save(s);
                }
                return s;
            }
        }

        private void BackupCorrupt()
        {
            try
            {
                if (File.Exists(_path) && new FileInfo(_path).Length > 0)
                    File.Copy(_path, _path + ".corrupt", true);
            }
            catch { }
        }

        public void Save(MultiplexerSettings s)
        {
            lock (_lock)
            {
                s.TokenProtected = string.IsNullOrEmpty(s.Token) ? null : _protector.Protect(s.Token);
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = _path + ".tmp";
                string json;
                lock (s.SyncRoot) json = JsonConvert.SerializeObject(s, Formatting.Indented);
                WithRetry(() => File.WriteAllText(tmp, json));
                // Replace is atomic on NTFS: a crash can never leave us with no settings file (and therefore a silently new token/modes).
                WithRetry(() =>
                {
                    if (File.Exists(_path)) File.Replace(tmp, _path, null);
                    else File.Move(tmp, _path);
                });
            }
        }

        /// <summary>
        /// Antivirus, the search indexer or a backup/sync client often hold a just-written file open for a few milliseconds,
        /// which makes File.Replace fail with "Unable to remove the file to be replaced". Retry briefly before giving up.
        /// </summary>
        private static void WithRetry(Action io)
        {
            const int attempts = 6;
            for (var i = 1; ; i++)
            {
                try { io(); return; }
                catch (IOException) when (i < attempts) { }
                catch (UnauthorizedAccessException) when (i < attempts) { }
                System.Threading.Thread.Sleep(25 * i * i); // 25, 100, 225, 400, 625 ms (~1.4 s total)
            }
        }
    }
}
