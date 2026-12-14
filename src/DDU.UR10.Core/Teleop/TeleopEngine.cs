using System.Globalization;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Pad;

namespace DDU.UR10.Core.Teleop;

/// <summary>Sim: no dead-man, normal speed, cell objects only. Rehearse: simulation with the real-robot rules. Real: the robot.</summary>
public enum TeleopMode { Sim, Rehearse, Real }

public enum TeleopMotion { None, Twist, Home, Escape, Agent }

/// <summary>Everything the engine needs for one control cycle.</summary>
public sealed class TeleopInput
{
    /// <summary>MonoClock ticks of this cycle (the robot packet arrival on the real robot).</summary>
    public long T { get; init; }
    /// <summary>Seconds since the previous cycle (8 ms at 125 Hz).</summary>
    public double Dt { get; init; }
    /// <summary>Measured joints (rad). Null when unknown: nothing moves.</summary>
    public double[]? Q { get; init; }
    /// <summary>The newest pad report, or null when there is none or it is older than <see cref="TeleopEngine.PadStale"/>.</summary>
    public PadState? Pad { get; init; }
    /// <summary>Why the robot may not move now ("" = it may). Real / rehearse only.</summary>
    public string RobotProblem { get; init; } = "";
    /// <summary>True when the robot problem is only that our program is not running.</summary>
    public bool ProblemIsProgram { get; init; }
    /// <summary>The robot program stopped itself after a command gap (0.1 s) and waits for a re-arm.</summary>
    public bool LinkHalted { get; init; }
}

/// <summary>What the session has to do for the engine after a cycle (outside the hot path where it may block).</summary>
[Flags]
public enum TeleopRequest
{
    None = 0,
    Rearm = 1,          // the robot program may follow commands again (sticks were neutral and L1 was pressed)
    StartProgram = 2,   // single explicit Run request
    TogglePanel = 4,    // touchpad
    Record = 8,         // R1 (the recorder)
    UndoRecord = 16,    // Square (the recorder)
}

/// <summary>A message for the log and the status line.</summary>
public readonly record struct TeleopMessage(long T, string Level, string Text);

/// <summary>
/// The DualSense teleop: port of gamepad_teleop.py tick() (teleop_spec section 2), driving <see cref="ServoCore"/> directly.
/// Pendant base frame throughout (the stick mapping is the same in base_link, teleop_spec 2.2).
/// One instance per session, called once per control cycle from one thread. Not thread-safe; read the state through
/// <see cref="Snapshot"/>.
/// </summary>
public sealed partial class TeleopEngine
{
    public const double RotMax = 0.3, RotPerLin = 2.0, HoldGain = 3.0, HoldMax = 0.05;
    public const double HomeSpeedSim = 0.6, EscapeSpeedSim = 0.8;
    public const double PadStale = 0.25;
    public const double SingClear = 0.25, LimitMargin = 0.35, SameWay = 0.7;
    public static readonly double[] SpeedStepsAll = [0.02, 0.05, 0.10, 0.15, 0.20, 0.25, 0.30, 0.35];
    public static readonly double[] SimHome = [0.0, -1.57, 1.57, -1.57, -1.57, 0.0];
    static readonly double[] EscapeLimits = [2 * Math.PI, 2 * Math.PI, Math.PI, 2 * Math.PI, 2 * Math.PI, 2 * Math.PI];
    const int ShoulderLift = 1, Elbow = 2, Wrist1 = 3, Wrist2 = 4;

