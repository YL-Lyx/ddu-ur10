using DDU.UR10.Core.Kinematics;

namespace DDU.UR10.Core.Teleop;

/// <summary>One limit near a point: n points toward the violation, D = distance left (m, negative when past it).</summary>
public readonly record struct Constraint(string Label, int Point, V3 N, double D);

/// <summary>
/// The cell's limits applied to every velocity command: port of cell_limits.py (teleop_spec section 3).
/// Close to a limit the speed toward it is at most (distance left) / TAU, so the arm brakes and stops at the limit;
/// moving away or along it stays free. Outside a limit already, the arm may only go back.
/// floor = false as in the ROS gamepad: no table height, no bottom of the workspace.
/// </summary>
public sealed class CellLimits
{
    public const double ToolClearMm = 15, WristClearMm = 60, LinkClearMm = 90;
    public const double Far = 0.5;   // m: a limit further away cannot be reached within one command
    public const double Tau = 0.4;   // s

    static readonly int[] ToolPoints = [ArmPoints.Tcp, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17];
    static readonly int[] WristPoints = [ArmPoints.Flange, ArmPoints.Wrist3];
    static readonly int[] LinkPoints = [ArmPoints.Wrist2, ArmPoints.Wrist1, ArmPoints.Elbow];

    sealed record LimitBox(string Name, V3 Lo, V3 Hi, int[] Points);

    readonly List<LimitBox> boxes = [];
    readonly V3 wsLo, wsHi;
    readonly (double Lo, double Hi)[] qlim;

    public double TcpZ { get; }
    public double? MaxTilt { get; }
    public IReadOnlyList<string> ObjectNames { get; }
    public bool HasSafetyLimits => MaxTilt is not null;

    /// <summary>Limits from a cell: its objects always, its safety limits when present (null = simulation rules).</summary>
    public CellLimits(CellConfig cell, bool useSafetyLimits = true)
        : this(cell.Objects.Select(o => { var (lo, hi) = o.ToMetres(); return (o.Name, lo, hi); }).ToList(),
               useSafetyLimits ? cell.Limits : null, cell.TcpZMm / 1000)
    {
    }

