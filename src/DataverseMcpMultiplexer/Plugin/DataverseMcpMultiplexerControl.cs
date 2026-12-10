using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Newtonsoft.Json;
using DataverseMcpMultiplexer.Dataverse;
using DataverseMcpMultiplexer.Guardrails;
using DataverseMcpMultiplexer.Settings;
using XrmToolBox.Extensibility;

namespace DataverseMcpMultiplexer.Plugin
{
    public class DataverseMcpMultiplexerControl : PluginControlBase
    {
        private const int MaxAuditRows = 2000;
        private const int MaxLogLines = 1000;

        private static readonly object ActiveGate = new object();
        private static DataverseMcpMultiplexerControl _active;

        private readonly MultiplexerHost _host;
        private bool _ownsActive;
        private int _tickCount;
        private string _connSignature = "";
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        private readonly ConcurrentQueue<AuditEntry> _auditQueue = new ConcurrentQueue<AuditEntry>();
        private readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
        private int _auditDrainScheduled;
        private int _logDrainScheduled;
        private bool _loading;
        private bool _closed;

        private Panel _banner;
        private Label _bannerText;
        private NumericUpDown _port;
        private Button _start, _stop;
        private Label _status, _url, _error;
        private TextBox _token, _genericBox, _cmdBox, _jsonBox;
        private Button _showToken;
        private DataGridView _connGrid, _auditGrid;
        private Label _connHint;
        private TextBox _auditDetail, _logBox;
        private Label _sessionsLabel;
        private TabControl _tabs;
        private TabPage _connTab;
        private int _logLines;

        public DataverseMcpMultiplexerControl()
        {
            Dock = DockStyle.Fill;
            lock (ActiveGate)
            {
                if (_active != null && !_active.IsDisposed)
                {
                    Controls.Add(new Label
                    {
                        Dock = DockStyle.Fill, Padding = new Padding(UiScale.S(12)),
                        Text = "Dataverse MCP Multiplexer is already open in another tab. Only one instance can run the MCP server " +
                               "(one port, one settings file). Close this tab and use the existing one."
                    });
                    return;
                }
                _active = this;
                _ownsActive = true;
            }
            try
            {
                _host = new MultiplexerHost(ResolveSettingsPath(), new ConfirmDialogPrompt(this), new DpapiSecretProtector());
            }
            catch (Exception ex)
            {
                Controls.Add(new Label
                {
                    Dock = DockStyle.Fill, ForeColor = Color.Firebrick, Padding = new Padding(UiScale.S(12)),
                    Text = "Dataverse MCP Multiplexer could not start: " + ex.Message
                });
                return;
            }

            try
            {
                BuildUi();
                _host.Impersonation.Changed += OnImpersonationChanged;
                _host.Audit.EntryAdded += OnAuditEntry;
                _host.Log += OnLog;
                _timer.Tick += (s, e) => OnTick();
                _timer.Start();
                LoadAuditHistory();
                RefreshConnections();
                RefreshAll();
            }
            catch (Exception ex)
            {
                _timer.Stop();
                Controls.Clear();
                Controls.Add(new Label
                {
                    Dock = DockStyle.Fill, ForeColor = Color.Firebrick, Padding = new Padding(UiScale.S(12)),
                    Text = "Dataverse MCP Multiplexer UI failed to initialise: " + ex.Message
                });
            }
        }

        private static string ResolveSettingsPath()
        {
            string p = null;
            try { p = Paths.SettingsPath; } catch { }
            if (string.IsNullOrWhiteSpace(p))
                p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MscrmTools", "XrmToolBox", "Settings");
            return p;
        }

        // ---- UI construction --------------------------------------------------------------------------------

