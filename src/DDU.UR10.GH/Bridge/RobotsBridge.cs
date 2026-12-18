using System.Reflection;
using Grasshopper;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Bridge;

/// <summary>
/// Access to Robots 2.x types without a compile-time dependency on Robots.
/// The adapter DDU.UR10.Robots.dll (next to the .gha) is loaded only when Robots 2.x is present. It does not reference
/// this assembly; its static methods are bound to delegates here, so no type identity can be loaded twice.
/// Components always output plain data, and Robots objects only when <see cref="Current"/> is not null.
/// </summary>
public sealed class RobotsBridge
{
    const string AdapterFile = "DDU.UR10.Robots.dll";
    const string AdapterType = "DDU.UR10.RobotsAdapter.RobotsAdapter";

    static readonly object Gate = new();
    static RobotsBridge? current;
    static bool resolved;
    static string status = "Robots not checked yet.";

    readonly Func<string, Plane, Mesh?, double, Point3d?, IGH_Goo> makeTool;
    readonly Func<double[], object?, object?, object?, IGH_Goo> makeJointTarget;
    readonly Func<Plane, object?, object?, object?, bool, IGH_Goo> makeCartesianTarget;

    internal readonly Func<object?, bool> IsEgh;
    internal readonly Func<object?, double, IGH_Goo?> EghTool;
    internal readonly Func<object?, double> EghGap;
    internal readonly Func<object, double[], bool[], double[], string?, string?, string?, string?[]?, string?[]?, string?, (IGH_Goo Tool, IGH_Goo[] Commands)> EghPath;
    internal readonly Func<IGH_Goo, IGH_Goo, IGH_Goo, IGH_Goo> EghTarget;
    internal readonly Func<object?, string> RobotInfo;
    internal readonly Func<object, Plane> BaseOf;
    internal readonly Func<object?, (string Name, Plane Tcp)> ToolInfo;
    internal readonly Func<object, IGH_Goo, bool, (Plane Tcp, Mesh[] Meshes)> SolvePose;
    internal readonly Func<object?, double[]?> JointsOf;
    internal readonly Func<object?, (Plane Plane, object? Tool)?> CartesianOf;
    internal readonly Func<object, double, double[][]> SampleProgram;

    RobotsBridge(Type adapter, string version, Func<string, Plane, Mesh?, double, Point3d?, IGH_Goo> makeTool,
        Func<double[], object?, object?, object?, IGH_Goo> makeJointTarget,
        Func<Plane, object?, object?, object?, bool, IGH_Goo> makeCartesianTarget)
    {
        T Bind<T>(string method) where T : Delegate => (T)Delegate.CreateDelegate(typeof(T), adapter, method);
        IsEgh = Bind<Func<object?, bool>>("IsEgh");
        EghTool = Bind<Func<object?, double, IGH_Goo?>>("EghTool");
        EghGap = Bind<Func<object?, double>>("EghGap");
        EghPath = Bind<Func<object, double[], bool[], double[], string?, string?, string?, string?[]?, string?[]?, string?, (IGH_Goo, IGH_Goo[])>>("EghPath");
        EghTarget = Bind<Func<IGH_Goo, IGH_Goo, IGH_Goo, IGH_Goo>>("EghTarget");
        RobotInfo = Bind<Func<object?, string>>("RobotInfo");
        BaseOf = Bind<Func<object, Plane>>("BaseOf");
        ToolInfo = Bind<Func<object?, (string, Plane)>>("ToolInfo");
        SolvePose = Bind<Func<object, IGH_Goo, bool, (Plane, Mesh[])>>("SolvePose");
        JointsOf = Bind<Func<object?, double[]?>>("JointsOf");
        CartesianOf = Bind<Func<object?, (Plane, object?)?>>("CartesianOf");
        SampleProgram = Bind<Func<object, double, double[][]>>("SampleProgram");
        RobotsVersion = version;
        this.makeTool = makeTool;
        this.makeJointTarget = makeJointTarget;
        this.makeCartesianTarget = makeCartesianTarget;
    }