    readonly ServoCore servo = new();
    readonly List<TeleopMessage> messages = [];
    readonly object messageGate = new();
    uint prevButtons;
    bool padSeen;
    bool? padFresh;
    V3? hold;
    (double X, double Y) radial = (1, 0);
    bool atHome;
    double[]? haltQ, haltDir;
    Dictionary<int, double>? escapeGoal;
    long escapeT0, cooldownUntil;
    bool unlockWhenOk;
    long startUntil;
    internal void RequestRun(long now) => startUntil = now + Time.MonoClock.FromSeconds(5);
    internal void StartFailed(string reason)
    {
        unlockWhenOk = false;
        Locked = "Program start failed. " + reason;
        Log("warn", Locked);
    }
    string lockedProblem = "";   // the robot problem that set Locked
    bool lockedIsProgram;        // ... and whether it was only our program missing
    bool needsNeutral = true;    // after (re)connect: sticks must be neutral before anything moves
    bool armWaitL1;              // real program halted: waiting for L1 with neutral sticks
    long rearmPendingUntil;      // a re-arm was requested: wait this long for the program to follow again
    SortedSet<string> limitHit = new(StringComparer.Ordinal);
    TeleopRequest requests;
    ServoStatus lastLoggedStatus = ServoStatus.Ok;

    public TeleopMode Mode { get; }
    public bool RealLike => Mode != TeleopMode.Sim;
    public bool NeedDeadman => RealLike;
    public IReadOnlyList<double> Steps { get; }
    public double Cap { get; }
    public double Speed { get; private set; }
    public double EscapeSpeed { get; }
    public double HomeSpeed { get; }
    public double[] Home { get; }
    public string HomeName { get; }
    public CellLimits? Limits { get; }
    public double TcpZ { get; }
    public IGripper? Gripper { get; set; }
    public string Locked { get; private set; } = "";
    public bool Deadman { get; private set; }
    public TeleopMotion Motion { get; private set; }
    public ServoStatus ServoStatus => servo.Status;
    public double ConditionNumber => servo.ConditionNumber;
    public IReadOnlyCollection<string> LimitHit => limitHit;
    public bool PadConnected => padFresh == true;
    public bool WaitingForNeutral => needsNeutral;
    public bool WaitingForArm => armWaitL1;

    /// <summary>The last commanded joint speeds (rad/s).</summary>
    public double[] LastCommand { get; private set; } = new double[6];

    public TeleopEngine(TeleopMode mode, CellConfig? cell, double tcpZ)
    {
        Mode = mode;
        TcpZ = tcpZ;
        if (cell is not null)
        {
            var s = cell.Speeds;
            Cap = s.CapMps;
            Steps = SpeedStepsAll.Where(v => v <= Cap + 1e-9).Concat([s.SlowMps, s.NormalMps]).Distinct().Order().ToArray();
            Speed = RealLike ? s.SlowMps : s.NormalMps;
            EscapeSpeed = RealLike ? s.JointRps : EscapeSpeedSim;
            HomeSpeed = RealLike ? s.JointRps : HomeSpeedSim;
            Home = cell.HomeRad;
            HomeName = $"home of cell {cell.Name}";
            Limits = mode == TeleopMode.Sim
                ? (cell.Objects.Length > 0 ? new CellLimits(cell, useSafetyLimits: false) : null)
                : new CellLimits(cell, useSafetyLimits: true);
        }
        else
        {
            if (mode == TeleopMode.Real) throw new InvalidOperationException("Real mode needs a cell.");
            Steps = SpeedStepsAll;
            Cap = SpeedStepsAll[^1];
            Speed = RealLike ? 0.05 : 0.15;
            EscapeSpeed = RealLike ? 0.25 : EscapeSpeedSim;
            HomeSpeed = RealLike ? 0.25 : HomeSpeedSim;
            Home = (double[])SimHome.Clone();
            HomeName = "HOME";
            Limits = null;
        }
        Panel = mode == TeleopMode.Real;
    }

    /// <summary>Panel wanted (touchpad toggles it; real mode starts with it shown).</summary>
    public bool Panel { get; set; }

    public double Rot => Math.Min(RotMax, RotPerLin * Speed);

    /// <summary>Snap to the nearest speed step (never above the cap).</summary>
    public void SetSpeed(double v)
    {
        double best = Steps[0];
        foreach (double s in Steps) if (Math.Abs(s - v) < Math.Abs(best - v)) best = s;
        if (best != Speed)
        {
            Speed = best;
            Log("info", $"speed {Speed * 1000:F0} mm/s, turning {Rot * 180 / Math.PI:F0} deg/s");
        }
    }

