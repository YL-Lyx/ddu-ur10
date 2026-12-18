using System.Runtime.Versioning;

namespace DDU.UR10.Core.Pad;

/// <summary>Whether this system has a DualSense reader. <see cref="PadReader"/> uses the Windows HID driver.</summary>
public static class PadSupport
{
    [SupportedOSPlatformGuard("windows")]
    public static bool Available => OperatingSystem.IsWindows();

    public const string Missing = "UR Teleop needs Windows for now: the DualSense controller cannot be read on macOS yet.";
}
