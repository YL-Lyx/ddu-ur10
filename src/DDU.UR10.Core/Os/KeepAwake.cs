using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DDU.UR10.Core.Os;

/// <summary>
/// Keeps the computer and its display from sleeping while a teleop session runs (pad input is not user activity).
/// Windows: the thread's execution state. macOS: Apple's caffeinate, which also ends when this process ends.
/// </summary>
public static class KeepAwake
{
    const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001, EsDisplayRequired = 0x00000002;
    static int count;
    static Process? caffeinate;

    /// <summary>Call on the UI thread (on Windows the state belongs to the calling thread).</summary>
    public static void Acquire()
    {
        if (count++ > 0) return;
        if (OperatingSystem.IsWindows()) SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
        else if (OperatingSystem.IsMacOS()) StartCaffeinate();
    }

    public static void Release()
    {
        if (count == 0 || --count > 0) return;
        if (OperatingSystem.IsWindows()) SetThreadExecutionState(EsContinuous);
        else StopCaffeinate();
    }

    /// <summary>The running caffeinate, for the tests.</summary>
    internal static Process? Helper => caffeinate;

    static void StartCaffeinate()
    {
        try
        {
            caffeinate = Process.Start(new ProcessStartInfo("/usr/bin/caffeinate",
                ["-d", "-i", "-w", Environment.ProcessId.ToString(CultureInfo.InvariantCulture)]));
        }
        catch (Exception)
        {
            caffeinate = null;   // the Mac may sleep; teleop itself works
        }
    }

    static void StopCaffeinate()
    {
        var p = caffeinate;
        caffeinate = null;
        if (p is null) return;
        try { p.Kill(); }
        catch (Exception) { }   // it has ended already
        p.Dispose();
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
}
