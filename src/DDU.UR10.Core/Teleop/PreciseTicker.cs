using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Teleop;

/// <summary>
/// Waits until a deadline with ~0.5 ms precision on Windows 10 1803+ (high-resolution waitable timer), without changing
/// the system timer resolution. Elsewhere falls back to Thread.Sleep(1) plus a short spin. For the sim loop only: the real
/// robot is paced by its RTDE packets.
/// </summary>
public sealed class PreciseTicker : IDisposable
{
    const uint CreateWaitableTimerHighResolution = 0x00000002;
    const uint TimerAllAccess = 0x1F0003;

    nint timer;

    public PreciseTicker()
    {
        if (OperatingSystem.IsWindows())
        {
            try { timer = CreateWaitableTimerExW(0, null, CreateWaitableTimerHighResolution, TimerAllAccess); }
            catch (DllNotFoundException) { timer = 0; }
            catch (EntryPointNotFoundException) { timer = 0; }
        }
    }

    /// <summary>True when the high-resolution timer is in use.</summary>
    public bool HighResolution => timer != 0;

    /// <summary>Returns at or shortly after <paramref name="deadline"/> (MonoClock ticks).</summary>
    public void WaitUntil(long deadline)
    {
        while (true)
        {
            double left = MonoClock.SecondsBetween(MonoClock.Now, deadline);
            if (left <= 0) return;
            if (OperatingSystem.IsWindows() && timer != 0 && left > 0.0003)
            {
                long due = -(long)((left - 0.0002) * 1e7);   // relative, 100 ns units
                if (due < 0 && SetWaitableTimerEx(timer, ref due, 0, 0, 0, 0, 0))
                {
                    WaitForSingleObject(timer, 100);
                    continue;
                }
            }
            if (left > 0.002) Thread.Sleep(1);
            else Thread.SpinWait(50);
        }
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows() && timer != 0)
        {
            CloseHandle(timer);
            timer = 0;
        }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWaitableTimerEx(nint timer, ref long dueTime, int period, nint completion, nint arg, nint wakeContext, uint tolerableDelay);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(nint handle);
}
