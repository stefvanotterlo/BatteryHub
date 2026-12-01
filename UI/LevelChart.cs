using System.Drawing.Drawing2D;
using BatteryHub.Services;

namespace BatteryHub.UI;

/// <summary>Draws a battery level line (0–100%) over the last <c>range</c>, ending at "now".</summary>
public static class LevelChart
{
    /// <summary>True when there is enough history to draw something meaningful.</summary>
    public static bool HasEnoughData(IReadOnlyList<HistoryPoint> points) =>
        points.Count > 0 && DateTime.Now - points[0].Time >= TimeSpan.FromMinutes(20);

    /// <param name="fill">Soft fade-out area under the line.</param>
    public static void Draw(Graphics g, RectangleF plot, IReadOnlyList<HistoryPoint> points, TimeSpan range, Color color, float lineWidth, bool fill)
    {
        if (points.Count == 0) return;
        var now = DateTime.Now;
        var start = now - range;
        float X(DateTime t) => plot.Left + (float)(((t < start ? start : t) - start).TotalSeconds / range.TotalSeconds) * plot.Width;
        float Y(int p) => plot.Bottom - plot.Height * Math.Clamp(p, 0, 100) / 100f;

        var pts = new List<PointF>();
        foreach (var p in points)
        {
            var pt = new PointF(X(p.Time), Y(p.Percent));
            if (pts.Count > 0 && Math.Abs(pts[^1].X - pt.X) < 0.5f) pts[^1] = pt; // same moment on screen: keep the latest
            else pts.Add(pt);
        }
        pts.Add(new PointF(plot.Right, pts[^1].Y)); // the last value holds until now
        if (pts.Count < 2) return;

        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (fill)
        {
            using var area = new GraphicsPath();
            area.AddLines(pts.ToArray());
            area.AddLine(pts[^1].X, pts[^1].Y, pts[^1].X, plot.Bottom);
            area.AddLine(pts[^1].X, plot.Bottom, pts[0].X, plot.Bottom);
            area.CloseFigure();
            using var brush = new LinearGradientBrush(new RectangleF(plot.X, plot.Y - 1, plot.Width, plot.Height + 2),
                Color.FromArgb(60, color), Color.FromArgb(0, color), 90f);
            g.FillPath(brush, area);
        }

        using (var pen = new Pen(color, lineWidth) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLines(pen, pts.ToArray());

        // Dot on "now"
        float r = lineWidth * 1.8f;
        using (var dot = new SolidBrush(color))
            g.FillEllipse(dot, pts[^1].X - r, pts[^1].Y - r, r * 2, r * 2);

        g.SmoothingMode = old;
    }
}
