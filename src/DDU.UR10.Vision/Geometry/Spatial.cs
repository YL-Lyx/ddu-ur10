using DDU.UR10.Core.Kinematics;

namespace DDU.UR10.Vision.Geometry;

/// <summary>A half-line: origin and unit direction.</summary>
public readonly record struct Ray3(V3 Origin, V3 Direction)
{
    public V3 At(double t) => Origin + Direction * t;
}

/// <summary>A plane as a pose: origin on the plane, Z = normal. Metres.</summary>
public static class Planes
{
    /// <summary>Where the ray meets the plane, or null when it runs parallel to it or the plane is behind the ray.</summary>
    public static V3? Intersect(Ray3 ray, in Pose plane)
    {
        var n = plane.AxisZ();
        double d = ray.Direction.Dot(n);
        if (Math.Abs(d) < 1e-9) return null;
        double t = (plane.Origin() - ray.Origin).Dot(n) / d;
        return t > 0 ? ray.At(t) : null;
    }

    /// <summary>The plane through three points; Z points to the side the right-hand rule gives for a, b, c, but is
    /// turned to point up (+Z of the base) when it would point down. X runs from a to b.</summary>
    public static Pose FromThreePoints(V3 a, V3 b, V3 c)
    {
        var x = b - a;
        var n = x.Cross(c - a);
        if (n.Length < 1e-12) throw new ArgumentException("The three points lie on one line.");
        if (n.Z < 0) n = -n;
        var y = n.Cross(x);
        return PoseMath.FromAxes(a, x, y);
    }

    /// <summary>Least-squares plane through the points (smallest eigenvector of the covariance); origin at the centroid,
    /// normal turned up. <paramref name="rms"/> is the root-mean-square distance of the points from the plane.</summary>
    public static Pose Fit(IReadOnlyList<V3> points, out double rms)
    {
        if (points.Count < 3) throw new ArgumentException("A plane needs at least three points.");
        var c = Centroid(points);
        var cov = new double[3, 3];
        foreach (var p in points)
        {
            var d = p - c;
            double[] v = [d.X, d.Y, d.Z];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++) cov[i, j] += v[i] * v[j];
        }
        var (values, vectors) = Linear.SymmetricEigen3(cov);
        // values ascending: [0] is the normal
        var n = new V3(vectors[0, 0], vectors[1, 0], vectors[2, 0]);
        var x = new V3(vectors[0, 2], vectors[1, 2], vectors[2, 2]);
        if (n.Z < 0) { n = -n; }
        rms = Math.Sqrt(Math.Max(0, values[0]) / points.Count);
        var y = n.Cross(x);
        return PoseMath.FromAxes(c, x, y);
    }

    /// <summary>A plane fitted with RANSAC (robust to points that are not on it), then refined on its inliers.</summary>
    public static Pose FitRobust(IReadOnlyList<V3> points, double tolerance, out double rms, out int inliers, int seed = 1)
    {
        if (points.Count < 3) throw new ArgumentException("A plane needs at least three points.");
        var rng = new Random(seed);
        int best = -1;
        Pose bestPlane = Pose.Identity;
        for (int it = 0; it < 300; it++)
        {
            var a = points[rng.Next(points.Count)];
            var b = points[rng.Next(points.Count)];
            var c = points[rng.Next(points.Count)];
            var n = (b - a).Cross(c - a);
            if (n.Length < 1e-12) continue;
            n = n.Unit();
            int count = 0;
            foreach (var p in points)
                if (Math.Abs((p - a).Dot(n)) < tolerance) count++;
            if (count > best)
            {
                best = count;
                bestPlane = FromThreePoints(a, b, c);
            }
        }
        var normal = bestPlane.AxisZ();
        var origin = bestPlane.Origin();
        var kept = points.Where(p => Math.Abs((p - origin).Dot(normal)) < tolerance).ToList();
        inliers = kept.Count;
        if (kept.Count < 3) { rms = double.NaN; return bestPlane; }
        return Fit(kept, out rms);
    }

    public static V3 Centroid(IEnumerable<V3> points)
    {
        double x = 0, y = 0, z = 0;
        int n = 0;
        foreach (var p in points) { x += p.X; y += p.Y; z += p.Z; n++; }
        return n == 0 ? V3.Zero : new V3(x / n, y / n, z / n);
    }

    /// <summary>Signed distance of a point above the plane (along its Z).</summary>
    public static double Height(in Pose plane, V3 p) => (p - plane.Origin()).Dot(plane.AxisZ());
}

