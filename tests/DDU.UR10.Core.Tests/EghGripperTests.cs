using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>EghGripper against the in-process EGH simulator on 127.0.0.1 (never a real TURCK).</summary>
public static class EghGripperTests
{
    static bool WaitUntil(Func<bool> condition, double seconds = 10)
    {
        var end = MonoClock.Now + MonoClock.FromSeconds(seconds);
        while (MonoClock.Now < end)
        {
            if (condition()) return true;
            Thread.Sleep(10);
        }
        return condition();
    }

    static string Show(GripperSnapshot s) => string.Create(CultureInfo.InvariantCulture,
        $"connected {s.Connected}, width {s.WidthMm:F1}, busy {s.Busy}, ready {s.Ready}, {s.Level}, '{s.Message}', '{s.LastResult}'");

    static string Mm(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    static EghGripper Connect(EghSimulator sim)
    {
        var g = new EghGripper("127.0.0.1", sim.Port, openWidthMm: sim.OpenWidthMm, strokeMm: sim.StrokeMm);
        Assert.True(WaitUntil(() => g.Snapshot is { Connected: true, Busy: false }), "connected: " + Show(g.Snapshot));
        return g;
    }

    static EghGripper Enabled(EghSimulator sim)
    {
        var g = Connect(sim);
        Assert.True(g.TryEnable(out string reason), "enable accepted: " + reason);
        Assert.True(WaitUntil(() => g.Snapshot.Ready), "ready after enable: " + Show(g.Snapshot));
        return g;
    }

    static GripperSnapshot RunToEnd(EghGripper g, GripperAction action)
    {
        Assert.True(g.TryStart(action, out string reason), $"{action} accepted: {reason}");
        Assert.True(g.Snapshot.Busy, "busy at once");
        Assert.True(WaitUntil(() => !g.Snapshot.Busy), $"{action} finishes: {Show(g.Snapshot)}");
        return g.Snapshot;
    }

    /// <summary>Every write went to PDout as 4 words; none carried command code 0 (FastStop).</summary>
    static void AssertSafeWrites(EghSimulator sim)
    {
        foreach (var w in sim.Writes)
        {
            Assert.Equal((ushort)0x0801, w.Address, "only PDout is written");
            Assert.Equal(4, w.Values.Length, "PDout is written as 4 words");
            Assert.True(w.Command != EghProtocol.CmdFastStop, "never command code 0 (FastStop)");
        }
        Assert.Equal(0, sim.FastStops, "no FastStop in the simulator");
    }

    /// <summary>The command went through the four-phase handshake: parameters with execute 0, execute 1, execute 0.</summary>
    static void AssertHandshake(EghSimulator sim, int command)
    {
        var w = sim.Writes;
        int i = Array.FindIndex(w, x => x.Command == command && x.Execute);
        Assert.True(i >= 1 && i + 1 < w.Length, $"command {command} written with execute 1");
        Assert.True(w[i - 1].Command == command && !w[i - 1].Execute, "parameters first, execute 0");
        Assert.True(w[i + 1].Command == command && !w[i + 1].Execute, "then execute 0, command kept");
        Assert.Equal(1, w.Count(x => x.Command == command && x.Execute), "one rising edge");
    }

    [Test]
    public static void EnablesFromPowerUp()
    {
        using var sim = new EghSimulator(startPositionMm: 10);
        using var g = Connect(sim);
        var s = g.Snapshot;
        Assert.True(sim.Writes[0].IsStopOutputs, "the take-over writes STOP first");
        Assert.Equal("acknowledge after connecting failed: still in error after acknowledge", s.LastResult, "one acknowledge on connect");
        Assert.Equal("error", s.Message, "message");
        Assert.Equal(GripperLevel.Error, s.Level, "level");
        Assert.False(s.Ready, "not ready");
        Assert.Near(58.0, s.WidthMm, 0.01, "width before referencing");
        Assert.False(g.TryStart(GripperAction.Close, out string reason), "close refused in error");
        Assert.Equal("the gripper is in error: enable it (acknowledge and reference)", reason, "reason");

        Assert.True(g.TryEnable(out reason), "enable: " + reason);
        Assert.True(g.Snapshot.Busy, "busy at once");
        Assert.True(WaitUntil(() => !g.Snapshot.Busy), "enable finishes: " + Show(g.Snapshot));
        s = g.Snapshot;
        Assert.Equal("enabled: acknowledged and referenced", s.LastResult, "result");
        Assert.True(s.Ready && s.Connected, "ready: " + Show(s));
        Assert.Equal("ready", s.Message, "message");
        Assert.Equal(GripperLevel.Ok, s.Level, "level");
        Assert.Near(78.0, s.WidthMm, 0.01, "referenced at the open end stop");
        Assert.Equal(EghOutcome.Ok, g.LastCommand?.Outcome, "outcome");
        Assert.Equal("1,1,2", string.Join(",", sim.Latched), "ACK on connect, ACK and REFERENCE on enable");
        AssertHandshake(sim, EghProtocol.CmdReference);
        Assert.Equal(2, g.Diagnostics?.MapVersion, "TURCK map version read");
        AssertSafeWrites(sim);
    }

    [Test]
    public static void ConnectingMovesNothingAndNotReferencedIsRefused()
    {
        using var sim = new EghSimulator(powerUpError: false);
        using var g = Connect(sim);
        var s = g.Snapshot;
        Assert.Equal("ready, not referenced", s.Message, "message");
        Assert.Equal(GripperLevel.Warning, s.Level, "level");
        Assert.False(s.Ready, "not ready");
        Assert.False(g.TryStart(GripperAction.Open, out string reason), "open refused");
        Assert.Equal("the gripper is not referenced: enable it first", reason, "reason");
        Assert.Equal(0, sim.Latched.Length, "no command latched by connecting");
        Assert.True(sim.Writes.All(w => w.IsStopOutputs), "only STOP written (take-over and refresh)");
        Assert.Equal("SCHUNK EGH via TURCK 127.0.0.1:" + sim.Port, g.Description, "description");
    }

    [Test]
    public static void CloseOnNothingSaysNothingBetweenTheInserts()
    {
        using var sim = new EghSimulator();
        using var g = Enabled(sim);
        var s = RunToEnd(g, GripperAction.Close);
        Assert.Equal("closed, nothing between the inserts", s.LastResult, "result");
        Assert.Equal(EghOutcome.NoPart, g.LastCommand?.Outcome, "outcome");
        Assert.Near(-2.0, g.LastCommand!.WidthMm, 0.01, "driver width 78 - 2 x 40");
        Assert.Near(0.0, s.WidthMm, 1e-9, "shown width clamped to 0");
        Assert.True(s.Ready, "ready again");
        AssertHandshake(sim, EghProtocol.CmdGrip);
        var grip = sim.Writes.First(w => w.Command == EghProtocol.CmdGrip);
        Assert.Equal((ushort)0x0200, grip.Values[1], "default force 50 % = code 2");
        AssertSafeWrites(sim);
    }

    [Test]
    public static void CloseOnAPartReportsItsWidth()
    {
        using var sim = new EghSimulator { PartWidthMm = 32.0 };
        using var g = Enabled(sim);
        g.ForcePercent = 75;
        var s = RunToEnd(g, GripperAction.Close);
        Assert.Equal("holding something 32.0 mm wide", s.LastResult, "result");
        Assert.Equal(EghOutcome.Gripped, g.LastCommand?.Outcome, "outcome");
        Assert.Near(32.0, s.WidthMm, 0.01, "width");
        var grip = sim.Writes.First(w => w.Command == EghProtocol.CmdGrip);
        Assert.Equal((ushort)0x0100, grip.Values[1], "75 % = code 1");
        AssertSafeWrites(sim);
    }

    [Test]
    public static void OpenReportsTheOpenWidth()
    {
        using var sim = new EghSimulator { PartWidthMm = 40.0 };
        using var g = Enabled(sim);
        RunToEnd(g, GripperAction.Close);
        var s = RunToEnd(g, GripperAction.Open);
        Assert.Equal("open, 78.0 mm", s.LastResult, "result");
        Assert.Equal(EghOutcome.Released, g.LastCommand?.Outcome, "outcome");
        Assert.Near(78.0, s.WidthMm, 0.01, "width");
        AssertHandshake(sim, EghProtocol.CmdRelease);
        AssertSafeWrites(sim);
    }

    [Test]
    public static void MovesToAWidth()
    {
        using var sim = new EghSimulator();
        using var g = Enabled(sim);
        Assert.False(g.TryMoveTo(90, out string reason), "beyond the open width refused");
        Assert.True(g.TryMoveTo(50, out reason), "move: " + reason);
        Assert.True(WaitUntil(() => !g.Snapshot.Busy), "move finishes");
        var s = g.Snapshot;
        Assert.Equal("at 50.0 mm", s.LastResult, "result");
        Assert.Equal(EghOutcome.Positioned, g.LastCommand?.Outcome, "outcome");
        Assert.Near(50.0, s.WidthMm, 0.01, "width");
        var move = sim.Writes.First(w => w.Command == EghProtocol.CmdPosition);
        Assert.Near(14.0, EghProtocol.RegistersToFloat(move.Values[2], move.Values[3]), 1e-6, "target (78 - 50) / 2 per jaw");
        AssertSafeWrites(sim);
    }

    [Test]
    public static void BusyRefusesAnotherCommand()
    {
        using var sim = new EghSimulator();
        using var g = Enabled(sim);
        Assert.True(g.TryStart(GripperAction.Close, out string reason), reason);   // first grip after referencing: 2 s
        Assert.False(g.TryStart(GripperAction.Open, out reason), "open refused while closing");
        Assert.Equal("the last command is still running", reason, "reason");
        Assert.False(g.TryEnable(out reason), "enable refused while closing");
        Assert.Equal("the last command is still running", reason, "reason");
        Assert.False(g.TryAcknowledge(out reason), "acknowledge refused while closing");
        var s = g.Snapshot;
        Assert.True(s.Busy && !s.Ready, "busy, not ready: " + Show(s));
        Assert.True(s.LastResult.StartsWith("closing", StringComparison.Ordinal), "progress: " + s.LastResult);
        Assert.True(WaitUntil(() => !g.Snapshot.Busy), "close finishes");
        Assert.Equal("closed, nothing between the inserts", g.Snapshot.LastResult, "result");
        Assert.Equal(1, sim.Latched.Count(c => c == EghProtocol.CmdGrip), "one GRIP");
        Assert.Equal(0, sim.Latched.Count(c => c == EghProtocol.CmdRelease), "no RELEASE");
    }

    [Test]
    public static void StopDuringMotionStopsTheJaws()
    {
        using var sim = new EghSimulator();
        using var g = Enabled(sim);
        Assert.True(g.TryStart(GripperAction.Close, out string reason), reason);   // first grip after referencing: 2 s
        Assert.True(WaitUntil(() => sim.WidthMm < 70), "moving");
        g.Stop();
        Assert.True(WaitUntil(() => !g.Snapshot.Busy), "stopped: " + Show(g.Snapshot));
        Assert.False(sim.Moving, "the jaws stand still");
        var s = g.Snapshot;
        Assert.Equal(EghOutcome.Aborted, g.LastCommand?.Outcome, "outcome");
        Assert.True(s.WidthMm > 5 && s.WidthMm < 75, "stopped in between: " + Show(s));
        Assert.Equal($"stopped at {Mm(s.WidthMm)} mm", s.LastResult, "result");
        Assert.Equal(EghProtocol.CmdStop, sim.Latched[^1], "a STOP handshake");
        double w = sim.WidthMm;
        Thread.Sleep(200);
        Assert.Near(w, sim.WidthMm, 1e-9, "no further motion");
        Assert.True(g.Snapshot.Ready, "ready after the stop");
        AssertSafeWrites(sim);
    }

    [Test]
    public static void StopWhenIdleRunsAStopHandshake()
    {
        using var sim = new EghSimulator();
        using var g = Enabled(sim);
        g.Stop();
        Assert.True(g.Snapshot.Busy, "busy at once");
        Assert.True(WaitUntil(() => !g.Snapshot.Busy), "stop finishes");
        Assert.Equal("stopped at 78.0 mm", g.Snapshot.LastResult, "result");
        Assert.Equal(EghOutcome.Ok, g.LastCommand?.Outcome, "outcome");
        Assert.Equal(EghProtocol.CmdStop, sim.Latched[^1], "STOP latched");
        AssertHandshake(sim, EghProtocol.CmdStop);
        AssertSafeWrites(sim);
    }

    [Test]
    public static void TimeoutEndsWithAStop()
    {
        using var sim = new EghSimulator(fullStrokeS: 30, slowFirstGrip: false);
        using var g = Enabled(sim);
        var s = RunToEnd(g, GripperAction.Close);   // the jaws would need 30 s; the grip times out after 3 s
        Assert.Equal(EghOutcome.Timeout, g.LastCommand?.Outcome, "outcome");
        Assert.True(g.LastCommand!.DurationS >= 3.0, "after 3 s");
        Assert.Equal($"stopped at {Mm(s.WidthMm)} mm (timeout)", s.LastResult, "result");
        Assert.False(sim.Moving, "the jaws stand still");
        Assert.Equal(EghProtocol.CmdStop, sim.Latched[^1], "a STOP handshake");
        AssertSafeWrites(sim);
    }

    [Test]
    public static void AnotherControllerIsDetectedRefusedAndTakenBack()
    {
        using var sim = new EghSimulator();
        using var g = Enabled(sim);
        ushort[] theirs = [EghProtocol.ControlWord0(EghProtocol.CmdRelease), 0, 0, 0];
        using var other = new CancellationTokenSource();
        var writer = new Thread(() =>
        {
            while (!other.IsCancellationRequested)
            {
                sim.ExternalWrite(theirs);
                Thread.Sleep(50);
            }
        }) { IsBackground = true };
        writer.Start();
        try
        {
            Assert.True(WaitUntil(() => g.Snapshot.Message == EghGripper.AnotherControllerMessage, 5), "detected: " + Show(g.Snapshot));
            var s = g.Snapshot;
            Assert.False(s.Connected, "not connected while somebody else writes");
            Assert.Equal(GripperLevel.Error, s.Level, "level");
            Assert.Near(78.0, s.WidthMm, 0.01, "the width is still read");
            Assert.False(g.TryStart(GripperAction.Close, out string reason), "close refused");
            Assert.True(reason.StartsWith(EghGripper.AnotherControllerMessage, StringComparison.Ordinal), "reason: " + reason);
            Assert.False(g.TryEnable(out reason), "enable refused");
            int count = sim.Writes.Length;
            g.Stop();
            Thread.Sleep(700);
            Assert.Equal(count, sim.Writes.Length, "let go: no refresh and no STOP over the other controller");
        }
        finally
        {
            other.Cancel();
            writer.Join();
        }

        int before = sim.Writes.Length;
        Assert.True(g.TryAcknowledge(out string why), "acknowledge: " + why);
        Assert.True(WaitUntil(() => g.Snapshot is { Ready: true, Connected: true }), "taken back: " + Show(g.Snapshot));
        Assert.True(sim.Writes[before].IsStopOutputs, "taking back starts with STOP");
        Assert.Equal("acknowledged", g.Snapshot.LastResult, "result");
        Assert.Equal("closed, nothing between the inserts", RunToEnd(g, GripperAction.Close).LastResult, "works again");
        AssertSafeWrites(sim);
    }

    [Test]
    public static void DisposeLeavesStopInTheOutputs()
    {
        using var sim = new EghSimulator();
        var g = Enabled(sim);
        RunToEnd(g, GripperAction.Close);
        Assert.Equal(EghProtocol.CmdGrip, (sim.Outputs[0] >> 8) & 0x7F, "GRIP (execute 0) in the outputs");
        long t0 = MonoClock.Now;
        g.Dispose();
        Assert.True(MonoClock.SecondsBetween(t0, MonoClock.Now) < 2.5, "Dispose returns within about 2 s");
        Assert.True(sim.Writes[^1].IsStopOutputs, "the last write is STOP");
        Assert.True(sim.Outputs.SequenceEqual(new ushort[] { 0x0800, 0, 0, 0 }), "STOP stays in the outputs");
        int count = sim.Writes.Length;
        Thread.Sleep(300);
        Assert.Equal(count, sim.Writes.Length, "nothing written after Dispose");
        Assert.False(g.TryStart(GripperAction.Open, out string reason), "refused after Dispose");
        Assert.Equal("the gripper driver is closed", reason, "reason");
        Assert.Equal(GripperLevel.Offline, g.Snapshot.Level, "offline");
        g.Stop();
        g.Dispose();   // twice is harmless
        AssertSafeWrites(sim);
    }

    [Test]
    public static void DisposeDuringMotionStopsTheJaws()
    {
        using var sim = new EghSimulator();
        var g = Enabled(sim);
        Assert.True(g.TryStart(GripperAction.Close, out string reason), reason);   // first grip after referencing: 2 s
        Assert.True(WaitUntil(() => sim.WidthMm < 70), "moving");
        long t0 = MonoClock.Now;
        g.Dispose();
        Assert.True(MonoClock.SecondsBetween(t0, MonoClock.Now) < 2.5, "Dispose returns within about 2 s");
        Assert.False(sim.Moving, "the jaws stand still");
        Assert.Equal(EghProtocol.CmdStop, sim.Latched[^1], "a STOP handshake");
        Assert.True(sim.Writes[^1].IsStopOutputs, "the last write is STOP");
        AssertSafeWrites(sim);
    }

    [Test]
    public static void ReconnectsAfterTheConnectionDrops()
    {
        using var sim = new EghSimulator();
        using var g = Enabled(sim);
        Assert.Equal(1, sim.Connections, "one connection");
        sim.RefuseConnections = true;
        sim.DropClients();
        Assert.True(WaitUntil(() => !g.Snapshot.Connected, 2), "the loss is seen");
        Thread.Sleep(3000);
        var s = g.Snapshot;
        Assert.Equal("not connected", s.Message, "message");
        Assert.Equal(GripperLevel.Offline, s.Level, "level");
        Assert.True(double.IsNaN(s.WidthMm), "width unknown");
        Assert.True(s.LastResult.StartsWith("no connection: ", StringComparison.Ordinal), "result: " + s.LastResult);
        Assert.False(g.TryStart(GripperAction.Close, out string reason), "refused");
        Assert.True(reason.StartsWith("not connected", StringComparison.Ordinal), "reason: " + reason);
        int attempts = sim.Connections - 1;
        Assert.True(attempts is >= 1 and <= 2, $"one attempt at most every 2 s: {attempts} in 3 s");

        int before = sim.Writes.Length;
        sim.RefuseConnections = false;
        Assert.True(WaitUntil(() => g.Snapshot.Ready, 5), "ready again: " + Show(g.Snapshot));
        var first = sim.Writes[before];
        Assert.True(first.IsStopOutputs, "the reconnect starts with STOP (take-over)");
        Assert.True(first.Connection > 1, "on a new connection");
        Assert.Equal("connected", g.Snapshot.LastResult, "result");
        Assert.Equal("closed, nothing between the inserts", RunToEnd(g, GripperAction.Close).LastResult, "works again");
        AssertSafeWrites(sim);
    }

    [Test]
    public static void InvalidPortDataIsShownAndRefused()
    {
        using var sim = new EghSimulator();
        using var g = Enabled(sim);
        sim.DataValid = false;
        Assert.True(WaitUntil(() => !g.Snapshot.Connected), "seen");
        var s = g.Snapshot;
        Assert.Equal(GripperLevel.Error, s.Level, "level");
        Assert.True(s.Message.StartsWith("no valid data from the EGH", StringComparison.Ordinal), "message: " + s.Message);
        Assert.False(g.TryStart(GripperAction.Close, out string reason), "refused");
        Assert.Equal(s.Message, reason, "reason");
        sim.DataValid = true;
        Assert.True(WaitUntil(() => g.Snapshot.Ready), "ready again");
    }

    [Test]
    public static void RefreshKeepsTheOutputWatchdogQuiet()
    {
        using var sim = new EghSimulator();
        using var g = Enabled(sim);
        sim.OutputWatchdogS = 0.5;   // what the ROS driver assumed for Ginger's TURCK (measured: 0 = outputs kept)
        int before = sim.Writes.Length;
        Thread.Sleep(1500);
        Assert.Equal(0, sim.FastStops, "the watchdog never fired");
        Assert.True(g.Snapshot.Ready, "still ready");
        var idle = sim.Writes.Skip(before).ToArray();
        Assert.True(idle.Length >= 6, $"refreshed: {idle.Length} writes in 1.5 s");
        double maxGap = idle.Zip(idle.Skip(1), (a, b) => MonoClock.SecondsBetween(a.T, b.T)).Max();
        Assert.True(maxGap < 0.4, string.Create(CultureInfo.InvariantCulture, $"largest gap between refreshes {maxGap:F3} s"));
        AssertSafeWrites(sim);
    }

    [Test]
    public static void NotConnectedIsRefusedAndDisposeIsQuick()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();   // nothing listens there now

        var g = new EghGripper("127.0.0.1", port);
        var s = g.Snapshot;
        Assert.False(s.Connected, "not connected");
        Assert.Equal(GripperLevel.Offline, s.Level, "level");
        Assert.False(g.TryStart(GripperAction.Close, out string reason), "close refused");
        Assert.True(reason.StartsWith("not connected", StringComparison.Ordinal) || reason.StartsWith("connecting", StringComparison.Ordinal),
            "reason: " + reason);
        Assert.False(g.TryEnable(out _), "enable refused");
        Assert.False(g.TryAcknowledge(out _), "acknowledge refused");
        g.Stop();
        Assert.True(WaitUntil(() => g.Snapshot.LastResult.StartsWith("no connection: ", StringComparison.Ordinal), 8), Show(g.Snapshot));
        Assert.Equal("not connected", g.Snapshot.Message, "message");
        long t0 = MonoClock.Now;
        g.Dispose();
        Assert.True(MonoClock.SecondsBetween(t0, MonoClock.Now) < 2.5, "Dispose returns within about 2 s");
    }

