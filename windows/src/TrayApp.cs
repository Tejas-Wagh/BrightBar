using System;
using System.Drawing;
using System.Linq;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BrightBar
{
    /// The tray (notification area) icon: left-click opens the brightness panel, right-click a menu.
    internal sealed class TrayApp : ApplicationContext
    {
        private readonly DisplayManager manager;
        private readonly PanelForm panel;
        private readonly NotifyIcon tray;
        private readonly HotKeyWindow hotKeys;
        private readonly BrightnessHud hud = new BrightnessHud();

        public TrayApp()
        {
            manager = new DisplayManager();
            hotKeys = new HotKeyWindow();
            hotKeys.Pressed += OnShortcut;
            manager.ShortcutsAvailable = hotKeys.AllRegistered;
            panel = new PanelForm(manager);
            _ = panel.Handle;  // create the window now so the UI thread's context is in place

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, (s, e) => panel.ShowPanel());
            menu.Items.Add("Rescan displays", null, (s, e) => manager.Rescan());
            var login = new ToolStripMenuItem("Launch at login") { CheckOnClick = true };
            login.Click += (s, e) => Prefs.LaunchAtLogin = login.Checked;
            menu.Items.Add(login);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit", null, (s, e) => Application.Exit());
            menu.Opening += (s, e) => login.Checked = Prefs.LaunchAtLogin;

            tray = new NotifyIcon { Icon = SunIcon.Create(), Text = "Brightness", Visible = true, ContextMenuStrip = menu };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) panel.Toggle(); };

            SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
            SystemEvents.PowerModeChanged += OnPowerChanged;
            SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
            Application.ApplicationExit += (s, e) => Shutdown();

            manager.Rescan();
        }

        private void OnDisplaysChanged(object sender, EventArgs e) => manager.Rescan();

        private void OnShortcut(HotKeyWindow.Shortcut action)
        {
            bool up = action == HotKeyWindow.Shortcut.UpHere || action == HotKeyWindow.Shortcut.UpAll;
            bool all = action == HotKeyWindow.Shortcut.UpAll || action == HotKeyWindow.Shortcut.DownAll;
            var targets = all ? manager.Displays.ToList() : new[] { manager.DisplayUnderPointer() }.Where(d => d != null).ToList();
            foreach (var d in targets)
            {
                manager.Step(d, up);
                hud.Show(d);
            }
        }

        private void OnPowerChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) manager.Rescan();
        }

        private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.General) return;
            var old = tray.Icon;  // taskbar switched between light and dark
            tray.Icon = SunIcon.Create();
            old?.Dispose();
        }

        private void Shutdown()
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
            SystemEvents.PowerModeChanged -= OnPowerChanged;
            SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
            hotKeys.Dispose();
            hud.Dispose();
            tray.Visible = false;
            tray.Dispose();
            manager.Dispose();  // removes dimming overlays
        }
    }

    /// Draws the tray icon (a sun) in the taskbar's text color.
    internal static class SunIcon
    {
        public static Icon Create()
        {
            int size = SystemInformation.SmallIconSize.Width;
            var color = TaskbarIsLight() ? Color.Black : Color.White;
            using (var bmp = new Bitmap(size, size))
            {
                using (var g = Graphics.FromImage(bmp)) Draw(g, new RectangleF(0, 0, size, size), color);
                IntPtr handle = bmp.GetHicon();
                var icon = (Icon)Icon.FromHandle(handle).Clone();
                Native.DestroyIcon(handle);
                return icon;
            }
        }

        public static void Draw(Graphics g, RectangleF box, Color color)
        {
            float size = Math.Min(box.Width, box.Height);
            float cx = box.X + box.Width / 2, cy = box.Y + box.Height / 2, r = size * 0.2f;
            using (var brush = new SolidBrush(color))
            using (var pen = new Pen(color, Math.Max(1.5f, size / 11f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                var oldMode = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillEllipse(brush, cx - r, cy - r, 2 * r, 2 * r);
                float inner = r + size * 0.11f, outer = size * 0.46f;
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    g.DrawLine(pen,
                        cx + (float)Math.Cos(a) * inner, cy + (float)Math.Sin(a) * inner,
                        cx + (float)Math.Cos(a) * outer, cy + (float)Math.Sin(a) * outer);
                }
                g.SmoothingMode = oldMode;
            }
        }

        private static bool TaskbarIsLight()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }
    }
}
