using System.IO.Compression;
using System.Text.Json;
using DDU.UR10.Core.Agent;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>One-step client setup: the stable relay copy, the Claude Desktop extension and the Codex config.</summary>
public static class AgentSetupTests
{
    static string TempDir()
    {
        string d = Path.Combine(Path.GetTempPath(), "ddu-agent-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    static string FakePlugin(string root, string content = "relay v1")
    {
        string plugin = Path.Combine(root, "plugin");
        Directory.CreateDirectory(plugin);
        foreach (string f in AgentSetup.RelayFiles) File.WriteAllText(Path.Combine(plugin, f), content + " " + f);
        return plugin;
    }

    [Test]
    public static void RelayCopyIsStableAcrossPluginUpdates()
    {
        string root = TempDir();
        try
        {
            string target = Path.Combine(root, "stable");
            string exe = AgentSetup.InstallRelay(FakePlugin(root), target, mac: false)!;
            Assert.Equal(Path.Combine(target, AgentSetup.RelayExe), exe);
            Assert.True(AgentSetup.RelayFiles.All(f => File.Exists(Path.Combine(target, f))), "all relay files copied");

            // Plugin update: same stable path, new content.
            AgentSetup.InstallRelay(FakePlugin(root, "relay v2"), target, mac: false);
            Assert.Equal("relay v2 " + AgentSetup.RelayExe, File.ReadAllText(exe), "updated in place");

            // A client runs the relay: the copy is in use; installing again must not fail.
            using (new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Equal(exe, AgentSetup.InstallRelay(FakePlugin(root, "relay v3"), target, mac: false), "in use: kept, no exception");
            Assert.True(AgentSetup.InstallRelay(Path.Combine(root, "nothing"), target, mac: false) is null, "no relay in the plugin folder");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public static void ClaudeDesktopExtension()
    {
        string root = TempDir();
        try
        {
            string plugin = FakePlugin(root);
            string mcpb = Path.Combine(root, "out", "ddu-ur10.mcpb");
            AgentSetup.BuildMcpb(plugin, "0.1.0+8caa780", mcpb, mac: false);
            using var zip = ZipFile.OpenRead(mcpb);
            var names = zip.Entries.Select(e => e.FullName).OrderBy(n => n).ToArray();
            Assert.Equal("manifest.json," + string.Join(",", AgentSetup.RelayFiles.Select(f => "server/" + f).OrderBy(n => n)),
                string.Join(",", names));
            using var m = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
            var r = m.RootElement;
            Assert.Equal("0.3", r.GetProperty("manifest_version").GetString());
            Assert.Equal("ddu-ur10", r.GetProperty("name").GetString());
            Assert.Equal("0.1.0", r.GetProperty("version").GetString(), "semver without build metadata");
            Assert.Equal("DDU", r.GetProperty("author").GetProperty("name").GetString());
            var server = r.GetProperty("server");
            Assert.Equal("binary", server.GetProperty("type").GetString());
            Assert.Equal("server/DDU.UR10.AgentRelay.exe", server.GetProperty("entry_point").GetString());
            Assert.Equal("${__dirname}/server/DDU.UR10.AgentRelay.exe", server.GetProperty("mcp_config").GetProperty("command").GetString());
            Assert.Equal("win32", r.GetProperty("compatibility").GetProperty("platforms")[0].GetString());
            Assert.Throws<FileNotFoundException>(() => AgentSetup.BuildMcpb(Path.Combine(root, "nothing"), "1", mcpb), "no relay: clear error");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public static void MacStartsTheRelayWithAScript()
    {
        string root = TempDir();
        try
        {
            // Without the Windows program: a Mac package does not have it.
            string plugin = FakePlugin(root), target = Path.Combine(root, "my relay"), mcpb = Path.Combine(root, "ddu-ur10.mcpb");
            File.Delete(Path.Combine(plugin, AgentSetup.RelayExe));
            string script = AgentSetup.InstallRelay(plugin, target, mac: true)!;
            Assert.Equal(Path.Combine(target, "relay.sh"), script);
            Assert.Equal("DDU.UR10.AgentRelay.deps.json,DDU.UR10.AgentRelay.dll,DDU.UR10.AgentRelay.runtimeconfig.json,relay.sh",
                string.Join(",", Directory.GetFiles(target).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal)));
            string text = File.ReadAllText(script);
            Assert.True(text.StartsWith("#!/bin/sh\n", StringComparison.Ordinal) && !text.Contains('\r'), "a shell script with Unix line ends");
            Assert.True(AgentSetup.RelayScriptText("/a/it's/dotnet").Contains("in '/a/it'\\''s/dotnet' /Applications/"), "quoted");

            AgentSetup.BuildMcpb(plugin, "0.3.0", mcpb, mac: true);
            using var zip = ZipFile.OpenRead(mcpb);
            Assert.Equal("manifest.json,server/DDU.UR10.AgentRelay.deps.json,server/DDU.UR10.AgentRelay.dll,server/DDU.UR10.AgentRelay.runtimeconfig.json,server/relay.sh",
                string.Join(",", zip.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)));
            using var m = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
            var server = m.RootElement.GetProperty("server");
            Assert.Equal("server/relay.sh", server.GetProperty("entry_point").GetString());
            Assert.Equal("/bin/sh", server.GetProperty("mcp_config").GetProperty("command").GetString());
            Assert.Equal("${__dirname}/server/relay.sh", server.GetProperty("mcp_config").GetProperty("args")[0].GetString());
            Assert.Equal("darwin", m.RootElement.GetProperty("compatibility").GetProperty("platforms")[0].GetString());
        }
        finally
        {
            Directory.Delete(root, true);
        }

        const string relay = "/Users/me/Library/Application Support/DDU_UR10/agent/relay/relay.sh";
        Assert.Equal("[mcp_servers.ddu-ur10]\ncommand = '/bin/sh'\nargs = ['" + relay + "']\nstartup_timeout_sec = 20\ntool_timeout_sec = 400\n",
            AgentSetup.CodexConfig(null, relay));
        Assert.Equal("claude mcp add --scope user ddu-ur10 -- /bin/sh \"" + relay + "\"", AgentSetup.ClaudeCodeCommand(relay));
        Assert.Equal("mcp|add|--scope|user|ddu-ur10|--|/bin/sh|" + relay, string.Join("|", AgentSetup.ClaudeCodeAddArgs(relay)));
        Assert.Equal("/Users/me/.local/bin/claude|/opt/homebrew/bin/claude|/usr/local/bin/claude|/usr/bin/claude",
            string.Join("|", AgentSetup.ClaudeCliPlaces("/usr/bin:/usr/local/bin/", "/Users/me", mac: true)));
    }

    [Test]
    public static void CodexConfigAddsOrReplacesOnlyOurSection()
    {
        string relay = @"C:\Users\me\AppData\Local\DDU_UR10\agent\relay\DDU.UR10.AgentRelay.exe";
        string fresh = AgentSetup.CodexConfig(null, relay);
        Assert.Equal("[mcp_servers.ddu-ur10]\ncommand = 'C:\\Users\\me\\AppData\\Local\\DDU_UR10\\agent\\relay\\DDU.UR10.AgentRelay.exe'\n" +
                     "startup_timeout_sec = 20\ntool_timeout_sec = 400\n", fresh);

        string other = "model = \"gpt-5\"\r\n\r\n[mcp_servers.other]\r\ncommand = \"x\"\r\n";
        string added = AgentSetup.CodexConfig(other, relay);
        Assert.True(added.StartsWith(other.TrimEnd() + "\r\n\r\n[mcp_servers.ddu-ur10]\r\n", StringComparison.Ordinal), "appended, CRLF kept: " + added);

        string old = "model = \"gpt-5\"\n\n[mcp_servers.ddu-ur10]\ncommand = 'C:\\old\\DDU.UR10.AgentRelay.exe'\n\n# next\n[mcp_servers.other]\ncommand = \"x\"\n";
        string replaced = AgentSetup.CodexConfig(old, relay);
        Assert.Equal("model = \"gpt-5\"\n\n" + fresh.TrimEnd('\n') + "\n\n# next\n[mcp_servers.other]\ncommand = \"x\"\n", replaced);
        Assert.Equal(replaced, AgentSetup.CodexConfig(replaced, relay), "running it twice changes nothing");

        string quoted = AgentSetup.CodexSection(@"C:\Users\o'neil\relay.exe");
        Assert.True(quoted.Contains("command = \"C:\\\\Users\\\\o'neil\\\\relay.exe\""), "basic string when the path has a quote: " + quoted);
        Assert.Equal("claude mcp add --scope user ddu-ur10 -- \"C:\\a b\\r.exe\"", AgentSetup.ClaudeCodeCommand(@"C:\a b\r.exe"));
    }
}
