using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DDU.UR10.Core.Agent;

/// <summary>
/// Connecting the desktop agents in one step: a stable copy of the stdio relay (so plugin updates never break a
/// client's setup), a Claude Desktop extension (.mcpb, installed with one click in Claude) and the Codex config.
/// </summary>
public static class AgentSetup
{
    public const string ServerName = "ddu-ur10";
    public const string RelayExe = "DDU.UR10.AgentRelay.exe";

    /// <summary>The relay's files: the apphost, its assembly and the runtime files (framework-dependent, .NET 8).</summary>
    public static readonly string[] RelayFiles =
        [RelayExe, "DDU.UR10.AgentRelay.dll", "DDU.UR10.AgentRelay.runtimeconfig.json", "DDU.UR10.AgentRelay.deps.json"];

    /// <summary>On macOS the relay's assembly is started by a script that finds a .NET: the one inside Rhino.</summary>
    public const string RelayScript = "relay.sh";

    /// <summary>%LOCALAPPDATA%\DDU_UR10\agent\relay (macOS: ~/Library/Application Support/DDU_UR10/agent/relay): the
    /// path every client setup points to.</summary>
    public static string RelayFolder => Path.Combine(AgentConnectorFile.Folder, "relay");

    public static string StableRelayPath => Path.Combine(RelayFolder, OperatingSystem.IsMacOS() ? RelayScript : RelayExe);

    /// <summary>
    /// Copies the relay from the plugin folder to <paramref name="target"/> when it is missing or different. A copy in
    /// use by a running client is left as it is (the protocol between relay and connector does not change).
    /// Returns the relay path, or null when the plugin folder has no relay.
    /// </summary>
    public static string? InstallRelay(string pluginFolder, string? target = null) =>
        InstallRelay(pluginFolder, target ?? RelayFolder, OperatingSystem.IsMacOS());

