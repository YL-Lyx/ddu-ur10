using System.Diagnostics;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Ros;

namespace DDU.UR10.Probe;

/// <summary>
/// Read-only checks of the DDU-UR10-ROS2 environment from Windows. Subscribes and calls /compute_fk only:
/// publishes nothing, sends no goals, so nothing can move (and the "sim" profile has no real robot anyway).
/// </summary>
static class RosProbe
{
    /// <summary>What RosEnvironment.Check sees (WSL, the distro, its version).</summary>
    public static int Env()
    {
        var s = RosEnvironment.Check();
        Console.WriteLine($"  Windows build      {s.WindowsBuild}");
        Console.WriteLine($"  WSL installed      {s.WslInstalled} (version {s.WslVersion ?? "-"})");
        Console.WriteLine($"  {RosEnvironment.DistroName,-18} {(s.DistroInstalled ? "installed, version " + (s.DistroVersion ?? "?") : "not installed")}");
        Console.WriteLine($"  ready              {(s.Ready ? "yes" : "no: " + s.Problem)}");
        return s.Ready ? 0 : 1;
    }

    public static int Run(Uri uri, double seconds) => RunAsync(uri, seconds).GetAwaiter().GetResult();

    static async Task<int> RunAsync(Uri uri, double seconds)
    {
        Console.WriteLine($"Connecting to {uri} ...");
        using var client = new RosbridgeClient(uri);
        var sw = Stopwatch.StartNew();
        await client.ConnectAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine($"  connected in {sw.ElapsedMilliseconds} ms");

        // 1. /joint_states, throttled by the bridge to one message per 40 ms (25 Hz).
        RosJointState? latest = null;
        double firstStamp = double.NaN, lastStamp = double.NaN;
        using (var sub = client.Subscribe("/joint_states", "sensor_msgs/msg/JointState", m =>
               {
                   var js = RosJointState.Parse(m);
                   if (double.IsNaN(firstStamp)) firstStamp = js.StampSeconds;
                   lastStamp = js.StampSeconds;
                   Volatile.Write(ref latest, js);
               }, throttleMs: 40, queueLength: 1))
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            Console.WriteLine($"  /joint_states      {sub.Count} messages in {seconds:0.#} s = {sub.Count / seconds:0.0} Hz (throttle 40 ms)");
        }
        var state = Volatile.Read(ref latest);
        if (state is null) { Console.WriteLine("  no /joint_states received"); return 1; }
        Console.WriteLine($"  joints             {string.Join(", ", state.Names)}");
        if (!state.TryGetArm(out var q)) { Console.WriteLine("  the six UR arm joints are missing"); return 1; }
        Console.WriteLine($"  arm q (rad)        {string.Join(", ", q.Select(v => v.ToString("0.####")))}");

        // 2. /compute_fk for the current joints and two other poses: MoveIt (in "base") vs the plugin's nominal FK.
        double[][] poses = [q, [0.3, -1.2, 1.4, -0.5, 1.1, 0.7], [-1.0, -2.0, -1.0, -1.7, 1.57, 0.4]];
        var times = new List<double>();
        double worstMm = 0, worstDeg = 0;
        foreach (var joints in poses)
        {
            var req = MoveItRequests.PositionFk("base", ["tool0", "egh_tcp"], RosJointState.ArmJoints, joints);
            for (int i = 0; i < 10; i++)
            {
                sw.Restart();
                var values = await client.CallServiceAsync(MoveItRequests.ComputeFk, req, TimeSpan.FromSeconds(5), MoveItRequests.ComputeFkType);
                times.Add(sw.Elapsed.TotalMilliseconds);
                if (i > 0) continue;
                var fk = MoveItRequests.ParsePositionFk(values);
                var nominal = UR10Kinematics.Forward(joints);
                var (d, a) = RosGeometry.Difference(fk[0], nominal);
                worstMm = Math.Max(worstMm, d * 1000);
                worstDeg = Math.Max(worstDeg, a * 180 / Math.PI);
                // egh_tcp should be tool0 moved 187.5 mm along its z axis.
                var tcpExpected = nominal * Pose.Translation(0, 0, 0.1875);
                var (dt, _) = RosGeometry.Difference(fk[1], tcpExpected);
                Console.WriteLine($"  FK tool0 vs plugin {d * 1000:0.000} mm, {a * 180 / Math.PI:0.0000} deg;  egh_tcp vs tool0+187.5 mm {dt * 1000:0.000} mm"
                                  + $"   (tool0 at {fk[0].X * 1000:0.0}, {fk[0].Y * 1000:0.0}, {fk[0].Z * 1000:0.0} mm)");
            }
        }
        times.Sort();
        Console.WriteLine($"  /compute_fk RTT    {times.Count} calls: min {times[0]:0.0} ms, median {times[times.Count / 2]:0.0} ms, max {times[^1]:0.0} ms");
        Console.WriteLine($"  worst FK mismatch  {worstMm:0.000} mm, {worstDeg:0.0000} deg");
        await client.CloseAsync();
        return worstMm < 1 && worstDeg < 0.01 ? 0 : 1;
    }
}
