using System.Text.Json;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Pad;
using DDU.UR10.Core.Teleop;
using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>Agent moves (Agent Connector) through the teleop engine: limits, speed cap, the controller as the stop.</summary>
public static class AgentMoveTests
{
    sealed class FakePad : IPadSource
    {
        public PadState? Latest { get; set; }
        public PadReaderStatus Status => PadReaderStatus.Reading;
        public string? LastError => null;
        public PadDeviceInfo? Device => null;
        public PadStats Stats => default;
        public void Start() { }
        public void Rebind() { }
        public void Dispose() { }
    }

    static PadState Pad(long t, byte ly = 128, params PadButton[] buttons)
    {
        uint b = 0;
        foreach (var x in buttons) b |= 1u << (int)x;
        return new PadState(t, PadReportKind.Usb, 128, ly, 128, 128, 0, 0, 8, b, 0, null, null, null);
    }

    static (TeleopEngine E, double[] Q) Engine(TeleopMode mode)
    {
        var cell = CellConfig.Ginger();
        var e = new TeleopEngine(mode, cell, cell.TcpZMm / 1000);
        return (e, (double[])e.Home.Clone());
    }

    static TaskCompletionSource<AgentMoveResult> Done() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Runs the engine with an Euler arm; returns the highest TCP speed seen (m/s).</summary>
    static double Run(TeleopEngine e, double[] q, Func<long, PadState?> pad, int n, ref long t, string problem = "",
        Action<double[]>? each = null)
    {
        Span<double> qd = stackalloc double[6];
        double fastest = 0;
        for (int i = 0; i < n; i++)
        {
            t += MonoClock.FromSeconds(0.008);
            var before = UR10Kinematics.Forward(q) * Pose.Translation(0, 0, e.TcpZ);
            e.Step(new TeleopInput { T = t, Dt = 0.008, Q = q, Pad = pad(t), RobotProblem = problem }, qd);
            for (int j = 0; j < 6; j++) q[j] += qd[j] * 0.008;
            var after = UR10Kinematics.Forward(q) * Pose.Translation(0, 0, e.TcpZ);
            fastest = Math.Max(fastest, before.DistanceTo(after) / 0.008);
            each?.Invoke(q);
        }
        return fastest;
    }

    static Pose Tcp(TeleopEngine e, double[] q) => UR10Kinematics.Forward(q) * Pose.Translation(0, 0, e.TcpZ);

    [Test]
    public static void SimJointMoveReachesTargetWithoutController()
    {
        var (e, q) = Engine(TeleopMode.Sim);
        long t = MonoClock.Now;
        var goal = (double[])q.Clone();
        goal[0] += 0.3;
        goal[3] -= 0.2;
        var done = Done();
        Assert.Equal(null, e.TryStartAgent(new AgentMove { Joints = goal }, done, t, q), "started");
        Run(e, q, _ => null, 1500, ref t);
        Assert.True(done.Task.IsCompleted, "ended");
        var r = done.Task.Result;
        Assert.True(r.Started && r.Reached, "reached: " + r.Reason);
        Assert.True(q.Zip(goal, (a, b) => Math.Abs(a - b)).Max() < TeleopEngine.AgentJointTolerance, "at the target");
        Assert.Equal(TeleopMotion.None, e.Motion);
    }

