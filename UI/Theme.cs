using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Microsoft.Win32;

namespace BatteryHub.UI;

public sealed record Theme(bool AppsLight, bool TaskbarLight, Color Accent)
{
    public static Theme Current()
    {
        bool apps = true, taskbar = false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            apps = key?.GetValue("AppsUseLightTheme") is int a ? a != 0 : true;
            taskbar = key?.GetValue("SystemUsesLightTheme") is int s ? s != 0 : false;
        }
        catch { }

        var accent = Color.FromArgb(0, 120, 212);
        try
        {
            using var dwm = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (dwm?.GetValue("AccentColor") is int v)
                accent = Color.FromArgb(255, v & 0xFF, (v >> 8) & 0xFF, (v >> 16) & 0xFF);
        }
        catch { }

        return new Theme(apps, taskbar, accent);
    }

    // Flyout
    public Color Back => AppsLight ? Color.FromArgb(249, 249, 249) : Color.FromArgb(32, 32, 32);
    public Color Hover => AppsLight ? Color.FromArgb(234, 234, 234) : Color.FromArgb(50, 50, 50);
    public Color Text => AppsLight ? Color.FromArgb(26, 26, 26) : Color.FromArgb(243, 243, 243);
    public Color SubText => AppsLight ? Color.FromArgb(96, 96, 96) : Color.FromArgb(170, 170, 170);
    public Color Divider => AppsLight ? Color.FromArgb(224, 224, 224) : Color.FromArgb(56, 56, 56);
    public Color FlyoutFooter => AppsLight ? Color.FromArgb(238, 238, 238) : Color.FromArgb(27, 27, 27);
    public Color Track =>AppsLight ? Color.FromArgb(220, 220, 220) : Color.FromArgb(70, 70, 70);

    // Main window
    public Color WindowBack => AppsLight ? Color.FromArgb(243, 243, 243) : Color.FromArgb(28, 28, 28);
    public Color Card => AppsLight ? Color.White : Color.FromArgb(43, 43, 43);
    public Color CardBorder => AppsLight ? Color.FromArgb(229, 229, 229) : Color.FromArgb(58, 58, 58);
    /// <summary>Accent tuned for contrast against the current background.</summary>
    public Color AccentText => AppsLight ? Shade(Accent, -0.25f) : Shade(Accent, 0.35f);

    // Taskbar
    public Color TaskbarText => TaskbarLight ? Color.FromArgb(20, 20, 20) : Color.White;

    public static Color LevelColor(int? percent, bool charging, int lowThreshold)
    {
        if (charging) return Color.FromArgb(0, 150, 255);
        if (percent is not int p) return Color.Gray;
        int low = lowThreshold > 0 ? lowThreshold : 20;
        if (p <= low) return Color.FromArgb(240, 60, 60);
        if (p <= Math.Max(low + 20, 40)) return Color.FromArgb(255, 170, 0);
        return Color.FromArgb(40, 190, 90);
    }

    static Color Shade(Color c, float amount)
    {
        int Mix(int v) => amount < 0 ? (int)(v * (1 + amount)) : (int)(v + (255 - v) * amount);
        return Color.FromArgb(255, Mix(c.R), Mix(c.G), Mix(c.B));
    }

    public static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

public static class Glyphs
{
    public static readonly string IconFont = Detect();

    static string Detect()
    {
        try
        {
            using var fonts = new InstalledFontCollection();
            return fonts.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
        }
        catch { return "Segoe MDL2 Assets"; }
    }

    public const string Refresh = "";
    public const string More = "";
    public const string OpenWindow = "";
    public const string Bolt = "";
    public const string Bluetooth = "";

    public static string For(DeviceKind kind) => kind switch
    {
        DeviceKind.Mouse => "",
        DeviceKind.Keyboard => "",
        DeviceKind.Headphones => "",
        DeviceKind.Speaker => "",
        DeviceKind.Phone => "",
        DeviceKind.Gamepad => "",
        DeviceKind.Pen => "",
        DeviceKind.Laptop => "",
        _ => Bluetooth,
    };
}
