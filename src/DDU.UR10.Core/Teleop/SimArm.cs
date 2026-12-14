using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.State;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Teleop;

/// <summary>
/// A simulated UR10 at 125 Hz, like the controller: each cycle asks <see cref="IArmLink.CommandSource"/> for joint speeds,
/// limits them to the UR10's joint speeds and integrates them. Its own thread, paced by <see cref="PreciseTicker"/>;
/// the integration uses the measured cycle time, so a late cycle does not change the motion.
/// Reports RUNNING / NORMAL and a running, armed program, so the teleop runs as on the robot.
/// </summary>
public sealed class SimArm : IArmLink
{
    public const double Period = 0.008;

    readonly JointHistory history = new();
    readonly object gate = new();
    readonly double[] q = new double[6];
    readonly double[] qd = new double[6];
    Thread? thread;
    volatile bool running;
    volatile RobotState? latest;
    long cycles;

    public SimArm(IReadOnlyList<double> startJoints)
    {
        if (startJoints.Count != 6) throw new ArgumentException("6 joint angles needed.", nameof(startJoints));
        for (int i = 0; i < 6; i++) q[i] = startJoints[i];
        Publish(MonoClock.Now);
    }

    public string Description => "simulated UR10";
    public bool IsReal => false;
    public IJointHistory History => history;
    public JointHistory Samples => history;
    public RobotState? Latest => latest;
    public ArmLinkState State => running ? ArmLinkState.Running : ArmLinkState.Stopped;
    public string StatusText => running ? "simulation running" : "simulation stopped";
    public string RobotProblem => "";
    public bool ProblemIsProgram => false;
    public ArmCommandSource? CommandSource { get; set; }
    public long Cycles => Interlocked.Read(ref cycles);

    /// <summary>Puts the arm at <paramref name="joints"/> at once (no motion; only while nothing commands it).</summary>
    public void Teleport(IReadOnlyList<double> joints)
    {
        lock (gate)
        {
            for (int i = 0; i < 6; i++)
            {
                q[i] = joints[i];
                qd[i] = 0;
            }
        }
        Publish(MonoClock.Now);
    }

    public void Start()
    {
        if (running) return;
        running = true;
        thread = new Thread(Loop) { IsBackground = true, Name = "DDU UR10 sim arm", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    public bool TryStartProgram(bool replaceRunning, out string reason)
    {
        reason = "";
        return true;
    }

    public void Rearm() { }

    public void StopProgram() { }

    void Loop()
    {
        using var ticker = new PreciseTicker();
        long period = MonoClock.FromSeconds(Period);
        long next = MonoClock.Now + period;
        long last = MonoClock.Now;
        Span<double> cmd = stackalloc double[6];
        while (running)
        {
            ticker.WaitUntil(next);
            long now = MonoClock.Now;
            next += period;
            if (now - next > 10 * period) next = now + period;   // far behind (debugger, sleep): do not catch up
            double dt = Math.Min(MonoClock.SecondsBetween(last, now), 0.05);
            last = now;

            var state = latest!;
            cmd.Clear();
            bool ok;
            try { ok = CommandSource?.Invoke(state, cmd) ?? false; }
            catch (Exception) { ok = false; }
            lock (gate)
            {
                for (int i = 0; i < 6; i++)
                {
                    double v = ok && double.IsFinite(cmd[i]) ? cmd[i] : 0;
                    v = Math.Clamp(v, -ServoCore.VelocityLimits[i], ServoCore.VelocityLimits[i]);
                    qd[i] = v;
                    q[i] += v * dt;
                }
            }
            Publish(now);
            Interlocked.Increment(ref cycles);
        }
    }

    void Publish(long t)
    {
        double[] qc, qdc;
        lock (gate)
        {
            qc = (double[])q.Clone();
            qdc = (double[])qd.Clone();
        }
        var flange = UR10Kinematics.Forward(qc);
        latest = new RobotState(t, t, MonoClock.ToSeconds(t), qc, qdc, flange.ToUrPose(),
            RobotModes.Running, RobotModes.Normal, 2, 1.0, 1.0);   // runtime_state 2 = PLAYING
        history.Add(new JointSample(t, qc, qdc));
    }

    public void Dispose()
    {
        running = false;
        var t = thread;
        thread = null;
        if (t is not null && t != Thread.CurrentThread) t.Join(500);
    }
}
