using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace BatteryHub.UI;

/// <summary>Base for the custom-painted controls: double buffered, theme-aware, DPI helper.</summary>
public abstract class ThemedControl : Control
{
    protected ThemedControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
    }

    public Theme Theme { get; set; } = Theme.Current();
    protected int S(float v) => (int)Math.Round(v * DeviceDpi / 96f);

    protected static void Prepare(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
    }
}

/// <summary>Windows 11 style on/off switch.</summary>
public sealed class ToggleSwitch : ThemedControl
{
    bool _checked;
    public event EventHandler? CheckedChanged;

    public ToggleSwitch()
    {
        Cursor = Cursors.Hand;
        Size = new Size(S(40), S(20));
    }

    public bool Checked
    {
        get => _checked;
        set { if (_checked == value) return; _checked = value; Invalidate(); }
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        Checked = !Checked;
        CheckedChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        var t = Theme;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.Rounded(r, r.Height / 2);
        if (_checked)
        {
            using var b = new SolidBrush(t.AppsLight ? t.Accent : t.AccentText);
            g.FillPath(b, path);
        }
        else
        {
            using var pen = new Pen(t.SubText, S(1));
            g.DrawPath(pen, path);
        }
        float knob = Height * 0.55f;
        float kx = _checked ? Width - knob - Height * 0.25f : Height * 0.25f;
        using var kb = new SolidBrush(_checked ? (t.AppsLight ? Color.White : Color.Black) : t.SubText);
        g.FillEllipse(kb, kx, (Height - knob) / 2f, knob, knob);
    }
}

/// <summary>A row of options where exactly one is selected (e.g. "Uit | 10% | 15% | 20%").</summary>
public sealed class SegmentedControl : ThemedControl
{
    string[] _options = Array.Empty<string>();
    int _selected;
    int _hover = -1;
    public event EventHandler? SelectedIndexChanged;

    public SegmentedControl() { Cursor = Cursors.Hand; }

