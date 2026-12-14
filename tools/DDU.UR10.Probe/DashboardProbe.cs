using DDU.UR10.Core.Robot;

namespace DDU.UR10.Probe;

/// <summary>Read-only dashboard queries (port 29999). <see cref="DashboardClient"/> refuses anything but queries.</summary>
static class DashboardProbe
{
    static readonly string[] Queries =
        ["PolyscopeVersion", "get robot model", "get serial number", "robotmode", "safetymode", "programState", "running"];

    public static int Run(string ip)
    {
        Console.WriteLine($"Connecting to {ip}:{DashboardClient.Port} (read-only queries only) ...");
        using var d = DashboardClient.Connect(ip);
        Console.WriteLine($"  greeting: {d.Greeting}");
        int major = 0;
        foreach (string query in Queries)
        {
            string answer = d.Query(query);
            Console.WriteLine($"  {query,-20} -> {answer}");
            if (query == "PolyscopeVersion" && DashboardClient.ParseVersion(answer) is { } v) major = v.Major;
        }
        if (major >= 5) Console.WriteLine($"  {"is in remote control",-20} -> {d.Query("is in remote control")}");
        else Console.WriteLine($"  {"is in remote control",-20} (skipped: CB3 has no remote control mode)");
        return 0;   // Dispose sends "quit"
    }
}
