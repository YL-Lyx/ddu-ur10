using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DDU.UR10.Core.Agent;

/// <summary>One piece of a tool result: text, or an image (base64).</summary>
public sealed record McpContent(string Type, string? Text = null, string? Data = null, string? MimeType = null)
{
    public static McpContent FromText(string text) => new("text", Text: text);
    public static McpContent FromImage(byte[] png, string mime = "image/png") => new("image", Data: Convert.ToBase64String(png), MimeType: mime);
}

/// <summary>What a tool returns. <see cref="IsError"/>: the agent sees the message and can react (not a protocol error).</summary>
public sealed record McpToolResult(IReadOnlyList<McpContent> Content, bool IsError = false)
{
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static McpToolResult Text(string text) => new([McpContent.FromText(text)]);
    public static McpToolResult Error(string message) => new([McpContent.FromText(message)], IsError: true);
    public static McpToolResult Json(object? value, bool isError = false) =>
        new([McpContent.FromText(value as string ?? JsonSerializer.Serialize(value, Pretty))], isError);
}

/// <summary>A tool: name, description, JSON schema of its arguments, the permission group, and the handler.</summary>
public sealed class McpTool
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    /// <summary>"read", "edit" or "robot": the user switches the groups in the Agent Connector.</summary>
    public required string Group { get; init; }
    /// <summary>JSON schema of the arguments (an object schema).</summary>
    public string InputSchema { get; init; } = """{"type":"object","properties":{}}""";
    public bool ReadOnly { get; init; }
    public bool Destructive { get; init; }
    public required Func<JsonElement, CancellationToken, Task<McpToolResult>> Handler { get; init; }
}

/// <summary>One tool call, for the component's log.</summary>
public sealed record McpCall(DateTime Utc, string Client, string Tool, string Arguments, bool IsError, string Summary, double Milliseconds);

/// <summary>
/// A small MCP server (protocol 2025-06-18, Streamable HTTP, single JSON responses) on the loopback interface only.
/// Every request needs the bearer token; requests from web pages are refused. No third-party code.
/// </summary>
public sealed class McpServer : IDisposable
{
    public const string LatestProtocol = "2025-06-18";
    static readonly string[] Protocols = [LatestProtocol, "2025-03-26", "2024-11-05"];
    const int MaxBody = 8 * 1024 * 1024;

    readonly string name, version, instructions;
    readonly List<McpTool> tools = [];
    readonly object gate = new();
    readonly ConcurrentDictionary<string, (string Client, DateTime Seen)> sessions = new();
    readonly List<TcpListener> listeners = [];
    CancellationTokenSource? stop;

    public McpServer(string name, string version, string instructions)
    {
        this.name = name;
        this.version = version;
        this.instructions = instructions;
    }

    /// <summary>The bearer token every request must carry.</summary>
    public string Token { get; set; } = "";
    public int Port { get; private set; }
    public bool Running => stop is not null;
    public string? Error { get; private set; }
    public string Endpoint => $"http://127.0.0.1:{Port}/mcp";

    /// <summary>Why a group is switched off now (null = on). Asked on every call.</summary>
    public Func<string, string?>? GroupBlocked { get; set; }

    /// <summary>A tool call finished (thread pool).</summary>
    public event Action<McpCall>? Called;

    public void Add(McpTool tool)
    {
        lock (gate)
        {
            if (tools.Any(t => t.Name == tool.Name)) throw new ArgumentException("Duplicate tool " + tool.Name);
            tools.Add(tool);
        }
    }

    public IReadOnlyList<McpTool> Tools
    {
        get { lock (gate) return tools.ToArray(); }
    }

    /// <summary>Clients seen in the last 5 minutes (name and version from initialize).</summary>
    public IReadOnlyList<string> Clients =>
        sessions.Values.Where(s => DateTime.UtcNow - s.Seen < TimeSpan.FromMinutes(5)).Select(s => s.Client).Distinct().ToArray();

    // ------------------------------------------------------------------ sockets

