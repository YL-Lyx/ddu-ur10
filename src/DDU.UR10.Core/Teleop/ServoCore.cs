namespace DDU.UR10.Core.Teleop;

/// <summary>Servo status codes, the same numbers MoveIt Servo used (the escape logic depends on 2, 5 and 6).</summary>
public enum ServoStatus
{
    Ok = 0,
    ApproachingSingularity = 1,
    HaltSingularity = 2,
    LeavingSingularity = 3,
    ApproachingCollision = 4,
    HaltCollision = 5,
    JointBound = 6,
}

/// <summary>
/// The part of MoveIt Servo the teleop relies on (teleop_spec 4.3), per control cycle:
/// TCP twist → joint speeds with the TCP Jacobian (turning about the TCP is built in), singularity slow-down and halt
/// with MoveIt's condition-number rule (100 / 200, leaving multiplier 2) at tool0, joint position bounds (0.1 rad margin
/// to ±2π, elbow ±π: all joints halt when one moves into it), joint speed limits (120/120/180/180/180/180 deg/s,
/// uniform scaling) and a 5 rad/s² acceleration limit on the output, also when stopping.
/// Not reproduced: Servo's 10 mm collision check (the cell limits keep 15/60/90 mm; status 5 is never reported).
/// </summary>
public sealed class ServoCore
{
    public const double LowerSingularity = 100, HardSingularity = 200, LeavingMultiplier = 2, SingularityStep = 0.01;
    public const double BoundMargin = 0.1;
    public const double AccelLimit = 5.0;
    public const double MaxLinear = 0.6, MaxAngular = 0.3;

    public static readonly double[] VelocityLimits =
        [120 * Math.PI / 180, 120 * Math.PI / 180, Math.PI, Math.PI, Math.PI, Math.PI];
    public static readonly double[] PositionLimits = [2 * Math.PI, 2 * Math.PI, Math.PI, 2 * Math.PI, 2 * Math.PI, 2 * Math.PI];

    readonly double[] output = new double[6];

    public ServoStatus Status { get; private set; } = ServoStatus.Ok;
    public double ConditionNumber { get; private set; }

    /// <summary>The last joint speeds sent (after the acceleration limit).</summary>
    public ReadOnlySpan<double> Output => output;

    public bool IsMoving => output.Any(v => Math.Abs(v) > 1e-6);

    public void Reset()
    {
        Array.Clear(output);
        Status = ServoStatus.Ok;
    }

    /// <summary>Twist mode: TCP velocity v and angular velocity w in the base frame → joint speeds for this cycle.</summary>
    public double[] Twist(ReadOnlySpan<double> q, V3 v, V3 w, double tcpZ, double dt)
    {
        if (v.Length > MaxLinear) v *= MaxLinear / v.Length;
        if (w.Length > MaxAngular) w *= MaxAngular / w.Length;

        var tcp = new ArmJacobian(q, tcpZ);
        Span<double> x = [v.X, v.Y, v.Z, w.X, w.Y, w.Z];
        var qd = new double[6];
        if (!Mat.Solve(tcp.J, x, qd)) Mat.DampedLeastSquares(tcp.J, x, 1e-6, qd);

        // singularity rule at tool0, with the tool0 twist
        var flange = tcpZ == 0 ? tcp : new ArmJacobian(q, 0);
        var vTool0 = v + w.Cross(flange.P[ArmPoints.Tcp] - tcp.P[ArmPoints.Tcp]);
        double[] dx = [vTool0.X, vTool0.Y, vTool0.Z, w.X, w.Y, w.Z];
        double scale = SingularityScale(q, flange.J, dx, out var status);
        for (int i = 0; i < 6; i++) qd[i] *= scale;
        Status = status;
        return Finish(q, qd, dt);
    }

    /// <summary>Joint-jog mode (home, backing out): joint speeds → joint speeds for this cycle.</summary>
    public double[] Jog(ReadOnlySpan<double> q, ReadOnlySpan<double> qdWanted, double dt)
    {
        Status = ServoStatus.Ok;
        return Finish(q, qdWanted.ToArray(), dt);
    }

    /// <summary>No command: decelerate to zero within the acceleration limit.</summary>
    public double[] Halt(double dt)
    {
        var zero = new double[6];
        return Smooth(zero, dt);
    }

