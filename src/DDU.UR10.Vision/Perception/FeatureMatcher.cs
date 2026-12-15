using System.Runtime.CompilerServices;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;

namespace DDU.UR10.Vision.Perception;

/// <summary>Keypoints of one picture: pixels of the original picture, descriptors row by row, scores.</summary>
public sealed record Features(int Width, int Height, (double X, double Y)[] Points, float[] Descriptors, int Dim, float[] Scores)
{
    public int Count => Points.Length;
}

/// <summary>
/// ALIKED keypoints and LightGlue matching (see reference/aliked-lightglue.py of the model preparation). ALIKED takes
/// the picture as RGB 0..1, its long side scaled to <see cref="LongSide"/>; LightGlue takes keypoints normalised to
/// the picture's size ((p - size / 2) / (max(w, h) / 2)) and the descriptors of two pictures and gives matched pairs.
/// </summary>
public static class FeatureMatcher
{
    public const string ExtractorFile = "aliked-n16.onnx";
    public const string MatcherFile = "lightglue-aliked.onnx";
    public const int LongSide = 1024;
    static readonly ConditionalWeakTable<CameraFrame, Features> Cache = new();

    /// <summary>Features of a camera frame, computed once per frame.</summary>
    public static Features Extract(ModelSession extractor, CameraFrame frame, RgbImage rgb)
    {
        if (Cache.TryGetValue(frame, out var f)) return f;
        f = Extract(extractor, rgb);
        Cache.AddOrUpdate(frame, f);
        return f;
    }

    /// <summary>Keypoints kept per picture (the best by score). LightGlue's time grows with the square of this: on the
    /// CPU about 1.7 s per pair at 1024, 6 to 7 s at 2048.</summary>
    public const int MaxPoints = 1024;

    public static Features Extract(ModelSession extractor, RgbImage rgb, int maxPoints = MaxPoints)
    {
        double s = Math.Min(1.0, LongSide / (double)Math.Max(rgb.Width, rgb.Height));
        int w = Math.Max(32, (int)Math.Round(rgb.Width * s)), h = Math.Max(32, (int)Math.Round(rgb.Height * s));
        var small = rgb.Resize(w, h);
        var input = small.ToChw([0f, 0f, 0f], [1f, 1f, 1f]);
        var r = extractor.Run([new Tensor(extractor.Inputs[0].Name, input, [1, 3, h, w])], null);
        var k = r["keypoints"].Floats;
        var sc = r["scores"].Floats;
        var d = r["descriptors"];
        int n = sc.Length, dim = (int)d.Shape[^1];
        double fx = rgb.Width / (double)w, fy = rgb.Height / (double)h;
        var order = Enumerable.Range(0, n).OrderByDescending(i => sc[i]).Take(maxPoints).ToArray();
        var pts = new (double X, double Y)[order.Length];
        var desc = new float[order.Length * dim];
        var scores = new float[order.Length];
        var all = d.Floats;
        for (int j = 0; j < order.Length; j++)
        {
            int i = order[j];
            pts[j] = ((k[2 * i] + 0.5) * fx - 0.5, (k[2 * i + 1] + 0.5) * fy - 0.5);
            Array.Copy(all, i * dim, desc, j * dim, dim);
            scores[j] = sc[i];
        }
        return new Features(rgb.Width, rgb.Height, pts, desc, dim, scores);
    }

    /// <summary>Matched pairs (index in a, index in b, score) with a score of at least <paramref name="minScore"/>.</summary>
    public static List<(int A, int B, double Score)> Match(ModelSession matcher, Features a, Features b, double minScore = 0)
    {
        if (a.Count == 0 || b.Count == 0) return [];
        var r = matcher.Run(
        [
            new Tensor("kpts0", Normalise(a), [1, a.Count, 2]),
            new Tensor("kpts1", Normalise(b), [1, b.Count, 2]),
            new Tensor("desc0", a.Descriptors, [1, a.Count, a.Dim]),
            new Tensor("desc1", b.Descriptors, [1, b.Count, b.Dim]),
        ], null);
        var m = r["matches0"];
        var idx = m.Longs;
        var scores = r.TryGetValue("mscores0", out var ms) ? ms.Floats : null;
        var list = new List<(int, int, double)>();
        bool perKeypoint = m.Shape.Length == 2 && m.Shape[0] == 1 && m.Shape[1] == a.Count;
        if (!perKeypoint)
        {
            // pairs [M, 2]
            for (int i = 0; i < idx.Length / 2; i++)
            {
                double s = scores is null ? 1 : scores[i];
                if (s >= minScore) list.Add(((int)idx[2 * i], (int)idx[2 * i + 1], s));
            }
        }
        else
        {
            // LightGlue's own format [1, N0]: for each keypoint of a its match in b, or -1
            for (int i = 0; i < idx.Length; i++)
            {
                if (idx[i] < 0 || idx[i] >= b.Count) continue;
                double s = scores is null ? 1 : scores[i];
                if (s >= minScore) list.Add((i, (int)idx[i], s));
            }
        }
        return list;
    }