    public void StepSpeed(int delta)
    {
        int i = IndexOfSpeed();
        int j = Math.Clamp(i + delta, 0, Steps.Count - 1);
        if (j != i) SetSpeed(Steps[j]);
    }

    int IndexOfSpeed()
    {
        int best = 0;
        for (int i = 1; i < Steps.Count; i++) if (Math.Abs(Steps[i] - Speed) < Math.Abs(Steps[best] - Speed)) best = i;
        return best;
    }

    /// <summary>The requests collected since the last call (and clears them).</summary>
    public TeleopRequest TakeRequests()
    {
        var r = requests;
        requests = TeleopRequest.None;
        return r;
    }

    /// <summary>Messages since the last call.</summary>
    public TeleopMessage[] TakeMessages()
    {
        lock (messageGate)
        {
            var m = messages.ToArray();
            messages.Clear();
            return m;
        }
    }

    public void Log(string level, string text)
    {
        lock (messageGate)
        {
            if (messages.Count > 200) messages.RemoveAt(0);
            messages.Add(new TeleopMessage(Time.MonoClock.Now, level, text));
        }
    }

    /// <summary>Forces arming again (connect, reconnect, pad change, any fault).</summary>
    public void RequireArming(string why)
    {
        if (!needsNeutral) Log("info", $"{why}: let go of the sticks" + (NeedDeadman ? ", then press L1" : ""));
        needsNeutral = true;
        servo.Reset();
        EndEscape(silent: true);
    }

    /// <summary>Locks the controls (e.g. an error from the link); restart the session after clearing the fault.</summary>
    public void Lock(string reason)
    {
        if (Locked.Length == 0)
        {
            Locked = reason;
            Log("error", $"STOPPED: {reason}.");
        }
    }