    /// <summary>A Robots JointTarget. Tool / speed / zone: Robots goo (or a number for speed mm/s, zone mm), or null.</summary>
    public IGH_Goo MakeJointTarget(double[] joints, object? tool, object? speed, object? zone)
        => makeJointTarget(joints, tool, speed, zone);

    /// <summary>A Robots CartesianTarget at a TCP plane in the robot base frame.</summary>
    public IGH_Goo MakeCartesianTarget(Plane plane, object? tool, object? speed, object? zone, bool linear)
        => makeCartesianTarget(plane, tool, speed, zone, linear);

    /// <summary>The bridge, or null when Robots 2.x is not available (see <see cref="Status"/>).</summary>
    public static RobotsBridge? Current
    {
        get
        {
            lock (Gate)
            {
                if (!resolved || (current is null && AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Robots")))
                {
                    resolved = true;
                    current = TryLoad(out status);
                }
                return current;
            }
        }
    }

    /// <summary>Why <see cref="Current"/> is null, or which Robots version is used.</summary>
    public static string Status
    {
        get { _ = Current; lock (Gate) return status; }
    }

    /// <summary>Version of the loaded Robots assembly.</summary>
    public string RobotsVersion { get; }

    /// <summary>A Robots Tool. <paramref name="tcpInFlangeFrame"/> is the TCP relative to the flange (tool0).</summary>
    public IGH_Goo MakeTool(string name, Plane tcpInFlangeFrame, Mesh? mesh = null, double massKg = 0, Point3d? centroid = null)
        => makeTool(name, tcpInFlangeFrame, mesh, massKg, centroid);

    static RobotsBridge? TryLoad(out string message)
    {
        try
        {
            var robots = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "Robots", StringComparison.Ordinal));
            if (robots is null)
            {
                message = "Robots is not installed; outputs are plain Grasshopper data.";
                return null;
            }

            var version = robots.GetName().Version ?? new Version(0, 0);
            if (version.Major < 2)
            {
                message = $"Robots {version.ToString(3)} is installed; DDU UR10 needs Robots 2.x. " +
                          "Upgrade Robots in the Package Manager. Outputs are plain Grasshopper data.";
                return null;
            }

            string? folder = PluginFolder();
            if (folder is null)
            {
                message = "Cannot find the DDU UR10 plugin folder; Robots outputs are off.";
                return null;
            }

            string path = Path.Combine(folder, AdapterFile);
            if (!File.Exists(path))
            {
                message = $"{AdapterFile} is missing next to DDU_UR10.gha; Robots outputs are off.";
                return null;
            }

            var adapter = Assembly.LoadFrom(path);
            var type = adapter.GetType(AdapterType, throwOnError: true)!;
            var makeTool = (Func<string, Plane, Mesh?, double, Point3d?, IGH_Goo>)Delegate.CreateDelegate(
                typeof(Func<string, Plane, Mesh?, double, Point3d?, IGH_Goo>), type, "MakeTool");
            var makeJoint = (Func<double[], object?, object?, object?, IGH_Goo>)Delegate.CreateDelegate(
                typeof(Func<double[], object?, object?, object?, IGH_Goo>), type, "MakeJointTarget");
            var makeCartesian = (Func<Plane, object?, object?, object?, bool, IGH_Goo>)Delegate.CreateDelegate(
                typeof(Func<Plane, object?, object?, object?, bool, IGH_Goo>), type, "MakeCartesianTarget");

            message = $"Robots {version.ToString(3)}";
            return new RobotsBridge(type, version.ToString(3), makeTool, makeJoint, makeCartesian);
        }
        catch (Exception e)
        {
            message = $"Robots outputs are off: {e.GetType().Name}: {e.Message}";
            return null;
        }
    }

    /// <summary>The folder DDU_UR10.gha was loaded from. Does not rely on Assembly.Location alone,
    /// which is empty when Grasshopper loads a .gha from memory.</summary>
    static string? PluginFolder()
    {
        string? location = Instances.ComponentServer?.FindAssembly(DDU_UR10Info.AssemblyId)?.Location;
        if (string.IsNullOrEmpty(location)) location = typeof(RobotsBridge).Assembly.Location;
        return string.IsNullOrEmpty(location) ? null : Path.GetDirectoryName(location);
    }
}
