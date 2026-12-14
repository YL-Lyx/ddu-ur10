using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Vision.Tests;

/// <summary>Placeholder from the repo skeleton; the vision session replaces it with real tests.</summary>
public static class SkeletonTests
{
    [Test]
    public static void SharedClockIsReachable()
    {
        Assert.True(MonoClock.Now > 0, "MonoClock.Now");
    }
}
