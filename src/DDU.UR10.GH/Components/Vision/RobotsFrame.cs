using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>A Robots Frame (work object) from a plane, by reflection on the loaded Robots assemblies, so the vision code
/// needs no compile-time reference to Robots. Null when Robots 2.x is not loaded.</summary>
internal static class RobotsFrame
{
    public static IGH_Goo? TryMake(Plane plane, string name)
    {
        try
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            var frameType = assemblies.Select(a => a.GetType("Robots.Frame", false)).FirstOrDefault(t => t is not null);
            var gooType = assemblies.Select(a => a.GetType("Robots.Grasshopper.GH_Frame", false)).FirstOrDefault(t => t is not null);
            if (frameType is null || gooType is null) return null;
            var ctor = frameType.GetConstructors().FirstOrDefault(c => c.GetParameters() is { Length: > 0 } p && p[0].ParameterType == typeof(Plane));
            if (ctor is null) return null;
            var args = ctor.GetParameters().Select((p, i) => i == 0 ? plane
                : p.Name == "name" ? name
                : p.HasDefaultValue ? p.DefaultValue : (p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)).ToArray();
            object frame = ctor.Invoke(args);
            var goo = Activator.CreateInstance(gooType) as IGH_Goo;
            gooType.GetProperty("Value")?.SetValue(goo, frame);
            return goo;
        }
        catch (Exception e)
        {
            DDU.UR10.Vision.VisionLog.Write("Robots Frame: " + e.Message);
            return null;
        }
    }
}
