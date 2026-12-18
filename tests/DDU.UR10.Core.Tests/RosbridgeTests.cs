using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Ros;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

public sealed class RosbridgeTests
{
    static readonly TimeSpan Connect = TimeSpan.FromSeconds(3);

    [Test]
    public async Task Subscribe_SendsTheOpAndDeliversOnlyItsTopic()
    {
        await using var server = new FakeRosbridge();
        using var client = new RosbridgeClient(server.Uri);
        await client.ConnectAsync(Connect);
        var got = new ConcurrentQueue<double>();
        using var sub = client.Subscribe("/joint_states", "sensor_msgs/msg/JointState",
            m => got.Enqueue(m.GetProperty("position")[0].GetDouble()), throttleMs: 50, queueLength: 1);

        var op = await server.WaitForOpAsync("subscribe");
        Assert.Equal("/joint_states", (string?)op["topic"], "topic");
        Assert.Equal("sensor_msgs/msg/JointState", (string?)op["type"], "type");
        Assert.Equal(50, (int?)op["throttle_rate"], "throttle_rate");
        Assert.Equal(1, (int?)op["queue_length"], "queue_length");

        await server.SendAsync(Publish("/other", 9));
        for (int i = 1; i <= 3; i++) await server.SendAsync(Publish("/joint_states", i));
        await Until(() => got.Count == 3);
        Assert.Equal("1,2,3", string.Join(",", got), "messages in order, none from /other");
        Assert.Equal(3L, sub.Count, "count");
    }

    [Test]
    public async Task ServiceCalls_AreMatchedById_EvenOutOfOrder()
    {
        // The fake answers after args.delay_ms with values {echo: args.value}.
        await using var server = new FakeRosbridge(EchoAfterDelay);
        using var client = new RosbridgeClient(server.Uri);
        await client.ConnectAsync(Connect);
        var slow = client.CallServiceAsync("/echo", new JsonObject { ["delay_ms"] = 300, ["value"] = 1 }, TimeSpan.FromSeconds(3));
        var fast = client.CallServiceAsync("/echo", new JsonObject { ["delay_ms"] = 0, ["value"] = 2 }, TimeSpan.FromSeconds(3));
        var first = await Task.WhenAny(slow, fast);
        Assert.True(first == fast, "the fast call finishes first");
        Assert.Equal(2, (await fast).GetProperty("echo").GetInt32(), "fast result");
        Assert.Equal(1, (await slow).GetProperty("echo").GetInt32(), "slow result");
        var op = await server.WaitForOpAsync("call_service");
        Assert.Equal("/echo", (string?)op["service"], "service");

        // The same request object can be sent again (found with the real bridge: a JsonNode has one parent).
        var request = new JsonObject { ["value"] = 7 };
        for (int i = 0; i < 3; i++)
            Assert.Equal(7, (await client.CallServiceAsync("/echo", request, TimeSpan.FromSeconds(3))).GetProperty("echo").GetInt32(), "reused request");
    }

    [Test]
    public async Task ServiceFailure_AndBridgeError_ThrowRosException()
    {
        await using var server = new FakeRosbridge(op => (string?)op["service"] switch
        {
            "/fails" => [new JsonObject { ["op"] = "service_response", ["id"] = op["id"]!.DeepClone(), ["service"] = "/fails", ["result"] = false, ["values"] = "boom" }],
            _ => [new JsonObject { ["op"] = "status", ["level"] = "error", ["id"] = op["id"]!.DeepClone(), ["msg"] = "Service /missing does not exist" }],
        });
        using var client = new RosbridgeClient(server.Uri);
        await client.ConnectAsync(Connect);
        var e1 = await ThrowsAsync<RosException>(() => client.CallServiceAsync("/fails", null, TimeSpan.FromSeconds(2)));
        Assert.True(e1.Message.Contains("boom"), e1.Message);
        var e2 = await ThrowsAsync<RosException>(() => client.CallServiceAsync("/missing", null, TimeSpan.FromSeconds(2)));
        Assert.True(e2.Message.Contains("does not exist"), e2.Message);
    }

    [Test]
    public async Task ServiceCall_TimesOut()
    {
        await using var server = new FakeRosbridge(_ => []);
        using var client = new RosbridgeClient(server.Uri);
        await client.ConnectAsync(Connect);
        var started = DateTime.UtcNow;
        await ThrowsAsync<TimeoutException>(() => client.CallServiceAsync("/silent", null, TimeSpan.FromMilliseconds(200)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2), "timed out promptly");
        Assert.Equal(RosConnectionState.Connected, client.State, "still connected");
    }