    public string[] Options
    {
        get => _options;
        set
        {
            _options = value;
            using var g = CreateGraphics();
            using var f = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);
            int w = _options.Sum(o => (int)g.MeasureString(o, f).Width + S(22));
            Size = new Size(w + S(8), S(32));
            Invalidate();
        }
    }

    public int SelectedIndex
    {
        get => _selected;
        set { _selected = value; Invalidate(); }
    }

    IEnumerable<RectangleF> Segments()
    {
        if (_options.Length == 0) yield break;
        using var g = CreateGraphics();
        using var f = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);
        float total = _options.Sum(o => g.MeasureString(o, f).Width + S(22));
        float x = S(4), scale = (Width - S(8)) / total;
        foreach (var o in _options)
        {
            float w = (g.MeasureString(o, f).Width + S(22)) * scale;
            yield return new RectangleF(x, S(4), w, Height - S(8));
            x += w;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        var t = Theme;
        using (var bg = new SolidBrush(t.AppsLight ? Color.FromArgb(236, 236, 236) : Color.FromArgb(56, 56, 56)))
        using (var bp = Theme.Rounded(new RectangleF(0, 0, Width - 1, Height - 1), S(6)))
            g.FillPath(bg, bp);

        using var font = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);
        using var bold = new Font("Segoe UI Semibold", S(13), GraphicsUnit.Pixel);
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        int i = 0;
        foreach (var r in Segments())
        {
            bool sel = i == _selected;
            if (sel || i == _hover)
            {
                using var sb = new SolidBrush(sel ? t.Card : Color.FromArgb(30, t.Text));
                using var sp = Theme.Rounded(r, S(4));
                g.FillPath(sb, sp);
            }
            using var tb = new SolidBrush(sel ? t.Text : t.SubText);
            g.DrawString(_options[i], sel ? bold : font, tb, r, sf);
            i++;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int h = Segments().ToList().FindIndex(r => r.Contains(e.Location));
        if (h != _hover) { _hover = h; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = -1; Invalidate(); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        int i = Segments().ToList().FindIndex(r => r.Contains(e.Location));
        if (i >= 0 && i != _selected)
        {
            _selected = i;
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>
/// Scrolls one content control with a thin, see-through scrollbar instead of the (white) Windows one.
/// The content grows to its full height; this host moves it up and down and draws the thumb in a narrow
/// gutter on the right that has the window's own background.
/// </summary>
public sealed class ScrollHost : Panel
{
    readonly Control _content;
    readonly ScrollThumb _thumb;
    int _offset;

    public ScrollHost(Control content)
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        _content = content;
        _content.AutoSize = true;
        _content.Location = Point.Empty;
        _thumb = new ScrollThumb(this);
        Controls.Add(_content);
        Controls.Add(_thumb);
        _thumb.BringToFront();
        _content.SizeChanged += (_, _) => Relayout();
    }

    int S(float v) => (int)Math.Round(v * DeviceDpi / 96f);
    int Gutter => S(14);

    public Theme Theme
    {
        get => _thumb.Theme;
        set { _thumb.Theme = value; BackColor = value.WindowBack; _thumb.BackColor = value.WindowBack; _thumb.Invalidate(); }
    }

    internal int Offset => _offset;
    internal int MaxOffset => Math.Max(0, _content.Height - Height);

    public void ScrollTo(int offset)
    {
        int clamped = Math.Clamp(offset, 0, MaxOffset);
        if (clamped == _offset && _content.Top == -clamped) return;
        _offset = clamped;
        _content.Top = -_offset;
        _thumb.Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // Fixed width so the content wraps and only grows downwards.
        int w = Math.Max(1, Width - Gutter);
        _content.MinimumSize = new Size(w, 0);
        _content.MaximumSize = new Size(w, 0);
        Relayout();
    }

    void Relayout()
    {
        _thumb.Bounds = new Rectangle(Width - Gutter, 0, Gutter, Height);
        ScrollTo(_offset);
        _thumb.Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        // Wheel events bubble up here from the cards and rows inside.
        ScrollTo(_offset - e.Delta / 120 * S(64));
        if (e is HandledMouseEventArgs h) h.Handled = true;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) Relayout();
    }

    /// <summary>The thumb: 3 px and faint at rest, 6 px and clearer while hovered or dragged. No track, no arrows.</summary>
    sealed class ScrollThumb : ThemedControl
    {
        readonly ScrollHost _host;
        bool _hover, _dragging;
        int _dragStartY, _dragStartOffset;

        public ScrollThumb(ScrollHost host) { _host = host; }

        RectangleF ThumbRect()
        {
            int contentH = _host._content.Height;
            if (contentH <= Height || Height <= 0) return RectangleF.Empty;
            float h = Math.Max(S(36), Height * (float)Height / contentH);
            float y = (Height - h) * _host.Offset / Math.Max(1, _host.MaxOffset);
            float w = _hover || _dragging ? S(6) : S(3);
            return new RectangleF(Width - w - S(4), y + S(2), w, h - S(4));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Prepare(g);
            g.Clear(Theme.WindowBack);
            var r = ThumbRect();
            if (r.IsEmpty) return;
            int alpha = _dragging ? 150 : _hover ? 115 : 60;
            using var brush = new SolidBrush(Color.FromArgb(alpha, Theme.Text));
            using var path = Theme.Rounded(r, r.Width / 2);
            g.FillPath(brush, path);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            var r = ThumbRect();
            if (r.IsEmpty) return;
            if (e.Y < r.Top || e.Y > r.Bottom)
            {
                // Click beside the thumb: jump a page.
                _host.ScrollTo(_host.Offset + (e.Y < r.Top ? -1 : 1) * (_host.Height - S(40)));
                return;
            }
            _dragging = true;
            _dragStartY = e.Y;
            _dragStartOffset = _host.Offset;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            var r = ThumbRect();
            float track = Height - r.Height;
            if (track <= 0) return;
            _host.ScrollTo(_dragStartOffset + (int)((e.Y - _dragStartY) * _host.MaxOffset / track));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e) => _host.OnMouseWheel(e);
    }
}

/// <summary>One line in the charging overview: icon, name, why it's in this group, and the level.</summary>
public sealed class ChargeRow : ThemedControl
{
    readonly BatteryDevice _device;
    readonly string _why;
    readonly int _threshold;
    public event Action<BatteryDevice, Point>? MenuRequested;

    public ChargeRow(BatteryDevice device, string why, int threshold)
    {
        _device = device;
        _why = why;
        _threshold = threshold;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right) MenuRequested?.Invoke(_device, PointToScreen(e.Location));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        var t = Theme;
        var d = _device;
        Color level = Theme.LevelColor(d.Percent, d.Charging, _threshold);

        using (var bg = new SolidBrush(t.Card))
        using (var border = new Pen(t.CardBorder))
        using (var path = Theme.Rounded(new RectangleF(0, 0, Width - 1, Height - 1), S(6)))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }

        var tile = new RectangleF(S(16), (Height - S(36)) / 2f, S(36), S(36));
        using (var tb = new SolidBrush(Color.FromArgb(t.AppsLight ? 30 : 45, level)))
        using (var tp = Theme.Rounded(tile, S(8)))
            g.FillPath(tb, tp);
        using (var glyphFont = new Font(Glyphs.IconFont, S(18), GraphicsUnit.Pixel))
        using (var gb = new SolidBrush(level))
            g.DrawString(Glyphs.For(d.Kind), glyphFont, gb, tile, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });

        using var nameFont = new Font("Segoe UI Semibold", S(14), GraphicsUnit.Pixel);
        using var whyFont = new Font("Segoe UI", S(12), GraphicsUnit.Pixel);
        using var pctFont = new Font("Segoe UI Semibold", S(20), GraphicsUnit.Pixel);
        using var text = new SolidBrush(t.Text);
        using var sub = new SolidBrush(t.SubText);
        var noWrap = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };

        string pct = d.Percent is int p ? $"{p}%" : "—";
        var ps = g.MeasureString(pct, pctFont);
        using (var pb = new SolidBrush(d.Percent is int lp && lp <= _threshold && !d.Charging ? level : t.Text))
            g.DrawString(pct, pctFont, pb, Width - S(20) - ps.Width, (Height - ps.Height) / 2f);

        float left = S(66), maxW = Width - left - ps.Width - S(40);
        g.DrawString(d.Name, nameFont, text, new RectangleF(left, S(12), maxW, S(20)), noWrap);
        g.DrawString(_why, whyFont, sub, new RectangleF(left, S(34), maxW, S(18)), noWrap);
    }
}

