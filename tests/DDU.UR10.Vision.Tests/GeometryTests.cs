using DDU.UR10.Core.Kinematics;
using DDU.UR10.TestKit;
using DDU.UR10.Vision.Calibration;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Tests;

public static class GeometryTests
{
    // Ginger at the look pose (poses.json "start", 2026-12-11): TCP 304 mm above the base, gripper straight down.
    internal static Pose GingerLookTcp => new(
        -0.9979195003890162, 0.06447220886198658, -7.090693696986094e-05,
        0.0644722158502269, 0.9979194973324436, -0.00010112924831853463,
        6.423938887869862e-05, -0.0001054903763023481, -0.9999999923725411,
        -0.06094624186826477, -0.7632668495035942, 0.3043911183113847);

    // Ginger's camera in the TCP frame (solve_views.py), metres.
    internal static Pose GingerCameraInTcp
    {
        get
        {
            var r0 = new Pose(0, -1, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0);
            var rv = Pose.FromUrPose([0, 0, 0, 0.07190686119834246, 0.20370741397226075, -0.030697574971369553]);
            return (r0 * rv).WithOrigin(new V3(46.83448213220594, -86.97998050210653, -25.82494865578683) / 1000);
        }
    }

    [Test]
    public static void DistortionRoundTrips()
    {
        var info = new CameraInfo(540, 960, 685, 690, 266, 483, K1: -0.1, K2: 0.05, P1: 0.001, P2: -0.002, K3: 0.01);
        foreach (var (u, v) in new[] { (10.0, 20.0), (270.0, 480.0), (530.0, 950.0), (100.0, 900.0) })
        {
            var (x, y) = info.Undistort(u, v);
            var (u2, v2) = info.Distort(x, y);
            Assert.Near(u, u2, 1e-6, "u");
            Assert.Near(v, v2, 1e-6, "v");
        }
    }

    [Test]
    public static void ScalingKeepsRays()
    {
        var small = CameraInfo.GingerPhone;
        var big = small.ScaledTo(900, 1600);
        var a = small.Ray(100, 200);
        var b = big.Ray((100 + 0.5) * 900 / 540.0 - 0.5, (200 + 0.5) * 1600 / 960.0 - 0.5);
        Assert.Near(0, (a - b).Length, 1e-9, "same ray");
        Assert.Throws<ArgumentException>(() => small.ScaledTo(960, 540), "other aspect");
        Assert.Equal(small, CameraInfo.FromText(small.ToText()), "text round trip");
    }

    [Test]
    public static void RayMeetsPlane()
    {
        var plane = Pose.Translation(0, 0, -0.2);
        var p = Planes.Intersect(new Ray3(new V3(0.1, 0.2, 0.3), new V3(0, 0, -1)), plane);
        Assert.True(p is not null, "hit");
        Assert.Near(-0.2, p!.Value.Z, 1e-12, "z");
        Assert.True(Planes.Intersect(new Ray3(new V3(0, 0, 0.3), new V3(0, 0, 1)), plane) is null, "behind");
    }

    [Test]
    public static void TriangulatesTwoRays()
    {
        var target = new V3(0.1, -0.7, -0.19);
        var a = new V3(0, -0.75, 0.1);
        var b = new V3(0.05, -0.7, 0.12);
        var p = Triangulation.Closest([new Ray3(a, (target - a).Unit()), new Ray3(b, (target - b).Unit())], out double spread);
        Assert.Near(0, (p!.Value - target).Length, 1e-9, "point");
        Assert.Near(0, spread, 1e-9, "spread");
    }

    [Test]
    public static void FitsPlaneAndRejectsOutliers()
    {
        var rng = new Random(3);
        var pts = new List<V3>();
        for (int i = 0; i < 200; i++)
        {
            double x = rng.NextDouble() - 0.5, y = rng.NextDouble() - 0.5;
            pts.Add(new V3(x, y, 0.02 * x - 0.01 * y - 0.2 + (rng.NextDouble() - 0.5) * 1e-4));
        }
        for (int i = 0; i < 40; i++) pts.Add(new V3(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, 0.1 * rng.NextDouble()));
        var plane = Planes.FitRobust(pts, 0.001, out double rms, out int inliers);
        var n = plane.AxisZ();
        Assert.True(n.Z > 0.99, "normal up");
        Assert.Near(0.02 / Math.Sqrt(1 + 0.0004 + 0.0001), -n.X, 1e-3, "slope x");
        Assert.True(inliers >= 200 && inliers < 210, $"inliers {inliers}");
        Assert.True(rms < 1e-4, $"rms {rms}");
        var three = Planes.FromThreePoints(new V3(0, 0, 0), new V3(1, 0, 0), new V3(0, -1, 0));
        Assert.Near(1, three.AxisZ().Z, 1e-12, "three points: normal turned up");
    }

