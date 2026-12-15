using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision.Geometry;

namespace DDU.UR10.Vision.Calibration;

/// <summary>
/// The viewing poses for a board calibration around a look pose (TCP over the board, board in the picture). Each view
/// turns about the line of sight, tilts with the TCP in place and shifts towards the side it tilts away from, so the
/// camera looks back at the board from all sides; some views are higher. Hand-eye calibration needs exactly this:
/// rotations about different axes, and different distances for the focal length. Never lower than the look pose.
/// </summary>
public static class CalibrationPoses
{
    /// <param name="look">TCP pose with the board in the middle of the picture, metres.</param>
    /// <param name="count">Number of views, the look pose first.</param>
    /// <param name="tilt">Largest tilt of the line of sight, radians; turns about it go to 1.5 times this.</param>
    /// <param name="shift">Largest sideways shift, metres.</param>
    /// <param name="rise">Largest height above the look pose, metres.</param>
    public static IReadOnlyList<Pose> Create(in Pose look, int count, double tilt, double shift, double rise)
    {
        var tip = look.Origin();
        var rot = look.RotationOnly();
        var axis = look.AxisZ();
        var views = new List<(double Angle, Pose Pose)>();
        for (int i = 1; i < count; i++)
        {
            double phi = i * 2.399963229728653;                       // golden angle: directions spread evenly
            double a = 0.35 + 0.65 * Halton(i, 2);                      // how far out, 0.35 to 1
            double h = Halton(i, 3);                                    // how high, 0 to 1
            double t = 2 * Halton(i, 5) - 1;                            // turn, -1 to 1
            var dir = new V3(Math.Cos(phi), Math.Sin(phi), 0);
            var tiltAxis = new V3(-dir.Y, dir.X, 0);                    // tilting about it moves the view towards -dir
            var r = PoseMath.Rotation(tiltAxis, a * tilt) * PoseMath.Rotation(axis, t * 1.5 * tilt) * rot;
            var origin = tip + dir * (a * shift) + V3.UnitZ * (h * rise);
            views.Add((Math.Atan2(dir.Y, dir.X), r.WithOrigin(origin)));
        }
        // Around the board in order, so the arm moves a short way between views.
        var list = new List<Pose> { look };
        list.AddRange(views.OrderBy(v => v.Angle).Select(v => v.Pose));
        return list;
    }

    static double Halton(int index, int b)
    {
        double f = 1, r = 0;
        for (int i = index; i > 0; i /= b)
        {
            f /= b;
            r += f * (i % b);
        }
        return r;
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
