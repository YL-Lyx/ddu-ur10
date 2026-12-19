using System.Drawing;
using System.Drawing.Drawing2D;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>
/// Icons for the vision components, drawn in code (24 x 24) in the teleop icons' style: dark shapes, a blue and a gold
/// accent, transparent background, no letters.
/// </summary>
internal static class VisionIcons
{
    static readonly Color Dark = Color.FromArgb(45, 45, 48);
    static readonly Color Blue = Color.FromArgb(30, 110, 200);
    static readonly Color Gold = Color.FromArgb(220, 170, 40);
    static readonly Color Grey = Color.FromArgb(150, 150, 155);
    static readonly Color Light = Color.FromArgb(225, 225, 228);
    static readonly Color Red = Color.FromArgb(210, 40, 40);
    static readonly Dictionary<string, Bitmap> Cache = new();

    // ---- Vision 2D ----

    /// <summary>Detect Objects: corner brackets around a gold cube.</summary>
    public static Bitmap DetectObjects => Get(nameof(DetectObjects), g =>
    {
        Cube(g, 7f, 9f, 9f);
        using var pen = new Pen(Dark, 2f) { StartCap = LineCap.Square, EndCap = LineCap.Square };
        foreach (var (x, y, dx, dy) in new[] { (2f, 2f, 1, 1), (22f, 2f, -1, 1), (2f, 22f, 1, -1), (22f, 22f, -1, -1) })
        {
            g.DrawLine(pen, x, y, x + 5 * dx, y);
            g.DrawLine(pen, x, y, x, y + 5 * dy);
        }
    });