    [Test]
    public static void MinAreaRectOfTurnedBox()
    {
        var box = new Box2D(100, 50, 40, 10, 0.3);
        var r = Shapes.MinAreaRect(box.Corners());
        Assert.Near(40, r.Width, 1e-9, "width");
        Assert.Near(10, r.Height, 1e-9, "height");
        Assert.Near(0.3, r.Angle, 1e-9, "angle");
        Assert.Near(100, r.Cx, 1e-9, "cx");
    }

    static Mask2D Disc(int cx, int cy, int r)
    {
        int w = 2 * r + 1;
        var data = new byte[w * w];
        for (int y = 0; y < w; y++)
            for (int x = 0; x < w; x++)
                if ((x - r) * (x - r) + (y - r) * (y - r) <= r * r) data[y * w + x] = 1;
        return new Mask2D(cx - r, cy - r, w, w, data);
    }

    [Test]
    public static void MaskOutlineAndMap()
    {
        var m = Disc(50, 60, 20);
        var outline = m.Outline(1000);
        Assert.True(outline.Count > 60, $"outline points {outline.Count}");
        Assert.True(outline.All(p => Math.Abs(Math.Sqrt((p.X - 50) * (p.X - 50) + (p.Y - 60) * (p.Y - 60)) - 20) < 1.5), "on the circle");
        // A 10x10 probability map over a 100x100 image, one hot cell at (3, 4).
        var map = new float[100];
        map[4 * 10 + 3] = 1;
        var fm = Mask2D.FromMap(map, 10, 10, 100, 100, 0.5f);
        Assert.True(fm is not null && fm[35, 45] && !fm[10, 10], "map mask");
    }

    internal static CameraImage GingerImage(Pose? tcp = null)
    {
        var flange = (tcp ?? GingerLookTcp) * Pose.Translation(0, 0, -0.1875);
        var frame = new CameraFrame
        {
            Seq = 1, Jpeg = Array.Empty<byte>(), Width = 540, Height = 960, Arrived = 0, LagMs = 0, Sharpness = 0, HiRequest = 0, Device = "test",
        };
        var handEye = Pose.Translation(0, 0, 0.1875) * GingerCameraInTcp;
        return new CameraImage { Frame = frame, Flange = flange, Camera = flange * handEye, Info = CameraInfo.GingerPhone };
    }

    static Detection2D Project(CameraImage image, IEnumerable<V3> corners, string name = "block")
    {
        var px = corners.Select(c => image.Project(c)!.Value).Select(p => (p.U, p.V)).ToList();
        var box = Shapes.MinAreaRect(px);
        // a polygon mask
        var (x0, y0, x1, y1) = box.Bounds();
        int ix0 = (int)Math.Floor(x0), iy0 = (int)Math.Floor(y0), w = (int)Math.Ceiling(x1) - ix0 + 1, h = (int)Math.Ceiling(y1) - iy0 + 1;
        var data = new byte[w * h];
        var hull = Shapes.ConvexHull(px);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (Inside(hull, x + ix0, y + iy0)) data[y * w + x] = 1;
        return new Detection2D { Class = name, Score = 0.9, Box = box, Mask = new Mask2D(ix0, iy0, w, h, data), Image = image };
    }

    static bool Inside(List<(double X, double Y)> hull, double x, double y)
    {
        for (int i = 0; i < hull.Count; i++)
        {
            var a = hull[i]; var b = hull[(i + 1) % hull.Count];
            if ((b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X) < 0) return false;
        }
        return true;
    }

    static V3[] Footprint(V3 centre, double length, double width, double angle)
    {
        var x = new V3(Math.Cos(angle), Math.Sin(angle), 0) * (length / 2);
        var y = new V3(-Math.Sin(angle), Math.Cos(angle), 0) * (width / 2);
        return [centre - x - y, centre + x - y, centre + x + y, centre - x + y];
    }

