using System.Diagnostics;
using Microsoft.Win32;

namespace BatteryHub.Services;

/// <summary>
/// Installs BatteryHub as a normal per-user app (no admin needed):
/// the exe goes to %LOCALAPPDATA%\Programs\BatteryHub, it gets a Start menu shortcut,
/// and an entry in Settings › Apps so it can be uninstalled there.
/// </summary>
public static class Installer
{
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\BatteryHub";

    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppInfo.Name);

    public static string InstalledExe => Path.Combine(InstallDir, AppInfo.Name + ".exe");

    static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppInfo.Name + ".lnk");

    /// <summary>True when this process is the installed copy.</summary>
    public static bool IsRunningInstalled =>
        string.Equals(Path.GetFullPath(Environment.ProcessPath ?? ""), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);

    public static bool IsInstalled => File.Exists(InstalledExe);

    /// <summary>Only the published single-file exe can install itself (a development build is many files).</summary>
#pragma warning disable IL3000 // An empty Location is exactly how a single-file app is recognised.
    public static bool CanInstallFromHere => string.IsNullOrEmpty(typeof(Installer).Assembly.Location);
#pragma warning restore IL3000

    /// <summary>From the running app: hand the work to a separate "--install" process and step aside.</summary>
    public static void InstallFromRunningApp()
    {
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--install") { UseShellExecute = false });
        Application.Exit();
    }

    /// <summary>
    /// Copies the running exe to the install folder, adds the shortcut and the Apps entry, then starts the
    /// installed copy. Returns false (with a message shown) if something went wrong.
    /// </summary>
    public static bool Install(bool quiet = false)
    {
        try
        {
            string source = Environment.ProcessPath!;
            StopOtherInstances();

            Directory.CreateDirectory(InstallDir);
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
                CopyWithRetry(source, InstalledExe);

            CreateShortcut();
            RegisterUninstall();

            // "Starten met Windows" was on (maybe pointing at an old copy): point it at the installed app.
            if (Autostart.IsEnabled) Autostart.Set(true, InstalledExe);

            Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            if (!quiet) MessageBox.Show($"Installeren is niet gelukt:\n{ex.Message}", AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    /// <summary>Called from Settings › Apps (via --uninstall). Keeps settings and history unless asked.</summary>
    public static void Uninstall()
    {
        var answer = MessageBox.Show(
            $"{AppInfo.Name} verwijderen?\n\nJe instellingen en batterijgeschiedenis worden ook verwijderd als je op Ja klikt. " +
            "Klik op Nee om alleen de app te verwijderen en je gegevens te bewaren.",
            AppInfo.Name, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer == DialogResult.Cancel) return;

        StopOtherInstances();
        try { Autostart.Set(false); } catch { }
        try { File.Delete(ShortcutPath); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        if (answer == DialogResult.Yes)
            try { Directory.Delete(AppSettings.Folder, true); } catch { }

        // The running exe can't delete itself: let a hidden cmd remove the folder a moment after we exit.
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{InstallDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }

    static void StopOtherInstances()
    {
        foreach (var p in Process.GetProcessesByName(AppInfo.Name))
        {
            if (p.Id == Environment.ProcessId) continue;
            try { p.Kill(); p.WaitForExit(5000); } catch { }
        }
    }

    static void CopyWithRetry(string from, string to)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { File.Copy(from, to, overwrite: true); return; }
            catch (IOException) when (attempt < 10) { Thread.Sleep(300); } // the old copy may still be closing
        }
    }

    static void CreateShortcut()
    {
        // WScript.Shell is the simplest way to write a .lnk without extra libraries.
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell ontbreekt");
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic link = shell.CreateShortcut(ShortcutPath);
            link.TargetPath = InstalledExe;
            link.WorkingDirectory = InstallDir;
            link.IconLocation = InstalledExe + ",0";
            link.Description = "Batterijniveaus van je draadloze apparaten";
            link.Save();
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }

    static void RegisterUninstall()
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", AppInfo.Name);
        key.SetValue("DisplayVersion", AppInfo.Version);
        key.SetValue("Publisher", AppInfo.Name);
        key.SetValue("DisplayIcon", InstalledExe + ",0");
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        key.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
    }
}
