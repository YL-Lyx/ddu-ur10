using System.Drawing;
using Grasshopper.Kernel;

namespace DDU.UR10.GH;

/// <summary>Grasshopper library information. The Id never changes.</summary>
public sealed class DDU_UR10Info : GH_AssemblyInfo
{
    public static readonly Guid AssemblyId = new("7bca7486-65bb-4bbe-87c0-721d47a71690");

    /// <summary>The tab all components appear in.</summary>
    public const string Tab = "DDU UR10";

    public override string Name => "DDU UR10";

    public override Bitmap? Icon => null;

    public override string Description =>
        "Teleoperation of DDU's UR10 robots with a DualSense controller, live robot and gripper display, " +
        "Robots-compatible output, a phone camera, and an Agent Connector that lets Claude or Codex use Rhino, " +
        "Grasshopper and the robot with the access you set.";

    public override Guid Id => AssemblyId;

    public override string AuthorName => "DDU";

    public override string AuthorContact => "";

    public override string Version => typeof(DDU_UR10Info).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}

/// <summary>Runs once when Grasshopper loads the library.</summary>
public sealed class DDU_UR10Priority : GH_AssemblyPriority
{
    public override GH_LoadingInstruction PriorityLoad()
    {
        PluginLifetime.Install();
        InstallCheck.Run();
        return GH_LoadingInstruction.Proceed;
    }
}
