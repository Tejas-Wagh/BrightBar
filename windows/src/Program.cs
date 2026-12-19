using System;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace BrightBar
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length > 0) return Cli.Run(args);

            using (var mutex = new Mutex(true, @"Local\BrightBar", out bool firstInstance))
            {
                if (!firstInstance) return 0;  // already in the tray
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
            return 0;
        }
    }

    /// `BrightBar.exe --list` / `--set <n|all> <0-100>` from a Command Prompt or PowerShell.
    internal static class Cli
    {
        public static int Run(string[] args)
        {
            Native.AttachConsole(-1);  // print into the console that started us
            Console.WriteLine();
            var displays = DisplayScanner.Scan();
            try
            {
                switch (args[0])
                {
                    case "--list":
                        for (int i = 0; i < displays.Count; i++)
                        {
                            var d = displays[i];
                            Console.WriteLine($"{i}  {d.Name}  [{d.MethodLabel}]  {d.Level}%  ({d.GdiName})");
                        }
                        return 0;

                    case "--set":
                        if (args.Length != 3 || !int.TryParse(args[2], out int level)) return Usage();
                        var chosen = args[1] == "all" ? displays
                            : int.TryParse(args[1], out int n) && n >= 0 && n < displays.Count ? displays.Skip(n).Take(1).ToList()
                            : null;
                        if (chosen == null) { Console.WriteLine($"No display {args[1]}. Run --list."); return 1; }
                        foreach (var d in chosen)
                        {
                            bool ok;
                            if (d.Method == Method.BuiltIn) ok = BuiltInBrightness.Set(d.WmiInstance, level);
                            else if (d.Method == Method.Ddc) ok = Ddc.Write(d.PhysicalMonitor, (uint)Math.Round(level / 100.0 * d.DdcMax));
                            else { Console.WriteLine($"{d.Name}: software dimming only works while the tray app runs."); continue; }
                            Console.WriteLine($"{d.Name}: {(ok ? $"set to {level}%" : "failed")}");
                        }
                        return 0;

                    default:
                        return Usage();
                }
            }
            finally
            {
                foreach (var d in displays) d.Dispose();
            }
        }

        private static int Usage()
        {
            Console.WriteLine("BrightBar: brightness for the laptop screen and external monitors.");
            Console.WriteLine("  (no arguments)          run in the system tray");
            Console.WriteLine("  --list                  list displays and their brightness");
            Console.WriteLine("  --set <n|all> <0-100>   set brightness of display n (from --list) or all");
            return 2;
        }
    }
}
