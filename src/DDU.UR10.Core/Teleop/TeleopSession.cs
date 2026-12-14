using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Pad;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.State;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Teleop;

/// <summary>A copy of everything the panel and the outputs show, taken on the control thread (every 40 ms).</summary>
public sealed record TeleopStatus(
    long T,
    TeleopMode Mode,
    string CellName,
    bool PadConnected,
    string PadText,
    int? BatteryPercent,
    double Speed,
    double TurnDegS,
    double Cap,
    IReadOnlyList<double> Steps,
    bool DeadmanRequired,
    bool Deadman,
    string Locked,
    TeleopMotion Motion,
    ServoStatus Servo,
    double ConditionNumber,
    IReadOnlyList<string>? LimitHit,      // null: no limits; empty: clear
    bool WaitingForNeutral,
    bool WaitingForArm,
    ArmLinkState LinkState,
    string LinkText,
    string RobotProblem,
    double[] Q,
    double[] Qd,
    Pose Flange,
    Pose Tcp,
    double[]? ControllerTcpPose,           // the controller's actual_TCP_pose (real robot), base frame
    string RobotMode,
    string SafetyMode,
    double SpeedScaling,
    GripperSnapshot? Gripper,
    double CycleHz,
    bool Panel)
{
    public double TcpSpeed { get; init; }
}

/// <summary>
/// One teleop run: controller + teleop engine + arm (simulated or real) + optional gripper. The engine runs on the
/// arm's thread, once per cycle (125 Hz). Blocking work (sending the robot program) runs on a worker task.
/// Create one per ① UR Teleop component; dispose it to stop (the arm decelerates and stays still).
/// </summary>
public sealed class TeleopSession : IDisposable
{
    readonly TeleopEngine engine;
    readonly IPadSource pad;
    readonly bool ownsPad;
    readonly object logGate = new();
    readonly List<TeleopMessage> log = [];
    readonly object requestGate = new();
    long lastCycle;
    long lastStatusT;
    double cycleHz;
    long cycleWindowStart, cycleWindowCount;
    volatile TeleopStatus? status;
    volatile bool disposed;
    double[]? prevTcpForSpeed;
    long prevTcpT;
    double tcpSpeed;
    Task requestWorker = Task.CompletedTask;

    public TeleopMode Mode { get; }
    public CellConfig? Cell { get; }
    public IArmLink Arm { get; }
    public IGripper? Gripper { get => engine.Gripper; set => engine.Gripper = value; }
    public TeleopEngine Engine => engine;
    public IPadSource Pad => pad;
    public IJointHistory History => Arm.History;
    public CellLimits? Limits => engine.Limits;
    public double TcpZ => engine.TcpZ;

    /// <summary>A new log line (any thread).</summary>
    public event Action<TeleopMessage>? Message;

    /// <summary>R1 / Square on the pad (worker thread).</summary>
    public event Action<TeleopRequest>? RecorderRequest;

    /// <summary>Touchpad (worker thread).</summary>
    public event Action<bool>? PanelToggled;

