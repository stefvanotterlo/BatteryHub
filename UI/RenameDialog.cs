using System.Runtime.InteropServices;

namespace BatteryHub.UI;

/// <summary>Give a device your own name ("Toetsenbord" instead of "MX MCHNCL M") and pick its icon.</summary>
public sealed class RenameDialog : Form
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    static readonly DeviceKind[] Kinds =
    {
        DeviceKind.Mouse, DeviceKind.Keyboard, DeviceKind.Headphones, DeviceKind.Speaker,
        DeviceKind.Phone, DeviceKind.Gamepad, DeviceKind.Pen, DeviceKind.Unknown,
    };

    readonly Theme _theme = Theme.Current();
    readonly TextBox _name = new() { BorderStyle = BorderStyle.FixedSingle };
    readonly List<(Rectangle Rect, DeviceKind Kind)> _kindRects = new();
    DeviceKind _kind;
    int _hoverKind = -1;

    public string ChosenName => _name.Text.Trim();
    public DeviceKind ChosenKind => _kind;
    /// <summary>True when the user clicked "Herstellen": go back to the device's own name and icon.</summary>
    public bool Reset { get; private set; }

    int S(float v) => (int)Math.Round(v * DeviceDpi / 96f);

    public RenameDialog(string currentName, DeviceKind currentKind)
    {
        _kind = currentKind;
        Text = "Naam en icoon";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        Icon = AppInfo.Icon();
        ClientSize = new Size(S(420), S(250));
        BackColor = _theme.WindowBack;
        ForeColor = _theme.Text;
        Font = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);

        _name.Text = currentName;
        _name.Font = new Font("Segoe UI", S(14), GraphicsUnit.Pixel);
        _name.BackColor = _theme.Card;
        _name.ForeColor = _theme.Text;
        _name.SetBounds(S(20), S(44), S(380), S(30));
        Controls.Add(_name);

        var save = new PillButton { Theme = _theme, Text = "Opslaan" };
        var reset = new PillButton { Theme = _theme, Text = "Herstellen" };
        var cancel = new PillButton { Theme = _theme, Text = "Annuleren" };
        save.SetBounds(S(300), S(200), S(100), S(32));
        cancel.SetBounds(S(192), S(200), S(100), S(32));
        reset.SetBounds(S(20), S(200), S(110), S(32));
        save.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        reset.Click += (_, _) => { Reset = true; DialogResult = DialogResult.OK; Close(); };
        Controls.AddRange(new Control[] { save, cancel, reset });
        AcceptButton = null;
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { DialogResult = DialogResult.OK; Close(); }
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = _theme.AppsLight ? 0 : 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _name.Focus();
        _name.SelectAll();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var label = new Font("Segoe UI Semibold", S(13), GraphicsUnit.Pixel);
        using var glyphFont = new Font(Glyphs.IconFont, S(20), GraphicsUnit.Pixel);
        using var tb = new SolidBrush(_theme.Text);
        g.DrawString("Naam", label, tb, S(18), S(18));
        g.DrawString("Icoon", label, tb, S(18), S(90));

        _kindRects.Clear();
        int size = S(42), x = S(20);
        for (int i = 0; i < Kinds.Length; i++, x += size + S(6))
        {
            var r = new Rectangle(x, S(116), size, size);
            _kindRects.Add((r, Kinds[i]));
            bool selected = Kinds[i] == _kind;
            using (var bg = new SolidBrush(selected ? Color.FromArgb(60, _theme.Accent) : i == _hoverKind ? _theme.Hover : _theme.Card))
            using (var border = new Pen(selected ? _theme.AccentText : _theme.CardBorder, selected ? S(2) : 1))
            using (var path = Theme.Rounded(r, S(6)))
            {
                g.FillPath(bg, path);
                g.DrawPath(border, path);
            }
            g.DrawString(Glyphs.For(Kinds[i]), glyphFont, tb, r,
                new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int h = _kindRects.FindIndex(k => k.Rect.Contains(e.Location));
        if (h != _hoverKind) { _hoverKind = h; Invalidate(); }
        Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        int i = _kindRects.FindIndex(k => k.Rect.Contains(e.Location));
        if (i >= 0) { _kind = _kindRects[i].Kind; Invalidate(); }
    }
}
