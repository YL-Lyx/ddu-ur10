using DDU.UR10.Vision;
using DDU.UR10.Vision.Tests;

// dotnet run -- [filter...]          unit tests (TestKit)
// dotnet run -- hub [options]         camera hub outside Rhino, for the conformance scripts and the Python tools
// dotnet run -- robot <ip> <seconds> [--state <folder>]   live read-only check: camera frames located in the RTDE joint history
// dotnet run -- qr <L|M|Q|H> <mask> <text>   QR matrix as 0/1 rows, for conformance/qr_check.py
// dotnet run -- firewall <program path> [port]   read-only firewall check for incoming phone connections
if (args.Length > 0 && args[0] == "hub") return HubHost.Run(args[1..]);
if (args.Length > 0 && args[0] == "robot") return RobotCameraCheck.Run(args[1..]);
if (args.Length >= 4 && args[0] == "qr")
{
    var qr = QrCode.Encode(args[3], Enum.Parse<QrCode.Ecc>(args[1]), int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
    Console.Write($"{qr.Version} {qr.Mask}\n{qr.ToBitString()}");
    return 0;
}
if (args.Length >= 2 && args[0] == "firewall")
{
    var state = FirewallCheck.Check(args[1], args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 8443);
    Console.WriteLine($"checked={state.Checked} error={state.Error} profiles={state.ActiveProfiles} enabled={state.Enabled} blockAll={state.BlockAllInbound}");
    Console.WriteLine($"allow: {string.Join(" | ", state.AllowRules)}");
    Console.WriteLine($"block: {string.Join(" | ", state.BlockRules)}");
    Console.WriteLine($"open={state.Open} problem={state.Problem}");
    return 0;
}
return DDU.UR10.TestKit.TestRunner.Run(typeof(Program).Assembly, args);
