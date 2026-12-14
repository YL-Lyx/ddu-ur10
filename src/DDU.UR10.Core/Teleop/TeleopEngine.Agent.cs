using System.Globalization;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Kinematics;

namespace DDU.UR10.Core.Teleop;

/// <summary>What an agent asked for: joint angles (a joint move) or a TCP pose in the robot base frame (a linear move).</summary>
public sealed record AgentMove
{
    /// <summary>Target joint angles, radians (joint move). Exactly one of Joints and Tcp is set.</summary>
    public double[]? Joints { get; init; }
    /// <summary>Target TCP pose in the robot base frame, metres (linear move).</summary>
    public Pose? Tcp { get; init; }
    /// <summary>Wanted speed, m/s; 0 = the session's current speed. Never faster than the session's speed.</summary>
    public double SpeedMps { get; init; }
    /// <summary>For the log: what the agent wanted ("home", the agent's reason).</summary>
    public string Label { get; init; } = "";
}

/// <summary>How an agent move ended. <see cref="Started"/> false: refused before anything moved.</summary>
public sealed record AgentMoveResult(bool Started, bool Reached, string Reason, double[]? Q, Pose? Tcp, double Seconds);

public sealed partial class TeleopEngine
{
    /// <summary>A move closer than this (joints, rad) counts as reached.</summary>
    public const double AgentJointTolerance = 0.0005;
    /// <summary>Linear moves: position (m) and orientation (rad) tolerances.</summary>
    public const double AgentPosTolerance = 0.0002, AgentRotTolerance = 0.002;
    /// <summary>An agent move that gets no closer for this long ends (a limit or the servo holds it).</summary>
    public const double AgentStuckSeconds = 2.0;

    AgentMove? agent;
    TaskCompletionSource<AgentMoveResult>? agentDone;
    long agentT0, agentDeadline, agentProgressT;
    double agentBest;
    double agentSpeed;
    double[]? lastQ;

    /// <summary>True while an agent move runs.</summary>
    public bool AgentActive => agent is not null;

    /// <summary>
    /// Starts an agent move, or says why not (null = started). Call under the session's lock. The move then runs in
    /// <see cref="Step"/> with the controller's limits and speed cap, and ends through <paramref name="done"/>.
    /// </summary>
    internal string? TryStartAgent(AgentMove m, TaskCompletionSource<AgentMoveResult> done, long now, double[]? q)
    {
        q ??= lastQ;
        if (agent is not null) return "another agent move is running; call robot_stop first";
        if (Locked.Length > 0) return "the robot is locked: " + Locked;
        if (q is null) return "no robot state yet";
        if (Motion != TeleopMotion.None) return "the arm is being driven from the controller";
        if (servo.IsMoving) return "the arm is still moving";
        if (RealLike)
        {
            if (!PadConnected) return "the controller must be connected in Rehearse and Real: it is the stop for agent moves";
            if (needsNeutral || armWaitL1)
                return "the robot program is not armed: release the sticks and press L1 once";
        }
        if ((m.Joints is null) == (m.Tcp is null)) return "give either joint angles or a TCP pose";
        if (m.Joints is { } j)
        {
            if (j.Length != 6 || j.Any(x => !double.IsFinite(x))) return "joint targets need 6 finite angles";
            for (int i = 0; i < 6; i++)
                if (Math.Abs(j[i]) > ServoCore.PositionLimits[i] - ServoCore.BoundMargin)
                    return $"{JointNames[i]} target {j[i] * 180 / Math.PI:F1} deg is past its range";
            if (Limits is not null && Limits.Violations(j) is { Count: > 0 } past)
                return "the target is past the cell limits: " + string.Join(", ", past);
        }
        else
        {
            var t = m.Tcp!.Value;
            if (!double.IsFinite(t.X + t.Y + t.Z + t.R00 + t.R11 + t.R22)) return "the TCP pose is not finite";
            double reach = Math.Sqrt(t.X * t.X + t.Y * t.Y);
            if (reach > 1.45 || Math.Abs(t.Z) > 1.6) return "the TCP pose is out of the UR10's reach";
        }
        agentSpeed = m.SpeedMps > 0 ? Math.Min(m.SpeedMps, Speed) : Speed;
        agent = m;
        agentDone = done;
        agentT0 = agentProgressT = now;
        agentBest = double.MaxValue;
        agentDeadline = now + Time.MonoClock.FromSeconds(Math.Min(300, 10 + 3 * Estimate(m, q)));
        hold = null;
        Motion = TeleopMotion.Agent;
        Log("info", string.Format(CultureInfo.InvariantCulture, "agent move{0}: {1}, at most {2:F0} mm/s",
            m.Label.Length > 0 ? " (" + m.Label + ")" : "", m.Joints is not null ? "joint move" : "linear move", agentSpeed * 1000));
        return null;
    }

    /// <summary>Ends the running agent move (any thread, under the session's lock). No effect without one.</summary>
    internal void AgentStop(string why, long now)
    {
        if (agent is not null) EndAgent(false, why, now);
    }

    /// <summary>Opens or closes the gripper for an agent; null = started, else why not.</summary>
    internal string? AgentGrip(GripperAction action)
    {
        if (Locked.Length > 0) return "the robot is locked: " + Locked;
        var g = Gripper;
        if (g is null) return "no gripper is connected to UR Teleop";
        if (Mode != TeleopMode.Real && g is EghGripper) return "the hardware gripper is disabled in simulation";
        if (!g.TryStart(action, out string reason)) return reason;
        Log("info", "agent: gripper " + (action == GripperAction.Close ? "close" : "open"));
        return null;
    }