    double[] Finish(ReadOnlySpan<double> q, double[] qd, double dt)
    {
        // joint position bounds: halt all joints when one moves into the margin toward its bound
        for (int i = 0; i < 6; i++)
        {
            double lim = PositionLimits[i];
            if ((qd[i] > 0 && q[i] > lim - BoundMargin) || (qd[i] < 0 && q[i] < -lim + BoundMargin))
            {
                Status = ServoStatus.JointBound;
                Array.Clear(qd);
                break;
            }
        }
        // joint speed limits, uniform
        double k = 1;
        for (int i = 0; i < 6; i++)
            if (Math.Abs(qd[i]) > VelocityLimits[i]) k = Math.Min(k, VelocityLimits[i] / Math.Abs(qd[i]));
        if (k < 1) for (int i = 0; i < 6; i++) qd[i] *= k;
        return Smooth(qd, dt);
    }

    double[] Smooth(double[] target, double dt)
    {
        // acceleration limit: scale the whole change so no joint changes faster than AccelLimit
        double maxStep = AccelLimit * Math.Max(dt, 1e-4);
        double biggest = 0;
        for (int i = 0; i < 6; i++) biggest = Math.Max(biggest, Math.Abs(target[i] - output[i]));
        double f = biggest > maxStep ? maxStep / biggest : 1;
        for (int i = 0; i < 6; i++) output[i] += f * (target[i] - output[i]);
        for (int i = 0; i < 6; i++) if (Math.Abs(output[i]) < 1e-12) output[i] = 0;
        return (double[])output.Clone();
    }

    /// <summary>MoveIt Servo's singularity rule (teleop_spec 4.2 step 4).</summary>
    public double SingularityScale(ReadOnlySpan<double> q, double[,] j0, double[] dx, out ServoStatus status)
    {
        status = ServoStatus.Ok;
        var (s, u, v) = Mat.Svd(j0);
        double ini = s[5] > 1e-12 ? s[0] / s[5] : double.PositiveInfinity;
        ConditionNumber = ini;
        if (double.IsInfinity(ini))
        {
            status = ServoStatus.HaltSingularity;
            return 0;
        }
        // test vector: last column of U, scaled, through the pseudo-inverse
        var toward = new double[6];
        for (int r = 0; r < 6; r++) toward[r] = u[r, 5];
        var step = new double[6];
        for (int c = 0; c < 6; c++)
        {
            // pinv = V S^-1 U^T
            double sum = 0;
            for (int k = 0; k < 6; k++)
            {
                if (s[k] < 1e-12) continue;
                double ut = 0;
                for (int r = 0; r < 6; r++) ut += u[r, k] * toward[r] * SingularityStep;
                sum += v[c, k] * ut / s[k];
            }
            step[c] = sum;
        }
        Span<double> q2 = stackalloc double[6];
        for (int i = 0; i < 6; i++) q2[i] = q[i] + step[i];
        var j2 = new ArmJacobian(q2, 0).J;
        var (s2, _, _) = Mat.Svd(j2);
        double newCond = s2[5] > 1e-12 ? s2[0] / s2[5] : double.PositiveInfinity;
        if (!(newCond > ini)) for (int r = 0; r < 6; r++) toward[r] = -toward[r];   // kappa does not grow: flip

        double dot = 0;
        for (int r = 0; r < 6; r++) dot += toward[r] * dx[r];
        bool approaching = dot > 0;
        double upper = approaching
            ? HardSingularity
            : (HardSingularity - LowerSingularity) * LeavingMultiplier + LowerSingularity;
        if (ini >= HardSingularity)
        {
            status = ServoStatus.HaltSingularity;
            return 0;
        }
        if (ini > LowerSingularity && ini < upper)
        {
            status = approaching ? ServoStatus.ApproachingSingularity : ServoStatus.LeavingSingularity;
            return 1 - (ini - LowerSingularity) / (upper - LowerSingularity);
        }
        return 1;
    }

    public static string Describe(ServoStatus s) => s switch
    {
        ServoStatus.Ok => "ok",
        ServoStatus.ApproachingSingularity => "slowing down: close to a singularity",
        ServoStatus.HaltSingularity => "stopped: singularity (push another way to back out)",
        ServoStatus.LeavingSingularity => "slowing down: leaving a singularity",
        ServoStatus.ApproachingCollision => "slowing down: close to a collision",
        ServoStatus.HaltCollision => "stopped: collision (push another way to back out)",
        ServoStatus.JointBound => "stopped: joint limit (push another way to back out)",
        _ => s.ToString(),
    };
}
