using System.Diagnostics;

namespace DDU.UR10.Core.Time;

/// <summary>
/// The one clock shared by teleop and vision. Every internal timestamp is a <see cref="long"/> in Stopwatch ticks
/// (<see cref="Now"/>). Stopwatch ticks never jump; DateTime.UtcNow can step when Windows syncs its time.
/// UTC is only for display, logs and files, converted through one anchor taken when the class is first used.
/// </summary>
public static class MonoClock
{
    static readonly long AnchorTicks;
    static readonly DateTime AnchorUtc;

    static MonoClock()
    {
        AnchorUtc = DateTime.UtcNow;
        AnchorTicks = Stopwatch.GetTimestamp();
    }

    /// <summary>Current time in Stopwatch ticks.</summary>
    public static long Now => Stopwatch.GetTimestamp();

    /// <summary>Stopwatch ticks per second.</summary>
    public static long Frequency => Stopwatch.Frequency;

    /// <summary>Converts a tick count (a duration) to seconds.</summary>
    public static double ToSeconds(long ticks) => ticks / (double)Stopwatch.Frequency;

    /// <summary>Converts seconds (a duration) to a tick count, rounded to the nearest tick.</summary>
    public static long FromSeconds(double seconds) => (long)Math.Round(seconds * Stopwatch.Frequency);

    /// <summary>Seconds from <paramref name="from"/> to <paramref name="to"/> (negative if <paramref name="to"/> is earlier).</summary>
    public static double SecondsBetween(long from, long to) => (to - from) / (double)Stopwatch.Frequency;

    /// <summary>Converts a timestamp to UTC, for display, logs and files only.</summary>
    public static DateTime ToUtc(long ticks)
    {
        long timeSpanTicks = (long)((Int128)(ticks - AnchorTicks) * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
        return AnchorUtc.AddTicks(timeSpanTicks);
    }

    /// <summary>Converts a UTC (or local) time to a timestamp. Unspecified kind is treated as UTC.</summary>
    public static long FromUtc(DateTime time)
    {
        DateTime utc = time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time;
        long timeSpanTicks = (utc - AnchorUtc).Ticks;
        return AnchorTicks + (long)((Int128)timeSpanTicks * Stopwatch.Frequency / TimeSpan.TicksPerSecond);
    }
}
