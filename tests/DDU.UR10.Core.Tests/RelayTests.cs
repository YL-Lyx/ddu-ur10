using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DDU.UR10.Core.Agent;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>The stdio relay (DDU.UR10.AgentRelay) against a real MCP server, as Claude Desktop or Codex start it.</summary>
public static class RelayTests
{
    /// <summary>The relay of the same build configuration as this test run (PluginDir is baked in by the project file),
    /// or the folder in DDU_UR10_PLUGIN_DIR, e.g. an installed package, to test the shipped copy. On macOS installed into
    /// <paramref name="folder"/> first, with its start script. DDU_UR10_TEST_DOTNET: the .NET that the script has to use.</summary>
    static string RelayPath(string folder)
    {
        string? dir = Environment.GetEnvironmentVariable("DDU_UR10_PLUGIN_DIR");
        if (string.IsNullOrEmpty(dir))
            dir = typeof(RelayTests).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                .Cast<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "PluginDir")?.Value;
        Assert.True(!string.IsNullOrEmpty(dir), "plugin folder known");
        if (OperatingSystem.IsMacOS())
        {
            string script = AgentSetup.InstallRelay(dir!, Path.Combine(folder, "relay of Rhino"), mac: true)!;
            Assert.True(script is not null, "relay in " + dir);
            if (Environment.GetEnvironmentVariable("DDU_UR10_TEST_DOTNET") is { Length: > 0 } dotnet)
            {
                Assert.True(File.Exists(dotnet), dotnet);
                File.WriteAllText(script!, AgentSetup.RelayScriptText(dotnet));
            }
            return script!;
        }
        string exe = Path.Combine(dir!, "DDU.UR10.AgentRelay.exe");
        Assert.True(File.Exists(exe), "relay built: " + exe);
        return exe;
    }

    static McpServer Server(string token)
    {
        var s = new McpServer("ddu-ur10", "0.0.1", "relay test") { Token = token };
        s.Add(new McpTool
        {
            Name = "echo",
            Description = "Echoes.",
            Group = "read",
            Handler = (a, _) => Task.FromResult(McpToolResult.Text("echo " + a.GetProperty("text").GetString())),
        });
        s.Add(new McpTool
        {
            Name = "slow",
            Description = "Takes 1.5 s, like a robot move.",
            Group = "robot",
            Handler = async (_, ct) =>
            {
                await Task.Delay(1500, ct);
                return McpToolResult.Text("slow done");
            },
        });
        Assert.True(s.Start(18800, 18809), "server: " + s.Error);
        return s;
    }

    sealed class Relay : IDisposable
    {
        readonly Process p;
        readonly BlockingQueue lines = new();

        public Relay(string connectorFile)
        {
            var (command, arguments) = AgentSetup.RelayCommand(RelayPath(Path.GetDirectoryName(connectorFile)!));
            var psi = new ProcessStartInfo(command, arguments)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardInputEncoding = new UTF8Encoding(false),
            };
            psi.Environment["DDU_UR10_AGENT_FILE"] = connectorFile;
            p = Process.Start(psi)!;
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) lines.Add(e.Data); };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
        }

        public void Send(string json)
        {
            p.StandardInput.WriteLine(json);
            p.StandardInput.Flush();
        }

        public JsonNode Next(double seconds = 5) =>
            JsonNode.Parse(lines.Take(TimeSpan.FromSeconds(seconds)) ?? throw new AssertionException("no answer from the relay"))!;

        public bool Quiet(double seconds) => lines.Take(TimeSpan.FromSeconds(seconds)) is null;

        public int Close()
        {
            p.StandardInput.Close();
            Assert.True(p.WaitForExit(5000), "relay exits when stdin closes");
            return p.ExitCode;
        }

        public void Dispose()
        {
            if (!p.HasExited) p.Kill();
            p.Dispose();
        }
    }

    sealed class BlockingQueue
    {
        readonly System.Collections.Concurrent.BlockingCollection<string> q = new();
        public void Add(string s) => q.Add(s);
        public string? Take(TimeSpan t) => q.TryTake(out var s, t) ? s : null;
    }

    [Test]
    public static void RelayPassesMessagesAndSurvivesRhinoRestarts()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ddu-relay-test-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "connector.json");
        var server = Server("token-1");
        try
        {
            AgentConnectorFile.Write(server.Port, "token-1", file);
            using var relay = new Relay(file);

            relay.Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"claude-ai","version":"0.1"}}}""");
            var init = relay.Next();
            Assert.Equal("ddu-ur10", (string?)init["result"]!["serverInfo"]!["name"]);
            Assert.True((bool)init["result"]!["capabilities"]!["tools"]!["listChanged"]!, "relay offers listChanged");
            relay.Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            relay.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            var list = relay.Next();
            Assert.Equal("echo,slow", string.Join(",", list["result"]!["tools"]!.AsArray().Select(t => (string?)t!["name"])));
            Assert.Equal("claude-ai 0.1", server.Clients.Single(), "the client's name reaches Rhino");

            // A long call does not block a short one (robot_stop must pass while robot_move waits).
            relay.Send("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"slow","arguments":{}}}""");
            relay.Send("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"echo","arguments":{"text":"ä ü 中"}}}""");
            var first = relay.Next();
            Assert.Equal(4, (int)first["id"]!, "the short call answers first");
            Assert.Equal("echo ä ü 中", (string?)first["result"]!["content"]![0]!["text"], "UTF-8 both ways");
            Assert.Equal(3, (int)relay.Next(5)["id"]!);

            // Rhino closes: tools answer that the connector is off; the client stays connected.
            server.Dispose();
            relay.Send("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"echo","arguments":{"text":"x"}}}""");
            var off = relay.Next();
            Assert.True((bool)off["result"]!["isError"]!, "tool error while off");
            Assert.True(((string?)off["result"]!["content"]![0]!["text"])!.Contains("not running"), "says it is not running");
            relay.Send("""{"jsonrpc":"2.0","id":6,"method":"tools/list"}""");
            Assert.Equal("connector_status", (string?)relay.Next()["result"]!["tools"]![0]!["name"]);
            relay.Send("""{"jsonrpc":"2.0","id":7,"method":"ping"}""");
            Assert.Equal(7, (int)relay.Next()["id"]!, "ping still answers");

            // Rhino starts again with a new token: the relay finds it and asks the client to reload the tools.
            server = Server("token-2");
            AgentConnectorFile.Write(server.Port, "token-2", file);
            var note = relay.Next(8);
            Assert.Equal("notifications/tools/list_changed", (string?)note["method"]);
            relay.Send("""{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"echo","arguments":{"text":"back"}}}""");
            Assert.Equal("echo back", (string?)relay.Next()["result"]!["content"]![0]!["text"]);
            Assert.Equal("claude-ai 0.1", server.Clients.Single(), "the relay replayed the client's initialize");

            relay.Send("{broken");
            Assert.Equal(-32700, (int)relay.Next()["error"]!["code"]!);
            Assert.True(relay.Quiet(0.3), "nothing else on stdout");
            Assert.Equal(0, relay.Close());
        }
        finally
        {
            server.Dispose();
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public static void RelayStartsWhileRhinoIsClosed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ddu-relay-test-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "connector.json");
        try
        {
            using var relay = new Relay(file);
            relay.Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"codex","version":"1"}}}""");
            var init = relay.Next();
            Assert.Equal("2025-03-26", (string?)init["result"]!["protocolVersion"]);
            Assert.True(((string?)init["result"]!["instructions"])!.Contains("not running"), "explains");
            relay.Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            relay.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            Assert.Equal("connector_status", (string?)relay.Next()["result"]!["tools"]![0]!["name"]);
            relay.Send("""{"jsonrpc":"2.0","id":3,"method":"resources/list"}""");
            Assert.Equal(-32000, (int)relay.Next()["error"]!["code"]!);
            Assert.Equal(0, relay.Close());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
