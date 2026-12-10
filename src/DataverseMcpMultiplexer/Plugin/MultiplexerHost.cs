using System;
using System.IO;
using System.Reflection;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Guardrails;
using DataverseMcpMultiplexer.Mcp;
using DataverseMcpMultiplexer.Settings;
using DataverseMcpMultiplexer.Tools;

namespace DataverseMcpMultiplexer.Plugin
{
    /// <summary>
    /// Composition root: owns the MCP server and everything behind it. UI-agnostic; the WinForms control binds to it.
    /// Threading: server callbacks arrive on worker threads. Events raised here may fire on ANY thread; the UI must marshal.
    /// </summary>
    public sealed class MultiplexerHost : IDisposable
    {
        public const string ServerName = "dataverse-mcp-multiplexer";

        private readonly SettingsStore _store;

        public MultiplexerSettings Settings { get; private set; }
        public AuditLog Audit { get; private set; }
        public SessionStore Sessions { get; private set; }
        public ImpersonationManager Impersonation { get; private set; }
        public ConnectionRegistry Connections { get; private set; }
        public WriteGuard Guard { get; private set; }
        public UndoStore Undo { get; private set; }
        public MetadataService Metadata { get; private set; }
        public McpServer Server { get; private set; }
        public string SettingsFolder { get; private set; }
        public string LogFolder { get; private set; }

        /// <summary>Human-readable diagnostics ("Listening on ...", request rejections, errors). Any thread.</summary>
        public event Action<string> Log;

        public bool IsRunning { get { return Server.IsRunning; } }
        public string Url { get { return Server != null && Server.IsRunning ? Server.Url : "http://127.0.0.1:" + Settings.Port + "/mcp"; } }

        public MultiplexerHost(string settingsFolder, IConfirmPrompt confirmPrompt, ISecretProtector protector)
        {
            SettingsFolder = settingsFolder;
            LogFolder = Path.Combine(settingsFolder, "DataverseMcpMultiplexer.logs");
            _store = new SettingsStore(Path.Combine(settingsFolder, "DataverseMcpMultiplexer.settings.json"), protector);
            Settings = _store.Load();

            Audit = new AuditLog(LogFolder, () => Settings.LogRetentionDays);
            Audit.PurgeOld();

            Sessions = new SessionStore();
            Impersonation = new ImpersonationManager();
            Sessions.SessionEnded += s => Impersonation.EndSession(s.Id);

            Connections = new ConnectionRegistry(Impersonation, id => Settings.ForConnection(id).Enabled);
            Guard = new WriteGuard(() => Settings, confirmPrompt);
            Undo = new UndoStore();
            Metadata = new MetadataService();

            var services = new ToolServices().Add(new MultiplexerServices
            {
                Connections = Connections,
                Guard = Guard,
                Undo = Undo,
                Metadata = Metadata,
                Settings = () => Settings,
                ExportFolder = ResolveExportFolder
            });

            var invoker = new AuditingInvoker(Audit, (session, connectionName) =>
            {
                var matches = ConnectionNameResolver.Resolve(Connections.List(), connectionName);
                if (matches.Match == null) return null;
                var imp = Impersonation.GetActive(session.Id, matches.Match.Id);
                return imp == null ? null : imp.Label;
            });

            var handler = new McpHandler(ToolCatalog.Build(), Sessions, services, invoker,
                ServerName, Assembly.GetExecutingAssembly().GetName().Version.ToString(), ToolCatalog.ServerInstructions);

            Server = new McpServer(handler, Sessions, () => Settings.Token, msg => RaiseLog(msg));
            Server.RequestRejected += (reason, remote) =>
            {
                RaiseLog("Rejected request from " + remote + ": " + reason);
                Audit.Add(new AuditEntry
                {
                    TimestampUtc = DateTime.UtcNow, Tool = "(http)", Outcome = "denied", Summary = reason + " [" + remote + "]"
                });
            };
        }

        public void Start()
        {
            Server.Start(Settings.Port);
        }

        /// <summary>Kill switch: closes the listener, drops all sessions and ends every impersonation.</summary>
        public void Stop()
        {
            Server.Stop();
            Impersonation.EndAll();
        }

        public void SaveSettings()
        {
            _store.Save(Settings);
        }

        public void RegenerateToken()
        {
            Settings.Token = LocalhostGuard.NewToken();
            SaveSettings();
            // Existing clients hold the old token; drop their sessions so they must reconnect.
            Sessions.Clear();
        }

        /// <summary>Connection details for any client that speaks MCP Streamable HTTP with custom headers.</summary>
        public string GenericClientConfig
        {
            get
            {
                return string.Join("\r\n", new[]
                {
                    "Transport: Streamable HTTP",
                    "URL: " + Url,
                    "Header: Authorization: Bearer " + Settings.Token,
                    "",
                    "Typical JSON config:",
                    "{",
                    "  \"mcpServers\": {",
                    "    \"xrm\": {",
                    "      \"type\": \"http\",",
                    "      \"url\": \"" + Url + "\",",
                    "      \"headers\": { \"Authorization\": \"Bearer " + Settings.Token + "\" }",
                    "    }",
                    "  }",
                    "}",
                });
            }
        }

        public string ClaudeCodeCommand
        {
            get { return "claude mcp add --transport http xrm " + Url + " --header \"Authorization: Bearer " + Settings.Token + "\""; }
        }

        /// <summary>For clients that only launch stdio servers: relays through the mcp-remote npm package.</summary>
        public string McpRemoteConfig
        {
            get
            {
                return string.Join("\r\n", new[]
                {
                    "{",
                    "  \"mcpServers\": {",
                    "    \"xrm\": {",
                    "      \"command\": \"npx\",",
                    "      \"args\": [",
                    "        \"-y\", \"mcp-remote\",",
                    "        \"" + Url + "\",",
                    "        \"--header\", \"Authorization:${XRM_MCP_AUTH}\"",
                    "      ],",
                    "      \"env\": { \"XRM_MCP_AUTH\": \"Bearer " + Settings.Token + "\" }",
                    "    }",
                    "  }",
                    "}",
                });
            }
        }

        private string ResolveExportFolder()
        {
            var f = Settings.ExportFolder;
            if (string.IsNullOrWhiteSpace(f))
                f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DataverseMcpMultiplexer", "exports");
            Directory.CreateDirectory(f);
            return f;
        }

        private void RaiseLog(string message)
        {
            var h = Log;
            if (h == null) return;
            foreach (Action<string> d in h.GetInvocationList())
                try { d(message); } catch { }
        }

        public void Dispose()
        {
            try { Stop(); } catch { }
        }
    }
}
