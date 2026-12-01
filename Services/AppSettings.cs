using System.Text.Json;
using Microsoft.Win32;

namespace BatteryHub.Services;

/// <summary>How each device looks in the taskbar strip.</summary>
public enum TaskbarStyle { Numbers, Rings, Batteries, Dots }

public sealed class AppSettings
{
    // ---- Taskbar look ----
    public TaskbarStyle TaskbarStyle { get; set; } = TaskbarStyle.Numbers;
    /// <summary>Moving shine on the level bar while a device charges.</summary>
    public bool ChargingAnimation { get; set; } = true;
    /// <summary>"nog ± 4 dagen" in the taskbar tooltip.</summary>
    public bool ShowPrediction { get; set; }
    /// <summary>Also show the strip on the taskbars of other monitors.</summary>
    public bool AllMonitors { get; set; }

    // ---- Desktop widget ----
    public bool DesktopWidget { get; set; } = true;
    public int? DesktopWidgetX { get; set; }
    public int? DesktopWidgetY { get; set; }

    // ---- Per device ----
    public Dictionary<string, string> CustomNames { get; set; } = new();
    public Dictionary<string, DeviceKind> CustomKinds { get; set; } = new();

    // ---- Smart notifications ----
    /// <summary>Warn when an Outlook meeting starts soon and the headphones are low.</summary>
    public bool MeetingGuard { get; set; } = true;
    public int MeetingGuardThreshold { get; set; } = 30;
    /// <summary>"Je muis heeft al 3 weken geen verbinding gehad".</summary>
    public bool MaintenanceNotifications { get; set; } = true;
    public List<string> MaintenanceNotified { get; set; } = new();

    // ---- Status page for the phone ----
    public bool WebStatus { get; set; }
    public string WebPin { get; set; } = "";
    public int WebPort { get; set; } = 8765;

    // ---- Updates ----
    public bool AutoUpdate { get; set; } = true;
    public string? SkippedVersion { get; set; }

    /// <summary>The strip with percentages inside the taskbar, next to the system tray.</summary>
    public bool ShowTaskbarWidget { get; set; } = true;
    /// <summary>Where the strip was dragged to (left edge as a fraction of the taskbar width); null = next to the clock.</summary>
    public double? TaskbarWidgetPosition { get; set; }
    /// <summary>Extra: a separate icon per device in the system tray (the ^ area).</summary>
    public bool TrayIconPerDevice { get; set; }
    public bool ShowLaptopBattery { get; set; }
    public bool ShowDisconnected { get; set; }
    public int LowBatteryThreshold { get; set; } = 20;
    /// <summary>"AirPods verbonden: L 80% · R 70% · case 60%".</summary>
    public bool NotifyOnConnect { get; set; } = true;
    /// <summary>"Muis is volledig opgeladen" when a device reaches 100%.</summary>
    public bool NotifyWhenFull { get; set; } = true;
    public int RefreshSeconds { get; set; } = 60;
    /// <summary>Ignore AirPods advertisements weaker than this (filters out other people's AirPods).</summary>
    public int AirPodsMinRssi { get; set; } = -70;
    public List<string> HiddenInTray { get; set; } = new();
    /// <summary>Device ids in the order the user dragged them into; unknown devices go after these.</summary>
    public List<string> DeviceOrder { get; set; } = new();

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryHub");
    static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "BatteryHub";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    /// <param name="exe">The exe to start; defaults to the installed app, or this exe when not installed.</param>
    public static void Set(bool enabled, string? exe = null)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        exe ??= Installer.IsInstalled ? Installer.InstalledExe : Environment.ProcessPath;
        // --tray: start quietly, without opening the main window.
        if (enabled) key.SetValue(ValueName, $"\"{exe}\" --tray");
        else key.DeleteValue(ValueName, false);
    }

    /// <summary>
    /// If "Starten met Windows" is on but points at another copy (e.g. the old build folder) while the app
    /// is installed, point it at the installed app.
    /// </summary>
    public static void Repair()
    {
        if (!IsEnabled || !Installer.IsInstalled) return;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(ValueName) is string current && !current.Contains(Installer.InstalledExe, StringComparison.OrdinalIgnoreCase))
            Set(true, Installer.InstalledExe);
    }
}