    /// <summary>
    /// One control cycle. Writes the joint speeds to send into <paramref name="qd"/>. When nothing may move they
    /// decelerate to zero within the acceleration limit (5 rad/s², as Servo's smooth halt). Returns false while the
    /// controller data is missing or the joints are unknown.
    /// </summary>
    public bool Step(TeleopInput input, Span<double> qd)
    {
        qd.Clear();
        double dt = Math.Clamp(input.Dt, 1e-4, 0.05);
        var pad = input.Pad;
        if (input.Q is not null) lastQ = input.Q;
        if (startUntil != 0 && (input.T > startUntil || !input.ProblemIsProgram || input.LinkHalted))
        {
            startUntil = 0;
            Log("warn", "Run request expired or robot unavailable. Check status and cycle Run.");
        }
        if (pad is null)
        {
            if (padFresh != false)
            {
                Log(padSeen ? "warn" : "info", padSeen ? "controller data stopped: the arm stops" : "waiting for the controller");
                padFresh = false;
            }
            Deadman = false;
            needsNeutral = true;
            EndEscape(silent: true);
            if (agent is not null)
            {
                // Rehearse / Real: the controller is the stop, so no controller ends the move. Sim may run without one.
                if (RealLike) EndAgent(false, "the controller was lost: it is the stop for agent moves", input.T);
                else if (input.Q is not null)
                {
                    AgentStep(input.T, input.Q, dt, qd);
                    return true;
                }
            }
            Halt(dt, qd);
            return false;
        }
        if (padFresh != true)
        {
            Log("info", "controller connected");
            padFresh = true;
            prevButtons = pad.Buttons;   // a button held at (re)connect is not a press
            padSeen = true;
        }

        uint btn = pad.Buttons;
        uint edgeMask = btn & ~prevButtons;
        prevButtons = btn;
        bool Edge(PadButton b) => (edgeMask & (1u << (int)b)) != 0;
        bool Held(PadButton b) => (btn & (1u << (int)b)) != 0;

        // The controller overrides an agent: any button or stick ends its move at once.
        if (agent is not null && (edgeMask != 0 || !pad.SticksNeutral || pad.DpadX != 0 || pad.DpadY != 0))
            EndAgent(false, "stopped from the controller", input.T);

        // buttons that never move anything
        if (Edge(PadButton.Options)) StepSpeed(+1);
        if (Edge(PadButton.Create)) StepSpeed(-1);
        if (Edge(PadButton.Touchpad))
        {
            Panel = !Panel;
            requests |= TeleopRequest.TogglePanel;
        }
        Deadman = Held(PadButton.L1);

        string problem = RealLike ? input.RobotProblem : "";
        bool programProblem = input.ProblemIsProgram && Mode == TeleopMode.Real;
        // Locked by a robot problem whose kind changed (program missing <-> robot stopped): say what to do now.
        bool kindChanged = problem.Length > 0 && Locked.Length > 0 && Locked == lockedProblem && programProblem != lockedIsProgram;
        if (problem.Length > 0 && (Locked.Length == 0 || kindChanged))
        {
            Locked = lockedProblem = problem;
            lockedIsProgram = programProblem;
            if (!programProblem) unlockWhenOk = false;
            if (startUntil == 0 && !unlockWhenOk)
                Log("error", $"Stopped. {problem}. Resolve the issue and cycle Run.");
        }
        if (startUntil != 0 && Mode == TeleopMode.Real && programProblem)
        {
            startUntil = 0;
            if (Deadman || !pad.SticksNeutral || pad.DpadX != 0 || pad.DpadY != 0 || Held(PadButton.Triangle))
                StartFailed("Release L1 and center the sticks before cycling Run.");
            else
            {
                unlockWhenOk = true;
                Log("info", "Run requested. Checking controller before starting the halted program.");
                requests |= TeleopRequest.StartProgram;
            }
        }
        if (Locked.Length > 0 && unlockWhenOk && problem.Length == 0 && input.LinkHalted)
        {
            Log("info", "the robot is ready again: unlocked");
            Locked = "";
            unlockWhenOk = false;
            RequireArming("unlocked");
        }
        bool allowed = Locked.Length == 0 && (Deadman || !NeedDeadman);

        // arming: sticks neutral first; on the real robot a halted program also needs L1 pressed after that
        if (needsNeutral && pad.SticksNeutral && pad.DpadX == 0 && pad.DpadY == 0 && !Held(PadButton.Triangle))
        {
            needsNeutral = false;
            if (input.LinkHalted) armWaitL1 = true;
        }
        bool rearmPending = rearmPendingUntil != 0 && input.T < rearmPendingUntil;
        if (!input.LinkHalted)
        {
            armWaitL1 = false;
            rearmPendingUntil = 0;
        }
        else if (!needsNeutral && !armWaitL1 && !rearmPending)
        {
            if (rearmPendingUntil != 0) Log("warn", "the robot program did not re-arm: let go of the sticks and press L1 again");
            rearmPendingUntil = 0;
            armWaitL1 = true;
        }
        if (armWaitL1 && !needsNeutral && Edge(PadButton.L1) && pad.SticksNeutral && Locked.Length == 0)
        {
            requests |= TeleopRequest.Rearm;
            armWaitL1 = false;
            rearmPendingUntil = input.T + Time.MonoClock.FromSeconds(0.5);
            Log("info", "armed: the robot follows the controller");
        }

        // recorder buttons (new; the ROS version has none): need the same permission as the gripper
        if (Edge(PadButton.R1) && allowed) requests |= TeleopRequest.Record;
        if (Edge(PadButton.Square) && allowed) requests |= TeleopRequest.UndoRecord;

        // gripper: L1 and the button in either order
        foreach (var (b, action, word) in new[] { (PadButton.Cross, GripperAction.Close, "close"), (PadButton.Circle, GripperAction.Open, "open") })
        {
            if (allowed && Held(b) && (Edge(b) || Edge(PadButton.L1))) Grip(action, word);
            else if (Edge(b) && !allowed) Log("info", $"gripper {word} ignored: " + (Locked.Length > 0 ? Locked : "hold L1"));
        }

        var q = input.Q;
        if (agent is not null)
        {
            // L1 need not be held: the user's approval (Confirm) or Direct mode replaces it. Everything else applies.
            if (Locked.Length > 0) EndAgent(false, "the robot stopped: " + Locked, input.T);
            else if (q is null) EndAgent(false, "no robot state", input.T);
            else if (RealLike && (input.LinkHalted || armWaitL1 || needsNeutral))
                EndAgent(false, "the robot program halted: release the sticks and press L1 to arm it", input.T);
            else
            {
                AgentStep(input.T, q, dt, qd);
                return true;
            }
        }
        if (!allowed || q is null || needsNeutral || armWaitL1 || input.LinkHalted)
        {
            EndEscape(silent: !allowed && escapeGoal is null);
            Halt(dt, qd);
            return q is not null;
        }

        if (Held(PadButton.Triangle))
        {
            if (Edge(PadButton.Triangle))
                Log("info", $"driving to the home pose ({HomeName}), at most {HomeSpeed:F2} rad/s per joint; let go to stop");
            escapeGoal = null;
            if (Motion != TeleopMotion.Home) atHome = false;
            Motion = TeleopMotion.Home;
            GoHome(q, dt, qd);
            return true;
        }
        if (escapeGoal is not null && EscapeStep(input.T, q, dt, qd)) return true;
        Motion = TeleopMotion.Twist;

        double lx = pad.LeftX, ly = pad.LeftY, rx = pad.RightX, ry = pad.RightY, dx = pad.DpadX, dy = pad.DpadY;
        double lin = Speed, rot = Rot;
        var (ux, uy) = UpdateRadial(q);
        double sx = uy, sy = -ux;
        var v = new V3(lin * (ly * ux + lx * sx), lin * (ly * uy + lx * sy), lin * ry);
        var w = new V3(rot * (dy * sx + dx * ux), rot * (dy * sy + dx * uy), -rot * rx);
        if (v.IsZero && w.IsZero)
        {
            Halt(dt, qd);
            return true;
        }
        if (Stuck(input.T, q, [lx, ly, rx, ry, dx, dy]))
        {
            StartEscape(input.T, q);
            EscapeStep(input.T, q, dt, qd);
            return true;
        }
        if (Limits is not null)
        {
            var (vl, wl, hit) = Limits.LimitTwist(q, v, w);
            NoteLimits(hit);
            v = vl;
            w = wl;
        }
        if (Math.Max(v.MaxAbs, w.MaxAbs) < 1e-5)
        {
            Halt(dt, qd);
            return true;
        }
        v = AboutTcpHold(q, v, w);
        var cmd = servo.Twist(q, v, w, TcpZ, dt);
        NoteServo();
        cmd.CopyTo(qd);
        LastCommand = cmd;
        return true;
    }

