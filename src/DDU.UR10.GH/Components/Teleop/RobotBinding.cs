using DDU.UR10.Core.Teleop;
using DDU.UR10.GH.Bridge;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Teleop;

// Keep the original component IDs and layouts available to saved definitions.
public sealed class RobotsTeleop : TeleopComponent
{
    protected override bool Native => true;
    public override Guid ComponentGuid => new("880a6862-bfe0-4d3e-979c-e6e3c48408f2");
    public override GH_Exposure Exposure => GH_Exposure.primary;
}

public sealed class RobotsGripper : GripperComponent
{
    protected override bool Native => true;
    public override Guid ComponentGuid => new("504cf95f-73a5-4e16-8308-3fe3af527caa");
    public override GH_Exposure Exposure => GH_Exposure.primary;
}

public sealed class RecordTargets : RecorderComponent
{
    public RecordTargets() : base("Record Targets") { }
    protected override bool Native => true;
    public override Guid ComponentGuid => new("693d1d24-c0eb-41a6-a687-1822cc40db08");
    public override GH_Exposure Exposure => GH_Exposure.primary;
}

internal sealed record RobotBinding(RobotsBridge Api, object System, string Name, object? Tool,
    GripperHandle? Pair, Plane Base)
{
    internal static RobotsBridge RequireApi() => RobotsBridge.Current ??
        throw new ArgumentException("Load Robots 2.4.6 first. " + RobotsBridge.Status);

    /// <summary>The cell profile (%APPDATA%\DDU_UR10\cells\&lt;name&gt;.json) of a Robots system name; null if none.</summary>
    internal static string? ProfileName(string robot) => robot switch
    {
        "DDU-UR10-Ginger" => "Ginger",
        "DDU-UR10-Fred" => "Fred",
        _ => null
    };

    internal static CellConfig Profile(string name, TeleopMode mode)
    {
        string? profile = ProfileName(name);
        // Ginger ships with the plugin: on a new PC its profile is written on first use (CellConfig.Find).
        if (profile != null && CellConfig.Find(profile) is { } c)
        {
            if (c.Name != profile || c.RobotModel != "UR10 CB3")
                throw new ArgumentException($"Wrong robot profile for {name}.");
            return c;
        }
        if (mode != TeleopMode.Sim)
            throw new ArgumentException($"No local profile for {name}. Only Sim is available.");
        var sim = CellConfig.Simulation();
        sim.Name = name;
        return sim;
    }

    internal static RobotBinding Create(object? robot, object? tool, GripperHandle? grip, TeleopMode mode, out CellConfig cell)
    {
        var api = RequireApi();
        string name = api.RobotInfo(robot);
        cell = Profile(name, mode);
        if (grip != null && grip.RobotName != name)
            throw new ArgumentException("Connect the same Robot System to EGH Gripper and UR Teleop.");
        var pair = grip;
        if (tool != null && pair != null && tool != pair.OpenTool && tool != pair.CloseTool &&
            !new[]{pair.OpenTool, pair.CloseTool}.Any(t => t != null && api.ToolInfo(t) == api.ToolInfo(tool)))
            pair = null;
        tool ??= grip?.ToolAt(grip.Gripper.Snapshot.WidthMm);
        var tcp = tool == null ? Plane.WorldXY : api.ToolInfo(tool).Tcp;
        if (Math.Abs(tcp.OriginX) > 0.001 || Math.Abs(tcp.OriginY) > 0.001 || tcp.OriginZ < 0 || tcp.OriginZ >= 500)
            throw new ArgumentException("UR10 teleop currently supports a TCP on the flange Z axis within 0–500 mm.");
        if (mode != TeleopMode.Sim && Math.Abs(cell.TcpZMm - tcp.OriginZ) > 0.001)
            throw new ArgumentException("Tool TCP differs from the confirmed robot profile. Check the Tool and profile.");
        if (mode == TeleopMode.Sim) cell.TcpZMm = Math.Round(tcp.OriginZ, 4);
        return new(api, robot!, name, tool, pair, api.BaseOf(robot!));
    }

    internal object? ToolAt(double width) => Pair?.ToolAt(width) ?? Tool;
    internal IGH_Goo Joint(double[] q, object? tool) => Api.MakeJointTarget((double[])q.Clone(), tool, null, null);
    internal Plane Tcp(double[] q, object? tool) => Api.SolvePose(System, Joint(q, tool), false).Tcp;
}

// A saved True or a missing wire never counts as a fresh Run.
internal sealed class RunEdge
{
    bool observedOff;
    internal void Reset() => observedOff = false;
    internal bool Observe(bool valid, bool value)
    {
        bool rise = observedOff && valid && value;
        observedOff = valid && !value;
        return rise;
    }
}
