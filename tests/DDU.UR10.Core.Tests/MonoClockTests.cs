using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

public static class MonoClockTests
{
    [Test]
    public static void NowIsMonotonic()
    {
        long a = MonoClock.Now, b = MonoClock.Now;
        Assert.True(b >= a, "second reading not earlier");
    }

    [Test]
    public static void SecondsRoundTrip()
    {
        Assert.Near(1.5, MonoClock.ToSeconds(MonoClock.FromSeconds(1.5)), 1e-6, "seconds");
        Assert.Near(-0.25, MonoClock.SecondsBetween(MonoClock.FromSeconds(1), MonoClock.FromSeconds(0.75)), 1e-6, "between");
    }

    [Test]
    public static void UtcRoundTrip()
    {
        long t = MonoClock.Now;
        DateTime utc = MonoClock.ToUtc(t);
        Assert.Equal(DateTimeKind.Utc, utc.Kind, "kind");
        long back = MonoClock.FromUtc(utc);
        // One DateTime tick is 100 ns; allow one tick of rounding plus one Stopwatch tick.
        Assert.Near(0, MonoClock.ToSeconds(back - t), 2e-7, "round trip");
    }

    [Test]
    public static void UtcMatchesWallClock()
    {
        double seconds = (MonoClock.ToUtc(MonoClock.Now) - DateTime.UtcNow).TotalSeconds;
        Assert.Near(0, seconds, 0.05, "UTC from MonoClock vs DateTime.UtcNow");
    }

    [Test]
    public static void LocalTimeIsConverted()
    {
        DateTime local = DateTime.Now;
        Assert.Near(0, MonoClock.SecondsBetween(MonoClock.FromUtc(local.ToUniversalTime()), MonoClock.FromUtc(local)), 1e-6, "local vs utc");
    }
}
