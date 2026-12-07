using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MonitorBrightness
{
    public sealed class MainForm : Form
    {
        private const string AppTitle = "Monitor Brightness";
        private const string StartupRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupValueName = "MonitorBrightness";

        private static readonly Color BgColor = Color.FromArgb(26, 27, 32);
        private static readonly Color CardColor = Color.FromArgb(36, 38, 46);
        private static readonly Color BorderColor = Color.FromArgb(54, 57, 68);
        private static readonly Color TextPrimary = Color.FromArgb(242, 244, 248);
        private static readonly Color TextMuted = Color.FromArgb(158, 164, 178);
        private static readonly Color AccentBlue = Color.FromArgb(96, 205, 255);
        private static readonly Color AccentAmber = Color.FromArgb(255, 198, 92);

        private readonly DisplayController _controller;
        private readonly NotifyIcon _trayIcon;
        private readonly Icon _appIcon;
        private readonly Panel _headerPanel;
        private readonly Panel _cardsPanel;
        private readonly Panel _footerPanel;
        private readonly Label _statusLabel;
        private readonly Button _autoHideButton;
        private readonly Timer _refreshDebounceTimer;
        private readonly ToolTip _toolTip;
        private readonly List<MonitorRowControls> _rows = new List<MonitorRowControls>();

        private ToolStripMenuItem _autoHideMenuItem;
        private ToolStripMenuItem _startupMenuItem;

        private bool _allowInitialShow;
        private bool _autoHideOnBlur;
        private bool _allowClose;
        private bool _hasBeenPositioned;
        private Point _dragStartPoint;
        private bool _draggingWindow;

        private sealed class MonitorRowControls
        {
            public MonitorDevice Device;
            public Panel Card;
            public BrightnessSlider Slider;
            public Label PercentLabel;
        }

        public MainForm(bool startMinimized)
        {
            _controller = new DisplayController();
            _controller.ErrorOccurred += OnControllerError;
            _controller.ExternalBrightnessChanged += OnExternalBrightnessChanged;

            _appIcon = CreateSunIcon(32);
            _toolTip = new ToolTip();
            _allowInitialShow = !startMinimized;

            AutoScaleMode = AutoScaleMode.Font;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = !startMinimized;
            StartPosition = FormStartPosition.Manual;
            BackColor = BgColor;
            ForeColor = TextPrimary;
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            KeyPreview = true;
            DoubleBuffered = true;
            Text = AppTitle;
            Icon = _appIcon;
            Width = 380;
            Height = 260;

            _refreshDebounceTimer = new Timer { Interval = 850 };
            _refreshDebounceTimer.Tick += (s, e) =>
            {
                _refreshDebounceTimer.Stop();
                ReloadMonitors();
            };

            // Header
            _headerPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 46,
                Padding = new Padding(14, 8, 10, 4),
                BackColor = BgColor
            };
            _headerPanel.MouseDown += HeaderMouseDown;
            _headerPanel.MouseMove += HeaderMouseMove;
            _headerPanel.MouseUp += HeaderMouseUp;
            _headerPanel.Paint += HeaderPaint;

            var titleLabel = new Label
            {
                Text = AppTitle,
                ForeColor = TextPrimary,
                Font = new Font("Segoe UI Semibold", 10.5f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(38, 13),
                BackColor = Color.Transparent
            };
            titleLabel.MouseDown += HeaderMouseDown;
            titleLabel.MouseMove += HeaderMouseMove;
            titleLabel.MouseUp += HeaderMouseUp;

            var closeBtn = CreateHeaderButton("×", "Exit application", 342, (s, e) => ExitApplication());
            var trayBtn = CreateHeaderButton("—", "Hide to system tray", 310, (s, e) => HideToTray());
            _autoHideButton = CreateHeaderButton("Pin", "Toggle auto-hide when clicking outside", 268, (s, e) => ToggleAutoHide());
            _autoHideButton.Width = 38;
            _autoHideButton.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            var refreshBtn = CreateHeaderButton("↻", "Refresh connected monitors (F5)", 236, (s, e) => ReloadMonitors());

            _headerPanel.Controls.Add(titleLabel);
            _headerPanel.Controls.Add(refreshBtn);
            _headerPanel.Controls.Add(_autoHideButton);
            _headerPanel.Controls.Add(trayBtn);
            _headerPanel.Controls.Add(closeBtn);

            // Cards container
            _cardsPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(14, 4, 14, 4),
                AutoScroll = true,
                BackColor = BgColor
            };

            // Footer with status
            _footerPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 34,
                Padding = new Padding(14, 4, 14, 8),
                BackColor = BgColor
            };

            _statusLabel = new Label
            {
                Text = "Scroll wheel on a slider for ±5% • Esc hides to tray",
                ForeColor = TextMuted,
                Font = new Font("Segoe UI", 8f, FontStyle.Regular),
                Location = new Point(14, 7),
                Size = new Size(352, 20),
                AutoEllipsis = true
            };
            _footerPanel.Controls.Add(_statusLabel);

            Controls.Add(_cardsPanel);
            Controls.Add(_footerPanel);
            Controls.Add(_headerPanel);

            // System tray setup
            _trayIcon = new NotifyIcon
            {
                Icon = _appIcon,
                Text = AppTitle,
                Visible = true,
                ContextMenuStrip = BuildTrayMenu()
            };
            _trayIcon.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    TogglePopupFromTray();
                }
            };

            SystemEvents.DisplaySettingsChanged += OnDisplayOrPowerChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            UpdateAutoHideVisuals();
            ReloadMonitors();
            PositionNearTaskbar();

            if (startMinimized)
            {
                _autoHideOnBlur = true;
                UpdateAutoHideVisuals();
                // Ensure the window handle exists while hidden so single-instance messages and WMI sync work immediately.
                IntPtr ensureHandle = Handle;
                if (ensureHandle == IntPtr.Zero) { }
            }
        }

        protected override void SetVisibleCore(bool value)
        {
            if (!_allowInitialShow && value)
            {
                base.SetVisibleCore(false);
                return;
            }
            base.SetVisibleCore(value);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyRoundedWindowCorners();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(BorderColor, 1f))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            _controller.SyncAllBrightnessAsync();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (_autoHideOnBlur && !_allowClose && Visible)
            {
                HideToTray();
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                HideToTray();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.F5)
            {
                ReloadMonitors();
                e.Handled = true;
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Program.ShowWindowMessage)
            {
                ShowAndActivate();
                return;
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SystemEvents.DisplaySettingsChanged -= OnDisplayOrPowerChanged;
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                _refreshDebounceTimer.Dispose();
                _toolTip.Dispose();
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _controller.Dispose();
                _appIcon.Dispose();
            }
            base.Dispose(disposing);
        }

        private ContextMenuStrip BuildTrayMenu()
        {
            var menu = new ContextMenuStrip();

            var openItem = new ToolStripMenuItem("Show Brightness Controls");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += (s, e) => ShowAndActivate();
            menu.Items.Add(openItem);

            var refreshItem = new ToolStripMenuItem("Refresh Monitors");
            refreshItem.Click += (s, e) => ReloadMonitors();
            menu.Items.Add(refreshItem);

            menu.Items.Add(new ToolStripSeparator());

            _autoHideMenuItem = new ToolStripMenuItem("Auto-hide on focus loss")
            {
                CheckOnClick = true,
                Checked = _autoHideOnBlur
            };
            _autoHideMenuItem.Click += (s, e) =>
            {
                _autoHideOnBlur = _autoHideMenuItem.Checked;
                UpdateAutoHideVisuals();
            };
            menu.Items.Add(_autoHideMenuItem);

            _startupMenuItem = new ToolStripMenuItem("Start with Windows")
            {
                CheckOnClick = true,
                Checked = IsStartupEnabled()
            };
            _startupMenuItem.Click += (s, e) => ToggleStartup(_startupMenuItem.Checked);
            menu.Items.Add(_startupMenuItem);

            menu.Items.Add(new ToolStripSeparator());

            var exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += (s, e) => ExitApplication();
            menu.Items.Add(exitItem);

            return menu;
        }

        private Button CreateHeaderButton(string text, string tooltip, int x, EventHandler onClick)
        {
            var btn = new Button
            {
                Text = text,
                Size = new Size(28, 28),
                Location = new Point(x, 9),
                FlatStyle = FlatStyle.Flat,
                BackColor = BgColor,
                ForeColor = TextMuted,
                Font = new Font("Segoe UI", 10f, FontStyle.Regular),
                Cursor = Cursors.Hand,
                TabStop = false
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(46, 49, 58);
            btn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btn.Click += onClick;

            _toolTip.SetToolTip(btn, tooltip);
            return btn;
        }

        private void HeaderPaint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            DrawSunGlyph(g, new PointF(21f, 23f), 5.2f, AccentBlue);
        }

        private void ReloadMonitors()
        {
            List<MonitorDevice> devices = _controller.RefreshMonitors();

            _cardsPanel.SuspendLayout();
            _cardsPanel.Controls.Clear();
            _rows.Clear();

            if (devices.Count == 0)
            {
                var emptyCard = new Panel
                {
                    Width = _cardsPanel.ClientSize.Width - 28,
                    Height = 112,
                    BackColor = CardColor,
                    Location = new Point(14, 6),
                    Padding = new Padding(12)
                };
                emptyCard.Paint += PaintCardBorder;

                var msg = new Label
                {
                    Text = "No DDC/CI or brightness-capable monitors found.\n\nIf using an external monitor, check its on-screen menu (OSD) and ensure DDC/CI is enabled, then press Refresh (↻).",
                    ForeColor = TextMuted,
                    Font = new Font("Segoe UI", 8.8f),
                    Dock = DockStyle.Fill
                };
                emptyCard.Controls.Add(msg);
                _cardsPanel.Controls.Add(emptyCard);
                _statusLabel.Text = "0 controllable monitors detected";
                Height = 198;
            }
            else
            {
                int y = 4;
                int cardWidth = 352;
                int cardHeight = 84;
                int gap = 10;

                for (int i = 0; i < devices.Count; i++)
                {
                    MonitorDevice dev = devices[i];
                    Panel card = BuildMonitorCard(dev, cardWidth, cardHeight, y);
                    _cardsPanel.Controls.Add(card);
                    y += cardHeight + gap;
                }

                int extCount = 0;
                for (int i = 0; i < devices.Count; i++)
                {
                    if (devices[i].IsExternal) extCount++;
                }

                _statusLabel.Text = extCount > 0
                    ? string.Format("{0} external • {1} total display{2}", extCount, devices.Count, devices.Count == 1 ? "" : "s")
                    : string.Format("{0} internal display", devices.Count);

                int desiredHeight = 46 + 34 + Math.Min(devices.Count, 4) * (cardHeight + gap) + 10;
                Height = desiredHeight;
            }

            _cardsPanel.ResumeLayout();

            if (_hasBeenPositioned)
            {
                ClampToWorkingArea();
            }
        }

        private Panel BuildMonitorCard(MonitorDevice dev, int width, int height, int topY)
        {
            var card = new Panel
            {
                Location = new Point(14, topY),
                Size = new Size(width, height),
                BackColor = CardColor
            };
            card.Paint += PaintCardBorder;

            var nameLabel = new Label
            {
                Text = dev.Name,
                ForeColor = TextPrimary,
                Font = new Font("Segoe UI Semibold", 9.8f, FontStyle.Bold),
                Location = new Point(12, 10),
                AutoSize = true,
                MaximumSize = new Size(195, 22),
                AutoEllipsis = true
            };

            Color badgeColor = dev.IsExternal ? AccentBlue : AccentAmber;
            var badgeLabel = new Label
            {
                Text = dev.BackendLabel + (dev.IsPrimary ? " • Primary" : ""),
                ForeColor = badgeColor,
                BackColor = Color.FromArgb(46, 49, 59),
                Font = new Font("Segoe UI", 7.5f, FontStyle.Bold),
                AutoSize = true,
                Padding = new Padding(5, 2, 5, 2),
                Location = new Point(12, 32)
            };

            var percentLabel = new Label
            {
                Text = dev.CurrentPercent + "%",
                ForeColor = TextPrimary,
                Font = new Font("Segoe UI Semibold", 13f, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleRight,
                Size = new Size(64, 28),
                Location = new Point(width - 76, 10),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };

            var slider = new BrightnessSlider
            {
                Location = new Point(8, 50),
                Size = new Size(width - 16, 28),
                Value = dev.CurrentPercent,
                AccentColor = badgeColor,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };

            var row = new MonitorRowControls
            {
                Device = dev,
                Card = card,
                Slider = slider,
                PercentLabel = percentLabel
            };
            _rows.Add(row);

            slider.ValueChanged += (s, e) =>
            {
                OnSliderValueChanged(row, slider.Value);
            };

            card.Controls.Add(nameLabel);
            card.Controls.Add(badgeLabel);
            card.Controls.Add(percentLabel);
            card.Controls.Add(slider);

            return card;
        }

        private void PaintCardBorder(object sender, PaintEventArgs e)
        {
            var p = sender as Panel;
            if (p == null) return;
            using (var pen = new Pen(BorderColor, 1f))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
            }
        }

        private void OnSliderValueChanged(MonitorRowControls sourceRow, int newPercent)
        {
            sourceRow.PercentLabel.Text = newPercent + "%";
            sourceRow.Device.CurrentPercent = newPercent;
            _controller.SetBrightnessAsync(sourceRow.Device.Id, newPercent);
        }

        private void OnExternalBrightnessChanged(string monitorId, int newPercent)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(() => ApplyExternalBrightnessToRow(monitorId, newPercent)));
            }
            catch
            {
            }
        }

        private void ApplyExternalBrightnessToRow(string monitorId, int newPercent)
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                MonitorRowControls row = _rows[i];
                if (row.Device.Id == monitorId)
                {
                    if (row.Slider.IsDragging) return;
                    row.Device.CurrentPercent = newPercent;
                    row.Slider.Value = newPercent;
                    row.PercentLabel.Text = newPercent + "%";
                    break;
                }
            }
        }

        private void OnControllerError(string monitorId, string message)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _statusLabel.Text = message + " (Press ↻ to refresh)";
                }));
            }
            catch
            {
            }
        }

        private void OnDisplayOrPowerChanged(object sender, EventArgs e)
        {
            ScheduleMonitorReload();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                ScheduleMonitorReload();
            }
        }

        private void ScheduleMonitorReload()
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _refreshDebounceTimer.Stop();
                    _refreshDebounceTimer.Start();
                }));
            }
            catch
            {
            }
        }

        private void TogglePopupFromTray()
        {
            if (Visible && WindowState != FormWindowState.Minimized)
            {
                HideToTray();
            }
            else
            {
                PositionNearTaskbar();
                ShowAndActivate();
            }
        }

        public void ShowAndActivate()
        {
            _allowInitialShow = true;
            ShowInTaskbar = true;

            for (int i = 0; i < _rows.Count; i++)
            {
                MonitorRowControls row = _rows[i];
                if (!row.Slider.IsDragging)
                {
                    row.Slider.Value = row.Device.CurrentPercent;
                    row.PercentLabel.Text = row.Device.CurrentPercent + "%";
                }
            }

            if (!Visible)
            {
                if (!_hasBeenPositioned) PositionNearTaskbar();
                Show();
            }
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            Activate();
            BringToFront();
            _controller.SyncAllBrightnessAsync();
        }

        private void HideToTray()
        {
            Hide();
            ShowInTaskbar = false;
        }

        private void ExitApplication()
        {
            _allowClose = true;
            Close();
        }

        private void ToggleAutoHide()
        {
            _autoHideOnBlur = !_autoHideOnBlur;
            UpdateAutoHideVisuals();
        }

        private void UpdateAutoHideVisuals()
        {
            _autoHideButton.Text = _autoHideOnBlur ? "Auto" : "Pin";
            _autoHideButton.ForeColor = _autoHideOnBlur ? TextMuted : AccentBlue;
            if (_autoHideMenuItem != null)
            {
                _autoHideMenuItem.Checked = _autoHideOnBlur;
            }
        }

        private void PositionNearTaskbar()
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            int margin = 12;
            Location = new Point(area.Right - Width - margin, area.Bottom - Height - margin);
            _hasBeenPositioned = true;
        }

        private void ClampToWorkingArea()
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            int x = Math.Max(area.Left + 8, Math.Min(Location.X, area.Right - Width - 8));
            int y = Math.Max(area.Top + 8, Math.Min(Location.Y, area.Bottom - Height - 8));
            Location = new Point(x, y);
        }

        private void HeaderMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _draggingWindow = true;
                _dragStartPoint = Cursor.Position;
            }
        }

        private void HeaderMouseMove(object sender, MouseEventArgs e)
        {
            if (_draggingWindow)
            {
                Point cur = Cursor.Position;
                Location = new Point(Location.X + (cur.X - _dragStartPoint.X), Location.Y + (cur.Y - _dragStartPoint.Y));
                _dragStartPoint = cur;
            }
        }

        private void HeaderMouseUp(object sender, MouseEventArgs e)
        {
            _draggingWindow = false;
        }

        private static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupRegKey, false))
                {
                    return key != null && key.GetValue(StartupValueName) != null;
                }
            }
            catch
            {
                return false;
            }
        }

        private void ToggleStartup(bool enable)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupRegKey, true))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        key.SetValue(StartupValueName, string.Format("\"{0}\" --tray", Application.ExecutablePath));
                    }
                    else
                    {
                        key.DeleteValue(StartupValueName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                _statusLabel.Text = "Could not update startup setting: " + ex.Message;
            }
        }

        private static Icon CreateSunIcon(int size)
        {
            using (var bmp = new Bitmap(size, size))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                DrawSunGlyph(g, new PointF(size / 2f, size / 2f), size * 0.22f, Color.FromArgb(255, 214, 102));
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon tmp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)tmp.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private static void DrawSunGlyph(Graphics g, PointF center, float radius, Color color)
        {
            using (var brush = new SolidBrush(color))
            using (var pen = new Pen(color, Math.Max(1.6f, radius * 0.34f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;

                g.FillEllipse(brush, center.X - radius, center.Y - radius, radius * 2f, radius * 2f);
                float inner = radius * 1.48f;
                float outer = radius * 2.15f;
                for (int i = 0; i < 8; i++)
                {
                    double angle = i * Math.PI / 4.0;
                    float cos = (float)Math.Cos(angle);
                    float sin = (float)Math.Sin(angle);
                    g.DrawLine(
                        pen,
                        center.X + cos * inner,
                        center.Y + sin * inner,
                        center.X + cos * outer,
                        center.Y + sin * outer);
                }
            }
        }

        private void ApplyRoundedWindowCorners()
        {
            try
            {
                const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
                int preference = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
            }
            catch
            {
                // Ignored on older Windows versions.
            }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);
    }
}