    void Halt(double dt, Span<double> qd)
    {
        hold = null;
        var cmd = servo.Halt(dt);
        cmd.CopyTo(qd);
        LastCommand = cmd;
        if (Motion != TeleopMotion.Escape) Motion = TeleopMotion.None;
    }

    void Grip(GripperAction action, string word)
    {
        var g = Gripper;
        if (g is null)
        {
            Log("info", "no gripper: the gripper buttons do nothing");
            return;
        }
        if (Mode != TeleopMode.Real && g is EghGripper)
        {
            Log("warn", "Hardware gripper disabled in simulation.");
            return;
        }
        if (g.TryStart(action, out string reason)) Log("info", $"gripper: {word}");
        else Log("info", $"gripper {word} ignored: {reason}");
    }

    void NoteLimits(SortedSet<string> hit)
    {
        if (!hit.SetEquals(limitHit))
        {
            Log("info", hit.Count > 0 ? "at a limit: " + string.Join(", ", hit) : "clear of the limits");
            limitHit = hit;
        }
    }

    void NoteServo()
    {
        if (servo.Status != lastLoggedStatus)
        {
            lastLoggedStatus = servo.Status;
            Log(servo.Status is ServoStatus.HaltSingularity or ServoStatus.JointBound ? "warn" : "info",
                "servo: " + ServoCore.Describe(servo.Status));
        }
    }