        private void BuildUi()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (var i = 0; i < 3; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // Explicit cells: with automatic placement a hidden control (the impersonation banner, usually hidden) gives up its
            // cell and everything below shifts up a row, which squashed the snippets and pinned the tabs to a fixed 200px.
            root.Controls.Add(BuildBanner(), 0, 0);
            root.Controls.Add(BuildServerPanel(), 0, 1);
            root.Controls.Add(BuildTokenPanel(), 0, 2);

            // Snippets and tabs share the rest of the window; the user can drag the divider. Extra window height goes to the tabs.
            var split = new SplitContainer
            {
                Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, FixedPanel = FixedPanel.Panel1,
                Margin = new Padding(0), SplitterWidth = UiScale.S(6)
            };
            split.Panel1.Controls.Add(BuildSnippets());
            split.Panel2.Controls.Add(BuildTabs());
            EventHandler place = null;
            place = (s, e) =>
            {
                if (split.Height < UiScale.S(400)) return; // wait until the tab has its real size
                split.SizeChanged -= place;
                try
                {
                    split.Panel1MinSize = UiScale.S(110);
                    split.Panel2MinSize = UiScale.S(220);
                    split.SplitterDistance = UiScale.S(170);
                }
                catch { }
            };
            split.SizeChanged += place;
            root.Controls.Add(split, 0, 3);
            Controls.Add(root);
        }

        private Control BuildBanner()
        {
            _banner = new Panel { Dock = DockStyle.Top, BackColor = Color.Firebrick, Height = UiScale.S(44), Visible = false, Margin = new Padding(0) };
            var end = new Button { Text = "End all impersonation", Dock = DockStyle.Right, Width = UiScale.S(170), BackColor = Color.White, ForeColor = Color.Black };
            end.Click += (s, e) => { try { _host.Impersonation.EndAll(); } catch (Exception ex) { ShowError(ex); } };
            _bannerText = new Label
            {
                Dock = DockStyle.Fill, ForeColor = Color.White, Font = new Font(Font, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0), AutoEllipsis = true
            };
            _banner.Controls.Add(_bannerText);
            _banner.Controls.Add(end);
            return _banner;
        }

