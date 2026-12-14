using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DDU.UR10.Core.Agent;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>The Agent Connector's MCP server over real loopback sockets.</summary>
public static class McpServerTests
{
    static McpServer Server(out HttpClient http, Func<string, string?>? blocked = null)
    {
        var s = new McpServer("ddu-ur10-test", "0.0.1", "test server") { Token = "secret-token", GroupBlocked = blocked };
        s.Add(new McpTool
        {
            Name = "echo",
            Description = "Echoes its text.",
            Group = "read",
            ReadOnly = true,
            InputSchema = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
            Handler = (a, _) => Task.FromResult(McpToolResult.Json(new { echo = a.GetProperty("text").GetString() })),
        });
        s.Add(new McpTool
        {
            Name = "move",
            Description = "Pretends to move.",
            Group = "robot",
            Handler = (_, _) => Task.FromResult(McpToolResult.Text("moved")),
        });
        s.Add(new McpTool
        {
            Name = "boom",
            Description = "Throws.",
            Group = "read",
            Handler = (_, _) => throw new InvalidOperationException("kaputt"),
        });
        Assert.True(s.Start(18792, 18799), "started: " + s.Error);
        http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{s.Port}/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "secret-token");
        return s;
    }

    static HttpResponseMessage Post(HttpClient http, string json, Action<HttpRequestMessage>? edit = null)
    {
        var m = new HttpRequestMessage(HttpMethod.Post, "mcp") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        m.Headers.Accept.ParseAdd("application/json, text/event-stream");
        edit?.Invoke(m);
        return http.Send(m);
    }

    static JsonElement Body(HttpResponseMessage r) => JsonDocument.Parse(r.Content.ReadAsStringAsync().Result).RootElement;

    [Test]
    public static void InitializeListAndCall()
    {
        using var s = Server(out var http);
        using var _ = http;
        var init = Post(http, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"claude-test","version":"1.0"}}}""");
        Assert.Equal(HttpStatusCode.OK, init.StatusCode);
        var b = Body(init);
        Assert.Equal("2025-06-18", b.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal("ddu-ur10-test", b.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        string session = init.Headers.GetValues("Mcp-Session-Id").Single();
        Assert.True(session.Length == 32, "session id");

        var note = Post(http, """{"jsonrpc":"2.0","method":"notifications/initialized"}""", m => m.Headers.Add("Mcp-Session-Id", session));
        Assert.Equal(HttpStatusCode.Accepted, note.StatusCode, "notification: 202");
        Assert.Equal("claude-test 1.0", s.Clients.Single());

        var list = Body(Post(http, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""));
        var names = list.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
        Assert.Equal("echo,move,boom", string.Join(",", names));
        var echo = list.GetProperty("result").GetProperty("tools")[0];
        Assert.Equal("object", echo.GetProperty("inputSchema").GetProperty("type").GetString());
        Assert.True(echo.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), "read-only hint");

        McpCall? seen = null;
        s.Called += c => seen = c;
        var call = Body(Post(http, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"echo","arguments":{"text":"hallo"}}}""",
            m => m.Headers.Add("Mcp-Session-Id", session)));
        var res = call.GetProperty("result");
        Assert.False(res.GetProperty("isError").GetBoolean(), "no error");
        Assert.True(res.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("\"echo\": \"hallo\""), "echoed");
        Assert.Equal("echo", seen?.Tool);
        Assert.Equal("claude-test 1.0", seen?.Client);

        var boom = Body(Post(http, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"boom","arguments":{}}}""")).GetProperty("result");
        Assert.True(boom.GetProperty("isError").GetBoolean(), "a throwing tool is a tool error, not a crash");
        Assert.Equal("boom failed: kaputt", boom.GetProperty("content")[0].GetProperty("text").GetString());

        var unknown = Body(Post(http, """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"nope"}}"""));
        Assert.Equal(-32602, unknown.GetProperty("error").GetProperty("code").GetInt32());
        var method = Body(Post(http, """{"jsonrpc":"2.0","id":6,"method":"resources/list"}"""));
        Assert.Equal(-32601, method.GetProperty("error").GetProperty("code").GetInt32());
        var ping = Body(Post(http, """{"jsonrpc":"2.0","id":"p","method":"ping"}"""));
        Assert.Equal("p", ping.GetProperty("id").GetString());
    }

    [Test]
    public static void GroupSwitchedOffIsAToolError()
    {
        using var s = Server(out var http, g => g == "robot" ? "Robot tools are Off in the Agent Connector." : null);
        using var _ = http;
        var r = Body(Post(http, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"move","arguments":{}}}""")).GetProperty("result");
        Assert.True(r.GetProperty("isError").GetBoolean(), "refused");
        Assert.Equal("Robot tools are Off in the Agent Connector.", r.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Test]
    public static void GuardsRefuseStrangers()
    {
        using var s = Server(out var http);
        using var _ = http;
        string init = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
        using (var bare = new HttpClient { BaseAddress = http.BaseAddress })
            Assert.Equal(HttpStatusCode.Unauthorized, Post(bare, init).StatusCode, "no token");
        Assert.Equal(HttpStatusCode.Unauthorized,
            Post(http, init, m => m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret-tokeN")).StatusCode, "wrong token");
        Assert.Equal(HttpStatusCode.Forbidden, Post(http, init, m => m.Headers.Host = "evil.example:" + s.Port).StatusCode, "DNS rebinding");
        Assert.Equal(HttpStatusCode.Forbidden, Post(http, init, m => m.Headers.Add("Origin", "https://evil.example")).StatusCode, "web page");
        Assert.Equal(HttpStatusCode.Forbidden, Post(http, init, m => m.Headers.Add("Sec-Fetch-Site", "cross-site")).StatusCode, "cross-site");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, http.GetAsync("mcp").Result.StatusCode, "GET: no SSE stream");
        Assert.Equal(HttpStatusCode.NotFound, http.PostAsync("other", new StringContent("{}")).Result.StatusCode, "other path");
        Assert.Equal(HttpStatusCode.OK, Post(http, init, m => m.Headers.Host = "localhost:" + s.Port).StatusCode, "localhost host is fine");
    }

    [Test]
    public static void ChunkedBodiesBatchesAndKeepAlive()
    {
        using var s = Server(out var http);
        using var _ = http;
        var chunked = new HttpRequestMessage(HttpMethod.Post, "mcp")
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":7,"method":"ping"}"""))),
        };
        chunked.Headers.TransferEncodingChunked = true;
        Assert.Equal(7, Body(http.Send(chunked)).GetProperty("id").GetInt32(), "chunked request");
        var batch = Body(Post(http, """[{"jsonrpc":"2.0","id":1,"method":"ping"},{"jsonrpc":"2.0","method":"notifications/initialized"},{"jsonrpc":"2.0","id":2,"method":"ping"}]"""));
        Assert.Equal(2, batch.GetArrayLength(), "batch: two answers");
        for (int i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.OK, Post(http, """{"jsonrpc":"2.0","id":1,"method":"ping"}""").StatusCode, "keep-alive " + i);
        Assert.Equal(-32700, Body(Post(http, "{nope")).GetProperty("error").GetProperty("code").GetInt32(), "parse error");
    }

    [Test]
    public static void ConnectorFileKeepsTheToken()
    {
        string path = Path.Combine(Path.GetTempPath(), "ddu-agent-test-" + Guid.NewGuid().ToString("N"), "connector.json");
        try
        {
            string t1 = AgentConnectorFile.Token(path: path);
            AgentConnectorFile.Write(8793, t1, path);
            Assert.Equal(t1, AgentConnectorFile.Token(path: path), "kept");
            Assert.Equal(8793, AgentConnectorFile.Read(path)!.Port);
            Assert.True(AgentConnectorFile.Token(renew: true, path: path) != t1, "renewed");
            Assert.True(t1.Length >= 43 && !t1.Contains('+') && !t1.Contains('/'), "URL-safe, 256 bit");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }
}
