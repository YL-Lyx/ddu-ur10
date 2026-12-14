namespace DDU.UR10.Core.Kinematics;

/// <summary>
/// A rigid transform in metres: rotation matrix (row-major, R[row, column]) plus translation.
/// Rhino-free; the GH layer converts it to a Plane in document units.
/// </summary>
public readonly struct Pose
{
    public readonly double R00, R01, R02, R10, R11, R12, R20, R21, R22;
    public readonly double X, Y, Z;

    public Pose(double r00, double r01, double r02,
                double r10, double r11, double r12,
                double r20, double r21, double r22,
                double x, double y, double z)
    {
        R00 = r00; R01 = r01; R02 = r02;
        R10 = r10; R11 = r11; R12 = r12;
        R20 = r20; R21 = r21; R22 = r22;
        X = x; Y = y; Z = z;
    }

    public static Pose Identity => new(1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0);

    public static Pose Translation(double x, double y, double z) => new(1, 0, 0, 0, 1, 0, 0, 0, 1, x, y, z);

    /// <summary>The frame's x axis (first column of R).</summary>
    public (double X, double Y, double Z) XAxis => (R00, R10, R20);

    /// <summary>The frame's y axis (second column of R).</summary>
    public (double X, double Y, double Z) YAxis => (R01, R11, R21);

    /// <summary>The frame's z axis (third column of R).</summary>
    public (double X, double Y, double Z) ZAxis => (R02, R12, R22);

    /// <summary>this * other: apply <paramref name="other"/> in this frame.</summary>
    public Pose Multiply(in Pose b) => new(
        R00 * b.R00 + R01 * b.R10 + R02 * b.R20, R00 * b.R01 + R01 * b.R11 + R02 * b.R21, R00 * b.R02 + R01 * b.R12 + R02 * b.R22,
        R10 * b.R00 + R11 * b.R10 + R12 * b.R20, R10 * b.R01 + R11 * b.R11 + R12 * b.R21, R10 * b.R02 + R11 * b.R12 + R12 * b.R22,
        R20 * b.R00 + R21 * b.R10 + R22 * b.R20, R20 * b.R01 + R21 * b.R11 + R22 * b.R21, R20 * b.R02 + R21 * b.R12 + R22 * b.R22,
        R00 * b.X + R01 * b.Y + R02 * b.Z + X,
        R10 * b.X + R11 * b.Y + R12 * b.Z + Y,
        R20 * b.X + R21 * b.Y + R22 * b.Z + Z);

    public static Pose operator *(in Pose a, in Pose b) => a.Multiply(b);

    /// <summary>Inverse of a rigid transform.</summary>
    public Pose Inverse() => new(
        R00, R10, R20,
        R01, R11, R21,
        R02, R12, R22,
        -(R00 * X + R10 * Y + R20 * Z),
        -(R01 * X + R11 * Y + R21 * Z),
        -(R02 * X + R12 * Y + R22 * Z));

    /// <summary>
    /// From a UR pose p[x, y, z, rx, ry, rz]: metres and a rotation vector (axis * angle, radians), as the pendant
    /// and RTDE actual_TCP_pose report it.
    /// </summary>
    public static Pose FromUrPose(ReadOnlySpan<double> p)
    {
        if (p.Length != 6) throw new ArgumentException("A UR pose has 6 values.", nameof(p));
        double rx = p[3], ry = p[4], rz = p[5];
        double angle = Math.Sqrt(rx * rx + ry * ry + rz * rz);
        if (angle < 1e-12) return Translation(p[0], p[1], p[2]);
        double kx = rx / angle, ky = ry / angle, kz = rz / angle;
        double c = Math.Cos(angle), s = Math.Sin(angle), v = 1 - c;
        return new Pose(
            kx * kx * v + c, kx * ky * v - kz * s, kx * kz * v + ky * s,
            kx * ky * v + kz * s, ky * ky * v + c, ky * kz * v - kx * s,
            kx * kz * v - ky * s, ky * kz * v + kx * s, kz * kz * v + c,
            p[0], p[1], p[2]);
    }

    /// <summary>To a UR pose [x, y, z, rx, ry, rz] (rotation vector with angle in [0, pi]).</summary>
    public double[] ToUrPose()
    {
        double trace = R00 + R11 + R22;
        double cos = Math.Clamp((trace - 1) / 2, -1, 1);
        double angle = Math.Acos(cos);
        double rx, ry, rz;
        if (angle < 1e-12)
        {
            rx = ry = rz = 0;
        }
        else if (Math.PI - angle < 1e-6)
        {
            // Near 180 degrees: axis from the diagonal, sign fixed by the largest component.
            double xx = Math.Sqrt(Math.Max(0, (R00 + 1) / 2));
            double yy = Math.Sqrt(Math.Max(0, (R11 + 1) / 2));
            double zz = Math.Sqrt(Math.Max(0, (R22 + 1) / 2));
            if (xx >= yy && xx >= zz) { yy = Math.CopySign(yy, R01); zz = Math.CopySign(zz, R02); }
            else if (yy >= zz) { xx = Math.CopySign(xx, R01); zz = Math.CopySign(zz, R12); }
            else { xx = Math.CopySign(xx, R02); yy = Math.CopySign(yy, R12); }
            double n = Math.Sqrt(xx * xx + yy * yy + zz * zz);
            rx = xx / n * angle; ry = yy / n * angle; rz = zz / n * angle;
        }
        else
        {
            double k = angle / (2 * Math.Sin(angle));
            rx = (R21 - R12) * k; ry = (R02 - R20) * k; rz = (R10 - R01) * k;
        }
        return [X, Y, Z, rx, ry, rz];
    }

    /// <summary>Distance between the origins, in metres.</summary>
    public double DistanceTo(in Pose other)
    {
        double dx = X - other.X, dy = Y - other.Y, dz = Z - other.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>Rotation angle between the two orientations, in radians.</summary>
    public double AngleTo(in Pose other)
    {
        Pose d = Inverse().Multiply(other);
        return Math.Acos(Math.Clamp((d.R00 + d.R11 + d.R22 - 1) / 2, -1, 1));
    }

    public override string ToString() =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Pose(x={X:F6}, y={Y:F6}, z={Z:F6})");
}
