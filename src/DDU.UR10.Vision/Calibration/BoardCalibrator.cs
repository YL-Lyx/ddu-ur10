using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Calibration;

/// <summary>One picture of the board: the corners found and, after the fit, where the calibration puts them.</summary>
public sealed class BoardView
{
    public required CameraImage Image { get; init; }

    /// <summary>Corner pixels found (x, y interleaved), in the calibration's picture size.</summary>
    public required float[] Pixels { get; init; }

    public required int[] Ids { get; init; }

    /// <summary>True when the picture has a flange pose and the arm stood still: usable for the hand-eye.</summary>
    public bool Robot { get; init; }

    /// <summary>Left out of the fit to check it.</summary>
    public bool HeldOut { get; set; }

    /// <summary>Left out because its corners did not fit the others (blurred, or the board or arm moved).</summary>
    public bool Rejected { get; set; }

    /// <summary>Corner pixels the calibration predicts (x, y interleaved), or null.</summary>
    public double[]? Predicted { get; set; }

    /// <summary>Median distance between found and predicted corners, pixels.</summary>
    public double ErrorPx { get; set; } = double.NaN;
}

public sealed record BoardCalibrationResult(CameraCalibration? Calibration, IReadOnlyList<BoardView> Views, string Status, IReadOnlyList<string> Warnings);

/// <summary>
/// Camera calibration from pictures of the ChArUco board fixed on the table, taken from robot poses (eye in hand):
/// OpenCV calibrateCamera for the intrinsics, calibrateHandEye (Park) for the hand-eye, then one joint least-squares fit
/// of intrinsics, hand-eye and board pose to all corners through the robot's flange poses. A quarter of the views is
/// held out first and predicted by the fit of the others; then everything is fitted on all views.
/// </summary>
public static class BoardCalibrator
{
    public const int MinCorners = 8;
    public const int MinViews = 4;
    public const int MinRobotViews = 6;

    sealed record Fit(CameraInfo Info, Pose? HandEye, Pose? Board, List<Pose> BoardInCamera);

    public static BoardCalibrationResult Solve(IReadOnlyList<CameraImage> images, double square, CancellationToken cancel = default)
    {
        var warnings = new List<string>();
        if (images.Count == 0) return new(null, [], "No pictures.", warnings);
        var size = images.GroupBy(i => (i.Width, i.Height)).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key.Width * g.Key.Height).First().Key;
        int w = size.Width, h = size.Height;

        var found = new BoardView?[images.Count];
        int otherAspect = 0;
        Parallel.For(0, images.Count, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, k =>
        {
            var im = images[k];
            double sx = w / (double)im.Width, sy = h / (double)im.Height;
            if (Math.Abs(sx - sy) > 0.02 * sx) { Interlocked.Increment(ref otherAspect); return; }
            var (px, ids) = CharucoTarget.Detect(im.Frame.Jpeg, square);
            if (ids.Length < MinCorners || !Spread(ids)) return;
            if (sx != 1 || sy != 1)
                for (int i = 0; i < px.Length; i += 2) { px[i] = (float)((px[i] + 0.5) * sx - 0.5); px[i + 1] = (float)((px[i + 1] + 0.5) * sy - 0.5); }
            found[k] = new BoardView { Image = im, Pixels = px, Ids = ids, Robot = im.Flange is not null && im.Still != false };
        });
        cancel.ThrowIfCancellationRequested();
        var views = found.Where(v => v is not null).Cast<BoardView>().ToList();
        if (otherAspect > 0) warnings.Add($"{otherAspect} pictures have another aspect ratio and were left out.");
        string seen = $"Board found in {views.Count} of {images.Count} pictures";
        if (views.Count < MinViews)
            return new(null, views, seen + $": at least {MinViews} are needed (20 or more for a good calibration). Is Square the size of one printed square?", warnings);

        int robotCount = views.Count(v => v.Robot);
        bool robot = robotCount >= MinRobotViews;
        if (robot && robotCount < views.Count)
            warnings.Add($"{views.Count - robotCount} pictures without a still robot pose were left out.");
        if (!robot && robotCount > 0)
            warnings.Add($"Only {robotCount} pictures have a still robot pose: at least {MinRobotViews} are needed for the hand-eye. Intrinsics only.");
        var use = robot ? views.Where(v => v.Robot).ToList() : views;

        // First fit on everything, to drop views whose corners do not fit the rest.
        var first = FitViews(use, w, h, square, robot, cancel);
        Predict(use, first, square);
        double med = Rigid.Median(use.Select(v => v.ErrorPx));
        foreach (var v in use)
            if (v.ErrorPx > Math.Max(3 * med, 2.0)) v.Rejected = true;
        int rejected = use.Count(v => v.Rejected);
        if (rejected > 0)
        {
            warnings.Add($"{rejected} pictures did not fit the others (blurred, or the arm or board moved) and were left out.");
            use = use.Where(v => !v.Rejected).ToList();
            if (use.Count < (robot ? MinRobotViews : MinViews))
                return new(null, views, seen + ", but too few of them agree with each other.", warnings);
        }

