using Grasshopper.Kernel.Types;
using Rhino.Geometry;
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
}
