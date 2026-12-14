using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.State;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Rtde;

public enum RtdeReaderStatus { Stopped, Connecting, Streaming, Faulted }

/// <summary>Packet statistics over the last completed one-second window.</summary>
public readonly record struct RtdeStats(long Packets, double RateHz, double MaxGapMs, double LastPacketAgeMs);

/// <summary>
/// Read-only RTDE client on its own thread: output recipe only, no input registers, no program is sent, so it never
/// moves the arm and never stops a running program. It can run next to other RTDE clients (ur_cell, the ROS driver).
/// Every state is stamped by <see cref="ClockMapper"/> and added to <see cref="History"/>. Reconnects after errors.
/// </summary>
public sealed class RtdeReader : IDisposable
{
    /// <summary>Always requested; the reader fails if the controller lacks one.</summary>
    public static readonly string[] Essential =
        ["timestamp", "actual_q", "actual_qd", "actual_TCP_pose", "robot_mode", "safety_mode"];

    /// <summary>Requested when available; dropped if the controller does not know them.</summary>
    public static readonly string[] Optional = ["runtime_state", "speed_scaling", "target_speed_fraction"];

    readonly string host;
    readonly int port;
    readonly double frequency;
    readonly object gate = new();
    readonly ClockMapper clock = new();
    CancellationTokenSource? cancel;
    Thread? thread;
    RtdeConnection? connection;
    volatile RobotState? latest;
    volatile RtdeReaderStatus status = RtdeReaderStatus.Stopped;
    volatile string? lastError;

    // statistics, written by the reader thread only
    long packets;
    long windowStart, windowPackets, windowMaxGap, lastArrival;
    volatile StatsSnapshot stats = new(0, 0, 0);

    sealed record StatsSnapshot(long Packets, double RateHz, double MaxGapMs);