/// <summary>Points from several rays.</summary>
public static class Triangulation
{
    /// <summary>The point closest to all rays in the least-squares sense, or null when the rays are (nearly) parallel.
    /// <paramref name="spread"/> is the RMS distance of the point from the rays.</summary>
    public static V3? Closest(IReadOnlyList<Ray3> rays, out double spread)
    {
        spread = double.NaN;
        if (rays.Count < 2) return null;
        var a = new double[3, 3];
        var b = new double[3];
        foreach (var r in rays)
        {
            var d = r.Direction.Unit();
            double[] dv = [d.X, d.Y, d.Z];
            double[] o = [r.Origin.X, r.Origin.Y, r.Origin.Z];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                {
                    double m = (i == j ? 1 : 0) - dv[i] * dv[j];
                    a[i, j] += m;
                    b[i] += m * o[j];
                }
        }
        var x = Linear.Solve3(a, b);
        if (x is null) return null;
        var p = new V3(x[0], x[1], x[2]);
        // The angle between the rays decides how well depth is defined.
        double maxAngle = 0;
        for (int i = 0; i < rays.Count; i++)
            for (int j = i + 1; j < rays.Count; j++)
                maxAngle = Math.Max(maxAngle, Math.Acos(Math.Clamp(rays[i].Direction.Unit().Dot(rays[j].Direction.Unit()), -1, 1)));
        if (maxAngle < 0.2 * Math.PI / 180) return null;
        double s = 0;
        foreach (var r in rays)
        {
            var d = r.Direction.Unit();
            var w = p - r.Origin;
            s += (w - d * w.Dot(d)).Length is var e ? e * e : 0;
        }
        spread = Math.Sqrt(s / rays.Count);
        return p;
    }
}

/// <summary>Small dense linear algebra, enough for 3x3 problems and the calibration's normal equations.</summary>
public static class Linear
{
    /// <summary>Solves a 3x3 system; null when singular.</summary>
    public static double[]? Solve3(double[,] a, double[] b)
    {
        var m = new double[3, 3];
        Array.Copy(a, m, 9);
        return Solve(m, (double[])b.Clone());
    }

    /// <summary>Solves A x = b in place by Gaussian elimination with partial pivoting; null when singular.</summary>
    public static double[]? Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        double scale = 0;
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++) scale = Math.Max(scale, Math.Abs(a[i, j]));
        if (scale == 0) return null;
        for (int k = 0; k < n; k++)
        {
            int p = k;
            for (int i = k + 1; i < n; i++)
                if (Math.Abs(a[i, k]) > Math.Abs(a[p, k])) p = i;
            if (Math.Abs(a[p, k]) < 1e-14 * scale) return null;
            if (p != k)
            {
                for (int j = 0; j < n; j++) (a[k, j], a[p, j]) = (a[p, j], a[k, j]);
                (b[k], b[p]) = (b[p], b[k]);
            }
            for (int i = k + 1; i < n; i++)
            {
                double f = a[i, k] / a[k, k];
                if (f == 0) continue;
                for (int j = k; j < n; j++) a[i, j] -= f * a[k, j];
                b[i] -= f * b[k];
            }
        }
        var x = new double[n];
        for (int i = n - 1; i >= 0; i--)
        {
            double s = b[i];
            for (int j = i + 1; j < n; j++) s -= a[i, j] * x[j];
            x[i] = s / a[i, i];
        }
        return x;
    }

    /// <summary>Inverse of a square matrix; null when singular.</summary>
    public static double[,]? Inverse(double[,] a)
    {
        int n = a.GetLength(0);
        var inv = new double[n, n];
        for (int c = 0; c < n; c++)
        {
            var m = (double[,])a.Clone();
            var e = new double[n];
            e[c] = 1;
            var x = Solve(m, e);
            if (x is null) return null;
            for (int r = 0; r < n; r++) inv[r, c] = x[r];
        }
        return inv;
    }

    /// <summary>Eigenvalues (ascending) and eigenvectors (columns) of a symmetric 3x3 matrix, by Jacobi rotations.</summary>
    public static (double[] Values, double[,] Vectors) SymmetricEigen3(double[,] s)
    {
        var a = (double[,])s.Clone();
        var v = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        for (int sweep = 0; sweep < 50; sweep++)
        {
            double off = a[0, 1] * a[0, 1] + a[0, 2] * a[0, 2] + a[1, 2] * a[1, 2];
            if (off < 1e-30) break;
            for (int p = 0; p < 2; p++)
                for (int q = p + 1; q < 3; q++)
                {
                    if (Math.Abs(a[p, q]) < 1e-300) continue;
                    double theta = (a[q, q] - a[p, p]) / (2 * a[p, q]);
                    double t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
                    if (theta == 0) t = 1;
                    double c = 1 / Math.Sqrt(t * t + 1), sn = t * c;
                    for (int k = 0; k < 3; k++)
                    {
                        double akp = a[k, p], akq = a[k, q];
                        a[k, p] = c * akp - sn * akq;
                        a[k, q] = sn * akp + c * akq;
                    }
                    for (int k = 0; k < 3; k++)
                    {
                        double apk = a[p, k], aqk = a[q, k];
                        a[p, k] = c * apk - sn * aqk;
                        a[q, k] = sn * apk + c * aqk;
                    }
                    for (int k = 0; k < 3; k++)
                    {
                        double vkp = v[k, p], vkq = v[k, q];
                        v[k, p] = c * vkp - sn * vkq;
                        v[k, q] = sn * vkp + c * vkq;
                    }
                }
        }
        var order = new[] { 0, 1, 2 }.OrderBy(i => a[i, i]).ToArray();
        var values = order.Select(i => a[i, i]).ToArray();
        var vectors = new double[3, 3];
        for (int c = 0; c < 3; c++)
            for (int r = 0; r < 3; r++) vectors[r, c] = v[r, order[c]];
        return (values, vectors);
    }
}
