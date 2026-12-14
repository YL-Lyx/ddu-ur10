namespace DDU.UR10.Core.Teleop;

/// <summary>A 3-vector of doubles (metres, m/s or rad/s).</summary>
public readonly record struct V3(double X, double Y, double Z)
{
    public static readonly V3 Zero = new(0, 0, 0);
    public static readonly V3 UnitX = new(1, 0, 0);
    public static readonly V3 UnitY = new(0, 1, 0);
    public static readonly V3 UnitZ = new(0, 0, 1);

    public double this[int i] => i switch { 0 => X, 1 => Y, 2 => Z, _ => throw new IndexOutOfRangeException() };

    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static V3 operator -(V3 a) => new(-a.X, -a.Y, -a.Z);
    public static V3 operator *(double s, V3 a) => new(s * a.X, s * a.Y, s * a.Z);
    public static V3 operator *(V3 a, double s) => new(s * a.X, s * a.Y, s * a.Z);
    public static V3 operator /(V3 a, double s) => new(a.X / s, a.Y / s, a.Z / s);

    public double Dot(V3 b) => X * b.X + Y * b.Y + Z * b.Z;
    public V3 Cross(V3 b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public bool IsZero => X == 0 && Y == 0 && Z == 0;
    public double MaxAbs => Math.Max(Math.Abs(X), Math.Max(Math.Abs(Y), Math.Abs(Z)));

    public static V3 Axis(int i) => i switch { 0 => UnitX, 1 => UnitY, 2 => UnitZ, _ => throw new IndexOutOfRangeException() };
    public static V3 Min(V3 a, V3 b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
    public static V3 Max(V3 a, V3 b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
    public static V3 Clamp(V3 p, V3 lo, V3 hi) =>
        new(Math.Clamp(p.X, lo.X, hi.X), Math.Clamp(p.Y, lo.Y, hi.Y), Math.Clamp(p.Z, lo.Z, hi.Z));
}

/// <summary>Small dense linear algebra for 6-joint arms. Row-major double[,] matrices.</summary>
public static class Mat
{
    /// <summary>Solves A x = b by Gaussian elimination with partial pivoting. False if A is singular.</summary>
    public static bool Solve(double[,] a, ReadOnlySpan<double> b, Span<double> x)
    {
        int n = b.Length;
        var m = new double[n, n + 1];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) m[i, j] = a[i, j];
            m[i, n] = b[i];
        }
        for (int c = 0; c < n; c++)
        {
            int p = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[p, c])) p = r;
            if (Math.Abs(m[p, c]) < 1e-300) return false;
            if (p != c) for (int j = c; j <= n; j++) (m[p, j], m[c, j]) = (m[c, j], m[p, j]);
            for (int r = c + 1; r < n; r++)
            {
                double f = m[r, c] / m[c, c];
                if (f == 0) continue;
                for (int j = c; j <= n; j++) m[r, j] -= f * m[c, j];
            }
        }
        for (int i = n - 1; i >= 0; i--)
        {
            double s = m[i, n];
            for (int j = i + 1; j < n; j++) s -= m[i, j] * x[j];
            x[i] = s / m[i, i];
        }
        return true;
    }

    /// <summary>Damped least squares: x = J^T (J J^T + damping I)^-1 b (damping = lambda squared).</summary>
    public static void DampedLeastSquares(double[,] j, ReadOnlySpan<double> b, double damping, Span<double> x)
    {
        int rows = j.GetLength(0), cols = j.GetLength(1);
        var jjt = new double[rows, rows];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < rows; c++)
            {
                double s = 0;
                for (int k = 0; k < cols; k++) s += j[r, k] * j[c, k];
                jjt[r, c] = s + (r == c ? damping : 0);
            }
        Span<double> y = stackalloc double[rows];
        if (!Solve(jjt, b, y)) { x.Clear(); return; }
        for (int c = 0; c < cols; c++)
        {
            double s = 0;
            for (int r = 0; r < rows; r++) s += j[r, c] * y[r];
            x[c] = s;
        }
    }

    public static void Multiply(double[,] a, ReadOnlySpan<double> x, Span<double> y)
    {
        int rows = a.GetLength(0), cols = a.GetLength(1);
        for (int r = 0; r < rows; r++)
        {
            double s = 0;
            for (int c = 0; c < cols; c++) s += a[r, c] * x[c];
            y[r] = s;
        }
    }

    /// <summary>
    /// Singular value decomposition A = U S V^T of a square matrix by one-sided Jacobi rotations.
    /// Returns singular values in descending order with matching columns of U and V.
    /// </summary>
    public static (double[] S, double[,] U, double[,] V) Svd(double[,] a)
    {
        int n = a.GetLength(0);
        var u = (double[,])a.Clone();
        var v = new double[n, n];
        for (int i = 0; i < n; i++) v[i, i] = 1;
        for (int sweep = 0; sweep < 60; sweep++)
        {
            double off = 0;
            for (int p = 0; p < n - 1; p++)
                for (int q = p + 1; q < n; q++)
                {
                    double alpha = 0, beta = 0, gamma = 0;
                    for (int k = 0; k < n; k++)
                    {
                        alpha += u[k, p] * u[k, p];
                        beta += u[k, q] * u[k, q];
                        gamma += u[k, p] * u[k, q];
                    }
                    if (alpha == 0 || beta == 0) continue;
                    double c0 = Math.Abs(gamma) / Math.Sqrt(alpha * beta);
                    off = Math.Max(off, c0);
                    if (c0 < 1e-15) continue;
                    double zeta = (beta - alpha) / (2 * gamma);
                    double t = Math.Sign(zeta == 0 ? 1 : zeta) / (Math.Abs(zeta) + Math.Sqrt(1 + zeta * zeta));
                    double c = 1 / Math.Sqrt(1 + t * t), s = c * t;
                    for (int k = 0; k < n; k++)
                    {
                        double up = u[k, p], uq = u[k, q];
                        u[k, p] = c * up - s * uq;
                        u[k, q] = s * up + c * uq;
                        double vp = v[k, p], vq = v[k, q];
                        v[k, p] = c * vp - s * vq;
                        v[k, q] = s * vp + c * vq;
                    }
                }
            if (off < 1e-15) break;
        }
        var sv = new double[n];
        for (int j = 0; j < n; j++)
        {
            double norm = 0;
            for (int k = 0; k < n; k++) norm += u[k, j] * u[k, j];
            sv[j] = Math.Sqrt(norm);
            if (sv[j] > 1e-300) for (int k = 0; k < n; k++) u[k, j] /= sv[j];
        }
        // sort descending
        var order = Enumerable.Range(0, n).OrderByDescending(i => sv[i]).ToArray();
        var s2 = new double[n];
        var u2 = new double[n, n];
        var v2 = new double[n, n];
        for (int j = 0; j < n; j++)
        {
            s2[j] = sv[order[j]];
            for (int k = 0; k < n; k++)
            {
                u2[k, j] = u[k, order[j]];
                v2[k, j] = v[k, order[j]];
            }
        }
        return (s2, u2, v2);
    }
}
