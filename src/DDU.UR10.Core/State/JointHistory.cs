using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.State;

/// <summary>One robot state, stamped with <see cref="MonoClock"/> ticks.</summary>
public readonly record struct JointSample
{
    public JointSample(long t, double[] q, double[] qd, Pose? calibratedFlange = null)
    {
        if (q is null || q.Length != 6) throw new ArgumentException("6 joint angles needed.", nameof(q));
        if (qd is null || qd.Length != 6) throw new ArgumentException("6 joint speeds needed.", nameof(qd));
        T = t;
        Q = (double[])q.Clone();
        Qd = (double[])qd.Clone();
        CalibratedFlange = calibratedFlange;
    }

    /// <summary>Time in MonoClock ticks (when the robot sampled the state, as far as known).</summary>
    public long T { get; }

    /// <summary>Joint angles, radians.</summary>
    public double[] Q { get; }

    /// <summary>Joint speeds, rad/s.</summary>
    public double[] Qd { get; }

    /// <summary>The controller's calibrated flange pose, when our program runs with a zero TCP; otherwise null.</summary>
    public Pose? CalibratedFlange { get; }
}

/// <summary>
/// Thread-safe ring buffer of <see cref="JointSample"/>s (default 60 s at 125 Hz).
/// One writer (the RTDE reader or the simulation), any number of readers.
/// </summary>
public sealed class JointHistory : IJointHistory
{
    /// <summary>Longest gap between two samples that is still interpolated across.</summary>
    public static readonly long MaxGap = MonoClock.FromSeconds(0.020);

    readonly JointSample[] buffer;
    readonly object gate = new();
    int start;   // index of the oldest sample
    int count;

    public JointHistory(int capacity = 7500)
    {
        if (capacity < 2) throw new ArgumentOutOfRangeException(nameof(capacity));
        buffer = new JointSample[capacity];
    }

    public int Capacity => buffer.Length;

    public int Count
    {
        get { lock (gate) return count; }
    }

    /// <summary>Adds a sample. Samples must arrive in time order; one that is not newer than the last is ignored.</summary>
    /// <returns>False when the sample was ignored.</returns>
    public bool Add(in JointSample sample)
    {
        lock (gate)
        {
            if (count > 0 && sample.T <= At(count - 1).T) return false;
            if (count < buffer.Length)
            {
                buffer[(start + count) % buffer.Length] = sample;
                count++;
            }
            else
            {
                buffer[start] = sample;
                start = (start + 1) % buffer.Length;
            }
            return true;
        }
    }

    public void Clear()
    {
        lock (gate) { start = 0; count = 0; }
    }

    public (long First, long Last) Range
    {
        get
        {
            lock (gate) return count == 0 ? (0, 0) : (At(0).T, At(count - 1).T);
        }
    }

    /// <summary>The newest sample, if any.</summary>
    public bool TryGetLatest(out JointSample sample)
    {
        lock (gate)
        {
            if (count == 0) { sample = default; return false; }
            sample = At(count - 1);
            return true;
        }
    }

    public bool TryGetJoints(long t, out double[] q)
    {
        lock (gate)
        {
            if (!TryBracket(t, out var a, out var b, out double u)) { q = []; return false; }
            q = new double[6];
            for (int j = 0; j < 6; j++) q[j] = a.Q[j] + (b.Q[j] - a.Q[j]) * u;
            return true;
        }
    }

    public bool TryGetFlangePose(long t, out Pose pose, out bool calibrated)
    {
        JointSample a, b;
        double u;
        lock (gate)
        {
            if (!TryBracket(t, out a, out b, out u)) { pose = Pose.Identity; calibrated = false; return false; }
        }

        if (a.CalibratedFlange is Pose pa && b.CalibratedFlange is Pose pb)
        {
            pose = Interpolate(pa, pb, u);
            calibrated = true;
            return true;
        }

        var q = new double[6];
        for (int j = 0; j < 6; j++) q[j] = a.Q[j] + (b.Q[j] - a.Q[j]) * u;
        pose = UR10Kinematics.Forward(q);
        calibrated = false;
        return true;
    }

    public bool IsStill(long t, double windowSec = 0.2, double maxJointSpeed = 0.002)
    {
        if (windowSec < 0) throw new ArgumentOutOfRangeException(nameof(windowSec));
        long half = MonoClock.FromSeconds(windowSec);
        long from = t - half, to = t + half;
        lock (gate)
        {
            if (count < 2 || At(0).T > from || At(count - 1).T < to) return false;

            int i = LastAtOrBefore(from);   // the sample at or before the window start also counts
            long previous = At(i).T;
            for (; i < count; i++)
            {
                var s = At(i);
                if (s.T - previous > MaxGap) return false;
                previous = s.T;
                for (int j = 0; j < 6; j++)
                    if (Math.Abs(s.Qd[j]) > maxJointSpeed) return false;
                if (s.T >= to) return true;
            }
            return false;
        }
    }

    // --- internals (call with the lock held) ---

    JointSample At(int i) => buffer[(start + i) % buffer.Length];

    /// <summary>Index of the newest sample with T &lt;= t (assumes count &gt; 0 and At(0).T &lt;= t).</summary>
    int LastAtOrBefore(long t)
    {
        int lo = 0, hi = count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (At(mid).T <= t) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    bool TryBracket(long t, out JointSample a, out JointSample b, out double u)
    {
        a = b = default;
        u = 0;
        if (count == 0 || t < At(0).T || t > At(count - 1).T) return false;
        int i = LastAtOrBefore(t);
        a = At(i);
        if (a.T == t || i == count - 1) { b = a; return true; }
        b = At(i + 1);
        if (b.T - a.T > MaxGap) return false;
        u = (t - a.T) / (double)(b.T - a.T);
        return true;
    }

    /// <summary>Position: linear. Rotation: along the shortest rotation from a to b.</summary>
    static Pose Interpolate(in Pose a, in Pose b, double u)
    {
        double[] d = a.Inverse().Multiply(b).ToUrPose();
        Pose partial = Pose.FromUrPose([0, 0, 0, d[3] * u, d[4] * u, d[5] * u]);
        Pose r = a.Multiply(partial);
        return new Pose(r.R00, r.R01, r.R02, r.R10, r.R11, r.R12, r.R20, r.R21, r.R22,
            a.X + (b.X - a.X) * u, a.Y + (b.Y - a.Y) * u, a.Z + (b.Z - a.Z) * u);
    }
}
