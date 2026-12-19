using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using DDU.UR10.Core.Os;

namespace DDU.UR10.Vision.Imaging;

/// <summary>Draws results on a copy of the picture, for the components' Preview output.</summary>
public static class Preview
{
    static readonly Color[] Palette =
    [
        Color.FromArgb(230, 25, 75), Color.FromArgb(60, 180, 75), Color.FromArgb(0, 130, 200), Color.FromArgb(245, 130, 48),
        Color.FromArgb(145, 30, 180), Color.FromArgb(70, 240, 240), Color.FromArgb(240, 50, 230), Color.FromArgb(210, 245, 60),
    ];

    public static Color ColourOf(int i) => Palette[((i % Palette.Length) + Palette.Length) % Palette.Length];

    // Skeleton of the COCO 17 keypoints (RTMPose body).
    static readonly (int, int)[] Body =
    [
        (15, 13), (13, 11), (16, 14), (14, 12), (11, 12), (5, 11), (6, 12), (5, 6), (5, 7), (6, 8), (7, 9), (8, 10),
        (1, 2), (0, 1), (0, 2), (1, 3), (2, 4), (3, 5), (4, 6),
    ];

    /// <summary>The picture with masks (tinted), boxes, labels and keypoints drawn on it.</summary>
    public static Bitmap Draw(RgbImage image, IReadOnlyList<Detection2D> detections, string? caption = null)
    {
        var bmp = image.ToBitmap();
        TintMasks(bmp, detections);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float line = Math.Max(2f, Math.Max(image.Width, image.Height) / 400f);
        using var font = new Font(OsShell.UiFont, Math.Max(9f, Math.Max(image.Width, image.Height) / 70f), FontStyle.Bold, GraphicsUnit.Pixel);
        for (int i = 0; i < detections.Count; i++)
        {
            var d = detections[i];
            var colour = ColourOf(d.ClassId >= 0 ? d.ClassId : d.Class.GetHashCode(StringComparison.Ordinal));
            using var pen = new Pen(colour, line);
            var corners = d.Box.Corners().Select(p => new PointF((float)p.X, (float)p.Y)).ToArray();
            g.DrawPolygon(pen, corners);
            string label = string.Create(CultureInfo.InvariantCulture, $"{d.Class} {d.Score:0.00}");
            var size = g.MeasureString(label, font);
            var top = corners.OrderBy(p => p.Y).First();
            float ly = Math.Max(0, top.Y - size.Height);
            using (var back = new SolidBrush(Color.FromArgb(200, colour))) g.FillRectangle(back, top.X, ly, size.Width, size.Height);
            g.DrawString(label, font, Brushes.White, top.X, ly);
            DrawKeypoints(g, d, colour, line);
        }
        if (caption is not null)
        {
            var size = g.MeasureString(caption, font);
            using var back = new SolidBrush(Color.FromArgb(170, 0, 0, 0));
            g.FillRectangle(back, 0, bmp.Height - size.Height - 4, size.Width + 8, size.Height + 4);
            g.DrawString(caption, font, Brushes.White, 4, bmp.Height - size.Height - 2);
        }
        return bmp;
    }

    static void DrawKeypoints(Graphics g, Detection2D d, Color colour, float line)
    {
        if (d.Keypoints.Count == 0) return;
        var k = d.Keypoints;
        using var pen = new Pen(Color.FromArgb(220, Color.Yellow), line);
        if (k.Count >= 17)
            foreach (var (a, b) in Body)
                if (k[a].Score > 0.3 && k[b].Score > 0.3)
                    g.DrawLine(pen, (float)k[a].X, (float)k[a].Y, (float)k[b].X, (float)k[b].Y);
        float r = line * 1.6f;
        using var brush = new SolidBrush(colour);
        foreach (var p in k.Where(p => p.Score > 0.3))
            g.FillEllipse(brush, (float)p.X - r, (float)p.Y - r, 2 * r, 2 * r);
    }

