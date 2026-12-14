using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Calibration;

/// <summary>The result of a camera calibration from pictures at known arm poses.</summary>
public sealed record CalibrationResult
{
    public required CameraInfo Info { get; init; }

    /// <summary>Camera pose in the flange (tool0) frame, metres, optical axes.</summary>
    public required Pose HandEye { get; init; }

    /// <summary>Median reprojection error over all used observations, pixels.</summary>
    public required double MedianPx { get; init; }

    /// <summary>95th percentile of the reprojection error, pixels.</summary>
    public required double P95Px { get; init; }

    /// <summary>Standard deviation of the camera position in the flange frame (x, y, z), millimetres.</summary>
    public required V3 PositionSdMm { get; init; }

    /// <summary>Points used and observations used.</summary>
    public required int Points { get; init; }

    public required int Observations { get; init; }

    /// <summary>Median error per picture, pixels (NaN for a picture with no points left).</summary>
    public required double[] PerImagePx { get; init; }

    /// <summary>The solved 3D points, base frame, metres.</summary>
    public required V3[] PointsWorld { get; init; }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"f {Info.Fx:0.0} px, k1 {Info.K1:0.0000}, centre ({Info.Cx:0.0}, {Info.Cy:0.0}); camera in flange " +
        $"({HandEye.X * 1000:0.0}, {HandEye.Y * 1000:0.0}, {HandEye.Z * 1000:0.0}) mm ± ({PositionSdMm.X:0.0}, {PositionSdMm.Y:0.0}, {PositionSdMm.Z:0.0}); " +
        $"error {MedianPx:0.00} px typical, {P95Px:0.00} px 95%; {Points} points, {Observations} observations");
}

/// <summary>
/// Camera and hand-eye calibration (eye-in-hand) from feature tracks in pictures taken at known flange poses: a bundle
/// adjustment of the focal length, one radial distortion term, the principal point, the camera pose in the flange frame
/// and every point, with a Huber loss. A port of solve_views.py, which reached below 0.5 mm on Ginger (2026-12-11).
/// </summary>
public static class ViewSolver
{
    const double Huber = 1.5;