    public CellLimits(IReadOnlyList<(string Name, V3 Lo, V3 Hi)> objects, SafetyLimits? safety, double tcpZ = 0.1875)
    {
        TcpZ = tcpZ;
        const double mm = 0.001;
        foreach (var (name, lo, hi) in objects)
        {
            boxes.Add(new LimitBox(name, lo - Grow(ToolClearMm), hi + Grow(ToolClearMm), ToolPoints));
            boxes.Add(new LimitBox(name, lo - Grow(WristClearMm), hi + Grow(WristClearMm), WristPoints));
            boxes.Add(new LimitBox(name, lo - Grow(LinkClearMm), hi + Grow(LinkClearMm), LinkPoints));
        }
        ObjectNames = objects.Select(o => o.Name).ToList();
        if (safety is null)
        {
            wsLo = new V3(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity);
            wsHi = new V3(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
            qlim = Enumerable.Repeat((double.NegativeInfinity, double.PositiveInfinity), 6).ToArray();
            MaxTilt = null;
            return;
        }
        double m = safety.MarginMm * mm;
        wsLo = new V3(safety.WorkspaceXMm[0] * mm + m, safety.WorkspaceYMm[0] * mm + m, double.NegativeInfinity);   // floor = false
        wsHi = new V3(safety.WorkspaceXMm[1] * mm - m, safety.WorkspaceYMm[1] * mm - m, safety.WorkspaceZMm[1] * mm - m);
        foreach (var k in safety.KeepOut)
        {
            var lo = new V3(k.XMm[0], k.YMm[0], k.ZMm[0]) * mm - new V3(m, m, m);
            var hi = new V3(k.XMm[1], k.YMm[1], k.ZMm[1]) * mm + new V3(m, m, m);
            int[] pts = k.Points.Select(p => Array.IndexOf(ArmPoints.Names, p)).Where(i => i >= 0).ToArray();
            boxes.Add(new LimitBox(k.Name, lo, hi, pts));
        }
        MaxTilt = safety.MaxTiltDeg * Math.PI / 180;
        qlim = safety.JointLimitsDeg.Select(j => (j[0] * Math.PI / 180, j[1] * Math.PI / 180)).ToArray();

        static V3 Grow(double c) => new(c * mm, c * mm, c * mm);
    }

    /// <summary>Boxes as drawn: (name, lo, hi) of the cell objects, unique, in metres (for display).</summary>
    public IEnumerable<(string Name, V3 Lo, V3 Hi)> KeepOutBoxes() =>
        boxes.Where(b => b.Points != ToolPoints && b.Points != WristPoints && b.Points != LinkPoints).Select(b => (b.Name, b.Lo, b.Hi));

    public static double Allow(double d) => Math.Max(d, 0) / Tau;

    /// <summary>Angle between the tool z axis and straight down.</summary>
    public static double Tilt(in Pose tcp) => Math.Acos(Math.Clamp(-tcp.R22, -1, 1));

    /// <summary>Limits closer than far to the points (port of constraints()).</summary>
    public List<Constraint> Constraints(V3[] p, double far = Far)
    {
        var output = new List<Constraint>();
        for (int k = 0; k < ArmPoints.Count; k++)
        {
            if (k >= ArmPoints.Body0) continue;          // housing corners: only the cell objects
            if (k >= ArmPoints.Jaw0) continue;           // jaws: only the floor, which is off (floor = false)
            for (int i = 0; i < 3; i++)
            {
                if (wsHi[i] - p[k][i] < far) output.Add(new Constraint("workspace", k, V3.Axis(i), wsHi[i] - p[k][i]));
                if (p[k][i] - wsLo[i] < far) output.Add(new Constraint("workspace", k, -V3.Axis(i), p[k][i] - wsLo[i]));
            }
        }
        foreach (var b in boxes)
        {
            foreach (int k in b.Points)
            {
                var pk = p[k];
                var diff = pk - V3.Clamp(pk, b.Lo, b.Hi);
                double dist = diff.Length;
                if (dist >= far) continue;
                if (dist > 1e-9)
                {
                    output.Add(new Constraint(b.Name, k, -diff / dist, dist));
                }
                else
                {
                    // inside: the way out is the nearest face
                    Span<double> depth = [pk.X - b.Lo.X, pk.Y - b.Lo.Y, pk.Z - b.Lo.Z, b.Hi.X - pk.X, b.Hi.Y - pk.Y, b.Hi.Z - pk.Z];
                    int i = 0;
                    for (int j = 1; j < 6; j++) if (depth[j] < depth[i]) i = j;
                    var nOut = i < 3 ? -V3.Axis(i % 3) : V3.Axis(i % 3);
                    output.Add(new Constraint(b.Name, k, -nOut, -depth[i]));
                }
            }
        }
        return output;
    }

    /// <summary>
    /// TCP velocity v and angular velocity w (base frame) → the part allowed here, and the limits that cut it
    /// (port of limit_twist()).
    /// </summary>
    public (V3 V, V3 W, SortedSet<string> Hits) LimitTwist(ReadOnlySpan<double> q, V3 v, V3 w)
    {
        var jac = new ArmJacobian(q, TcpZ);
        var hit = new SortedSet<string>(StringComparer.Ordinal);
        var p = jac.P;
        // tilt: the tool axis may turn away from straight down only up to max_tilt
        if (MaxTilt is double maxTilt)
        {
            var a = ArmPoints.ZAxisOf(jac.TcpPose);
            var m = a.Cross(new V3(0, 0, -1));
            double sm = m.Length;
            if (sm > 1e-6)
            {
                double rate = -w.Dot(m) / sm;
                double ok = Allow(maxTilt - Tilt(jac.TcpPose));
                if (rate > ok)
                {
                    w += (rate - ok) * m / sm;
                    hit.Add("tilt");
                }
            }
        }
        // points that move with the tool: take away only the part of v that goes past the limit
        var all = Constraints(p);
        var rigid = all.Where(c => ArmPoints.IsRigid(c.Point)).ToList();
        for (int pass = 0; pass < 3; pass++)
        {
            foreach (var c in rigid)
            {
                double u = c.N.Dot(v + w.Cross(p[c.Point] - p[ArmPoints.Tcp]));
                if (u > Allow(c.D) + 1e-9)
                {
                    v -= (u - Allow(c.D)) * c.N;
                    hit.Add(c.Label);
                }
            }
        }
        // the other points and the joints: slow the whole command down
        Span<double> twist = [v.X, v.Y, v.Z, w.X, w.Y, w.Z];
        Span<double> qd = stackalloc double[6];
        Mat.DampedLeastSquares(jac.J, twist, 1e-4, qd);
        double s = 1;
        foreach (var c in all)
        {
            if (ArmPoints.IsRigid(c.Point)) continue;
            double u = c.N.Dot(jac.PointVelocity(c.Point, qd));
            if (u > Allow(c.D) + 1e-9)
            {
                s = Math.Min(s, Allow(c.D) / u);
                hit.Add(c.Label);
            }
        }
        for (int i = 0; i < 6; i++)
        {
            var (lo, hi) = qlim[i];
            foreach (var (u, d) in new[] { (qd[i], hi - q[i]), (-qd[i], q[i] - lo) })
            {
                if (u > Allow(d) + 1e-9)
                {
                    s = Math.Min(s, Allow(d) / u);
                    hit.Add($"joint {i + 1} limit");
                }
            }
        }
        return (s * v, s * w, hit);
    }

    /// <summary>
    /// Joint speeds → a scale 0..1 so that no point goes past a limit (port of limit_joints()).
    /// toPose: a joint move to a pose inside the limits (home); the tool may tilt on the way and limits the arm is
    /// already past do not hold it back.
    /// </summary>
    public (double Scale, SortedSet<string> Hits) LimitJoints(ReadOnlySpan<double> q, ReadOnlySpan<double> qd, bool toPose, ArmJacobian? jac = null)
    {
        jac ??= new ArmJacobian(q, TcpZ);
        double s = 1;
        var hit = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var c in Constraints(jac.P))
        {
            if (toPose && c.D < 0) continue;
            double u = c.N.Dot(jac.PointVelocity(c.Point, qd));
            if (u > Allow(c.D) + 1e-9)
            {
                s = Math.Min(s, Allow(c.D) / u);
                hit.Add(c.Label);
            }
        }
        for (int i = 0; i < 6; i++)
        {
            var (lo, hi) = qlim[i];
            foreach (var (u, d) in new[] { (qd[i], hi - q[i]), (-qd[i], q[i] - lo) })
            {
                if (u > Allow(d) + 1e-9 && !(toPose && d < 0))
                {
                    s = Math.Min(s, Allow(d) / u);
                    hit.Add($"joint {i + 1} limit");
                }
            }
        }
        if (!toPose && MaxTilt is double maxTilt)
        {
            var a = ArmPoints.ZAxisOf(jac.TcpPose);
            var m = a.Cross(new V3(0, 0, -1));
            double sm = m.Length;
            if (sm > 1e-6)
            {
                double rate = -jac.AngularVelocity(qd).Dot(m) / sm;
                double ok = Allow(maxTilt - Tilt(jac.TcpPose));
                if (rate > ok + 1e-9)
                {
                    s = Math.Min(s, ok / rate);
                    hit.Add("tilt");
                }
            }
        }
        return (Math.Max(0, s), hit);
    }