    [Test]
    public async Task LostConnection_FailsPendingCalls_AndReconnectResubscribes()
    {
        await using var server = new FakeRosbridge(_ => []);
        using var client = new RosbridgeClient(server.Uri);
        await client.ConnectAsync(Connect);
        using var sub = client.Subscribe("/joint_states", "sensor_msgs/msg/JointState", _ => { });
        await server.WaitForOpAsync("subscribe");
        var pending = client.CallServiceAsync("/silent", null, TimeSpan.FromSeconds(5));
        await server.WaitForOpAsync("call_service");

        server.Drop();
        await ThrowsAsync<RosException>(() => pending);
        await Until(() => client.State == RosConnectionState.Disconnected);
        Assert.True(client.LastError is not null, "LastError set");

        await client.ConnectAsync(Connect);
        await Until(() => server.Count("subscribe") == 2);
        Assert.Equal(2, server.Connections, "connections");
    }

    [Test]
    public async Task Connect_WithNothingListening_ThrowsRosException()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        using var client = new RosbridgeClient(new Uri($"ws://127.0.0.1:{port}"));
        var e = await ThrowsAsync<RosException>(() => client.ConnectAsync(Connect));
        Assert.True(e.Message.Contains("cannot connect"), e.Message);
        Assert.Equal(RosConnectionState.Disconnected, client.State, "state");
    }

    [Test]
    public void JointState_ArmJointsAreReorderedByName()
    {
        // ur_robot_driver publishes the joints sorted by name, plus the gripper.
        var msg = Json("""{"header":{"stamp":{"sec":12,"nanosec":500000000}},"name":["elbow_joint","shoulder_lift_joint","shoulder_pan_joint","wrist_1_joint","wrist_2_joint","wrist_3_joint","egh_finger_left_joint"],"position":[3,2,1,4,5,6,0.039],"velocity":[],"effort":[]}""");
        var js = RosJointState.Parse(msg);
        Assert.True(js.TryGetArm(out var q), "all arm joints found");
        Assert.Equal("1,2,3,4,5,6", string.Join(",", q), "plugin order");
        Assert.Near(12.5, js.StampSeconds, 1e-9, "stamp");
        Assert.Near(0.039, js.Get("egh_finger_left_joint") ?? double.NaN, 1e-12, "gripper");
        var missing = RosJointState.Parse(Json("""{"name":["elbow_joint"],"position":[1]}"""));
        Assert.False(missing.TryGetArm(out _), "incomplete");
    }

    [Test]
    public void Geometry_QuaternionRoundTrip_AndBaseLinkToBase()
    {
        var p = UR10Kinematics.Forward([0.3, -1.2, 1.4, -0.5, 1.1, 0.7]);
        var back = RosGeometry.PoseFromMsg(Json(RosGeometry.PoseToMsg(p).ToJsonString()));
        var (d, a) = RosGeometry.Difference(p, back);
        Assert.Near(0, d, 1e-12, "position");
        Assert.Near(0, a, 1e-9, "rotation");

        // A point 1 m along base_link's x lies 1 m along base's -x; z stays.
        var inBase = RosGeometry.BaseFromBaseLink(Pose.Translation(1, 0, 0.5));
        Assert.Near(-1, inBase.X, 1e-12, "x");
        Assert.Near(0.5, inBase.Z, 1e-12, "z");
        var again = RosGeometry.BaseLinkFromBase(inBase);
        Assert.Near(1, again.X, 1e-12, "inverse");
        Assert.Near(Math.PI, RosGeometry.Difference(Pose.Identity, inBase).Angle, 1e-12, "π about z");
    }

    [Test]
    public void PositionFk_RequestAndResponse()
    {
        var req = MoveItRequests.PositionFk("base", ["tool0", "egh_tcp"], RosJointState.ArmJoints, [0, -1.57, 1.57, 0, 1.57, 0]);
        Assert.Equal("base", (string?)req["header"]!["frame_id"], "frame");
        Assert.Equal(2, req["fk_link_names"]!.AsArray().Count, "links");
        Assert.Equal("wrist_3_joint", (string?)req["robot_state"]!["joint_state"]!["name"]![5], "joint name");

        var ok = Json("""{"error_code":{"val":1},"fk_link_names":["tool0"],"pose_stamped":[{"header":{"frame_id":"base"},"pose":{"position":{"x":1,"y":2,"z":3},"orientation":{"x":0,"y":0,"z":0,"w":1}}}]}""");
        var poses = MoveItRequests.ParsePositionFk(ok);
        Assert.Near(2, poses[0].Y, 1e-12, "y");
        var bad = Json("""{"error_code":{"val":-15},"pose_stamped":[]}""");
        var e = Assert.Throws<RosException>(() => MoveItRequests.ParsePositionFk(bad));
        Assert.True(e.Message.Contains("-15"), e.Message);
    }

    [Test]
    public void Environment_ParsesWslOutput()
    {
        Assert.Equal("3.0.5.0", RosEnvironment.ParseWslVersion("WSL version: 3.0.5.0\nKernel version: 6.18.58.1-1\n"), "English");
        Assert.Equal("2.4.13.0", RosEnvironment.ParseWslVersion("WSL-Version: 2.4.13.0\r\nKernelversion: 5.15\r\n"), "German");
        Assert.Equal(null, RosEnvironment.ParseWslVersion("Usage: wsl.exe [Argument]"), "old inbox WSL");
        var list = RosEnvironment.ParseDistroList("Ubuntu-24.04\r\nDDU-UR10-ROS2\0\r\n\r\n");
        Assert.True(list.Contains("DDU-UR10-ROS2"), "distro found");
        Assert.Equal(2, list.Length, "two distros");
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    static IEnumerable<JsonObject> EchoAfterDelay(JsonObject op)
    {
        if ((string?)op["op"] != "call_service") yield break;
        int delay = (int?)op["args"]?["delay_ms"] ?? 0;
        if (delay > 0) Thread.Sleep(delay);
        yield return new JsonObject
        {
            ["op"] = "service_response", ["id"] = op["id"]!.DeepClone(), ["service"] = op["service"]!.DeepClone(),
            ["result"] = true, ["values"] = new JsonObject { ["echo"] = op["args"]?["value"]?.DeepClone() },
        };
    }

    static JsonObject Publish(string topic, double value) => new()
    {
        ["op"] = "publish", ["topic"] = topic,
        ["msg"] = new JsonObject { ["name"] = new JsonArray("a"), ["position"] = new JsonArray(value) },
    };

    static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    static async Task Until(Func<bool> condition, int timeoutMs = 3000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new AssertionException("condition not met in time");
            await Task.Delay(10);
        }
    }

    static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T e) { return e; }
        catch (Exception e) { throw new AssertionException($"expected {typeof(T).Name}, got {e.GetType().Name}: {e.Message}"); }
        throw new AssertionException($"expected {typeof(T).Name}, nothing was thrown");
    }
}

