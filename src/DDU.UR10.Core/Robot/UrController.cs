using System.Globalization;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Robot;

/// <summary>
/// Supplies the joint velocities for one RTDE packet. Called on the RTDE reader thread, once per packet the robot
/// sends (125 Hz on CB3), with the state that just arrived. Fill <paramref name="qd"/> (6 joint velocities, rad/s,
/// cleared to zero before the call) and return true to send them; return false to send zeros. Keep it short (well
/// under 1 ms), never block, never call back into the UI thread synchronously.
/// </summary>
public delegate bool UrCommandSource(RobotState state, Span<double> qd);

public enum UrControlStatus
{
    /// <summary>No robot state (not connected, or the reader is reconnecting) and no program of ours.</summary>
    Disconnected,
    /// <summary>Reading the robot state; no program of ours runs.</summary>
    ReadOnly,
    /// <summary><see cref="UrController.TryStartProgram"/> is running.</summary>
    Starting,
    /// <summary>Our program runs and holds the arm still; <see cref="UrController.Rearm"/> lets it move.</summary>
    Halted,
    /// <summary>Our program runs and follows the commands.</summary>
    Running,
    /// <summary>Our program was stopped by <see cref="UrController.StopProgram"/>; the state is still read.</summary>
    Exited,
    /// <summary>Our program was lost (replaced, stopped, link failure) or a start failed after sending;
    /// see <see cref="UrController.StatusText"/>. Nothing restarts on its own.</summary>
    Faulted,
}

/// <summary>
/// The real-robot link for teleop (docs/DESIGN.md 5): an always-on read-only <see cref="RtdeReader"/>, a read-only
/// preflight, and, while teleop drives the arm, our URScript program (<see cref="UrTeleopScript"/>) fed through a
/// second RTDE connection that holds a free block of input registers.
/// <para>
/// Writes are clocked by the robot: for every packet the reader receives, the controller calls
/// <see cref="CommandSource"/> on the reader thread and sends exactly one input package (velocities, counter + 1,
/// session, re-arm token, command). Velocities are written only while the program reports RUNNING and the PC's
/// command is run; otherwise zeros go out (the callback is still called, so the teleop logic keeps its timing).
/// </para>
/// <para>
/// The program starts halted and only moves after <see cref="Rearm"/>. It halts by itself after 0.1 s without a new
/// counter and exits after 1 s. The controller watches the program's session echo, heartbeat and the controller's
/// runtime_state; if the program is gone it goes to <see cref="UrControlStatus.Faulted"/> and never restarts it.
/// </para>
/// Thread-safe. The public methods may be called from any thread (usually the UI thread);
/// <see cref="TryStartProgram"/> and <see cref="StopProgram"/> block for up to a few seconds.
/// </summary>
public sealed class UrController : IDisposable
{
    const int CommandCount = RegisterBlock.DoubleCount + RegisterBlock.IntCount;

    readonly object gate = new();
    readonly double[] qd = new double[6];                 // reader thread only
    readonly double[] values = new double[CommandCount];  // under gate
    volatile ControlLink? link;
    volatile bool acknowledged;   // our program answered with our session and a heartbeat
    volatile bool starting, stopping, disposed;
    volatile UrControlStatus endStatus = UrControlStatus.ReadOnly;   // ReadOnly, Exited or Faulted
    volatile string? message;     // explains endStatus or the last refusal
    volatile int command;         // UrCommand
    volatile UrCommandSource? commandSource;
    volatile string? commandFault;
    long commandFaultAt;
    int sessionId, token, counter;
    long packagesSent;
    volatile UrPreflight? preflight;
    volatile RegisterSurvey? lastSurvey;
    volatile string? lastScript;

    public UrController(string host, UrControllerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        Options = options ?? new UrControllerOptions();
        Options.Validate();
        Host = host;
        Reader = new RtdeReader(host, port: Options.RtdePort);
        Reader.StateReceived += OnState;
        Reader.TcpIsFlange = TcpIsFlangeNow;
    }