    [Test]
    public static void LinearMoveIsStraightAndKeepsTheSpeed()
    {
        var (e, q) = Engine(TeleopMode.Sim);
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt), 3, ref t);
        var a = Tcp(e, q);
        var turn = Pose.FromUrPose([0, 0, 0, 0, 0, 0.15]);   // 8.6 deg about base z
        var rot = turn * new Pose(a.R00, a.R01, a.R02, a.R10, a.R11, a.R12, a.R20, a.R21, a.R22, 0, 0, 0);
        var b = new Pose(rot.R00, rot.R01, rot.R02, rot.R10, rot.R11, rot.R12, rot.R20, rot.R21, rot.R22, a.X + 0.10, a.Y - 0.05, a.Z - 0.04);
        var done = Done();
        Assert.Equal(null, e.TryStartAgent(new AgentMove { Tcp = b, SpeedMps = 0.08 }, done, t, q), "started");
        double off = 0;
        var dir = new V3(b.X - a.X, b.Y - a.Y, b.Z - a.Z);
        double len = dir.Length;
        dir /= len;
        double fastest = Run(e, q, tt => Pad(tt), 1500, ref t, each: qq =>
        {
            var p = Tcp(e, qq);
            var d = new V3(p.X - a.X, p.Y - a.Y, p.Z - a.Z);
            off = Math.Max(off, (d - d.Dot(dir) * dir).Length);
        });
        var r = done.Task.Result;
        Assert.True(r.Reached, "reached: " + r.Reason);
        var end = Tcp(e, q);
        Assert.True(end.DistanceTo(b) < 0.001 && end.AngleTo(b) < 0.01, $"at the pose ({end.DistanceTo(b) * 1000:F2} mm)");
        Assert.True(off < 0.003, $"straight within 3 mm ({off * 1000:F2} mm)");
        Assert.True(fastest < 0.08 * 1.05, $"TCP at most 80 mm/s ({fastest * 1000:F1} mm/s)");
    }

    [Test]
    public static void AgentNeverFasterThanTheSessionSpeed()
    {
        var (e, q) = Engine(TeleopMode.Rehearse);
        Assert.Near(0.05, e.Speed, 1e-9, "Ginger starts slow");
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt), 3, ref t);
        var a = Tcp(e, q);
        var b = new Pose(a.R00, a.R01, a.R02, a.R10, a.R11, a.R12, a.R20, a.R21, a.R22, a.X, a.Y, a.Z - 0.06);
        var done = Done();
        Assert.Equal(null, e.TryStartAgent(new AgentMove { Tcp = b, SpeedMps = 1.0 }, done, t, q), "started without L1");
        double fastest = Run(e, q, tt => Pad(tt), 600, ref t);
        Assert.True(done.Task.Result.Reached, "reached: " + done.Task.Result.Reason);
        Assert.True(fastest < 0.05 * 1.05, $"capped at 50 mm/s ({fastest * 1000:F1} mm/s)");

        var goal = (double[])q.Clone();
        goal[0] += 0.4;
        done = Done();
        Assert.Equal(null, e.TryStartAgent(new AgentMove { Joints = goal, SpeedMps = 1.0 }, done, t, q), "joint move started");
        fastest = Run(e, q, tt => Pad(tt), 3000, ref t);
        Assert.True(done.Task.Result.Reached, "joint move reached: " + done.Task.Result.Reason);
        Assert.True(fastest < 0.05 * 1.05, $"joint move: TCP at most 50 mm/s ({fastest * 1000:F1} mm/s)");
    }

    [Test]
    public static void ControllerStopsAnAgentMove()
    {
        var (e, q) = Engine(TeleopMode.Sim);
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt), 3, ref t);
        var goal = (double[])q.Clone();
        goal[0] += 1.0;
        var done = Done();
        Assert.Equal(null, e.TryStartAgent(new AgentMove { Joints = goal }, done, t, q), "started");
        Run(e, q, tt => Pad(tt), 60, ref t);
        Assert.False(done.Task.IsCompleted, "running");
        Run(e, q, tt => Pad(tt, buttons: PadButton.Cross), 1, ref t);
        Assert.True(done.Task.IsCompleted && !done.Task.Result.Reached, "ended by a button");
        Assert.Equal("stopped from the controller", done.Task.Result.Reason);
        var stop = (double[])q.Clone();
        Run(e, q, tt => Pad(tt), 60, ref t);
        Assert.True(q.Zip(stop, (a, b) => Math.Abs(a - b)).Max() < 0.02, "decelerates and stays");
        Assert.True(Math.Abs(q[0] - goal[0]) > 0.5, "did not go on");

        done = Done();
        Assert.Equal(null, e.TryStartAgent(new AgentMove { Joints = goal }, done, t, q), "started again");
        Run(e, q, tt => Pad(tt, ly: 0), 1, ref t);
        Assert.Equal("stopped from the controller", done.Task.Result.Reason, "a stick stops it too");
    }

    [Test]
    public static void RefusalsBeforeAnythingMoves()
    {
        var (e, q) = Engine(TeleopMode.Rehearse);
        long t = MonoClock.Now;
        string? why = e.TryStartAgent(new AgentMove { Joints = (double[])q.Clone() }, Done(), t, q);
        Assert.True(why?.Contains("controller must be connected") == true, "Rehearse needs the controller: " + why);
        Run(e, q, tt => Pad(tt), 3, ref t);

        var refData = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "limits_ref.json"))).RootElement;
        var past = refData.EnumerateObject().First(c => c.Value.GetProperty("viol_real").GetArrayLength() > 0);
        var bad = past.Value.GetProperty("q").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        why = e.TryStartAgent(new AgentMove { Joints = bad }, Done(), t, q);
        Assert.True(why?.StartsWith("the target is past the cell limits") == true, "joint target past the limits: " + why);

        why = e.TryStartAgent(new AgentMove { Joints = [0, 0, 4.0, 0, 0, 0] }, Done(), t, q);
        Assert.True(why?.Contains("past its range") == true, "elbow out of range: " + why);
        why = e.TryStartAgent(new AgentMove { Tcp = Pose.Translation(2.0, 0, 0.5) }, Done(), t, q);
        Assert.True(why?.Contains("reach") == true, "out of reach: " + why);

        Run(e, q, tt => Pad(tt), 2, ref t, problem: "safety: PROTECTIVE_STOP");
        why = e.TryStartAgent(new AgentMove { Joints = (double[])q.Clone() }, Done(), t, q);
        Assert.True(why?.StartsWith("the robot is locked") == true, "locked: " + why);
    }

    [Test]
    public static void RobotStopEndsTheMoveAndOnlyTheUserResets()
    {
        var (e, q) = Engine(TeleopMode.Rehearse);
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt), 3, ref t);
        var goal = (double[])q.Clone();
        goal[0] += 0.5;
        var done = Done();
        Assert.Equal(null, e.TryStartAgent(new AgentMove { Joints = goal }, done, t, q), "started");
        Run(e, q, tt => Pad(tt), 30, ref t);
        Run(e, q, tt => Pad(tt), 1, ref t, problem: "safety: PROTECTIVE_STOP");
        Assert.True(done.Task.IsCompleted && !done.Task.Result.Reached, "ended");
        Assert.True(done.Task.Result.Reason.Contains("PROTECTIVE_STOP"), done.Task.Result.Reason);
        Run(e, q, tt => Pad(tt), 3, ref t);
        Assert.True(e.Locked.Length > 0, "still locked after the problem cleared: the user cycles Run");
        Assert.True(e.TryStartAgent(new AgentMove { Joints = goal }, Done(), t, q) is not null, "no new move while locked");
    }

    [Test]
    public static void SessionRunsAgentMovesOnTheControlThread()
    {
        var pad = new FakePad();
        using var s = new TeleopSession(TeleopMode.Sim, CellConfig.Ginger(), pad: pad);
        s.Start();
        for (int i = 0; i < 100 && s.Status is null; i++) Thread.Sleep(10);
        var q0 = s.Status!.Q;
        var goal = (double[])q0.Clone();
        goal[0] += 0.2;
        var r = s.AgentMoveAsync(new AgentMove { Joints = goal, Label = "test" }).Wait(TimeSpan.FromSeconds(10))
            ? s.AgentMoveAsync(new AgentMove { Joints = goal }).Result : null;
        Assert.True(r is not null, "finished in time");
        Assert.True(r!.Started && r.Reached, "second move to the same target is reached at once: " + r.Reason);
        Assert.Near(goal[0], r.Q![0], 0.003, "ended at the target");

        goal[0] -= 0.6;
        var running = s.AgentMoveAsync(new AgentMove { Joints = goal });
        Thread.Sleep(150);
        Assert.True(s.AgentActive, "running");
        var twice = s.AgentMoveAsync(new AgentMove { Joints = goal }).Result;
        Assert.False(twice.Started, "one move at a time");
        s.AgentStop("stopped by the test");
        Assert.True(running.Wait(TimeSpan.FromSeconds(2)), "stop ends it");
        Assert.Equal("stopped by the test", running.Result.Reason);
        Assert.False(s.AgentActive, "not running");
    }
}
