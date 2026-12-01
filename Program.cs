using BatteryHub.Services;

namespace BatteryHub;

static class Program
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);

    [STAThread]
    static int Main(string[] args)
    {
        // Diagnostics: <exe> --dump <file>  -> writes what Windows and the AirPods scanner see.
        int dump = Array.IndexOf(args, "--dump");
        if (dump >= 0)
        {
            string path = dump + 1 < args.Length ? args[dump + 1] : Path.Combine(Path.GetTempPath(), "batteryhub-dump.txt");
            return Diagnostics.RunAsync(path).GetAwaiter().GetResult();
        }

        // Install as an app (Start menu, Settings › Apps) / uninstall from Settings › Apps.
        if (args.Contains("--install") || args.Contains("--uninstall"))
        {
            ApplicationConfiguration.Initialize();
            if (args.Contains("--install")) return Installer.Install() ? 0 : 1;
            Installer.Uninstall();
            return 0;
        }

        using var mutex = new Mutex(true, @"Local\BatteryHub.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            // Already running: ask that instance to open its window. We were started by the user, so we may
            // hand over the right to come to the foreground (Windows blocks it otherwise).
            try
            {
                AllowSetForegroundWindow(-1 /* ASFW_ANY */);
                if (EventWaitHandle.TryOpenExisting(TrayApp.ShowSignalName, out var signal)) using (signal) signal.Set();
            }
            catch { }
            return 0;
        }

        try { Autostart.Repair(); } catch { }

        ApplicationConfiguration.Initialize();
        // --tray: start quietly (used by "Starten met Windows"); --show: open the compact popup.
        bool tray = args.Contains("--tray");
        bool flyout = args.Contains("--show");
        Application.Run(new TrayApp(openWindow: !tray && !flyout, showFlyout: flyout));
        return 0;
    }
}
