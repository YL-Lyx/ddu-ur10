using System.Security.Cryptography;
using System.Text.Json;

namespace DDU.UR10.Core.Agent;

/// <summary>Where the Agent Connector listens and its token, for the stdio relay and for client setup.</summary>
public sealed record AgentConnectorInfo(int Port, string Token, int Pid, string StartedUtc)
{
    public string Endpoint => $"http://127.0.0.1:{Port}/mcp";
}

/// <summary>
/// %LOCALAPPDATA%\DDU_UR10\agent\connector.json: port, token and Rhino's process id. The token is kept across Rhino
/// sessions (clients keep their setup) until the user asks for a new one. LOCALAPPDATA is readable by this user only.
/// </summary>
public static class AgentConnectorFile
{
    public const int FirstPort = 8792, LastPort = 8799;

    public static string Folder =>
        Environment.GetEnvironmentVariable("DDU_UR10_AGENT_FILE") is { Length: > 0 } test
            ? Path.GetDirectoryName(Path.GetFullPath(test))!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "agent");

    /// <summary>connector.json; the environment variable DDU_UR10_AGENT_FILE moves it (tests, the relay's tests).</summary>
    public static string FilePath =>
        Environment.GetEnvironmentVariable("DDU_UR10_AGENT_FILE") is { Length: > 0 } test ? test : Path.Combine(Folder, "connector.json");

    public static AgentConnectorInfo? Read(string? path = null)
    {
        try
        {
            var o = JsonSerializer.Deserialize<AgentConnectorInfo>(File.ReadAllText(path ?? FilePath));
            return o is { Token.Length: > 0 } ? o : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The kept token, or a new one when there is none (or when <paramref name="renew"/>).</summary>
    public static string Token(bool renew = false, string? path = null)
    {
        if (!renew && Read(path) is { } info) return info.Token;
        return NewToken();
    }

    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static void Write(int port, string token, string? path = null)
    {
        path ??= FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var info = new AgentConnectorInfo(port, token, Environment.ProcessId, DateTime.UtcNow.ToString("u"));
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }
}