        private Control BuildServerPanel()
        {
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Padding = new Padding(6, 6, 6, 0) };
            flow.Controls.Add(new Label { Text = "Port", AutoSize = true, Margin = new Padding(0, 7, 4, 0) });
            _port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Width = UiScale.S(70), Value = Clamp(_host.Settings.Port) };
            _port.ValueChanged += OnPortChanged;
            flow.Controls.Add(_port);
            _start = new Button { Text = "Start", AutoSize = true };
            _start.Click += (s, e) => StartServer();
            _stop = new Button { Text = "Stop", AutoSize = true };
            _stop.Click += (s, e) => StopServer();
            flow.Controls.Add(_start);
            flow.Controls.Add(_stop);
            _status = new Label { AutoSize = true, Margin = new Padding(12, 7, 0, 0) };
            flow.Controls.Add(_status);
            _url = new Label { AutoSize = true, Margin = new Padding(12, 7, 0, 0), Font = new Font("Consolas", 9f) };
            flow.Controls.Add(_url);
            _error = new Label { AutoSize = true, ForeColor = Color.Firebrick, Margin = new Padding(12, 7, 0, 0), MaximumSize = new Size(UiScale.S(900), 0) };
            flow.Controls.Add(_error);
            return flow;
        }

        private Control BuildTokenPanel()
        {
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(6, 0, 6, 0) };
            flow.Controls.Add(new Label { Text = "Token", AutoSize = true, Margin = new Padding(0, 7, 4, 0) });
            _token = new TextBox { ReadOnly = true, UseSystemPasswordChar = true, Width = UiScale.S(300), Font = new Font("Consolas", 9f) };
            flow.Controls.Add(_token);
            _showToken = new Button { Text = "Show", AutoSize = true };
            _showToken.Click += (s, e) =>
            {
                _token.UseSystemPasswordChar = !_token.UseSystemPasswordChar;
                _showToken.Text = _token.UseSystemPasswordChar ? "Show" : "Hide";
            };
            flow.Controls.Add(_showToken);
            var copy = new Button { Text = "Copy", AutoSize = true };
            copy.Click += (s, e) => CopyText(_host.Settings.Token);
            flow.Controls.Add(copy);
            var regen = new Button { Text = "Regenerate...", AutoSize = true };
            regen.Click += (s, e) => RegenerateToken();
            flow.Controls.Add(regen);
            return flow;
        }

        private Control BuildSnippets()
        {
            var box = new GroupBox { Text = "Setup snippets", Dock = DockStyle.Fill, Padding = new Padding(6, 4, 6, 4) };
            var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 3 };
            for (int i = 0; i < 3; i++) table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            table.Controls.Add(new Label { Text = "Any MCP client (Streamable HTTP)", AutoSize = true }, 0, 0);
            table.Controls.Add(new Label { Text = "Claude Code command", AutoSize = true }, 1, 0);
            table.Controls.Add(new Label { Text = "stdio clients via mcp-remote (e.g. Claude Desktop)", AutoSize = true }, 2, 0);
            _genericBox = SnippetBox();
            _cmdBox = SnippetBox();
            _jsonBox = SnippetBox();
            table.Controls.Add(_genericBox, 0, 1);
            table.Controls.Add(_cmdBox, 1, 1);
            table.Controls.Add(_jsonBox, 2, 1);

            var boxes = new[] { _genericBox, _cmdBox, _jsonBox };
            for (int i = 0; i < boxes.Length; i++)
            {
                var target = boxes[i];
                var copy = new Button { Text = "Copy", AutoSize = true };
                copy.Click += (s, e) => CopyText(target.Text);
                var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
                row.Controls.Add(copy);
                if (i == 0)
                    row.Controls.Add(new Label { Text = "Snippets contain the secret token; do not share them.", AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(6, 7, 0, 0) });
                table.Controls.Add(row, i, 2);
            }
            box.Controls.Add(table);
            return box;
        }

        private static TextBox SnippetBox()
        {
            return new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
                Font = new Font("Consolas", 8.5f), WordWrap = true
            };
        }

        private Control BuildTabs()
        {
            _tabs = new TabControl { Dock = DockStyle.Fill };
            _connTab = new TabPage("Connections");
            _connTab.Controls.Add(BuildConnectionsTab());
            var auditTab = new TabPage("Audit log");
            auditTab.Controls.Add(BuildAuditTab());
            var diagTab = new TabPage("Diagnostics");
            diagTab.Controls.Add(BuildDiagnosticsTab());
            _tabs.TabPages.Add(_connTab);
            _tabs.TabPages.Add(auditTab);
            _tabs.TabPages.Add(diagTab);
            _tabs.SelectedIndexChanged += (s, e) => { if (_tabs.SelectedTab == _connTab) RefreshConnections(); };
            return _tabs;
        }

        private Control BuildConnectionsTab()
        {
            var panel = new Panel { Dock = DockStyle.Fill };
            _connGrid = NewGrid();
            _connGrid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Enabled for MCP", FillWeight = 9 });
            _connGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Name", ReadOnly = true, FillWeight = 22 });
            _connGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Org URL", ReadOnly = true, FillWeight = 28 });
            _connGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Environment label", ReadOnly = true, FillWeight = 14 });
            _connGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Auth", ReadOnly = true, FillWeight = 12 });
            _connGrid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Prod", FillWeight = 6 });
            var mode = new DataGridViewComboBoxColumn { HeaderText = "Write mode", FillWeight = 18, FlatStyle = FlatStyle.Flat };
            mode.Items.AddRange("ReadOnly", "Write", "WriteWithConfirm");
            _connGrid.Columns.Add(mode);
            _connGrid.ReadOnly = false;
            _connGrid.CurrentCellDirtyStateChanged += (s, e) =>
            {
                if (_connGrid.IsCurrentCellDirty) _connGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            _connGrid.CellValueChanged += (s, e) =>
            {
                if (_loading || e.RowIndex < 0 || (e.ColumnIndex != 0 && e.ColumnIndex != 5 && e.ColumnIndex != 6)) return;
                var row = _connGrid.Rows[e.RowIndex];
                var col = e.ColumnIndex;
                // Never show a modal prompt from inside CommitEdit/CellValueChanged; do it after the grid has settled.
                PostToUi(() => ApplyConnChange(row, col));
            };
            _connGrid.DataError += (s, e) => e.ThrowException = false;

            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(2) };
            var refresh = new Button { Text = "Refresh", AutoSize = true };
            refresh.Click += (s, e) => RefreshConnections();
            bottom.Controls.Add(refresh);
            _connHint = new Label { AutoSize = true, ForeColor = Color.DarkOrange, Margin = new Padding(8, 7, 0, 0) };
            bottom.Controls.Add(_connHint);
            var foot = new Label
            {
                Dock = DockStyle.Bottom, AutoSize = false, Height = UiScale.S(38), ForeColor = Color.DimGray, Padding = new Padding(4, 2, 4, 2),
                Text = "Every connection is treated as production, so each write needs your approval. Unticking \"Prod\" asks you to confirm by typing the connection name. " +
                       "Only connections ticked \"Enabled for MCP\" are visible to MCP clients; all others are hidden and refused."
            };
            panel.Controls.Add(_connGrid);
            panel.Controls.Add(foot);
            panel.Controls.Add(bottom);
            return panel;
        }

        private Control BuildAuditTab()
        {
            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
            _auditGrid = NewGrid();
            foreach (var h in new[] { "Time", "Tool", "Connection", "Impersonated", "Outcome", "Duration ms", "Summary" })
                _auditGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = h, ReadOnly = true, FillWeight = h == "Summary" ? 40 : h == "Time" || h == "Outcome" || h == "Duration ms" ? 9 : 15 });
            _auditGrid.SelectionChanged += (s, e) => ShowAuditDetail();

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(2) };
            var open = new Button { Text = "Open log folder", AutoSize = true };
            open.Click += (s, e) => OpenLogFolder();
            var clear = new Button { Text = "Clear view", AutoSize = true };
            clear.Click += (s, e) => { _auditGrid.Rows.Clear(); _auditDetail.Clear(); };
            buttons.Controls.Add(open);
            buttons.Controls.Add(clear);
            split.Panel1.Controls.Add(_auditGrid);
            split.Panel1.Controls.Add(buttons);

            _auditDetail = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Dock = DockStyle.Fill, Font = new Font("Consolas", 9f)
            };
            split.Panel2.Controls.Add(_auditDetail);
            EventHandler place = null;
            place = (s, e) =>
            {
                if (split.Height < 100) return;
                split.SizeChanged -= place;
                try { split.SplitterDistance = (int)(split.Height * 0.6); } catch { }
            };
            split.SizeChanged += place;
            return split;
        }

        private Control BuildDiagnosticsTab()
        {
            var panel = new Panel { Dock = DockStyle.Fill };
            _sessionsLabel = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4) };
            _logBox = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Dock = DockStyle.Fill, Font = new Font("Consolas", 9f)
            };
            panel.Controls.Add(_logBox);
            panel.Controls.Add(_sessionsLabel);
            return panel;
        }

        private static DataGridView NewGrid()
        {
            return new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                ReadOnly = true, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = SystemColors.Window,
                MultiSelect = false
            };
        }

        // ---- server ------------------------------------------------------------------------------------------

        private static decimal Clamp(int port)
        {
            return Math.Min(65535, Math.Max(1024, port));
        }

        private void OnPortChanged(object sender, EventArgs e)
        {
            if (_loading || _host.IsRunning) return;
            try
            {
                _host.Settings.Port = (int)_port.Value;
                _host.SaveSettings();
            }
            catch (Exception ex) { _error.Text = "Could not save settings: " + ex.Message; }
            RefreshSnippets();
            UpdateServerUi();
        }

        private void StartServer()
        {
            _error.Text = "";
            try
            {
                _port.Validate();
                _host.Settings.Port = (int)_port.Value;
                _host.Start();
            }
            catch (Exception ex)
            {
                _error.Text = ex.Message;
                MessageBox.Show(this, ex.Message, "Could not start MCP server", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            UpdateServerUi();
        }

        private void StopServer()
        {
            _error.Text = "";
            try { _host.Stop(); }
            catch (Exception ex) { _error.Text = ex.Message; }
            UpdateServerUi();
        }

        private void RegenerateToken()
        {
            var answer = MessageBox.Show(this,
                "Regenerating the token disconnects all clients. Every MCP client must be reconfigured with the new token.\r\n\r\nContinue?",
                "Regenerate token", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;
            try
            {
                _host.RegenerateToken();
                RefreshSnippets();
            }
            catch (Exception ex) { ShowError(ex); }
        }

        private void UpdateServerUi()
        {
            var running = _host.IsRunning;
            _status.Text = (running ? "● Running" : "● Stopped");
            _status.ForeColor = running ? Color.SeaGreen : Color.Firebrick;
            _url.Text = _host.Url;
            _port.Enabled = !running;
            _start.Enabled = !running;
            _stop.Enabled = running;
        }

        private void RefreshSnippets()
        {
            _token.Text = _host.Settings.Token ?? "";
            _genericBox.Text = _host.GenericClientConfig;
            _cmdBox.Text = _host.ClaudeCodeCommand;
            _jsonBox.Text = _host.McpRemoteConfig;
        }

        private void RefreshAll()
        {
            UpdateServerUi();
            RefreshSnippets();
            RefreshBanner();
            RefreshSessions();
        }

        // ---- banner / timer ---------------------------------------------------------------------------------

        private void OnTick()
        {
            if (_closed) return;
            try
            {
                _host.Impersonation.Sweep();
                RefreshBanner();
                RefreshSessions();
                UpdateServerUi();
                if (++_tickCount % 5 == 0) CheckConnectionsChanged();
            }
            catch { }
        }

        private void OnImpersonationChanged()
        {
            PostToUi(RefreshBanner);
        }

        private void RefreshBanner()
        {
            var active = _host.Impersonation.Active();
            if (active.Count == 0) { _banner.Visible = false; return; }
            var lines = active.OrderBy(a => a.ExpiresUtc).Select(a =>
            {
                var left = a.ExpiresUtc - DateTime.UtcNow;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                return a.ConnectionName + " as " + a.Label + " (" + (int)left.TotalMinutes + ":" + left.Seconds.ToString("00") + " left)";
            }).ToList();
            _bannerText.Text = "IMPERSONATING: " + string.Join("  |  ", lines);
            _banner.Visible = true;
        }

        private void RefreshSessions()
        {
            _sessionsLabel.Text = "Active MCP sessions: " + _host.Sessions.Count;
        }

        // ---- connections ------------------------------------------------------------------------------------

        private void RefreshConnections()
        {
            if (_host == null || _connGrid == null) return;
            if (_connGrid.IsCurrentCellInEditMode) return;
            _loading = true;
            try
            {
                _connHint.Text = "";
                _connGrid.Rows.Clear();
                var list = _host.Connections.ListAll();
                _connSignature = ConnSignature(list);
                foreach (var c in list)
                {
                    var policy = _host.Guard.GetPolicy(c);
                    var idx = _connGrid.Rows.Add(_host.Connections.IsEnabled(c.Id), c.Name, c.OrgUrl, c.EnvironmentLabel, c.AuthType, policy.IsProd, policy.Mode.ToString());
                    _connGrid.Rows[idx].Tag = c;
                }
            }
            catch (Exception ex)
            {
                _connHint.Text = "Could not list connections: " + ex.Message;
            }
            finally { _loading = false; }
        }

        private static string ConnSignature(System.Collections.Generic.IList<ConnectionInfo> list)
        {
            return string.Join("|", list.Select(c => c.Id + ":" + c.Name + ":" + c.OrgUrl));
        }

        private void CheckConnectionsChanged()
        {
            if (_tabs == null || _tabs.SelectedTab != _connTab || _connGrid.IsCurrentCellInEditMode) return;
            try
            {
                if (ConnSignature(_host.Connections.ListAll()) != _connSignature) RefreshConnections();
            }
            catch { }
        }

        private static int Rank(WriteMode m)
        {
            return m == WriteMode.ReadOnly ? 0 : m == WriteMode.WriteWithConfirm ? 1 : 2;
        }

        private void ApplyConnChange(DataGridViewRow row, int column)
        {
            if (row.DataGridView == null) return; // grid was refreshed meanwhile
            var conn = row.Tag as ConnectionInfo;
            if (conn == null) return;
            var wasLoading = _loading;
            _loading = true;
            try
            {
                var prod = row.Cells[5].Value is bool && (bool)row.Cells[5].Value;
                var requested = ParseMode(row.Cells[6].Value as string);
                var cs = _host.Settings.GetOrCreate(conn.Id);
                _connHint.Text = "";

                if (column == 0)
                {
                    var enable = row.Cells[0].Value is bool && (bool)row.Cells[0].Value;
                    cs.Enabled = enable;
                    if (!enable) _host.Impersonation.EndConnection(conn.Id);
                    _host.SaveSettings();
                    _connHint.Text = enable ? "'" + conn.Name + "' is now visible to MCP clients (" + cs.Mode + ")." : "'" + conn.Name + "' is no longer visible to MCP clients.";
                    return;
                }

                var prevAckUtc = cs.NotProdAcknowledgedUtc;
                var prevAckBy = cs.NotProdAcknowledgedBy;
                if (column == 5)
                {
                    if (prod)
                    {
                        // Turning protection back on never needs confirmation.
                        cs.NotProdAcknowledgedUtc = null;
                        cs.NotProdAcknowledgedBy = null;
                    }
                    else
                    {
                        if (!NotProdAcknowledgeDialog.Ask(this, conn.Name, conn.OrgUrl))
                        {
                            row.Cells[5].Value = true;
                            _connHint.Text = "'" + conn.Name + "' is still treated as production.";
                            return;
                        }
                        cs.NotProdAcknowledgedUtc = DateTime.UtcNow;
                        cs.NotProdAcknowledgedBy = Environment.UserDomainName + "\\" + Environment.UserName;
                        _connHint.Text = "'" + conn.Name + "' marked as NOT production by " + cs.NotProdAcknowledgedBy + ".";
                    }
                }

                var mode = requested;
                if (prod && mode == WriteMode.Write)
                {
                    mode = WriteMode.WriteWithConfirm;
                    _connHint.Text = "Production connections always require confirmation: Write mode set to WriteWithConfirm for " + conn.Name + ".";
                }

                if (Rank(mode) > Rank(cs.Mode))
                {
                    var answer = MessageBox.Show(this,
                        "The agent will be able to modify data in '" + conn.Name + "' (" + mode + ")." + (prod ? "\r\n\r\nThis connection is flagged as PRODUCTION." : "") + "\r\n\r\nAllow?",
                        "Enable writes", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                    if (answer != DialogResult.Yes)
                    {
                        mode = cs.Mode;
                        if (column == 5)
                        {
                            cs.NotProdAcknowledgedUtc = prevAckUtc;
                            cs.NotProdAcknowledgedBy = prevAckBy;
                            row.Cells[5].Value = !prod;
                        }
                    }
                }

                cs.Mode = mode;
                row.Cells[6].Value = mode.ToString();
                _host.SaveSettings();
            }
            catch (Exception ex) { _connHint.Text = "Could not save: " + ex.Message; }
            finally { _loading = wasLoading; }
        }

        private static WriteMode ParseMode(string s)
        {
            WriteMode m;
            return Enum.TryParse(s, out m) ? m : WriteMode.ReadOnly;
        }

        // ---- audit log --------------------------------------------------------------------------------------

        private void LoadAuditHistory()
        {
            foreach (var e in _host.Audit.Recent().Reverse()) AddAuditRow(e);
        }

        private void OnAuditEntry(AuditEntry entry)
        {
            _auditQueue.Enqueue(entry);
            AuditEntry dropped;
            while (_auditQueue.Count > MaxAuditRows) _auditQueue.TryDequeue(out dropped);
            if (System.Threading.Interlocked.Exchange(ref _auditDrainScheduled, 1) == 0 && !PostToUi(DrainAudit))
                System.Threading.Interlocked.Exchange(ref _auditDrainScheduled, 0);
        }

        private void DrainAudit()
        {
            System.Threading.Interlocked.Exchange(ref _auditDrainScheduled, 0);
            AuditEntry e;
            while (_auditQueue.TryDequeue(out e)) AddAuditRow(e);
        }

        private void AddAuditRow(AuditEntry e)
        {
            var idx = 0;
            _auditGrid.Rows.Insert(idx, e.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), e.Tool, e.Connection,
                e.ImpersonatedUser, e.Outcome, e.DurationMs, e.Summary);
            var row = _auditGrid.Rows[idx];
            row.Tag = e;
            if (string.Equals(e.Outcome, "error", StringComparison.OrdinalIgnoreCase)) row.DefaultCellStyle.BackColor = Color.FromArgb(255, 205, 205);
            else if (string.Equals(e.Outcome, "denied", StringComparison.OrdinalIgnoreCase)) row.DefaultCellStyle.BackColor = Color.FromArgb(255, 210, 150);
            while (_auditGrid.Rows.Count > MaxAuditRows) _auditGrid.Rows.RemoveAt(_auditGrid.Rows.Count - 1);
        }

        private void ShowAuditDetail()
        {
            var row = _auditGrid.CurrentRow;
            var e = row == null ? null : row.Tag as AuditEntry;
            if (e == null) { _auditDetail.Text = ""; return; }
            var sb = new StringBuilder();
            sb.AppendLine("Time:         " + e.TimestampUtc.ToLocalTime().ToString("o"));
            sb.AppendLine("Tool:         " + e.Tool);
            sb.AppendLine("Connection:   " + e.Connection);
            sb.AppendLine("Impersonated: " + e.ImpersonatedUser);
            sb.AppendLine("Outcome:      " + e.Outcome + " (" + e.DurationMs + " ms)");
            sb.AppendLine("Session:      " + e.Session);
            sb.AppendLine("Client:       " + e.Client);
            sb.AppendLine("Summary:      " + e.Summary);
            sb.AppendLine();
            sb.AppendLine("Arguments:");
            sb.AppendLine(e.Arguments == null ? "(none)" : e.Arguments.ToString(Formatting.Indented));
            _auditDetail.Text = sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        private void OpenLogFolder()
        {
            try
            {
                Directory.CreateDirectory(_host.LogFolder);
                Process.Start(new ProcessStartInfo(_host.LogFolder) { UseShellExecute = true });
            }
            catch (Exception ex) { ShowError(ex); }
        }

        // ---- diagnostics ------------------------------------------------------------------------------------

        private void OnLog(string message)
        {
            _logQueue.Enqueue(DateTime.Now.ToString("HH:mm:ss") + "  " + message);
            string dropped;
            while (_logQueue.Count > MaxLogLines) _logQueue.TryDequeue(out dropped);
            if (System.Threading.Interlocked.Exchange(ref _logDrainScheduled, 1) == 0 && !PostToUi(DrainLog))
                System.Threading.Interlocked.Exchange(ref _logDrainScheduled, 0);
        }

        private void DrainLog()
        {
            System.Threading.Interlocked.Exchange(ref _logDrainScheduled, 0);
            var sb = new StringBuilder();
            string line;
            while (_logQueue.TryDequeue(out line)) { sb.AppendLine(line); _logLines++; }
            if (sb.Length == 0) return;
            _logBox.AppendText(sb.ToString());
            if (_logLines > MaxLogLines)
            {
                var lines = _logBox.Lines;
                var keep = lines.Skip(lines.Length - MaxLogLines).ToArray();
                _logBox.Lines = keep;
                _logLines = keep.Length;
                _logBox.SelectionStart = _logBox.TextLength;
                _logBox.ScrollToCaret();
            }
        }

        // ---- helpers ----------------------------------------------------------------------------------------

        private bool PostToUi(Action action)
        {
            if (_closed || IsDisposed || !IsHandleCreated) return false;
            try
            {
                BeginInvoke((Action)(() => { if (!_closed && !IsDisposed) action(); }));
                return true;
            }
            catch (InvalidOperationException) { return false; } // includes ObjectDisposedException
        }

        private void CopyText(string text)
        {
            try { if (!string.IsNullOrEmpty(text)) Clipboard.SetText(text); }
            catch (Exception ex) { ShowError(ex); }
        }

        private void ShowError(Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Dataverse MCP Multiplexer", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        public override void ClosingPlugin(PluginCloseInfo info)
        {
            base.ClosingPlugin(info); // asks "close this tab?" unless silent / close-all; may set Cancel
            if (info.Cancel || _host == null) return;
            try { _host.SaveSettings(); } catch { }
            // Teardown (server stop, handlers, timer) happens in Dispose, which the host always runs when the tab form closes.
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _closed = true;
                try { _timer.Stop(); _timer.Dispose(); } catch { }
                if (_host != null)
                {
                    try
                    {
                        _host.Impersonation.Changed -= OnImpersonationChanged;
                        _host.Audit.EntryAdded -= OnAuditEntry;
                        _host.Log -= OnLog;
                    }
                    catch { }
                    try { _host.Dispose(); } catch { } // stops the listener, drops sessions, ends impersonation
                }
                if (_ownsActive)
                {
                    lock (ActiveGate) { if (ReferenceEquals(_active, this)) _active = null; }
                }
            }
            base.Dispose(disposing);
        }
    }

    internal static class UiScale
    {
        private static float _k;

        public static int S(int px)
        {
            if (_k <= 0)
            {
                try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) _k = g.DpiX / 96f; }
                catch { _k = 1f; }
                if (_k < 1f) _k = 1f;
            }
            return (int)Math.Round(px * _k);
        }
    }
}
