using BatteryHub.Services;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace BatteryHub.UI;

/// <summary>
/// A transparent strip that lives *inside* the Windows taskbar, just left of the system tray,
/// showing every device as "glyph  percentage". It is a layered child window of Shell_TrayWnd.
/// </summary>
public sealed class TaskbarWidget : NativeWindow, IDisposable
{
    #region Win32
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? name);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);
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
    [StructLayout(LayoutKind.Sequential)] struct TRACKMOUSEEVENT { public int cbSize; public uint dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }

    const int WS_CHILD = 0x40000000, WS_CLIPSIBLINGS = 0x04000000;
    const int WS_EX_LAYERED = 0x00080000, WS_EX_NOACTIVATE = 0x08000000;
    [DllImport("user32.dll")] static extern IntPtr SetCapture(IntPtr h);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();

    const uint SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;
    const int WM_MOUSEACTIVATE = 0x0021, WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202,
              WM_RBUTTONUP = 0x0205, WM_CAPTURECHANGED = 0x0215, WM_MOUSELEAVE = 0x02A3;
    const uint TME_LEAVE = 0x00000002;
    #endregion

    IReadOnlyList<BatteryDevice> _devices = Array.Empty<BatteryDevice>();
    readonly List<Rectangle> _itemRects = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1500 };
    readonly ToolTip _tip = new() { InitialDelay = 400, ShowAlways = true };
    IntPtr _taskbar;
    Theme _theme = Theme.Current();
    int _lowThreshold = 20;
    bool _enabled = true, _tracking;
    int _hover = -1;
    Rectangle _lastBounds;
    Size _renderedSize;

    /// <summary>Left edge as a fraction of the taskbar width; null = default spot next to the system tray.</summary>
    double? _position;

    // 0 = main taskbar (Shell_TrayWnd), 1.. = taskbar of another monitor (Shell_SecondaryTrayWnd)
    readonly int _monitor;
    TaskbarStyle _style = TaskbarStyle.Numbers;
    bool _animate, _prediction;
    readonly System.Windows.Forms.Timer _anim = new() { Interval = 50 };
    float _phase;

    // Dragging the whole strip
    bool _mouseDown, _dragging;
    int _downScreenX, _downWidgetX;

    /// <summary>Left click; argument is the widget's screen rectangle (to anchor a popup).</summary>
    public event Action<Rectangle>? Clicked;
    public event Action<Point>? RightClicked;
    /// <summary>Raised after the user dropped the strip somewhere else (fraction of the taskbar width).</summary>
    public event Action<double>? PositionChanged;

    public TaskbarWidget(int monitor = 0)
    {
        _monitor = monitor;
        _timer.Tick += (_, _) => { if (!_dragging) Attach(renderIfMoved: true); };
        _timer.Start();
        _anim.Tick += (_, _) => { _phase = (_phase + 0.025f) % 1f; Render(); };
    }

    public void Update(IReadOnlyList<BatteryDevice> devices, Theme theme, int lowThreshold, bool enabled, double? position,
        TaskbarStyle style = TaskbarStyle.Numbers, bool animate = false, bool prediction = false)
    {
        _devices = devices;
        _theme = theme;
        _lowThreshold = lowThreshold;
        _enabled = enabled;
        _style = style;
        _animate = animate;
        _prediction = prediction;
        if (!_dragging) _position = position;
        Attach(renderIfMoved: false);
        Render();

        // The charging shine only runs while something is actually charging.
        bool charging = animate && devices.Any(d => d.Charging && d.Connected);
        if (charging && !_anim.Enabled) _anim.Start();
        else if (!charging && _anim.Enabled) { _anim.Stop(); Render(); }
    }

    /// <summary>The taskbar window this strip lives in (main one, or the n-th secondary one).</summary>
    IntPtr FindTaskbar()
    {
        if (_monitor == 0) return FindWindow("Shell_TrayWnd", null);
        IntPtr h = IntPtr.Zero;
        for (int i = 0; i < _monitor; i++)
        {
            h = FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null);
            if (h == IntPtr.Zero) return IntPtr.Zero;
        }
        return h;
    }

    /// <summary>Number of taskbars on other monitors.</summary>
    public static int SecondaryTaskbarCount()
    {
        int n = 0;
        for (IntPtr h = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_SecondaryTrayWnd", null); h != IntPtr.Zero;
             h = FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null))
            n++;
        return n;
    }

    public Rectangle ScreenBounds => Handle != IntPtr.Zero && GetWindowRect(Handle, out var r)
        ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;

    /// <summary>(Re)creates the child window when the taskbar appears or Explorer restarts.</summary>
    void Attach(bool renderIfMoved)
    {
        if (!_enabled)
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
            return;
        }

        var taskbar = FindTaskbar();
        if (taskbar == IntPtr.Zero)
        {
            if (Handle != IntPtr.Zero) DestroyHandle(); // monitor unplugged
            return;
        }

        if (Handle == IntPtr.Zero || taskbar != _taskbar || !IsWindow(Handle))
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
            _taskbar = taskbar;
            CreateHandle(new CreateParams
            {
                Caption = "BatteryHub.TaskbarWidget",
                Parent = taskbar,
                Style = WS_CHILD | WS_CLIPSIBLINGS,
                ExStyle = WS_EX_LAYERED | WS_EX_NOACTIVATE,
            });
            _lastBounds = Rectangle.Empty;
            Render();
            return;
        }

        if (renderIfMoved && _renderedSize != Size.Empty)
        {
            var bounds = Place(_renderedSize);
            if (bounds != _lastBounds) Render();
        }
    }

    float Scale => _taskbar != IntPtr.Zero && GetDpiForWindow(_taskbar) is uint dpi and > 0 ? dpi / 96f : 1f;

    /// <summary>Where the widget goes, in taskbar client coordinates.</summary>
    Rectangle Place(Size size)
    {
        GetWindowRect(_taskbar, out var tb);
        int width = tb.Right - tb.Left, height = tb.Bottom - tb.Top;
        int x;
        if (_position is double p)
        {
            // Where the user dragged it.
            x = (int)Math.Round(p * width);
        }
        else
        {
            // Default: just left of the system tray (^, network, clock). Other monitors only have a clock there.
            var tray = FindWindowEx(_taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            int trayLeft = tray != IntPtr.Zero && GetWindowRect(tray, out var tr) ? tr.Left - tb.Left
                : width - (int)((_monitor == 0 ? 250 : 130) * Scale);
            x = trayLeft - size.Width - (int)(6 * Scale);
        }
        x = Math.Clamp(x, 0, Math.Max(0, width - size.Width)); // never off the taskbar
        return new Rectangle(x, 0, size.Width, height);
    }

    void Render()
    {
        if (Handle == IntPtr.Zero) return;
        if (_devices.Count == 0)
        {
            ShowWindow(Handle, 0);
            _renderedSize = Size.Empty;
            return;
        }

        GetWindowRect(_taskbar, out var tb);
        int height = Math.Max(24, tb.Bottom - tb.Top);
        float s = Scale;
        int S(float v) => (int)Math.Round(v * s);

        using var glyphFont = new Font(Glyphs.IconFont, S(16), GraphicsUnit.Pixel);
        using var smallGlyphFont = new Font(Glyphs.IconFont, S(10), GraphicsUnit.Pixel);
        using var boltFont = new Font(Glyphs.IconFont, S(11), GraphicsUnit.Pixel);
        using var textFont = new Font("Segoe UI Semibold", S(13), GraphicsUnit.Pixel);
        var typo = StringFormat.GenericTypographic;
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        // Measure: the width of one item depends on the chosen style
        _itemRects.Clear();
        var textWidths = new List<float>();
        int x = 0, pad = S(8), gap = S(6);
        using (var probe = new Bitmap(1, 1))
        using (var pg = Graphics.FromImage(probe))
        {
            pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            foreach (var d in _devices)
            {
                float tw = pg.MeasureString(PercentText(d), textFont, 200, typo).Width;
                textWidths.Add(tw);
                int w = _style switch
                {
                    TaskbarStyle.Rings => pad + S(26) + pad,
                    TaskbarStyle.Dots => pad + S(16) + S(5) + S(8) + pad,
                    TaskbarStyle.Batteries => pad + S(16) + gap + S(25) + gap + (int)Math.Ceiling(tw) + pad,
                    _ => pad + S(16) + gap + (int)Math.Ceiling(tw) + (d.Charging ? S(12) : 0) + pad,
                };
                _itemRects.Add(new Rectangle(x, 0, w, height));
                x += w + S(2);
            }
        }
        int width = Math.Max(1, x - S(2));
        _renderedSize = new Size(width, height);

        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.FromArgb(1, 0, 0, 0)); // almost invisible, but catches the mouse

            Color fg = _theme.TaskbarText;

            // While dragging, the whole strip is "picked up": one highlight with an outline around everything.
            if (_dragging)
            {
                var all = new RectangleF(0.5f, S(4), width - 1, height - S(8));
                using var db = new SolidBrush(_theme.TaskbarLight ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(36, 255, 255, 255));
                using var dp = Theme.Rounded(all, S(5));
                using var pen = new Pen(Color.FromArgb(_theme.TaskbarLight ? 90 : 110, fg), Math.Max(1, S(1)));
                g.FillPath(db, dp);
                g.DrawPath(pen, dp);
            }

            for (int i = 0; i < _devices.Count; i++)
            {
                var d = _devices[i];
                var r = _itemRects[i];

                if (i == _hover && !_dragging)
                {
                    using var hb = new SolidBrush(_theme.TaskbarLight ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(26, 255, 255, 255));
                    using var hp = Theme.Rounded(new RectangleF(r.X, S(4), r.Width, height - S(8)), S(5));
                    g.FillPath(hb, hp);
                }

                Color level = Theme.LevelColor(d.Percent, d.Charging, _lowThreshold);
                bool low = d.Percent is int lp && _lowThreshold > 0 && lp <= _lowThreshold && !d.Charging;

                // Disconnected: keeps its spot with the last known value, but dimmed.
                Color itemFg = d.Connected ? fg : Color.FromArgb(_theme.TaskbarLight ? 120 : 110, fg);
                if (!d.Connected) { level = Color.FromArgb(110, level); low = false; }

                bool animate = _animate && d.Charging && d.Connected;
                Color trackColor = Color.FromArgb(_theme.TaskbarLight ? 45 : 60, fg);
                float textH = textFont.GetHeight(g);
                float ty = (height - textH) / 2f - S(2);

                if (_style == TaskbarStyle.Rings)
                {
                    // Ring that fills with the level, the device glyph inside
                    float ringD = S(22), cx = r.X + r.Width / 2f, cy = height / 2f;
                    var ring = new RectangleF(cx - ringD / 2, cy - ringD / 2, ringD, ringD);
                    using (var tp = new Pen(trackColor, S(2.5f))) g.DrawEllipse(tp, ring);
                    if (d.Percent is int rp && rp > 0)
                        using (var lp2 = new Pen(level, S(2.5f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(lp2, ring, -90, 360f * rp / 100f);
                    if (animate)
                        using (var shine = new Pen(Color.FromArgb(200, 255, 255, 255), S(2.5f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(shine, ring, -90 + 360f * _phase, 28);
                    using (var gb = new SolidBrush(low ? level : itemFg))
                        DrawGlyphCentered(g, Glyphs.For(d.Kind), S(11), ring, gb);
                    continue;
                }

                // Device glyph (all other styles)
                using (var gb = new SolidBrush(itemFg))
                    g.DrawString(Glyphs.For(d.Kind), glyphFont, gb, new RectangleF(r.X + pad, 0, S(16), height), center);

                if (_style == TaskbarStyle.Dots)
                {
                    // Just a colored dot: compact; pulses while charging
                    float dd = S(8), dx = r.X + pad + S(16) + S(5), dy = (height - dd) / 2f;
                    int alpha = animate ? (int)(130 + 125 * Math.Abs(Math.Sin(_phase * Math.PI))) : 255;
                    using var db2 = new SolidBrush(Color.FromArgb(Math.Min(alpha, level.A), level));
                    g.FillEllipse(db2, dx, dy, dd, dd);
                    continue;
                }

                if (_style == TaskbarStyle.Batteries)
                {
                    // Small battery shape that fills, then the percentage
                    float bx = r.X + pad + S(16) + gap, bh = S(11), bw = S(22), by = (height - bh) / 2f;
                    using (var outline = new Pen(itemFg, Math.Max(1, S(1.2f))))
                    using (var op = Theme.Rounded(new RectangleF(bx, by, bw, bh), S(2.5f)))
                        g.DrawPath(outline, op);
                    using (var nub = new SolidBrush(itemFg))
                        g.FillRectangle(nub, bx + bw + S(0.5f), by + bh * 0.3f, S(2), bh * 0.4f);
                    if (d.Percent is int bpct && bpct > 0)
                    {
                        var inner = new RectangleF(bx + S(2), by + S(2), Math.Max(S(2), (bw - S(4)) * bpct / 100f), bh - S(4));
                        using (var fb = new SolidBrush(level)) g.FillRectangle(fb, inner);
                        if (animate) DrawShine(g, inner, S(6));
                    }
                    using (var tbBrush = new SolidBrush(low ? level : itemFg))
                        g.DrawString(PercentText(d), textFont, tbBrush, bx + bw + S(3) + gap, (height - textH) / 2f, typo);
                    continue;
                }

                // Numbers (default): percentage with a thin level bar underneath
                float tx = r.X + pad + S(16) + gap;
                using (var tbBrush = new SolidBrush(low ? level : itemFg))
                    g.DrawString(PercentText(d), textFont, tbBrush, tx, ty, typo);

                if (d.Charging)
                    using (var cb = new SolidBrush(level))
                        g.DrawString(Glyphs.Bolt, boltFont, cb, tx + textWidths[i] + S(2), ty + S(3), typo);

                float barY = ty + textH + S(1);
                var track = new RectangleF(tx, barY, textWidths[i], S(3));
                using (var trackBrush = new SolidBrush(trackColor))
                using (var tp = Theme.Rounded(track, S(1.5f)))
                    g.FillPath(trackBrush, tp);
                if (d.Percent is int p && p > 0)
                {
                    var fill = new RectangleF(tx, barY, Math.Max(S(3), textWidths[i] * p / 100f), S(3));
                    using var fb = new SolidBrush(level);
                    using var fp = Theme.Rounded(fill, S(1.5f));
                    g.FillPath(fb, fp);
                    if (animate) DrawShine(g, fill, S(8));
                }
            }

            // A light band sliding over a filled area while charging
            void DrawShine(Graphics gr, RectangleF area, float bandWidth)
            {
                float bx = area.X - bandWidth + (area.Width + bandWidth) * _phase;
                var band = new RectangleF(bx, area.Y, bandWidth, area.Height);
                var clip = gr.Clip;
                gr.SetClip(area);
                using (var shine = new LinearGradientBrush(new RectangleF(band.X - 1, band.Y, band.Width + 2, band.Height),
                    Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 0f))
                {
                    shine.InterpolationColors = new ColorBlend
                    {
                        Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(190, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) },
                        Positions = new[] { 0f, 0.5f, 1f },
                    };
                    gr.FillRectangle(shine, band);
                }
                gr.Clip = clip;
            }
        }

        var bounds = Place(_renderedSize);
        _lastBounds = bounds;
        SetWindowPos(Handle, IntPtr.Zero /* HWND_TOP */, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        Present(bmp);
    }

    /// <summary>
    /// Draws an icon-font glyph exactly in the middle of a box. Icon fonts carry extra space above and
    /// below their glyphs, so "center the text" lands off-center; this centers on the glyph's real outline.
    /// </summary>
    static void DrawGlyphCentered(Graphics g, string glyph, float emSize, RectangleF box, Brush brush)
    {
        using var family = new FontFamily(Glyphs.IconFont);
        using var path = new GraphicsPath();
        path.AddString(glyph, family, (int)FontStyle.Regular, emSize, PointF.Empty, StringFormat.GenericTypographic);
        var b = path.GetBounds();
        if (b.Width <= 0 || b.Height <= 0) return;
        using var move = new Matrix();
        move.Translate(box.X + (box.Width - b.Width) / 2f - b.X, box.Y + (box.Height - b.Height) / 2f - b.Y);
        path.Transform(move);
        g.FillPath(brush, path);
    }

    static string PercentText(BatteryDevice d) => d.Percent is int p ? $"{p}%" : "–";

    void Present(Bitmap bmp)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = CreateCompatibleDC(screen);
        IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
        IntPtr old = SelectObject(mem, hbmp);
        try
        {
            var size = new SIZE { CX = bmp.Width, CY = bmp.Height };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
            UpdateLayeredWindow(Handle, screen, IntPtr.Zero, ref size, mem, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>Mouse x from a mouse message, in screen coordinates (works under capture, outside the strip too).</summary>
    int ScreenX(IntPtr lParam)
    {
        GetWindowRect(Handle, out var r);
        return r.Left + (short)((long)lParam & 0xFFFF);
    }

    int HitTest(IntPtr lParam)
    {
        int x = (short)((long)lParam & 0xFFFF), y = (short)(((long)lParam >> 16) & 0xFFFF);
        return _itemRects.FindIndex(r => r.Contains(x, y));
    }

    [System.Diagnostics.Conditional("DEBUG")]
    static void DebugLog(string line)
    {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "batteryhub-widget.log"), $"{DateTime.Now:HH:mm:ss.fff} {line}\n"); } catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg is >= 0x0200 and <= 0x020E or 0x0215 or 0x02A3 or 0x0021)
            DebugLog($"msg=0x{m.Msg:X4} down={_mouseDown} drag={_dragging} cursor={Cursor.Position}");
        switch (m.Msg)
        {
            case WM_MOUSEACTIVATE:
                m.Result = (IntPtr)3; // MA_NOACTIVATE: never steal focus from the user's app
                return;

            case WM_LBUTTONDOWN:
                _mouseDown = true;
                _dragging = false;
                _downScreenX = ScreenX(m.LParam);
                _downWidgetX = _lastBounds.X;
                SetCapture(Handle); // keep receiving mouse moves while dragging outside the strip
                return;

            case WM_MOUSEMOVE:
                if (_mouseDown)
                {
                    int dx = ScreenX(m.LParam) - _downScreenX;
                    if (!_dragging && Math.Abs(dx) >= SystemInformation.DragSize.Width)
                    {
                        _dragging = true;
                        try { _tip.Hide(this); } catch { }
                        Render(); // draw the "picked up" highlight
                    }
                    if (_dragging) MoveTo(_downWidgetX + dx);
                    return;
                }
                if (!_tracking)
                {
                    var tme = new TRACKMOUSEEVENT { cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = TME_LEAVE, hwndTrack = Handle };
                    _tracking = TrackMouseEvent(ref tme);
                }
                int hit = HitTest(m.LParam);
                if (hit != _hover)
                {
                    _hover = hit;
                    Render();
                    ShowTip();
                }
                break;

            case WM_MOUSELEAVE:
                _tracking = false;
                if (_mouseDown) break;
                _hover = -1;
                try { _tip.Hide(this); } catch { }
                Render();
                break;

            case WM_LBUTTONUP:
            {
                bool wasDragging = _dragging;
                _mouseDown = false;
                _dragging = false;
                ReleaseCapture();
                try { _tip.Hide(this); } catch { }
                if (wasDragging)
                {
                    Render();
                    if (_position is double p) PositionChanged?.Invoke(p);
                }
                else
                {
                    Clicked?.Invoke(ScreenBounds);
                }
                return;
            }

            case WM_CAPTURECHANGED:
                // Capture taken away mid-drag (e.g. Alt+Tab): keep the strip where it is now.
                if (_dragging && m.LParam != Handle)
                {
                    _mouseDown = _dragging = false;
                    Render();
                    if (_position is double cp) PositionChanged?.Invoke(cp);
                }
                break;

            case WM_RBUTTONUP:
                try { _tip.Hide(this); } catch { }
                RightClicked?.Invoke(Cursor.Position);
                return;
        }
        base.WndProc(ref m);
    }

    /// <summary>Moves the strip during a drag (x in taskbar coordinates) and remembers it as a fraction.</summary>
    void MoveTo(int x)
    {
        GetWindowRect(_taskbar, out var tb);
        int width = tb.Right - tb.Left;
        if (width <= 0) return;
        x = Math.Clamp(x, 0, Math.Max(0, width - _lastBounds.Width));
        _position = (double)x / width;
        _lastBounds = new Rectangle(x, 0, _lastBounds.Width, _lastBounds.Height);
        SetWindowPos(Handle, IntPtr.Zero, x, 0, 0, 0, SWP_NOACTIVATE | SWP_NOSIZE);
    }

    void ShowTip()
    {
        try
        {
            if (_hover < 0 || _hover >= _devices.Count) { _tip.Hide(this); return; }
            var d = _devices[_hover];
            string detail = d.Parts.Count > 1
                ? string.Join("  ", d.Parts.Where(p => p.Percent.HasValue).Select(p => $"{p.Label} {p.Percent}%"))
                : d.Percent is int p ? $"{p}%" : "onbekend";
            string text = $"{d.Name}\n{detail}{(d.Charging ? " · laadt op" : "")}";
            if (d.Stale)
                text += d.Connected
                    ? $"\nLaatste meting {Services.HistoryStore.FormatMoment(d.LastUpdated)}"
                    : $"\nNiet verbonden · laatst gezien {Services.HistoryStore.FormatMoment(d.LastUpdated)}";
            if (_prediction && d.Connected && !d.Charging && d.Remaining is TimeSpan left)
                text += $"\n{Services.HistoryStore.FormatRemaining(left)}";
            var r = _itemRects[_hover];
            _tip.Show(text, this, r.X, -(int)(52 * Scale), 4000);
        }
        catch { }
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Dispose();
        _anim.Stop();
        _anim.Dispose();
        _tip.Dispose();
        if (Handle != IntPtr.Zero) DestroyHandle();
    }
}
