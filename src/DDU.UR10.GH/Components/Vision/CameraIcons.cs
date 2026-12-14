using System.Drawing;
using System.Drawing.Drawing2D;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Component icons, drawn in code (24 x 24) so no image files are needed.</summary>
internal static class CameraIcons
{
    static Bitmap? camera;

    /// <summary>A phone with a lens.</summary>
    public static Bitmap Camera => camera ??= DrawCamera();

    static Bitmap DrawCamera()
    {
        var bmp = new Bitmap(24, 24);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var body = new SolidBrush(Color.FromArgb(45, 45, 48));
        using var outline = new Pen(Color.FromArgb(20, 20, 20), 1f);
        using var path = RoundedRect(new RectangleF(5.5f, 1.5f, 13f, 21f), 3f);
        g.FillPath(body, path);
        g.DrawPath(outline, path);
        using var lensRing = new SolidBrush(Color.FromArgb(200, 200, 205));
        using var lens = new SolidBrush(Color.FromArgb(30, 110, 200));
        g.FillEllipse(lensRing, 8f, 4f, 8f, 8f);
        g.FillEllipse(lens, 9.5f, 5.5f, 5f, 5f);
        using var dot = new SolidBrush(Color.FromArgb(230, 180, 40));
        g.FillEllipse(dot, 10.5f, 15f, 3f, 3f);
        return bmp;
    }

    static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