/// <summary>Windows 11 style standard button.</summary>
public sealed class PillButton : ThemedControl
{
    bool _hover;

    public PillButton() { Cursor = Cursors.Hand; }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        var t = Theme;
        Color back = !Enabled ? t.Card : _hover ? t.Hover : (t.AppsLight ? Color.FromArgb(251, 251, 251) : Color.FromArgb(55, 55, 55));
        using (var bb = new SolidBrush(back))
        using (var border = new Pen(t.CardBorder))
        using (var path = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), S(5)))
        {
            g.FillPath(bb, path);
            g.DrawPath(border, path);
        }
        using var font = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);
        using var tb = new SolidBrush(Enabled ? t.Text : Color.FromArgb(110, t.SubText));
        g.DrawString(Text, font, tb, new RectangleF(0, 0, Width, Height),
            new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
    }
}

/// <summary>A card with a title and a wrapping paragraph; grows in height to fit its text.</summary>
public sealed class InfoCard : ThemedControl
{
    public string Title { get; }
    public string Body { get; }
    public string? Glyph { get; init; }

    public InfoCard(string title, string body)
    {
        Title = title;
        Body = body;
        Height = S(80);
    }

    int TextLeft => Glyph != null ? S(58) : S(20);

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width <= 0) return;
        using var g = CreateGraphics();
        using var bodyFont = new Font("Segoe UI", S(12), GraphicsUnit.Pixel);
        var size = g.MeasureString(Body, bodyFont, Math.Max(10, Width - TextLeft - S(20)));
        int wanted = S(40) + (int)Math.Ceiling(size.Height) + S(16);
        if (Height != wanted) Height = wanted;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        var t = Theme;
        using (var bg = new SolidBrush(t.Card))
        using (var border = new Pen(t.CardBorder))
        using (var path = Theme.Rounded(new RectangleF(0, 0, Width - 1, Height - 1), S(6)))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }

        if (Glyph != null)
        {
            using var gf = new Font(Glyphs.IconFont, S(18), GraphicsUnit.Pixel);
            using var gb = new SolidBrush(t.Text);
            g.DrawString(Glyph, gf, gb, new RectangleF(S(18), S(14), S(24), S(24)),
                new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        }

        using var titleFont = new Font("Segoe UI", S(14), GraphicsUnit.Pixel);
        using var bodyFont = new Font("Segoe UI", S(12), GraphicsUnit.Pixel);
        using var tb = new SolidBrush(t.Text);
        using var db = new SolidBrush(t.SubText);
        float w = Width - TextLeft - S(20);
        g.DrawString(Title, titleFont, tb, TextLeft, S(16));
        g.DrawString(Body, bodyFont, db, new RectangleF(TextLeft, S(40), w, Height - S(40)));
    }
}

/// <summary>A settings card: title + description on the left, a control on the right.</summary>
public sealed class SettingRow : ThemedControl
{
    readonly Control _editor;
    public string Title { get; }
    public string Description { get; }
    public string? Glyph { get; init; }

    public SettingRow(string title, string description, Control editor)
    {
        Title = title;
        Description = description;
        _editor = editor;
        Controls.Add(editor);
        Height = S(68);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        _editor.Location = new Point(Width - _editor.Width - S(20), (Height - _editor.Height) / 2);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        var t = Theme;
        using (var bg = new SolidBrush(t.Card))
        using (var border = new Pen(t.CardBorder))
        using (var path = Theme.Rounded(new RectangleF(0, 0, Width - 1, Height - 1), S(6)))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }

        int left = S(20);
        if (Glyph != null)
        {
            using var gf = new Font(Glyphs.IconFont, S(18), GraphicsUnit.Pixel);
            using var gb = new SolidBrush(t.Text);
            g.DrawString(Glyph, gf, gb, new RectangleF(S(18), 0, S(24), Height),
                new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
            left = S(58);
        }

        using var titleFont = new Font("Segoe UI", S(14), GraphicsUnit.Pixel);
        using var descFont = new Font("Segoe UI", S(12), GraphicsUnit.Pixel);
        using var tb = new SolidBrush(t.Text);
        using var db = new SolidBrush(t.SubText);
        var noWrap = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
        float maxW = Width - left - _editor.Width - S(40);
        g.DrawString(Title, titleFont, tb, new RectangleF(left, S(14), maxW, S(20)), noWrap);
        g.DrawString(Description, descFont, db, new RectangleF(left, S(36), maxW, S(18)), noWrap);
    }
}
