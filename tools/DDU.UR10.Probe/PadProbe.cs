using DDU.UR10.Core.Pad;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Probe;

/// <summary>Reads the DualSense over raw HID (read access only; nothing is sent to the controller).</summary>
static class PadProbe
{
    public static int Run(double seconds)
    {
        var devices = PadDevices.Find();
        Console.WriteLine($"Controllers     {(devices.Count == 0 ? "none" : string.Join("; ", devices.Select(d => $"{d} (input report {d.InputReportLength} bytes)")))}");
        Console.WriteLine($"Steam running   {PadDevices.SteamRunning()}");
        if (devices.Count == 0) return 1;

        using var reader = new PadReader();
        reader.Start();
        long end = MonoClock.Now + MonoClock.FromSeconds(seconds);
        long nextPrint = MonoClock.Now + MonoClock.FromSeconds(0.5);
        double worstGap = 0;
        var seen = new HashSet<PadButton>();
        while (MonoClock.Now < end)
        {
            Thread.Sleep(20);
            var s = reader.Latest;
            if (s is not null) foreach (var b in s.PressedButtons()) seen.Add(b);
            if (MonoClock.Now < nextPrint) continue;
            nextPrint += MonoClock.FromSeconds(1);
            var st = reader.Stats;
            worstGap = Math.Max(worstGap, st.MaxGapMs);
            Console.WriteLine($"  {reader.Status}, {st.RateHz:F0} Hz, max gap {st.MaxGapMs:F1} ms, accepted {st.Accepted}, " +
                              $"repeated {st.Repeated}, rejected {st.Rejected}" +
                              (s is null ? "" : $" | L ({s.LeftX:+0.00;-0.00}, {s.LeftY:+0.00;-0.00}) R ({s.RightX:+0.00;-0.00}, {s.RightY:+0.00;-0.00}) " +
                                                $"dpad ({s.DpadX}, {s.DpadY}) [{string.Join(" ", s.PressedButtons())}]") +
                              (reader.LastError is null ? "" : $" | {reader.LastError}"));
        }
        var last = reader.Latest;
        var stats = reader.Stats;
        reader.Stop();

        Console.WriteLine();
        if (last is null)
        {
            Console.WriteLine($"No reports. Last error: {reader.LastError ?? "(none)"}");
            return 1;
        }
        Console.WriteLine($"Bound           {reader.Device}, report kind {last.Kind}");
        Console.WriteLine($"Battery         {(last.BatteryPercent is int pct ? $"{pct} %" : "unknown")}, charging state {last.ChargingState?.ToString() ?? "unknown"}");
        Console.WriteLine($"Reports         accepted {stats.Accepted}, repeated (not fresh) {stats.Repeated}, rejected {stats.Rejected}; " +
                          $"worst gap {worstGap:F1} ms");
        Console.WriteLine($"Sticks neutral  {last.SticksNeutral}");
        Console.WriteLine($"Buttons seen    {(seen.Count == 0 ? "none" : string.Join(" ", seen.Order()))}");
        return 0;
    }
}