        // Held-out check: every fourth view, in capture order, predicted by a fit of the others.
        double hoPx = double.NaN, hoM = double.NaN, hoRad = double.NaN;
        int heldCount = 0;
        if (robot && use.Count >= 12)
        {
            var ordered = use.OrderBy(v => v.Image.Frame.Captured).ToList();
            for (int i = 0; i < ordered.Count; i++) ordered[i].HeldOut = i % 4 == 3;
            var train = ordered.Where(v => !v.HeldOut).ToList();
            var held = ordered.Where(v => v.HeldOut).ToList();
            var fit = FitViews(train, w, h, square, true, cancel);
            Predict(held, fit, square);
            hoPx = Rigid.Median(held.Select(v => v.ErrorPx));
            var dm = new List<double>();
            var dr = new List<double>();
            foreach (var v in held)
            {
                var obj = Objects(v, square);
                var (r, t, ok) = OpenCvHost.SolvePnP(obj, v.Pixels, fit.Info.K, fit.Info.D, OpenCvHost.SolveIterative);
                if (!ok) continue;
                var measured = fit.Board!.Value * Rigid.FromVectors(r, 0, t, 0).Inverse();
                var predicted = v.Image.Flange!.Value * fit.HandEye!.Value;
                dm.Add(measured.DistanceTo(predicted));
                dr.Add(measured.AngleTo(predicted));
            }
            hoM = Rigid.Median(dm);
            hoRad = Rigid.Median(dr);
            heldCount = held.Count;
            foreach (var v in ordered) v.HeldOut = false;
            foreach (var v in held) v.HeldOut = true;   // marked for the preview; the final fit uses all
        }

        var final = FitViews(use, w, h, square, robot, cancel);
        Predict(use, final, square);
        double medPx = Rigid.Median(use.Select(v => v.ErrorPx));
        var cal = new CameraCalibration
        {
            Info = final.Info, HandEye = final.HandEye, Board = final.Board, Views = use.Count,
            MedianPx = medPx, HeldOutPx = hoPx, HeldOutM = hoM, HeldOutRad = hoRad,
        };

