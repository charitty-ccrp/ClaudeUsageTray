using System.Drawing.Drawing2D;

namespace ClaudeUsageTray.UI;

/// <summary>Drawing primitives shared by the popup panel and the overlay panels so they always look the same.</summary>
internal static class PanelPainter
{
    public static void DrawLine(Graphics g, string text, Font font, Color color, Rectangle bounds, TextFormatFlags flags) =>
        TextRenderer.DrawText(g, text, font, bounds, color, flags);

    /// <summary>Rounded progress bar: a track with a fill of at least one bar-height so tiny values still look round.</summary>
    /// <param name="elapsed">Share of the window's time gone (0..1): drawn as a small tick, so usage can be compared with time.</param>
    /// <param name="ahead">Usage is past the tick: the tick is drawn in the warning colour.</param>
    public static void Bar(Graphics g, Rectangle bounds, int percent, Color fill, double? elapsed = null, bool ahead = false)
    {
        using (var track = new SolidBrush(Theme.Track)) FillPill(g, track, bounds);
        if (percent > 0)
        {
            var fillWidth = Math.Clamp(bounds.Width * percent / 100, bounds.Height, bounds.Width);
            using var brush = new SolidBrush(fill);
            FillPill(g, brush, new Rectangle(bounds.X, bounds.Y, fillWidth, bounds.Height));
        }
        if (elapsed is not { } e || e <= 0 || e >= 1) return;

        var x = bounds.X + (float)(bounds.Width * e);
        var width = Math.Max(2f, bounds.Height / 4f);
        using var tick = new Pen(ahead ? Theme.Warning : Theme.Foreground, width);
        g.DrawLine(tick, x, bounds.Y - width, x, bounds.Bottom + width);
    }

    public static void FillPill(Graphics g, Brush brush, Rectangle r)
    {
        var d = r.Height;
        using var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 90, 180);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 180);
        path.CloseFigure();
        g.FillPath(brush, path);
    }
}
