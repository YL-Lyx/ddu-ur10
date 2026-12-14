using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.State;
using DDU.UR10.Core.Time;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

public static class JointHistoryTests
{
    static readonly long Step = MonoClock.FromSeconds(0.008); // 125 Hz

    static double[] Q(double v) => [v, v, v, v, v, v];

    static JointHistory Ramp(int n, double speed, long t0 = 1_000_000)
    {
        var h = new JointHistory();
        for (int i = 0; i < n; i++)
        {
            double t = i * 0.008;
            h.Add(new JointSample(t0 + i * Step, Q(speed * t), Q(speed)));
        }
        return h;
    }

    [Test]
    public static void InterpolatesBetweenSamples()
    {
        var h = Ramp(10, 1.0);
        var (first, _) = h.Range;
        Assert.True(h.TryGetJoints(first + Step + Step / 2, out var q), "inside range");
        Assert.Near(0.012, q[0], 1e-9, "q0 halfway between 8 ms and 16 ms");
    }

    [Test]
    public static void ExactSampleAndEnds()
    {
        var h = Ramp(10, 1.0);
        var (first, last) = h.Range;
        Assert.True(h.TryGetJoints(first, out var a), "first");
        Assert.Near(0, a[0], 1e-12, "first value");
        Assert.True(h.TryGetJoints(last, out var b), "last");
        Assert.Near(0.072, b[0], 1e-9, "last value");
        Assert.False(h.TryGetJoints(first - 1, out _), "before range");
        Assert.False(h.TryGetJoints(last + 1, out _), "after range");
    }

    [Test]
    public static void RefusesAcrossGap()
    {
        var h = new JointHistory();
        long t0 = 1_000_000;
        h.Add(new JointSample(t0, Q(0), Q(0)));
        h.Add(new JointSample(t0 + MonoClock.FromSeconds(0.05), Q(1), Q(0)));
        Assert.False(h.TryGetJoints(t0 + MonoClock.FromSeconds(0.02), out _), "50 ms gap");
    }

    [Test]
    public static void IgnoresOutOfOrderSamples()
    {
        var h = new JointHistory();
        Assert.True(h.Add(new JointSample(100, Q(0), Q(0))), "first");
        Assert.False(h.Add(new JointSample(100, Q(1), Q(0))), "same time");
        Assert.False(h.Add(new JointSample(50, Q(1), Q(0))), "older");
        Assert.Equal(1, h.Count, "count");
    }

    [Test]
    public static void RingBufferKeepsNewest()
    {
        var h = new JointHistory(capacity: 4);
        for (int i = 0; i < 10; i++) h.Add(new JointSample(1000 + i * Step, Q(i), Q(0)));
        Assert.Equal(4, h.Count, "count");
        var (first, last) = h.Range;
        Assert.Equal(1000 + 6 * Step, first, "oldest kept");
        Assert.Equal(1000 + 9 * Step, last, "newest");
        Assert.True(h.TryGetJoints(first + Step / 2, out var q), "inside");
        Assert.Near(6.5, q[0], 1e-9, "interpolated after wrap");
    }

    [Test]
    public static void StillOnlyWhenSlowAndCovered()
    {
        var still = Ramp(200, 0.0);
        var (first, last) = still.Range;
        long mid = first + (last - first) / 2;
        Assert.True(still.IsStill(mid, 0.2), "standing arm");
        Assert.False(still.IsStill(first + Step, 0.2), "window starts before the first sample");
        Assert.False(still.IsStill(last - Step, 0.2), "window ends after the last sample");

        var moving = Ramp(200, 0.01);
        var (mf, ml) = moving.Range;
        Assert.False(moving.IsStill(mf + (ml - mf) / 2, 0.2), "0.01 rad/s is not still");
    }

    [Test]
    public static void FlangePoseNominalOrCalibrated()
    {
        var h = new JointHistory();
        long t0 = 5_000_000;
        h.Add(new JointSample(t0, Q(0), Q(0)));
        h.Add(new JointSample(t0 + Step, Q(0), Q(0)));
        Assert.True(h.TryGetFlangePose(t0 + Step / 2, out var nominal, out bool cal1), "nominal");
        Assert.False(cal1, "no calibrated pose given");
        Assert.Near(-1.1843, nominal.X, 1e-9, "nominal FK x");

        var a = Pose.FromUrPose([0.1, 0.2, 0.3, 0, 0, 0]);
        var b = Pose.FromUrPose([0.2, 0.2, 0.3, 0, 0, 0.2]);
        var h2 = new JointHistory();
        h2.Add(new JointSample(t0, Q(0), Q(0), a));
        h2.Add(new JointSample(t0 + Step, Q(0), Q(0), b));
        Assert.True(h2.TryGetFlangePose(t0 + Step / 2, out var mid, out bool cal2), "calibrated");
        Assert.True(cal2, "calibrated flag");
        Assert.Near(0.15, mid.X, 1e-9, "x halfway");
        Assert.Near(0.1, mid.ToUrPose()[5], 1e-9, "rz halfway");
    }
}
