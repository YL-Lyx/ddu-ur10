using System.Net;
using System.Net.Sockets;
using DDU.UR10.Core.Net;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

public static class RtdeTests
{
    static bool WaitUntil(Func<bool> condition, double seconds = 5)
    {
        var end = MonoClock.Now + MonoClock.FromSeconds(seconds);
        while (MonoClock.Now < end)
        {
            if (condition()) return true;
            Thread.Sleep(10);
        }
        return condition();
    }

    [Test]
    public static void ReaderStreamsAndFillsHistory()
    {
        using var server = new FakeRtdeServer();
        using var reader = new RtdeReader("127.0.0.1", port: server.Port);
        reader.Start();
        Assert.True(WaitUntil(() => reader.History.Count >= 50), $"50 samples (status {reader.Status}, error {reader.LastError})");
        Assert.Equal(RtdeReaderStatus.Streaming, reader.Status, "status");
        Assert.Equal(2, reader.ProtocolVersion, "protocol");
        Assert.Equal("3.15.8.106", reader.Version?.ToString(), "controller version");

        var s = reader.Latest!;
        Assert.Near(s.RobotTime, s.Q[0], 1e-12, "q0 = robot time");
        Assert.Near(0.5 + s.RobotTime, s.Q[5], 1e-12, "q5");
        Assert.Equal(7, s.RobotMode, "robot mode");
        Assert.True(s.IsRunningNormal, "RUNNING + NORMAL");
        Assert.Equal("STOPPED", s.RuntimeStateName, "runtime state");
        Assert.Near(0.5, s.TargetSpeedFraction, 1e-12, "target speed fraction");

        var (first, last) = reader.History.Range;
        Assert.True(last > first, "history range");
        Assert.True(reader.History.TryGetJoints(first + (last - first) / 2, out _), "lookup in the middle");

        reader.Stop();
        Assert.Equal(RtdeReaderStatus.Stopped, reader.Status, "stopped");
    }

    [Test]
    public static void OptionalVariablesAreDroppedWhenUnknown()
    {
        using var server = new FakeRtdeServer(notFound: ["target_speed_fraction", "runtime_state"]);
        using var reader = new RtdeReader("127.0.0.1", port: server.Port);
        reader.Start();
        Assert.True(WaitUntil(() => reader.Latest is not null), $"a state (error {reader.LastError})");
        Assert.False(reader.Variables.Contains("target_speed_fraction"), "dropped variable");
        var s = reader.Latest!;   // read once: the reader replaces it every packet
        Assert.True(double.IsNaN(s.TargetSpeedFraction), "NaN when not available");
        Assert.Equal(-1, s.RuntimeState, "runtime state unknown");
        Assert.Near(1.0, s.SpeedScaling, 1e-12, "speed scaling still read");
    }

    [Test]
    public static void MissingEssentialVariableFaults()
    {
        using var server = new FakeRtdeServer(notFound: ["actual_q"]);
        using var reader = new RtdeReader("127.0.0.1", port: server.Port);
        reader.Start();
        Assert.True(WaitUntil(() => reader.Status == RtdeReaderStatus.Faulted), "faulted");
        Assert.True(reader.LastError?.Contains("actual_q") == true, $"error names the variable: {reader.LastError}");
    }

    [Test]
    public static void ProtocolV1Fallback()
    {
        using var server = new FakeRtdeServer(maxProtocol: 1);
        using var reader = new RtdeReader("127.0.0.1", port: server.Port);
        reader.Start();
        Assert.True(WaitUntil(() => reader.History.Count >= 20), $"20 samples over v1 (error {reader.LastError})");
        Assert.Equal(1, reader.ProtocolVersion, "protocol");
        var s = reader.Latest!;   // read once: the reader replaces it every packet
        Assert.Near(s.RobotTime, s.Q[0], 1e-12, "q0 = robot time");
    }

    [Test]
    public static void ReconnectsAfterTheRobotDropsTheConnection()
    {
        using var server = new FakeRtdeServer(dropAfterPackages: 30);
        using var reader = new RtdeReader("127.0.0.1", port: server.Port);
        reader.Start();
        Assert.True(WaitUntil(() => server.Connections >= 2 && reader.Status == RtdeReaderStatus.Streaming, 6),
            $"reconnected (connections {server.Connections}, status {reader.Status}, error {reader.LastError})");
    }

    [Test]
    public static void RefusedConnectionIsClassified()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();   // nothing listens on this port now

        try
        {
            RtdeConnection.Open("127.0.0.1", port, TimeSpan.FromSeconds(4)).Dispose();
            Assert.True(false, "connection should fail");
        }
        catch (ConnectFailureException e)
        {
            Assert.Equal(ConnectFailureKind.Refused, e.Kind, "kind");
        }
    }

    [Test]
    public static void ClockMapperRemovesArrivalJitter()
    {
        var mapper = new ClockMapper();
        var random = new Random(1);
        long baseTicks = MonoClock.FromSeconds(1000);
        long previous = 0;
        for (int n = 0; n < 500; n++)
        {
            double robot = 0.008 * n;
            long jitter = MonoClock.FromSeconds(random.NextDouble() * 0.003);
            long arrival = baseTicks + MonoClock.FromSeconds(robot) + MonoClock.FromSeconds(0.0005) + jitter;
            long mapped = mapper.Map(robot, arrival);
            Assert.True(mapped <= arrival, "never later than arrival");
            if (n >= 100)
            {
                // After the least-delayed packets have been seen, steps are exactly 8 ms (± drift allowance).
                Assert.Near(0.008, MonoClock.SecondsBetween(previous, mapped), 0.0002, $"step {n}");
            }
            previous = mapped;
        }
    }

    [Test]
    public static void ClockMapperFollowsControllerRestart()
    {
        var mapper = new ClockMapper();
        long now = MonoClock.FromSeconds(500);
        mapper.Map(100.0, now);
        long after = mapper.Map(0.008, now + MonoClock.FromSeconds(0.008));   // controller clock went back
        Assert.Near(0.008, MonoClock.SecondsBetween(now, after), 1e-6, "re-anchored");
    }
}