    /// <summary>Listens on 127.0.0.1 (and ::1) on the first free port in the range. False: see <see cref="Error"/>.</summary>
    public bool Start(int firstPort, int lastPort)
    {
        lock (gate)
        {
            if (stop is not null) return true;
            for (int port = firstPort; port <= lastPort; port++)
            {
                var v4 = new TcpListener(IPAddress.Loopback, port);
                v4.Server.ExclusiveAddressUse = true;
                try { v4.Start(32); }
                catch (SocketException) { continue; }
                listeners.Add(v4);
                try
                {
                    var v6 = new TcpListener(IPAddress.IPv6Loopback, port);
                    v6.Server.ExclusiveAddressUse = true;
                    v6.Start(32);
                    listeners.Add(v6);
                }
                catch (SocketException) { }
                Port = port;
                Error = null;
                stop = new CancellationTokenSource();
                foreach (var l in listeners) _ = Task.Run(() => AcceptAsync(l, stop.Token));
                return true;
            }
            Error = $"ports {firstPort}-{lastPort} are all in use";
            return false;
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            if (stop is null) return;
            stop.Cancel();
            foreach (var l in listeners)
            {
                try { l.Stop(); } catch (Exception) { }
            }
            listeners.Clear();
            stop.Dispose();
            stop = null;
            sessions.Clear();
        }
    }

    public void Dispose() => Stop();

