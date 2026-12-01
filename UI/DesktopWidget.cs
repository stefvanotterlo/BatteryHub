using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace BatteryHub.UI;

/// <summary>
/// A small see-through block on the desktop with all batteries. It stays below your windows, can be
/// dragged anywhere (the spot is remembered) and opens BatteryHub on a double click.
/// </summary>
public sealed class DesktopWidget : NativeWindow, IDisposable
{
    #region Win32
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? name);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr h, ref POINT p);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, IntPtr pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION blend, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int CX, CY; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    const int WS_CHILD = 0x40000000, WS_CLIPSIBLINGS = 0x04000000;
    const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_NOZORDER = 0x4;
    const int WM_MOUSEACTIVATE = 0x21, WM_WINDOWPOSCHANGING = 0x46, WM_LBUTTONDOWN = 0x201, WM_LBUTTONDBLCLK = 0x203,
              WM_RBUTTONUP = 0x205, WM_NCLBUTTONDOWN = 0xA1, WM_EXITSIZEMOVE = 0x232, HTCAPTION = 2;
    static readonly IntPtr HWND_BOTTOM = new(1);
    #endregion

    IReadOnlyList<BatteryDevice> _devices = Array.Empty<BatteryDevice>();
    bool _enabled;
    int _lowThreshold = 20;
    Point? _location;

    public event Action? OpenRequested;
    public event Action<Point>? MenuRequested;
    /// <summary>Dropped at a new spot (screen coordinates of the top-left corner).</summary>
    public event Action<Point>? Moved;

    public DesktopWidget(int? x, int? y)
    {
        if (x is int px && y is int py) _location = new Point(px, py);
    }

    static float Scale => GetDpiForSystem() / 96f;
    static int S(float v) => (int)Math.Round(v * Scale);

    public void Update(IReadOnlyList<BatteryDevice> devices, bool enabled, int lowThreshold)
    {
        _devices = devices;
        _enabled = enabled;
        _lowThreshold = lowThreshold;

        if (!_enabled || _devices.Count == 0)
        {
            if (Handle != IntPtr.Zero) ShowWindow(Handle, 0);
            return;
        }
        // Live inside the desktop itself (the layer with the desktop icons), so it stays visible with
        // Win+D / "show desktop" and is never on top of your windows. Re-attach when Explorer restarts.
        var desktop = FindDesktopLayer();
        if (desktop == IntPtr.Zero) return;
        if (Handle == IntPtr.Zero || !IsWindow(Handle) || desktop != _desktop)
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
            _desktop = desktop;
            CreateHandle(new CreateParams
            {
                Caption = "BatteryHub.DesktopWidget",
                Parent = desktop,
                Style = WS_CHILD | WS_CLIPSIBLINGS,
                ExStyle = WS_EX_LAYERED | WS_EX_NOACTIVATE,
                ClassStyle = 0x8, // CS_DBLCLKS
            });
        }
        Render();
    }

    IntPtr _desktop;

    /// <summary>The window that holds the desktop icons (SHELLDLL_DefView), under Progman or a WorkerW.</summary>
    static IntPtr FindDesktopLayer()
    {
        var view = FindWindowEx(FindWindow("Progman", null), IntPtr.Zero, "SHELLDLL_DefView", null);
        for (IntPtr w = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "WorkerW", null); view == IntPtr.Zero && w != IntPtr.Zero;
             w = FindWindowEx(IntPtr.Zero, w, "WorkerW", null))
            view = FindWindowEx(w, IntPtr.Zero, "SHELLDLL_DefView", null);
        return view;
    }

    void Render()
    {
        var theme = Theme.Current();
        int width = S(250), header = S(36), row = S(40), bottom = S(10);
        int height = header + _devices.Count * row + bottom;

        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            // See-through rounded panel
            Color panel = theme.AppsLight ? Color.FromArgb(200, 250, 250, 250) : Color.FromArgb(185, 24, 24, 24);
            Color border = theme.AppsLight ? Color.FromArgb(60, 0, 0, 0) : Color.FromArgb(55, 255, 255, 255);
            Color text = theme.AppsLight ? Color.FromArgb(25, 25, 25) : Color.FromArgb(245, 245, 245);
            Color sub = theme.AppsLight ? Color.FromArgb(95, 95, 95) : Color.FromArgb(175, 175, 175);
            using (var pb = new SolidBrush(panel))
            using (var pen = new Pen(border))
            using (var path = Theme.Rounded(new RectangleF(0.5f, 0.5f, width - 1, height - 1), S(12)))
            {
                g.FillPath(pb, path);
                g.DrawPath(pen, path);
            }

            using var titleFont = new Font("Segoe UI Semibold", S(12), GraphicsUnit.Pixel);
            using var nameFont = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);
            using var pctFont = new Font("Segoe UI Semibold", S(13), GraphicsUnit.Pixel);
            using var glyphFont = new Font(Glyphs.IconFont, S(16), GraphicsUnit.Pixel);
            using var tb = new SolidBrush(text);
            using var sb = new SolidBrush(sub);
            var vcenter = new StringFormat { LineAlignment = StringAlignment.Center };
            var noWrap = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };

            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(AppInfo.IconBitmap(S(16)), S(14), (header - S(16)) / 2 + S(2), S(16), S(16));
            g.DrawString(AppInfo.Name, titleFont, sb, new RectangleF(S(36), S(2), width - S(50), header), vcenter);

            for (int i = 0; i < _devices.Count; i++)
            {
                var d = _devices[i];
                int y = header + i * row;
                Color level = Theme.LevelColor(d.Percent, d.Charging, _lowThreshold);
                if (!d.Connected) level = Color.FromArgb(120, level);
                using var nameBrush = new SolidBrush(d.Connected ? text : sub);

                g.DrawString(Glyphs.For(d.Kind), glyphFont, nameBrush, new RectangleF(S(12), y, S(24), row - S(6)),
                    new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });

                string pct = d.Percent is int p ? $"{p}%" : "—";
                float pw = g.MeasureString(pct, pctFont).Width;
                g.DrawString(pct, pctFont, nameBrush, new RectangleF(width - S(14) - pw, y, pw + S(2), row - S(10)), vcenter);
                g.DrawString(d.Name, nameFont, nameBrush, new RectangleF(S(44), y, width - S(44) - pw - S(22), row - S(10)), noWrap);

                var bar = new RectangleF(S(44), y + row - S(12), width - S(58), S(4));
                using (var track = new SolidBrush(theme.AppsLight ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(55, 255, 255, 255)))
                using (var tp = Theme.Rounded(bar, S(2)))
                    g.FillPath(track, tp);
                if (d.Percent is int bp && bp > 0)
                    using (var fb = new SolidBrush(level))
                    using (var fp = Theme.Rounded(new RectangleF(bar.X, bar.Y, Math.Max(S(4), bar.Width * bp / 100f), bar.Height), S(2)))
                        g.FillPath(fb, fp);
            }
        }

        var wa = Screen.PrimaryScreen!.WorkingArea;
        var loc = _location ?? new Point(wa.Right - width - S(24), wa.Top + S(24)); // default: top right of the desktop
        // Keep it on a visible screen (e.g. after unplugging a monitor)
        if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(loc, new Size(width, height)))))
            loc = new Point(wa.Right - width - S(24), wa.Top + S(24));

        // Child window: position in the desktop layer's coordinates, on top of the icons
        var client = new POINT { X = loc.X, Y = loc.Y };
        ScreenToClient(_desktop, ref client);
        SetWindowPos(Handle, IntPtr.Zero /* HWND_TOP */, client.X, client.Y, width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        Present(bmp);
    }

    void Present(Bitmap bmp)
    {
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hbmp = bmp.GetHbitmap(Color.FromArgb(0));
        IntPtr old = SelectObject(mem, hbmp);
        try
        {
            var size = new SIZE { CX = bmp.Width, CY = bmp.Height };
            var src = new POINT();
            var blend = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(Handle, screen, IntPtr.Zero, ref size, mem, ref src, 0, ref blend, 2);
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_MOUSEACTIVATE:
                m.Result = (IntPtr)3; // never take focus
                return;
            case WM_LBUTTONDOWN:
                // Let Windows move it like a title bar
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                return;
            case WM_EXITSIZEMOVE:
                if (GetWindowRect(Handle, out var r))
                {
                    _location = new Point(r.Left, r.Top);
                    Moved?.Invoke(_location.Value);
                }
                break;
            case WM_LBUTTONDBLCLK:
            case 0xA3: // WM_NCLBUTTONDBLCLK (the second click can arrive as a "title bar" click)
                OpenRequested?.Invoke();
                return;
            case WM_RBUTTONUP:
                MenuRequested?.Invoke(Cursor.Position);
                return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero) DestroyHandle();
    }
}