        var status = new List<string> { seen + $", {final.Info.Width}x{final.Info.Height}, up to {views.Max(v => v.Ids.Length)} of {CharucoTarget.CornerCount} corners." };
        status.Add(string.Create(CultureInfo.InvariantCulture,
            $"Intrinsics: f {final.Info.Fx:0.0} / {final.Info.Fy:0.0} px, centre ({final.Info.Cx:0.0}, {final.Info.Cy:0.0}), k1 {final.Info.K1:0.0000}, k2 {final.Info.K2:0.0000}."));
        if (final.HandEye is Pose he)
        {
            var z = he.AxisZ();
            status.Add(string.Create(CultureInfo.InvariantCulture,
                $"Hand-eye from {use.Count} views: camera at ({he.X * 1000:0.0}, {he.Y * 1000:0.0}, {he.Z * 1000:0.0}) mm in the flange, looking along ({z.X:0.00}, {z.Y:0.00}, {z.Z:0.00})."));
            double spread = RotationSpread(use);
            if (spread < 15 * Math.PI / 180)
                warnings.Add(string.Create(CultureInfo.InvariantCulture, $"The views turn by only {spread * 180 / Math.PI:0} degrees between them: tilt and turn more (Create Calibration Poses) for a reliable hand-eye."));
        }
        status.Add(string.Create(CultureInfo.InvariantCulture, $"Fit: {medPx:0.00} px median over all corners."));
        if (heldCount > 0)
        {
            status.Add(string.Create(CultureInfo.InvariantCulture,
                $"Held out {heldCount} views and predicted them from the others: {hoPx:0.00} px, camera {hoM * 1000:0.0} mm and {hoRad * 180 / Math.PI:0.00} degrees from where the board says it was."));
            if (hoM > 0.002 || hoPx > 2)
                warnings.Add("The held-out views are predicted poorly: check that the board is flat and did not move, the phone sits tight, and each picture was taken with the arm still.");
        }
        else if (robot) warnings.Add("Fewer than 12 views: no views held out to check the result. Take 20 to 40.");
        return new(cal, views, string.Join(" ", status), warnings);
    }

    static bool Spread(int[] ids)
    {
        int n = CharucoTarget.SquaresX - 1;
        return ids.Select(i => i % n).Distinct().Count() >= 2 && ids.Select(i => i / n).Distinct().Count() >= 2;
    }

    static float[] Objects(BoardView v, double square)
    {
        var o = new float[v.Ids.Length * 3];
        for (int i = 0; i < v.Ids.Length; i++)
        {
            var c = CharucoTarget.Corner(v.Ids[i], square);
            o[3 * i] = (float)c.X; o[3 * i + 1] = (float)c.Y; o[3 * i + 2] = (float)c.Z;
        }
        return o;
    }

    static Fit FitViews(List<BoardView> views, int w, int h, double square, bool robot, CancellationToken cancel)
    {
        var (_, k, d, r, t) = OpenCvHost.Calibrate(views.Select(v => Objects(v, square)).ToArray(), views.Select(v => v.Pixels).ToArray(), w, h, OpenCvHost.FixK3);
        var info = new CameraInfo(w, h, k[0], k[4], k[2], k[5], d[0], d[1], d[2], d[3], d[4]);
        var boardInCam = views.Select((_, i) => Rigid.FromVectors(r, 3 * i, t, 3 * i)).ToList();
        if (!robot) return new Fit(info, null, null, boardInCam);
        cancel.ThrowIfCancellationRequested();

        var flanges = views.Select(v => v.Image.Flange!.Value).ToList();
        var (hr, ht) = OpenCvHost.HandEye(flanges.SelectMany(f => Rigid.Rotation9(f)).ToArray(), flanges.SelectMany(f => new[] { f.X, f.Y, f.Z }).ToArray(),
            boardInCam.SelectMany(b => Rigid.Rotation9(b)).ToArray(), boardInCam.SelectMany(b => new[] { b.X, b.Y, b.Z }).ToArray(), OpenCvHost.HandEyePark);
        var handEye = Rigid.FromRotation9(hr, ht);
        var board = Rigid.Mean(flanges.Select((f, i) => f * handEye * boardInCam[i]).ToList());

        // Joint fit: intrinsics (k3 fixed at 0), hand-eye and board, to every corner through the flange poses.
        var objects = views.Select(v => v.Ids.Select(id => CharucoTarget.Corner(id, square)).ToArray()).ToArray();
        double[] Residuals(double[] p)
        {
            var ci = Intrinsics(p, w, h);
            var he = Rigid.FromVector(p, 8);
            var bo = Rigid.FromVector(p, 14);
            var res = new List<double>(views.Count * 48);
            for (int v = 0; v < views.Count; v++)
            {
                var cam = flanges[v] * he;
                var px = views[v].Pixels;
                for (int i = 0; i < objects[v].Length; i++)
                {
                    var q = cam.ApplyBack(bo.Apply(objects[v][i]));
                    if (q.Z < 1e-3) { res.Add(1e3); res.Add(1e3); continue; }
                    var (u, vv) = ci.Distort(q.X / q.Z, q.Y / q.Z);
                    res.Add(u - px[2 * i]);
                    res.Add(vv - px[2 * i + 1]);
                }
            }
            return res.ToArray();
        }
        double[] p0 = [info.Fx, info.Fy, info.Cx, info.Cy, info.K1, info.K2, info.P1, info.P2, .. Rigid.ToVector(handEye), .. Rigid.ToVector(board)];
        double[] steps = [0.2, 0.2, 0.2, 0.2, 1e-4, 1e-4, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5, 1e-5];
        var p1 = LeastSquares.Solve(Residuals, p0, steps, huber: 1.0, iterations: 40);
        return new Fit(Intrinsics(p1, w, h), Rigid.FromVector(p1, 8), Rigid.FromVector(p1, 14), boardInCam);
    }

    static CameraInfo Intrinsics(double[] p, int w, int h) => new(w, h, p[0], p[1], p[2], p[3], p[4], p[5], p[6], p[7], 0);

    /// <summary>Predicted corners and the error per view: through the robot (hand-eye fit) or the view's own board pose.</summary>
    static void Predict(List<BoardView> views, Fit fit, double square)
    {
        for (int v = 0; v < views.Count; v++)
        {
            var view = views[v];
            Pose boardInCam;
            if (fit.HandEye is Pose he && fit.Board is Pose bo && view.Image.Flange is Pose f) boardInCam = (f * he).Inverse() * bo;
            else if (v < fit.BoardInCamera.Count && !view.HeldOut) boardInCam = fit.BoardInCamera[v];
            else continue;
            var pred = new double[view.Ids.Length * 2];
            var err = new double[view.Ids.Length];
            for (int i = 0; i < view.Ids.Length; i++)
            {
                var q = boardInCam.Apply(CharucoTarget.Corner(view.Ids[i], square));
                var proj = fit.Info.Project(q);
                if (proj is not { } pp) { err[i] = double.PositiveInfinity; continue; }
                pred[2 * i] = pp.U; pred[2 * i + 1] = pp.V;
                err[i] = Math.Sqrt((pp.U - view.Pixels[2 * i]) * (pp.U - view.Pixels[2 * i]) + (pp.V - view.Pixels[2 * i + 1]) * (pp.V - view.Pixels[2 * i + 1]));
            }
            view.Predicted = pred;
            view.ErrorPx = Rigid.Median(err);
        }
    }

    /// <summary>The largest angle between two views' flange orientations.</summary>
    static double RotationSpread(List<BoardView> views)
    {
        double max = 0;
        for (int a = 0; a < views.Count; a++)
            for (int b = a + 1; b < views.Count; b++)
                max = Math.Max(max, views[a].Image.Flange!.Value.AngleTo(views[b].Image.Flange!.Value));
        return max;
    }
}
