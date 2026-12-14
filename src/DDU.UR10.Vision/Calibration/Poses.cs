using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Calibration;

/// <summary>The viewing poses for a calibration, as look_around.py: around a look pose, shifts along the base X and Y,
/// tilts about the base X and Y and turns about the base Z (all with the TCP in place), and one view higher up. Never lower
/// than the look pose. Ends where it began.</summary>
public static class CalibrationPoses
{
    /// <param name="look">TCP pose the views are taken around, metres.</param>
    /// <param name="shift">Sideways shift, metres (20 mm in look_around.py).</param>
    /// <param name="tilt">Tilt angle, radians (8 degrees).</param>
    /// <param name="turn">Turn about the vertical, radians (12 degrees).</param>
    /// <param name="rise">Height of the view above, metres (50 mm).</param>
    public static IReadOnlyList<(string Name, Pose Pose)> Create(in Pose look, double shift, double tilt, double turn, double rise)
    {
        var tip = look.Origin();
        var l = look;
        Pose Moved(V3 move, V3? axis = null, double angle = 0)
        {
            var r = axis is V3 a ? PoseMath.Rotation(a, angle) : Pose.Identity;
            return (r * l.RotationOnly()).WithOrigin(tip + move);
        }
        var list = new List<(string, Pose)>
        {
            ("start", Moved(V3.Zero)),
            ("x+", Moved(new V3(shift, 0, 0))),
            ("x-", Moved(new V3(-shift, 0, 0))),
            ("y+", Moved(new V3(0, shift, 0))),
            ("y-", Moved(new V3(0, -shift, 0))),
            ("centre", Moved(V3.Zero)),
            ("tx+", Moved(V3.Zero, V3.UnitX, tilt)),
            ("tx-", Moved(V3.Zero, V3.UnitX, -tilt)),
            ("ty+", Moved(V3.Zero, V3.UnitY, tilt)),
            ("ty-", Moved(V3.Zero, V3.UnitY, -tilt)),
            ("rz+", Moved(V3.Zero, V3.UnitZ, turn)),
            ("rz-", Moved(V3.Zero, V3.UnitZ, -turn)),
            ("centre", Moved(V3.Zero)),
            ("up", Moved(new V3(0, 0, rise))),
            ("end", Moved(V3.Zero)),
        };
        return list;
    }
}

/// <summary>Grasp planning from an object pose and a grasp taught on that object (as block_arm.py).</summary>
public static class GraspPlanner
{
    /// <summary>The grasp in the object's own frame, from the object pose and the TCP pose when the grasp was shown.</summary>
    public static Pose Teach(in Pose objectWhenTaught, in Pose tcpWhenTaught) => objectWhenTaught.Inverse() * tcpWhenTaught;

    /// <summary>Pre-grasp, grasp and retreat TCP poses. The TCP's Z points into the object (the approach direction), so
    /// pre-grasp and retreat lie <paramref name="approach"/> and <paramref name="retreat"/> back along it.</summary>
    public static (Pose PreGrasp, Pose Grasp, Pose Retreat) Plan(in Pose objectPose, in Pose graspInObject, double approach, double retreat)
    {
        var grasp = objectPose * graspInObject;
        var z = grasp.AxisZ();
        var pre = grasp.WithOrigin(grasp.Origin() - z * approach);
        var back = grasp.WithOrigin(grasp.Origin() - z * retreat);
        return (pre, grasp, back);
    }
}
