using System.Reflection;
using System.Runtime.CompilerServices;

namespace DDU.UR10.GH.Smoke;

/// <summary>
/// Entry point. Only sets up assembly resolution: RhinoCommon, Grasshopper and the plugin are loaded from their install
/// and build folders, so no Rhino type may be touched before <see cref="Resolve"/> is installed.
/// </summary>
public static class Program
{
    static string Meta(string key) =>
        typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == key).Value ?? "";

    [STAThread]
    public static int Main(string[] args)
    {
        string rhino = Meta("RhinoSystemDir"), gh = Meta("GrasshopperDir"), plugin = Meta("PluginDir"), robots = Meta("RobotsDir");
        Environment.SetEnvironmentVariable("PATH", rhino + ";" + Environment.GetEnvironmentVariable("PATH"));
        string[] folders = [plugin, rhino, gh, robots, Path.Combine(rhino, "netcore")];
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) => Resolve(e.Name, folders);
        return Run(args, robots);
    }

    static Assembly? Resolve(string fullName, string[] folders)
    {
        string name = new AssemblyName(fullName).Name ?? "";
        if (name.EndsWith(".resources", StringComparison.Ordinal)) return null;
        foreach (string folder in folders)
            foreach (string ext in new[] { ".dll", ".gha" })
            {
                string path = Path.Combine(folder, name + ext);
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Run(string[] args, string robotsDir) => Smoke.Run(args, robotsDir);
}
