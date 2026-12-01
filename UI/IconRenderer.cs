using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace BatteryHub.UI;

/// <summary>Draws the small tray icons: the percentage as a number with a level bar underneath.</summary>
public static class IconRenderer
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);

    static int IconSize => Math.Max(16, SystemInformation.SmallIconSize.Width);

    public static Icon Percent(int? percent, bool charging, bool connected, Theme theme, int lowThreshold)
    {
        int size = IconSize;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            Color fg = theme.TaskbarLight ? Color.FromArgb(24, 24, 24) : Color.White;
            Color level = Theme.LevelColor(percent, charging, lowThreshold);
            bool low = percent is int lp && lowThreshold > 0 && lp <= lowThreshold && !charging;
            Color textColor = !connected ? Color.FromArgb(150, fg) : low ? level : fg;

            int barH = Math.Max(2, size / 7);
            int textH = size - barH - Math.Max(1, size / 16);

            string text = percent?.ToString() ?? "?";
            using (var path = new GraphicsPath())
            using (var family = new FontFamily("Segoe UI"))
            {
                path.AddString(text, family, (int)FontStyle.Bold, textH / 0.72f, PointF.Empty, StringFormat.GenericTypographic);
                var b = path.GetBounds();
                float sx = Math.Min(1f, size / b.Width) * (text.Length >= 3 ? 1f : 0.95f);
                float sy = textH / b.Height;
                // Move the glyph box to (0,0), scale it to fill the icon, then center horizontally.
                using var m2 = new Matrix();
                m2.Translate(-b.X, -b.Y);
                m2.Scale(sx, sy, MatrixOrder.Append);
                m2.Translate((size - b.Width * sx) / 2f, 0, MatrixOrder.Append);
                path.Transform(m2);
                using var brush = new SolidBrush(textColor);
                g.FillPath(brush, path);
            }

            // Level bar
            g.SmoothingMode = SmoothingMode.None;
            int y = size - barH;
            using (var track = new SolidBrush(Color.FromArgb(70, fg))) g.FillRectangle(track, 0, y, size, barH);
            if (percent is int p)
            {
                int w = Math.Max(1, (int)Math.Round(size * Math.Clamp(p, 0, 100) / 100.0));
                using var fill = new SolidBrush(connected ? level : Color.FromArgb(150, level));
                g.FillRectangle(fill, 0, y, w, barH);
            }
        }
        return ToIcon(bmp);
    }

    static Icon ToIcon(Bitmap bmp)
    {
        IntPtr h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { DestroyIcon(h); }
    }
}