    /// <summary>Solves the calibration.</summary>
    /// <param name="tracks">tracks[m][n] = pixel of point m in picture n, or null when not seen.</param>
    /// <param name="flanges">Flange pose of each picture, metres.</param>
    /// <param name="known">Intrinsics from the device: when given, only the hand-eye pose is solved.</param>
    /// <param name="handEyeGuess">A rough hand-eye pose to start from; without it the camera is assumed to look along the
    /// flange's Z axis (as a wrist camera looking at what the gripper holds) and four turns about it are tried.</param>
    public static CalibrationResult Solve(IReadOnlyList<(double X, double Y)?[]> tracks, IReadOnlyList<Pose> flanges,
        int width, int height, CameraInfo? known = null, Pose? handEyeGuess = null, Action<string>? log = null)
    {
        int n = flanges.Count;
        if (n < 3) throw new ArgumentException("Calibration needs at least three pictures from different arm poses.");
        int minViews = Math.Max(3, (int)Math.Ceiling(0.6 * n));
        var kept = tracks.Where(t => t.Length == n && t.Count(p => p is not null) >= minViews && t[0] is not null).ToList();
        if (kept.Count < 20)
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
                $"Only {kept.Count} points were found in {minViews} or more pictures; at least 20 are needed. Use pictures of a textured, still scene."));

        var problem = new Problem(kept, flanges, width, height);
        var starts = new List<(Pose R0, double[] C)>();
        double f0 = known?.Fx ?? 0.5 * Math.Max(width, height) / Math.Tan(35 * Math.PI / 180);
        double cx0 = known?.Cx ?? (width - 1) / 2.0, cy0 = known?.Cy ?? (height - 1) / 2.0;
        double k10 = known?.K1 ?? 0;
        if (handEyeGuess is Pose g)
        {
            starts.Add((g.RotationOnly(), [f0, k10, 0, 0, 0, g.X * 1000, g.Y * 1000, g.Z * 1000, cx0, cy0]));
        }
        else
        {
            for (int k = 0; k < 4; k++)
                starts.Add((PoseMath.Rotation(V3.UnitZ, k * Math.PI / 2), [f0, k10, 0, 0, 0, 0, 0, 60, cx0, cy0]));
        }
        int[] freeFirst = known is null ? [0, 2, 3, 4, 5, 6, 7] : [2, 3, 4, 5, 6, 7];
        int[] freeAll = known is null ? [0, 1, 2, 3, 4, 5, 6, 7, 8, 9] : [2, 3, 4, 5, 6, 7];

        Fit? best = null;
        foreach (var (r0, c0) in starts)
            foreach (double depth in new[] { 300.0, 700.0 })
            {
                problem.R0 = r0;
                var x0 = problem.InitialPoints(c0, depth);
                var fit = problem.Run(c0, x0, problem.AllSeen(), freeFirst, 60);
                log?.Invoke(string.Create(CultureInfo.InvariantCulture, $"start turn {Math.Round(r0.RotationVector().Z * 180 / Math.PI)} deg, depth {depth} mm: cost {fit.Cost:0}"));
                if (best is null || fit.Cost < best.Cost) best = fit with { R0 = r0 };
            }
        problem.R0 = best!.R0;
        var c = best.C;
        var x = best.X;
        var seen = problem.AllSeen();
        for (int round = 0; round < 3; round++)
        {
            var fit = problem.Run(c, x, seen, round < 2 ? freeFirst : freeAll, 60);
            c = fit.C; x = fit.X;
            var errors = problem.Errors(c, x, seen);
            double med = Median(errors.Where(e => !double.IsNaN(e)));
            double limit = Math.Max(2.0, 3 * med);
            for (int m = 0; m < seen.Length; m++)
                for (int v = 0; v < n; v++)
                    if (seen[m][v] && !(problem.Error(c, x[m], m, v) < limit)) seen[m][v] = false;
            log?.Invoke(string.Create(CultureInfo.InvariantCulture, $"fit {round}: typical {med:0.00} px, f {c[0]:0.0}, k1 {c[1]:0.0000}, camera ({c[5]:0.0}, {c[6]:0.0}, {c[7]:0.0}) mm"));
            best = fit;
        }
        var finalErrors = problem.Errors(c, x, seen).Where(e => !double.IsNaN(e)).ToList();
        var perImage = new double[n];
        for (int v = 0; v < n; v++)
        {
            var e = new List<double>();
            for (int m = 0; m < x.Length; m++)
                if (seen[m][v]) e.Add(problem.Error(c, x[m], m, v));
            perImage[v] = e.Count > 0 ? Median(e) : double.NaN;
        }
        var info = known ?? new CameraInfo(width, height, c[0], c[0], c[8], c[9], K1: c[1]);
        if (known is null) info = info with { Source = "calibrated" };
        var handEye = problem.HandEye(c);
        var sd = best.Sd;
        int used = Enumerable.Range(0, x.Length).Count(m => seen[m].Count(s => s) >= 2);
        return new CalibrationResult
        {
            Info = info,
            HandEye = handEye,
            MedianPx = Median(finalErrors),
            P95Px = Percentile(finalErrors, 95),
            PositionSdMm = new V3(sd[5], sd[6], sd[7]),
            Points = used,
            Observations = finalErrors.Count,
            PerImagePx = perImage,
            PointsWorld = x.Select(p => p / 1000).ToArray(),
        };
    }

    static double Median(IEnumerable<double> values) => Percentile(values, 50);

    static double Percentile(IEnumerable<double> values, double p)
    {
        var s = values.OrderBy(v => v).ToArray();
        if (s.Length == 0) return double.NaN;
        double r = p / 100 * (s.Length - 1);
        int lo = (int)Math.Floor(r), hi = Math.Min(lo + 1, s.Length - 1);
        return s[lo] + (s[hi] - s[lo]) * (r - lo);
    }

    sealed record Fit(double[] C, V3[] X, double Cost, double[] Sd)
    {
        public Pose R0 { get; init; } = Pose.Identity;
    }

    sealed class Problem
    {
        readonly (double X, double Y)?[][] _obs;
        readonly Pose[] _flangeMm;
        readonly int _n;
        static readonly double[] Steps = [0.5, 1e-3, 1e-4, 1e-4, 1e-4, 0.05, 0.05, 0.05, 0.5, 0.5];

        public Pose R0 = Pose.Identity;

        public Problem(List<(double X, double Y)?[]> obs, IReadOnlyList<Pose> flanges, int width, int height)
        {
            _obs = obs.ToArray();
            _n = flanges.Count;
            _flangeMm = flanges.Select(f => f.WithOrigin(f.Origin() * 1000)).ToArray();
        }

        public bool[][] AllSeen() => _obs.Select(t => t.Select(p => p is not null).ToArray()).ToArray();

        public Pose HandEye(double[] c)
        {
            var rot = R0 * Pose.FromUrPose([0, 0, 0, c[2], c[3], c[4]]);
            return rot.WithOrigin(new V3(c[5], c[6], c[7]) / 1000);
        }

        Pose[] Cameras(double[] c)
        {
            var rot = R0 * Pose.FromUrPose([0, 0, 0, c[2], c[3], c[4]]);
            var inFlange = rot.WithOrigin(new V3(c[5], c[6], c[7]));
            var cams = new Pose[_n];
            for (int v = 0; v < _n; v++) cams[v] = _flangeMm[v] * inFlange;
            return cams;
        }

        static (double U, double V) Project(double[] c, in Pose cam, V3 p)
        {
            var y = cam.ApplyBack(p);
            double z = y.Z;
            if (z < 1) z = 1;   // behind the camera: keep finite, it is an outlier anyway
            double ux = y.X / z, uy = y.Y / z, r2 = ux * ux + uy * uy, k = 1 + c[1] * r2;
            return (c[0] * ux * k + c[8], c[0] * uy * k + c[9]);
        }

        public V3[] InitialPoints(double[] c, double depth)
        {
            var cam = Cameras(c)[0];
            var x = new V3[_obs.Length];
            for (int m = 0; m < _obs.Length; m++)
            {
                var (u, v) = _obs[m][0]!.Value;
                var d = new V3((u - c[8]) / c[0], (v - c[9]) / c[0], 1);
                x[m] = cam.Apply(d * depth);
            }
            return x;
        }

        public double Error(double[] c, V3 p, int m, int v)
        {
            var o = _obs[m][v];
            if (o is null) return double.NaN;
            var cam = Cameras(c)[v];
            var (pu, pv) = Project(c, cam, p);
            return Math.Sqrt((pu - o.Value.X) * (pu - o.Value.X) + (pv - o.Value.Y) * (pv - o.Value.Y));
        }

        public double[] Errors(double[] c, V3[] x, bool[][] seen)
        {
            var cams = Cameras(c);
            var e = new List<double>();
            for (int m = 0; m < x.Length; m++)
                for (int v = 0; v < _n; v++)
                {
                    if (!seen[m][v]) continue;
                    var (pu, pv) = Project(c, cams[v], x[m]);
                    var o = _obs[m][v]!.Value;
                    e.Add(Math.Sqrt((pu - o.X) * (pu - o.X) + (pv - o.Y) * (pv - o.Y)));
                }
            return e.ToArray();
        }

        // Residuals for one point in every view (2 per view, zero where not seen).
        void Residual(double[] c, Pose[] cams, V3 p, int m, bool[] seen, double[] r)
        {
            for (int v = 0; v < _n; v++)
            {
                if (!seen[v]) { r[2 * v] = r[2 * v + 1] = 0; continue; }
                var (pu, pv) = Project(c, cams[v], p);
                var o = _obs[m][v]!.Value;
                r[2 * v] = pu - o.X;
                r[2 * v + 1] = pv - o.Y;
            }
        }

        static double Cost(double[] r)
        {
            double s = 0;
            for (int i = 0; i < r.Length; i += 2)
            {
                double e = Math.Sqrt(r[i] * r[i] + r[i + 1] * r[i + 1]);
                s += e < Huber ? e * e : 2 * Huber * e - Huber * Huber;
            }
            return s;
        }

        public Fit Run(double[] c0, V3[] x0, bool[][] seen, int[] free, int rounds)
        {
            int mCount = x0.Length, k = free.Length, rl = 2 * _n;
            var c = (double[])c0.Clone();
            var x = (V3[])x0.Clone();
            double lam = 1e-3;
            var r = new double[mCount][];
            for (int m = 0; m < mCount; m++) r[m] = new double[rl];

            double TotalCost(double[] cc, V3[] xx, double[][] into)
            {
                var cams = Cameras(cc);
                double s = 0;
                for (int m = 0; m < mCount; m++)
                {
                    Residual(cc, cams, xx[m], m, seen[m], into[m]);
                    s += Cost(into[m]);
                }
                return s;
            }

            double best = TotalCost(c, x, r);
            double[,] lastS = new double[k, k];
            var tmp = new double[rl];
            var rp = new double[rl];
            var trial = new double[mCount][];
            for (int m = 0; m < mCount; m++) trial[m] = new double[rl];

            for (int it = 0; it < rounds; it++)
            {
                // weights
                var w = new double[mCount][];
                for (int m = 0; m < mCount; m++)
                {
                    w[m] = new double[_n];
                    for (int v = 0; v < _n; v++)
                    {
                        if (!seen[m][v]) continue;
                        double e = Math.Sqrt(r[m][2 * v] * r[m][2 * v] + r[m][2 * v + 1] * r[m][2 * v + 1]);
                        w[m][v] = Math.Sqrt(e < Huber ? 1 : Huber / Math.Max(e, 1e-9));
                    }
                }
                // camera Jacobian, per free parameter
                var jc = new double[k][][];
                for (int a = 0; a < k; a++)
                {
                    int i = free[a];
                    var cc = (double[])c.Clone();
                    cc[i] += Steps[i];
                    var cams = Cameras(cc);
                    jc[a] = new double[mCount][];
                    for (int m = 0; m < mCount; m++)
                    {
                        Residual(cc, cams, x[m], m, seen[m], tmp);
                        var row = new double[rl];
                        for (int q = 0; q < rl; q++) row[q] = (tmp[q] - r[m][q]) / Steps[i] * w[m][q / 2];
                        jc[a][m] = row;
                    }
                }
                var camsNow = Cameras(c);
                var hcc = new double[k, k];
                var gc = new double[k];
                var hcp = new double[mCount][,];
                var hi = new double[mCount][,];
                var gp = new double[mCount][];
                var s = new double[k, k];
                var g = new double[k];
                for (int m = 0; m < mCount; m++)
                {
                    var jp = new double[3][];
                    for (int d = 0; d < 3; d++)
                    {
                        var dp = d == 0 ? new V3(0.05, 0, 0) : d == 1 ? new V3(0, 0.05, 0) : new V3(0, 0, 0.05);
                        Residual(c, camsNow, x[m] + dp, m, seen[m], rp);
                        var row = new double[rl];
                        for (int q = 0; q < rl; q++) row[q] = (rp[q] - r[m][q]) / 0.05 * w[m][q / 2];
                        jp[d] = row;
                    }
                    var rw = new double[rl];
                    for (int q = 0; q < rl; q++) rw[q] = r[m][q] * w[m][q / 2];
                    var hpp = new double[3, 3];
                    var gpm = new double[3];
                    for (int d = 0; d < 3; d++)
                    {
                        for (int e = 0; e < 3; e++) hpp[d, e] = Dot(jp[d], jp[e]);
                        gpm[d] = Dot(jp[d], rw);
                    }
                    var hcpm = new double[k, 3];
                    for (int a = 0; a < k; a++)
                    {
                        for (int d = 0; d < 3; d++) hcpm[a, d] = Dot(jc[a][m], jp[d]);
                        for (int b = a; b < k; b++) hcc[a, b] += Dot(jc[a][m], jc[b][m]);
                        gc[a] += Dot(jc[a][m], rw);
                    }
                    double tr = (hpp[0, 0] + hpp[1, 1] + hpp[2, 2]) / 3;
                    var damped = (double[,])hpp.Clone();
                    for (int d = 0; d < 3; d++) damped[d, d] += lam * tr + 1e-12;
                    var inv = Linear.Inverse(damped) ?? new double[3, 3];
                    hcp[m] = hcpm; hi[m] = inv; gp[m] = gpm;
                }
                for (int a = 0; a < k; a++)
                    for (int b = 0; b < a; b++) hcc[a, b] = hcc[b, a];
                Array.Copy(hcc, s, hcc.Length);
                Array.Copy(gc, g, k);
                for (int m = 0; m < mCount; m++)
                {
                    // S -= Hcp Hi Hcp^T ; g -= Hcp Hi gp
                    var t = new double[k, 3];
                    for (int a = 0; a < k; a++)
                        for (int d = 0; d < 3; d++)
                            t[a, d] = hcp[m][a, 0] * hi[m][0, d] + hcp[m][a, 1] * hi[m][1, d] + hcp[m][a, 2] * hi[m][2, d];
                    for (int a = 0; a < k; a++)
                    {
                        for (int b = 0; b < k; b++)
                            s[a, b] -= t[a, 0] * hcp[m][b, 0] + t[a, 1] * hcp[m][b, 1] + t[a, 2] * hcp[m][b, 2];
                        g[a] -= t[a, 0] * gp[m][0] + t[a, 1] * gp[m][1] + t[a, 2] * gp[m][2];
                    }
                }
                var sys = (double[,])s.Clone();
                for (int a = 0; a < k; a++) sys[a, a] += lam * hcc[a, a] + 1e-12;
                var dc = Linear.Solve(sys, g.Select(v => -v).ToArray());
                lastS = s;
                if (dc is null) { lam *= 6; if (lam > 1e6) break; continue; }
                var c2 = (double[])c.Clone();
                for (int a = 0; a < k; a++) c2[free[a]] += dc[a];
                var x2 = new V3[mCount];
                for (int m = 0; m < mCount; m++)
                {
                    var rhs = new double[3];
                    for (int d = 0; d < 3; d++)
                    {
                        rhs[d] = gp[m][d];
                        for (int a = 0; a < k; a++) rhs[d] += hcp[m][a, d] * dc[a];
                    }
                    var step = new V3(
                        -(hi[m][0, 0] * rhs[0] + hi[m][0, 1] * rhs[1] + hi[m][0, 2] * rhs[2]),
                        -(hi[m][1, 0] * rhs[0] + hi[m][1, 1] * rhs[1] + hi[m][1, 2] * rhs[2]),
                        -(hi[m][2, 0] * rhs[0] + hi[m][2, 1] * rhs[1] + hi[m][2, 2] * rhs[2]));
                    x2[m] = x[m] + step;
                }
                double cost2 = TotalCost(c2, x2, trial);
                double gain;
                if (cost2 < best)
                {
                    gain = best - cost2;
                    c = c2; x = x2; best = cost2;
                    (r, trial) = (trial, r);
                    lam = Math.Max(lam / 5, 1e-9);
                }
                else
                {
                    lam *= 6;
                    gain = 1;
                }
                if (gain < 1e-5 * best || lam > 1e6) break;
            }
            int obsCount = seen.Sum(row => row.Count(b => b));
            double s2 = best / Math.Max(obsCount * 2 - 3 * mCount - k, 1);
            var cov = Linear.Inverse(lastS);
            var sd = new double[10];
            for (int a = 0; a < k; a++) sd[free[a]] = cov is null ? double.NaN : Math.Sqrt(Math.Abs(cov[a, a]) * s2);
            return new Fit(c, x, best, sd);
        }

        static double Dot(double[] a, double[] b)
        {
            double s = 0;
            for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
            return s;
        }
    }
}
