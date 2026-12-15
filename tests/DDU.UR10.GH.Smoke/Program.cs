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
        // Release checks load the plugin from an unpacked or installed package instead of the build folder.
        if (Environment.GetEnvironmentVariable("DDU_UR10_PLUGIN_DIR") is { Length: > 0 } packaged)
        {
            if (!File.Exists(Path.Combine(packaged, "DDU_UR10.gha")))
            {
                Console.WriteLine("DDU_UR10_PLUGIN_DIR has no DDU_UR10.gha: " + packaged);
                return 2;
            }
            plugin = packaged;
        }
        Console.WriteLine("Plugin folder: " + plugin);
        Environment.SetEnvironmentVariable("PATH", rhino + ";" + Environment.GetEnvironmentVariable("PATH"));
        // --no-robots must look like a PC without Robots: never resolve Robots from its install folder.
        string[] folders = args.Contains("--no-robots")
            ? [plugin, rhino, gh, Path.Combine(rhino, "netcore")]
            : [plugin, rhino, gh, robots, Path.Combine(rhino, "netcore")];
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) => Resolve(e.Name, folders);
        if (args.Contains("--no-robots"))
            AppDomain.CurrentDomain.AssemblyLoad += (_, e) =>
            {
                // Grasshopper loads every installed library (Robots too, if this PC has it) on first ComponentServer use.
                if (e.LoadedAssembly.GetName().Name is "Robots")
                    Smoke.RobotsLoadedBy = Environment.StackTrace.Contains("GH_ComponentServer.LoadExternalFiles", StringComparison.Ordinal)
                        ? "Grasshopper's library loader" : "other code";
            };
        return Run(args, robots, plugin);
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
    static int Run(string[] args, string robotsDir, string pluginDir) => Smoke.Run(args, robotsDir, pluginDir);
}
