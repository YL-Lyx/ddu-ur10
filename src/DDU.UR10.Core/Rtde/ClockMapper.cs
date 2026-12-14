using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Rtde;

/// <summary>
/// Maps the controller's own timestamp (seconds since it started) onto <see cref="MonoClock"/>, so a state's time is
/// when the robot sampled it rather than when the packet arrived. Keeps the smallest observed
/// (arrival - robot time) offset, which is the least delayed packet; the offset may creep up slowly to follow clock
/// drift between PC and controller (allowance 200 ppm).
/// </summary>
public sealed class ClockMapper
{
    const double DriftAllowance = 200e-6;

    long offset;
    double lastRobotSeconds = double.NaN;
    bool hasOffset;

    /// <summary>Maps one sample. <paramref name="arrival"/> is MonoClock.Now when the packet was read.</summary>
    public long Map(double robotSeconds, long arrival)
    {
        long robotTicks = MonoClock.FromSeconds(robotSeconds);
        long candidate = arrival - robotTicks;
        if (!hasOffset || robotSeconds < lastRobotSeconds)
        {
            // First sample, or the controller restarted (its clock went back).
            offset = candidate;
            hasOffset = true;
        }
        else
        {
            long allowance = MonoClock.FromSeconds((robotSeconds - lastRobotSeconds) * DriftAllowance);
            offset = Math.Min(candidate, offset + allowance);
        }
        lastRobotSeconds = robotSeconds;
        return robotTicks + offset;
    }

    public void Reset()
    {
        hasOffset = false;
        lastRobotSeconds = double.NaN;
    }
}