    internal static string? InstallRelay(string pluginFolder, string target, bool mac)
    {
        if (!File.Exists(Path.Combine(pluginFolder, Files(mac).First()))) return null;
        Directory.CreateDirectory(target);
        foreach (string f in Files(mac))
        {
            string from = Path.Combine(pluginFolder, f), to = Path.Combine(target, f);
            if (!File.Exists(from)) continue;
            if (File.Exists(to) && Same(from, to)) continue;
            try
            {
                File.Copy(from, to, overwrite: true);
            }
            catch (IOException)
            {
                // A client runs the relay right now; the copy it uses keeps working.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        if (!mac) return Path.Combine(target, RelayExe);
        string script = Path.Combine(target, RelayScript), text = RelayScriptText(DotNetOfThisProcess());
        if (!File.Exists(script) || File.ReadAllText(script) != text) File.WriteAllText(script, text, new UTF8Encoding(false));
        return script;
    }

    /// <summary>The apphost is a Windows program: macOS does without it.</summary>
    static IEnumerable<string> Files(bool mac) => mac ? RelayFiles.Skip(1) : RelayFiles;

    /// <summary>The dotnet launcher of the runtime this process uses, such as the one inside Rhino for Mac; null when it has none.</summary>
    internal static string? DotNetOfThisProcess()
    {
        // <root>/shared/Microsoft.NETCore.App/<version>/
        string runtime = Path.TrimEndingDirectorySeparator(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        string dotnet = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "dotnet"));
        return File.Exists(dotnet) ? dotnet : null;
    }

    /// <summary>The start script for macOS. The apps run it without Rhino, so it looks for a .NET each time: first the one
    /// that wrote the script, then those in other Rhino versions, then an installed one.</summary>
    internal static string RelayScriptText(string? dotnet) =>
        "#!/bin/sh\n" +
        "# Starts the DDU UR10 relay. Written by the DDU UR10 Grasshopper plugin; changes are overwritten.\n" +
        "here=$(cd \"$(dirname \"$0\")\" && pwd)\n" +
        "arch=$(uname -m)\n" +
        "rhino=Contents/Frameworks/RhCore.framework/Versions/Current/Resources/dotnet\n" +
        "for dotnet in " + (dotnet is null ? "" : "'" + dotnet.Replace("'", "'\\''", StringComparison.Ordinal) + "' ") +
        "/Applications/Rhino*.app/$rhino/$arch/dotnet \"$HOME\"/Applications/Rhino*.app/$rhino/$arch/dotnet " +
        "/usr/local/share/dotnet/dotnet \"$HOME/.dotnet/dotnet\"; do\n" +
        "  [ -x \"$dotnet\" ] && exec \"$dotnet\" exec --roll-forward LatestMajor \"$here/DDU.UR10.AgentRelay.dll\" \"$@\"\n" +
        "done\n" +
        "echo 'The DDU UR10 relay needs Rhino 8 or 9 in the Applications folder.' >&2\n" +
        "exit 1\n";

    /// <summary>The program and arguments that start the relay at this path.</summary>
    public static (string Command, string[] Arguments) RelayCommand(string relayPath) =>
        relayPath.EndsWith(".sh", StringComparison.Ordinal) ? ("/bin/sh", [relayPath]) : (relayPath, []);

    static bool Same(string a, string b)
    {
        var fa = new FileInfo(a);
        var fb = new FileInfo(b);
        if (fa.Length != fb.Length) return false;
        return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }

    // ------------------------------------------------------------------ Claude Desktop

    /// <summary>The .mcpb manifest (spec 0.3): a binary server, the relay, for the system it is made on.</summary>
    public static string McpbManifest(string version) => McpbManifest(version, OperatingSystem.IsMacOS());

    internal static string McpbManifest(string version, bool mac) => new JsonObject
    {
        ["manifest_version"] = "0.3",
        ["name"] = ServerName,
        ["display_name"] = "DDU UR10 (Rhino, Grasshopper, robot)",
        ["version"] = SemVer(version),
        ["description"] = "Rhino, Grasshopper and the DDU UR10 robot as tools, through the Agent Connector in Grasshopper.",
        ["long_description"] =
            "Connects Claude to the Agent Connector component of the DDU UR10 Grasshopper plugin on this computer " +
            "(127.0.0.1 only). What Claude may do is set in Grasshopper with the component's Access list: Read, " +
            "Edit, Robot (confirm) or Robot (direct). Needs Rhino 8 with the DDU-UR10 package.",
        ["author"] = new JsonObject { ["name"] = "DDU" },
        ["server"] = new JsonObject
        {
            ["type"] = "binary",
            ["entry_point"] = "server/" + (mac ? RelayScript : RelayExe),
            ["mcp_config"] = new JsonObject
            {
                ["command"] = mac ? "/bin/sh" : "${__dirname}/server/" + RelayExe,
                ["args"] = mac ? new JsonArray("${__dirname}/server/" + RelayScript) : new JsonArray(),
                ["env"] = new JsonObject(),
            },
        },
        ["tools_generated"] = true,
        ["keywords"] = new JsonArray("rhino", "grasshopper", "robot", "ur10"),
        ["compatibility"] = new JsonObject { ["platforms"] = new JsonArray(mac ? "darwin" : "win32") },
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Writes the Claude Desktop extension: manifest.json and server/ with the relay files.</summary>
    public static void BuildMcpb(string relayFolder, string version, string outPath) =>
        BuildMcpb(relayFolder, version, outPath, OperatingSystem.IsMacOS());

    internal static void BuildMcpb(string relayFolder, string version, string outPath, bool mac)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        string tmp = outPath + ".tmp";
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            Add("manifest.json", McpbManifest(version, mac));
            if (mac) Add("server/" + RelayScript, RelayScriptText(DotNetOfThisProcess()));
            foreach (string f in Files(mac))
            {
                string path = Path.Combine(relayFolder, f);
                if (!File.Exists(path)) throw new FileNotFoundException("The relay is missing next to the plugin: " + f, path);
                zip.CreateEntryFromFile(path, "server/" + f);
            }

            void Add(string name, string text)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(text);
            }
        }
        File.Move(tmp, outPath, overwrite: true);
    }

    static string SemVer(string v)
    {
        var parts = v.Split('+', '-')[0].Split('.').Where(p => p.Length > 0).Take(3).ToList();
        while (parts.Count < 3) parts.Add("0");
        return string.Join(".", parts);
    }

    // ------------------------------------------------------------------ Codex

    /// <summary>.codex/config.toml in the user's folder (Codex app, CLI and IDE extension).</summary>
    public static string CodexConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");

    /// <summary>The Codex section for the relay. Robot moves wait for the user's approval, hence the long tool timeout.</summary>
    public static string CodexSection(string relayPath)
    {
        var (command, arguments) = RelayCommand(relayPath);
        return $"[mcp_servers.{ServerName}]\n" +
            $"command = {TomlString(command)}\n" +
            (arguments.Length == 0 ? "" : $"args = [{string.Join(", ", arguments.Select(TomlString))}]\n") +
            "startup_timeout_sec = 20\n" +
            "tool_timeout_sec = 400\n";
    }

    /// <summary>The config text with our section added, or replaced if there is one. Everything else stays as it is.</summary>
    public static string CodexConfig(string? existing, string relayPath)
    {
        string section = CodexSection(relayPath);
        if (string.IsNullOrWhiteSpace(existing)) return section;
        string nl = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();
        string header = $"[mcp_servers.{ServerName}]";
        int start = lines.FindIndex(l => l.Trim() == header);
        var add = section.TrimEnd('\n').Split('\n');
        if (start < 0)
        {
            while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
            lines.Add("");
            lines.AddRange(add);
        }
        else
        {
            int end = start + 1;
            while (end < lines.Count && !lines[end].TrimStart().StartsWith('[')) end++;
            // Keep blank lines and comments that belong to the next table.
            while (end > start + 1 && (lines[end - 1].Trim().Length == 0 || lines[end - 1].TrimStart().StartsWith('#'))) end--;
            lines.RemoveRange(start, end - start);
            lines.InsertRange(start, add);
        }
        return string.Join(nl, lines).TrimEnd() + nl;
    }

    /// <summary>A TOML string: literal (no escapes) unless the text has a single quote.</summary>
    static string TomlString(string s) =>
        s.Contains('\'') ? "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : "'" + s + "'";

    // ------------------------------------------------------------------ Claude Code

    /// <summary>Arguments for the Claude Code CLI (user scope: every project).</summary>
    public static string[] ClaudeCodeAddArgs(string relayPath) =>
        ["mcp", "add", "--scope", "user", ServerName, "--", RelayCommand(relayPath).Command, .. RelayCommand(relayPath).Arguments];

    public static string[] ClaudeCodeRemoveArgs => ["mcp", "remove", "--scope", "user", ServerName];

    /// <summary>The command line for display, quoted for PowerShell and for the macOS Terminal.</summary>
    public static string ClaudeCodeCommand(string relayPath)
    {
        var (command, arguments) = RelayCommand(relayPath);
        return $"claude mcp add --scope user {ServerName} -- " +
            (arguments.Length == 0 ? $"\"{command}\"" : command + " " + string.Join(" ", arguments.Select(a => $"\"{a}\"")));
    }

    /// <summary>Where the Claude Code CLI may be. A program started from the Dock has a short PATH, so on macOS the usual
    /// folders are looked at too.</summary>
    internal static IEnumerable<string> ClaudeCliPlaces(string path, string home, bool mac)
    {
        if (mac)
            return new[] { home + "/.local/bin", "/opt/homebrew/bin", "/usr/local/bin" }
                .Concat(path.Split(':', StringSplitOptions.RemoveEmptyEntries)).Select(d => d.TrimEnd('/') + "/claude").Distinct();
        return path.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(d => new[] { Path.Combine(d.Trim(), "claude.exe"), Path.Combine(d.Trim(), "claude.cmd") })
            .Prepend(Path.Combine(home, ".local", "bin", "claude.exe"));
    }

    public static string? FindClaudeCli() => ClaudeCliPlaces(Environment.GetEnvironmentVariable("PATH") ?? "",
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsMacOS()).FirstOrDefault(File.Exists);
}