    async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (Exception) { continue; }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try { await ServeAsync(client, ct); }
                    catch (Exception) { /* the client went away */ }
                }
            }, ct);
        }
    }

    async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        var reader = new HttpReader(stream);
        while (!ct.IsCancellationRequested)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromMinutes(2));
            var request = await reader.ReadAsync(MaxBody, idle.Token);
            if (request is null) return;
            var response = await RouteAsync(request, ct);
            await response.WriteAsync(stream, ct);
            if (request.Header("Connection").Equals("close", StringComparison.OrdinalIgnoreCase)) return;
        }
    }

    // ------------------------------------------------------------------ HTTP

    internal async Task<HttpReply> RouteAsync(HttpRequestData r, CancellationToken ct)
    {
        string port = Port.ToString(CultureInfo.InvariantCulture);
        string host = r.Header("Host");
        if (host != "127.0.0.1:" + port && host != "localhost:" + port && host != "[::1]:" + port)
            return HttpReply.Plain(403, "Host not allowed");                       // DNS rebinding
        if (r.Header("Origin").Length > 0) return HttpReply.Plain(403, "Web pages may not call this server");
        string site = r.Header("Sec-Fetch-Site");
        if (site.Length > 0 && site != "none" && site != "same-origin") return HttpReply.Plain(403, "Cross-site request");
        if (!TokenMatches(r.Header("Authorization")))
            return HttpReply.Plain(401, "Missing or wrong token").With("WWW-Authenticate", "Bearer");
        if (r.Path != "/mcp") return HttpReply.Plain(404, "Use /mcp");
        if (r.Method == "DELETE")
        {
            sessions.TryRemove(r.Header("Mcp-Session-Id"), out _);
            return HttpReply.Plain(200, "");
        }
        if (r.Method != "POST") return HttpReply.Plain(405, "POST JSON-RPC to /mcp").With("Allow", "POST, DELETE");

        string session = r.Header("Mcp-Session-Id");
        var (body, newSession) = await HandleAsync(Encoding.UTF8.GetString(r.Body), session, ct);
        var reply = body is null ? HttpReply.Plain(202, "") : HttpReply.Json(body);
        if (newSession is not null) reply = reply.With("Mcp-Session-Id", newSession);
        return reply;
    }

    bool TokenMatches(string authorization)
    {
        const string prefix = "Bearer ";
        if (Token.Length == 0 || !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var given = Encoding.UTF8.GetBytes(authorization[prefix.Length..].Trim());
        var want = Encoding.UTF8.GetBytes(Token);
        return given.Length == want.Length && CryptographicOperations.FixedTimeEquals(given, want);
    }

    // ------------------------------------------------------------------ JSON-RPC

    /// <summary>Handles one POST body. Returns the response JSON (null = only notifications) and a new session id.</summary>
    internal async Task<(string? Body, string? NewSession)> HandleAsync(string json, string session, CancellationToken ct)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return (ErrorJson(null, -32700, "Parse error"), null); }
        string? newSession = null;
        if (root is JsonArray batch)
        {
            var answers = new JsonArray();
            foreach (var item in batch)
            {
                var (answer, s) = await HandleOneAsync(item as JsonObject, session, ct);
                newSession ??= s;
                if (answer is not null) answers.Add(answer);
            }
            return (answers.Count == 0 ? null : answers.ToJsonString(), newSession);
        }
        var (one, ns) = await HandleOneAsync(root as JsonObject, session, ct);
        return (one?.ToJsonString(), ns);
    }

    async Task<(JsonNode? Answer, string? NewSession)> HandleOneAsync(JsonObject? m, string session, CancellationToken ct)
    {
        if (m is null) return (JsonNode.Parse(ErrorJson(null, -32600, "Invalid request")), null);
        var id = m["id"]?.DeepClone();
        string? method = m["method"]?.GetValue<string>();
        if (method is null) return (null, null);                 // a response from the client
        bool notification = !m.ContainsKey("id");
        if (session.Length > 0 && sessions.TryGetValue(session, out var known)) sessions[session] = (known.Client, DateTime.UtcNow);
        try
        {
            switch (method)
            {
                case "initialize":
                {
                    var p = m["params"] as JsonObject;
                    string asked = p?["protocolVersion"]?.GetValue<string>() ?? LatestProtocol;
                    string agreed = Protocols.Contains(asked) ? asked : LatestProtocol;
                    var info = p?["clientInfo"] as JsonObject;
                    string client = $"{info?["name"]?.GetValue<string>() ?? "client"} {info?["version"]?.GetValue<string>() ?? ""}".Trim();
                    string sid = Guid.NewGuid().ToString("N");
                    sessions[sid] = (client, DateTime.UtcNow);
                    var result = new JsonObject
                    {
                        ["protocolVersion"] = agreed,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = name, ["version"] = version },
                        ["instructions"] = instructions,
                    };
                    return (notification ? null : Result(id, result), sid);
                }
                case "ping":
                    return (notification ? null : Result(id, new JsonObject()), null);
                case "tools/list":
                    return (notification ? null : Result(id, ListTools()), null);
                case "tools/call":
                {
                    var p = m["params"] as JsonObject;
                    string toolName = p?["name"]?.GetValue<string>() ?? "";
                    var args = p?["arguments"]?.ToJsonString() ?? "{}";
                    var tool = Tools.FirstOrDefault(t => t.Name == toolName);
                    if (tool is null) return (notification ? null : Fail(id, -32602, "Unknown tool: " + toolName), null);
                    var result = await CallAsync(tool, args, session, ct);
                    return (notification ? null : Result(id, ToJson(result)), null);
                }
                default:
                    if (method.StartsWith("notifications/", StringComparison.Ordinal)) return (null, null);
                    return (notification ? null : Fail(id, -32601, "Method not found: " + method), null);
            }
        }
        catch (Exception e)
        {
            return (notification ? null : Fail(id, -32603, e.Message), null);
        }
    }

    JsonObject ListTools()
    {
        var list = new JsonArray();
        foreach (var t in Tools)
        {
            list.Add(new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["inputSchema"] = JsonNode.Parse(t.InputSchema),
                ["annotations"] = new JsonObject
                {
                    ["readOnlyHint"] = t.ReadOnly,
                    ["destructiveHint"] = t.Destructive,
                    ["openWorldHint"] = false,
                },
            });
        }
        return new JsonObject { ["tools"] = list };
    }

    async Task<McpToolResult> CallAsync(McpTool tool, string args, string session, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        McpToolResult result;
        string? blocked = GroupBlocked?.Invoke(tool.Group);
        if (blocked is not null) result = McpToolResult.Error(blocked);
        else
        {
            try
            {
                using var doc = JsonDocument.Parse(args);
                result = await tool.Handler(doc.RootElement.Clone(), ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result = McpToolResult.Error($"{tool.Name} failed: {e.Message}");
            }
        }
        string client = sessions.TryGetValue(session, out var s) ? s.Client : "client";
        string summary = result.Content.FirstOrDefault(c => c.Type == "text")?.Text ?? result.Content.FirstOrDefault()?.Type ?? "";
        if (summary.Length > 300) summary = summary[..300] + "…";
        var call = new McpCall(DateTime.UtcNow, client, tool.Name, args.Length > 300 ? args[..300] + "…" : args, result.IsError,
            summary, sw.Elapsed.TotalMilliseconds);
        try { Called?.Invoke(call); } catch (Exception) { }
        return result;
    }

    static JsonObject ToJson(McpToolResult r)
    {
        var content = new JsonArray();
        foreach (var c in r.Content)
        {
            var o = new JsonObject { ["type"] = c.Type };
            if (c.Text is not null) o["text"] = c.Text;
            if (c.Data is not null) o["data"] = c.Data;
            if (c.MimeType is not null) o["mimeType"] = c.MimeType;
            content.Add(o);
        }
        return new JsonObject { ["content"] = content, ["isError"] = r.IsError };
    }

    static JsonObject Result(JsonNode? id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    static JsonObject Fail(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    static string ErrorJson(JsonNode? id, int code, string message) => Fail(id, code, message).ToJsonString();
}

// ---------------------------------------------------------------------- minimal HTTP/1.1

internal sealed class HttpRequestData
{
    public string Method { get; init; } = "";
    public string Path { get; init; } = "";
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; set; } = [];
    public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : "";
}

internal sealed class HttpReply
{
    public int Status { get; init; }
    public string ContentType { get; init; } = "text/plain; charset=utf-8";
    public byte[] Body { get; init; } = [];
    public List<(string, string)> Extra { get; } = [];

    public static HttpReply Plain(int status, string text) => new() { Status = status, Body = Encoding.UTF8.GetBytes(text) };
    public static HttpReply Json(string json) => new() { Status = 200, ContentType = "application/json", Body = Encoding.UTF8.GetBytes(json) };

    public HttpReply With(string header, string value)
    {
        Extra.Add((header, value));
        return this;
    }

    public async Task WriteAsync(Stream s, CancellationToken ct)
    {
        string reason = Status switch
        {
            200 => "OK", 202 => "Accepted", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found",
            405 => "Method Not Allowed", 411 => "Length Required", 413 => "Payload Too Large", _ => "Error",
        };
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {Status} {reason}\r\n");
        if (Status != 202) sb.Append("Content-Type: ").Append(ContentType).Append("\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"Content-Length: {Body.Length}\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        foreach (var (k, v) in Extra) sb.Append(k).Append(": ").Append(v).Append("\r\n");
        sb.Append("\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
        if (Body.Length > 0) await s.WriteAsync(Body, ct);
        await s.FlushAsync(ct);
    }
}

internal sealed class HttpReader(Stream stream)
{
    readonly byte[] buffer = new byte[16 * 1024];
    int start, end;

    async Task<bool> FillAsync(CancellationToken ct)
    {
        if (start > 0 && start == end) start = end = 0;
        if (end == buffer.Length)
        {
            if (start == 0) return false;
            Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
            end -= start;
            start = 0;
        }
        int n = await stream.ReadAsync(buffer.AsMemory(end), ct);
        if (n <= 0) return false;
        end += n;
        return true;
    }

    async Task<string?> LineAsync(CancellationToken ct)
    {
        while (true)
        {
            int i = Array.IndexOf(buffer, (byte)'\n', start, end - start);
            if (i >= 0)
            {
                string line = Encoding.ASCII.GetString(buffer, start, i - start).TrimEnd('\r');
                start = i + 1;
                return line;
            }
            if (!await FillAsync(ct)) return null;
        }
    }

    async Task<bool> ReadExactAsync(byte[] into, int offset, int count, CancellationToken ct)
    {
        while (count > 0)
        {
            if (start == end && !await FillAsync(ct)) return false;
            int n = Math.Min(count, end - start);
            Buffer.BlockCopy(buffer, start, into, offset, n);
            start += n;
            offset += n;
            count -= n;
        }
        return true;
    }

    /// <summary>Reads one request; null when the connection ends.</summary>
    public async Task<HttpRequestData?> ReadAsync(int maxBody, CancellationToken ct)
    {
        string? first;
        do
        {
            first = await LineAsync(ct);
            if (first is null) return null;
        } while (first.Length == 0);
        var parts = first.Split(' ');
        if (parts.Length < 3) return null;
        string path = parts[1];
        int q = path.IndexOf('?');
        if (q >= 0) path = path[..q];
        var r = new HttpRequestData { Method = parts[0].ToUpperInvariant(), Path = path };
        while (true)
        {
            string? line = await LineAsync(ct);
            if (line is null) return null;
            if (line.Length == 0) break;
            int c = line.IndexOf(':');
            if (c > 0) r.Headers[line[..c].Trim()] = line[(c + 1)..].Trim();
        }
        if (r.Header("Transfer-Encoding").Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            using var body = new MemoryStream();
            while (true)
            {
                string? size = await LineAsync(ct);
                if (size is null) return null;
                int semi = size.IndexOf(';');
                int n = int.Parse(semi >= 0 ? size[..semi] : size, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (n == 0)
                {
                    while (await LineAsync(ct) is { Length: > 0 }) { }
                    break;
                }
                if (body.Length + n > maxBody) return null;
                var chunk = new byte[n];
                if (!await ReadExactAsync(chunk, 0, n, ct)) return null;
                body.Write(chunk);
                await LineAsync(ct);
            }
            r.Body = body.ToArray();
        }
        else if (int.TryParse(r.Header("Content-Length"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int length) && length > 0)
        {
            if (length > maxBody) return null;
            r.Body = new byte[length];
            if (!await ReadExactAsync(r.Body, 0, length, ct)) return null;
        }
        return r;
    }
}
