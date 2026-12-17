using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace WaitingForYou.App.Assets;

public enum TrayBadgeState
{
    Idle = 0,
    Working = 1,
    CompletedUnviewed = 2,
    Failed = 3,
    WaitingForReply = 4
}

public static class IconGenerator
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon CreateTrayIcon(TrayBadgeState state)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Dark obsidian rounded badge background
        using (var bgPath = CreateRoundedRect(new RectangleF(2, 2, 28, 28), 7))
        using (var bgBrush = new LinearGradientBrush(
            new PointF(2, 2),
            new PointF(30, 30),
            Color.FromArgb(255, 24, 31, 48),
            Color.FromArgb(255, 14, 18, 29)))
        using (var borderPen = new Pen(Color.FromArgb(140, 148, 163, 184), 1.4f))
        {
            g.FillPath(bgBrush, bgPath);
            g.DrawPath(borderPen, bgPath);
        }

        // Stylized "W" / waveform radar glyph
        using (var glyphPen = new Pen(Color.FromArgb(245, 241, 245, 249), 2.5f))
        {
            glyphPen.StartCap = LineCap.Round;
            glyphPen.EndCap = LineCap.Round;
            glyphPen.LineJoin = LineJoin.Round;
            g.DrawLines(glyphPen,
            [
                new PointF(8f, 11.5f),
                new PointF(11.5f, 21f),
                new PointF(16f, 13.5f),
                new PointF(20.5f, 21f),
                new PointF(24f, 11.5f)
            ]);
        }

        // Priority status indicator dot at bottom-right
        var dotColor = state switch
        {
            TrayBadgeState.WaitingForReply => Color.FromArgb(255, 232, 121, 249),
            TrayBadgeState.Failed => Color.FromArgb(255, 251, 113, 133),
            TrayBadgeState.CompletedUnviewed => Color.FromArgb(255, 251, 191, 36),
            TrayBadgeState.Working => Color.FromArgb(255, 56, 189, 248),
            _ => Color.FromArgb(255, 52, 211, 153)
        };

        using (var haloBrush = new SolidBrush(Color.FromArgb(255, 14, 18, 29)))
        {
            g.FillEllipse(haloBrush, 19.5f, 19.5f, 11.5f, 11.5f);
        }

        using (var dotBrush = new SolidBrush(dotColor))
        {
            g.FillEllipse(dotBrush, 21.2f, 21.2f, 8.2f, 8.2f);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        var diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
