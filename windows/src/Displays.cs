using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace BrightBar
{
    internal enum Method
    {
        BuiltIn,   // laptop panel, through Windows' WMI brightness interface
        Ddc,       // external monitor backlight, through DDC/CI
        Software,  // dark overlay, any display
    }

    internal sealed class Display : IDisposable
    {
        public string GdiName;          // \\.\DISPLAY1
        public string Name;             // "DELL U2720Q"
        public string DevicePath;       // \\?\DISPLAY#DEL41A3#...
        public bool IsInternal;
        public Rectangle Bounds;
        public Method Method;
        public int Level;               // 0-100
        public IntPtr PhysicalMonitor;  // DDC handle
        public uint DdcMax = 100;
        public string WmiInstance;
        public Coalescer Writer;

        public string PrefsKey => string.IsNullOrEmpty(DevicePath) ? GdiName : DevicePath;

        public string MethodLabel =>
            Method == Method.BuiltIn ? "Built-in display" :
            Method == Method.Ddc ? "Hardware brightness (DDC)" : "Software dimming";

        public void Dispose()
        {
            if (PhysicalMonitor != IntPtr.Zero)
            {
                Native.DestroyPhysicalMonitor(PhysicalMonitor);
                PhysicalMonitor = IntPtr.Zero;
            }
        }
    }

    /// Finds the displays and picks how to control each one. Blocking (DDC probes take
    /// ~50-200 ms per monitor): run it off the UI thread.
    internal static class DisplayScanner
    {
        public const byte BrightnessVcp = 0x10;

        private struct TargetInfo { public string Name, DevicePath; public bool IsInternal; }

        public static List<Display> Scan()
        {
            var targets = QueryTargets();
            var displays = new List<Display>();

            Native.MonitorEnumProc proc = (IntPtr hMonitor, IntPtr hdc, ref Native.RECT rect, IntPtr data) =>
            {
                var display = Build(hMonitor, targets);
                if (display != null) displays.Add(display);
                return true;
            };
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
            GC.KeepAlive(proc);

            // Built-in first, then left to right.
            return displays.OrderByDescending(d => d.IsInternal).ThenBy(d => d.Bounds.Left).ToList();
        }

        private static Display Build(IntPtr hMonitor, Dictionary<string, TargetInfo> targets)
        {
            var info = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFOEX)) };
            if (!Native.GetMonitorInfo(hMonitor, ref info)) return null;

            targets.TryGetValue(info.szDevice ?? "", out var target);
            var r = info.rcMonitor;
            var d = new Display
            {
                GdiName = info.szDevice,
                Name = string.IsNullOrWhiteSpace(target.Name)
                    ? (target.IsInternal ? "Built-in Display" : info.szDevice.Replace(@"\\.\", ""))
                    : target.Name,
                DevicePath = target.DevicePath,
                IsInternal = target.IsInternal,
                Bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom),
            };

            // 1. Laptop panel: Windows' own brightness control.
            if (d.IsInternal)
            {
                var instance = BuiltInBrightness.FindInstance(d.DevicePath);
                var level = instance == null ? null : BuiltInBrightness.Get(instance);
                if (level != null)
                {
                    d.Method = Method.BuiltIn;
                    d.WmiInstance = instance;
                    d.Level = level.Value;
                    return d;
                }
            }

            // 2. Monitor that speaks DDC/CI: its real backlight.
            var handle = OpenPhysicalMonitor(hMonitor);
            if (handle != IntPtr.Zero && Ddc.TryRead(handle, out uint current, out uint max))
            {
                d.Method = Method.Ddc;
                d.PhysicalMonitor = handle;
                d.DdcMax = max;
                d.Level = (int)Math.Round(100.0 * current / max);
                return d;
            }
            if (handle != IntPtr.Zero) Native.DestroyPhysicalMonitor(handle);

            // 3. Anything else (most TVs, some adapters and docks): dim with an overlay.
            d.Method = Method.Software;
            d.Level = Prefs.SoftwareLevel(d.PrefsKey) ?? 100;
            return d;
        }

        private static IntPtr OpenPhysicalMonitor(IntPtr hMonitor)
        {
            if (!Native.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0) return IntPtr.Zero;
            var monitors = new Native.PHYSICAL_MONITOR[count];
            if (!Native.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, monitors)) return IntPtr.Zero;
            // More than one only when displays are duplicated; keep the first.
            for (int i = 1; i < monitors.Length; i++) Native.DestroyPhysicalMonitor(monitors[i].hPhysicalMonitor);
            return monitors[0].hPhysicalMonitor;
        }

        /// GDI device name (\\.\DISPLAY1) -> monitor's friendly name, device path, built-in or not.
        private static Dictionary<string, TargetInfo> QueryTargets()
        {
            var result = new Dictionary<string, TargetInfo>(StringComparer.OrdinalIgnoreCase);
            if (Native.GetDisplayConfigBufferSizes(Native.QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0) return result;
            var paths = new Native.DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new Native.DISPLAYCONFIG_MODE_INFO[modeCount];
            if (Native.QueryDisplayConfig(Native.QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0) return result;

            for (int i = 0; i < pathCount; i++)
            {
                var path = paths[i];
                var source = new Native.DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                source.header.type = Native.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                source.header.size = (uint)Marshal.SizeOf(typeof(Native.DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                source.header.adapterId = path.sourceInfo.adapterId;
                source.header.id = path.sourceInfo.id;
                if (Native.GetSourceName(ref source) != 0) continue;

                var target = new Native.DISPLAYCONFIG_TARGET_DEVICE_NAME();
                target.header.type = Native.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                target.header.size = (uint)Marshal.SizeOf(typeof(Native.DISPLAYCONFIG_TARGET_DEVICE_NAME));
                target.header.adapterId = path.targetInfo.adapterId;
                target.header.id = path.targetInfo.id;
                if (Native.GetTargetName(ref target) != 0) continue;

                uint tech = path.targetInfo.outputTechnology;
                bool isInternal = tech == Native.OUTPUT_TECHNOLOGY_INTERNAL
                    || tech == Native.OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED
                    || tech == Native.OUTPUT_TECHNOLOGY_UDI_EMBEDDED;

                if (!result.ContainsKey(source.viewGdiDeviceName))
                {
                    result[source.viewGdiDeviceName] = new TargetInfo
                    {
                        Name = target.monitorFriendlyDeviceName,
                        DevicePath = target.monitorDevicePath,
                        IsInternal = isInternal,
                    };
                }
            }
            return result;
        }
    }

    internal static class Ddc
    {
        public static bool TryRead(IntPtr handle, out uint current, out uint max)
        {
            current = max = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (Native.GetVCPFeatureAndVCPFeatureReply(handle, DisplayScanner.BrightnessVcp, IntPtr.Zero, out current, out max) && max > 0)
                {
                    current = Math.Min(current, max);
                    return true;
                }
                Thread.Sleep(40);
            }
            return false;
        }

        public static bool Write(IntPtr handle, uint value)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (Native.SetVCPFeature(handle, DisplayScanner.BrightnessVcp, value)) return true;
                Thread.Sleep(30);
            }
            return false;
        }
    }

    /// Laptop panel brightness through WMI (root\WMI WmiMonitorBrightness), the same interface
    /// Windows' brightness slider uses.
    internal static class BuiltInBrightness
    {
        public static string FindInstance(string devicePath)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName FROM WmiMonitorBrightness"))
                {
                    var names = searcher.Get().Cast<ManagementObject>().Select(o => (string)o["InstanceName"]).ToList();
                    // \\?\DISPLAY#BOE0900#4&2f4a&0&UID8388688#{guid}  ->  DISPLAY\BOE0900\4&2f4a&0&UID8388688
                    var key = devicePath ?? "";
                    if (key.StartsWith(@"\\?\")) key = key.Substring(4);
                    int guid = key.IndexOf("#{", StringComparison.Ordinal);
                    if (guid >= 0) key = key.Substring(0, guid);
                    key = key.Replace('#', '\\');
                    var match = names.FirstOrDefault(n => key.Length > 0 && n.StartsWith(key, StringComparison.OrdinalIgnoreCase));
                    return match ?? (names.Count == 1 ? names[0] : null);
                }
            }
            catch
            {
                return null;  // desktop PCs: no WMI brightness at all
            }
        }

        public static int? Get(string instance)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness"))
                {
                    foreach (ManagementObject o in searcher.Get())
                        if (string.Equals((string)o["InstanceName"], instance, StringComparison.OrdinalIgnoreCase))
                            return Convert.ToInt32(o["CurrentBrightness"]);
                }
            }
            catch { }
            return null;
        }

        public static bool Set(string instance, int level)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods"))
                {
                    foreach (ManagementObject o in searcher.Get())
                    {
                        if (!string.Equals((string)o["InstanceName"], instance, StringComparison.OrdinalIgnoreCase)) continue;
                        o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)Math.Max(0, Math.Min(100, level)) });
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }
    }

    /// Settings in HKEY_CURRENT_USER\Software\BrightBar.
    internal static class Prefs
    {
        private const string Root = @"Software\BrightBar\SoftwareLevels";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static int? SoftwareLevel(string key)
        {
            using (var k = Registry.CurrentUser.OpenSubKey(Root))
                return k?.GetValue(key) is int v ? v : (int?)null;
        }

        public static void SetSoftwareLevel(string key, int level)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(Root))
                k?.SetValue(key, level, RegistryValueKind.DWord);
        }

        public static bool LaunchAtLogin
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k?.GetValue("BrightBar") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k == null) return;
                    if (value) k.SetValue("BrightBar", "\"" + System.Windows.Forms.Application.ExecutablePath + "\"");
                    else k.DeleteValue("BrightBar", false);
                }
            }
        }
    }
}
