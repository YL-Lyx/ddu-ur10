using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace DDU.UR10.Vision.Tests;

/// <summary>On macOS .NET has no System.Drawing: takes Rhino's, from the folder the tests were built against.</summary>
static class MacLibraries
{
    [ModuleInitializer]
    internal static void Register()
    {
        if (!OperatingSystem.IsMacOS()) return;
        string? folder = typeof(MacLibraries).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "RhinoSystemDir")?.Value;
        if (folder is null) return;
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            Path.Combine(folder, name.Name + ".dll") is var file && File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
    }
}
