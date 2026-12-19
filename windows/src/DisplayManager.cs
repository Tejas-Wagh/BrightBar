using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BrightBar
{
    /// Owns the display list and applies brightness changes.
    internal sealed class DisplayManager : IDisposable
    {
        public List<Display> Displays { get; private set; } = new List<Display>();
        public bool IsScanning { get; private set; }

        /// The set of displays changed (rebuild the panel).
        public event Action DisplaysChanged;
        /// Only brightness values changed (refresh sliders).
        public event Action LevelsChanged;

        private readonly SynchronizationContext ui;
        private bool rescanQueued;
        private DateTime lastUserChange = DateTime.MinValue;

        public DisplayManager()
        {
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        }

        public int AverageLevel => Displays.Count == 0 ? 0 : (int)Math.Round(Displays.Average(d => d.Level));

        public void Rescan()
        {
            if (IsScanning) { rescanQueued = true; return; }
            IsScanning = true;
            Task.Run(() => DisplayScanner.Scan()).ContinueWith(task =>
            {
                ui.Post(_ =>
                {
                    var old = Displays;
                    Displays = task.Status == TaskStatus.RanToCompletion ? task.Result : new List<Display>();
                    foreach (var d in Displays) d.Writer = MakeWriter(d);
                    foreach (var d in old) d.Dispose();

                    SoftwareDimmer.Prune(Displays.Where(d => d.Method == Method.Software).Select(d => d.GdiName));
                    foreach (var d in Displays.Where(d => d.Method == Method.Software)) SoftwareDimmer.Apply(d);

                    IsScanning = false;
                    DisplaysChanged?.Invoke();
                    if (rescanQueued) { rescanQueued = false; Rescan(); }
                }, null);
            });
        }

        public void SetLevel(Display d, int level)
        {
            d.Level = Math.Max(0, Math.Min(100, level));
            lastUserChange = DateTime.UtcNow;
            switch (d.Method)
            {
                case Method.BuiltIn:
                case Method.Ddc:
                    d.Writer.Post(d.Level);
                    break;
                case Method.Software:
                    SoftwareDimmer.Apply(d);
                    Prefs.SetSoftwareLevel(d.PrefsKey, d.Level);
                    break;
            }
        }

        /// One shortcut press: move to the next 10% mark up or down.
        public void Step(Display d, bool up)
        {
            int next = up ? (d.Level / 10 + 1) * 10 : ((d.Level + 9) / 10 - 1) * 10;
            SetLevel(d, next);
            LevelsChanged?.Invoke();
        }

        /// The display the mouse pointer is on (falls back to the first one).
        public Display DisplayUnderPointer()
        {
            var name = Screen.FromPoint(Cursor.Position).DeviceName;
            return Displays.FirstOrDefault(d => string.Equals(d.GdiName, name, StringComparison.OrdinalIgnoreCase))
                ?? Displays.FirstOrDefault();
        }

        public bool ShortcutsAvailable { get; set; } = true;

        public void SetAll(int level)
        {
            foreach (var d in Displays) SetLevel(d, level);
        }

        /// Picks up changes made elsewhere (brightness keys, Windows' slider) to the laptop panel.
        public void PollBuiltIn()
        {
            if ((DateTime.UtcNow - lastUserChange).TotalSeconds < 1.5) return;
            var builtIn = Displays.Where(d => d.Method == Method.BuiltIn).ToList();
            if (builtIn.Count == 0) return;
            Task.Run(() => builtIn.Select(d => (d, level: BuiltInBrightness.Get(d.WmiInstance))).ToList()).ContinueWith(task =>
            {
                ui.Post(_ =>
                {
                    bool changed = false;
                    foreach (var (d, level) in task.Result)
                    {
                        if (level != null && level.Value != d.Level && Displays.Contains(d)) { d.Level = level.Value; changed = true; }
                    }
                    if (changed) LevelsChanged?.Invoke();
                }, null);
            });
        }

        private static Coalescer MakeWriter(Display d)
        {
            if (d.Method == Method.BuiltIn)
                return new Coalescer(level => BuiltInBrightness.Set(d.WmiInstance, level));
            if (d.Method == Method.Ddc)
                return new Coalescer(level =>
                {
                    var handle = d.PhysicalMonitor;
                    if (handle != IntPtr.Zero) Ddc.Write(handle, (uint)Math.Round(level / 100.0 * d.DdcMax));
                });
            return new Coalescer(_ => { });
        }

        public void Dispose()
        {
            SoftwareDimmer.RemoveAll();
            foreach (var d in Displays) d.Dispose();
        }
    }

    /// Runs `work` on a background thread with only the latest posted value: a slider drag
    /// produces many values, but slow DDC / WMI writes only need the most recent one.
    internal sealed class Coalescer
    {
        private readonly Action<int> work;
        private readonly object gate = new object();
        private int pending;
        private bool hasPending, running;

        public Coalescer(Action<int> work) { this.work = work; }

        public void Post(int value)
        {
            lock (gate)
            {
                pending = value;
                hasPending = true;
                if (running) return;
                running = true;
            }
            Task.Run(Drain);
        }

        private void Drain()
        {
            while (true)
            {
                int value;
                lock (gate)
                {
                    if (!hasPending) { running = false; return; }
                    value = pending;
                    hasPending = false;
                }
                try { work(value); } catch { }
            }
        }
    }

    /// Software dimming: a click-through black window over the whole display. Like the Mac
    /// version it can only darken below the display's own brightness setting.
    internal static class SoftwareDimmer
    {
        private const double Floor = 0.1;  // at 0% the screen keeps 10% of its light, never black
        private static readonly Dictionary<string, Overlay> overlays = new Dictionary<string, Overlay>();
        private static System.Windows.Forms.Timer keepOnTop;

        public static void Apply(Display d)
        {
            double opacity = (1 - Floor) * (1 - d.Level / 100.0);
            if (opacity < 0.005) { Remove(d.GdiName); return; }

            if (!overlays.TryGetValue(d.GdiName, out var overlay) || overlay.IsDisposed)
            {
                overlay = new Overlay(d.Bounds);
                overlays[d.GdiName] = overlay;
                overlay.Show();
            }
            overlay.Bounds = d.Bounds;
            overlay.Opacity = opacity;
            EnsureTimer();
        }

        public static void Prune(IEnumerable<string> keep)
        {
            var set = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
            foreach (var name in overlays.Keys.Where(n => !set.Contains(n)).ToList()) Remove(name);
        }

        public static void Remove(string gdiName)
        {
            if (overlays.TryGetValue(gdiName, out var overlay))
            {
                overlays.Remove(gdiName);
                overlay.Close();
                overlay.Dispose();
            }
        }

        public static void RemoveAll()
        {
            foreach (var name in overlays.Keys.ToList()) Remove(name);
        }

        /// Other always-on-top windows (the taskbar) can end up above the overlay; push it back up.
        private static void EnsureTimer()
        {
            if (keepOnTop != null) return;
            keepOnTop = new System.Windows.Forms.Timer { Interval = 2000 };
            keepOnTop.Tick += (s, e) =>
            {
                foreach (var o in overlays.Values)
                    Native.SetWindowPos(o.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            };
            keepOnTop.Start();
        }

        private sealed class Overlay : Form
        {
            public Overlay(Rectangle bounds)
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                BackColor = Color.Black;
                TopMost = true;
                Bounds = bounds;
                Opacity = 0;
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
                              WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOPMOST = 0x8;
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
                    return cp;
                }
            }
        }
    }
}
