using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DDU.UR10.Core.Ros;

public enum RosConnectionState { Disconnected, Connecting, Connected }

/// <summary>A failed or refused rosbridge operation (service error, bridge status error, lost connection).</summary>
public sealed class RosException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Client for the rosbridge v2 protocol (JSON over one WebSocket), as served by rosbridge_server in the DDU-UR10-ROS2
/// environment. BCL only: <see cref="ClientWebSocket"/> + System.Text.Json.
/// <list type="bullet">
/// <item>One receive loop on a thread-pool thread. Subscription callbacks run on it: they must return at once
/// (store the newest value, never touch Rhino or Grasshopper there).</item>
/// <item>Sends are serialised (a WebSocket allows one send at a time).</item>
/// <item>Service calls are matched to their responses by id, so several can be in flight.</item>
/// <item>Subscriptions and advertised topics survive a reconnect: <see cref="ConnectAsync"/> sends them again.</item>
/// </list>
/// Protocol: github.com/RobotWebTools/rosbridge_suite, ROSBRIDGE_PROTOCOL.md.
/// </summary>
public sealed class RosbridgeClient : IDisposable
{
    /// <summary>Largest message accepted (a planned trajectory is tens of kB; images are not received).</summary>
    public const int MaxMessageBytes = 16 * 1024 * 1024;

    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _calls = new();
    readonly ConcurrentDictionary<string, RosSubscription> _subscriptions = new();
    readonly ConcurrentDictionary<string, string> _advertised = new();
    readonly object _stateLock = new();
    ClientWebSocket? _socket;
    CancellationTokenSource? _receiveCts;
    Task? _receiveLoop;
    long _nextId;
    bool _disposed;

    public RosbridgeClient(Uri uri)
    {
        if (uri.Scheme is not ("ws" or "wss")) throw new ArgumentException("rosbridge URI must start with ws:// or wss://", nameof(uri));
        Uri = uri;
    }

    public Uri Uri { get; }

    public RosConnectionState State { get; private set; } = RosConnectionState.Disconnected;

    /// <summary>Why the last connection failed or ended, or null.</summary>
    public string? LastError { get; private set; }

    /// <summary>Raised on a background thread whenever <see cref="State"/> changes.</summary>
    public event Action<RosConnectionState>? StateChanged;

