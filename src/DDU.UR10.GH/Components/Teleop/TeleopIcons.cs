using System.Drawing;
using System.Drawing.Drawing2D;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>Component icons, drawn in code (24 x 24) so no image files are needed.</summary>
internal static class TeleopIcons
{
    static Bitmap? teleop, gripper, recorder, cell;

    static readonly Color Dark = Color.FromArgb(45, 45, 48);
    static readonly Color Blue = Color.FromArgb(30, 110, 200);
    static readonly Color Gold = Color.FromArgb(220, 170, 40);

    /// <summary>A gamepad.</summary>
    public static Bitmap Teleop => teleop ??= Draw(g =>
    {
        using var body = new SolidBrush(Dark);
        using var path = new GraphicsPath();
        path.AddEllipse(1.5f, 7f, 9f, 13f);
        path.AddEllipse(13.5f, 7f, 9f, 13f);
        path.AddRectangle(new RectangleF(5f, 7f, 14f, 8f));
        g.FillPath(body, path);
        using var blue = new SolidBrush(Blue);
        g.FillEllipse(blue, 5f, 9.5f, 3.5f, 3.5f);
        using var gold = new SolidBrush(Gold);
        g.FillEllipse(gold, 15.5f, 9.5f, 3.5f, 3.5f);
        using var light = new Pen(Color.FromArgb(200, 200, 205), 1.2f);
        g.DrawLine(light, 10f, 8.5f, 14f, 8.5f);
    });

    /// <summary>Two jaws.</summary>
    public static Bitmap Gripper => gripper ??= Draw(g =>
    {
        using var body = new SolidBrush(Dark);
        g.FillRectangle(body, 4f, 2f, 16f, 8f);
        using var jaw = new SolidBrush(Gold);
        g.FillRectangle(jaw, 5f, 10f, 4f, 11f);
        g.FillRectangle(jaw, 15f, 10f, 4f, 11f);
        using var arrow = new Pen(Blue, 1.6f) { EndCap = LineCap.ArrowAnchor };
        g.DrawLine(arrow, 10f, 16f, 12.5f, 16f);
        using var arrow2 = new Pen(Blue, 1.6f) { EndCap = LineCap.ArrowAnchor };
        g.DrawLine(arrow2, 14f, 16f, 11.5f, 16f);
    });

    /// <summary>A record dot over a path of points.</summary>
    public static Bitmap Recorder => recorder ??= Draw(g =>
    {
        using var line = new Pen(Dark, 1.6f);
        g.DrawLines(line, [new PointF(2, 20), new PointF(8, 13), new PointF(14, 17), new PointF(21, 8)]);
        using var dot = new SolidBrush(Dark);
        foreach (var p in new[] { new PointF(2, 20), new PointF(8, 13), new PointF(14, 17) })
            g.FillEllipse(dot, p.X - 1.8f, p.Y - 1.8f, 3.6f, 3.6f);
        using var red = new SolidBrush(Color.FromArgb(210, 40, 40));
        g.FillEllipse(red, 15f, 1.5f, 8f, 8f);
    });

    /// <summary>A box on a stand.</summary>
    public static Bitmap Cell => cell ??= Draw(g =>
    {
        using var grey = new SolidBrush(Color.FromArgb(150, 150, 155));
        g.FillRectangle(grey, 2f, 19f, 20f, 3f);
        using var dark = new SolidBrush(Dark);
        g.FillRectangle(dark, 10f, 8f, 4f, 11f);
        using var orange = new Pen(Color.FromArgb(230, 120, 20), 1.4f) { DashStyle = DashStyle.Dash };
        g.DrawRectangle(orange, 3f, 2f, 18f, 16f);
    });

    static Bitmap Draw(Action<Graphics> paint)
    {
        var bmp = new Bitmap(24, 24);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        paint(g);
        return bmp;
    }
}
