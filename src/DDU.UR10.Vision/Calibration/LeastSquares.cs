using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Calibration;

/// <summary>
/// Levenberg-Marquardt for small problems (tens of parameters, thousands of residuals), numeric Jacobian by central
/// differences, Huber weights on residual pairs (a pixel's x and y error together), so a few bad corners do not pull.
/// </summary>
public static class LeastSquares
{
    /// <param name="residuals">Residuals for a parameter vector; pairs (x, y) when <paramref name="huber"/> is set.</param>
    /// <param name="steps">Difference step per parameter, in its own units.</param>
    /// <param name="huber">Pair length above which the error counts linearly (pixels); 0 = plain least squares.</param>
    public static double[] Solve(Func<double[], double[]> residuals, double[] x0, double[] steps, double huber = 0, int iterations = 60)
    {
        var x = (double[])x0.Clone();
        int n = x.Length;
        var r = residuals(x);
        double cost = Cost(r, huber);
        double lambda = 1e-3;
        for (int it = 0; it < iterations; it++)
        {
            var w = Weights(r, huber);
            var jac = new double[n][];
            for (int j = 0; j < n; j++)
            {
                var xp = (double[])x.Clone(); xp[j] += steps[j];
                var xm = (double[])x.Clone(); xm[j] -= steps[j];
                var rp = residuals(xp); var rm = residuals(xm);
                var col = new double[r.Length];
                for (int i = 0; i < r.Length; i++) col[i] = (rp[i] - rm[i]) / (2 * steps[j]);
                jac[j] = col;
            }
            var a = new double[n, n];
            var g = new double[n];
            for (int j = 0; j < n; j++)
            {
                for (int k = j; k < n; k++)
                {
                    double s = 0;
                    for (int i = 0; i < r.Length; i++) s += w[i] * jac[j][i] * jac[k][i];
                    a[j, k] = a[k, j] = s;
                }
                double gs = 0;
                for (int i = 0; i < r.Length; i++) gs += w[i] * jac[j][i] * r[i];
                g[j] = -gs;
            }
            bool improved = false;
            for (int tries = 0; tries < 10; tries++)
            {
                var damped = (double[,])a.Clone();
                for (int j = 0; j < n; j++) damped[j, j] += lambda * Math.Max(a[j, j], 1e-12);
                var dx = Linear.Solve(damped, g);
                if (dx is null) { lambda *= 10; continue; }
                var xn = new double[n];
                for (int j = 0; j < n; j++) xn[j] = x[j] + dx[j];
                var rn = residuals(xn);
                double cn = Cost(rn, huber);
                if (cn < cost)
                {
                    double gain = (cost - cn) / Math.Max(cost, 1e-300);
                    x = xn; r = rn; cost = cn;
                    lambda = Math.Max(lambda / 3, 1e-9);
                    improved = true;
                    if (gain < 1e-10) return x;
                    break;
                }
                lambda *= 8;
            }
            if (!improved) break;
        }
        return x;
    }

    static double[] Weights(double[] r, double huber)
    {
        var w = new double[r.Length];
        if (huber <= 0) { Array.Fill(w, 1); return w; }
        for (int i = 0; i + 1 < r.Length; i += 2)
        {
            double e = Math.Sqrt(r[i] * r[i] + r[i + 1] * r[i + 1]);
            w[i] = w[i + 1] = e <= huber ? 1 : huber / e;
        }
        return w;
    }

    public static double Cost(double[] r, double huber)
    {
        double s = 0;
        if (huber <= 0) { foreach (var v in r) s += v * v; return s; }
        for (int i = 0; i + 1 < r.Length; i += 2)
        {
            double e = Math.Sqrt(r[i] * r[i] + r[i + 1] * r[i + 1]);
            s += e <= huber ? e * e : 2 * huber * e - huber * huber;
        }
        return s;
    }
}

