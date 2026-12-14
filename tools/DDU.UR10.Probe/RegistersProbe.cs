using DDU.UR10.Core.Robot;
using DDU.UR10.Core.Rtde;

namespace DDU.UR10.Probe;

/// <summary>
/// Which RTDE input registers 24..47 another client holds. Sends only the protocol and version requests and two input
/// SETUPs on a connection of its own, then closes it: no START, no data package, so no register is ever written and
/// the arm cannot move.
/// </summary>
static class RegistersProbe
{
    public static int Run(string ip)
    {
        Console.WriteLine($"Connecting to {ip}:{RtdeProtocol.Port} (input SETUP only, no START, nothing written) ...");
        ControllerVersion version;
        int protocol;
        RtdeInputSetup doubles, ints;
        using (var c = RtdeConnection.Open(ip))
        {
            protocol = c.ProtocolVersion;
            version = c.GetControllerVersion();
            doubles = c.TrySetupInputs(Names("input_double_register_"));
            ints = c.TrySetupInputs(Names("input_int_register_"));
        }   // closed here, before printing: the probe holds the registers only for milliseconds

        Console.WriteLine($"Controller {version}, RTDE protocol {protocol}");
        Print("input doubles", doubles);
        Print("input ints   ", ints);
        Console.WriteLine(RegisterSearch.FromSetups(doubles, ints).Describe());
        return 0;
    }

    static string[] Names(string prefix) =>
        Enumerable.Range(RegisterSearch.First, RegisterSearch.Last - RegisterSearch.First + 1).Select(i => prefix + i).ToArray();

    static void Print(string what, RtdeInputSetup s)
    {
        var groups = s.Types.Select((t, k) => (Register: RegisterSearch.First + k, Type: t))
            .GroupBy(x => x.Type)
            .Select(g => $"{g.Key} {RegisterSearch.Ranges(g.Select(x => x.Register).ToList())}");
        Console.WriteLine($"  {what}: recipe id {s.Id}; {string.Join("; ", groups)}");
    }
}
