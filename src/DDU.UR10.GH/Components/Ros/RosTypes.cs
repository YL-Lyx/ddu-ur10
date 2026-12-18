using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Ros;
using DDU.UR10.GH.Bridge;
using DDU.UR10.GH.Components.Vision;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Ros;

/// <summary>What ROS Connect's Connection output carries: the shared session of a profile.</summary>
public sealed class GH_RosConnection : GH_Goo<RosSession>
{
    public GH_RosConnection() { }
    public GH_RosConnection(RosSession session) : base(session) { }

    public override bool IsValid => Value is not null;
    public override string TypeName => "ROS Connection";
    public override string TypeDescription => "A connection to ROS 2 (DDU-UR10-ROS2) from ROS Connect.";
    public override IGH_Goo Duplicate() => new GH_RosConnection(Value);
    public override string ToString() => Value is null ? "No ROS connection" : $"ROS {Value.Profile.Name}: {Value.Status}";
    public override object ScriptVariable() => Value!;
}

/// <summary>Reading the ROS components' inputs. Lengths are in document units, angles in radians.</summary>
internal static class RosInputs
{
    public const string Subcategory = "ROS 2";

    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    /// <summary>Document units per metre (1000 for a millimetre document).</summary>
    public static double Units => PoseConvert.UnitsPerMetre;

    /// <summary>The EGH's TCP in the flange frame (egh_tcp in DDU-UR10-ROS2's robot model).</summary>
    public static Pose DefaultTcp => Pose.Translation(0, 0, MoveIt.GripperTcpZ);

    public static string F(double v, string format = "F1") => v.ToString(format, Ci);

    public static string Joints(IReadOnlyList<double> q) => string.Join(", ", q.Select(x => F(x, "F4")));

    /// <summary>The session from a Connection input, or an error to show.</summary>
    public static RosSession? Session(object? value, out string? error)
    {
        error = null;
        switch (value)
        {
            case GH_RosConnection c when c.Value is not null:
                if (c.Value.IsReady) return c.Value;
                error = $"ROS is not ready: {c.Value.Status}";
                return null;
            case null:
                error = "Connect ROS Connect's Connection output.";
                return null;
            default:
                error = $"Connection: {value.GetType().Name} is not a ROS connection. Connect ROS Connect.";
                return null;
        }
    }

    /// <summary>
    /// Sets of six joint angles from a list input: numbers (six per set), Robots JointTargets, or text "j1, j2, … j6".
    /// </summary>
    public static List<double[]> JointSets(IList<IGH_Goo> items, out string? error)
    {
        error = null;
        var sets = new List<double[]>();
        var numbers = new List<double>();
        var robots = RobotsBridge.Current;
        foreach (var item in items)
        {
            switch (item)
            {
                case null:
                    continue;
                case GH_Number n:
                    numbers.Add(n.Value);
                    continue;
                case GH_Integer i:
                    numbers.Add(i.Value);
                    continue;
                case GH_String s:
                    var parts = s.Value.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    var parsed = new double[parts.Length];
                    for (int k = 0; k < parts.Length; k++)
                        if (!double.TryParse(parts[k], NumberStyles.Float, Ci, out parsed[k]))
                        {
                            error = $"'{s.Value}' is not a list of numbers.";
                            return [];
                        }
                    numbers.AddRange(parsed);
                    continue;
            }
            if (robots?.JointsOf(item) is { } q)
            {
                if (q.Length != 6) { error = $"A JointTarget with {q.Length} joints: a UR10 has six."; return []; }
                if ((error = Flush(numbers, sets)) is not null) return [];
                sets.Add(q);
                continue;
            }
            if (robots?.CartesianOf(item) is not null) { error = "Joints: a Cartesian target has no joint angles; use ROS IK first."; return []; }
            error = $"Joints: {item.TypeName} is not six joint angles or a JointTarget.";
            return [];
        }
        error = Flush(numbers, sets);
        return error is null ? sets : [];

        static string? Flush(List<double> numbers, List<double[]> sets)
        {
            if (numbers.Count == 0) return null;
            if (numbers.Count % 6 != 0) return $"{numbers.Count} numbers: joint angles come in sets of six (radians).";
            for (int k = 0; k < numbers.Count; k += 6) sets.Add(numbers.GetRange(k, 6).ToArray());
            numbers.Clear();
            return null;
        }
    }

    /// <summary>
    /// The TCP in the flange frame (metres) from the Tool input (a Robots tool), or the EGH's TCP when nothing is
    /// connected. <paramref name="robotsTool"/>: the tool for the JointTargets this component outputs.
    /// </summary>
    public static Pose Tcp(object? toolInput, out object? robotsTool, out string? error)
    {
        error = null;
        robotsTool = null;
        var robots = RobotsBridge.Current;
        if (toolInput is null)
        {
            robotsTool = robots?.MakeTool("EGH", PoseConvert.ToPlane(DefaultTcp, Units));
            return DefaultTcp;
        }
        if (robots is null) { error = "Tool needs Robots 2.x: " + RobotsBridge.Status; return DefaultTcp; }
        try
        {
            var (_, tcp) = robots.ToolInfo(toolInput);
            robotsTool = toolInput;
            return PoseConvert.ToPose(tcp, Units);
        }
        catch (ArgumentException e)
        {
            error = "Tool: " + e.Message;
            return DefaultTcp;
        }
    }

    /// <summary>
    /// TCP targets (metres, base frame) from a list input: planes, or Robots CartesianTargets. A Cartesian target with a
    /// tool of its own returns that tool (it wins over the Tool input for that target); otherwise the tool is null.
    /// </summary>
    public static List<(Pose Tcp, object? Tool)> Targets(IList<IGH_Goo> items, out string? error)
    {
        error = null;
        var list = new List<(Pose, object?)>();
        var robots = RobotsBridge.Current;
        double u = Units;
        foreach (var item in items)
        {
            if (item is null) continue;
            if (item is GH_Plane p) { list.Add((PoseConvert.ToPose(p.Value, u), null)); continue; }
            if (robots?.CartesianOf(item) is { } c) { list.Add((PoseConvert.ToPose(c.Plane, u), c.Tool)); continue; }
            if (item.CastTo(out Plane plane)) { list.Add((PoseConvert.ToPose(plane, u), null)); continue; }
            error = $"Target: {item.TypeName} is not a plane or a Robots Cartesian target.";
            return [];
        }
        return list;
    }

    /// <summary>The current arm joints from /joint_states, or null.</summary>
    public static double[]? CurrentJoints(RosSession session) =>
        session.LatestJoints is { } js && js.TryGetArm(out double[] q) ? q : null;
}