    (double, double) UpdateRadial(double[] q)
    {
        var (p, _) = ArmPoints.Compute(q, TcpZ);
        var f = p[ArmPoints.Flange];
        double n = Math.Sqrt(f.X * f.X + f.Y * f.Y);
        if (n > 0.15) radial = (f.X / n, f.Y / n);
        return radial;
    }

    /// <summary>
    /// The servo core turns about the TCP already. While only turning, pull the TCP back to where the turn started
    /// (gain 3 /s, at most 0.05 m/s), so integration drift does not move it (teleop_spec 2.5).
    /// </summary>
    V3 AboutTcpHold(double[] q, V3 v, V3 w)
    {
        if (w.IsZero || !v.IsZero)
        {
            hold = null;
            return v;
        }
        var (p, _) = ArmPoints.Compute(q, TcpZ);
        var tcp = p[ArmPoints.Tcp];
        hold ??= tcp;
        var c = HoldGain * (hold.Value - tcp);
        double n = c.Length;
        if (n > HoldMax) c *= HoldMax / n;
        return v + c;
    }

    void GoHome(double[] q, double dt, Span<double> qd)
    {
        var err = new double[6];
        double maxErr = 0;
        for (int i = 0; i < 6; i++)
        {
            err[i] = Home[i] - q[i];
            maxErr = Math.Max(maxErr, Math.Abs(err[i]));
        }
        double[] vel = new double[6];
        if (maxErr < 0.005)
        {
            if (!atHome)
            {
                Log("info", $"at the home pose ({HomeName})");
                atHome = true;
            }
        }
        else
        {
            double big = 0;
            for (int i = 0; i < 6; i++)
            {
                vel[i] = 2.0 * err[i];
                big = Math.Max(big, Math.Abs(vel[i]));
            }
            double k = Math.Min(1.0, HomeSpeed / big);
            for (int i = 0; i < 6; i++) vel[i] *= k;
            vel = LimitJog(q, vel, toPose: true);
        }
        var cmd = servo.Jog(q, vel, dt);
        cmd.CopyTo(qd);
        LastCommand = cmd;
    }

    /// <summary>Joint moves: within the cell's limits, and no point of the arm or gripper faster than the set speed.</summary>
    double[] LimitJog(double[] q, double[] vel, bool toPose, double? cap = null)
    {
        if (Limits is null || vel.All(x => x == 0)) return vel;
        var jac = new ArmJacobian(q, TcpZ);
        var (k, hit) = Limits.LimitJoints(q, vel, toPose, jac);
        NoteLimits(hit);
        double fastest = jac.MaxPointSpeed(vel) * k;
        double c = cap ?? Speed;
        if (fastest > c) k *= c / fastest;
        return vel.Select(x => x * k).ToArray();
    }

    bool Stuck(long t, double[] q, double[] sticks)
    {
        if (servo.Status is not (ServoStatus.HaltSingularity or ServoStatus.HaltCollision or ServoStatus.JointBound)) return false;
        if (t < cooldownUntil) return false;
        double n = Math.Sqrt(sticks.Sum(s => s * s));
        var d = sticks.Select(s => s / n).ToArray();
        if (haltQ is null || haltDir is null || q.Zip(haltQ, (a, b) => Math.Abs(a - b)).Max() > 0.02)
        {
            haltQ = (double[])q.Clone();
            haltDir = d;
            return false;
        }
        return d.Zip(haltDir, (a, b) => a * b).Sum() < SameWay;
    }

    Dictionary<int, double> EscapeTargets(double[] q)
    {
        var goal = new Dictionary<int, double>();
        for (int i = 0; i < 6; i++) if (Math.Abs(q[i]) > EscapeLimits[i] - LimitMargin) goal[i] = Home[i];
        if (Math.Abs(Math.Sin(q[Elbow])) < SingClear)
            goal[Elbow] = Math.Abs(q[Elbow]) > 1e-3 ? Math.CopySign(Math.PI / 2, q[Elbow]) : Math.PI / 2;
        if (Math.Abs(Math.Sin(q[Wrist2])) < SingClear)
            goal[Wrist2] = Math.Round((q[Wrist2] - Math.PI / 2) / Math.PI, MidpointRounding.ToEven) * Math.PI + Math.PI / 2;
        return goal;
    }