    [Test]
    public static void LocatesBlockOnTable()
    {
        var image = GingerImage();
        double table = -0.2355;
        var plane = Pose.Translation(0, 0, table);
        var centre = new V3(-0.05, -0.77, table);
        var d = Project(image, Footprint(centre, 0.08, 0.04, 0.4));
        var r = Locator.Locate([d], plane);
        Assert.Equal(DepthMethod.Plane, r.Method, "method");
        Assert.Equal(1, r.Detections.Count, "count");
        var o = r.Detections[0];
        Assert.Near(0, (o.Pose.Origin() - centre).Length, 0.0015, "position (pixel rounding of the mask)");
        Assert.Near(0.08, o.Size.X, 0.003, "length");
        Assert.Near(0.04, o.Size.Y, 0.003, "width");
        double turn = Math.Atan2(o.Pose.AxisX().Y, o.Pose.AxisX().X);
        Assert.Near(0.4, turn, 0.03, "turn");
    }

    [Test]
    public static void LocatesRaisedTopFace()
    {
        var image = GingerImage();
        double table = -0.2355, h = 0.05;
        var top = new V3(-0.05, -0.77, table + h);
        var d = Project(image, Footprint(top, 0.06, 0.06, 0));
        var r = Locator.Locate([d], Pose.Translation(0, 0, table), h);
        Assert.Near(0, (r.Detections[0].Pose.Origin() - (top - new V3(0, 0, h / 2))).Length, 0.0015, "centre of the box");
        Assert.Near(h, r.Detections[0].Size.Z, 1e-9, "height");
    }

    [Test]
    public static void TriangulatesFromTwoArmPoses()
    {
        var a = GingerImage();
        var tcpB = GingerLookTcp.WithOrigin(GingerLookTcp.Origin() + new V3(0.04, 0, 0.05));
        var b = GingerImage(tcpB);
        var point = new V3(-0.04, -0.76, -0.19);
        var da = Project(a, Footprint(point, 0.02, 0.02, 0));
        var db = Project(b, Footprint(point, 0.02, 0.02, 0));
        var r = Locator.Locate([da, db], null);
        Assert.Equal(DepthMethod.MultiView, r.Method, "method");
        Assert.Near(0, (r.Detections[0].Pose.Origin() - point).Length, 0.002, "point");
        var none = Locator.Locate([da], null);
        Assert.True(none.Method is null && none.Status.Contains("No depth"), "one image, no plane: refused");
    }

    [Test]
    public static void CalibrationPosesKeepTheTip()
    {
        var poses = CalibrationPoses.Create(GingerLookTcp, 0.02, 8 * Math.PI / 180, 12 * Math.PI / 180, 0.05);
        Assert.Equal(15, poses.Count, "views");
        var tip = GingerLookTcp.Origin();
        Assert.Near(0, (poses[6].Pose.Origin() - tip).Length, 1e-12, "tilt about the tip");
        Assert.Near(8 * Math.PI / 180, poses[6].Pose.AngleTo(GingerLookTcp), 1e-9, "tilt angle");
        Assert.Near(0.05, poses[13].Pose.Z - tip.Z, 1e-12, "up");
        Assert.True(poses.All(p => p.Pose.Z >= tip.Z - 1e-12), "never lower");
    }

    [Test]
    public static void GraspFollowsTheObject()
    {
        var obj = PoseMath.Rotation(V3.UnitZ, 0.3).WithOrigin(new V3(0.1, -0.7, -0.2));
        var tcp = GingerLookTcp.WithOrigin(new V3(0.11, -0.69, -0.19));
        var inObject = GraspPlanner.Teach(obj, tcp);
        var moved = PoseMath.Rotation(V3.UnitZ, 0.5).WithOrigin(new V3(0.0, -0.8, -0.2));
        var (pre, grasp, back) = GraspPlanner.Plan(moved, inObject, 0.06, 0.08);
        Assert.Near(0, (moved.ApplyBack(grasp.Origin()) - obj.ApplyBack(tcp.Origin())).Length, 1e-12, "same place on the object");
        Assert.Near(0.06, pre.Z - grasp.Z, 1e-6, "pre-grasp above (tool Z points down)");
        Assert.Near(0.08, back.Z - grasp.Z, 1e-6, "retreat above");
    }

