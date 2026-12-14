using DDU.UR10.Vision;
using DDU.UR10.Vision.Tests;

// dotnet run -- [filter...]          unit tests (TestKit)
// dotnet run -- hub [options]         camera hub outside Rhino, for the conformance scripts and the Python tools
// dotnet run -- qr <L|M|Q|H> <mask> <text>   QR matrix as 0/1 rows, for conformance/qr_check.py
if (args.Length > 0 && args[0] == "hub") return HubHost.Run(args[1..]);
if (args.Length >= 4 && args[0] == "qr")
{
    var qr = QrCode.Encode(args[3], Enum.Parse<QrCode.Ecc>(args[1]), int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
    Console.Write($"{qr.Version} {qr.Mask}\n{qr.ToBitString()}");
    return 0;
}
return DDU.UR10.TestKit.TestRunner.Run(typeof(Program).Assembly, args);
