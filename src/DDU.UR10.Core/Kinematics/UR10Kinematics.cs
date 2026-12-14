namespace DDU.UR10.Core.Kinematics;

/// <summary>
/// Forward kinematics of the UR10 (CB3) with UR's nominal DH parameters, not a robot's own calibration.
/// Base frame = the controller's Base frame (pendant Base) = Rhino world in this plugin.
/// Flange = UR tool0 (the pendant TCP with all zeros). Units: metres and radians.
/// </summary>
public static class UR10Kinematics
{
    // UR10 nominal DH parameters (Universal Robots, "DH parameters for calculations of kinematics and dynamics").
    public const double D1 = 0.1273;
    public const double A2 = -0.612;
    public const double A3 = -0.5723;
    public const double D4 = 0.163941;
    public const double D5 = 0.1157;
    public const double D6 = 0.0922;

    static readonly double[] D = [D1, 0, 0, D4, D5, D6];
    static readonly double[] A = [0, A2, A3, 0, 0, 0];
    static readonly double[] Alpha = [Math.PI / 2, 0, 0, Math.PI / 2, -Math.PI / 2, 0];

    /// <summary>Flange (tool0) pose in the base frame for 6 joint angles in radians.</summary>
    public static Pose Forward(ReadOnlySpan<double> q)
    {
        CheckJoints(q);
        Pose t = Pose.Identity;
        for (int i = 0; i < 6; i++) t = t.Multiply(Link(i, q[i]));
        return t;
    }

    /// <summary>
    /// Base frame and the frames after each of the 6 joints (7 poses; the last one is the flange).
    /// Used to place link meshes.
    /// </summary>
    public static Pose[] ForwardAll(ReadOnlySpan<double> q)
    {
        CheckJoints(q);
        var frames = new Pose[7];
        frames[0] = Pose.Identity;
        for (int i = 0; i < 6; i++) frames[i + 1] = frames[i].Multiply(Link(i, q[i]));
        return frames;
    }

    /// <summary>DH link transform: Rz(theta) * Tz(d) * Tx(a) * Rx(alpha).</summary>
    static Pose Link(int i, double theta)
    {
        double ct = Math.Cos(theta), st = Math.Sin(theta);
        double ca = Math.Cos(Alpha[i]), sa = Math.Sin(Alpha[i]);
        return new Pose(
            ct, -st * ca, st * sa,
            st, ct * ca, -ct * sa,
            0, sa, ca,
            A[i] * ct, A[i] * st, D[i]);
    }

    static void CheckJoints(ReadOnlySpan<double> q)
    {
        if (q.Length != 6) throw new ArgumentException("The UR10 has 6 joints.", nameof(q));
        foreach (double v in q)
            if (!double.IsFinite(v)) throw new ArgumentException("Joint angles must be finite.", nameof(q));
    }
}
