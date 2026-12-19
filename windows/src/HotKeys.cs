using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace BrightBar
{
    /// System-wide shortcuts. Holding a key repeats, so brightness keeps moving while it's held.
    ///   Ctrl+Alt+Up / Down         screen under the pointer
    ///   Ctrl+Alt+Shift+Up / Down   all screens
    internal sealed class HotKeyWindow : NativeWindow, IDisposable
    {
        public enum Shortcut { UpHere = 1, DownHere, UpAll, DownAll }

        public const string Hint = "Ctrl+Alt+↑ / ↓   screen under the pointer\nCtrl+Alt+Shift+↑ / ↓   all screens";

        public event Action<Shortcut> Pressed;
        public bool AllRegistered { get; }

        public HotKeyWindow()
        {
            CreateHandle(new CreateParams());
            uint ctrlAlt = Native.MOD_CONTROL | Native.MOD_ALT;
            AllRegistered =
                Register(Shortcut.UpHere, ctrlAlt, Native.VK_UP) &
                Register(Shortcut.DownHere, ctrlAlt, Native.VK_DOWN) &
                Register(Shortcut.UpAll, ctrlAlt | Native.MOD_SHIFT, Native.VK_UP) &
                Register(Shortcut.DownAll, ctrlAlt | Native.MOD_SHIFT, Native.VK_DOWN);
        }

        private bool Register(Shortcut shortcut, uint modifiers, uint key) =>
            Native.RegisterHotKey(Handle, (int)shortcut, modifiers, key);

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (Enum.IsDefined(typeof(Shortcut), id)) Pressed?.Invoke((Shortcut)id);
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            foreach (Shortcut s in Enum.GetValues(typeof(Shortcut))) Native.UnregisterHotKey(Handle, (int)s);
            DestroyHandle();
        }
    }

    /// The on-screen level indicator shown on a display when a shortcut changes its brightness.
    internal sealed class BrightnessHud : IDisposable
    {
        private readonly Dictionary<string, HudForm> forms = new Dictionary<string, HudForm>(StringComparer.OrdinalIgnoreCase);

        public void Show(Display d)
        {
            if (!forms.TryGetValue(d.GdiName, out var form) || form.IsDisposed)
            {
                form = new HudForm();
                forms[d.GdiName] = form;
            }
            form.ShowFor(d);
        }

        public void Dispose()
        {
            foreach (var f in forms.Values) f.Dispose();
            forms.Clear();
        }

        private sealed class HudForm : Form
        {
            private readonly Timer hideTimer = new Timer { Interval = 1300 };
            private string displayName = "";
            private int level;
            private float scale = 1;

            public HudForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                BackColor = Color.FromArgb(32, 32, 32);
                Opacity = 0.94;  // also makes the window layered, so clicks pass through it
                DoubleBuffered = true;
                hideTimer.Tick += (s, e) => { hideTimer.Stop(); Hide(); };
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20;
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TRANSPARENT;
                    return cp;
                }
            }

            public void ShowFor(Display d)
            {
                displayName = d.Name;
                level = d.Level;
                scale = DpiFor(d.Bounds) / 96f;

                var size = new Size((int)(280 * scale), (int)(88 * scale));
                var b = d.Bounds;
                Bounds = new Rectangle(b.Left + (b.Width - size.Width) / 2, b.Top + (int)(b.Height * 0.88) - size.Height, size.Width, size.Height);
                using (var path = RoundedRect(new RectangleF(0, 0, size.Width, size.Height), 14 * scale))
                    Region = new Region(path);

                if (!Visible) Show();
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                Invalidate();
                hideTimer.Stop();
                hideTimer.Start();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                float s = scale, pad = 18 * s;

                SunIcon.Draw(g, new RectangleF(pad, (Height - 34 * s) / 2, 34 * s, 34 * s), Color.White);

                float left = pad + 34 * s + 16 * s, right = Width - pad;
                using (var nameFont = new Font("Segoe UI", 13 * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var pctFont = new Font("Segoe UI", 13 * s, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var white = new SolidBrush(Color.White))
                using (var track = new SolidBrush(Color.FromArgb(80, 255, 255, 255)))
                {
                    var pct = level + "%";
                    var pctSize = g.MeasureString(pct, pctFont);
                    var nameRect = new RectangleF(left, 18 * s, right - left, 20 * s);
                    using (var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString(displayName, nameFont, white, nameRect, fmt);

                    float barY = 52 * s, barH = 6 * s, barW = right - left - pctSize.Width - 10 * s;
                    using (var trackPath = RoundedRect(new RectangleF(left, barY, barW, barH), barH / 2))
                        g.FillPath(track, trackPath);
                    float filled = barW * Math.Max(0, Math.Min(100, level)) / 100f;
                    if (filled >= barH)
                        using (var fillPath = RoundedRect(new RectangleF(left, barY, filled, barH), barH / 2))
                            g.FillPath(white, fillPath);
                    g.DrawString(pct, pctFont, white, right - pctSize.Width, barY + barH / 2 - pctSize.Height / 2);
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) hideTimer.Dispose();
                base.Dispose(disposing);
            }

            private static float DpiFor(Rectangle bounds)
            {
                try
                {
                    var center = new Native.POINT { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
                    var monitor = Native.MonitorFromPoint(center, 2 /* nearest */);
                    if (Native.GetDpiForMonitor(monitor, 0 /* effective */, out uint dpiX, out _) == 0 && dpiX > 0) return dpiX;
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
                return 96;
            }

            private static GraphicsPath RoundedRect(RectangleF r, float radius)
            {
                var path = new GraphicsPath();
                float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
                path.AddArc(r.X, r.Y, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                return path;
            }
        }
    }
}
