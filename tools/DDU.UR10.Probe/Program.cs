using System.Globalization;
using DDU.UR10.Core.Robot;
using DDU.UR10.Probe;

// Diagnostics that never move the arm or the gripper, never send a program and never write a register.
//   DDU.UR10.Probe rtde <robot-ip> [seconds]    robot state over RTDE (port 30004, outputs only)
//   DDU.UR10.Probe dashboard <robot-ip>         read-only dashboard queries (port 29999)
//   DDU.UR10.Probe registers <robot-ip>         which RTDE input registers 24-47 are in use (input SETUP only, no START)
//   DDU.UR10.Probe script [double-base int-base]  print the teleop URScript program (offline, sends nothing)
//   DDU.UR10.Probe egh <turck-ip> [seconds]     EGH gripper status over the TURCK (Modbus 502, reads only)
//   DDU.UR10.Probe pad [seconds]                DualSense over raw HID (read access only)
//   DDU.UR10.Probe teleop-link <robot-ip> [s]   what UR Teleop real mode sees before program startup (state + read-only preflight)
//   DDU.UR10.Probe ros-env                      the DDU-UR10-ROS2 environment: WSL, distro, version (changes nothing)
//   DDU.UR10.Probe ros [ws-uri] [seconds]       rosbridge: /joint_states rate, /compute_fk vs the plugin's FK, round trips
//   DDU.UR10.Probe ros-moveit                   the ROS components' MoveIt calls (IK, check, scene, plan) on the sim profile

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string mode = args.Length > 0 ? args[0] : "";
if (mode == "ros-env") return DDU.UR10.Probe.RosProbe.Env();
if (mode == "ros-moveit") return DDU.UR10.Probe.RosMoveItProbe.Run();
if (mode == "ros")
{
    var uri = args.Length > 1 ? new Uri(args[1]) : DDU.UR10.Core.Ros.RosEnvironment.SimUri;
    double s = args.Length > 2 ? double.Parse(args[2], CultureInfo.InvariantCulture) : 3;
    return DDU.UR10.Probe.RosProbe.Run(uri, s);
}
int needed = mode is "pad" or "script" ? 1 : 2;
if (mode is not ("rtde" or "dashboard" or "registers" or "script" or "egh" or "pad" or "teleop-link") || args.Length < needed)
{
    Console.WriteLine("usage: DDU.UR10.Probe rtde <robot-ip> [seconds]");
    Console.WriteLine("       DDU.UR10.Probe dashboard <robot-ip>");
    Console.WriteLine("       DDU.UR10.Probe registers <robot-ip>");
    Console.WriteLine("       DDU.UR10.Probe script [double-base int-base]");
    Console.WriteLine("       DDU.UR10.Probe egh <turck-ip> [seconds]");
    Console.WriteLine("       DDU.UR10.Probe pad [seconds]");
    Console.WriteLine("       DDU.UR10.Probe teleop-link <robot-ip> [seconds]");
    return 2;
}

if (mode == "script")
{
    int d = args.Length > 2 ? int.Parse(args[1], CultureInfo.InvariantCulture) : RegisterSearch.First;
    int i = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : RegisterSearch.First;
    Console.Write(UrTeleopScript.Generate(new RegisterBlock(d, i), 123456789, new UrControllerOptions()));
    return 0;
}
if (mode == "dashboard") return DashboardProbe.Run(args[1]);
if (mode == "registers") return RegistersProbe.Run(args[1]);

double seconds = args.Length > needed ? double.Parse(args[needed], CultureInfo.InvariantCulture) : 5;
return mode switch
{
    "rtde" => RtdeProbe.Run(args[1], seconds),
    "egh" => EghProbe.Run(args[1], seconds),
    "teleop-link" => TeleopLinkProbe.Run(args[1], seconds),
    _ => PadProbe.Run(seconds),
};