    /// <summary>Limits the arm is past right now (start-up message).</summary>
    public List<string> Violations(ReadOnlySpan<double> q)
    {
        var (p, tcp) = ArmPoints.Compute(q, TcpZ);
        var output = Constraints(p).Where(c => c.D < 0).Select(c => $"{c.Label} ({ArmPoints.Names[c.Point]})")
            .Distinct().Order(StringComparer.Ordinal).ToList();
        if (MaxTilt is double maxTilt && Tilt(tcp) > maxTilt) output.Add($"tilt {Tilt(tcp) * 180 / Math.PI:F0} deg");
        for (int i = 0; i < 6; i++)
            if (!(qlim[i].Lo <= q[i] && q[i] <= qlim[i].Hi)) output.Add($"joint {i + 1}");
        return output;
    }

    public string Describe()
    {
        string cell = ObjectNames.Count > 0
            ? $"cell objects: {string.Join(", ", ObjectNames)}; gripper keeps {ToolClearMm:F0} mm, arm {WristClearMm:F0}-{LinkClearMm:F0} mm"
            : "no cell objects";
        if (MaxTilt is null) return cell + "; no cell limits (simulation)";
        return $"{cell}; workspace x {wsLo.X * 1000:F0}..{wsHi.X * 1000:F0}, y {wsLo.Y * 1000:F0}..{wsHi.Y * 1000:F0}, z ..{wsHi.Z * 1000:F0} mm; " +
               $"tilt <= {MaxTilt.Value * 180 / Math.PI:F0} deg";
    }
}
