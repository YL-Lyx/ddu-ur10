using System.Globalization;
using DDU.UR10.Probe;

// Read-only diagnostics. Nothing here moves the arm or the gripper, or sends anything to the controller.
//   DDU.UR10.Probe rtde <robot-ip> [seconds]    robot state over RTDE (port 30004)
//   DDU.UR10.Probe egh <turck-ip> [seconds]     EGH gripper status over the TURCK (Modbus 502, reads only)
//   DDU.UR10.Probe pad [seconds]                DualSense over raw HID (read access only)

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string mode = args.Length > 0 ? args[0] : "";
int needed = mode == "pad" ? 1 : 2;
if (mode is not ("rtde" or "egh" or "pad") || args.Length < needed)
{
    Console.WriteLine("usage: DDU.UR10.Probe rtde <robot-ip> [seconds]");
    Console.WriteLine("       DDU.UR10.Probe egh <turck-ip> [seconds]");
    Console.WriteLine("       DDU.UR10.Probe pad [seconds]");
    return 2;
}

double seconds = args.Length > needed ? double.Parse(args[needed], CultureInfo.InvariantCulture) : 5;
return mode switch
{
    "rtde" => RtdeProbe.Run(args[1], seconds),
    "egh" => EghProbe.Run(args[1], seconds),
    _ => PadProbe.Run(seconds),
};