    static readonly string[] JointNames = ["base", "shoulder", "elbow", "wrist 1", "wrist 2", "wrist 3"];

    void StartEscape(long t, double[] q)
    {
        escapeGoal = EscapeTargets(q);
        escapeT0 = t;
        Motion = TeleopMotion.Escape;
        string what = escapeGoal.Count > 0 ? string.Join(", ", escapeGoal.Keys.Order().Select(i => JointNames[i])) : "all joints toward home";
        Log("info", $"stuck ({ServoCore.Describe(servo.Status)}): backing out with {what}");
    }

    bool EscapeStep(long t, double[] q, double dt, Span<double> qd)
    {
        if (escapeGoal is null) return false;
        double elapsed = Time.MonoClock.SecondsBetween(escapeT0, t);
        Dictionary<int, double> active;
        bool done;
        bool known = escapeGoal.Count > 0;
        if (known)
        {
            var flagged = EscapeTargets(q);
            active = escapeGoal.Where(kv => flagged.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            done = active.Count == 0 || elapsed > 4.0;
        }
        else
        {
            active = Enumerable.Range(0, 6).ToDictionary(i => i, i => Home[i]);
            done = elapsed > 1.0;
        }
        if (done)
        {
            EndEscape(silent: false, t);
            return false;
        }
        var vel = new double[6];
        foreach (var (i, g) in active)
        {
            double err = g - q[i];
            vel[i] = Math.CopySign(Math.Min(EscapeSpeed, 3.0 * Math.Abs(err)), err);
        }
        if (known && active.ContainsKey(Elbow))
        {
            vel[ShoulderLift] -= vel[Elbow] / 2;
            vel[Wrist1] -= vel[Elbow] / 2;
        }
        Motion = TeleopMotion.Escape;
        var cmd = servo.Jog(q, LimitJog(q, vel, toPose: false), dt);
        cmd.CopyTo(qd);
        LastCommand = cmd;
        return true;
    }

    void EndEscape(bool silent, long t = 0)
    {
        bool was = escapeGoal is not null;
        escapeGoal = null;
        haltQ = haltDir = null;
        if (!was) return;
        cooldownUntil = (t == 0 ? Time.MonoClock.Now : t) + Time.MonoClock.FromSeconds(0.3);
        Motion = TeleopMotion.None;
        servo.Reset();   // stale status after backing out: start clean (MoveIt: status = None)
        if (!silent) Log("info", "free again");
    }

    /// <summary>Lines for the panel and the Status output.</summary>
    public string Describe(CultureInfo? culture = null)
    {
        var c = culture ?? CultureInfo.InvariantCulture;
        var lines = new List<string>
        {
            "mode: " + Mode switch { TeleopMode.Sim => "simulation", TeleopMode.Rehearse => "simulation, real-robot rules", _ => "REAL ROBOT" },
            "controller: " + (PadConnected ? "connected" : "not connected"),
            string.Format(c, "speed: {0:F0} mm/s, turning {1:F0} deg/s (cap {2:F0} mm/s)", Speed * 1000, Rot * 180 / Math.PI, Cap * 1000),
            "dead-man (L1): " + (!NeedDeadman ? "not needed (simulation)" : Deadman ? "held" : "released: the arm does not move"),
            "lock: " + (Locked.Length > 0 ? $"LOCKED: {Locked}" : "not locked"),
            "servo: " + ServoCore.Describe(ServoStatus),
            "cell limits: " + (Limits is null ? "off" : limitHit.Count == 0 ? "clear" : "at: " + string.Join(", ", limitHit)),
        };
        return string.Join(Environment.NewLine, lines);
    }
}