/// <summary>Rigid-transform helpers for the calibration (metres, radians).</summary>
public static class Rigid
{
    /// <summary>A pose from a rotation vector and a translation (OpenCV rvec, tvec).</summary>
    public static Pose FromVectors(double rx, double ry, double rz, double tx, double ty, double tz) => Pose.FromUrPose([tx, ty, tz, rx, ry, rz]);

    public static Pose FromVectors(double[] r, int ri, double[] t, int ti) => FromVectors(r[ri], r[ri + 1], r[ri + 2], t[ti], t[ti + 1], t[ti + 2]);

    /// <summary>Six numbers: rotation vector, translation.</summary>
    public static double[] ToVector(in Pose p)
    {
        var u = p.ToUrPose();
        return [u[3], u[4], u[5], u[0], u[1], u[2]];
    }

    public static Pose FromVector(double[] v, int at) => FromVectors(v[at], v[at + 1], v[at + 2], v[at + 3], v[at + 4], v[at + 5]);

    public static double[] Rotation9(in Pose p) => [p.R00, p.R01, p.R02, p.R10, p.R11, p.R12, p.R20, p.R21, p.R22];

    public static Pose FromRotation9(double[] r, double[] t) => new(r[0], r[1], r[2], r[3], r[4], r[5], r[6], r[7], r[8], t[0], t[1], t[2]);

    /// <summary>The mean of several poses: translations averaged, rotations by the chordal mean (projection of the summed
    /// rotation matrices back onto a rotation).</summary>
    public static Pose Mean(IReadOnlyList<Pose> poses)
    {
        if (poses.Count == 0) throw new ArgumentException("No poses.");
        double[] m = new double[9];
        V3 t = V3.Zero;
        foreach (var p in poses)
        {
            var r = Rotation9(p);
            for (int i = 0; i < 9; i++) m[i] += r[i];
            t += p.Origin();
        }
        t /= poses.Count;
        // Orthonormalise by iteration: R <- (R + R^-T) / 2 converges to the polar factor.
        double[] q = (double[])m.Clone();
        for (int it = 0; it < 50; it++)
        {
            var inv = Inverse3(q);
            if (inv is null) break;
            var n = new double[9];
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++) n[3 * r + c] = 0.5 * (q[3 * r + c] + inv[3 * c + r]);
            q = n;
        }
        var x = new V3(q[0], q[3], q[6]);
        var y = new V3(q[1], q[4], q[7]);
        return PoseMath.FromAxes(t, x, y);
    }

    static double[]? Inverse3(double[] a)
    {
        double det = a[0] * (a[4] * a[8] - a[5] * a[7]) - a[1] * (a[3] * a[8] - a[5] * a[6]) + a[2] * (a[3] * a[7] - a[4] * a[6]);
        if (Math.Abs(det) < 1e-15) return null;
        return
        [
            (a[4] * a[8] - a[5] * a[7]) / det, (a[2] * a[7] - a[1] * a[8]) / det, (a[1] * a[5] - a[2] * a[4]) / det,
            (a[5] * a[6] - a[3] * a[8]) / det, (a[0] * a[8] - a[2] * a[6]) / det, (a[2] * a[3] - a[0] * a[5]) / det,
            (a[3] * a[7] - a[4] * a[6]) / det, (a[1] * a[6] - a[0] * a[7]) / det, (a[0] * a[4] - a[1] * a[3]) / det,
        ];
    }

    public static double Median(IEnumerable<double> values) => Percentile(values, 50);

    public static double Percentile(IEnumerable<double> values, double p)
    {
        var s = values.Where(double.IsFinite).OrderBy(v => v).ToArray();
        if (s.Length == 0) return double.NaN;
        double pos = p / 100 * (s.Length - 1);
        int lo = (int)Math.Floor(pos), hi = Math.Min(lo + 1, s.Length - 1);
        return s[lo] + (s[hi] - s[lo]) * (pos - lo);
    }
}
