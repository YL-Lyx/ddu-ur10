using System.Text.Json;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Pad;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.State;
using DDU.UR10.Core.Teleop;
using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

public static class TeleopTests
{
    static readonly Lazy<JsonElement> Ref = new(() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "limits_ref.json"))).RootElement);

    static double[] Arr(JsonElement e) => e.EnumerateArray().Select(x => x.GetDouble()).ToArray();
    static string[] Strs(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();
    static V3 Vec(JsonElement e) { var a = Arr(e); return new V3(a[0], a[1], a[2]); }

    static CellLimits RealLimits() => new(CellConfig.Ginger(), useSafetyLimits: true);
    static CellLimits SimLimits() => new(CellConfig.Ginger(), useSafetyLimits: false);

    [Test]
    public static void PointsMatchPython()
    {
        foreach (var c in Ref.Value.EnumerateObject())
        {
            var q = Arr(c.Value.GetProperty("q"));
            var (p, _) = ArmPoints.Compute(q, 0.1875);
            foreach (var (name, idx) in new[] { ("tcp", ArmPoints.Tcp), ("body5", ArmPoints.Body0 + 5), ("elbow", ArmPoints.Elbow) })
            {
                var r = Vec(c.Value.GetProperty(name));
                Assert.Near(r.X, p[idx].X, 1e-9, $"{c.Name} {name} x");
                Assert.Near(r.Y, p[idx].Y, 1e-9, $"{c.Name} {name} y");
                Assert.Near(r.Z, p[idx].Z, 1e-9, $"{c.Name} {name} z");
            }
        }
    }

    [Test]
    public static void ViolationsMatchPython()
    {
        var real = RealLimits();
        var sim = SimLimits();
        foreach (var c in Ref.Value.EnumerateObject())
        {
            var q = Arr(c.Value.GetProperty("q"));
            Assert.Equal(string.Join("; ", Strs(c.Value.GetProperty("viol_real"))), string.Join("; ", real.Violations(q)), $"{c.Name} real");
            Assert.Equal(string.Join("; ", Strs(c.Value.GetProperty("viol_sim"))), string.Join("; ", sim.Violations(q)), $"{c.Name} sim");
        }
    }

    [Test]
    public static void LimitTwistMatchesPython()
    {
        var lims = new Dictionary<string, CellLimits> { ["real"] = RealLimits(), ["sim"] = SimLimits() };
        int cut = 0;
        foreach (var c in Ref.Value.EnumerateObject())
        {
            var q = Arr(c.Value.GetProperty("q"));
            foreach (var t in c.Value.GetProperty("twist").EnumerateArray())
            {
                var lim = lims[t.GetProperty("lim").GetString()!];
                var (vo, wo, hit) = lim.LimitTwist(q, Vec(t.GetProperty("v")), Vec(t.GetProperty("w")));
                var rv = Vec(t.GetProperty("vo"));
                var rw = Vec(t.GetProperty("wo"));
                string what = $"{c.Name} {t.GetProperty("lim").GetString()} v={t.GetProperty("v")} w={t.GetProperty("w")}";
                for (int i = 0; i < 3; i++)
                {
                    Assert.Near(rv[i], vo[i], 1e-7, what + $" v[{i}]");
                    Assert.Near(rw[i], wo[i], 1e-7, what + $" w[{i}]");
                }
                Assert.Equal(string.Join(",", Strs(t.GetProperty("hit"))), string.Join(",", hit), what + " hit");
                if (hit.Count > 0) cut++;
            }
        }
        Assert.True(cut >= 5, $"the reference cases should exercise the limits (only {cut} were cut)");
    }

    [Test]
    public static void LimitJointsAndPointSpeedMatchPython()
    {
        var lims = new Dictionary<string, CellLimits> { ["real"] = RealLimits(), ["sim"] = SimLimits() };
        double[] qd = [0.1, -0.2, 0.3, -0.1, 0.2, 0.5];
        foreach (var c in Ref.Value.EnumerateObject())
        {
            var q = Arr(c.Value.GetProperty("q"));
            Assert.Near(c.Value.GetProperty("mps").GetDouble(), new ArmJacobian(q, 0.1875).MaxPointSpeed(qd), 1e-7, c.Name + " max point speed");
            foreach (var j in c.Value.GetProperty("joints").EnumerateArray())
            {
                var lim = lims[j.GetProperty("lim").GetString()!];
                bool toPose = j.GetProperty("to_pose").GetBoolean();
                var (k, hit) = lim.LimitJoints(q, qd, toPose);
                string what = $"{c.Name} {j.GetProperty("lim").GetString()} toPose={toPose}";
                Assert.Near(j.GetProperty("k").GetDouble(), k, 1e-7, what + " k");
                Assert.Equal(string.Join(",", Strs(j.GetProperty("hit"))), string.Join(",", hit), what + " hit");
            }
        }
    }

    [Test]
    public static void SvdReconstructsMatrix()
    {
        var rng = new Random(7);
        var a = new double[6, 6];
        for (int i = 0; i < 6; i++) for (int j = 0; j < 6; j++) a[i, j] = rng.NextDouble() - 0.5;
        var (s, u, v) = Mat.Svd(a);
        for (int i = 0; i < 5; i++) Assert.True(s[i] >= s[i + 1], "descending");
        for (int i = 0; i < 6; i++)
            for (int j = 0; j < 6; j++)
            {
                double x = 0;
                for (int k = 0; k < 6; k++) x += u[i, k] * s[k] * v[j, k];
                Assert.Near(a[i, j], x, 1e-10, $"a[{i},{j}]");
            }
    }

    [Test]
    public static void ServoTwistMovesTcpAsAsked()
    {
        var q = CellConfig.Ginger().HomeRad;
        var servo = new ServoCore();
        var v = new V3(0.05, -0.02, 0.03);
        var w = new V3(0, 0, 0.1);
        double[] qd = [];
        for (int i = 0; i < 200; i++) qd = servo.Twist(q, v, w, 0.1875, 0.008);   // past the acceleration ramp
        var jac = new ArmJacobian(q, 0.1875);
        var vt = jac.PointVelocity(ArmPoints.Tcp, qd);
        var wt = jac.AngularVelocity(qd);
        Assert.Equal(ServoStatus.Ok, servo.Status);
        Assert.Near(v.X, vt.X, 1e-6, "vx"); Assert.Near(v.Y, vt.Y, 1e-6, "vy"); Assert.Near(v.Z, vt.Z, 1e-6, "vz");
        Assert.Near(w.X, wt.X, 1e-6, "wx"); Assert.Near(w.Y, wt.Y, 1e-6, "wy"); Assert.Near(w.Z, wt.Z, 1e-6, "wz");
    }

    [Test]
    public static void ServoAccelerationIsLimited()
    {
        var q = CellConfig.Ginger().HomeRad;
        var servo = new ServoCore();
        var first = servo.Twist(q, new V3(0, 0, 0.25), V3.Zero, 0.1875, 0.008);
        Assert.True(first.Max(Math.Abs) <= ServoCore.AccelLimit * 0.008 + 1e-12, "first step within 5 rad/s² * 8 ms");
        var stop = servo.Halt(0.008);
        Assert.True(stop.Max(Math.Abs) < 1e-12, "a small speed stops in one step");
    }

    [Test]
    public static void ServoHaltsAtStretchedArm()
    {
        // elbow straight: the arm is singular
        double[] q = [0, -Math.PI / 2, 0.0, -Math.PI / 2, -Math.PI / 2, 0];
        var servo = new ServoCore();
        servo.Twist(q, new V3(0.1, 0, 0), V3.Zero, 0.1875, 0.008);
        Assert.Equal(ServoStatus.HaltSingularity, servo.Status);
    }

    [Test]
    public static void ServoJointBoundHaltsAll()
    {
        double[] q = [2 * Math.PI - 0.05, -1.3, 1.7, -2, -1.57, 0];
        var servo = new ServoCore();
        var cmd = servo.Jog(q, [0.2, 0.1, 0, 0, 0, 0], 0.008);
        Assert.Equal(ServoStatus.JointBound, servo.Status);
        Assert.True(cmd.All(x => x == 0), "all joints held");
        servo.Jog(q, [-0.2, 0.1, 0, 0, 0, 0], 0.008);
        Assert.Equal(ServoStatus.Ok, servo.Status);
    }

    [Test]
    public static void CellConfigRoundTripsJson()
    {
        var g = CellConfig.Ginger();
        string json = g.ToJson();
        Assert.True(json.Contains("\"tcp_z_mm\": 187.5"), "snake_case names");
        var back = CellConfig.FromJson(json);
        Assert.Equal(g.Name, back.Name);
        Assert.Equal(g.RobotIp, back.RobotIp);
        Assert.Equal(g.Objects.Length, back.Objects.Length);
        Assert.Equal(g.Limits!.KeepOut[0].Points.Length, back.Limits!.KeepOut[0].Points.Length);
        Assert.Near(78.459, back.HomeDeg[0], 1e-12, "home");
        var bad = json.Replace("\"home_deg\": [", "\"home_deg\": [1, ");
        Assert.Throws<InvalidDataException>(() => CellConfig.FromJson(bad), "7 home angles refused");
        var newer = json.Replace("\"format\": 1", "\"format\": 99");
        Assert.Throws<InvalidDataException>(() => CellConfig.FromJson(newer), "newer format refused");
    }

    /// <summary>A new PC has no cells folder: the shipped Ginger profile is written on first use, an edited one is
    /// kept, and a folder that cannot be written still gives Ginger's values.</summary>
    [Test]
    public static void GingerProfileNeedsNoSetupOnANewPc()
    {
        string root = Path.Combine(Path.GetTempPath(), "ddu-cells-" + Guid.NewGuid().ToString("N"));
        string? before = Environment.GetEnvironmentVariable("DDU_UR10_CELLS");
        try
        {
            string cells = Path.Combine(root, "cells");
            Environment.SetEnvironmentVariable("DDU_UR10_CELLS", cells);
            var g = CellConfig.Find("Ginger");
            string file = Path.Combine(cells, "Ginger.json");
            Assert.True(g is not null && File.Exists(file) && g.FilePath == file, "Ginger.json written on first use");
            Assert.Equal(CellConfig.Ginger().ToJson(), g!.ToJson());
            Assert.Equal("Ginger", CellConfig.LoadByName("Ginger").Name);

            var edited = CellConfig.Load(file);
            edited.Gripper.TurckIp = "10.0.0.7";
            edited.Save();
            Assert.Equal("10.0.0.7", CellConfig.Find("Ginger")!.Gripper.TurckIp);

            Assert.True(CellConfig.Find("Fred") is null, "no shipped Fred profile");
            Assert.Throws<FileNotFoundException>(() => CellConfig.LoadByName("Fred"), "Fred still needs its file");

            string blocker = Path.Combine(root, "a-file");
            File.WriteAllText(blocker, "");
            Environment.SetEnvironmentVariable("DDU_UR10_CELLS", Path.Combine(blocker, "cells"));
            var unsaved = CellConfig.Find("Ginger");
            Assert.True(unsaved is not null && unsaved.FilePath is null, "folder not writable: Ginger's values, unsaved");
            Assert.Equal(CellConfig.Ginger().ToJson(), unsaved!.ToJson());
        }
        finally
        {
            Environment.SetEnvironmentVariable("DDU_UR10_CELLS", before);
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    // ---------- the engine ----------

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

    static PadState Pad(long t, byte lx = 128, byte ly = 128, byte rx = 128, byte ry = 128, byte hat = 8, params PadButton[] buttons)
    {
        uint b = 0;
        foreach (var x in buttons) b |= 1u << (int)x;
        // raw 128 is +0.0039 off centre: inside the dead zone
        return new PadState(t, PadReportKind.Usb, lx, ly, rx, ry, 0, 0, hat, b, 0, null, null, null);
    }

    static (TeleopEngine E, double[] Q) Engine(TeleopMode mode, CellConfig? cell = null)
    {
        cell ??= CellConfig.Ginger();
        var e = new TeleopEngine(mode, cell, cell.TcpZMm / 1000);
        return (e, (double[])e.Home.Clone());
    }

    /// <summary>Runs the engine with a simple Euler arm for n cycles of 8 ms.</summary>
    static void Run(TeleopEngine e, double[] q, Func<long, PadState?> pad, int n, ref long t, string problem = "", bool halted = false)
    {
        Span<double> qd = stackalloc double[6];
        for (int i = 0; i < n; i++)
        {
            t += MonoClock.FromSeconds(0.008);
            e.Step(new TeleopInput { T = t, Dt = 0.008, Q = q, Pad = pad(t), RobotProblem = problem, LinkHalted = halted }, qd);
            for (int j = 0; j < 6; j++) q[j] += qd[j] * 0.008;
        }
    }

    [Test]
    public static void SimStickPushesTcpOutward()
    {
        var (e, q) = Engine(TeleopMode.Sim);
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt), 5, ref t);                       // neutral first (arming)
        var (p0, _) = ArmPoints.Compute(q, e.TcpZ);
        Run(e, q, tt => Pad(tt, ly: 0), 125, ref t);              // left stick fully up = reach out, 1 s
        var (p1, _) = ArmPoints.Compute(q, e.TcpZ);
        var r0 = new V3(p0[ArmPoints.Tcp].X, p0[ArmPoints.Tcp].Y, 0);
        var d = p1[ArmPoints.Tcp] - p0[ArmPoints.Tcp];
        double outward = d.Dot(r0 / r0.Length);
        // 0.15 m/s for 1 s minus the 30 ms acceleration ramp
        Assert.True(outward > 0.12 && outward < 0.16, $"moved {outward:F3} m outward");
        Assert.True(Math.Abs(d.Z) < 0.005, $"height kept ({d.Z:F4} m)");
    }

    [Test]
    public static void RealModeNeedsDeadman()
    {
        var (e, q) = Engine(TeleopMode.Rehearse);
        var start = (double[])q.Clone();
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt), 5, ref t);
        Run(e, q, tt => Pad(tt, ly: 0), 50, ref t);              // no L1: nothing moves
        Assert.True(q.Zip(start, (a, b) => Math.Abs(a - b)).Max() < 1e-12, "no L1, no motion");
        Run(e, q, tt => Pad(tt, ly: 0, buttons: PadButton.L1), 50, ref t);
        Assert.True(q.Zip(start, (a, b) => Math.Abs(a - b)).Max() > 1e-3, "L1 held: moves");
    }

    [Test]
    public static void StickHeldAtConnectDoesNotMove()
    {
        var (e, q) = Engine(TeleopMode.Sim);
        var start = (double[])q.Clone();
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt, ly: 0), 50, ref t);
        Assert.True(q.Zip(start, (a, b) => Math.Abs(a - b)).Max() < 1e-12, "stick held at connect: no motion");
        Assert.True(e.WaitingForNeutral, "waits for neutral sticks");
        Run(e, q, tt => Pad(tt), 2, ref t);
        Run(e, q, tt => Pad(tt, ly: 0), 20, ref t);
        Assert.True(q.Zip(start, (a, b) => Math.Abs(a - b)).Max() > 1e-4, "moves after neutral");
    }

    [Test]
    public static void LockCannotBeClearedByPs()
    {
        var (e, q) = Engine(TeleopMode.Rehearse);
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt, buttons: PadButton.L1), 3, ref t, problem: "safety: PROTECTIVE_STOP");
        Assert.Equal("safety: PROTECTIVE_STOP", e.Locked);
        Run(e, q, tt => Pad(tt, buttons: PadButton.L1), 3, ref t);
        Assert.Equal("safety: PROTECTIVE_STOP", e.Locked, "still locked after the problem cleared");
        Run(e, q, tt => Pad(tt, buttons: [PadButton.L1, PadButton.PS]), 1, ref t);
        Assert.Equal("safety: PROTECTIVE_STOP", e.Locked, "PS has no control action");
    }

    [Test]
    public static void GripperButtonsNeedL1InEitherOrder()
    {
        var (e, q) = Engine(TeleopMode.Rehearse);
        var g = new SimGripper(78, 0.05);
        e.Gripper = g;
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt, buttons: PadButton.Cross), 2, ref t);   // Cross without L1: ignored
        Assert.Near(78, g.Snapshot.WidthMm, 1e-9, "not closed without L1");
        Run(e, q, tt => Pad(tt, buttons: [PadButton.Cross, PadButton.L1]), 1, ref t);   // L1 pressed while Cross held
        Thread.Sleep(80);
        Assert.Near(0, g.Snapshot.WidthMm, 1e-9, "closed");
    }

    [Test]
    public static void TriangleDrivesHome()
    {
        var (e, q) = Engine(TeleopMode.Sim);
        q[0] += 0.3;
        q[2] -= 0.2;
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt), 2, ref t);
        Run(e, q, tt => Pad(tt, buttons: PadButton.Triangle), 1500, ref t);
        Assert.True(q.Zip(e.Home, (a, b) => Math.Abs(a - b)).Max() < 0.006, "at home");
    }

    [Test]
    public static void RealHaltedProgramNeedsL1Press()
    {
        var (e, q) = Engine(TeleopMode.Rehearse);
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt, buttons: PadButton.L1), 3, ref t, halted: true);   // L1 already held: no new press
        Assert.Equal(TeleopRequest.None, e.TakeRequests() & TeleopRequest.Rearm, "no re-arm without a new L1 press");
        Assert.True(e.WaitingForArm, "waiting for L1");
        Run(e, q, tt => Pad(tt), 2, ref t, halted: true);
        Run(e, q, tt => Pad(tt, buttons: PadButton.L1), 1, ref t, halted: true);
        Assert.Equal(TeleopRequest.Rearm, e.TakeRequests() & TeleopRequest.Rearm, "re-arm after L1 press with neutral sticks");
        Run(e, q, tt => Pad(tt, buttons: PadButton.L1), 10, ref t, halted: true);   // within 0.5 s: no new wait
        Assert.False(e.WaitingForArm, "still waiting for the program, not for the user");
    }

    [Test]
    public static void PadStaleHalts()
    {
        var (e, q) = Engine(TeleopMode.Sim);
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt), 2, ref t);
        Run(e, q, tt => Pad(tt, ly: 0), 60, ref t);
        Span<double> qd = stackalloc double[6];
        bool ok = true;
        for (int i = 0; i < 40; i++)
        {
            t += MonoClock.FromSeconds(0.008);
            ok = e.Step(new TeleopInput { T = t, Dt = 0.008, Q = q, Pad = null }, qd);
        }
        Assert.False(ok, "no pad: Step reports false");
        Assert.True(Math.Abs(qd[0]) + Math.Abs(qd[1]) + Math.Abs(qd[2]) < 1e-12, "decelerated to zero within 0.32 s");
    }

    [Test]
    public static void LimitStopsAtWall()
    {
        // arm pointing at +y (the wall at y = 600 mm): reaching out must stop before the wall
        var cell = CellConfig.Ginger();
        var (e, _) = Engine(TeleopMode.Sim, cell);
        double[] q = [-Math.PI / 2, -1.9, 2.3, -Math.PI / 2 + 1.9 - 2.3, -1.5708, 0];   // TCP at y 0.445 m, tool down
        var (p0, _) = ArmPoints.Compute(q, e.TcpZ);
        Assert.True(p0[ArmPoints.Tcp].Y < 0.55, $"starts in front of the wall ({p0[ArmPoints.Tcp].Y:F3})");
        long t = MonoClock.Now;
        Run(e, q, tt => Pad(tt), 2, ref t);
        Run(e, q, tt => Pad(tt, ly: 0), 600, ref t);   // 4.8 s at 0.15 m/s would be 0.7 m
        var (p1, _) = ArmPoints.Compute(q, e.TcpZ);
        double maxY = Enumerable.Range(0, ArmPoints.Count).Where(k => k >= ArmPoints.Tcp).Max(k => p1[k].Y);
        Assert.True(maxY < 0.600 - 0.015 + 0.002, $"gripper stays 15 mm from the wall (max y {maxY:F4})");
        Assert.True(e.LimitHit.Contains("wall"), "reports the wall");
    }

    [Test]
    public static void SimSessionRunsAndFillsHistory()
    {
        var pad = new FakePad();
        using var session = new TeleopSession(TeleopMode.Sim, CellConfig.Ginger(), pad: pad, gripper: new SimGripper());
        session.Start();
        long neutralUntil = MonoClock.Now + MonoClock.FromSeconds(0.1);
        while (MonoClock.Now < neutralUntil)
        {
            pad.Latest = Pad(MonoClock.Now);   // neutral first: arming
            Thread.Sleep(5);
        }
        long end = MonoClock.Now + MonoClock.FromSeconds(0.6);
        while (MonoClock.Now < end)
        {
            pad.Latest = Pad(MonoClock.Now, ly: 0);
            Thread.Sleep(10);
        }
        var s = session.Status;
        Assert.True(s is not null, "status");
        Assert.True(s!.CycleHz == 0 || s.CycleHz > 100, $"cycle rate {s.CycleHz:F0} Hz");
        var (first, last) = session.History.Range;
        Assert.True(MonoClock.SecondsBetween(first, last) > 0.4, "history covers the run");
        Assert.True(session.History.TryGetJoints(last, out var qNow), "joints available");
        Assert.True(Math.Abs(qNow[1] - session.Engine.Home[1]) > 1e-4 || Math.Abs(qNow[2] - session.Engine.Home[2]) > 1e-4, "the arm moved");
    }
}
