using System.Globalization;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Gripper;

/// <summary>
/// Simulated EGH: the opening moves linearly between 0 and <see cref="OpenWidthMm"/> in <see cref="FullStrokeSeconds"/>
/// (the ROS sim used 0.8 s, GRIP_TIME). Closing without a part ends at 0 mm. Starts fully open and referenced.
/// The width is computed from the clock when read, so no thread is needed.
/// </summary>
public sealed class SimGripper : IGripper
{
    readonly object gate = new();
    double fromMm, toMm;
    long startT, endT;
    GripperAction? running, lastAction;
    string lastResult = "";

    public SimGripper(double openWidthMm = 78.0, double fullStrokeSeconds = 0.8)
    {
        OpenWidthMm = openWidthMm;
        FullStrokeSeconds = fullStrokeSeconds;
        fromMm = toMm = openWidthMm;
    }

    public string Description => "simulated gripper";
    public double OpenWidthMm { get; }
    public double FullStrokeSeconds { get; }
    public int ForcePercent { get; set; } = 50;

    public GripperSnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                double w = WidthAt(MonoClock.Now, out bool busy);
                return new GripperSnapshot(true, w, busy, !busy, GripperLevel.Ok, "simulated gripper", lastResult)
                    { LastAction = lastAction };
            }
        }
    }

    double WidthAt(long now, out bool busy)
    {
        if (running is null || now >= endT)
        {
            busy = false;
            if (running is not null) Finish();
            return toMm;
        }
        busy = true;
        double f = (double)(now - startT) / (endT - startT);
        return fromMm + (toMm - fromMm) * Math.Clamp(f, 0, 1);
    }

    void Finish()
    {
        lastResult = running == GripperAction.Close
            ? "closed, nothing between the inserts"
            : "open, " + toMm.ToString("F1", CultureInfo.InvariantCulture) + " mm";
        running = null;
        fromMm = toMm;
    }

    public bool TryStart(GripperAction action, out string reason)
    {
        lock (gate)
        {
            long now = MonoClock.Now;
            double w = WidthAt(now, out bool busy);
            if (busy)
            {
                reason = "the last command is still running";
                return false;
            }
            fromMm = w;
            toMm = action == GripperAction.Open ? OpenWidthMm : 0;
            double seconds = FullStrokeSeconds * Math.Abs(toMm - fromMm) / OpenWidthMm;
            startT = now;
            endT = now + MonoClock.FromSeconds(Math.Max(seconds, 0.05));
            running = lastAction = action;
            reason = "";
            return true;
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            long now = MonoClock.Now;
            double w = WidthAt(now, out bool busy);
            if (!busy) return;
            fromMm = toMm = w;
            running = null;
            lastResult = "stopped at " + w.ToString("F1", CultureInfo.InvariantCulture) + " mm";
        }
    }

    public bool TryEnable(out string reason)
    {
        reason = "";
        return TryStart(GripperAction.Open, out reason) || reason == "";
    }

    public bool TryAcknowledge(out string reason)
    {
        reason = "";
        return true;
    }

    public void Dispose() { }
}
