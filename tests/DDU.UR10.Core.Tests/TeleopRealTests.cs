using DDU.UR10.Core.Pad;
using DDU.UR10.Core.Teleop;
using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>
/// Real-mode teleop end to end against <see cref="FakeUrController"/> (RTDE, 30002 and dashboard on 127.0.0.1):
/// the session's pad steps go through <see cref="UrArmLink"/> and <see cref="Robot.UrController"/> to the program.
/// </summary>
public static class TeleopRealTests
{
    sealed class FakePad : IPadSource
    {
        public volatile PadState? Current;
        public PadState? Latest => Current;
        public PadReaderStatus Status => PadReaderStatus.Reading;
        public string? LastError => null;
        public PadDeviceInfo? Device => null;
        public PadStats Stats => default;
        public void Start() { }
        public void Rebind() { }
        public void Dispose() { }
    }

    static PadState Pad(byte ly = 128, params PadButton[] buttons)
    {
        uint b = 0;
        foreach (var x in buttons) b |= 1u << (int)x;
        return new PadState(MonoClock.Now, PadReportKind.Usb, 128, ly, 128, 128, 0, 0, 8, b, 0, null, null, null);
    }

    /// <summary>Feeds the pad state for <paramref name="seconds"/>, refreshing its time stamp so it never goes stale.</summary>
    static void Hold(FakePad pad, double seconds, byte ly = 128, params PadButton[] buttons)
    {
        long end = MonoClock.Now + MonoClock.FromSeconds(seconds);
        while (MonoClock.Now < end)
        {
            pad.Current = Pad(ly, buttons);
            Thread.Sleep(4);
        }
    }

    static bool HoldUntil(FakePad pad, Func<bool> condition, double seconds, byte ly = 128, params PadButton[] buttons)
    {
        long end = MonoClock.Now + MonoClock.FromSeconds(seconds);
        while (MonoClock.Now < end)
        {
            pad.Current = Pad(ly, buttons);
            if (condition()) return true;
            Thread.Sleep(4);
        }
        return condition();
    }

    static double SentSpeed(FakeUrController fake, int first) =>
        Enumerable.Range(first, 6).Max(i => Math.Abs(fake.InDouble(i)));

    static CellConfig Cell()
    {
        var cell = CellConfig.Ginger();
        cell.Objects = [];      // the fake robot's pose is not Ginger's; keep the safety limits only
        cell.RobotIp = "127.0.0.1";
        return cell;
    }

    [Test]
    public static void LinkRefusesWrongModelBeforeSending()
    {
        using var fake = new FakeUrController { Model = "UR5" };
        using var link = new UrArmLink("127.0.0.1", fake.Options());
        link.Start();
        Assert.True(!link.TryStartProgram(false, out var reason) && reason.Contains("UR5"), reason);
        Assert.Equal(0, fake.ScriptCount, "wrong model received a program");
    }

    [Test]
    public static void RealSessionSendsProgramArmsAndDrives()
    {
        using var fake = new FakeUrController();
        var pad = new FakePad();
        var link = new UrArmLink("127.0.0.1", fake.Options());
        var session = new TeleopSession(TeleopMode.Real, Cell(), arm: link, pad: pad);
        try
        {
            session.Start(startProgram: true);
            Assert.True(HoldUntil(pad, () => link.State == ArmLinkState.Halted && session.Engine.Locked.Length == 0, 5),
                $"Run sends the program, which starts halted, and unlocks (link {link.State}: {link.StatusText}; locked '{session.Engine.Locked}')");
            Assert.Equal(1, fake.ScriptCount, "one program sent");
            Assert.True(fake.ProgramAlive && !fake.ProgramRunning, "the program holds the arm");
            int first = link.Controller.Block!.DoubleBase;

            Hold(pad, 0.4, 0, PadButton.L1);
            Assert.True(SentSpeed(fake, first) == 0 && link.State == ArmLinkState.Halted,
                "stick and L1 held together do not arm: the sticks must be neutral first");

            Hold(pad, 0.1);
            Assert.True(HoldUntil(pad, () => link.State == ArmLinkState.Running, 2, 128, PadButton.L1),
                $"L1 with neutral sticks re-arms (link {link.State}: {link.StatusText})");
            Assert.True(HoldUntil(pad, () => SentSpeed(fake, first) > 0.01, 1.5, 0, PadButton.L1),
                $"L1 + stick sends joint speeds ({SentSpeed(fake, first):F4} rad/s)");

            Assert.True(HoldUntil(pad, () => SentSpeed(fake, first) == 0, 1.0, 0),
                $"releasing L1 sends zeros at once ({SentSpeed(fake, first):F4} rad/s)");
        }
        finally
        {
            session.Dispose();
        }
        Assert.True(!fake.ProgramAlive, "closing the session stops the program");
        Assert.True(link.State is not (ArmLinkState.Running or ArmLinkState.Halted), $"link no longer drives ({link.State})");
    }

    [Test]
    public static void RealSessionLocksOnProtectiveStop()
    {
        using var fake = new FakeUrController();
        var pad = new FakePad();
        var link = new UrArmLink("127.0.0.1", fake.Options());
        using var session = new TeleopSession(TeleopMode.Real, Cell(), arm: link, pad: pad);
        session.Start();
        Assert.True(HoldUntil(pad, () => session.Engine.Locked.Contains("program is not running"), 3),
            $"locked: no program yet ('{session.Engine.Locked}')");
        fake.SafetyMode = 3;   // PROTECTIVE_STOP
        Assert.True(HoldUntil(pad, () => session.Engine.Locked.Contains("safety mode"), 2),
            $"locked on the safety mode ('{session.Engine.Locked}')");
        Assert.True(!link.ProblemIsProgram, "a robot problem, not the program");
        Hold(pad, 0.1, 128, PadButton.PS);
        Hold(pad, 0.3);
        Assert.Equal(0, fake.ScriptCount, "PS during a protective stop does not send the program");
        Assert.True(session.Engine.Locked.Length > 0, "still locked");

        fake.SafetyMode = 1;   // the user reset it on the pendant
        Assert.True(HoldUntil(pad, () => session.Engine.Locked.Contains("program is not running"), 2),
            $"after the reset the lock says the program is missing ('{session.Engine.Locked}')");
        Hold(pad, 0.1, 128, PadButton.PS);
        Hold(pad, 0.3);
        Assert.Equal(0, fake.ScriptCount, "No automatic restart after reset or PS");
    }

    [Test]
    public static void RunRefusesNonNeutralAndNeverRetries()
    {
        using var fake = new FakeUrController();
        var pad = new FakePad();
        var link = new UrArmLink("127.0.0.1", fake.Options());
        using var session = new TeleopSession(TeleopMode.Real, Cell(), arm: link, pad: pad);
        session.Start(startProgram: true);
        Hold(pad, 0.5, 0, PadButton.L1);
        Hold(pad, 0.5);
        Assert.True(session.Engine.Locked.Contains("Release L1"), session.Engine.Locked);
        Assert.Equal(0, fake.ScriptCount, "no delayed start");
    }
}
