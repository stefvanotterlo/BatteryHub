using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace BatteryHub.UI;

/// <summary>The compact popup that opens when you click the taskbar strip: every device with its battery level.</summary>
public sealed class FlyoutForm : Form
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    const int HeaderH = 48, RowH = 60, EmptyH = 72, BottomPad = 8, FooterH = 44, FormW = 340;

    IReadOnlyList<BatteryDevice> _devices = Array.Empty<BatteryDevice>();
    ISet<string> _hidden = new HashSet<string>();
    DateTime _updated;
    int _lowThreshold = 20;
    Theme _theme = Theme.Current();
    Rectangle? _anchor;

    Rectangle _refreshRect, _openRect, _menuRect;
    readonly List<(Rectangle Rect, BatteryDevice Device)> _rows = new();
    int _hoverRow = -1;
    string? _hoverButton;

    // Reordering rows by dragging
    int _pressIndex = -1, _downY, _dragRowY, _dropIndex;
    bool _dragging;
    public event Action<IReadOnlyList<string>>? OrderChanged;

    // Connect / disconnect button for Bluetooth audio devices
    ISet<string> _toggleable = new HashSet<string>();
    ISet<string> _busy = new HashSet<string>();
    readonly Dictionary<string, Rectangle> _connectRects = new();
    string? _pressedConnect;
    public event Action<BatteryDevice>? ConnectToggleRequested;

    /// <summary>Which devices get a Verbinden/Loskoppelen button, and which are busy (dis)connecting.</summary>
    public void SetConnectState(ISet<string> toggleable, ISet<string> busy)
    {
        _toggleable = toggleable;
        _busy = busy;
        if (Visible) Invalidate();
    }

    public DateTime LastHidden { get; private set; }
    public event Action? RefreshClicked;
    public event Action? OpenWindowClicked;
    public event Action<Point>? MenuClicked;
    public event Action<BatteryDevice, Point>? DeviceClicked;

    public FlyoutForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        Text = AppInfo.Name;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: no Alt+Tab entry
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
        ApplyThemeToFrame();
    }

    void ApplyThemeToFrame()
    {
        if (!IsHandleCreated) return;
        int dark = _theme.AppsLight ? 0 : 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
    }

    int S(int v) => (int)Math.Round(v * DeviceDpi / 96.0);

    public void SetData(IReadOnlyList<BatteryDevice> devices, ISet<string> hidden, DateTime updated, int lowThreshold)
    {
        if (_dragging) return; // don't swap the list out from under the mouse; the drop triggers a fresh update
        _devices = devices;
        _hidden = hidden;
        _updated = updated;
        _lowThreshold = lowThreshold;
        if (Visible) { ResizeAndPlace(); Invalidate(); }
    }

    /// <param name="anchor">Screen rectangle to open above (the taskbar strip); null = bottom right.</param>
    public void ShowFlyout(Rectangle? anchor = null)
    {
        _anchor = anchor;
        _theme = Theme.Current();
        BackColor = _theme.Back;
        ApplyThemeToFrame();
        ResizeAndPlace();
        Show();
        Activate();
        Invalidate();
    }

    void ResizeAndPlace()
    {
        int h = S(HeaderH) + (_devices.Count == 0 ? S(EmptyH) : _devices.Count * S(RowH)) + S(BottomPad) + S(FooterH);
        var screen = _anchor is Rectangle a && a != Rectangle.Empty ? Screen.FromRectangle(a) : Screen.FromPoint(Cursor.Position);
        var wa = screen.WorkingArea;
        var b = screen.Bounds;
        Size = new Size(S(FormW), Math.Min(h, wa.Height - S(24)));
        int margin = S(12);

        int x = wa.Right - Width - margin, y = wa.Bottom - Height - margin;
        if (_anchor is Rectangle r && r != Rectangle.Empty)
            x = Math.Clamp(r.Left + r.Width / 2 - Width / 2, wa.Left + margin, wa.Right - Width - margin);
        if (wa.Top > b.Top) y = wa.Top + margin; // taskbar at the top
        Location = new Point(x, y);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Hide();
        LastHidden = DateTime.Now;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Hide();
        else if (e.KeyCode == Keys.F5) RefreshClicked?.Invoke();
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var t = _theme;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(t.Back);

        using var titleFont = new Font("Segoe UI Semibold", S(15), GraphicsUnit.Pixel);
        using var nameFont = new Font("Segoe UI", S(14), GraphicsUnit.Pixel);
        using var smallFont = new Font("Segoe UI", S(12), GraphicsUnit.Pixel);
        using var pctFont = new Font("Segoe UI Semibold", S(15), GraphicsUnit.Pixel);
        using var glyphFont = new Font(Glyphs.IconFont, S(20), GraphicsUnit.Pixel);
        using var buttonFont = new Font(Glyphs.IconFont, S(14), GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(t.Text);
        using var subBrush = new SolidBrush(t.SubText);
        var noWrap = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
        var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        // Header: just the app name, quiet like Windows 11 flyouts
        var vcenter = new StringFormat { LineAlignment = StringAlignment.Center };
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.DrawImage(AppInfo.IconBitmap(S(20)), S(16), (S(HeaderH) - S(20)) / 2, S(20), S(20));
        using (var headFont = new Font("Segoe UI Semibold", S(14), GraphicsUnit.Pixel))
            g.DrawString(AppInfo.Name, headFont, textBrush, new RectangleF(S(42), 0, Width - S(60), S(HeaderH)), vcenter);

        // Footer: last update on the left, actions on the right (like the Quick Settings footer)
        int footerY = Height - S(FooterH);
        using (var fb = new SolidBrush(t.FlyoutFooter)) g.FillRectangle(fb, 0, footerY, Width, S(FooterH));
        using (var div = new Pen(t.Divider)) g.DrawLine(div, 0, footerY, Width, footerY);
        string updated = _updated == default ? "Bezig met zoeken…" : $"Bijgewerkt om {_updated:HH:mm}";
        g.DrawString(updated, smallFont, subBrush, new RectangleF(S(18), footerY, Width - S(140), S(FooterH)), vcenter);

        int btn = S(32), by = footerY + (S(FooterH) - btn) / 2;
        _menuRect = new Rectangle(Width - S(8) - btn, by, btn, btn);
        _openRect = new Rectangle(_menuRect.X - btn, by, btn, btn);
        _refreshRect = new Rectangle(_openRect.X - btn, by, btn, btn);
        DrawButton(g, _refreshRect, Glyphs.Refresh, buttonFont, textBrush, "refresh");
        DrawButton(g, _openRect, Glyphs.OpenWindow, buttonFont, textBrush, "open");
        DrawButton(g, _menuRect, Glyphs.More, buttonFont, textBrush, "menu");

        _rows.Clear();
        _connectRects.Clear();
        if (_devices.Count == 0)
        {
            var r = new RectangleF(S(16), S(HeaderH), Width - S(32), S(EmptyH));
            g.DrawString("Geen verbonden apparaten met batterij-informatie gevonden.", smallFont, subBrush, r, centered);
            return;
        }

        // Rows. While dragging, the others make room at the drop position and the dragged row floats on top.
        var order = DisplayOrder();
        for (int i = 0; i < order.Count; i++)
        {
            int y = S(HeaderH) + i * S(RowH);
            _rows.Add((new Rectangle(0, y, Width, S(RowH)), order[i]));
            if (_dragging && order[i] == _devices[_pressIndex]) continue;
            DrawRow(order[i], y, highlight: !_dragging && i == _hoverRow, lifted: false);
        }
        if (_dragging)
        {
            int maxY = S(HeaderH) + (_devices.Count - 1) * S(RowH);
            DrawRow(_devices[_pressIndex], Math.Clamp(_dragRowY, S(HeaderH), maxY), highlight: true, lifted: true);
        }

        void DrawRow(BatteryDevice d, int y, bool highlight, bool lifted)
        {
            if (highlight)
            {
                using var hb = new SolidBrush(lifted ? (t.AppsLight ? Color.White : Color.FromArgb(58, 58, 58)) : t.Hover);
                using var path = Theme.Rounded(new Rectangle(S(6), y + S(3), Width - S(12), S(RowH) - S(6)), S(6));
                g.FillPath(hb, path);
                if (lifted)
                {
                    using var pen = new Pen(t.AppsLight ? Color.FromArgb(200, 200, 200) : Color.FromArgb(90, 90, 90));
                    g.DrawPath(pen, path);
                }
            }

            bool dim = !d.Connected;
            using var nameBrush = new SolidBrush(dim ? t.SubText : t.Text);
            g.DrawString(Glyphs.For(d.Kind), glyphFont, nameBrush, new RectangleF(S(14), y + S(12), S(30), S(30)), centered);

            int left = S(56), right = Width - S(16);
            string pct = d.Percent is int p ? $"{p}%" : "—";
            var pctSize = g.MeasureString(pct, pctFont);
            Color level = Theme.LevelColor(d.Percent, d.Charging, _lowThreshold);
            bool low = d.Percent is int lp && _lowThreshold > 0 && lp <= _lowThreshold && !d.Charging;
            using (var pb = new SolidBrush(low ? level : nameBrush.Color))
                g.DrawString(pct, pctFont, pb, right - pctSize.Width, y + S(7));
            if (d.Charging)
                using (var cb = new SolidBrush(level))
                    g.DrawString(Glyphs.Bolt, buttonFont, cb, right - pctSize.Width - S(18), y + S(10));

            g.DrawString(d.Name, nameFont, nameBrush, new RectangleF(left, y + S(8), right - left - pctSize.Width - S(22), S(20)), noWrap);

            var bar = new Rectangle(left, y + S(32), right - left, S(4));
            using (var track = new SolidBrush(t.Track))
            using (var trackPath = Theme.Rounded(bar, S(2)))
                g.FillPath(track, trackPath);
            if (d.Percent is int bp && bp > 0)
            {
                using var fb = new SolidBrush(dim ? Color.FromArgb(140, level) : level);
                using var fp = Theme.Rounded(new Rectangle(bar.X, bar.Y, Math.Max(S(4), bar.Width * bp / 100), bar.Height), S(2));
                g.FillPath(fb, fp);
            }

            // Verbinden / Loskoppelen: on hover, and always while disconnected (one click to connect)
            float detailW = right - left;
            int rowIndex = _rows.FindIndex(r => r.Device == d);
            bool showButton = _toggleable.Contains(d.Id) && !lifted && (rowIndex == _hoverRow || !d.Connected || _busy.Contains(d.Id));
            if (showButton)
            {
                string label = _busy.Contains(d.Id) ? "Bezig…" : d.Connected ? "Loskoppelen" : "Verbinden";
                float bw = g.MeasureString(label, smallFont).Width + S(18);
                var br = new Rectangle((int)(right - bw), y + S(37), (int)bw, S(20));
                _connectRects[d.Id] = br;
                bool hot = _hoverButton == "connect:" + d.Id;
                using (var bb = new SolidBrush(hot ? t.Hover : (t.AppsLight ? Color.FromArgb(235, 235, 235) : Color.FromArgb(52, 52, 52))))
                using (var pill = Theme.Rounded(br, S(10)))
                using (var border = new Pen(t.Divider))
                {
                    g.FillPath(bb, pill);
                    g.DrawPath(border, pill);
                }
                using (var lb = new SolidBrush(d.Connected ? t.Text : t.AccentText))
                    g.DrawString(label, smallFont, lb, br, centered);
                detailW -= bw + S(8);
            }

            g.DrawString(Detail(d), smallFont, subBrush, new RectangleF(left, y + S(39), detailW, S(18)), noWrap);
        }
    }

    /// <summary>The device list as it should look right now (with the dragged row moved to its drop slot).</summary>
    List<BatteryDevice> DisplayOrder()
    {
        var list = _devices.ToList();
        if (_dragging && _pressIndex >= 0 && _pressIndex < list.Count)
        {
            var dragged = list[_pressIndex];
            list.RemoveAt(_pressIndex);
            list.Insert(Math.Clamp(_dropIndex, 0, list.Count), dragged);
        }
        return list;
    }

    string Detail(BatteryDevice d)
    {
        var parts = new List<string>();

        // Disconnected: the row stays with the last known value; say since when.
        if (!d.Connected)
        {
            parts.Add(d.Stale ? $"Niet verbonden · laatst gezien {Services.HistoryStore.FormatMomentShort(d.LastUpdated)}" : "Niet verbonden");
            if (_hidden.Contains(d.Id)) parts.Add("verborgen in taakbalk");
            return string.Join("  ·  ", parts);
        }

        foreach (var part in d.Parts.Where(p => p.Percent.HasValue || p.Label != "Case"))
            parts.Add($"{part.Label} {(part.Percent is int p ? p + "%" : "—")}{(part.Charging ? " ⚡" : "")}");
        if (d.Parts.Count == 0 && d.Charging) parts.Add("Opladen");

        if (d.Stale) parts.Add($"laatste meting {Services.HistoryStore.FormatMomentShort(d.LastUpdated)}");
        else if (d.Kind != DeviceKind.Laptop && d.Percent is null) parts.Add("open de case om te meten");
        else if (DateTime.Now - d.LastUpdated > TimeSpan.FromMinutes(2)) parts.Add($"gezien om {d.LastUpdated:HH:mm}");
        else if (d.Parts.Count == 0 && !d.Charging) parts.Add(d.Source);

        if (_hidden.Contains(d.Id)) parts.Add("verborgen in taakbalk");
        return string.Join("  ·  ", parts);
    }

    void DrawButton(Graphics g, Rectangle r, string glyph, Font font, Brush brush, string id)
    {
        if (_hoverButton == id)
        {
            using var hb = new SolidBrush(_theme.Hover);
            using var path = Theme.Rounded(r, S(4));
            g.FillPath(hb, path);
        }
        g.DrawString(glyph, font, brush, r, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _pressedConnect = _connectRects.FirstOrDefault(kv => kv.Value.Contains(e.Location)).Key;
        _pressIndex = _pressedConnect != null ? -1 : _rows.FindIndex(r => r.Rect.Contains(e.Location)); // the button is no drag handle
        _downY = e.Y;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_pressIndex >= 0 && _devices.Count > 1) // _pressIndex is only set while the left button is down
        {
            if (!_dragging && Math.Abs(e.Y - _downY) >= SystemInformation.DragSize.Height)
            {
                _dragging = true;
                Cursor = Cursors.SizeNS;
            }
            if (_dragging)
            {
                // The dragged row follows the mouse; the slot it is closest to becomes the drop position.
                _dragRowY = S(HeaderH) + _pressIndex * S(RowH) + (e.Y - _downY);
                _dropIndex = Math.Clamp((int)Math.Round((_dragRowY - S(HeaderH)) / (double)S(RowH)), 0, _devices.Count - 1);
                Invalidate();
                return;
            }
        }

        int hover = _rows.FindIndex(r => r.Rect.Contains(e.Location));
        var connectHit = _connectRects.FirstOrDefault(kv => kv.Value.Contains(e.Location)).Key;
        string? button = _refreshRect.Contains(e.Location) ? "refresh"
            : _openRect.Contains(e.Location) ? "open"
            : _menuRect.Contains(e.Location) ? "menu"
            : connectHit != null ? "connect:" + connectHit : null;
        if (hover != _hoverRow || button != _hoverButton)
        {
            _hoverRow = hover;
            _hoverButton = button;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverRow = -1;
        _hoverButton = null;
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (_refreshRect.Contains(e.Location)) { RefreshClicked?.Invoke(); return; }
        if (_openRect.Contains(e.Location)) { Hide(); OpenWindowClicked?.Invoke(); return; }
        if (_menuRect.Contains(e.Location)) { MenuClicked?.Invoke(PointToScreen(new Point(_menuRect.Left, _menuRect.Bottom))); return; }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;

        if (_dragging)
        {
            var order = DisplayOrder();
            bool changed = !order.Select(d => d.Id).SequenceEqual(_devices.Select(d => d.Id));
            _devices = order;
            _dragging = false;
            _pressIndex = -1;
            Cursor = Cursors.Default;
            Invalidate();
            if (changed) OrderChanged?.Invoke(order.Select(d => d.Id).ToList());
            return;
        }

        // The Verbinden / Loskoppelen button
        if (_pressedConnect != null)
        {
            string id = _pressedConnect;
            _pressedConnect = null;
            if (_connectRects.TryGetValue(id, out var rect) && rect.Contains(e.Location) && !_busy.Contains(id))
                if (_devices.FirstOrDefault(x => x.Id == id) is { } dev) ConnectToggleRequested?.Invoke(dev);
            return;
        }

        // A plain click on a row: device menu.
        var row = _rows.FirstOrDefault(r => r.Rect.Contains(e.Location));
        if (_pressIndex >= 0 && row.Device != null) DeviceClicked?.Invoke(row.Device, PointToScreen(e.Location));
        _pressIndex = -1;
    }
}
