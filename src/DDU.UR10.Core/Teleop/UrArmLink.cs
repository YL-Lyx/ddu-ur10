using DDU.UR10.Core.Robot;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.State;

namespace DDU.UR10.Core.Teleop;

/// <summary>
/// The real robot for teleop: <see cref="IArmLink"/> over <see cref="UrController"/> (RTDE state on 30004, our
/// URScript program over 30002). <see cref="Start"/> only reads. The program is sent by
/// <see cref="TryStartProgram"/> (explicit Run) and starts halted; <see cref="Rearm"/> (L1) lets it move.
/// </summary>
public sealed class UrArmLink : IArmLink
{
    readonly UrController ur;
    readonly double[] discard = new double[6];   // reader thread only
    volatile ArmCommandSource? source;
    RobotState? commanded;                       // reader thread only: the last state the controller asked about
    bool disposed;

    public UrArmLink(string host, UrControllerOptions? options = null)
    {
        ur = new UrController(host, options);
        ur.CommandSource = OnCommand;
        // Subscribed after the controller's own handler, so it runs after it for the same packet.
        ur.Reader.StateReceived += OnState;
    }

    /// <summary>The controller underneath (preflight, script, feedback) for status displays.</summary>
    public UrController Controller => ur;

    public string Description => "UR10 " + ur.Host;
    public bool IsReal => true;
    public IJointHistory History => ur.Reader.History;
    public RobotState? Latest => ur.Reader.Latest;

    public ArmLinkState State => ur.Status switch
    {
        UrControlStatus.Disconnected => ur.Reader.Status == RtdeReaderStatus.Stopped ? ArmLinkState.Stopped : ArmLinkState.Connecting,
        UrControlStatus.Halted => ArmLinkState.Halted,
        UrControlStatus.Running => ArmLinkState.Running,
        UrControlStatus.Faulted => ArmLinkState.Faulted,
        _ => ArmLinkState.ReadOnly,   // ReadOnly, Starting, Exited
    };

    public string StatusText => ur.StatusText;

    public string RobotProblem => Problem(out _);

    public bool ProblemIsProgram
    {
        get
        {
            Problem(out bool program);
            return program;
        }
    }

    /// <summary>
    /// Why the arm may not move now. Robot problems (state, robot mode, safety mode) come first: only the user resets
    /// those on the pendant. A fresh Run can request a program.
    /// </summary>
    string Problem(out bool program)
    {
        program = false;
        var s = ur.Reader.Latest;
        if (ur.Reader.Status != RtdeReaderStatus.Streaming || s is null || ur.Reader.Stats.LastPacketAgeMs > 500)
            return $"no robot state from {ur.Host}";
        if (s.SafetyMode != RobotModes.Normal) return $"safety mode {s.SafetyModeName}";
        if (s.RobotMode != RobotModes.Running) return $"robot mode {s.RobotModeName}";
        program = true;
        return ur.Status switch
        {
            UrControlStatus.Halted or UrControlStatus.Running => "",
            UrControlStatus.Starting => "the robot program is starting",
            UrControlStatus.Faulted => "the robot program stopped: " + ur.StatusText,
            _ => "the robot program is not running",
        };
    }

    public ArmCommandSource? CommandSource
    {
        get => source;
        set => source = value;
    }

    bool OnCommand(RobotState state, Span<double> qd)
    {
        commanded = state;
        return source?.Invoke(state, qd) ?? false;
    }

    /// <summary>
    /// The controller asks for commands only while our program runs. Without it the teleop still has to run once per
    /// packet (the Run request and status updates), so it is called here and its output dropped.
    /// </summary>
    void OnState(RobotState state)
    {
        if (ReferenceEquals(state, commanded)) return;
        var s = source;
        if (s is null) return;
        Array.Clear(discard);
        try { s(state, discard); }
        catch (Exception) { }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ur.Connect();
    }

    public bool TryStartProgram(bool replaceRunning, out string reason)
    {
        var check = ur.RunPreflightAsync().GetAwaiter().GetResult();
        if (check.Refusal != null || check.Model != "UR10")
        {
            reason = check.Refusal ?? "Robot model could not be verified as UR10.";
            return false;
        }
        return ur.TryStartProgram(replaceRunning, out reason);
    }

    public void Rearm() => ur.Rearm();

    public void StopProgram() => ur.StopProgram();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ur.Reader.StateReceived -= OnState;
        ur.Dispose();
    }
}
