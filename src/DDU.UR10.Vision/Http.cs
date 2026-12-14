using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace DDU.UR10.Vision;

/// <summary>A parsed HTTP/1.1 request. Bodies need Content-Length (browsers send it for fetch with a body).</summary>
internal sealed class HttpRequest
{
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required Dictionary<string, string> Query { get; init; }
    public required Dictionary<string, string> Headers { get; init; }
    public required byte[] Body { get; init; }
    public required IPAddress RemoteAddress { get; init; }
    public required IPAddress LocalAddress { get; init; }
    public bool KeepAlive { get; init; }

    public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : "";

    public string? Cookie(string name)
    {
        foreach (string part in Header("Cookie").Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Trim() == name) return part[(eq + 1)..].Trim();
        }
        return null;
    }

    public string ContentType => Header("Content-Type").Split(';')[0].Trim().ToLowerInvariant();

    public JsonElement? Json()
    {
        try
        {
            using var doc = JsonDocument.Parse(Body);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>An HTTP response; always sent with Content-Length.</summary>
internal sealed class HttpResponse
{
    public int Status { get; init; } = 200;
    public string ContentType { get; init; } = "application/octet-stream";
    public byte[] Body { get; init; } = Array.Empty<byte>();
    public List<KeyValuePair<string, string>> Headers { get; } = new();

    public HttpResponse With(string name, string value)
    {
        Headers.Add(new(name, value));
        return this;
    }

    public static HttpResponse Json(object value, int status = 200) => new()
    {
        Status = status,
        ContentType = "application/json; charset=utf-8",
        Body = JsonSerializer.SerializeToUtf8Bytes(value),
    };

    public static HttpResponse Text(string text, string contentType = "text/plain; charset=utf-8", int status = 200) => new()
    {
        Status = status,
        ContentType = contentType,
        Body = Encoding.UTF8.GetBytes(text),
    };

    public static HttpResponse Empty(int status) => Text(status + " " + Reason(status), status: status);

    public static string Reason(int status) => status switch
    {
        200 => "OK", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden",
        404 => "Not Found", 405 => "Method Not Allowed", 408 => "Request Timeout", 409 => "Conflict",
        411 => "Length Required", 413 => "Payload Too Large", 415 => "Unsupported Media Type",
        429 => "Too Many Requests", 431 => "Request Header Fields Too Large", 500 => "Internal Server Error",
        501 => "Not Implemented", 504 => "Gateway Timeout", _ => "Status",
    };
}

/// <summary>Reads requests from and writes responses to one connection (TLS or plain).</summary>
internal sealed class HttpConnection
{
    private const int MaxHeaderBytes = 16 * 1024;
    private readonly Stream _stream;
    private readonly IPAddress _remote, _local;
    private readonly byte[] _buffer = new byte[MaxHeaderBytes];
    private int _start, _end;

    public HttpConnection(Stream stream, IPAddress remote, IPAddress local)
    {
        _stream = stream;
        _remote = remote;
        _local = local;
    }

    /// <summary>Thrown for requests that get an error status and then a closed connection.</summary>
    public sealed class BadRequest : Exception
    {
        public int Status { get; }
        public BadRequest(int status) : base(HttpResponse.Reason(status)) => Status = status;
    }

    /// <summary>Next request, or null when the client closed the connection or stayed idle.</summary>
    public async Task<HttpRequest?> ReadAsync(int maxBody, TimeSpan idle, CancellationToken ct)
    {
        int headerEnd;
        using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            idleCts.CancelAfter(idle);
            while ((headerEnd = FindHeaderEnd()) < 0)
            {
                if (_end - _start >= MaxHeaderBytes) throw new BadRequest(431);
                if (_start > 0)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                }
                int n;
                try
                {
                    n = await _stream.ReadAsync(_buffer.AsMemory(_end, _buffer.Length - _end), idleCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (_end > _start) throw new BadRequest(408);
                    return null;
                }
                if (n == 0) return null;
                _end += n;
            }
        }

        string head = Encoding.ASCII.GetString(_buffer, _start, headerEnd - _start);
        _start = headerEnd + 4;
        string[] lines = head.Split("\r\n");
        string[] first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) throw new BadRequest(400);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) throw new BadRequest(400);
            string name = line[..colon].Trim(), value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var old) ? old + ", " + value : value;
        }
        if (headers.ContainsKey("Transfer-Encoding")) throw new BadRequest(411);

        int length = 0;
        if (headers.TryGetValue("Content-Length", out var cl) &&
            (!int.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out length) || length < 0))
            throw new BadRequest(400);
        if (length > maxBody)
        {
            // Read and drop the body first (up to 16 MB), so the client sees the 413 instead of a reset.
            if (length <= 16 * 1024 * 1024) await DiscardAsync(length, ct);
            throw new BadRequest(413);
        }

        var body = new byte[length];
        int have = Math.Min(length, _end - _start);
        Buffer.BlockCopy(_buffer, _start, body, 0, have);
        _start += have;
        using (var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            bodyCts.CancelAfter(TimeSpan.FromSeconds(30));
            while (have < length)
            {
                int n;
                try
                {
                    n = await _stream.ReadAsync(body.AsMemory(have), bodyCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new BadRequest(408);
                }
                if (n == 0) return null;
                have += n;
            }
        }
        if (_start == _end) _start = _end = 0;

        string target = first[1];
        int q = target.IndexOf('?');
        string path = Uri.UnescapeDataString(q < 0 ? target : target[..q]);
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (q >= 0)
        {
            foreach (string pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                string k = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
                string v = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                query[k] = v;
            }
        }

        bool http10 = first[2] == "HTTP/1.0";
        string connection = headers.TryGetValue("Connection", out var c) ? c.ToLowerInvariant() : "";
        return new HttpRequest
        {
            Method = first[0],
            Path = path,
            Query = query,
            Headers = headers,
            Body = body,
            RemoteAddress = _remote,
            LocalAddress = _local,
            KeepAlive = http10 ? connection.Contains("keep-alive") : !connection.Contains("close"),
        };
    }

    private async Task DiscardAsync(int length, CancellationToken ct)
    {
        int left = length - Math.Min(length, _end - _start);
        _start = _end = 0;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        var scratch = new byte[64 * 1024];
        try
        {
            while (left > 0)
            {
                int n = await _stream.ReadAsync(scratch.AsMemory(0, Math.Min(scratch.Length, left)), cts.Token);
                if (n == 0) return;
                left -= n;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // slow client: answer anyway
        }
    }

    private int FindHeaderEnd()
    {
        for (int i = _start; i + 3 < _end; i++)
            if (_buffer[i] == '\r' && _buffer[i + 1] == '\n' && _buffer[i + 2] == '\r' && _buffer[i + 3] == '\n')
                return i;
        return -1;
    }

    public async Task WriteAsync(HttpResponse r, bool keepAlive, bool headRequest, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(r.Status.ToString(CultureInfo.InvariantCulture)).Append(' ')
          .Append(HttpResponse.Reason(r.Status)).Append("\r\n");
        sb.Append("Content-Type: ").Append(r.ContentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(r.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Date: ").Append(DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Server: DDU-UR10-Camera\r\n");
        sb.Append(keepAlive ? "Connection: keep-alive\r\n" : "Connection: close\r\n");
        foreach (var h in r.Headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
        sb.Append("\r\n");
        byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
        if (headRequest || r.Body.Length == 0)
        {
            await _stream.WriteAsync(head, ct);
        }
        else if (r.Body.Length < 64 * 1024)
        {
            var all = new byte[head.Length + r.Body.Length];
            Buffer.BlockCopy(head, 0, all, 0, head.Length);
            Buffer.BlockCopy(r.Body, 0, all, head.Length, r.Body.Length);
            await _stream.WriteAsync(all, ct);
        }
        else
        {
            await _stream.WriteAsync(head, ct);
            await _stream.WriteAsync(r.Body, ct);
        }
        await _stream.FlushAsync(ct);
    }
}
