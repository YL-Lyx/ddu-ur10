using DDU.UR10.Core.Teleop;

namespace DDU.UR10.Probe;

/// <summary>
/// What UR Teleop's real mode sees before program startup: the <see cref="UrArmLink"/> reads the robot (RTDE outputs
/// only) and runs the read-only preflight (dashboard queries, an input SETUP without START). No command source is set
/// and no program is sent, so nothing is ever written to the robot.
/// </summary>
internal static class TeleopLinkProbe
{
    public static int Run(string host, double seconds)
    {
        using var link = new UrArmLink(host);
        link.Start();
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end && link.Latest is null) Thread.Sleep(50);
        Thread.Sleep(500);
        Console.WriteLine($"link:        {link.Description}, state {link.State}");
        Console.WriteLine($"status:      {link.StatusText}");
        Console.WriteLine($"problem:     '{link.RobotProblem}' (only our program: {link.ProblemIsProgram})");
        var s = link.Latest;
        if (s is null)
        {
            Console.WriteLine("no robot state");
            return 1;
        }
        Console.WriteLine($"robot:       {s.RobotModeName}, safety {s.SafetyModeName}, runtime {s.RuntimeStateName}");
        Console.WriteLine("joints deg:  " + string.Join(" ", s.Q.Select(x => (x * 180 / Math.PI).ToString("F3"))));
        Console.WriteLine($"at rest:     {(s.Qd.Max(Math.Abs) < 1e-3 ? "yes" : "NO")} (max joint speed {s.Qd.Max(Math.Abs):F4} rad/s)");
        try
        {
            var cell = CellConfig.LoadByName("Ginger");
            var past = new CellLimits(cell).Violations(s.Q);
            Console.WriteLine($"cell limits: {(past.Count == 0 ? "inside all of Ginger's limits" : "PAST " + string.Join(", ", past))}" +
                              $"; cell confirmed for real mode: {(cell.ConfirmedByUser ? "yes" : "not yet")}");
        }
        catch (Exception e) { Console.WriteLine("cell limits: " + e.Message); }
        var (first, last) = link.History.Range;
        Console.WriteLine($"history:     {Core.Time.MonoClock.SecondsBetween(first, last):F2} s, rate {link.Controller.Reader.Stats.RateHz:F1} Hz");

        var pre = link.Controller.RunPreflightAsync().GetAwaiter().GetResult();
        Console.WriteLine($"preflight:   {pre.Model} {pre.Version}, {(pre.HasErrors ? "REFUSES: " + pre.Refusal : "would allow a start")}");
        foreach (var c in pre.Checks) Console.WriteLine($"  {c}");
        Console.WriteLine($"programs sent: {(link.Controller.LastScript is null ? "none" : "ONE (unexpected)")}, packages written: {link.Controller.PackagesSent}");
        return 0;
    }
}
