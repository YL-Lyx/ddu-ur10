using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Calibration;

/// <summary>A plane-to-plane projective map between two pictures, fitted robustly (RANSAC on four points, then a
/// least-squares refit on the inliers), with Hartley normalisation.</summary>
public static class Homography
{
    /// <summary>The inliers of the best homography from <paramref name="a"/> to <paramref name="b"/> (pixel error below
    /// <paramref name="threshold"/>); all false when fewer than 8 pairs agree.</summary>
    public static bool[] Inliers(IReadOnlyList<(double X, double Y)> a, IReadOnlyList<(double X, double Y)> b, double threshold, int iterations = 2000, int seed = 1)
    {
        int n = a.Count;
        var best = new bool[n];
        if (n < 8) return best;
        var rng = new Random(seed);
        int bestCount = 0;
        var pick = new int[4];
        for (int it = 0; it < iterations; it++)
        {
            for (int k = 0; k < 4; k++)
            {
                int i;
                do i = rng.Next(n); while (Array.IndexOf(pick, i, 0, k) >= 0);
                pick[k] = i;
            }
            var h = Fit(pick.Select(i => a[i]).ToList(), pick.Select(i => b[i]).ToList());
            if (h is null) continue;
            int count = 0;
            for (int i = 0; i < n; i++) if (Error(h, a[i], b[i]) < threshold) count++;
            if (count > bestCount)
            {
                bestCount = count;
                for (int i = 0; i < n; i++) best[i] = Error(h, a[i], b[i]) < threshold;
                // stop early once the chance of a better sample is below 0.1 %
                double w = count / (double)n, need = Math.Log(0.001) / Math.Log(1 - Math.Pow(w, 4) + 1e-12);
                if (it > need) break;
            }
        }
        if (bestCount < 8) return new bool[n];
        // refit on the inliers, then take the inliers of the refit
        var ia = Enumerable.Range(0, n).Where(i => best[i]).ToList();
        var refit = Fit(ia.Select(i => a[i]).ToList(), ia.Select(i => b[i]).ToList());
        if (refit is null) return best;
        var final = new bool[n];
        for (int i = 0; i < n; i++) final[i] = Error(refit, a[i], b[i]) < threshold;
        return final.Count(x => x) >= 8 ? final : best;
    }

    /// <summary>Error in pixels of the pair (p, q) under h.</summary>
    public static double Error(double[] h, (double X, double Y) p, (double X, double Y) q)
    {
        double w = h[6] * p.X + h[7] * p.Y + h[8];
        if (Math.Abs(w) < 1e-12) return double.MaxValue;
        double x = (h[0] * p.X + h[1] * p.Y + h[2]) / w, y = (h[3] * p.X + h[4] * p.Y + h[5]) / w;
        return Math.Sqrt((x - q.X) * (x - q.X) + (y - q.Y) * (y - q.Y));
    }

    /// <summary>The homography (row-major 3x3) from at least four pairs, by the normalised DLT (h33 = 1); null when degenerate.</summary>
    public static double[]? Fit(IReadOnlyList<(double X, double Y)> a, IReadOnlyList<(double X, double Y)> b)
    {
        var (ta, na) = Normalise(a);
        var (tb, nb) = Normalise(b);
        int n = a.Count;
        // 2n equations in the 8 unknowns h11..h32 (h33 = 1): normal equations
        var ata = new double[8, 8];
        var atb = new double[8];
        for (int i = 0; i < n; i++)
        {
            double x = na[i].X, y = na[i].Y, u = nb[i].X, v = nb[i].Y;
            Span<double> r1 = [x, y, 1, 0, 0, 0, -u * x, -u * y];
            Span<double> r2 = [0, 0, 0, x, y, 1, -v * x, -v * y];
            for (int j = 0; j < 8; j++)
            {
                atb[j] += r1[j] * u + r2[j] * v;
                for (int k = 0; k < 8; k++) ata[j, k] += r1[j] * r1[k] + r2[j] * r2[k];
            }
        }
        var hn = Linear.Solve(ata, atb);
        if (hn is null || hn.Any(double.IsNaN)) return null;
        var H = new double[,] { { hn[0], hn[1], hn[2] }, { hn[3], hn[4], hn[5] }, { hn[6], hn[7], 1 } };
        // h = Tb^-1 * Hn * Ta
        var tbi = new double[,] { { 1 / tb.S, 0, tb.Cx }, { 0, 1 / tb.S, tb.Cy }, { 0, 0, 1 } };
        var taM = new double[,] { { ta.S, 0, -ta.S * ta.Cx }, { 0, ta.S, -ta.S * ta.Cy }, { 0, 0, 1 } };
        var m = Mul(Mul(tbi, H), taM);
        if (Math.Abs(m[2, 2]) < 1e-12) return null;
        return [m[0, 0] / m[2, 2], m[0, 1] / m[2, 2], m[0, 2] / m[2, 2], m[1, 0] / m[2, 2], m[1, 1] / m[2, 2], m[1, 2] / m[2, 2], m[2, 0] / m[2, 2], m[2, 1] / m[2, 2], 1];
    }

    static double[,] Mul(double[,] p, double[,] q)
    {
        var r = new double[3, 3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                for (int k = 0; k < 3; k++) r[i, j] += p[i, k] * q[k, j];
        return r;
    }

    static ((double Cx, double Cy, double S) T, List<(double X, double Y)> P) Normalise(IReadOnlyList<(double X, double Y)> p)
    {
        double cx = p.Average(q => q.X), cy = p.Average(q => q.Y);
        double d = p.Average(q => Math.Sqrt((q.X - cx) * (q.X - cx) + (q.Y - cy) * (q.Y - cy)));
        double s = d > 1e-12 ? Math.Sqrt(2) / d : 1;
        return ((cx, cy, s), p.Select(q => ((q.X - cx) * s, (q.Y - cy) * s)).ToList());
    }
}

/// <summary>Point tracks for <see cref="ViewSolver"/> from matches of picture 0 against every other picture, as
/// solve_views.py: each match set is cleaned with a homography (the scene is mostly a table seen from above).</summary>
public static class TrackBuilder
{
    /// <param name="points0">The keypoints of picture 0.</param>
    /// <param name="matches">For pictures 1..n-1: (index into points0, pixel in that picture).</param>
    /// <param name="threshold">Homography inlier threshold in pixels (solve_views.py: 25 px on 540 x 960).</param>
    /// <param name="minViews">Keep points seen in at least this many pictures, picture 0 included.</param>
    public static List<(double X, double Y)?[]> Build(IReadOnlyList<(double X, double Y)> points0,
        IReadOnlyList<IReadOnlyList<(int I0, double X, double Y)>> matches, double threshold, int minViews, Action<string>? log = null)
    {
        int n = matches.Count + 1;
        var tracks = points0.Select(p => { var t = new (double X, double Y)?[n]; t[0] = p; return t; }).ToList();
        for (int j = 0; j < matches.Count; j++)
        {
            var m = matches[j];
            var inl = Homography.Inliers(m.Select(x => points0[x.I0]).ToList(), m.Select(x => (x.X, x.Y)).ToList(), threshold);
            int kept = 0;
            for (int k = 0; k < m.Count; k++)
                if (inl[k]) { tracks[m[k].I0][j + 1] = (m[k].X, m[k].Y); kept++; }
            log?.Invoke($"picture {j + 1}: {kept} of {m.Count} matches kept");
        }
        return tracks.Where(t => t.Count(p => p is not null) >= minViews).ToList();
    }
}
