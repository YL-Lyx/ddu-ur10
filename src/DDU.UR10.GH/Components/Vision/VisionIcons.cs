using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Icons for the vision components, drawn in code (24 x 24): a coloured tile per panel and a short glyph.</summary>
internal static class VisionIcons
{
    static readonly Dictionary<string, Bitmap> Cache = new();

    public static readonly Color Camera = Color.FromArgb(45, 45, 48);
    public static readonly Color Calibration = Color.FromArgb(120, 70, 160);
    public static readonly Color Vision2D = Color.FromArgb(30, 110, 200);
    public static readonly Color Vision3D = Color.FromArgb(20, 140, 100);

    public static Bitmap Get(string glyph, Color colour)
    {
        string key = glyph + colour.ToArgb();
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var b)) return b;
            b = Draw(glyph, colour);
            Cache[key] = b;
            return b;
        }
    }

    static Bitmap Draw(string glyph, Color colour)
    {
        var bmp = new Bitmap(24, 24);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var path = new GraphicsPath();
        var r = new RectangleF(1.5f, 1.5f, 21f, 21f);
        float d = 7f;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        using var fill = new SolidBrush(colour);
        g.FillPath(fill, path);
        using var pen = new Pen(Color.FromArgb(25, 25, 25), 1f);
        g.DrawPath(pen, path);
        float size = glyph.Length <= 1 ? 12f : glyph.Length == 2 ? 9.5f : 7.5f;
        using var font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
        var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(glyph, font, Brushes.White, new RectangleF(0, 0.5f, 24, 24), format);
        return bmp;
    }
}
