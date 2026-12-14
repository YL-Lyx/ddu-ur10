using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Probe;

/// <summary>Reads RTDE outputs only: no input registers, no program, the arm never moves.</summary>
static class RtdeProbe
{
    public static int Run(string ip, double seconds)
    {
        using var reader = new RtdeReader(ip);
        Console.WriteLine($"Connecting to {ip}:{RtdeProtocol.Port} (read-only) ...");
        reader.Start();

        long end = MonoClock.Now + MonoClock.FromSeconds(seconds);
        long nextPrint = MonoClock.Now;
        var tcpInFlange = new List<double[]>();
        double worstGap = 0;

        while (MonoClock.Now < end)
        {
            Thread.Sleep(50);
            var s = reader.Latest;
            if (s is not null)
            {
                var flange = UR10Kinematics.Forward(s.Q);
                var tcp = Pose.FromUrPose(s.TcpPose);
                tcpInFlange.Add(flange.Inverse().Multiply(tcp).ToUrPose());
            }
            var stats = reader.Stats;
            worstGap = Math.Max(worstGap, stats.MaxGapMs);
            if (MonoClock.Now >= nextPrint)
            {
                nextPrint += MonoClock.FromSeconds(1);
                Console.WriteLine($"  status {reader.Status}, {stats.RateHz:F1} Hz, max gap {stats.MaxGapMs:F1} ms, " +
                                  $"packets {stats.Packets}{(reader.LastError is null ? "" : $", error: {reader.LastError}")}");
            }
        }

        var last = reader.Latest;
        reader.Stop();

        if (last is null)
        {
            Console.WriteLine($"No data. Last error: {reader.LastError ?? "(none)"}");
            return 1;
        }

        string Deg(double[] q) => string.Join(", ", q.Select(v => (v * 180 / Math.PI).ToString("F2")));
        string Mm(double[] p) => $"{p[0] * 1000:F1}, {p[1] * 1000:F1}, {p[2] * 1000:F1} mm";
        string Rv(double[] p) => $"{p[3]:F4}, {p[4]:F4}, {p[5]:F4} rad";

        var nominal = UR10Kinematics.Forward(last.Q).ToUrPose();
        Console.WriteLine();
        Console.WriteLine($"Controller      {reader.Version}, RTDE protocol {reader.ProtocolVersion}");
        Console.WriteLine($"Variables       {string.Join(", ", reader.Variables)}");
        Console.WriteLine($"Modes           robot {last.RobotModeName}, safety {last.SafetyModeName}, program {last.RuntimeStateName}");
        Console.WriteLine($"Speed           slider {last.TargetSpeedFraction:P0}, scaling {last.SpeedScaling:F3}");
        Console.WriteLine($"Joints          {Deg(last.Q)} deg");
        Console.WriteLine($"Joint speeds    {string.Join(", ", last.Qd.Select(v => v.ToString("F4")))} rad/s");
        Console.WriteLine($"TCP (robot)     {Mm(last.TcpPose)} | {Rv(last.TcpPose)}");
        Console.WriteLine($"Flange (our FK) {Mm(nominal)} | {Rv(nominal)}");

        if (tcpInFlange.Count > 0)
        {
            // The pendant TCP expressed in the flange frame, from our nominal FK and the controller's calibrated pose.
            double[] mean = new double[6];
            foreach (var t in tcpInFlange) for (int i = 0; i < 6; i++) mean[i] += t[i] / tcpInFlange.Count;
            double spread = tcpInFlange.Max(t => Math.Sqrt(
                Math.Pow(t[0] - mean[0], 2) + Math.Pow(t[1] - mean[1], 2) + Math.Pow(t[2] - mean[2], 2))) * 1000;
            Console.WriteLine($"TCP in flange   {Mm(mean)} | {Rv(mean)} (spread {spread:F2} mm over {tcpInFlange.Count} samples)");
            Console.WriteLine("                = pendant TCP seen through our nominal FK; differs from the pendant value by the");
            Console.WriteLine("                  robot's calibration (a few mm).");
        }

        var (first, lastT) = reader.History.Range;
        Console.WriteLine($"History         {reader.History.Count} samples over {MonoClock.SecondsBetween(first, lastT):F2} s; " +
                          $"worst gap {worstGap:F1} ms; still now: {reader.History.IsStill(lastT - MonoClock.FromSeconds(0.25), 0.2)}");
        return 0;
    }
}