    /// <param name="pad">Controller source; null creates a <see cref="PadReader"/> (Windows).</param>
    /// <param name="arm">The arm; null in sim / rehearse creates a <see cref="SimArm"/> at the home pose.</param>
    public TeleopSession(TeleopMode mode, CellConfig? cell, IArmLink? arm = null, IPadSource? pad = null, IGripper? gripper = null)
    {
        if (mode == TeleopMode.Real)
        {
            if (cell is null) throw new InvalidOperationException("Real mode needs a cell file.");
            if (cell.Limits is null) throw new InvalidOperationException($"Cell '{cell.Name}' has no limits: real mode refused.");
            if (arm is null || !arm.IsReal) throw new InvalidOperationException("Real mode needs a connection to the robot.");
        }
        Mode = mode;
        Cell = cell;
        double tcpZ = (cell?.TcpZMm ?? 187.5) / 1000;
        engine = new TeleopEngine(mode, cell, tcpZ) { Gripper = gripper };
        if (pad is null)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The DualSense reader needs Windows.");
            this.pad = new PadReader();
            ownsPad = true;
        }
        else this.pad = pad;
        Arm = arm ?? new SimArm(engine.Home);
        Arm.CommandSource = OnCycle;
    }

    /// <summary>Starts the controller reader and the arm. Nothing moves until the user moves a stick (after arming).</summary>
    public void Start(bool startProgram = false)
    {
        if (startProgram && Mode == TeleopMode.Real) engine.RequestRun(MonoClock.Now);
        pad.Start();
        Arm.Start();
        engine.Log("info", Mode switch
        {
            TeleopMode.Sim => "simulation",
            TeleopMode.Rehearse => "simulation with the real-robot rules (hold L1 to move)",
            _ => $"REAL ROBOT {Cell?.Name}: hold L1 to move",
        } + $"; speed {engine.Speed * 1000:F0} mm/s, steps {string.Join(" ", engine.Steps.Select(s => (s * 1000).ToString("F0")))} mm/s");
        if (engine.Limits is { } lim)
        {
            engine.Log("info", "cell limits: " + lim.Describe());
            var q = Arm.Latest?.Q;
            if (q is not null)
            {
                var past = lim.Violations(q);
                if (past.Count > 0)
                    engine.Log("warn", $"the arm is past these limits now: {string.Join(", ", past)}. It may only move back; "
                                       + (engine.NeedDeadman ? "hold L1 + Triangle" : "press Triangle") + " to drive to the home pose");
            }
        }
        Flush();
    }

    public TeleopStatus? Status => status;

    public TeleopMessage[] RecentMessages(int max = 50)
    {
        lock (logGate) return log.Skip(Math.Max(0, log.Count - max)).ToArray();
    }

    /// <summary>Panel buttons. Thread-safe (queued to the control thread is not needed: speed is a double write).</summary>
    public void StepSpeed(int delta)
    {
        lock (requestGate) engine.StepSpeed(delta);
    }

    public void SetSpeed(double v)
    {
        lock (requestGate) engine.SetSpeed(v);
    }

    public void SetPanel(bool on) => engine.Panel = on;

    // ------------------------------------------------------------------ agent (Agent Connector)

    /// <summary>
    /// Starts an agent move (any thread). It runs on the control thread with the controller's limits and speed cap,
    /// and ends when reached, stopped (controller, robot, <see cref="AgentStop"/>), stuck or late. A refusal comes back
    /// at once with <see cref="AgentMoveResult.Started"/> false. The caller checks the user's permission first.
    /// </summary>
    public Task<AgentMoveResult> AgentMoveAsync(AgentMove move)
    {
        var done = new TaskCompletionSource<AgentMoveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (disposed) return Task.FromResult(new AgentMoveResult(false, false, "the teleop session stopped", null, null, 0));
        var q = Arm.Latest?.Q;
        string? refused;
        lock (requestGate) refused = engine.TryStartAgent(move, done, MonoClock.Now, q);
        Flush();
        if (refused is not null)
        {
            Pose? tcp = q is null ? null : UR10Kinematics.Forward(q) * Pose.Translation(0, 0, engine.TcpZ);
            return Task.FromResult(new AgentMoveResult(false, false, refused, q is null ? null : (double[])q.Clone(), tcp, 0));
        }
        return done.Task;
    }

    /// <summary>Ends a running agent move (any thread); the arm decelerates and stays.</summary>
    public void AgentStop(string why)
    {
        lock (requestGate) engine.AgentStop(why, MonoClock.Now);
    }

    /// <summary>True while an agent move runs.</summary>
    public bool AgentActive
    {
        get { lock (requestGate) return engine.AgentActive; }
    }

    /// <summary>Opens or closes the gripper for an agent (any thread); null = started, else why not.</summary>
    public string? AgentGrip(GripperAction action)
    {
        lock (requestGate) return engine.AgentGrip(action);
    }

    bool OnCycle(RobotState state, Span<double> qd)
    {
        if (disposed) return false;
        long now = MonoClock.Now;
        double dt = lastCycle == 0 ? SimArm.Period : MonoClock.SecondsBetween(lastCycle, now);
        lastCycle = now;
        CountCycle(now);

        var p = pad.Latest;
        if (p is not null && MonoClock.SecondsBetween(p.T, now) > TeleopEngine.PadStale) p = null;

        var link = Arm.State;
        var input = new TeleopInput
        {
            T = now,
            Dt = dt,
            Q = state.Q,
            Pad = p,
            RobotProblem = Arm.RobotProblem,
            ProblemIsProgram = Arm.ProblemIsProgram,
            LinkHalted = Arm.IsReal && link == ArmLinkState.Halted,
        };
        bool ok;
        TeleopRequest req;
        lock (requestGate)
        {
            ok = engine.Step(input, qd);
            req = engine.TakeRequests();
        }
        if (req != TeleopRequest.None) Dispatch(req);
        if (now - lastStatusT > MonoClock.FromSeconds(0.04))
        {
            lastStatusT = now;
            Flush();
            status = BuildStatus(state, now);
        }
        return ok;
    }

    void CountCycle(long now)
    {
        if (cycleWindowStart == 0) cycleWindowStart = now;
        cycleWindowCount++;
        double span = MonoClock.SecondsBetween(cycleWindowStart, now);
        if (span >= 1.0)
        {
            cycleHz = cycleWindowCount / span;
            cycleWindowStart = now;
            cycleWindowCount = 0;
        }
    }

    void Dispatch(TeleopRequest req)
    {
        lock (requestGate)
        {
            requestWorker = requestWorker.ContinueWith(_ =>
            {
                if (disposed) return;
                try
                {
                    if (req.HasFlag(TeleopRequest.Rearm)) Arm.Rearm();
                    if (req.HasFlag(TeleopRequest.StartProgram))
                    {
                        if (!Arm.TryStartProgram(replaceRunning: false, out string reason))
                            lock (requestGate) engine.StartFailed(reason);
                    }
                    if (req.HasFlag(TeleopRequest.TogglePanel)) PanelToggled?.Invoke(engine.Panel);
                    if (req.HasFlag(TeleopRequest.Record)) RecorderRequest?.Invoke(TeleopRequest.Record);
                    if (req.HasFlag(TeleopRequest.UndoRecord)) RecorderRequest?.Invoke(TeleopRequest.UndoRecord);
                }
                catch (Exception e)
                {
                    engine.Log("error", $"{req}: {e.Message}");
                }
            }, TaskScheduler.Default);
        }
    }

    void Flush()
    {
        var m = engine.TakeMessages();
        if (m.Length == 0) return;
        lock (logGate)
        {
            log.AddRange(m);
            if (log.Count > 500) log.RemoveRange(0, log.Count - 500);
        }
        var h = Message;
        if (h is null) return;
        foreach (var x in m)
        {
            try { h(x); }
            catch (Exception) { }
        }
    }

    TeleopStatus BuildStatus(RobotState state, long now)
    {
        var q = (double[])state.Q.Clone();
        var flange = UR10Kinematics.Forward(q);
        var tcp = flange * Pose.Translation(0, 0, engine.TcpZ);
        double[] tcpPos = [tcp.X, tcp.Y, tcp.Z];
        if (prevTcpForSpeed is not null && MonoClock.SecondsBetween(prevTcpT, now) >= 0.05)
        {
            double dtS = MonoClock.SecondsBetween(prevTcpT, now);
            double d = Math.Sqrt(tcpPos.Zip(prevTcpForSpeed, (a, b) => (a - b) * (a - b)).Sum());
            tcpSpeed = 0.6 * tcpSpeed + 0.4 * (d / dtS);
            prevTcpForSpeed = tcpPos;
            prevTcpT = now;
        }
        else if (prevTcpForSpeed is null)
        {
            prevTcpForSpeed = tcpPos;
            prevTcpT = now;
        }
        var dev = pad.Device;
        var latestPad = pad.Latest;
        string padText = engine.PadConnected
            ? (dev?.ToString() ?? "connected")
            : pad.Status switch
            {
                PadReaderStatus.Faulted => "controller error: " + (pad.LastError ?? "unknown"),
                _ => pad.LastError ?? "no controller found: connect the DualSense with a USB data cable or pair it over Bluetooth",
            };
        return new TeleopStatus(
            now, Mode, Cell?.Name ?? "(none)", engine.PadConnected, padText, latestPad?.BatteryPercent,
            engine.Speed, engine.Rot * 180 / Math.PI, engine.Cap, engine.Steps,
            engine.NeedDeadman, engine.Deadman, engine.Locked, engine.Motion, engine.ServoStatus, engine.ConditionNumber,
            engine.Limits is null ? null : engine.LimitHit.ToArray(),
            engine.WaitingForNeutral, engine.WaitingForArm,
            Arm.State, Arm.StatusText, Arm.RobotProblem,
            q, (double[])state.Qd.Clone(), flange, tcp,
            Arm.IsReal ? (double[])state.TcpPose.Clone() : null,
            state.RobotModeName, state.SafetyModeName, state.SpeedScaling,
            engine.Gripper?.Snapshot, cycleHz, engine.Panel)
        { TcpSpeed = tcpSpeed };
    }

    /// <summary>Stops: the arm decelerates (real: our program is stopped), the reader threads end.</summary>
    public void Dispose()
    {
        if (disposed) return;
        try { AgentStop("the teleop session stopped"); } catch (Exception) { }
        disposed = true;
        try { Arm.StopProgram(); } catch (Exception) { }
        try { Arm.Dispose(); } catch (Exception) { }
        if (ownsPad)
        {
            try { pad.Dispose(); } catch (Exception) { }
        }
    }
}
