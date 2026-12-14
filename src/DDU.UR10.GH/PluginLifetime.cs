using System.Diagnostics;
using Rhino;

namespace DDU.UR10.GH;

/// <summary>
/// Shuts down long-lived resources (robot connections, the camera hub, reader threads) when Rhino closes.
/// Components still dispose their own resources on RemovedFromDocument and document close; this is the backstop.
/// Shared by teleop and vision.
/// </summary>
public static class PluginLifetime
{
    static readonly object Gate = new();
    static readonly List<IDisposable> Items = [];
    static bool installed;

    /// <summary>Registers a resource. Dispose the returned handle to unregister it without disposing the resource.</summary>
    public static IDisposable Register(IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (Gate) Items.Add(resource);
        return new Registration(resource);
    }

    /// <summary>Removes a resource without disposing it.</summary>
    public static void Unregister(IDisposable resource)
    {
        lock (Gate) Items.Remove(resource);
    }

    /// <summary>Disposes every registered resource, newest first. Never throws.</summary>
    public static void DisposeAll()
    {
        IDisposable[] items;
        lock (Gate)
        {
            items = [.. Items];
            Items.Clear();
        }
        for (int i = items.Length - 1; i >= 0; i--)
        {
            try { items[i].Dispose(); }
            catch (Exception e) { Debug.WriteLine($"DDU UR10: disposing {items[i].GetType().Name} failed: {e.Message}"); }
        }
    }

    internal static void Install()
    {
        lock (Gate)
        {
            if (installed) return;
            installed = true;
        }
        RhinoApp.Closing += (_, _) => DisposeAll();
    }

    sealed class Registration(IDisposable resource) : IDisposable
    {
        public void Dispose() => Unregister(resource);
    }
}