    [Test]
    public static void ForceSnapsToTheSupportedValues()
    {
        using var sim = new EghSimulator();
        using var g = new EghGripper("127.0.0.1", sim.Port);
        Assert.Equal(50, g.ForcePercent, "default");
        foreach (var (set, expected) in new[] { (60, 50), (70, 75), (90, 100), (0, 50), (200, 100), (int.MinValue, 50), (75, 75) })
        {
            g.ForcePercent = set;
            Assert.Equal(expected, g.ForcePercent, $"{set} %");
        }
    }

    [Test]
    public static void AWholeSessionNeverWritesFastStop()
    {
        using var sim = new EghSimulator { PartWidthMm = 30.0 };
        var g = Enabled(sim);
        Assert.Equal("holding something 30.0 mm wide", RunToEnd(g, GripperAction.Close).LastResult, "close");
        Assert.Equal("open, 78.0 mm", RunToEnd(g, GripperAction.Open).LastResult, "open");
        sim.PartWidthMm = null;
        Assert.True(g.TryMoveTo(60, out string reason), reason);
        Assert.True(WaitUntil(() => !g.Snapshot.Busy), "move");
        g.Stop();
        Assert.True(WaitUntil(() => !g.Snapshot.Busy), "stop");
        Assert.True(g.TryAcknowledge(out reason), reason);
        Assert.True(WaitUntil(() => !g.Snapshot.Busy), "acknowledge");
        Assert.Equal("acknowledged", g.Snapshot.LastResult, "acknowledge result");
        g.Dispose();
        Assert.Equal("1,1,2,4,3,5,8,1", string.Join(",", sim.Latched), "commands latched");
        Assert.True(sim.Writes[^1].IsStopOutputs, "STOP left in the outputs");
        AssertSafeWrites(sim);
    }
}
