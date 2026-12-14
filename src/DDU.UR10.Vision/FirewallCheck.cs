using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DDU.UR10.Vision;

/// <summary>What Windows Defender Firewall will do with phones connecting to a program.</summary>
public sealed record FirewallState
{
    /// <summary>False when the check could not run (not Windows, or the firewall API failed); see <see cref="Error"/>.</summary>
    public required bool Checked { get; init; }

    public string? Error { get; init; }

    /// <summary>Network categories of the active networks, e.g. "Public" (eduroam is Public).</summary>
    public required string ActiveProfiles { get; init; }

    /// <summary>False when the firewall is off for all active profiles: nothing to do.</summary>
    public required bool Enabled { get; init; }

    /// <summary>"Block all incoming connections" is set: allow rules are ignored.</summary>
    public required bool BlockAllInbound { get; init; }

    /// <summary>Enabled inbound allow rules for the program that cover the port in an active profile.</summary>
    public required IReadOnlyList<string> AllowRules { get; init; }

    /// <summary>Enabled inbound block rules for the program in an active profile. Block wins over allow.</summary>
    public required IReadOnlyList<string> BlockRules { get; init; }

    /// <summary>Phones can probably connect.</summary>
    public bool Open => Checked && (!Enabled || (!BlockAllInbound && BlockRules.Count == 0 && AllowRules.Count > 0));

    /// <summary>One line for the user, or null when nothing is wrong.</summary>
    public string? Problem =>
        !Checked ? null
        : !Enabled ? null
        : BlockAllInbound ? "Windows Firewall blocks all incoming connections on this network."
        : BlockRules.Count > 0 ? $"Windows Firewall has a block rule for this program: \"{BlockRules[0]}\". Remove it in Windows Defender Firewall, Advanced settings, Inbound Rules."
        : AllowRules.Count == 0 ? $"Windows Firewall has no allow rule for this program on {ActiveProfiles} networks. Use \"Allow phone connections\"."
        : null;
}

/// <summary>
/// Read-only check of Windows Defender Firewall for incoming phone connections, and the one command that adds the rule.
/// The check uses the firewall's COM API (HNetCfg.FwPolicy2) and changes nothing.
/// </summary>
public static class FirewallCheck
{
    /// <summary>Name of the rule <see cref="AllowCommand"/> adds.</summary>
    public const string RuleName = "DDU UR10 Camera (phone connections)";

    // NET_FW_PROFILE_TYPE2, NET_FW_RULE_DIRECTION, NET_FW_ACTION, NET_FW_IP_PROTOCOL
    const int Domain = 1, Private = 2, Public = 4;
    const int DirectionIn = 1;
    const int ActionBlock = 0, ActionAllow = 1;
    const int ProtocolTcp = 6, ProtocolAny = 256;

    /// <summary>Checks the rules for <paramref name="program"/> (full path) and TCP <paramref name="port"/>.</summary>
    public static FirewallState Check(string program, int port)
    {
        if (!OperatingSystem.IsWindows())
            return Failed("not Windows");
        object? policy = null;
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: false);
            if (type is null) return Failed("firewall API not available");
            policy = Activator.CreateInstance(type);
            dynamic p = policy!;
            int profiles = (int)p.CurrentProfileTypes;
            bool enabled = false, blockAll = false;
            foreach (int bit in new[] { Domain, Private, Public })
            {
                if ((profiles & bit) == 0) continue;
                if ((bool)p.FirewallEnabled[bit])
                {
                    enabled = true;
                    if ((bool)p.BlockAllInboundTraffic[bit]) blockAll = true;
                }
            }

            string target = Normalize(program);
            var allow = new List<string>();
            var block = new List<string>();
            foreach (dynamic rule in p.Rules)
            {
                try
                {
                    if (!(bool)rule.Enabled || (int)rule.Direction != DirectionIn) continue;
                    if (((int)rule.Profiles & profiles) == 0) continue;
                    string? app = rule.ApplicationName as string;
                    // A rule without a program applies to every program; only count those for an explicit port.
                    bool forProgram = app is not null && string.Equals(Normalize(app), target, StringComparison.OrdinalIgnoreCase);
                    int protocol = (int)rule.Protocol;
                    bool tcp = protocol == ProtocolTcp || protocol == ProtocolAny;
                    if (!tcp) continue;
                    bool portMatches = PortMatches(rule.LocalPorts as string, port);
                    if ((int)rule.Action == ActionBlock && forProgram) block.Add((string)rule.Name);
                    else if ((int)rule.Action == ActionAllow && portMatches && (forProgram || (app is null && rule.LocalPorts is string lp && lp != "*")))
                        allow.Add((string)rule.Name);
                }
                finally
                {
                    Marshal.FinalReleaseComObject(rule);
                }
            }
            return new FirewallState
            {
                Checked = true,
                ActiveProfiles = ProfileNames(profiles),
                Enabled = enabled,
                BlockAllInbound = blockAll,
                AllowRules = allow,
                BlockRules = block,
            };
        }
        catch (Exception e)
        {
            return Failed(e.Message);
        }
        finally
        {
            if (policy is not null && Marshal.IsComObject(policy)) Marshal.FinalReleaseComObject(policy);
        }
    }

    /// <summary>
    /// The netsh arguments that allow <paramref name="program"/> to receive TCP on the phone ports from private addresses
    /// only, on all profiles. Needs an administrator; run with <see cref="RunElevated"/>.
    /// </summary>
    public static string AllowCommand(string program, int firstPort, int lastPort) =>
        $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow enable=yes profile=any " +
        $"program=\"{program}\" protocol=TCP " +
        "localport=" + firstPort.ToString(CultureInfo.InvariantCulture) + "-" + lastPort.ToString(CultureInfo.InvariantCulture) +
        " remoteip=10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,192.0.0.0/24";

    /// <summary>Runs netsh with a UAC prompt. Returns false when the user said no or netsh failed.</summary>
    public static bool RunElevated(string netshArguments, out string message)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                Arguments = netshArguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process is null)
            {
                message = "netsh did not start.";
                return false;
            }
            process.WaitForExit(30000);
            message = process.ExitCode == 0 ? "Rule added." : $"netsh exit code {process.ExitCode}.";
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            message = "Cancelled at the administrator prompt.";
            return false;
        }
        catch (Exception e)
        {
            message = e.Message;
            return false;
        }
    }

    static FirewallState Failed(string error) => new()
    {
        Checked = false,
        Error = error,
        ActiveProfiles = "",
        Enabled = false,
        BlockAllInbound = false,
        AllowRules = Array.Empty<string>(),
        BlockRules = Array.Empty<string>(),
    };

    static string Normalize(string path)
    {
        string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        try { return Path.GetFullPath(expanded); }
        catch { return expanded; }
    }

    internal static bool PortMatches(string? ports, int port)
    {
        if (string.IsNullOrWhiteSpace(ports) || ports == "*") return true;
        foreach (string part in ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = part.IndexOf('-');
            if (dash > 0
                && int.TryParse(part[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out int a)
                && int.TryParse(part[(dash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int b))
            {
                if (port >= a && port <= b) return true;
            }
            else if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int single) && single == port)
            {
                return true;
            }
        }
        return false;
    }

    static string ProfileNames(int profiles)
    {
        var names = new List<string>();
        if ((profiles & Domain) != 0) names.Add("Domain");
        if ((profiles & Private) != 0) names.Add("Private");
        if ((profiles & Public) != 0) names.Add("Public");
        return names.Count == 0 ? "no" : string.Join(" and ", names);
    }
}
