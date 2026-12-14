using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using Robots;
using Robots.Grasshopper;

namespace DDU.UR10.RobotsAdapter;

/// <summary>
/// Static entry points bound by DDU_UR10.gha (RobotsBridge) through delegates. Signatures here and in RobotsBridge
/// must match exactly. Compiled against Robots 2.4.6.
/// </summary>
public static class RobotsAdapter
{
    /// <summary>A Robots Tool wrapped for Grasshopper. The TCP is relative to the flange.</summary>
    public static IGH_Goo MakeTool(string name, Plane tcp, Mesh? mesh, double massKg, Point3d? centroid)
    {
        var tool = new global::Robots.Tool(tcp, name, massKg, centroid, mesh);
        return new GH_Tool { Value = tool };
    }

    /// <summary>A Robots JointTarget (joint angles in radians, the controller's values).</summary>
    public static IGH_Goo MakeJointTarget(double[] joints, object? tool, object? speed, object? zone)
    {
        var target = new JointTarget(joints, ToolOf(tool), SpeedOf(speed), ZoneOf(zone));
        return new GH_Target { Value = target };
    }

    /// <summary>A Robots CartesianTarget at a TCP plane in the robot base frame; linear = MoveL, else MoveJ.</summary>
    public static IGH_Goo MakeCartesianTarget(Plane plane, object? tool, object? speed, object? zone, bool linear)
    {
        var target = new CartesianTarget(plane, null, linear ? Motions.Linear : Motions.Joint, ToolOf(tool), SpeedOf(speed), ZoneOf(zone));
        return new GH_Target { Value = target };
    }

    static object? Unwrap(object? value) => value switch
    {
        GH_Tool t => t.Value,
        GH_Speed s => s.Value,
        GH_Zone z => z.Value,
        GH_ObjectWrapper w => w.Value,
        _ => value,
    };

    static Tool? ToolOf(object? value) => Unwrap(value) as Tool;

    static Speed? SpeedOf(object? value) => Unwrap(value) switch
    {
        Speed s => s,
        GH_Number n when n.Value > 0 => new Speed(n.Value),
        double d when d > 0 => new Speed(d),
        _ => null,
    };

    static Zone? ZoneOf(object? value) => Unwrap(value) switch
    {
        Zone z => z,
        GH_Number n when n.Value >= 0 => new Zone(n.Value),
        double d when d >= 0 => new Zone(d),
        _ => null,
    };
}
