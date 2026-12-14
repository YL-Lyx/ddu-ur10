using DDU.UR10.Core.Time;

namespace DDU.UR10.Vision;

/// <summary>Short helpers over <see cref="MonoClock"/>, the clock shared with teleop. All times are its ticks.</summary>
internal static class Clock
{
    public static long Now => MonoClock.Now;

    public static double ToSeconds(long ticks) => MonoClock.ToSeconds(ticks);

    public static long FromSeconds(double seconds) => MonoClock.FromSeconds(seconds);

    /// <summary>Seconds elapsed since <paramref name="ticks"/>.</summary>
    public static double SecondsSince(long ticks) => MonoClock.ToSeconds(MonoClock.Now - ticks);
}
