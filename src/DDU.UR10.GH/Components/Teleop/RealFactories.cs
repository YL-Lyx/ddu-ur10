using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Teleop;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>Makes the real robot link: RTDE state (30004) now; our program over 30002 only when PS asks for it.</summary>
internal static class RealArmFactory
{
    public static IArmLink Create(CellConfig cell)
    {
        if (string.IsNullOrWhiteSpace(cell.RobotIp))
            throw new InvalidOperationException($"Cell '{cell.Name}' has no robot address (robot_ip).");
        return new UrArmLink(cell.RobotIp.Trim());
    }
}

/// <summary>Makes the real EGH gripper (Modbus TCP to the TURCK). Connecting writes STOP, then takes the gripper over.</summary>
internal static class RealGripperFactory
{
    public static IGripper Create(string turckIp, int ioLinkPort, double openWidthMm) =>
        new EghGripper(turckIp, ioLinkPort: ioLinkPort, openWidthMm: openWidthMm);
}
