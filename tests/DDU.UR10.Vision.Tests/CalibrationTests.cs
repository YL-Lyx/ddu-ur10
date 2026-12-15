using System.Drawing;
using System.Drawing.Imaging;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.TestKit;
using DDU.UR10.Vision.Calibration;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Tests;

/// <summary>Board calibration and work-surface measurement on rendered pictures with a known camera, hand-eye and
/// table (Ginger's real camera model and look pose).</summary>
public static class CalibrationTests
{
    // Ginger's camera in the flange frame: TCP 187.5 mm along the flange Z, then the camera in the TCP frame.
    static Pose HandEye => Pose.Translation(0, 0, 0.1875) * GeometryTests.GingerCameraInTcp;

    static Pose TcpToFlange => Pose.Translation(0, 0, -0.1875);

    const double Table = -0.2355;   // the table top in the base frame, as on Ginger's stand

    [Test]
    public static void BoardCornersAreWhereOpenCvPutsThem()
    {
        if (!OpenCvHost.Available) { Console.WriteLine("    skipped: " + OpenCvHost.Status); return; }
        const int ps = 120, margin = 60;   // pixels per square, white margin
        int w = CharucoTarget.SquaresX * ps, h = CharucoTarget.SquaresY * ps;
        var board = OpenCvHost.BoardImage(CharucoTarget.SquaresX, CharucoTarget.SquaresY, 1, (float)CharucoTarget.MarkerRatio, CharucoTarget.Dictionary, w, h);
        Assert.True(board.All(v => v == 0 || v == 255), "the board image is pure black and white");
        var grey = new byte[(w + 2 * margin) * (h + 2 * margin)];
        Array.Fill(grey, (byte)255);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) grey[(y + margin) * (w + 2 * margin) + x + margin] = board[y * w + x];
        var png = Png(grey, w + 2 * margin, h + 2 * margin);
        var (px, ids) = CharucoTarget.Detect(png, 1.0);
        Assert.Equal(CharucoTarget.CornerCount, ids.Length, "all corners");
        double worst = 0;
        for (int i = 0; i < ids.Length; i++)
        {
            var c = CharucoTarget.Corner(ids[i], ps);
            // A corner between pixels: OpenCV puts pixel centres at whole numbers.
            worst = Math.Max(worst, Math.Abs(px[2 * i] - (c.X + margin - 0.5)) + Math.Abs(px[2 * i + 1] - (c.Y + margin - 0.5)));
        }
        Console.WriteLine($"    {ids.Length} corners, worst {worst:0.000} px from the formula");
        Assert.True(worst < 0.5, "corner ids and board frame match OpenCV");
        var (cells, cw, ch) = CharucoTarget.Cells();
        Assert.Equal(CharucoTarget.SquaresX * 20 * CharucoTarget.SquaresY * 20, cells.Length, "cells");
        var pdf = CharucoTarget.Pdf();
        Assert.True(System.Text.Encoding.ASCII.GetString(pdf, 0, 8).StartsWith("%PDF-1.4") && System.Text.Encoding.ASCII.GetString(pdf).Contains("%%EOF"), "board PDF");
        var tags = CharucoTarget.TagsPdf(24, 0.04);
        Assert.True(System.Text.Encoding.ASCII.GetString(tags).Contains("/Count 2"), "24 tags of 40 mm on two A4 pages");
        Console.WriteLine($"    board PDF {pdf.Length / 1024} kB, tags PDF {tags.Length / 1024} kB");
    }

    [Test]
    public static void CalibrationPosesLookAround()
    {
        var look = GeometryTests.GingerLookTcp;
        var poses = CalibrationPoses.Create(look, 40, 20 * Math.PI / 180, 0.06, 0.08);
        Assert.Equal(40, poses.Count, "views");
        Assert.Near(0, poses[0].DistanceTo(look) + poses[0].AngleTo(look), 1e-12, "the look pose first");
        Assert.True(poses.All(p => p.Z >= look.Z - 1e-12), "never lower than the look pose");
        Assert.True(poses.All(p => p.Z <= look.Z + 0.08 + 1e-12), "at most Rise higher");
        double maxTurn = poses.Max(p => p.AngleTo(look)) * 180 / Math.PI;
        Assert.True(maxTurn > 20 && maxTurn < 40, $"turned up to {maxTurn:0} degrees");
        // The line of sight comes back towards the board: tilt and shift work against each other.
        double far = poses.Max(p => (Planes.Intersect(new Ray3(p.Origin(), p.AxisZ()), Pose.Translation(0, 0, Table))!.Value
            - Planes.Intersect(new Ray3(look.Origin(), look.AxisZ()), Pose.Translation(0, 0, Table))!.Value).Length);
        Console.WriteLine($"    turned up to {maxTurn:0.0} deg; TCP line of sight stays within {far * 1000:0} mm of the look point on the table");
        Assert.True(far < 0.25, "line of sight stays on the board area");
    }

    [Test]
    public static void CalibratesFromRenderedBoard()
    {
        if (!OpenCvHost.Available) { Console.WriteLine("    skipped: " + OpenCvHost.Status); return; }
        var info = CameraInfo.GingerPhone.ScaledTo(900, 1600);
        double square = 0.035;
        var look = GeometryTests.GingerLookTcp;
        var lookCam = look * TcpToFlange * HandEye;
        var centre = Planes.Intersect(new Ray3(lookCam.Origin(), lookCam.AxisZ()), Pose.Translation(0, 0, Table))!.Value;
        // Board lying on the table, printed X along the base X, Z into the table, centred under the camera; turned 15 degrees.
        var flat = PoseMath.FromAxes(V3.Zero, new V3(Math.Cos(0.26), Math.Sin(0.26), 0), new V3(Math.Sin(0.26), -Math.Cos(0.26), 0));
        var board = flat.WithOrigin(centre - flat.Rotate(new V3(3.5 * square, 2.5 * square, 0)));
        var texture = BoardTexture(100);
        var flanges = CalibrationPoses.Create(look, 30, 20 * Math.PI / 180, 0.06, 0.08).Select(p => p * TcpToFlange).ToList();
        var dirs = Directions(info);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var images = flanges.Select((f, k) => Posed(Render(info, dirs, f * HandEye, (o, d) => ShadeBoard(o, d, board, square, texture)), info, f, k)).ToList();
        long render = sw.ElapsedMilliseconds;
        var r = BoardCalibrator.Solve(images, square);
        Console.WriteLine($"    rendered {images.Count} views in {render} ms, solved in {sw.ElapsedMilliseconds - render} ms");
        Console.WriteLine("    " + r.Status);
        foreach (var w in r.Warnings) Console.WriteLine("    warning: " + w);
        var c = r.Calibration;
        Assert.True(c is not null && c.HandEye is not null, "a calibration with a hand-eye");
        double dPos = (c!.HandEye!.Value.Origin() - HandEye.Origin()).Length * 1000, dAng = c.HandEye.Value.AngleTo(HandEye) * 180 / Math.PI;
        double dBoard = (c.Board!.Value.Origin() - board.Origin()).Length * 1000;
        Console.WriteLine($"    f {c.Info.Fx:0.0} ({info.Fx:0.0}), centre ({c.Info.Cx:0.0}, {c.Info.Cy:0.0}) ({info.Cx:0.0}, {info.Cy:0.0}); " +
            $"hand-eye off by {dPos:0.00} mm, {dAng:0.000} deg; board off by {dBoard:0.00} mm");
        Assert.Near(info.Fx, c.Info.Fx, info.Fx * 0.005, "focal length within 0.5 %");
        Assert.True(dPos < 1.0, "hand-eye position within 1 mm");
        Assert.True(dAng < 0.1, "hand-eye turn within 0.1 degree");
        Assert.True(dBoard < 1.0, "board within 1 mm");
        Assert.True(c.HeldOutM < 0.002 && c.HeldOutPx < 1.0, "held-out views predicted");
        var back = CameraCalibration.FromText(c.ToText());
        Assert.True(back is not null && back.HandEye!.Value.DistanceTo(c.HandEye.Value) < 1e-12 && back.Info.Fx == c.Info.Fx, "stored as text and read back");
    }

    [Test]
    public static void MeasuresUnevenTable()
    {
        if (!OpenCvHost.Available) { Console.WriteLine("    skipped: " + OpenCvHost.Status); return; }
        var info = CameraInfo.GingerPhone;
        double size = 0.04;
        var look = GeometryTests.GingerLookTcp;
        var lookCam = look * TcpToFlange * HandEye;
        var centre = Planes.Intersect(new Ray3(lookCam.Origin(), lookCam.AxisZ()), Pose.Translation(0, 0, Table))!.Value;
        // 5 x 5 tags, 90 mm apart; the table tilts 0.3 degrees and each tag sits up to 0.8 mm higher or lower.
        var rnd = new Random(3);
        var truth = new List<(int Id, Pose Pose)>();
        for (int i = 0; i < 25; i++)
        {
            double x = (i % 5 - 2) * 0.09, y = (i / 5 - 2) * 0.09;
            double z = Table + x * Math.Tan(0.3 * Math.PI / 180) + (rnd.NextDouble() - 0.5) * 0.0016;
            double yaw = rnd.NextDouble() * 2 * Math.PI;
            var rot = PoseMath.FromAxes(V3.Zero, new V3(Math.Cos(yaw), Math.Sin(yaw), 0), new V3(-Math.Sin(yaw), Math.Cos(yaw), 0));   // Z up
            truth.Add((i, rot.WithOrigin(new V3(centre.X + x, centre.Y + y, z))));
        }
        var textures = truth.ToDictionary(t => t.Id, t => OpenCvHost.MarkerImage(OpenCvHost.AprilTag36h11, t.Id, 80));
        var dirs = Directions(info);
        var cams = new List<Pose> { lookCam };
        // Then straight down onto each tag from 300 mm, as the Targets of Measure Work Surface.
        foreach (var (_, p) in truth) cams.Add(LookDown(p.Origin() + new V3(0, 0, 0.3), lookCam.AxisX()));
        var images = cams.Select((c, k) => new CameraImage
        {
            Frame = Frame(Render(info, dirs, c, (o, d) => ShadeTags(o, d, truth, size, textures)), info, k),
            Camera = c, Info = info, Still = true,
        }).ToList();
        var overview = SurfaceMapper.Measure(images.Take(1).ToList(), size);
        Console.WriteLine("    overview only: " + overview.Status);
        var r = SurfaceMapper.Measure(images, size);
        Console.WriteLine("    " + r.Status);
        Assert.True(r.Surface is not null, "a surface");
        var s = r.Surface!;
        Assert.Equal(25, s.Tags.Count, "all tags");
        double worstZ = 0, worstXy = 0, worstMesh = 0;
        foreach (var t in s.Tags)
        {
            var p = truth[t.Id].Pose.Origin();
            worstZ = Math.Max(worstZ, Math.Abs(t.Pose.Z - p.Z));
            worstXy = Math.Max(worstXy, Math.Sqrt((t.Pose.X - p.X) * (t.Pose.X - p.X) + (t.Pose.Y - p.Y) * (t.Pose.Y - p.Y)));
            worstMesh = Math.Max(worstMesh, Math.Abs(s.HeightAt(p.X, p.Y) - p.Z));
        }
        Console.WriteLine($"    worst tag height {worstZ * 1000:0.000} mm, sideways {worstXy * 1000:0.000} mm, mesh at the tags {worstMesh * 1000:0.000} mm");
        Assert.True(worstZ < 0.4e-3, "tag heights within 0.4 mm");
        Assert.True(worstXy < 0.5e-3, "tag positions within 0.5 mm");
        Assert.True(worstMesh < 0.4e-3, "surface height at the tags within 0.4 mm");
        Assert.True(s.Plane.AxisZ().Z > 0.999, "plane Z up");
        Assert.Near(0.3, Math.Acos(s.Plane.AxisZ().Z) * 180 / Math.PI, 0.1, "tilt found");
        var back = WorkSurface.FromText(s.ToText());
        Assert.True(back is not null && back.Tags.Count == 25 && Math.Abs(back.HeightAt(centre.X, centre.Y) - s.HeightAt(centre.X, centre.Y)) < 1e-12, "stored as text and read back");
    }

    // ------------------------------------------------------------------ rendering

    /// <summary>A camera looking straight down, its X along the horizontal part of <paramref name="xHint"/>.</summary>
    static Pose LookDown(V3 at, V3 xHint)
    {
        var x = new V3(xHint.X, xHint.Y, 0).Unit();
        return PoseMath.FromAxes(at, x, new V3(0, 0, -1).Cross(x));
    }

    static byte[] BoardTexture(int perSquare) =>
        OpenCvHost.BoardImage(CharucoTarget.SquaresX, CharucoTarget.SquaresY, 1, (float)CharucoTarget.MarkerRatio, CharucoTarget.Dictionary,
            CharucoTarget.SquaresX * perSquare, CharucoTarget.SquaresY * perSquare);

    static double ShadeBoard(V3 o, V3 d, Pose board, double square, byte[] tex)
    {
        int tw = CharucoTarget.SquaresX * 100, th = CharucoTarget.SquaresY * 100;
        if (Planes.Intersect(new Ray3(o, d), board) is not V3 hit) return 120;
        var b = board.ApplyBack(hit);
        double x = b.X / square * 100 - 0.5, y = b.Y / square * 100 - 0.5;
        if (x < -60 || y < -60 || x > tw + 60 || y > th + 60) return 120;      // table
        if (x < 0 || y < 0 || x > tw - 1 || y > th - 1) return 245;            // white paper margin
        return Bilinear(tex, tw, th, x, y) * 0.9 + 20;
    }

    static double ShadeTags(V3 o, V3 d, List<(int Id, Pose Pose)> tags, double size, Dictionary<int, byte[]> tex)
    {
        foreach (var (id, pose) in tags)
        {
            if (Planes.Intersect(new Ray3(o, d), pose) is not V3 hit) continue;
            var l = pose.ApplyBack(hit);
            double half = size / 2, white = half + size / 8 + 0.004;
            if (Math.Abs(l.X) > white || Math.Abs(l.Y) > white) continue;
            if (Math.Abs(l.X) > half || Math.Abs(l.Y) > half) return 240;
            double x = (l.X + half) / size * 80 - 0.5, y = (half - l.Y) / size * 80 - 0.5;   // Y up as printed
            return Bilinear(tex[id], 80, 80, Math.Clamp(x, 0, 79), Math.Clamp(y, 0, 79)) * 0.88 + 22;
        }
        return 140;
    }

    static double Bilinear(byte[] t, int w, int h, double x, double y)
    {
        int x0 = Math.Clamp((int)Math.Floor(x), 0, w - 2), y0 = Math.Clamp((int)Math.Floor(y), 0, h - 2);
        double fx = Math.Clamp(x - x0, 0, 1), fy = Math.Clamp(y - y0, 0, 1);
        double a = t[y0 * w + x0] * (1 - fx) + t[y0 * w + x0 + 1] * fx, b = t[(y0 + 1) * w + x0] * (1 - fx) + t[(y0 + 1) * w + x0 + 1] * fx;
        return a * (1 - fy) + b * fy;
    }

    /// <summary>The line of sight of every pixel in the camera frame (with the lens distortion), computed once.</summary>
    static V3[] Directions(CameraInfo info)
    {
        var dirs = new V3[info.Width * info.Height];
        Parallel.For(0, info.Height, v => { for (int u = 0; u < info.Width; u++) dirs[v * info.Width + u] = info.Ray(u, v); });
        return dirs;
    }

    static byte[] Render(CameraInfo info, V3[] dirs, Pose cam, Func<V3, V3, double> shade)
    {
        var grey = new byte[info.Width * info.Height];
        var o = cam.Origin();
        Parallel.For(0, info.Height, v =>
        {
            for (int u = 0; u < info.Width; u++)
                grey[v * info.Width + u] = (byte)Math.Clamp(Math.Round(shade(o, cam.Rotate(dirs[v * info.Width + u]))), 0, 255);
        });
        return Jpeg(grey, info.Width, info.Height);
    }

    static CameraImage Posed(byte[] jpeg, CameraInfo info, Pose flange, int k) => new()
    {
        Frame = Frame(jpeg, info, k), Flange = flange, Camera = flange * HandEye, Still = true,
    };

    static CameraFrame Frame(byte[] jpeg, CameraInfo info, int k) => new()
    {
        Seq = k + 1, Jpeg = jpeg, Width = info.Width, Height = info.Height, Arrived = 1_000_000 + k * 10_000_000L, LagMs = 0,
        Sharpness = 100, HiRequest = 1, Device = "rendered",
    };

    static Bitmap Grey(byte[] grey, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        var row = new byte[data.Stride];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++) row[3 * x] = row[3 * x + 1] = row[3 * x + 2] = grey[y * w + x];
            System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, data.Stride);
        }
        bmp.UnlockBits(data);
        return bmp;
    }

    static byte[] Jpeg(byte[] grey, int w, int h)
    {
        using var bmp = Grey(grey, w, h);
        using var ms = new MemoryStream();
        var enc = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
        bmp.Save(ms, enc, p);
        return ms.ToArray();
    }

    static byte[] Png(byte[] grey, int w, int h)
    {
        using var bmp = Grey(grey, w, h);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }
}