    [Test]
    public static void SolverRecoversGingerCalibration()
    {
        // Synthetic: points on a table with a block, seen from the 15 calibration poses, 0.3 px noise.
        var truthHandEye = Pose.Translation(0, 0, 0.1875) * GingerCameraInTcp;
        var info = CameraInfo.GingerPhone;
        var tcps = CalibrationPoses.Create(GingerLookTcp, 0.02, 8 * Math.PI / 180, 12 * Math.PI / 180, 0.05)
            .Where(p => p.Name != "end").Select(p => p.Pose).ToList();
        var flanges = tcps.Select(t => t * Pose.Translation(0, 0, -0.1875)).ToList();
        var rng = new Random(7);
        var pts = new List<V3>();
        for (int i = 0; i < 400; i++)
        {
            double x = -0.06 + (rng.NextDouble() - 0.5) * 0.22, y = -0.77 + (rng.NextDouble() - 0.5) * 0.36;
            double z = Math.Abs(x + 0.05) < 0.03 && Math.Abs(y + 0.77) < 0.03 ? -0.2355 + 0.05 : -0.2355;
            pts.Add(new V3(x, y, z));
        }
        double Noise() => (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 0.3;
        var tracks = new List<(double X, double Y)?[]>();
        foreach (var p in pts)
        {
            var row = new (double X, double Y)?[flanges.Count];
            for (int v = 0; v < flanges.Count; v++)
            {
                var cam = flanges[v] * truthHandEye;
                var q = info.Project(cam.ApplyBack(p));
                if (q is { } uv && uv.U > 0 && uv.V > 0 && uv.U < 539 && uv.V < 959) row[v] = (uv.U + Noise(), uv.V + Noise());
            }
            tracks.Add(row);
        }
        // a few gross outliers
        for (int i = 0; i < 10; i++) if (tracks[i][3] is { } o) tracks[i][3] = (o.X + 40, o.Y - 25);
        var result = ViewSolver.Solve(tracks, flanges, 540, 960);
        Assert.Near(info.Fx, result.Info.Fx, 3, "focal length");
        Assert.Near(info.Cx, result.Info.Cx, 3, "cx");
        Assert.Near(info.Cy, result.Info.Cy, 3, "cy");
        Assert.Near(0, (result.HandEye.Origin() - truthHandEye.Origin()).Length, 0.002, "camera position (m)");
        Assert.Near(0, result.HandEye.AngleTo(truthHandEye), 0.2 * Math.PI / 180, "camera turn");
        Assert.True(result.MedianPx < 0.5, $"error {result.MedianPx}");
    }
    [Test]
    public static void HomographyRejectsOutliers()
    {
        double[] h = [1.05, 0.08, 12, -0.06, 0.97, -20, 0.0001, -0.00005, 1];
        var rng = new Random(3);
        var a = new List<(double X, double Y)>();
        var b = new List<(double X, double Y)>();
        for (int i = 0; i < 300; i++)
        {
            double x = rng.NextDouble() * 540, y = rng.NextDouble() * 960;
            double w = h[6] * x + h[7] * y + h[8];
            double u = (h[0] * x + h[1] * y + h[2]) / w, v = (h[3] * x + h[4] * y + h[5]) / w;
            bool outlier = i % 4 == 0;
            a.Add((x, y));
            b.Add(outlier ? (rng.NextDouble() * 540, rng.NextDouble() * 960) : (u + rng.NextDouble() - 0.5, v + rng.NextDouble() - 0.5));
        }
        var inl = Homography.Inliers(a, b, 5);
        int good = Enumerable.Range(0, 300).Count(i => inl[i] && i % 4 != 0);
        int bad = Enumerable.Range(0, 300).Count(i => inl[i] && i % 4 == 0);
        Assert.True(good >= 220, $"inliers kept: {good} of 225");
        Assert.True(bad <= 2, $"outliers kept: {bad}");
        var tracks = TrackBuilder.Build(a, [Enumerable.Range(0, 300).Select(i => (i, b[i].X, b[i].Y)).ToList()], 5, 2);
        Assert.Equal(good + bad, tracks.Count, "tracks");
    }
}