    /// <summary>Estimate Human Pose: a stick figure with blue joints and a gold hand.</summary>
    public static Bitmap HumanPose => Get(nameof(HumanPose), g =>
    {
        using var bone = new Pen(Dark, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        PointF head = new(12, 4), neck = new(12, 8), hip = new(12, 15), lh = new(5, 12), rh = new(19.5f, 4.5f), lf = new(7, 22), rf = new(17, 22), le = new(7.5f, 9), re = new(16.5f, 7);
        g.DrawLine(bone, neck, hip);
        g.DrawLines(bone, [lh, le, neck, re, rh]);
        g.DrawLines(bone, [lf, hip, rf]);
        Dot(g, Dark, head, 2.7f);
        foreach (var p in new[] { le, re, hip, lf, rf, lh })
            Dot(g, Blue, p, 1.7f);
        Dot(g, Gold, rh, 2.7f);
    });

    /// <summary>Deconstruct Detection: a dashed box with a gold dot, branching to three blue dots.</summary>
    public static Bitmap DeconstructDetection => Get(nameof(DeconstructDetection), g =>
    {
        using var dash = new Pen(Dark, 1.4f) { DashStyle = DashStyle.Dash };
        g.DrawRectangle(dash, 2f, 6f, 10f, 12f);
        Dot(g, Gold, new PointF(7, 12), 2.4f);
        using var line = new Pen(Dark, 1.3f);
        foreach (float y in new[] { 5f, 12f, 19f })
        {
            g.DrawLine(line, 12f, 12f, 19f, y);
            Dot(g, Blue, new PointF(19.5f, y), 2.2f);
        }
    });

    // ---- Calibration ----

    /// <summary>Create Calibration Poses: a board seen by three cameras along dashed blue rays.</summary>
    public static Bitmap CalibrationPoses => Get(nameof(CalibrationPoses), g =>
    {
        Board(g, new RectangleF(5f, 17f, 14f, 5f), 5, 2);
        using var ray = new Pen(Blue, 1.2f) { DashStyle = DashStyle.Dash };
        var aim = new PointF(12, 18);
        foreach (var (p, angle) in new[] { (new PointF(4, 6), -35f), (new PointF(12, 3.5f), 0f), (new PointF(20, 6), 35f) })
        {
            g.DrawLine(ray, p, aim);
            SmallCamera(g, p, angle);
        }
    });

    /// <summary>Capture Views: a camera with a blue lens and a red record dot over a grey photo.</summary>
    public static Bitmap CaptureViews => Get(nameof(CaptureViews), g =>
    {
        using var grey = new SolidBrush(Grey);
        g.FillRectangle(grey, 9f, 2f, 13f, 10f);
        using var light = new SolidBrush(Light);
        g.FillPolygon(light, [new PointF(10, 11), new PointF(14, 6), new PointF(17, 9), new PointF(21, 5), new PointF(21, 11)]);
        Camera(g, new RectangleF(1.5f, 10f, 15f, 10f));
        Dot(g, Red, new PointF(19.5f, 18.5f), 3f);
    });

    /// <summary>Calibrate Camera: a checkerboard behind a blue lens.</summary>
    public static Bitmap CalibrateCamera => Get(nameof(CalibrateCamera), g =>
    {
        Board(g, new RectangleF(1.5f, 1.5f, 16f, 16f), 4, 4);
        Dot(g, Color.White, new PointF(16.75f, 16.75f), 6.5f);
        using var ring = new Pen(Dark, 2f);
        g.DrawEllipse(ring, 11.5f, 11.5f, 10.5f, 10.5f);
        Dot(g, Blue, new PointF(16.75f, 16.75f), 3.2f);
        Dot(g, Color.White, new PointF(15.5f, 15.5f), 1f);
    });

    /// <summary>Measure Work Surface: a grey table with gold height posts and blue measured points.</summary>
    public static Bitmap MeasureWorkSurface => Get(nameof(MeasureWorkSurface), g =>
    {
        using var table = new SolidBrush(Grey);
        g.FillPolygon(table, [new PointF(1, 21), new PointF(6, 13), new PointF(23, 13), new PointF(18, 21)]);
        using var post = new Pen(Gold, 2f);
        foreach (var (x, y, h) in new[] { (6f, 18.5f, 9f), (12f, 15f, 7f), (17f, 18.5f, 12f) })
        {
            g.DrawLine(post, x, y, x, y - h);
            Dot(g, Blue, new PointF(x, y - h), 2.1f);
        }
    });

    /// <summary>Check Calibration: a dark probe on a gold gauge block, with a blue check mark.</summary>
    public static Bitmap CheckCalibration => Get(nameof(CheckCalibration), g =>
    {
        using var block = new SolidBrush(Gold);
        g.FillRectangle(block, 2f, 16f, 13f, 6f);
        using var edge = new Pen(Color.FromArgb(160, 120, 20), 1f);
        g.DrawRectangle(edge, 2f, 16f, 13f, 6f);
        using var dark = new SolidBrush(Dark);
        g.FillRectangle(dark, 6f, 2f, 5f, 8f);
        g.FillPolygon(dark, [new PointF(6, 10), new PointF(11, 10), new PointF(8.5f, 15)]);
        using var tick = new Pen(Blue, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(tick, [new PointF(13, 8), new PointF(16, 11), new PointF(22, 3)]);
    });

    // ---- Camera ----

    /// <summary>Create Camera Tool: a camera on a flange with its blue view cone.</summary>
    public static Bitmap CameraTool => Get(nameof(CameraTool), g =>
    {
        using var dark = new SolidBrush(Dark);
        g.FillRectangle(dark, 1.5f, 1.5f, 10f, 3.5f);
        g.FillRectangle(dark, 5f, 5f, 3f, 3f);
        var tip = new PointF(6.5f, 12);
        using var cone = new SolidBrush(Color.FromArgb(70, Blue));
        g.FillPolygon(cone, [tip, new PointF(22.5f, 20), new PointF(10, 23)]);
        using var edge = new Pen(Blue, 1.3f);
        g.DrawLine(edge, tip, new PointF(22.5f, 20));
        g.DrawLine(edge, tip, new PointF(10, 23));
        Camera(g, new RectangleF(1.5f, 8f, 10f, 7f));
    });

    /// <summary>Deconstruct Image: a photo branching to its parts.</summary>
    public static Bitmap DeconstructImage => Get(nameof(DeconstructImage), g =>
    {
        Photo(g, new RectangleF(1.5f, 6f, 11f, 11f));
        using var line = new Pen(Dark, 1.3f);
        foreach (var (y, c) in new[] { (5f, Blue), (12f, Gold), (19f, Dark) })
        {
            g.DrawLine(line, 12.5f, 11.5f, 19f, y);
            Dot(g, c, new PointF(19.5f, y), 2.2f);
        }
    });

    /// <summary>Load Image: a gold folder with a photo.</summary>
    public static Bitmap LoadImage => Get(nameof(LoadImage), g =>
    {
        using var back = new SolidBrush(Color.FromArgb(185, 140, 30));
        g.FillPolygon(back, [new PointF(1.5f, 5), new PointF(8, 5), new PointF(10, 7.5f), new PointF(22.5f, 7.5f), new PointF(22.5f, 21), new PointF(1.5f, 21)]);
        Photo(g, new RectangleF(6f, 2.5f, 13f, 11f));
        using var front = new SolidBrush(Gold);
        g.FillPolygon(front, [new PointF(1.5f, 11), new PointF(22.5f, 11), new PointF(21, 21), new PointF(3, 21)]);
    });

    // ---- Vision 3D ----

    /// <summary>Estimate Depth: bands from near (dark) to far (light) along a blue arrow.</summary>
    public static Bitmap EstimateDepth => Get(nameof(EstimateDepth), g =>
    {
        int[] shades = [45, 95, 145, 195];
        for (int i = 0; i < shades.Length; i++)
        {
            using var b = new SolidBrush(Color.FromArgb(shades[i], shades[i], shades[i] + 3));
            float inset = i * 2.5f;
            g.FillRectangle(b, 2f + inset, 3f + i * 4.5f, 14f - inset, 4.5f);
        }
        Arrow(g, Blue, 2f, new PointF(20f, 3f), new PointF(20f, 21f), 3.5f);
    });

    /// <summary>Reconstruct Scene: a blue point cloud seen by two cameras.</summary>
    public static Bitmap ReconstructScene => Get(nameof(ReconstructScene), g =>
    {
        // Table points in perspective, and a block standing on it.
        for (int j = 0; j < 4; j++)
            for (int i = 0; i < 6; i++)
            {
                float y = 13.5f + j * 2.8f, spread = 0.75f + j * 0.12f;
                Dot(g, Blue, new PointF(12 + (i - 2.5f) * 3.6f * spread, y), 0.9f);
            }
        for (int j = 0; j < 3; j++)
            for (int i = 0; i < 3; i++)
                Dot(g, Gold, new PointF(9.5f + i * 2.5f, 9f + j * 2.5f), 1.1f);
        SmallCamera(g, new PointF(4, 4), -25f);
        SmallCamera(g, new PointF(20, 4), 25f);
    });

    /// <summary>Locate Objects: a gold cube on the table, found along a blue ray from above.</summary>
    public static Bitmap LocateObjects => Get(nameof(LocateObjects), g =>
    {
        using var table = new SolidBrush(Grey);
        g.FillPolygon(table, [new PointF(1, 22), new PointF(5, 17), new PointF(23, 17), new PointF(19, 22)]);
        Cube(g, 10f, 11f, 7f);
        using var ray = new Pen(Blue, 1.4f) { DashStyle = DashStyle.Dash };
        g.DrawLine(ray, 4f, 4f, 12.5f, 13f);
        SmallCamera(g, new PointF(4, 4), -40f);
    });

    /// <summary>Estimate Object Pose: a gold cube with its three axes.</summary>
    public static Bitmap ObjectPose => Get(nameof(ObjectPose), g =>
    {
        Cube(g, 5f, 10f, 10f);
        var o = new PointF(10f, 15f);
        Arrow(g, Red, 1.8f, o, new PointF(22, 18), 3f);
        Arrow(g, Color.FromArgb(40, 160, 60), 1.8f, o, new PointF(20, 5), 3f);
        Arrow(g, Blue, 1.8f, o, new PointF(10f, 1.5f), 3f);
    });

    /// <summary>Plan Grasp: two dark jaws around a gold block, a blue arrow down.</summary>
    public static Bitmap PlanGrasp => Get(nameof(PlanGrasp), g =>
    {
        using var gold = new SolidBrush(Gold);
        g.FillRectangle(gold, 8f, 14f, 8f, 8f);
        using var dark = new SolidBrush(Dark);
        g.FillRectangle(dark, 4f, 7f, 16f, 3.5f);
        g.FillRectangle(dark, 4f, 10f, 3f, 10f);
        g.FillRectangle(dark, 17f, 10f, 3f, 10f);
        Arrow(g, Blue, 2f, new PointF(12f, 0.5f), new PointF(12f, 6f), 3f);
    });

    // ---- Parts ----

    /// <summary>A line with a filled arrow head <paramref name="head"/> pen widths long and wide. Drawn by hand: Rhino for
    /// Mac has no AdjustableArrowCap.</summary>
    static void Arrow(Graphics g, Color c, float width, PointF from, PointF to, float head)
    {
        float dx = to.X - from.X, dy = to.Y - from.Y, length = MathF.Sqrt(dx * dx + dy * dy), size = head * width;
        dx /= length;
        dy /= length;
        var neck = new PointF(to.X - dx * size, to.Y - dy * size);
        using var pen = new Pen(c, width);
        g.DrawLine(pen, from, new PointF(neck.X + dx * width * 0.5f, neck.Y + dy * width * 0.5f));
        using var fill = new SolidBrush(c);
        g.FillPolygon(fill, [to, new PointF(neck.X - dy * size / 2, neck.Y + dx * size / 2), new PointF(neck.X + dy * size / 2, neck.Y - dx * size / 2)]);
    }

    static void Dot(Graphics g, Color c, PointF p, float r)
    {
        using var b = new SolidBrush(c);
        g.FillEllipse(b, p.X - r, p.Y - r, 2 * r, 2 * r);
    }

    static void Cube(Graphics g, float x, float y, float s)
    {
        float d = s * 0.4f;
        using var front = new SolidBrush(Gold);
        using var top = new SolidBrush(Color.FromArgb(240, 205, 100));
        using var side = new SolidBrush(Color.FromArgb(175, 130, 25));
        g.FillRectangle(front, x, y, s, s);
        g.FillPolygon(top, [new PointF(x, y), new PointF(x + d, y - d), new PointF(x + s + d, y - d), new PointF(x + s, y)]);
        g.FillPolygon(side, [new PointF(x + s, y), new PointF(x + s + d, y - d), new PointF(x + s + d, y + s - d), new PointF(x + s, y + s)]);
    }

    static void Board(Graphics g, RectangleF r, int nx, int ny)
    {
        using var white = new SolidBrush(Color.White);
        using var dark = new SolidBrush(Dark);
        g.FillRectangle(white, r);
        float w = r.Width / nx, h = r.Height / ny;
        for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
                if ((i + j) % 2 == 0) g.FillRectangle(dark, r.X + i * w, r.Y + j * h, w, h);
        using var pen = new Pen(Dark, 1f);
        g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
    }

    static void Camera(Graphics g, RectangleF r)
    {
        using var dark = new SolidBrush(Dark);
        g.FillRectangle(dark, r.X + r.Width * 0.2f, r.Y - 2f, r.Width * 0.3f, 2.5f);
        g.FillRectangle(dark, r);
        float lens = Math.Min(r.Width, r.Height) * 0.66f;
        var c = new PointF(r.X + r.Width / 2, r.Y + r.Height / 2);
        Dot(g, Light, c, lens / 2 + 0.6f);
        Dot(g, Blue, c, lens / 2 - 0.5f);
    }

    static void SmallCamera(Graphics g, PointF p, float angle)
    {
        var state = g.Save();
        g.TranslateTransform(p.X, p.Y);
        g.RotateTransform(angle);
        using var dark = new SolidBrush(Dark);
        g.FillRectangle(dark, -3.5f, -2.5f, 7f, 5f);
        g.FillPolygon(dark, [new PointF(-1.5f, 2.5f), new PointF(1.5f, 2.5f), new PointF(2.2f, 4.2f), new PointF(-2.2f, 4.2f)]);
        g.Restore(state);
    }

    static void Photo(Graphics g, RectangleF r)
    {
        using var white = new SolidBrush(Color.White);
        g.FillRectangle(white, r);
        using var blue = new SolidBrush(Blue);
        g.FillPolygon(blue, [new PointF(r.Left + 1, r.Bottom - 1), new PointF(r.Left + r.Width * 0.4f, r.Top + r.Height * 0.4f),
            new PointF(r.Left + r.Width * 0.62f, r.Top + r.Height * 0.65f), new PointF(r.Left + r.Width * 0.78f, r.Top + r.Height * 0.5f), new PointF(r.Right - 1, r.Bottom - 1)]);
        Dot(g, Gold, new PointF(r.Right - r.Width * 0.25f, r.Top + r.Height * 0.25f), r.Width * 0.1f);
        using var pen = new Pen(Dark, 1.2f);
        g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
    }

    static Bitmap Get(string name, Action<Graphics> paint)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(name, out var b)) return b;
            b = new Bitmap(24, 24);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                paint(g);
            }
            Cache[name] = b;
            return b;
        }
    }

    /// <summary>All icons in ribbon order, for the icon sheet in the docs.</summary>
    internal static IEnumerable<(string Name, Bitmap Icon)> All() =>
    [
        (nameof(CameraTool), CameraTool), (nameof(DeconstructImage), DeconstructImage), (nameof(LoadImage), LoadImage), (nameof(CaptureViews), CaptureViews),
        (nameof(CalibrationPoses), CalibrationPoses), (nameof(CalibrateCamera), CalibrateCamera), (nameof(MeasureWorkSurface), MeasureWorkSurface), (nameof(CheckCalibration), CheckCalibration),
        (nameof(DetectObjects), DetectObjects), (nameof(HumanPose), HumanPose), (nameof(DeconstructDetection), DeconstructDetection),
        (nameof(EstimateDepth), EstimateDepth), (nameof(ReconstructScene), ReconstructScene), (nameof(LocateObjects), LocateObjects), (nameof(ObjectPose), ObjectPose), (nameof(PlanGrasp), PlanGrasp),
    ];
}
