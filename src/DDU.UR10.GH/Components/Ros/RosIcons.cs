using System.Drawing;
using System.Drawing.Drawing2D;

namespace DDU.UR10.GH.Components.Ros;

/// <summary>ROS 2 component icons, drawn in code (24 x 24). Dark navy with a teal accent.</summary>
internal static class RosIcons
{
    static Bitmap? connect, state, fk, ik, check, scene, plan;

    static readonly Color Navy = Color.FromArgb(34, 49, 78);
    static readonly Color Teal = Color.FromArgb(20, 160, 150);
    static readonly Color Red = Color.FromArgb(210, 60, 50);
    static readonly Color Grey = Color.FromArgb(150, 150, 155);

    /// <summary>Three linked nodes (a ROS graph) with a plug.</summary>
    public static Bitmap Connect => connect ??= Draw(g =>
    {
        using var line = new Pen(Navy, 1.6f);
        g.DrawLine(line, 5, 6, 12, 12);
        g.DrawLine(line, 12, 12, 19, 6);
        g.DrawLine(line, 12, 12, 12, 19);
        using var node = new SolidBrush(Navy);
        foreach (var (x, y) in new[] { (5f, 6f), (19f, 6f) }) g.FillEllipse(node, x - 3.5f, y - 3.5f, 7, 7);
        using var teal = new SolidBrush(Teal);
        g.FillEllipse(teal, 8, 8, 8, 8);
        g.FillRectangle(node, 9, 18, 6, 4);
        g.FillRectangle(node, 10, 21, 1.5f, 2.5f);
        g.FillRectangle(node, 12.5f, 21, 1.5f, 2.5f);
    });

    /// <summary>An arm with a live dot.</summary>
    public static Bitmap State => state ??= Draw(g =>
    {
        Arm(g, Navy);
        using var teal = new SolidBrush(Teal);
        g.FillEllipse(teal, 15, 1.5f, 7, 7);
    });

    /// <summary>An arm and an arrow to its tip.</summary>
    public static Bitmap Fk => fk ??= Draw(g =>
    {
        Arm(g, Navy);
        using var arrow = new Pen(Teal, 2f) { EndCap = LineCap.ArrowAnchor };
        g.DrawLine(arrow, 3, 3, 14, 3);
    });

    /// <summary>A target with an arm reaching it.</summary>
    public static Bitmap Ik => ik ??= Draw(g =>
    {
        Arm(g, Navy);
        using var ring = new Pen(Teal, 1.6f);
        g.DrawEllipse(ring, 14, 1, 9, 9);
        g.DrawLine(ring, 18.5f, 0, 18.5f, 11);
        g.DrawLine(ring, 13, 5.5f, 24, 5.5f);
    });

    /// <summary>A pose and a check mark.</summary>
    public static Bitmap Check => check ??= Draw(g =>
    {
        Arm(g, Navy);
        using var ok = new Pen(Teal, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLines(ok, [new PointF(13, 5), new PointF(16, 9), new PointF(22, 2)]);
    });

    /// <summary>Two obstacles on a table.</summary>
    public static Bitmap Scene => scene ??= Draw(g =>
    {
        using var table = new SolidBrush(Grey);
        g.FillRectangle(table, 1, 20, 22, 3);
        using var a = new SolidBrush(Navy);
        g.FillRectangle(a, 3, 9, 8, 11);
        using var b = new SolidBrush(Teal);
        g.FillRectangle(b, 13, 4, 8, 16);
    });

    /// <summary>A path around an obstacle.</summary>
    public static Bitmap Plan => plan ??= Draw(g =>
    {
        using var block = new SolidBrush(Red);
        g.FillRectangle(block, 9, 12, 6, 10);
        using var path = new Pen(Teal, 2f) { DashStyle = DashStyle.Solid };
        g.DrawBezier(path, new PointF(2, 21), new PointF(4, 2), new PointF(20, 2), new PointF(22, 21));
        using var end = new SolidBrush(Navy);
        g.FillEllipse(end, 0, 18.5f, 5, 5);
        g.FillEllipse(end, 19.5f, 18.5f, 5, 5);
    });

    static void Arm(Graphics g, Color c)
    {
        using var pen = new Pen(c, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, [new PointF(4, 21), new PointF(4, 13), new PointF(11, 8), new PointF(13, 14)]);
        using var b = new SolidBrush(c);
        g.FillRectangle(b, 1, 20, 7, 3);
    }

    static Bitmap Draw(Action<Graphics> paint)
    {
        var bmp = new Bitmap(24, 24);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        paint(g);
        return bmp;
    }
}