    public RtdeReader(string host, JointHistory? history = null, int port = RtdeProtocol.Port, double frequency = 125)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        this.host = host;
        this.port = port;
        this.frequency = frequency;
        History = history ?? new JointHistory();
    }

    public string Host => host;
    public JointHistory History { get; }
    public RobotState? Latest => latest;
    public RtdeReaderStatus Status => status;
    public string? LastError => lastError;
    public ControllerVersion? Version { get; private set; }
    public int ProtocolVersion { get; private set; }
    public IReadOnlyList<string> Variables { get; private set; } = [];

    /// <summary>Called on the reader thread for every state. Keep handlers short; exceptions are swallowed.</summary>
    public event Action<RobotState>? StateReceived;

    /// <summary>
    /// Asked once per packet on the reader thread, before the sample goes into <see cref="History"/>: true when
    /// actual_TCP_pose is the flange (our program runs with a zero TCP), so the sample carries it as the controller's
    /// calibrated flange pose. Set by <c>UrController</c>; null or an exception counts as false.
    /// </summary>
    public Func<bool>? TcpIsFlange { get; set; }

    public RtdeStats Stats
    {
        get
        {
            var s = stats;
            long last = Interlocked.Read(ref lastArrival);
            double age = last == 0 ? double.PositiveInfinity : MonoClock.ToSeconds(MonoClock.Now - last) * 1000;
            return new RtdeStats(s.Packets, s.RateHz, s.MaxGapMs, age);
        }
    }

    public void Start()
    {
        lock (gate)
        {
            if (thread is not null) return;
            cancel = new CancellationTokenSource();
            var token = cancel.Token;
            thread = new Thread(() => Run(token))
            {
                IsBackground = true,
                Name = $"DDU UR10 RTDE reader {host}",
                Priority = ThreadPriority.AboveNormal,
            };
            status = RtdeReaderStatus.Connecting;
            thread.Start();
        }
    }

    public void Stop()
    {
        Thread? t;
        lock (gate)
        {
            t = thread;
            if (t is null) return;
            cancel?.Cancel();
            connection?.Dispose();   // unblocks a pending read
            thread = null;
        }
        t.Join(TimeSpan.FromSeconds(3));
        cancel?.Dispose();
        cancel = null;
        status = RtdeReaderStatus.Stopped;
    }

    public void Dispose() => Stop();

    void Run(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                status = RtdeReaderStatus.Connecting;
                using var c = RtdeConnection.Open(host, port, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), token);
                lock (gate)
                {
                    if (token.IsCancellationRequested) return;
                    connection = c;
                }
                ProtocolVersion = c.ProtocolVersion;
                Version = c.GetControllerVersion();
                var recipe = SetupOutputs(c);
                Variables = recipe.Names;
                c.StartStreaming();
                clock.Reset();
                ResetStats();
                status = RtdeReaderStatus.Streaming;
                lastError = null;
                Stream(c, recipe, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                lastError = e.Message;
                status = RtdeReaderStatus.Faulted;
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Stopping: errors from the closed socket are expected.
            }
            finally
            {
                lock (gate) connection = null;
            }
        }
    }

    RtdeRecipe SetupOutputs(RtdeConnection c)
    {
        var names = Essential.Concat(Optional).ToList();
        while (true)
        {
            try
            {
                return c.SetupOutputs(names, frequency);
            }
            catch (RtdeRecipeException e) when (e.NotFound.Count > 0 && e.NotFound.All(Optional.Contains) && e.InUse.Count == 0)
            {
                names.RemoveAll(e.NotFound.Contains);
            }
        }
    }

    void Stream(RtdeConnection c, RtdeRecipe recipe, CancellationToken token)
    {
        var row = new double[recipe.Width];
        int iTime = recipe.Offset("timestamp"), iQ = recipe.Offset("actual_q"), iQd = recipe.Offset("actual_qd");
        int iTcp = recipe.Offset("actual_TCP_pose"), iRobot = recipe.Offset("robot_mode"), iSafety = recipe.Offset("safety_mode");
        int iRuntime = recipe.Offset("runtime_state"), iScaling = recipe.Offset("speed_scaling");
        int iFraction = recipe.Offset("target_speed_fraction");

        while (!token.IsCancellationRequested)
        {
            c.ReadData(recipe, row);
            long arrival = MonoClock.Now;
            double robotTime = row[iTime];
            long t = clock.Map(robotTime, arrival);
            var state = new RobotState(
                t, arrival, robotTime,
                row.AsSpan(iQ, 6).ToArray(),
                row.AsSpan(iQd, 6).ToArray(),
                row.AsSpan(iTcp, 6).ToArray(),
                (int)row[iRobot],
                (int)row[iSafety],
                iRuntime >= 0 ? (int)row[iRuntime] : -1,
                iScaling >= 0 ? row[iScaling] : double.NaN,
                iFraction >= 0 ? row[iFraction] : double.NaN);

            Pose? flange = null;
            var isFlange = TcpIsFlange;
            if (isFlange is not null)
            {
                try { if (isFlange()) flange = Pose.FromUrPose(state.TcpPose); }
                catch { /* treated as "not the flange" */ }
            }
            History.Add(new JointSample(t, state.Q, state.Qd, flange));
            latest = state;
            CountPacket(arrival);

            var handlers = StateReceived;
            if (handlers is not null)
            {
                try { handlers(state); } catch { /* a handler must never stop the reader */ }
            }
        }
        c.PauseStreaming();
    }

    void ResetStats()
    {
        packets = 0;
        windowStart = MonoClock.Now;
        windowPackets = 0;
        windowMaxGap = 0;
        Interlocked.Exchange(ref lastArrival, 0);
        stats = new StatsSnapshot(0, 0, 0);
    }

    void CountPacket(long arrival)
    {
        packets++;
        long previous = Interlocked.Exchange(ref lastArrival, arrival);
        if (previous != 0) windowMaxGap = Math.Max(windowMaxGap, arrival - previous);
        windowPackets++;
        double elapsed = MonoClock.ToSeconds(arrival - windowStart);
        if (elapsed >= 1.0)
        {
            stats = new StatsSnapshot(packets, windowPackets / elapsed, MonoClock.ToSeconds(windowMaxGap) * 1000);
            windowStart = arrival;
            windowPackets = 0;
            windowMaxGap = 0;
        }
        else if (stats.RateHz == 0)
        {
            stats = stats with { Packets = packets };
        }
    }
}