    public string Host { get; }
    public UrControllerOptions Options { get; }

    /// <summary>The always-on read-only state reader: <see cref="RtdeReader.Latest"/>, <see cref="RtdeReader.History"/>.</summary>
    public RtdeReader Reader { get; }

    /// <summary>See <see cref="UrCommandSource"/>. May be set or cleared at any time.</summary>
    public UrCommandSource? CommandSource
    {
        get => commandSource;
        set => commandSource = value;
    }

    /// <summary>Starts reading the robot state. Idempotent; the reader reconnects by itself.</summary>
    public void Connect()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Reader.Start();
    }

    // ---------------------------------------------------------------------------------------------------- status

    /// <summary>The last preflight result, or null if none ran.</summary>
    public UrPreflight? Preflight => preflight;

    /// <summary>The last register survey made by a start or a preflight.</summary>
    public RegisterSurvey? LastSurvey => lastSurvey;

    /// <summary>The last program text sent to the robot (for display and logs).</summary>
    public string? LastScript => lastScript;

    public UrControlStatus Status
    {
        get
        {
            Supervise();
            return ComputeStatus(out _);
        }
    }

    /// <summary>One or two English sentences for the status panel.</summary>
    public string StatusText
    {
        get
        {
            Supervise();
            var status = ComputeStatus(out var feedback);
            string text = status switch
            {
                UrControlStatus.Disconnected => Reader.Status == RtdeReaderStatus.Stopped
                    ? $"Not connected to {Host}."
                    : $"No robot state from {Host}: {Reader.LastError ?? "connecting"}.",
                UrControlStatus.ReadOnly => message ?? "Reading the robot state (read-only); our program is not running.",
                UrControlStatus.Starting => "Starting the teleop program on the robot ...",
                UrControlStatus.Halted => HaltedText(feedback?.Reason ?? UrHaltReason.Start),
                UrControlStatus.Running => "Running: the arm follows the commands." + SliderNote(),
                UrControlStatus.Exited => message ?? "Program stopped.",
                _ => message ?? "Faulted.",
            };
            string? fault = commandFault;
            if (fault is not null && MonoClock.SecondsBetween(Interlocked.Read(ref commandFaultAt), MonoClock.Now) < 3)
                text += " Command source: " + fault;
            return text;
        }
    }

    /// <summary>True while our program runs on the robot (confirmed by its session echo and heartbeat).</summary>
    public bool ProgramIsOurs => link is not null && acknowledged;

    /// <summary>True while our program runs and holds the arm (it needs <see cref="Rearm"/> to move).</summary>
    public bool ProgramHalted => ProgramIsOurs && link?.Feedback?.State == UrProgramState.Halted;

    /// <summary>Why our program is halted, as it reports it; None when not halted or not ours.</summary>
    public UrHaltReason HaltReason => ProgramHalted ? link?.Feedback?.Reason ?? UrHaltReason.None : UrHaltReason.None;

    /// <summary>Seconds since our program's heartbeat last changed; infinity without a program.</summary>
    public double HeartbeatAgeSeconds
    {
        get
        {
            var l = link;
            return l is null ? double.PositiveInfinity : MonoClock.SecondsBetween(l.HeartbeatChangedAt, MonoClock.Now);
        }
    }

    /// <summary>What the program last wrote to its output registers (null without a link).</summary>
    public UrProgramFeedback? Feedback => link?.Feedback;

    /// <summary>Session id of the current or last program (a random positive 31-bit number per start).</summary>
    public int SessionId => Volatile.Read(ref sessionId);

    /// <summary>The register block our program uses, while the control link is open.</summary>
    public RegisterBlock? Block => link?.Block;

    /// <summary>Input packages written since the controller was created.</summary>
    public long PackagesSent => Interlocked.Read(ref packagesSent);

    /// <summary>The last problem with <see cref="CommandSource"/> (exception, NaN, speed over the cap), or null.</summary>
    public string? CommandFault => commandFault;

    /// <summary>
    /// True when <see cref="RobotState.TcpPose"/> is the flange: our program runs (it sets a zero TCP) and its
    /// heartbeat is fresh. The reader then stores the pose in its history as the calibrated flange pose.
    /// </summary>
    public bool TcpIsFlange => TcpIsFlangeNow();

    UrControlStatus ComputeStatus(out UrProgramFeedback? feedback)
    {
        var l = link;
        feedback = l?.Feedback;
        if (l is not null)
        {
            if (!acknowledged) return UrControlStatus.Starting;
            return feedback?.State == UrProgramState.Running && command == (int)UrCommand.Run
                ? UrControlStatus.Running
                : UrControlStatus.Halted;
        }
        if (starting) return UrControlStatus.Starting;
        var end = endStatus;
        if (end is UrControlStatus.Exited or UrControlStatus.Faulted) return end;
        return Reader.Status == RtdeReaderStatus.Streaming ? UrControlStatus.ReadOnly : UrControlStatus.Disconnected;
    }

    string HaltedText(UrHaltReason reason)
    {
        string halt = F(Options.HaltAfter);
        return reason switch
        {
            UrHaltReason.NoNewCommand => $"Halted: the robot saw no new command for {halt} s (PC or network stall). Re-arm to continue.",
            UrHaltReason.HoldCommand => "Halted (hold). Re-arm to continue.",
            UrHaltReason.SpeedCap => $"Halted: a joint-velocity command exceeded {F(Options.MaxSpeedNorm)} rad/s. Re-arm to continue.",
            _ => "Program ready and halted: re-arm to move.",
        };
    }

    string SliderNote()
    {
        double f = Reader.Latest?.TargetSpeedFraction ?? double.NaN;
        return f < 0.995 ? $" Speed slider at {(f * 100).ToString("F0", CultureInfo.InvariantCulture)} %: motion is slower than commanded." : "";
    }

    static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    bool TcpIsFlangeNow()
    {
        var l = link;
        if (l is null || !acknowledged) return false;
        var f = l.Feedback;
        return f is not null && f.Session == Volatile.Read(ref sessionId)
               && f.State is UrProgramState.Halted or UrProgramState.Running
               && MonoClock.SecondsBetween(l.HeartbeatChangedAt, MonoClock.Now) < 0.05;
    }

    // ---------------------------------------------------------------------------------------------------- preflight

    /// <summary>
    /// Read-only checks (docs/DESIGN.md 5.1): RTDE and controller version, dashboard model / version / modes (optional:
    /// failures are warnings), robot and safety mode, running program, speed slider and a free register block.
    /// Connects the reader if needed. Never throws. Refuses (as errors) anything but a UR10 CB3 with PolyScope 3.9+.
    /// </summary>
    public Task<UrPreflight> RunPreflightAsync(CancellationToken cancel = default)
    {
        if (disposed)
            return Task.FromResult(new UrPreflight(MonoClock.Now,
                [new UrCheck("Preflight", UrCheckLevel.Error, "The controller is disposed.")], null, null, null, null));
        return Task.Run(() =>
        {
            var p = UrPreflightRunner.Run(this, cancel);
            preflight = p;
            if (p.Registers is not null) lastSurvey = p.Registers;
            return p;
        }, CancellationToken.None);
    }

    // ---------------------------------------------------------------------------------------------------- start

    /// <summary>
    /// Starts our program. Requires fresh RTDE state, a CB3 with PolyScope 3.9+, RUNNING + NORMAL, and no other
    /// program running unless <paramref name="replaceRunningProgram"/> (ask the user first: sending a program stops
    /// the running one). Then: finds a free register block, opens the control link, zeroes the inputs, writes our
    /// session id with every packet, sends the program over port 30002 and waits (up to
    /// <see cref="UrControllerOptions.StartTimeout"/>) until the program echoes our session with a running heartbeat.
    /// The program starts HALTED: the arm does not move before <see cref="Rearm"/>. Blocks; never throws.
    /// </summary>
    public bool TryStartProgram(bool replaceRunningProgram, out string reason)
    {
        lock (gate)
        {
            if (disposed) { reason = "The controller is disposed."; return false; }
            if (starting) { reason = "A start is already in progress."; return false; }
            if (link is not null) { reason = "Our program already runs; stop it first."; return false; }
            starting = true;
        }
        try
        {
            if (!CheckCanStart(replaceRunningProgram, out reason))
            {
                message = "Not started: " + reason;
                return false;
            }
            return Start(out reason);
        }
        catch (Exception e)
        {
            reason = $"Start failed: {e.Message}";
            var l = link;
            if (l is not null && !acknowledged) Detach(l, UrControlStatus.Faulted, reason);
            else message = "Not started: " + reason;
            return false;
        }
        finally
        {
            starting = false;
        }
    }

    bool CheckCanStart(bool replace, out string reason)
    {
        var s = Reader.Latest;
        var stats = Reader.Stats;
        if (Reader.Status != RtdeReaderStatus.Streaming || s is null || stats.LastPacketAgeMs > 500)
        {
            reason = $"No fresh robot state over RTDE ({Reader.Status}{(Reader.LastError is null ? "" : ": " + Reader.LastError)}). " +
                     "Call Connect() and wait for the state.";
            return false;
        }
        var v = Reader.Version;
        if (v is not ControllerVersion version || version.Major != 3)
        {
            reason = $"Only UR10 CB3 robots (PolyScope 3.x) are supported; this controller reports {v?.ToString() ?? "no version"}.";
            return false;
        }
        if (!version.AtLeast(3, 9))
        {
            reason = $"PolyScope {version} is too old: 3.9 or newer is needed (RTDE registers 24-47).";
            return false;
        }
        if (preflight?.Refusal is string refusal)
        {
            reason = refusal;
            return false;
        }
        if (s.RobotMode != RobotModes.Running)
        {
            reason = $"The arm is not running (robot mode {s.RobotModeName}). On the pendant: ON, then START.";
            return false;
        }
        if (s.SafetyMode != RobotModes.Normal)
        {
            reason = $"The safety mode is {s.SafetyModeName}, not NORMAL. Clear it on the pendant first; this plugin never unlocks a stop.";
            return false;
        }
        if (s.RuntimeState != 1 && !replace)
        {
            reason = s.RuntimeState < 0
                ? "The controller does not report whether a program runs. Ask the user, then start with replaceRunningProgram = true."
                : $"Another program is {s.RuntimeStateName} on the robot. Starting teleop stops it: ask the user, then start with replaceRunningProgram = true.";
            return false;
        }
        reason = "";
        return true;
    }

    bool Start(out string reason)
    {
        // 1. A free register block, and the control link that claims it (retry once if another client was faster).
        ControlLink? l = null;
        for (int attempt = 0; l is null; attempt++)
        {
            var survey = RegisterSearch.Survey(Host, Options.RtdePort, Options.FirstRegister);
            lastSurvey = survey;
            if (survey.Block is null)
            {
                reason = "No free RTDE registers: " + survey.Describe() + ".";
                message = "Not started: " + reason;
                return false;
            }
            try
            {
                l = ControlLink.Open(Host, Options.RtdePort, survey.Block, OnLinkPacket);
            }
            catch (RtdeRecipeException e) when (e.InUse.Count > 0 && attempt == 0)
            {
                // taken between the survey and the setup: survey again
            }
        }

        // 2. Zero the inputs, then let the reader-clocked writes carry our session (command hold, velocities zero).
        int session = Random.Shared.Next(1, int.MaxValue);
        try
        {
            l.Send(stackalloc double[CommandCount]);
        }
        catch (Exception e)
        {
            l.Close(zero: false);
            reason = $"Could not write the RTDE input registers: {e.Message}";
            message = "Not started: " + reason;
            return false;
        }
        long sent0;
        lock (gate)
        {
            Volatile.Write(ref sessionId, session);
            token = 0;
            counter = 0;
            command = (int)UrCommand.Hold;
            commandFault = null;
            acknowledged = false;
            endStatus = UrControlStatus.ReadOnly;
            message = null;
            sent0 = Interlocked.Read(ref packagesSent);
            link = l;
        }
        if (!WaitUntil(() => Interlocked.Read(ref packagesSent) >= sent0 + 3 || l.Error is not null, TimeSpan.FromSeconds(1)) ||
            l.Error is not null)
        {
            reason = $"The command link does not run ({l.Error ?? "no robot state packets"}); nothing was sent to the robot.";
            Detach(l, UrControlStatus.ReadOnly, "Not started: " + reason);
            return false;
        }

        // 3. Send the program. From here on the robot has changed: a running program was stopped.
        string script = UrTeleopScript.Generate(l.Block, session, Options);
        lastScript = script;
        try
        {
            SecondaryClient.SendScript(Host, script, Options.SecondaryPort);
        }
        catch (Exception e)
        {
            reason = $"Sending the program to {Host}:{Options.SecondaryPort} failed: {e.Message}";
            Detach(l, UrControlStatus.ReadOnly, "Not started: " + reason);
            return false;
        }

        // 4. Wait for our session echo and two heartbeat changes after it, with the program halted.
        int firstHeartbeat = int.MinValue;
        bool ok = WaitUntil(() =>
        {
            if (disposed || link != l || l.Error is not null) return true;
            var f = l.Feedback;
            if (f is null || f.Session != session) return false;
            if (firstHeartbeat == int.MinValue) firstHeartbeat = f.Heartbeat;
            return f.Heartbeat != firstHeartbeat && f.State == UrProgramState.Halted && l.HeartbeatChanges >= 2;
        }, Options.StartTimeout);
        lock (gate)
        {
            if (ok && !disposed && link == l && l.Error is null)
            {
                acknowledged = true;
                reason = "";
                return true;
            }
        }
        if (link != l)
        {
            reason = "The start was cancelled by StopProgram or Dispose.";   // they closed the link
            return false;
        }
        reason = disposed ? "The controller was disposed while starting."
            : l.Error is not null ? $"The command link failed while starting: {l.Error}."
            : $"The program did not report back within {F(Options.StartTimeout.TotalSeconds)} s (no heartbeat with our session). " +
              "It may have failed to compile or start: check the log on the pendant. A program that was running before has been stopped.";
        Detach(l, disposed ? UrControlStatus.Exited : UrControlStatus.Faulted, reason);
        return false;
    }

    // ---------------------------------------------------------------------------------------------------- commands

    /// <summary>
    /// Sends a new re-arm token with the run command: the program leaves HALTED and follows the commands. Call it only
    /// after the user re-armed on the pad (sticks released, then the dead-man pressed). No effect without our program.
    /// </summary>
    public void Rearm()
    {
        lock (gate)
        {
            if (link is null || !acknowledged || stopping) return;
            token = token >= 1_000_000 ? 1 : token + 1;
            command = (int)UrCommand.Run;
        }
    }

    /// <summary>Sends the hold command: the program stops the arm (stopj) and stays halted until <see cref="Rearm"/>.</summary>
    public void Halt()
    {
        lock (gate)
        {
            if (link is null || stopping) return;
            command = (int)UrCommand.Hold;
        }
    }

    /// <summary>
    /// Ends our program: zero velocities and the exit command, wait (up to <see cref="UrControllerOptions.StopTimeout"/>)
    /// until the program is gone, then zero all our input registers and close the control link. The reader keeps
    /// running. Blocks; never throws; no effect without our program.
    /// </summary>
    public void StopProgram()
    {
        ControlLink? l;
        lock (gate)
        {
            l = link;
            if (l is null) return;
            stopping = true;
            command = (int)UrCommand.Exit;
        }
        try
        {
            bool ended = !acknowledged || WaitUntil(() => ProgramGone(l), Options.StopTimeout);
            Detach(l, UrControlStatus.Exited, ended
                ? "Program stopped."
                : $"The robot did not confirm the end of the program within {F(Options.StopTimeout.TotalSeconds)} s; the inputs were " +
                  $"zeroed and the link closed, so the program exits by itself within {F(Options.ExitAfter)} s.");
        }
        catch
        {
            try { l.Close(zero: true); } catch { }
        }
        finally
        {
            stopping = false;
        }
    }

    bool ProgramGone(ControlLink l)
    {
        if (l.Error is not null) return true;
        var f = l.Feedback;
        if (f is not null && f.Session == 0 && f.State == UrProgramState.None) return true;   // zeroed at its end
        double heartbeatAge = MonoClock.SecondsBetween(l.HeartbeatChangedAt, MonoClock.Now);
        if (Reader.Latest is { RuntimeState: 1 } && heartbeatAge > 0.05) return true;           // STOPPED
        return heartbeatAge > 0.5;
    }

    /// <summary>Detaches the link from the write path, records the end state, then zeroes and closes it.</summary>
    void Detach(ControlLink l, UrControlStatus end, string text)
    {
        lock (gate)
        {
            if (link == l)
            {
                link = null;
                acknowledged = false;
            }
            endStatus = end;
            message = text;
            command = (int)UrCommand.Hold;
        }
        l.Close(zero: true);
    }

    // ---------------------------------------------------------------------------------------------------- write path

    void OnState(RobotState state)
    {
        var l = link;
        if (l is null) return;

        // 1. Ask the command source (outside the lock: it may take a moment and must not block the UI thread's calls).
        Span<double> v = qd;
        v.Clear();
        bool use = false;
        var source = commandSource;
        if (acknowledged && !stopping && source is not null)
        {
            try
            {
                use = source(state, v);
            }
            catch (Exception e)
            {
                use = false;
                SetCommandFault($"it threw {e.GetType().Name}: {e.Message}; zeros were sent.");
            }
        }
        bool bad = false;
        if (use)
        {
            double sum = 0;
            foreach (double x in v)
            {
                if (!double.IsFinite(x)) bad = true;
                sum += x * x;
            }
            if (bad || Math.Sqrt(sum) > Options.MaxSpeedNorm)
            {
                SetCommandFault(bad
                    ? "it returned a non-finite velocity; zeros were sent and the program holds. Re-arm to continue."
                    : $"its joint-velocity norm {F(Math.Sqrt(sum))} rad/s exceeds the {F(Options.MaxSpeedNorm)} rad/s cap; " +
                      "zeros were sent and the program holds. Re-arm to continue.");
                bad = true;
            }
        }

        // 2. One input package for this packet.
        lock (gate)
        {
            if (link != l || l.IsClosed) return;
            if (bad) command = (int)UrCommand.Hold;
            bool runs = acknowledged && !stopping && command == (int)UrCommand.Run
                        && l.Feedback?.State == UrProgramState.Running;
            for (int j = 0; j < 6; j++) values[j] = use && runs && !bad ? v[j] : 0.0;
            counter = counter >= int.MaxValue ? 1 : counter + 1;
            values[RegisterBlock.DoubleCount + RegisterBlock.Counter] = counter;
            values[RegisterBlock.DoubleCount + RegisterBlock.Session] = sessionId;
            values[RegisterBlock.DoubleCount + RegisterBlock.RearmToken] = token;
            values[RegisterBlock.DoubleCount + RegisterBlock.Command] = command;
            try
            {
                l.Send(values);
                Interlocked.Increment(ref packagesSent);
            }
            catch (IOException)
            {
                // recorded in l.Error; Supervise below turns it into a fault
            }
        }
        Supervise();
    }

    void SetCommandFault(string text)
    {
        commandFault = text;
        Interlocked.Exchange(ref commandFaultAt, MonoClock.Now);
    }

    void OnLinkPacket() => Supervise();

    /// <summary>
    /// Checks that our program is still there; on loss, detaches the link, goes to Faulted and closes the link in the
    /// background. Called on the reader thread, the link thread and from the status getters.
    /// </summary>
    void Supervise()
    {
        ControlLink? lost = null;
        lock (gate)
        {
            var l = link;
            if (l is null || !acknowledged || stopping) return;
            string? fault = Check(l);
            if (fault is null) return;
            link = null;
            acknowledged = false;
            endStatus = UrControlStatus.Faulted;
            message = fault;
            lost = l;
        }
        ThreadPool.UnsafeQueueUserWorkItem(static x => x.Close(zero: true), lost!, preferLocal: false);
    }

    /// <summary>Null while our program is fine; otherwise why it is not. Allocates only on a fault.</summary>
    string? Check(ControlLink l)
    {
        if (l.Error is string error)
            return $"The RTDE connection for commands failed ({error}). The program on the robot halts within " +
                   $"{F(Options.HaltAfter)} s and exits within {F(Options.ExitAfter)} s. Start it again to continue.";

        double readerAge = Reader.Stats.LastPacketAgeMs / 1000;
        if (readerAge > Options.ExitAfter)
            return $"No robot state for {F(Math.Round(readerAge, 1))} s ({Reader.LastError ?? Reader.Status.ToString()}). The program " +
                   "on the robot has stopped by itself. Start it again when the connection is back.";

        var f = l.Feedback;
        if (f is not null && f.Session != sessionId)
        {
            if (f.Session == 0 && f.State == UrProgramState.None)
                return $"Our program ended on the robot. It exits after {F(Options.ExitAfter)} s without new commands, when its session " +
                       "register changes, or when it is stopped on the pendant. Start it again to continue.";
            return $"Our program was replaced: the session register shows {f.Session}, not ours ({sessionId}). Another program " +
                   "runs on the robot now (another PC, the pendant, a Robots upload). Start ours again to take over.";
        }

        double heartbeatAge = MonoClock.SecondsBetween(l.HeartbeatChangedAt, MonoClock.Now);
        if (Reader.Latest is { RuntimeState: 1 } && heartbeatAge > 0.5)
            return "The robot reports that no program runs (STOPPED) and our heartbeat stopped: the program was stopped " +
                   "(pendant, script error, watchdog). Start it again to continue.";
        if (heartbeatAge > Options.HeartbeatTimeout)
            return $"Our program stopped reporting (no heartbeat for {F(Math.Round(heartbeatAge, 1))} s): it was replaced, " +
                   "stopped on the pendant, or hit a script error (see the pendant log). Start it again to continue.";
        return null;
    }

    static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        long end = MonoClock.Now + MonoClock.FromSeconds(timeout.TotalSeconds);
        while (true)
        {
            if (condition()) return true;
            if (MonoClock.Now >= end) return false;
            Thread.Sleep(5);
        }
    }

    // ---------------------------------------------------------------------------------------------------- dispose

    /// <summary>Stops our program if it runs (best effort), zeroes our registers, closes everything. Never throws.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        try { StopProgram(); } catch { }
        try
        {
            var l = link;
            if (l is not null) Detach(l, UrControlStatus.Exited, "Disposed.");
        }
        catch { }
        try
        {
            Reader.StateReceived -= OnState;
            Reader.TcpIsFlange = null;
        }
        catch { }
        try { Reader.Dispose(); } catch { }
    }
}