    /// <summary>Opens the WebSocket and (re)sends all subscriptions. Throws <see cref="RosException"/> on failure.</summary>
    public async Task ConnectAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_stateLock)
        {
            if (State != RosConnectionState.Disconnected) throw new InvalidOperationException($"already {State}");
            SetState(RosConnectionState.Connecting);
        }
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(Uri, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            socket.Dispose();
            LastError = e is OperationCanceledException && !ct.IsCancellationRequested
                ? $"no answer from {Uri} within {timeout.TotalSeconds:0.#} s"
                : $"cannot connect to {Uri}: {e.Message}";
            SetState(RosConnectionState.Disconnected);
            throw new RosException(LastError, e);
        }
        _socket = socket;
        _receiveCts = new CancellationTokenSource();
        LastError = null;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(socket, _receiveCts.Token));
        // Subscriptions made while Connecting are sent here; from Connected on, Subscribe sends its own.
        foreach (var s in _subscriptions.Values) await SendAsync(s.SubscribeOp(), ct).ConfigureAwait(false);
        foreach (var (topic, type) in _advertised) await SendAsync(AdvertiseOp(topic, type), ct).ConfigureAwait(false);
        SetState(RosConnectionState.Connected);
    }

    /// <summary>
    /// Subscribes to a topic. <paramref name="onMessage"/> gets the "msg" object of every message (on the receive
    /// thread). <paramref name="throttleMs"/>: the bridge sends at most one message per this many ms (0 = all).
    /// <paramref name="queueLength"/>: how many the bridge may buffer (1 = only the newest).
    /// </summary>
    public RosSubscription Subscribe(string topic, string type, Action<JsonElement> onMessage, int throttleMs = 0, int queueLength = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var s = new RosSubscription(this, $"subscribe:{topic}:{Interlocked.Increment(ref _nextId)}", topic, type, throttleMs, queueLength, onMessage);
        _subscriptions[s.Id] = s;
        if (State == RosConnectionState.Connected) _ = SendQuietlyAsync(s.SubscribeOp());
        return s;
    }

    internal void Unsubscribe(RosSubscription s)
    {
        if (_subscriptions.TryRemove(s.Id, out _) && State == RosConnectionState.Connected)
            _ = SendQuietlyAsync(new JsonObject { ["op"] = "unsubscribe", ["id"] = s.Id, ["topic"] = s.Topic });
    }

    /// <summary>Advertises a topic so that <see cref="PublishAsync"/> can publish on it; sent again after a reconnect.
    /// <paramref name="type"/>: e.g. "std_msgs/msg/String".</summary>
    public void Advertise(string topic, string type)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _advertised[topic] = type;
        if (State == RosConnectionState.Connected) _ = SendQuietlyAsync(AdvertiseOp(topic, type));
    }

    static JsonObject AdvertiseOp(string topic, string type) =>
        new() { ["op"] = "advertise", ["id"] = "advertise:" + topic, ["topic"] = topic, ["type"] = type };

    /// <summary>Publishes one message on a topic advertised with <see cref="Advertise"/>. Throws
    /// <see cref="RosException"/> when the connection is lost.</summary>
    public Task PublishAsync(string topic, JsonObject msg, CancellationToken ct = default)
    {
        if (!_advertised.ContainsKey(topic)) throw new InvalidOperationException(topic + " is not advertised");
        return SendAsync(new JsonObject { ["op"] = "publish", ["topic"] = topic, ["msg"] = msg }, ct);
    }

    /// <summary>
    /// Calls a ROS service and returns its response ("values"). <paramref name="args"/>: the request as a JSON object
    /// (field names as in the .srv file). <paramref name="type"/>: e.g. "moveit_msgs/srv/GetPositionFK"; optional.
    /// Throws <see cref="RosException"/> when the service fails or the connection is lost,
    /// <see cref="TimeoutException"/> when no answer comes in time.
    /// </summary>
    public async Task<JsonElement> CallServiceAsync(string service, JsonObject? args, TimeSpan timeout,
        string? type = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State != RosConnectionState.Connected) throw new RosException($"not connected to {Uri}");
        string id = $"call_service:{service}:{Interlocked.Increment(ref _nextId)}";
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _calls[id] = tcs;
        try
        {
            // A copy: a JsonNode can sit in one tree only, and callers reuse the same request.
            var op = new JsonObject { ["op"] = "call_service", ["id"] = id, ["service"] = service, ["args"] = args?.DeepClone() ?? new JsonObject() };
            if (type is not null) op["type"] = type;
            // The bridge gives up a little after us, so our timeout is the one the caller sees.
            op["timeout"] = timeout.TotalSeconds + 1;
            await SendAsync(op, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"{service}: no answer within {timeout.TotalSeconds:0.#} s");
            }
        }
        finally
        {
            _calls.TryRemove(id, out _);
        }
    }

    /// <summary>Closes the connection (subscriptions are kept for the next <see cref="ConnectAsync"/>).</summary>
    public async Task CloseAsync()
    {
        var socket = _socket;
        if (socket is null) return;
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* closing anyway */ }
        _receiveCts?.Cancel();
        if (_receiveLoop is { } loop) await loop.ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _receiveCts?.Cancel();
        _socket?.Abort();
        try { _receiveLoop?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        _socket?.Dispose();
        _sendLock.Dispose();
    }

    async Task SendAsync(JsonObject op, CancellationToken ct)
    {
        var socket = _socket ?? throw new RosException($"not connected to {Uri}");
        byte[] bytes = Encoding.UTF8.GetBytes(op.ToJsonString());
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            throw new RosException($"lost the connection to {Uri}: {e.Message}", e);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    async Task SendQuietlyAsync(JsonObject op)
    {
        try { await SendAsync(op, CancellationToken.None).ConfigureAwait(false); }
        catch (RosException) { /* the receive loop reports the lost connection */ }
    }

    async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        string? error = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    error = $"the bridge closed the connection ({r.CloseStatus} {r.CloseStatusDescription})".TrimEnd();
                    break;
                }
                message.Write(buffer, 0, r.Count);
                if (message.Length > MaxMessageBytes) { error = $"message larger than {MaxMessageBytes / (1024 * 1024)} MB"; break; }
                if (!r.EndOfMessage) continue;
                Dispatch(message.GetBuffer().AsMemory(0, (int)message.Length));
                message.SetLength(0);
            }
        }
        catch (OperationCanceledException) { /* closed by us */ }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException)
        {
            error = $"lost the connection to {Uri}: {e.Message}";
        }
        Disconnected(error ?? "connection closed");
    }

    void Dispatch(ReadOnlyMemory<byte> json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return; }   // not ours to fix; the bridge only sends JSON
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("op", out var opEl)) return;
            switch (opEl.GetString())
            {
                case "publish":
                    if (root.TryGetProperty("topic", out var topicEl) && root.TryGetProperty("msg", out var msg))
                    {
                        string? topic = topicEl.GetString();
                        JsonElement copy = msg.Clone();
                        foreach (var s in _subscriptions.Values)
                            if (s.Topic == topic) s.Deliver(copy);
                    }
                    break;
                case "service_response":
                    if (root.TryGetProperty("id", out var idEl) && idEl.GetString() is { } id && _calls.TryGetValue(id, out var tcs))
                    {
                        bool ok = root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.True;
                        JsonElement values = root.TryGetProperty("values", out var v) ? v.Clone() : default;
                        if (ok) tcs.TrySetResult(values);
                        else tcs.TrySetException(new RosException($"{ServiceOf(root)} failed: {ErrorText(values)}"));
                    }
                    break;
                case "status":
                    // e.g. {"op":"status","level":"error","msg":"Service /x does not exist","id":"call_service:..."}
                    if (root.TryGetProperty("level", out var level) && level.GetString() == "error"
                        && root.TryGetProperty("id", out var sid) && sid.GetString() is { } statusId
                        && _calls.TryGetValue(statusId, out var failed))
                    {
                        string text = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                        failed.TrySetException(new RosException(text));
                    }
                    break;
            }
        }
    }

    static string ServiceOf(JsonElement root) =>
        root.TryGetProperty("service", out var s) ? s.GetString() ?? "service" : "service";

    static string ErrorText(JsonElement values) =>
        values.ValueKind == JsonValueKind.String ? values.GetString() ?? "" : values.ValueKind == JsonValueKind.Undefined ? "" : values.GetRawText();

    void Disconnected(string reason)
    {
        var socket = _socket;
        _socket = null;
        socket?.Dispose();
        LastError = reason;
        foreach (var (id, tcs) in _calls)
            if (_calls.TryRemove(id, out _)) tcs.TrySetException(new RosException(reason));
        SetState(RosConnectionState.Disconnected);
    }

    void SetState(RosConnectionState s)
    {
        if (State == s) return;
        State = s;
        try { StateChanged?.Invoke(s); } catch (Exception) { /* a listener's bug must not end the receive loop */ }
    }
}