    double Estimate(AgentMove m, double[] q)
    {
        if (m.Joints is { } j)
        {
            var jac = new ArmJacobian(q, TcpZ);
            double[] d = j.Select((x, i) => x - q[i]).ToArray();
            double unit = jac.MaxPointSpeed(d);           // metres the fastest point travels
            double jointTime = d.Max(Math.Abs) / Math.Max(1e-3, HomeSpeed);
            return Math.Max(unit / agentSpeedOr(m), jointTime);
        }
        var cur = UR10Kinematics.Forward(q) * Pose.Translation(0, 0, TcpZ);
        var t = m.Tcp!.Value;
        double speed = agentSpeedOr(m);
        return Math.Max(cur.DistanceTo(t) / speed, cur.AngleTo(t) / Math.Min(RotMax, RotPerLin * speed));
    }

    double agentSpeedOr(AgentMove m) => Math.Max(1e-3, m.SpeedMps > 0 ? Math.Min(m.SpeedMps, Speed) : Speed);

    /// <summary>One control cycle of the agent move. Writes qd; ends the move when reached, stuck or late.</summary>
    void AgentStep(long t, double[] q, double dt, Span<double> qd)
    {
        var m = agent!;
        Motion = TeleopMotion.Agent;
        double[] cmd;
        double metric;
        bool reached;
        if (m.Joints is { } goal)
        {
            var err = new double[6];
            double maxErr = 0;
            for (int i = 0; i < 6; i++)
            {
                err[i] = goal[i] - q[i];
                maxErr = Math.Max(maxErr, Math.Abs(err[i]));
            }
            metric = maxErr;
            reached = maxErr < AgentJointTolerance;
            double[] vel = new double[6];
            if (!reached)
            {
                double big = 0;
                for (int i = 0; i < 6; i++)
                {
                    vel[i] = 2.0 * err[i];
                    big = Math.Max(big, Math.Abs(vel[i]));
                }
                double k = Math.Min(1.0, HomeSpeed / big);
                for (int i = 0; i < 6; i++) vel[i] *= k;
                vel = LimitJog(q, vel, toPose: true, agentSpeed);
            }
            cmd = servo.Jog(q, vel, dt);
        }
        else
        {
            var target = m.Tcp!.Value;
            var cur = UR10Kinematics.Forward(q) * Pose.Translation(0, 0, TcpZ);
            var e = new V3(target.X - cur.X, target.Y - cur.Y, target.Z - cur.Z);
            var rot = RotationOnly(target).Multiply(RotationOnly(cur).Inverse()).ToUrPose();
            var r = new V3(rot[3], rot[4], rot[5]);
            double el = e.Length, rl = r.Length;
            metric = el + 0.1 * rl;
            reached = el < AgentPosTolerance && rl < AgentRotTolerance;
            V3 v = V3.Zero, w = V3.Zero;
            if (!reached)
            {
                double wMax = Math.Min(RotMax, RotPerLin * agentSpeed);
                double time = Math.Max(Math.Max(el / agentSpeed, rl / wMax), 0.5);   // both arrive together; gain 2 /s near the goal
                v = e / time;
                w = r / time;
                if (Limits is not null)
                {
                    var (vl, wl, hit) = Limits.LimitTwist(q, v, w);
                    NoteLimits(hit);
                    v = vl;
                    w = wl;
                }
            }
            cmd = v.IsZero && w.IsZero ? servo.Halt(dt) : servo.Twist(q, v, w, TcpZ, dt);
            if (!reached) NoteServo();
        }
        cmd.CopyTo(qd);
        LastCommand = cmd;

        if (reached && cmd.All(x => Math.Abs(x) < 0.01))
        {
            EndAgent(true, "reached", t);
            return;
        }
        if (metric < agentBest - 1e-4)
        {
            agentBest = metric;
            agentProgressT = t;
        }
        else if (Time.MonoClock.SecondsBetween(agentProgressT, t) > AgentStuckSeconds)
        {
            string why = limitHit.Count > 0 ? "blocked by the cell limits: " + string.Join(", ", limitHit)
                : servo.Status != ServoStatus.Ok ? "the servo holds it: " + ServoCore.Describe(servo.Status)
                : "no progress";
            EndAgent(false, why, t);
            return;
        }
        if (t > agentDeadline) EndAgent(false, "timed out", t);
    }

    static Pose RotationOnly(in Pose p) => new(p.R00, p.R01, p.R02, p.R10, p.R11, p.R12, p.R20, p.R21, p.R22, 0, 0, 0);

    void EndAgent(bool reached, string reason, long t)
    {
        var done = agentDone;
        agent = null;
        agentDone = null;
        if (Motion == TeleopMotion.Agent) Motion = TeleopMotion.None;
        double secs = Time.MonoClock.SecondsBetween(agentT0, t);
        Log(reached ? "info" : "warn", $"agent move {(reached ? "done" : "ended")}: {reason}");
        var q = lastQ is null ? null : (double[])lastQ.Clone();
        Pose? tcp = q is null ? null : UR10Kinematics.Forward(q) * Pose.Translation(0, 0, TcpZ);
        done?.TrySetResult(new AgentMoveResult(true, reached, reason, q, tcp, secs));
    }
}
