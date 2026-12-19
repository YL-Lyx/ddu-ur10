using System.Runtime.Versioning;
using DDU.UR10.Core.Pad;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>The controller drivers of this system, without or with a controller.</summary>
public static class PadReaderTests
{
    [Test]
    public static void SearchesForControllers()
    {
        var pads = PadDevices.Find();
        Console.WriteLine($"    {pads.Count} DualSense: {string.Join("; ", pads)}");
        PadDevices.SteamRunning();
        using var reader = new PadReader();
        reader.Start();
        for (int i = 0; i < 30 && reader.LastError is null && reader.Status != PadReaderStatus.Reading; i++) Thread.Sleep(100);
        if (pads.Count == 0)
            Assert.True(reader.LastError?.StartsWith("No DualSense found", StringComparison.Ordinal) == true, "says that none is there: " + reader.LastError);
        reader.Stop();
        Assert.Equal(PadReaderStatus.Stopped, reader.Status);
    }

    /// <summary>macOS: opens a real device of the Mac (keyboard, mouse, ...), listens and closes it again.</summary>
    [Test]
    public static void OpensAndClosesADeviceOnMac()
    {
        if (OperatingSystem.IsMacOS()) OpenDevices();
        else Console.WriteLine("    (macOS only)");
    }

    [SupportedOSPlatform("macos")]
    static void OpenDevices()
    {
        var devices = MacHid.Devices();
        foreach (var d in devices)
            Console.WriteLine($"    {d.Path} \"{d.Product}\" usage {d.UsagePage:X2}/{d.Usage:X2}, reports up to {d.ReportLength} bytes");
        if (devices.Count == 0) return;
        Assert.True(devices.All(d => d.Path.Length > 0), "every device has a path");
        int opened = 0;
        foreach (var d in devices.Take(4))
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(0.4));
            try
            {
                MacHid.Read(d.Path, d.Product, d.ReportLength, () => opened++, _ => { }, stop.Token);
            }
            catch (IOException e)
            {
                Console.WriteLine("    " + e.Message);   // the Mac asks the user before a program may listen to a keyboard
            }
        }
        Console.WriteLine($"    {opened} opened and closed");
        Assert.Throws<IOException>(() => MacHid.Read("no such device", "pad", 64, () => { }, _ => { }, CancellationToken.None), "a device that is gone");
    }

    /// <summary>With DDU_UR10_TEST_PAD=1: a DualSense (or the stand-in Mac/fakepad.c) is connected and must be read.</summary>
    [Test]
    public static void ReadsTheConnectedController()
    {
        if (Environment.GetEnvironmentVariable("DDU_UR10_TEST_PAD") != "1") { Console.WriteLine("    (needs a controller: DDU_UR10_TEST_PAD=1)"); return; }
        using var reader = new PadReader();
        reader.Start();
        for (int i = 0; i < 50 && reader.Stats.Accepted < 200; i++) Thread.Sleep(100);
        var s = reader.Stats;
        Console.WriteLine($"    {reader.Device}: {s.Accepted} reports, {s.RateHz:0} per second, largest gap {s.MaxGapMs:0.0} ms, rejected {s.Rejected}; {reader.LastError}");
        Assert.True(s.Accepted >= 200, "reports arrive");
        Assert.Equal(PadReaderStatus.Reading, reader.Status);
        if (Environment.GetEnvironmentVariable("FAKEPAD_UNPLUG_AFTER") is null) return;

        // The stand-in holds the left stick to the right and presses Cross; it is unplugged and comes back.
        var state = reader.Latest!;
        Assert.True(Math.Abs(state.LeftX - PadState.Stick(200)) < 1e-9 && state.LeftX > 0.2 && state.LeftY == 0 && state.RightX == 0, $"sticks {state.LeftX:0.00} {state.LeftY:0.00} {state.RightX:0.00}");
        Assert.Equal("Cross", string.Join(",", state.PressedButtons()));
        Assert.True(Until(5, () => reader.Latest is null), "no state is kept after the controller was unplugged");
        Assert.True(Until(5, () => reader.LastError is not null), "says what happened");
        Console.WriteLine("    unplugged: " + reader.LastError);
        Assert.True(Until(8, () => reader.Status == PadReaderStatus.Reading && reader.Latest is not null), "reads again after it was plugged in");
        var s2 = reader.Stats;
        Console.WriteLine($"    plugged in again: {s2.Accepted} reports, rejected {s2.Rejected}");

        static bool Until(double seconds, Func<bool> done)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                if (done()) return true;
                Thread.Sleep(5);
            }
            return false;
        }
    }
}
