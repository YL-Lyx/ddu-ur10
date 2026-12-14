using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Probe;

/// <summary>Reads the EGH status through the TURCK. Modbus functions 3 and 4 only: nothing is written.</summary>
static class EghProbe
{
    public static int Run(string ip, double seconds)
    {
        using var monitor = new EghMonitor(ip);
        Console.WriteLine($"Connecting to {ip}:502 (Modbus, reads only) ...");
        monitor.Start();

        long start = MonoClock.Now;
        long end = start + MonoClock.FromSeconds(seconds);
        long nextPrint = start;
        long firstReads = -1;
        while (MonoClock.Now < end)
        {
            Thread.Sleep(50);
            if (firstReads < 0 && monitor.Reads > 0) { firstReads = monitor.Reads; start = MonoClock.Now; }
            if (MonoClock.Now >= nextPrint)
            {
                nextPrint += MonoClock.FromSeconds(1);
                var r = monitor.Latest;
                Console.WriteLine($"  status {monitor.Status}, reads {monitor.Reads}" +
                                  (r is null ? "" : $", {r.Status.StatusName}, width {r.Status.WidthMm():F1} mm") +
                                  (monitor.LastError is null ? "" : $", error: {monitor.LastError}"));
            }
        }
        double rate = firstReads < 0 ? 0 : (monitor.Reads - firstReads) / MonoClock.SecondsBetween(start, MonoClock.Now);
        var last = monitor.Latest;
        var d = monitor.Diagnostics;
        monitor.Stop();

        if (last is null)
        {
            Console.WriteLine($"No data. Last error: {monitor.LastError ?? "(none)"}");
            return 1;
        }

        var s = last.Status;
        static string Opt(int? v) => v?.ToString() ?? "(not readable)";
        Console.WriteLine();
        Console.WriteLine($"TURCK           map version {Opt(d?.MapVersion)}, output watchdog {Opt(d?.OutputWatchdogMs)} ms, " +
                          $"connection mode {Opt(d?.ConnectionMode)} (only one writer: {d?.OnlyOneWriter?.ToString() ?? "?"}), " +
                          $"connection timeout {Opt(d?.ConnectionTimeoutS)} s");
        Console.WriteLine($"Port 1 data     {(s.DataValid ? "valid" : "NOT VALID (EGH unplugged or unpowered?)")}");
        Console.WriteLine($"EGH status      {s.StatusName}, referenced {s.Referenced}, success {s.Success}, blocked {s.Blocked}, " +
                          $"end stop {s.EndStop}, command echo {s.ProcessCommand}");
        Console.WriteLine($"Jaws            position {s.PositionMm:F2} mm per jaw, opening between inserts {s.WidthMm():F1} mm (78 = open)");
        Console.WriteLine($"Current output  command {CommandName(last.OutputCommand)}, execute {last.OutputExecute}, " +
                          $"target {last.OutputTargetMm:F2} mm (read back; written by whoever drives the gripper)");
        Console.WriteLine($"Read rate       {rate:F1} Hz");
        return 0;
    }

    static string CommandName(int code) => code switch
    {
        EghProtocol.CmdFastStop => "0 FAST STOP (or nobody writing)",
        EghProtocol.CmdAcknowledge => "1 ACK",
        EghProtocol.CmdReference => "2 REFERENCE",
        EghProtocol.CmdRelease => "3 RELEASE",
        EghProtocol.CmdGrip => "4 GRIP",
        EghProtocol.CmdPosition => "5 POSITION",
        EghProtocol.CmdRelative => "6 RELATIVE",
        EghProtocol.CmdStroke => "7 STROKE",
        EghProtocol.CmdStop => "8 STOP",
        EghProtocol.CmdCalibrate => "9 CALIBRATE",
        _ => code.ToString(),
    };
}
