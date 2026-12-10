using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DataverseMcpMultiplexer.Guardrails;

namespace DataverseMcpMultiplexer.Plugin
{
    public sealed class ConfirmDialogPrompt : IConfirmPrompt
    {
        private readonly Control _owner;
        private readonly object _gate = new object();

        public ConfirmDialogPrompt(Control owner)
        {
            _owner = owner;
        }

        public bool Confirm(ConfirmRequest r)
        {
            // One prompt at a time: concurrent write requests queue here and are each shown in turn.
            lock (_gate)
            {
                if (_owner == null || _owner.IsDisposed || !_owner.IsHandleCreated) return false;
                var state = 0; // 0 = queued on UI thread, 1 = dialog running, 2 = abandoned by the worker
                var result = false;
                try
                {
                    var ar = _owner.BeginInvoke((Action)(() =>
                    {
                        if (System.Threading.Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
                        using (var dlg = new ConfirmForm(r))
                            result = dlg.ShowDialog() == DialogResult.Yes;
                    }));
                    // If the UI thread never picks the request up (busy/blocked), give up and deny rather than hang the worker.
                    var deadline = DateTime.UtcNow.AddSeconds(Math.Max(5, r.TimeoutSeconds) + 30);
                    while (!ar.AsyncWaitHandle.WaitOne(500))
                    {
                        if (_owner.IsDisposed) { System.Threading.Interlocked.Exchange(ref state, 2); return false; }
                        if (DateTime.UtcNow > deadline &&
                            System.Threading.Interlocked.CompareExchange(ref state, 2, 0) == 0) return false;
                    }
                    return System.Threading.Volatile.Read(ref result);
                }
                catch (Exception)
                {
                    System.Threading.Interlocked.Exchange(ref state, 2);
                    return false;
                }
            }
        }

        private sealed class ConfirmForm : Form
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct FLASHWINFO
            {
                public uint cbSize;
                public IntPtr hwnd;
                public uint dwFlags;
                public uint uCount;
                public uint dwTimeout;
            }

            [DllImport("user32.dll")]
            private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

            private readonly int _timeoutSeconds;
            private readonly Stopwatch _clock = new Stopwatch();
            private readonly Label _countdown;
            private readonly Button _deny;
            private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 250 };

            public ConfirmForm(ConfirmRequest r)
            {
                _timeoutSeconds = Math.Max(5, r.TimeoutSeconds);
                Text = (r.IsProd ? "PRODUCTION - " : "") + (r.Title ?? "Confirm write");
                FormBorderStyle = FormBorderStyle.FixedDialog;
                ControlBox = false;
                MinimizeBox = false;
                MaximizeBox = false;
                ShowInTaskbar = true;
                TopMost = true;
                StartPosition = FormStartPosition.CenterScreen;
                ClientSize = new Size(UiScale.S(560), UiScale.S(420));
                var textWidth = UiScale.S(530);

                var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10) };
                table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

                var name = new Label
                {
                    Text = r.ConnectionName + "  -  " + r.OrgUrl,
                    Font = new Font(Font, FontStyle.Bold),
                    AutoSize = true, MaximumSize = new Size(textWidth, 0), Margin = new Padding(0, 0, 0, 6)
                };
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                table.Controls.Add(name);

                if (r.IsProd)
                {
                    table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    table.Controls.Add(new Label
                    {
                        Text = "PRODUCTION", BackColor = Color.Firebrick, ForeColor = Color.White,
                        Font = new Font(Font.FontFamily, 11f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleCenter,
                        Dock = DockStyle.Top, Height = UiScale.S(28), Margin = new Padding(0, 0, 0, 6)
                    });
                }

                var op = new Label
                {
                    Text = "Operation: " + r.Operation + (string.IsNullOrEmpty(r.Description) ? "" : "\r\n" + r.Description),
                    AutoSize = true, MaximumSize = new Size(textWidth, 0), Margin = new Padding(0, 0, 0, 6)
                };
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                table.Controls.Add(op);

                if (!string.IsNullOrEmpty(r.ImpersonatedUser))
                {
                    table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    table.Controls.Add(new Label
                    {
                        Text = "Impersonating: " + r.ImpersonatedUser, ForeColor = Color.Firebrick,
                        Font = new Font(Font, FontStyle.Bold), AutoSize = true, MaximumSize = new Size(textWidth, 0), Margin = new Padding(0, 0, 0, 6)
                    });
                }

                var payload = new TextBox
                {
                    Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                    Font = new Font("Consolas", 9f), Dock = DockStyle.Fill, Text = r.PayloadJson ?? "(no payload)"
                };
                table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                table.Controls.Add(payload);

                _countdown = new Label { AutoSize = true, Margin = new Padding(0, 6, 0, 6) };
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                table.Controls.Add(_countdown);

                var allow = new Button { Text = "Allow", Size = new Size(UiScale.S(110), UiScale.S(32)), DialogResult = DialogResult.Yes };
                _deny = new Button { Text = "Deny", Size = new Size(UiScale.S(110), UiScale.S(32)), DialogResult = DialogResult.No };
                var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true };
                buttons.Controls.Add(_deny);
                buttons.Controls.Add(allow);
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                table.Controls.Add(buttons);

                Controls.Add(table);
                AcceptButton = _deny;
                CancelButton = _deny;
                ActiveControl = _deny;

                _timer.Tick += (s, e) => Tick();
                UpdateCountdown(_timeoutSeconds);
            }

            private void Tick()
            {
                if (DialogResult != DialogResult.None) { _timer.Stop(); return; } // user already answered
                var left = _timeoutSeconds - (int)_clock.Elapsed.TotalSeconds;
                if (left <= 0)
                {
                    _timer.Stop();
                    DialogResult = DialogResult.No;
                    Close();
                    return;
                }
                UpdateCountdown(left);
            }

            private void UpdateCountdown(int left)
            {
                _countdown.Text = "Auto-deny in " + left + " s";
            }

            protected override void OnShown(EventArgs e)
            {
                base.OnShown(e);
                _clock.Start();
                _timer.Start();
                Activate();
                _deny.Focus();
                try
                {
                    var fi = new FLASHWINFO { hwnd = Handle, dwFlags = 3 | 12, uCount = 5, dwTimeout = 0 };
                    fi.cbSize = (uint)Marshal.SizeOf(typeof(FLASHWINFO));
                    FlashWindowEx(ref fi);
                }
                catch { }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _timer.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