/// <summary>
/// A minimal rosbridge server for tests: accepts WebSocket connections one after another on 127.0.0.1, records every
/// op it receives, and answers each with what <c>respond</c> returns (each answer on its own task, so a slow one
/// does not hold up the next request).
/// </summary>
sealed class FakeRosbridge : IAsyncDisposable
{
    readonly TcpListener _listener;
    readonly Func<JsonObject, IEnumerable<JsonObject>> _respond;
    readonly ConcurrentQueue<JsonObject> _received = new();
    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly Task _loop;
    volatile WebSocket? _ws;
    volatile TcpClient? _tcp;
    int _connections;

    public FakeRosbridge(Func<JsonObject, IEnumerable<JsonObject>>? respond = null, int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _respond = respond ?? (_ => []);
        _listener.Start();
        Uri = new Uri($"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
        _loop = Task.Run(AcceptLoopAsync);
    }

    public Uri Uri { get; }
    public int Connections => Volatile.Read(ref _connections);

    public int Count(string op) => _received.Count(o => (string?)o["op"] == op);

    /// <summary>Every op received so far.</summary>
    public JsonObject[] Received => [.. _received];

    public async Task<JsonObject> WaitForOpAsync(string op, int timeoutMs = 3000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            var found = _received.FirstOrDefault(o => (string?)o["op"] == op);
            if (found is not null) return found;
            await Task.Delay(10);
        }
        throw new AssertionException($"the fake bridge got no '{op}'");
    }

    public async Task SendAsync(JsonObject op)
    {
        var ws = _ws ?? throw new InvalidOperationException("no client");
        await _sendLock.WaitAsync();
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(op.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _sendLock.Release(); }
    }

    /// <summary>Cuts the current connection without a close handshake, like a crashed bridge.</summary>
    public void Drop() => _tcp?.Client.Close(0);

    async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                _tcp = tcp;
                var stream = tcp.GetStream();
                try { await HandshakeAsync(stream); }
                catch (IOException) { tcp.Dispose(); continue; }   // a bare TCP probe (port check), as a real bridge allows
                var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
                _ws = ws;
                Interlocked.Increment(ref _connections);
                await ServeAsync(ws);
            }
        }
        catch (Exception) when (_cts.IsCancellationRequested) { }
    }

    async Task ServeAsync(WebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buffer, _cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                var op = JsonNode.Parse(message.ToArray())!.AsObject();
                message.SetLength(0);
                _received.Enqueue(op);
                _ = Task.Run(async () =>
                {
                    foreach (var answer in _respond(op))
                        try { await SendAsync(answer); } catch (Exception) { }
                });
            }
        }
        catch (Exception) { /* dropped or disposed */ }
    }

    static async Task HandshakeAsync(NetworkStream stream)
    {
        var header = new StringBuilder();
        var one = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one) == 0) throw new IOException("closed during handshake");
            header.Append((char)one[0]);
        }
        string key = header.ToString().Split("\r\n")
            .First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            .Split(':', 2)[1].Trim();
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        byte[] reply = Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
        await stream.WriteAsync(reply);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _tcp?.Dispose();
        try { await _loop; } catch (Exception) { }
        _cts.Dispose();
    }
}