/// <summary>One topic subscription of a <see cref="RosbridgeClient"/>. Dispose to unsubscribe.</summary>
public sealed class RosSubscription : IDisposable
{
    readonly RosbridgeClient _client;
    readonly Action<JsonElement> _onMessage;
    long _count;

    internal RosSubscription(RosbridgeClient client, string id, string topic, string type, int throttleMs, int queueLength,
        Action<JsonElement> onMessage)
    {
        _client = client;
        Id = id;
        Topic = topic;
        Type = type;
        ThrottleMs = throttleMs;
        QueueLength = queueLength;
        _onMessage = onMessage;
    }

    public string Id { get; }
    public string Topic { get; }
    public string Type { get; }
    public int ThrottleMs { get; }
    public int QueueLength { get; }

    /// <summary>Messages received so far.</summary>
    public long Count => Interlocked.Read(ref _count);

    /// <summary>When the newest message arrived (<see cref="Time.MonoClock"/> ticks), 0 before the first.</summary>
    public long LastReceived { get; private set; }

    internal JsonObject SubscribeOp() => new()
    {
        ["op"] = "subscribe", ["id"] = Id, ["topic"] = Topic, ["type"] = Type,
        ["throttle_rate"] = ThrottleMs, ["queue_length"] = QueueLength,
    };

    internal void Deliver(JsonElement msg)
    {
        Interlocked.Increment(ref _count);
        LastReceived = Time.MonoClock.Now;
        try { _onMessage(msg); } catch (Exception) { /* a callback's bug must not end the receive loop */ }
    }

    public void Dispose() => _client.Unsubscribe(this);
}
