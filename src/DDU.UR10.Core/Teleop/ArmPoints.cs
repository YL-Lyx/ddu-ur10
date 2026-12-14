using DDU.UR10.Core.Kinematics;

namespace DDU.UR10.Core.Teleop;

/// <summary>
/// The checked points of the arm and the gripper (port of cell_limits.py points / tcp_jacobian, teleop_spec 3.2–3.4).
/// Pendant base frame (= Rhino world), metres. Point order matters (the limit projection runs in this order):
/// elbow, wrist1, wrist2, wrist3, flange, tcp, jaw0..jaw3, body0..body7.
/// </summary>
public static class ArmPoints
{
    public const int Count = 18;
    public const int Elbow = 0, Wrist1 = 1, Wrist2 = 2, Wrist3 = 3, Flange = 4, Tcp = 5, Jaw0 = 6, Body0 = 10;

    public static readonly string[] Names =
    [
        "elbow", "wrist1", "wrist2", "wrist3", "flange", "tcp",
        "jaw0", "jaw1", "jaw2", "jaw3",
        "body0", "body1", "body2", "body3", "body4", "body5", "body6", "body7",
    ];

    /// <summary>Tips of the top jaws, fully open (widest case), TCP frame. Order: sx outer, sy inner.</summary>
    public static readonly V3[] JawTips =
    [
        new(-0.060, -0.015, 0.010), new(-0.060, 0.015, 0.010), new(0.060, -0.015, 0.010), new(0.060, 0.015, 0.010),
    ];

    /// <summary>EGH housing corners (114 x 87 mm, flange plane to 110 mm below it), TCP frame. Order: z, sx, sy.</summary>
    public static readonly V3[] Body = MakeBody();

    static V3[] MakeBody()
    {
        var b = new List<V3>();
        foreach (double z in new[] { -0.1875, -0.0775 })
            foreach (int sx in new[] { -1, 1 })
                foreach (int sy in new[] { -1, 1 })
                    b.Add(new V3(sx * 0.057, sy * 0.0435, z));
        return [.. b];
    }

    /// <summary>Points that move with the tool (wrist 3 lies on the tool axis).</summary>
    public static bool IsRigid(int k) => k >= Wrist3;

    /// <summary>Positions of all points and the TCP pose for joints q; tcpZ = flange-to-TCP distance along the flange z.</summary>
    public static (V3[] P, Pose TcpPose) Compute(ReadOnlySpan<double> q, double tcpZ)
    {
        var f = UR10Kinematics.ForwardAll(q);
        var tcp = f[6] * Pose.Translation(0, 0, tcpZ);
        var p = new V3[Count];
        p[Elbow] = Origin(f[2]);
        p[Wrist1] = Origin(f[3]);
        p[Wrist2] = Origin(f[4]);
        p[Wrist3] = Origin(f[5]);
        p[Flange] = Origin(f[6]);
        p[Tcp] = Origin(tcp);
        for (int i = 0; i < 4; i++) p[Jaw0 + i] = Transform(tcp, JawTips[i]);
        for (int i = 0; i < 8; i++) p[Body0 + i] = Transform(tcp, Body[i]);
        return (p, tcp);
    }

    public static V3 Origin(in Pose t) => new(t.X, t.Y, t.Z);

    public static V3 Transform(in Pose t, V3 v) => new(
        t.R00 * v.X + t.R01 * v.Y + t.R02 * v.Z + t.X,
        t.R10 * v.X + t.R11 * v.Y + t.R12 * v.Z + t.Y,
        t.R20 * v.X + t.R21 * v.Y + t.R22 * v.Z + t.Z);

    public static V3 ZAxisOf(in Pose t) => new(t.R02, t.R12, t.R22);
}

/// <summary>Numerical Jacobians at one joint configuration (forward differences, eps 1e-6, as cell_limits.py).</summary>
public sealed class ArmJacobian
{
    public const double Eps = 1e-6;

    /// <summary>6x6: joint speeds to (TCP velocity, angular velocity), base frame.</summary>
    public double[,] J { get; } = new double[6, 6];

    /// <summary>Point Jacobians, 3x6 each, in <see cref="ArmPoints.Names"/> order.</summary>
    public double[][,] Jp { get; } = new double[ArmPoints.Count][,];

    public V3[] P { get; }
    public Pose TcpPose { get; }

    public ArmJacobian(ReadOnlySpan<double> q, double tcpZ)
    {
        (P, TcpPose) = ArmPoints.Compute(q, tcpZ);
        for (int k = 0; k < ArmPoints.Count; k++) Jp[k] = new double[3, 6];
        Span<double> dq = stackalloc double[6];
        var r0 = TcpPose;
        for (int i = 0; i < 6; i++)
        {
            q.CopyTo(dq);
            dq[i] += Eps;
            var (p1, tcp1) = ArmPoints.Compute(dq, tcpZ);
            for (int k = 0; k < ArmPoints.Count; k++)
            {
                var d = (p1[k] - P[k]) / Eps;
                Jp[k][0, i] = d.X;
                Jp[k][1, i] = d.Y;
                Jp[k][2, i] = d.Z;
            }
            // dR = R1 R0^T; angular rate from its antisymmetric part
            var dr = Rot(tcp1).Multiply(Rot(r0).Inverse());
            J[3, i] = (dr.R21 - dr.R12) / (2 * Eps);
            J[4, i] = (dr.R02 - dr.R20) / (2 * Eps);
            J[5, i] = (dr.R10 - dr.R01) / (2 * Eps);
            J[0, i] = Jp[ArmPoints.Tcp][0, i];
            J[1, i] = Jp[ArmPoints.Tcp][1, i];
            J[2, i] = Jp[ArmPoints.Tcp][2, i];
        }
    }

    static Pose Rot(in Pose t) => new(t.R00, t.R01, t.R02, t.R10, t.R11, t.R12, t.R20, t.R21, t.R22, 0, 0, 0);

    /// <summary>Velocity of point k for joint speeds qd.</summary>
    public V3 PointVelocity(int k, ReadOnlySpan<double> qd)
    {
        var m = Jp[k];
        double x = 0, y = 0, z = 0;
        for (int i = 0; i < 6; i++)
        {
            x += m[0, i] * qd[i];
            y += m[1, i] * qd[i];
            z += m[2, i] * qd[i];
        }
        return new V3(x, y, z);
    }

    /// <summary>Angular velocity of the tool for joint speeds qd.</summary>
    public V3 AngularVelocity(ReadOnlySpan<double> qd)
    {
        double x = 0, y = 0, z = 0;
        for (int i = 0; i < 6; i++)
        {
            x += J[3, i] * qd[i];
            y += J[4, i] * qd[i];
            z += J[5, i] * qd[i];
        }
        return new V3(x, y, z);
    }

    /// <summary>Fastest of all checked points and gripper corners (m/s) for joint speeds qd (max_point_speed).</summary>
    public double MaxPointSpeed(ReadOnlySpan<double> qd)
    {
        double best = 0;
        for (int k = 0; k < ArmPoints.Count; k++) best = Math.Max(best, PointVelocity(k, qd).Length);
        return best;
    }
}
