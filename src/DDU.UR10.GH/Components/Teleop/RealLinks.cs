using System.Runtime.InteropServices;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Teleop;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>
/// Connections to real hardware: one owner per robot and per TURCK in this Rhino, and the factories for the real arm
/// and the real gripper.
/// </summary>
internal static class RealLinks
{
    static readonly object Gate = new();
    static readonly Dictionary<string, Guid> Owners = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Claims an address ("robot 192.168.1.101", "turck 192.168.1.252") for one component instance.</summary>
    public static bool TryClaim(string key, Guid owner, out string reason)
    {
        lock (Gate)
        {
            if (Owners.TryGetValue(key, out var held) && held != owner)
            {
                reason = $"{key} is already connected by another component in this Rhino. Only one component may connect to it.";
                return false;
            }
            Owners[key] = owner;
            reason = "";
            return true;
        }
    }

    /// <summary>True when nobody else holds the address.</summary>
    public static bool IsFree(string key, Guid owner, out string reason)
    {
        lock (Gate)
        {
            if (Owners.TryGetValue(key, out var held) && held != owner)
            {
                reason = $"{key} is already connected by another component in this Rhino. Only one component may connect to it.";
                return false;
            }
            reason = "";
            return true;
        }
    }

    public static void Release(string key, Guid owner)
    {
        lock (Gate)
        {
            if (Owners.TryGetValue(key, out var held) && held == owner) Owners.Remove(key);
        }
    }

    /// <summary>The real robot link for a cell. Throws with an English message when it cannot be made.</summary>
    public static IArmLink CreateArm(CellConfig cell) => RealArmFactory.Create(cell);

    /// <summary>The real EGH via the TURCK. Throws with an English message when it cannot be made.</summary>
    public static IGripper CreateGripper(string turckIp, int ioLinkPort, double openWidthMm) =>
        RealGripperFactory.Create(turckIp, ioLinkPort, openWidthMm);
}

/// <summary>Keeps Windows from sleeping while a teleop session runs (pad input is not user activity).</summary>
internal static class KeepAwake
{
    const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001, EsDisplayRequired = 0x00000002;
    static int count;

    /// <summary>Call on the UI thread (the state belongs to the calling thread).</summary>
    public static void Acquire()
    {
        if (count++ == 0) SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
    }

    public static void Release()
    {
        if (count == 0) return;
        if (--count == 0) SetThreadExecutionState(EsContinuous);
    }

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
}