    static void TintMasks(Bitmap bmp, IReadOnlyList<Detection2D> detections)
    {
        if (!detections.Any(d => d.Mask is not null)) return;
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
        try
        {
            var buf = new byte[data.Stride * bmp.Height];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            foreach (var d in detections)
            {
                if (d.Mask is not { } m) continue;
                var c = ColourOf(d.ClassId >= 0 ? d.ClassId : d.Class.GetHashCode(StringComparison.Ordinal));
                foreach (var (x, y) in m.Pixels())
                {
                    if (x < 0 || y < 0 || x >= bmp.Width || y >= bmp.Height) continue;
                    int i = y * data.Stride + x * 3;
                    buf[i] = (byte)((buf[i] + c.B) / 2);
                    buf[i + 1] = (byte)((buf[i + 1] + c.G) / 2);
                    buf[i + 2] = (byte)((buf[i + 2] + c.R) / 2);
                }
            }
            Marshal.Copy(buf, 0, data.Scan0, buf.Length);
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>Lines between matched points of two pictures, side by side.</summary>
    public static Bitmap DrawMatches(RgbImage a, RgbImage b, IReadOnlyList<(double X, double Y)> pa, IReadOnlyList<(double X, double Y)> pb, string? caption = null)
    {
        int h = Math.Max(a.Height, b.Height);
        var bmp = new Bitmap(a.Width + b.Width, h, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Black);
        using (var ba = a.ToBitmap()) g.DrawImage(ba, 0, 0, a.Width, a.Height);
        using (var bb = b.ToBitmap()) g.DrawImage(bb, a.Width, 0, b.Width, b.Height);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int step = Math.Max(1, pa.Count / 300);
        for (int i = 0; i < pa.Count; i += step)
        {
            using var pen = new Pen(Color.FromArgb(180, ColourOf(i)), 1.5f);
            g.DrawLine(pen, (float)pa[i].X, (float)pa[i].Y, (float)(pb[i].X + a.Width), (float)pb[i].Y);
        }
        if (caption is not null)
        {
            using var font = new Font(OsShell.UiFont, Math.Max(10f, h / 60f), FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString(caption, font, Brushes.White, 4, h - font.Height - 4);
        }
        return bmp;
    }

    /// <summary>A depth map as a colour picture (near = warm, far = cool); unknown pixels black.</summary>
    public static Bitmap DrawDepth(DepthImage depth)
    {
        var valid = depth.Metres.Where(v => v > 0 && float.IsFinite(v)).OrderBy(v => v).ToArray();
        float lo = valid.Length > 0 ? valid[(int)(valid.Length * 0.02)] : 0, hi = valid.Length > 0 ? valid[(int)(valid.Length * 0.98)] : 1;
        if (hi <= lo) hi = lo + 1e-3f;
        var rgb = new byte[depth.Width * depth.Height * 3];
        for (int i = 0; i < depth.Metres.Length; i++)
        {
            float v = depth.Metres[i];
            if (!(v > 0) || !float.IsFinite(v)) continue;
            double t = Math.Clamp((v - lo) / (hi - lo), 0, 1);
            var (r, gg, b) = Turbo(1 - t);
            rgb[i * 3] = r; rgb[i * 3 + 1] = gg; rgb[i * 3 + 2] = b;
        }
        return new RgbImage(depth.Width, depth.Height, rgb).ToBitmap();
    }

    // Google's Turbo colour map, polynomial approximation.
    static (byte, byte, byte) Turbo(double x)
    {
        double r = 0.13572138 + x * (4.61539260 + x * (-42.66032258 + x * (132.13108234 + x * (-152.94239396 + x * 59.28637943))));
        double g = 0.09140261 + x * (2.19418839 + x * (4.84296658 + x * (-14.18503333 + x * (4.27729857 + x * 2.82956604))));
        double b = 0.10667330 + x * (12.64194608 + x * (-60.58204836 + x * (110.36276771 + x * (-89.90310912 + x * 27.34824973))));
        static byte B(double v) => (byte)Math.Clamp((int)(v * 255), 0, 255);
        return (B(r), B(g), B(b));
    }
}
