using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Teleop;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>Makes the real robot link (UR program over RTDE + 30002).</summary>
internal static class RealArmFactory
{
    public static IArmLink Create(CellConfig cell) =>
        throw new NotSupportedException("Real mode is not built into this version yet.");
}

/// <summary>Makes the real EGH gripper (Modbus TCP to the TURCK).</summary>
internal static class RealGripperFactory
{
    public static IGripper Create(string turckIp, int ioLinkPort, double openWidthMm) =>
        throw new NotSupportedException("The real gripper is not built into this version yet.");
}
