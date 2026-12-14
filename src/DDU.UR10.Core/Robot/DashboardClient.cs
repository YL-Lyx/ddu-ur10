using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using DDU.UR10.Core.Net;

namespace DDU.UR10.Core.Robot;

/// <summary>
/// Read-only client for the Dashboard Server (port 29999; CB3 and PolyScope 5, not PolyScope X). It refuses every
/// command outside <see cref="ReadOnlyCommands"/>, so it can never play, stop, load, power, release brakes or unlock
/// anything. One line per command, answers within 2 s. Not thread-safe.
/// </summary>
public sealed class DashboardClient : IDisposable
{
    public const int Port = 29999;

    /// <summary>The only commands this client sends. All are queries, plus "quit" to end the session.</summary>
    public static readonly IReadOnlySet<string> ReadOnlyCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "robotmode", "safetymode", "programState", "running", "PolyscopeVersion",
        "get robot model", "get serial number", "is in remote control", "quit",
    };

    readonly TcpClient client;
    readonly NetworkStream stream;
    readonly byte[] one = new byte[1];

    DashboardClient(TcpClient client)
    {
        this.client = client;
        stream = client.GetStream();
    }

    /// <summary>The server's first line, e.g. "Connected: Universal Robots Dashboard Server".</summary>
    public string Greeting { get; private set; } = "";

    /// <summary>Connects and reads the greeting. Throws <see cref="IOException"/> (ConnectFailureException when the
    /// connection fails: "refused" usually means the Dashboard service is off or this is PolyScope X).</summary>
    public static DashboardClient Connect(string host, int port = Port, TimeSpan? connectTimeout = null,
        CancellationToken cancel = default)
    {
        var tcp = ConnectFailureException.Connect(host, port, connectTimeout ?? TimeSpan.FromSeconds(3), cancel);
        var c = new DashboardClient(tcp);
        try
        {
            tcp.ReceiveTimeout = 2000;
            tcp.SendTimeout = 2000;
            c.Greeting = c.ReadLine();
            return c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    /// <summary>Sends one read-only command and returns the answer line. Throws <see cref="ArgumentException"/> for a
    /// command outside <see cref="ReadOnlyCommands"/> (nothing is sent) and <see cref="IOException"/> on timeout.</summary>
    public string Query(string command, TimeSpan? timeout = null)
    {
        if (!ReadOnlyCommands.Contains(command))
            throw new ArgumentException($"\"{command}\" is not a read-only dashboard query; this client never sends it.", nameof(command));
        int ms = (int)(timeout ?? TimeSpan.FromSeconds(2)).TotalMilliseconds;
        client.ReceiveTimeout = ms;
        byte[] bytes = Encoding.ASCII.GetBytes(command + "\n");
        try
        {
            stream.Write(bytes, 0, bytes.Length);
        }
        catch (SocketException e)
        {
            throw new IOException($"Dashboard write failed: {e.Message}", e);
        }
        return ReadLine();
    }

    /// <summary>"RUNNING", "POWER_OFF", ... from "Robotmode: RUNNING".</summary>
    public string RobotMode() => AfterColon(Query("robotmode"));

    /// <summary>"NORMAL", "PROTECTIVE_STOP", ... from "Safetymode: NORMAL".</summary>
    public string SafetyMode() => AfterColon(Query("safetymode"));

    /// <summary>"STOPPED &lt;program&gt;", "PLAYING &lt;program&gt;" or "PAUSED &lt;program&gt;". For scripts sent over
    /// a socket this may say STOPPED although a script runs; use RTDE runtime_state instead.</summary>
    public string ProgramState() => Query("programState");

    /// <summary>Raw answer, e.g. "URSoftware 3.15.8.106339 (Jun 08 2022)".</summary>
    public string PolyscopeVersion() => Query("PolyscopeVersion");

    /// <summary>"UR10", "UR5", ... (CB3 3.12+; older versions do not understand the command).</summary>
    public string RobotModel() => Query("get robot model").Trim();

    /// <summary>Parses "3.15.8" from a PolyscopeVersion answer; null if there is no version number in it.</summary>
    public static (int Major, int Minor, int Bugfix)? ParseVersion(string answer)
    {
        var m = Regex.Match(answer, @"(\d+)\.(\d+)\.(\d+)");
        if (!m.Success) return null;
        return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
    }

    /// <summary>True if the server did not understand the command (older software).</summary>
    public static bool NotUnderstood(string answer) =>
        answer.StartsWith("could not understand", StringComparison.OrdinalIgnoreCase);

    static string AfterColon(string answer)
    {
        int i = answer.IndexOf(':');
        return (i >= 0 ? answer[(i + 1)..] : answer).Trim();
    }

    string ReadLine()
    {
        var sb = new StringBuilder();
        try
        {
            while (true)
            {
                int n = stream.Read(one, 0, 1);
                if (n == 0)
                {
                    if (sb.Length > 0) break;
                    throw new IOException("The dashboard server closed the connection.");
                }
                char c = (char)one[0];
                if (c == '\n') break;
                if (c != '\r') sb.Append(c);
                if (sb.Length > 4096) throw new InvalidDataException("Dashboard answer too long.");
            }
        }
        catch (SocketException e)
        {
            throw new IOException($"Dashboard read failed: {e.Message}", e);
        }
        return sb.ToString();
    }

    /// <summary>Sends "quit" (best effort) and closes.</summary>
    public void Dispose()
    {
        try
        {
            if (client.Connected)
            {
                byte[] bytes = Encoding.ASCII.GetBytes("quit\n");
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        catch
        {
            // closing anyway
        }
        stream.Dispose();
        client.Dispose();
    }
}
