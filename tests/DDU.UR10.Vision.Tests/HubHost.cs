using System.Globalization;
using System.Text;

namespace DDU.UR10.Vision.Tests;

/// <summary>Runs the camera hub as a console program (stage C0): for the conformance scripts and the Python tools.</summary>
internal static class HubHost
{
    public static int Run(string[] args)
    {
        string state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "vision", "hub");
        bool localApi = false;
        int port = 8443;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--state": state = args[++i]; break;
                case "--local-api": localApi = true; break;
                case "--port": port = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                default:
                    Console.Error.WriteLine("usage: hub [--state <folder>] [--local-api] [--port <first phone port>]");
                    return 2;
            }
        }

        Console.OutputEncoding = Encoding.UTF8;
        using var stop = new ManualResetEventSlim();
        using var hub = new CameraHub(new CameraHubOptions
        {
            StateDirectory = state,
            LocalApi = localApi,
            PhonePort = port,
            LastPhonePort = port + 7,
            Log = Console.WriteLine,
        });
        string shown = "";
        void ShowPairing()
        {
            var urls = hub.PairingUrls;
            string key = string.Join("|", urls.Select(u => u.Url)) + hub.Pin;
            if (key == shown) return;
            shown = key;
            foreach (var (url, adapter) in urls)
            {
                Console.WriteLine($"\n{adapter}: {url}");
                Console.Write(QrCode.Encode(url).ToConsoleText());
            }
            Console.WriteLine($"PIN {hub.Pin}");
        }
        hub.Changed += ShowPairing;
        hub.ShutdownRequested += () => stop.Set();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
        hub.Start();
        Console.WriteLine($"State folder: {state}");
        var lastStage = (HubStage)(-1);
        while (!stop.Wait(1000))
        {
            var stage = hub.Stage;
            if (stage != lastStage)
            {
                Console.WriteLine($"Stage: {stage}");
                lastStage = stage;
            }
        }
        Console.WriteLine("Stopping.");
        return 0;
    }
}
