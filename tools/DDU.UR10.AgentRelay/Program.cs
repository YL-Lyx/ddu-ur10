using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DDU.UR10.AgentRelay;

/// <summary>
/// Relays MCP between a desktop agent (newline-delimited JSON-RPC on stdin and stdout) and the Agent Connector in
/// Rhino (Streamable HTTP on 127.0.0.1). It reads the port and token from connector.json for every request, so it
/// keeps working when Rhino restarts or the token is renewed. When Rhino is not running it stays connected, answers
/// that the connector is off, and tells the client to reload its tools once the connector is on.
/// Nothing but JSON-RPC goes to stdout; notes go to stderr (the client's MCP log).
/// </summary>
internal static class Program
{
    const string NotRunning =
        "The DDU UR10 Agent Connector is not running. Ask the user to open Rhino 8 and Grasshopper and set Enable on the " +
        "Agent Connector component (DDU UR10 tab > Agent) to true.";

    static readonly string[] Protocols = ["2025-06-18", "2025-03-26", "2024-11-05"];
    static readonly object WriteGate = new();
    static readonly object StateGate = new();
    static readonly Stream Stdout = Console.OpenStandardOutput();
    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
    })
    {
        Timeout = TimeSpan.FromMinutes(10),   // robot moves wait for the user's approval and for the move itself
    };

    static JsonNode? initParams;        // the client's initialize params, replayed after Rhino restarts
    static string session = "";
    static string connectedTo = "";     // pid:port of the Rhino the session belongs to
    static bool clientInitialized;
    static bool listedOffline;          // the client holds the offline tool list; refresh it when Rhino comes up

    static int Main(string[] args)
    {
        if (args.Contains("--version"))
        {
            Console.WriteLine("DDU.UR10.AgentRelay " + typeof(Program).Assembly.GetName().Version);
            return 0;
        }
        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var stop = new CancellationTokenSource();
        _ = Task.Run(() => Watch(stop.Token));
        var pending = new List<Task>();
        while (stdin.ReadLine() is { } line)
        {
            if (line.Trim().Length == 0) continue;
            JsonNode? msg;
            try
            {
                msg = JsonNode.Parse(line);
            }
            catch (JsonException)
            {
                Write(Fail(null, -32700, "Parse error"));
                continue;
            }
            // initialize runs alone; everything after it in parallel (robot_stop must pass while a move runs).
            var t = Task.Run(() => HandleLine(msg));
            if (msg is JsonObject o && Method(o) == "initialize") t.Wait();
            pending.RemoveAll(p => p.IsCompleted);
            pending.Add(t);
        }
        stop.Cancel();
        Task.WaitAll(pending.ToArray(), TimeSpan.FromSeconds(2));
        return 0;
    }

    static string? Method(JsonObject o) => o["method"] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    static async Task HandleLine(JsonNode? msg)
    {
        try
        {
            if (msg is JsonArray batch)
            {
                var answers = new JsonArray();
                foreach (var item in batch)
                    if (await HandleOne(item as JsonObject) is { } a) answers.Add(a);
                if (answers.Count > 0) Write(answers);
                return;
            }
            if (await HandleOne(msg as JsonObject) is { } answer) Write(answer);
        }
        catch (Exception e)
        {
            Log("relay error: " + e.Message);
            if (msg is JsonObject o && o["id"] is { } id) Write(Fail(id.DeepClone(), -32603, "Relay error: " + e.Message));
        }
    }

    static async Task<JsonNode?> HandleOne(JsonObject? m)
    {
        if (m is null) return Fail(null, -32600, "Invalid request");
        string? method = Method(m);
        var id = m["id"]?.DeepClone();
        bool notification = m["id"] is null;

        if (method == "initialize")
        {
            lock (StateGate) initParams = m["params"]?.DeepClone();
            var (ok, reply) = await Forward(m, reinit: false);
            if (ok && reply is JsonObject r && r["result"] is JsonObject res)
            {
                // The relay may announce new tools later (when Rhino starts), so it offers listChanged.
                res["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } };
                return r;
            }
            if (ok) return reply;
            string asked = m["params"]?["protocolVersion"]?.GetValue<string>() ?? Protocols[0];
            return Result(id, new JsonObject
            {
                ["protocolVersion"] = Protocols.Contains(asked) ? asked : Protocols[0],
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
                ["serverInfo"] = new JsonObject { ["name"] = "ddu-ur10", ["version"] = "relay" },
                ["instructions"] = NotRunning + " Its tools appear once it is on.",
            });
        }
        if (method == "notifications/initialized")
        {
            lock (StateGate) clientInitialized = true;
            await Forward(m, reinit: true);
            return null;
        }

        var (sent, answer) = await Forward(m, reinit: true);
        if (sent) return answer;
        if (notification) return null;
        return method switch
        {
            "tools/list" => OfflineList(id),
            "tools/call" => Result(id, new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = NotRunning }),
                ["isError"] = true,
            }),
            "ping" => Result(id, new JsonObject()),
            _ => Fail(id, -32000, NotRunning),
        };
    }

    static JsonObject OfflineList(JsonNode? id)
    {
        lock (StateGate) listedOffline = true;
        return Result(id, new JsonObject
        {
            ["tools"] = new JsonArray(new JsonObject
            {
                ["name"] = "connector_status",
                ["description"] = "The DDU UR10 Agent Connector in Rhino is off. Call this to check; the real tools (Rhino, " +
                                  "Grasshopper, robot) appear once the user enables it.",
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            }),
        });
    }

    // ------------------------------------------------------------------ HTTP

    sealed record Connector(int Port, string Token, int Pid, string Started)
    {
        public string Key => $"{Pid}:{Port}:{Started}";
    }

    /// <summary>Same file and fields as DDU.UR10.Core.Agent.AgentConnectorFile.</summary>
    static Connector? ReadConnector()
    {
        string path = Environment.GetEnvironmentVariable("DDU_UR10_AGENT_FILE") is { Length: > 0 } test ? test
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "agent", "connector.json");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            return new Connector(r.GetProperty("Port").GetInt32(), r.GetProperty("Token").GetString() ?? "", r.GetProperty("Pid").GetInt32(),
                r.TryGetProperty("StartedUtc", out var t) ? t.GetString() ?? "" : "");
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Sends one message to the connector. (false, null) when it cannot be reached. With reinit, a session that
    /// belongs to an earlier Rhino is replaced first by replaying the client's initialize.
    /// </summary>
    static async Task<(bool Sent, JsonNode? Answer)> Forward(JsonObject m, bool reinit)
    {
        var c = ReadConnector();
        if (c is null) return (false, null);
        if (reinit && !await EnsureSession(c)) return (false, null);
        var r = await Post(c, m.ToJsonString(), Session());
        if (r is null) return (false, null);
        var (status, body, newSession) = r.Value;
        if (newSession is not null && Method(m) == "initialize")
            lock (StateGate)
            {
                session = newSession;
                connectedTo = c.Key;
                listedOffline = false;
            }
        var id = m["id"]?.DeepClone();
        switch (status)
        {
            case HttpStatusCode.Accepted:
                return (true, null);
            case HttpStatusCode.OK:
                try
                {
                    return (true, JsonNode.Parse(body));
                }
                catch (JsonException)
                {
                    return (true, m["id"] is null ? null : Fail(id, -32603, "The connector sent no JSON."));
                }
            case HttpStatusCode.Unauthorized:
                return (true, m["id"] is null ? null : Fail(id, -32001,
                    "The Agent Connector refused the token. Ask the user to switch the Agent Connector off and on."));
            default:
                return (true, m["id"] is null ? null : Fail(id, -32603, $"The Agent Connector answered {(int)status}: {Short(body)}"));
        }
    }

    static string Session()
    {
        lock (StateGate) return session;
    }

    static async Task<bool> EnsureSession(Connector c)
    {
        JsonNode? init;
        bool initialized;
        lock (StateGate)
        {
            if (connectedTo == c.Key || initParams is null) return true;
            init = initParams.DeepClone();
            initialized = clientInitialized;
        }
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "relay-init", ["method"] = "initialize", ["params"] = init };
        var r = await Post(c, msg.ToJsonString(), "");
        if (r is not { Status: HttpStatusCode.OK, NewSession: { } s }) return r is not null;
        bool announce;
        lock (StateGate)
        {
            session = s;
            connectedTo = c.Key;
            announce = listedOffline;
            listedOffline = false;
        }
        if (initialized) await Post(c, """{"jsonrpc":"2.0","method":"notifications/initialized"}""", s);
        Log($"connected to the Agent Connector on port {c.Port} (Rhino pid {c.Pid})");
        if (announce) Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/tools/list_changed" });
        return true;
    }

    static async Task<(HttpStatusCode Status, string Body, string? NewSession)?> Post(Connector c, string json, string sessionId)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{c.Port}/mcp")
        {
            Content = new StringContent(json, new UTF8Encoding(false), "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.Token);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        if (sessionId.Length > 0) req.Headers.Add("Mcp-Session-Id", sessionId);
        try
        {
            using var res = await Http.SendAsync(req);
            string body = await res.Content.ReadAsStringAsync();
            string? sid = res.Headers.TryGetValues("Mcp-Session-Id", out var v) ? v.FirstOrDefault() : null;
            return (res.StatusCode, body, sid);
        }
        catch (HttpRequestException)
        {
            return null;    // nothing listens: Rhino or the connector is off
        }
        catch (TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>While the client holds the offline list, look for the connector every 3 s.</summary>
    static async Task Watch(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(3000, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            bool waiting;
            lock (StateGate) waiting = listedOffline && initParams is not null;
            if (!waiting || ReadConnector() is not { } c) continue;
            lock (StateGate) connectedTo = "";      // force a fresh session
            await EnsureSession(c);
        }
    }

    // ------------------------------------------------------------------ JSON-RPC

    static JsonObject Result(JsonNode? id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    static JsonObject Fail(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    static void Write(JsonNode node)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(node.ToJsonString() + "\n");
        lock (WriteGate)
        {
            Stdout.Write(bytes);
            Stdout.Flush();
        }
    }

    static void Log(string text)
    {
        try
        {
            Console.Error.WriteLine("[ddu-ur10 relay] " + text);
        }
        catch (Exception)
        {
        }
    }

    static string Short(string s) => s.Length > 300 ? s[..300] + "…" : s;
}
