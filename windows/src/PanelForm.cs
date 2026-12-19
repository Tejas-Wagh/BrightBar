using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace BrightBar
{
    /// The panel that pops up above the tray icon: one slider per display.
    internal sealed class PanelForm : Form
    {
        private const int ContentWidth = 300;

        private readonly DisplayManager manager;
        private readonly FlowLayoutPanel content;
        private readonly Timer pollTimer;
        private readonly List<(Display display, TrackBar slider, Label percent)> rows = new List<(Display, TrackBar, Label)>();
        private (TrackBar slider, Label percent) allRow;
        private DateTime hiddenAt = DateTime.MinValue;

        public PanelForm(DisplayManager manager)
        {
            this.manager = manager;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9f);
            BackColor = SystemColors.Window;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(1);  // room for the border drawn in OnPaint

            content = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(14, 12, 14, 10),
                BackColor = SystemColors.Window,
            };
            Controls.Add(content);

            pollTimer = new Timer { Interval = 1500 };
            pollTimer.Tick += (s, e) => manager.PollBuiltIn();

            Deactivate += (s, e) => HidePanel();
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) HidePanel(); };
            manager.DisplaysChanged += () => { Rebuild(); if (Visible) PlaceNearTray(); };
            manager.LevelsChanged += RefreshLevels;
            Rebuild();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                const int CS_DROPSHADOW = 0x20000, WS_EX_TOOLWINDOW = 0x80;
                var cp = base.CreateParams;
                cp.ClassStyle |= CS_DROPSHADOW;
                cp.ExStyle |= WS_EX_TOOLWINDOW;  // keep out of Alt+Tab
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(SystemColors.ControlDark))
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        public void Toggle()
        {
            if (Visible) { HidePanel(); return; }
            // A click on the tray icon first deactivates (hides) the panel; don't reopen it at once.
            if ((DateTime.Now - hiddenAt).TotalMilliseconds < 250) return;
            ShowPanel();
        }

        public void ShowPanel()
        {
            RefreshLevels();
            Show();
            PlaceNearTray();
            Activate();
            pollTimer.Start();
            manager.PollBuiltIn();
        }

        private void HidePanel()
        {
            if (!Visible) return;
            pollTimer.Stop();
            Hide();
            hiddenAt = DateTime.Now;
        }

        /// Next to the notification area, on whichever edge the taskbar is.
        private void PlaceNearTray()
        {
            var cursor = Cursor.Position;
            var screen = Screen.FromPoint(cursor);
            var work = screen.WorkingArea;
            var bounds = screen.Bounds;
            const int margin = 12;
            int x = Math.Max(work.Left + margin, Math.Min(cursor.X - Width / 2, work.Right - Width - margin));
            int y;
            if (work.Top > bounds.Top) y = work.Top + margin;                   // taskbar at the top
            else if (work.Bottom < bounds.Bottom) y = work.Bottom - Height - margin; // at the bottom
            else y = Math.Max(work.Top + margin, Math.Min(cursor.Y - Height / 2, work.Bottom - Height - margin));
            if (work.Left > bounds.Left) x = work.Left + margin;                // taskbar on the left
            else if (work.Right < bounds.Right && work.Bottom == bounds.Bottom && work.Top == bounds.Top)
                x = work.Right - Width - margin;                                 // on the right
            Location = new Point(x, y);
        }

        private void Rebuild()
        {
            content.SuspendLayout();
            foreach (Control c in content.Controls.Cast<Control>().ToList()) c.Dispose();
            content.Controls.Clear();
            rows.Clear();

            var title = new Label { Text = "Brightness", Font = new Font(Font.FontFamily, 10.5f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
            content.Controls.Add(title);

            if (manager.Displays.Count > 1)
            {
                var (panel, slider, percent) = MakeRow("All displays", manager.AverageLevel, null);
                slider.Scroll += (s, e) =>
                {
                    manager.SetAll(slider.Value);
                    percent.Text = slider.Value + "%";
                    RefreshLevels();
                };
                allRow = (slider, percent);
                content.Controls.Add(panel);
                content.Controls.Add(Separator());
            }
            else
            {
                allRow = (null, null);
            }

            foreach (var d in manager.Displays)
            {
                string note = d.Method == Method.Software
                    ? "Dims below this display's own brightness setting (it doesn't accept DDC)."
                    : null;
                var (panel, slider, percent) = MakeRow(d.Name, d.Level, note);
                var display = d;
                slider.Scroll += (s, e) =>
                {
                    manager.SetLevel(display, slider.Value);
                    percent.Text = slider.Value + "%";
                    if (allRow.slider != null) { allRow.slider.Value = manager.AverageLevel; allRow.percent.Text = manager.AverageLevel + "%"; }
                };
                rows.Add((d, slider, percent));
                content.Controls.Add(panel);
            }

            if (manager.Displays.Count == 0)
            {
                content.Controls.Add(new Label
                {
                    Text = manager.IsScanning ? "Looking for displays…" : "No displays found",
                    ForeColor = SystemColors.GrayText, AutoSize = true, Margin = new Padding(0, 0, 0, 8),
                });
            }

            content.Controls.Add(Separator());

            content.Controls.Add(new Label { Text = "Keyboard shortcuts", AutoSize = true, ForeColor = SystemColors.GrayText, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 0, 0, 2) });
            content.Controls.Add(new Label
            {
                Text = HotKeyWindow.Hint + (manager.ShortcutsAvailable ? "" : "\nSome shortcuts are taken by another app."),
                AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(ContentWidth, 0), Margin = new Padding(0, 0, 0, 8),
            });

                        var login = new CheckBox { Text = "Launch at login", Checked = Prefs.LaunchAtLogin, AutoSize = true, Margin = new Padding(0, 2, 0, 6) };
            login.CheckedChanged += (s, e) => Prefs.LaunchAtLogin = login.Checked;
            content.Controls.Add(login);

            var buttons = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Width = ContentWidth, AutoSize = true, Margin = new Padding(0) };
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            var rescan = new Button { Text = "Rescan displays", AutoSize = true, Anchor = AnchorStyles.Left };
            rescan.Click += (s, e) => manager.Rescan();
            var quit = new Button { Text = "Quit", AutoSize = true, Anchor = AnchorStyles.Right };
            quit.Click += (s, e) => Application.Exit();
            buttons.Controls.Add(rescan, 0, 0);
            buttons.Controls.Add(quit, 1, 0);
            content.Controls.Add(buttons);

            content.ResumeLayout();
        }

        private void RefreshLevels()
        {
            foreach (var (d, slider, percent) in rows)
            {
                slider.Value = Math.Max(0, Math.Min(100, d.Level));
                percent.Text = d.Level + "%";
            }
            if (allRow.slider != null)
            {
                allRow.slider.Value = manager.AverageLevel;
                allRow.percent.Text = manager.AverageLevel + "%";
            }
        }

        private (Control panel, TrackBar slider, Label percent) MakeRow(string name, int level, string note)
        {
            var table = new TableLayoutPanel { ColumnCount = 2, Width = ContentWidth, AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var nameLabel = new Label { Text = name, AutoSize = true, AutoEllipsis = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 0, 0, 2), MaximumSize = new Size(ContentWidth - 50, 0) };
            var percent = new Label { Text = level + "%", AutoSize = true, ForeColor = SystemColors.GrayText, Anchor = AnchorStyles.Right, Margin = new Padding(0, 0, 0, 2) };
            var slider = new TrackBar
            {
                Minimum = 0, Maximum = 100, Value = Math.Max(0, Math.Min(100, level)),
                TickStyle = TickStyle.None, SmallChange = 1, LargeChange = 10,
                Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0),
            };
            table.Controls.Add(nameLabel, 0, 0);
            table.Controls.Add(percent, 1, 0);
            table.Controls.Add(slider, 0, 1);
            table.SetColumnSpan(slider, 2);
            if (note != null)
            {
                var caption = new Label { Text = note, AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(ContentWidth, 0), Margin = new Padding(0) };
                table.Controls.Add(caption, 0, 2);
                table.SetColumnSpan(caption, 2);
            }
            return (table, slider, percent);
        }

        private static Control Separator() =>
            new Label { BorderStyle = BorderStyle.Fixed3D, Height = 2, Width = ContentWidth, Margin = new Padding(0, 2, 0, 8) };
    }
}