    static float[] Normalise(Features f)
    {
        double cx = f.Width / 2.0, cy = f.Height / 2.0, scale = Math.Max(f.Width, f.Height) / 2.0;
        var o = new float[f.Count * 2];
        for (int i = 0; i < f.Count; i++)
        {
            o[2 * i] = (float)((f.Points[i].X - cx) / scale);
            o[2 * i + 1] = (float)((f.Points[i].Y - cy) / scale);
        }
        return o;
    }

    /// <summary>The 2D rotation and shift (and scale) that best maps <paramref name="from"/> onto <paramref name="to"/>,
    /// RANSAC on two points then least squares on the inliers: (angle radians, scale, tx, ty, inliers).</summary>
    public static (double Angle, double Scale, double Tx, double Ty, bool[] Inliers) Similarity(
        IReadOnlyList<(double X, double Y)> from, IReadOnlyList<(double X, double Y)> to, double threshold, int iterations = 1000)
    {
        int n = from.Count;
        var best = new bool[n];
        if (n < 2) return (0, 1, 0, 0, best);
        var rng = new Random(1);
        int bestCount = -1;
        for (int it = 0; it < iterations; it++)
        {
            int i = rng.Next(n), j = rng.Next(n);
            if (i == j) continue;
            var t = Fit([from[i], from[j]], [to[i], to[j]]);
            var inl = Enumerable.Range(0, n).Select(k => Err(t, from[k], to[k]) < threshold).ToArray();
            int c = inl.Count(x => x);
            if (c > bestCount) { bestCount = c; best = inl; }
        }
        var ia = Enumerable.Range(0, n).Where(k => best[k]).ToList();
        var final = ia.Count >= 2 ? Fit(ia.Select(k => from[k]).ToList(), ia.Select(k => to[k]).ToList()) : (1.0, 0.0, 0.0, 0.0);
        double angle = Math.Atan2(final.Item2, final.Item1), scale = Math.Sqrt(final.Item1 * final.Item1 + final.Item2 * final.Item2);
        return (angle, scale, final.Item3, final.Item4, best);
    }

    // x' = a x - b y + tx, y' = b x + a y + ty, least squares
    static (double A, double B, double Tx, double Ty) Fit(IReadOnlyList<(double X, double Y)> p, IReadOnlyList<(double X, double Y)> q)
    {
        double px = p.Average(v => v.X), py = p.Average(v => v.Y), qx = q.Average(v => v.X), qy = q.Average(v => v.Y);
        double sxx = 0, sab = 0, sba = 0;
        for (int i = 0; i < p.Count; i++)
        {
            double x = p[i].X - px, y = p[i].Y - py, u = q[i].X - qx, v = q[i].Y - qy;
            sxx += x * x + y * y;
            sab += x * u + y * v;
            sba += x * v - y * u;
        }
        double a = sxx > 0 ? sab / sxx : 1, b = sxx > 0 ? sba / sxx : 0;
        return (a, b, qx - (a * px - b * py), qy - (b * px + a * py));
    }

    static double Err((double A, double B, double Tx, double Ty) t, (double X, double Y) p, (double X, double Y) q)
    {
        double x = t.A * p.X - t.B * p.Y + t.Tx, y = t.B * p.X + t.A * p.Y + t.Ty;
        return Math.Sqrt((x - q.X) * (x - q.X) + (y - q.Y) * (y - q.Y));
    }
}
