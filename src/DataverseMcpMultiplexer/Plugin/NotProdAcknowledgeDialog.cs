using System;
using System.Drawing;
using System.Windows.Forms;

namespace DataverseMcpMultiplexer.Plugin
{
    /// <summary>
    /// The only way to mark a connection as not production. The user must type the connection name exactly and tick an
    /// acknowledgement; Cancel is the default and closing the window counts as Cancel.
    /// </summary>
    internal sealed class NotProdAcknowledgeDialog : Form
    {
        private readonly string _expectedName;
        private readonly TextBox _nameBox;
        private readonly CheckBox _ack;
        private readonly Button _ok;

        private NotProdAcknowledgeDialog(string connectionName, string orgUrl)
        {
            _expectedName = connectionName ?? string.Empty;

            Text = "Remove production protection";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            Width = UiScale.S(560);
            Padding = new Padding(UiScale.S(12));

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };

            var title = new Label
            {
                AutoSize = true, MaximumSize = new Size(UiScale.S(520), 0), ForeColor = Color.Firebrick,
                Font = new Font(Font, FontStyle.Bold),
                Text = "You are about to mark '" + _expectedName + "' as NOT production."
            };
            var body = new Label
            {
                AutoSize = true, MaximumSize = new Size(UiScale.S(520), 0), Margin = new Padding(0, UiScale.S(8), 0, UiScale.S(8)),
                Text = (string.IsNullOrEmpty(orgUrl) ? "" : "Environment: " + orgUrl + "\r\n\r\n") +
                       "Every connection is treated as production by default, so each write the agent makes must be approved by you in a dialog.\r\n\r\n" +
                       "If you continue and this connection's write mode is \"Write\", the agent will be able to create, update and DELETE data, " +
                       "run arbitrary SDK messages and Web API calls, import solutions and disable plugin steps WITHOUT asking you first. " +
                       "Mistakes or instructions hidden in data the agent reads could cause damage that undo cannot fully reverse " +
                       "(cascaded deletes, plugin side effects, integrations, emails).\r\n\r\n" +
                       "Only do this for a development or sandbox environment whose data you can afford to lose.\r\n\r\n" +
                       "Type the connection name to confirm:"
            };
            _nameBox = new TextBox { Width = UiScale.S(520) };
            _ack = new CheckBox
            {
                AutoSize = true, MaximumSize = new Size(UiScale.S(520), 0), Margin = new Padding(0, UiScale.S(8), 0, UiScale.S(8)),
                Text = "I understand that this could be harmful, that this environment is not production, and that the agent may write to it without asking me."
            };

            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true };
            var cancel = new Button { Text = "Cancel (keep as production)", AutoSize = true, DialogResult = DialogResult.Cancel };
            _ok = new Button { Text = "Mark as not production", AutoSize = true, DialogResult = DialogResult.OK, Enabled = false };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(_ok);

            layout.Controls.Add(title);
            layout.Controls.Add(body);
            layout.Controls.Add(_nameBox);
            layout.Controls.Add(_ack);
            layout.Controls.Add(buttons);
            Controls.Add(layout);

            AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
            CancelButton = cancel; // Enter does not confirm; Esc cancels
            ActiveControl = cancel;

            _nameBox.TextChanged += (s, e) => UpdateOk();
            _ack.CheckedChanged += (s, e) => UpdateOk();
        }

        private void UpdateOk()
        {
            _ok.Enabled = _ack.Checked && _expectedName.Length > 0 &&
                string.Equals(_nameBox.Text.Trim(), _expectedName.Trim(), StringComparison.Ordinal);
        }

        /// <summary>True only when the user typed the exact connection name, ticked the acknowledgement and pressed the confirm button.</summary>
        public static bool Ask(IWin32Window owner, string connectionName, string orgUrl)
        {
            using (var d = new NotProdAcknowledgeDialog(connectionName, orgUrl))
                return d.ShowDialog(owner) == DialogResult.OK && d._ok.Enabled;
        }
    }
}
