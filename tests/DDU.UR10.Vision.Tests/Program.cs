using DDU.UR10.Vision;
using DDU.UR10.Vision.Tests;

// dotnet run -- [filter...]          unit tests (TestKit)
// dotnet run -- import <folder> [store]   install models from a folder (as the Model window's Import)
// dotnet run -- numbers <picture> [--download]   every model on one picture, compared with the numbers of Windows
// dotnet run -- hub [options]         camera hub outside Rhino, for the conformance scripts and the Python tools
// dotnet run -- robot <ip> <seconds> [--state <folder>]   live read-only check: camera frames located in the RTDE joint history
// dotnet run -- qr <L|M|Q|H> <mask> <text>   QR matrix as 0/1 rows, for conformance/qr_check.py
// dotnet run -- firewall <program path> [port]   read-only firewall check for incoming phone connections
// The ONNX Runtime adapter is found where the plugin's development build finds it: artifacts\vision\<Configuration>.
if (Environment.GetEnvironmentVariable("DDU_UR10_VISION_RUNTIME") is null)
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "DDU.UR10.sln")))
        {
#if DEBUG
            const string config = "Debug";
#else
            const string config = "Release";
#endif
            Environment.SetEnvironmentVariable("DDU_UR10_VISION_RUNTIME", Path.Combine(dir.FullName, "artifacts", "vision", config));
            break;
        }
}
if (args.Length > 0 && args[0] == "hub") return HubHost.Run(args[1..]);
if (args.Length > 1 && args[0] == "numbers") return ModelNumbers.Run(args[1..]);
if (args.Length >= 2 && args[0] == "import")
{
    // dotnet run -- import <folder> [store]: the Model window's "Import from folder", outside Rhino
    if (args.Length > 2) DDU.UR10.Vision.Models.ModelStore.Root = args[2];
    Console.WriteLine(DDU.UR10.Vision.Models.ModelStore.Import(args[1], new Progress<string>(Console.WriteLine)));
    foreach (var m in DDU.UR10.Vision.Models.ModelCatalog.All)
        Console.WriteLine($"{m.Id}: {DDU.UR10.Vision.Models.ModelStore.StateOf(m)}");
    return 0;
}
if (args.Length > 0 && args[0] == "foreign")
{
    // As in Rhino with LunchBox installed: another plugin's ONNX Runtime (1.19, CPU only) is loaded first.
    string lb = args[1];
    var foreign = System.Reflection.Assembly.LoadFrom(System.IO.Path.Combine(lb, "Microsoft.ML.OnnxRuntime.dll"));
    System.Runtime.InteropServices.NativeLibrary.Load(System.IO.Path.Combine(lb, "onnxruntime.dll"));
    Console.WriteLine($"loaded first: {foreign.GetName().Version} from {lb}");
    Console.WriteLine(DDU.UR10.Vision.Inference.OnnxHost.Status);
    var m = DDU.UR10.Vision.Models.ModelCatalog.Find("rtmpose-body-m")!;
    using var sess = DDU.UR10.Vision.Inference.OnnxHost.Open(DDU.UR10.Vision.Models.ModelStore.PathOf(m, "end2end.onnx"), true);
    Console.WriteLine($"opened on {sess.Provider}");
    return sess.OnGpu ? 0 : 1;
}
if (args.Length > 0 && args[0] == "steps") return DDU.UR10.Vision.Tests.LiveBench.Steps();
if (args.Length > 0 && args[0] == "livebench") return DDU.UR10.Vision.Tests.LiveBench.Run(args[1..]);
if (args.Length > 0 && args[0] == "opentime")
{
    // dotnet run -- opentime [model ids]: how long each installed model file takes to open, one at a time
    var ids = args.Length > 1 ? args[1..] : DDU.UR10.Vision.Models.ModelCatalog.All.Select(m => m.Id).ToArray();
    foreach (var id in ids)
    {
        var m = DDU.UR10.Vision.Models.ModelCatalog.Find(id);
        if (m is null || DDU.UR10.Vision.Models.ModelStore.StateOf(m) != DDU.UR10.Vision.Models.ModelState.Installed) continue;
        foreach (var f in m.Files.Where(f => f.Name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var s = DDU.UR10.Vision.Inference.OnnxHost.Open(DDU.UR10.Vision.Models.ModelStore.PathOf(m, f.Name), m.Device != "cpu");
            Console.WriteLine($"{id}/{f.Name}: {sw.Elapsed.TotalSeconds:0.00} s on {s.Provider}");
        }
    }
    return 0;
}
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
