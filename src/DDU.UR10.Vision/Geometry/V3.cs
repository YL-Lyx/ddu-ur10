using DDU.UR10.Core.Kinematics;

namespace DDU.UR10.Vision.Geometry;

/// <summary>A 3D vector or point, metres in the robot base frame unless a comment says otherwise.</summary>
public readonly record struct V3(double X, double Y, double Z)
{
    public static readonly V3 Zero = new(0, 0, 0);
    public static readonly V3 UnitX = new(1, 0, 0);
    public static readonly V3 UnitY = new(0, 1, 0);
    public static readonly V3 UnitZ = new(0, 0, 1);

    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static V3 operator -(V3 a) => new(-a.X, -a.Y, -a.Z);
    public static V3 operator *(V3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static V3 operator *(double s, V3 a) => new(a.X * s, a.Y * s, a.Z * s);
    public static V3 operator /(V3 a, double s) => new(a.X / s, a.Y / s, a.Z / s);

    public double Dot(V3 b) => X * b.X + Y * b.Y + Z * b.Z;

    public V3 Cross(V3 b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);

    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);

    public V3 Unit()
    {
        double l = Length;
        return l > 0 ? this / l : this;
    }

    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);

    public override string ToString() =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"({X:0.######}, {Y:0.######}, {Z:0.######})");
}

/// <summary>Point and direction helpers for <see cref="Pose"/>.</summary>
public static class PoseMath
{
    public static V3 Origin(this in Pose p) => new(p.X, p.Y, p.Z);

    public static V3 AxisX(this in Pose p) => new(p.R00, p.R10, p.R20);

    public static V3 AxisY(this in Pose p) => new(p.R01, p.R11, p.R21);

    public static V3 AxisZ(this in Pose p) => new(p.R02, p.R12, p.R22);

    /// <summary>A point given in the pose's own frame, in the parent frame.</summary>
    public static V3 Apply(this in Pose p, V3 v) => new(
        p.R00 * v.X + p.R01 * v.Y + p.R02 * v.Z + p.X,
        p.R10 * v.X + p.R11 * v.Y + p.R12 * v.Z + p.Y,
        p.R20 * v.X + p.R21 * v.Y + p.R22 * v.Z + p.Z);

    /// <summary>A direction given in the pose's own frame, in the parent frame.</summary>
    public static V3 Rotate(this in Pose p, V3 v) => new(
        p.R00 * v.X + p.R01 * v.Y + p.R02 * v.Z,
        p.R10 * v.X + p.R11 * v.Y + p.R12 * v.Z,
        p.R20 * v.X + p.R21 * v.Y + p.R22 * v.Z);

    /// <summary>A direction given in the parent frame, in the pose's own frame.</summary>
    public static V3 RotateBack(this in Pose p, V3 v) => new(
        p.R00 * v.X + p.R10 * v.Y + p.R20 * v.Z,
        p.R01 * v.X + p.R11 * v.Y + p.R21 * v.Z,
        p.R02 * v.X + p.R12 * v.Y + p.R22 * v.Z);

    /// <summary>A point given in the parent frame, in the pose's own frame.</summary>
    public static V3 ApplyBack(this in Pose p, V3 v) => p.RotateBack(v - p.Origin());

    /// <summary>A pose from an origin and the X and Y directions (Y is made perpendicular to X).</summary>
    public static Pose FromAxes(V3 origin, V3 x, V3 y)
    {
        x = x.Unit();
        var z = x.Cross(y).Unit();
        y = z.Cross(x);
        return new Pose(x.X, y.X, z.X, x.Y, y.Y, z.Y, x.Z, y.Z, z.Z, origin.X, origin.Y, origin.Z);
    }

    /// <summary>Rotation about a unit axis through the origin, angle in radians (right hand).</summary>
    public static Pose Rotation(V3 axis, double angle)
    {
        var k = axis.Unit() * angle;
        return Pose.FromUrPose([0, 0, 0, k.X, k.Y, k.Z]);
    }

    /// <summary>The pose with its origin replaced.</summary>
    public static Pose WithOrigin(this in Pose p, V3 o) =>
        new(p.R00, p.R01, p.R02, p.R10, p.R11, p.R12, p.R20, p.R21, p.R22, o.X, o.Y, o.Z);

    /// <summary>The rotation part only.</summary>
    public static Pose RotationOnly(this in Pose p) => p.WithOrigin(V3.Zero);

    /// <summary>The rotation vector (axis times angle, radians) of the rotation part.</summary>
    public static V3 RotationVector(this in Pose p)
    {
        var u = p.ToUrPose();
        return new V3(u[3], u[4], u[5]);
    }
}
