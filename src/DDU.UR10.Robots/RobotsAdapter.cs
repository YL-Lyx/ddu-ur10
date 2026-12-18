using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using Robots;
using Robots.Grasshopper;

namespace DDU.UR10.RobotsAdapter;

/// <summary>
/// Static entry points bound by DDU_UR10.gha (RobotsBridge) through delegates. Signatures here and in RobotsBridge
/// must match exactly. Compiled against Robots 2.4.6.
/// </summary>
public static partial class RobotsAdapter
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

    public static string RobotInfo(object? value)
    {
        if (Unwrap(value) is not SystemUR system)
            throw new ArgumentException($"Expected UR Robot System, received {Unwrap(value)?.GetType().Name ?? "nothing"}.");
        if (system.Robot.Model is not ("UR.UR10" or "UR10") || system.MechanicalGroup.Externals.Length != 0 || !system.BasePlane.IsValid)
            throw new ArgumentException($"Expected a UR10 without external axes. Received {system.Robot.Model}, {system.MechanicalGroup.Externals.Length} external axes, valid base {system.BasePlane.IsValid}.");
        return system.Name;
    }

    public static Plane BaseOf(object value) => ((RobotSystem)Unwrap(value)!).BasePlane;

    public static (string Name, Plane Tcp) ToolInfo(object? value)
    {
        var tool = ToolOf(value) ?? throw new ArgumentException("Connect a Robots Tool from Create Tool or Load Tool.");
        if (!tool.Tcp.IsValid) throw new ArgumentException("Invalid tool TCP plane.");
        return (tool.Name, tool.Tcp);
    }

    public static (Plane Tcp, Mesh[] Meshes) SolvePose(object robot, IGH_Goo target, bool geometry)
    {
        var system = (RobotSystem)Unwrap(robot)!;
        Target[] targets = [((GH_Target)target).Value];
        var solution = system.Kinematics(targets);
        if (solution[0].Errors.Count > 0) throw new ArgumentException(string.Join(", ", solution[0].Errors));
        return (solution[0].Planes[^1], geometry ? RhinoMeshPoser.Pose(system, solution, targets) : []);
    }

    static object? Unwrap(object? value) => value switch
    {
        GH_RobotSystem r => r.Value,
        GH_Tool t => t.Value,
        GH_Speed s => s.Value,
        GH_Zone z => z.Value,
        GH_Target t => t.Value,
        GH_Program p => p.Value,
        GH_ObjectWrapper w => Unwrap(w.Value),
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
