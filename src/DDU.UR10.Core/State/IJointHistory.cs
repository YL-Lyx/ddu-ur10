using DDU.UR10.Core.Kinematics;

namespace DDU.UR10.Core.State;

/// <summary>
/// The recent joint states of one robot (real or simulated), for looking up "where was the arm at time t".
/// All times are <see cref="Time.MonoClock"/> ticks. Agreed with the vision session (docs/DESIGN.md, section 13).
/// </summary>
public interface IJointHistory
{
    /// <summary>Joint angles (6 values, radians) at <paramref name="t"/>, linearly interpolated.
    /// False outside the stored range or across a gap longer than 20 ms.</summary>
    bool TryGetJoints(long t, out double[] q);

    /// <summary>Flange pose at <paramref name="t"/>, in the base frame.
    /// <paramref name="calibrated"/> is true when the pose is the controller's calibrated flange pose
    /// (our program runs with a zero TCP), false when it comes from nominal forward kinematics.</summary>
    bool TryGetFlangePose(long t, out Pose pose, out bool calibrated);

    /// <summary>True when every joint speed stayed below <paramref name="maxJointSpeed"/> (rad/s)
    /// for the whole window [t - windowSec, t + windowSec], and the window is fully covered by samples.</summary>
    bool IsStill(long t, double windowSec = 0.2, double maxJointSpeed = 0.002);

    /// <summary>Times of the oldest and newest stored sample; (0, 0) when empty.</summary>
    (long First, long Last) Range { get; }
}
