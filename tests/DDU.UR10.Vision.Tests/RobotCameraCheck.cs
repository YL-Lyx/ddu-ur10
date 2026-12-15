using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Vision.Tests;

/// <summary>
/// Live, read-only check of the camera and robot data together: the camera hub receives frames (from a phone or
/// conformance/fake_phone.py), the teleop side's RtdeReader reads the robot (output recipe only: it never sends a
/// program and never moves the arm), and every second one frame is located in the joint history.
///   robot &lt;robot ip&gt; &lt;seconds&gt; [--state &lt;hub state folder&gt;]
/// </summary>
internal static class RobotCameraCheck
{
    // Ginger's hand-eye (phone camera on the gripper) as solved by solve_views.py (~/.phone_vision/grasp/solved.npz, 2026-12): camera in the tool
    // frame (TCP 187.5 mm along the flange z axis), rotation R0 * Rodrigues(rv), place in mm.
    static readonly double[] RotationVector = [0.0719, 0.2037, -0.0307];
    static readonly double[] PlaceMm = [46.8345, -86.98, -25.8249];
    const double TcpMetres = 0.1875;

    public static Pose GingerHandEye()
    {
        var r0 = new Pose(0, -1, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0);
        var rv = Pose.FromUrPose([0, 0, 0, RotationVector[0], RotationVector[1], RotationVector[2]]);
        var inTool = Pose.Translation(PlaceMm[0] / 1000, PlaceMm[1] / 1000, PlaceMm[2] / 1000) * (r0 * rv);
        return Pose.Translation(0, 0, TcpMetres) * inTool;
    }

    public static int Run(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("usage: robot <robot ip> <seconds> [--state <folder>]"); return 2; }
        string ip = args[0];
        double seconds = double.Parse(args[1], CultureInfo.InvariantCulture);
        string state = args.Length >= 4 && args[2] == "--state" ? args[3]
            : Path.Combine(Path.GetTempPath(), "ddu-ur10-robot-camera-check");

        using var hub = new CameraHub(new CameraHubOptions { StateDirectory = state, LocalApi = true, Log = Console.WriteLine });
        hub.Start();
        using var reader = new RtdeReader(ip);
        reader.Start();
        var handEye = GingerHandEye();
        var tcp = Pose.Translation(0, 0, TcpMetres);
        int located = 0, withJoints = 0, still = 0;
        var end = DateTime.UtcNow.AddSeconds(seconds);
        long lastSeq = -1;
        while (DateTime.UtcNow < end)
        {
            Thread.Sleep(1000);
            var s = reader.Stats;
            var robot = reader.Latest;
            string robotText = robot is null
                ? $"RTDE {reader.Status} {reader.LastError}"
                : string.Create(CultureInfo.InvariantCulture,
                    $"RTDE {reader.Status} {s.RateHz:0.0} Hz, max gap {s.MaxGapMs:0.0} ms, {robot.RobotModeName}/{robot.SafetyModeName}/{robot.RuntimeStateName}");
            var frame = hub.Latest;
            if (frame is null || frame.Seq == lastSeq || !hub.IsLive)
            {
                Console.WriteLine($"{robotText} | camera {hub.Stage}");
                continue;
            }
            lastSeq = frame.Seq;
            var posed = CameraImage.Locate(frame, reader.History, handEye);
            located++;
            var (first, last) = reader.History.Range;
            double behind = MonoClock.ToSeconds(last - frame.Captured) * 1000;
            Console.WriteLine(robotText);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  frame #{frame.Seq} {frame.Width}x{frame.Height}, captured {MonoClock.ToSeconds(MonoClock.Now - frame.Captured) * 1000:0} ms ago, " +
                $"history covers it ({behind:0} ms after it, {MonoClock.ToSeconds(last - first):0.0} s stored)"));
            if (posed.Joints is null)
            {
                Console.WriteLine("  NO joint angles at the capture time");
                continue;
            }
            withJoints++;
            if (posed.Still == true) still++;
            string q = string.Join(", ", posed.Joints.Select(a => (a * 180 / Math.PI).ToString("0.00", CultureInfo.InvariantCulture)));
            Console.WriteLine($"  joints [{q}] deg, still {posed.Still?.ToString() ?? "unknown"}, flange {(posed.CalibratedFlange ? "calibrated" : "nominal FK")}");
            if (robot is not null && posed.Flange is Pose flange && posed.Camera is Pose cam)
            {
                var controllerTcp = Pose.FromUrPose(robot.TcpPose);
                var ourTcp = flange * tcp;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  TCP nominal FK vs controller: {ourTcp.DistanceTo(controllerTcp) * 1000:0.0} mm, {ourTcp.AngleTo(controllerTcp) * 180 / Math.PI:0.00} deg"));
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  camera at ({cam.X * 1000:0.0}, {cam.Y * 1000:0.0}, {cam.Z * 1000:0.0}) mm, looking ({cam.R02:0.000}, {cam.R12:0.000}, {cam.R22:0.000}), " +
                    $"{cam.DistanceTo(controllerTcp) * 1000:0.0} mm from the controller TCP"));
            }
        }
        reader.Stop();
        Console.WriteLine($"Summary: {located} frames located, {withJoints} with joint angles, {still} with the arm still.");
        return located > 0 && withJoints == located ? 0 : 1;
    }
}
