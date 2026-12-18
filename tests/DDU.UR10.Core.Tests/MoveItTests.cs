using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Ros;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>MoveIt requests and answers, joint paths, the ROS session and the DDU-UR10-ROS2 download.</summary>
public sealed class MoveItTests
{
    static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    static readonly double[] Q = [0.1, -1.2, 1.3, -0.4, 1.5, 0.6];

    [Test]
    public void Ik_RequestIsForTheFlangeInBase_AndTheAnswerIsReordered()
    {
        var flange = Pose.Translation(0.5, -0.2, 0.4);
        var r = MoveIt.IkRequest(flange, Q, avoidCollisions: true, timeoutSeconds: 0.25)["ik_request"]!;
        Assert.Equal("ur_manipulator", (string?)r["group_name"], "group");
        Assert.Equal("tool0", (string?)r["ik_link_name"], "link");
        Assert.Equal("base", (string?)r["pose_stamped"]!["header"]!["frame_id"], "frame");
        Assert.Equal(true, (bool?)r["avoid_collisions"], "collisions");
        Assert.Equal(0L, (long?)r["timeout"]!["sec"], "sec");
        Assert.Equal(250_000_000L, (long?)r["timeout"]!["nanosec"], "nanosec");
        Assert.Near(0.5, (double)r["pose_stamped"]!["pose"]!["position"]!["x"]!, 1e-12, "x");
        Assert.Equal("shoulder_pan_joint", (string?)r["robot_state"]!["joint_state"]!["name"]![0], "seed names");

        var ok = MoveIt.ParseIk(Json("""
            {"solution":{"joint_state":{"name":["egh_finger_left_joint","wrist_3_joint","wrist_2_joint","wrist_1_joint","elbow_joint","shoulder_lift_joint","shoulder_pan_joint"],
             "position":[0.03,6,5,4,3,2,1]}},"error_code":{"val":1}}
            """));
        Assert.True(ok.Result.Success, "success");
        Assert.Equal("1,2,3,4,5,6", string.Join(",", ok.Joints!), "plugin order");

        var none = MoveIt.ParseIk(Json("""{"solution":{"joint_state":{"name":[],"position":[]}},"error_code":{"val":-31,"message":"","source":""}}"""));
        Assert.True(none.Joints is null, "no joints");
        Assert.True(none.Result.Message.StartsWith("no IK solution"), none.Result.Message);
    }

    [Test]
    public void Check_ContactsComeBackInBase()
    {
        var bad = MoveIt.ParseCheck(Json("""
            {"valid":false,"contacts":[{"header":{"frame_id":"world"},"position":{"x":0.3,"y":0.1,"z":0.2},
              "contact_body_1":"wrist_3_link","body_type_1":0,"contact_body_2":"gh_1234_table","body_type_2":1,"depth":0.004}],
             "cost_sources":[],"constraint_result":[]}
            """));
        Assert.False(bad.Valid, "invalid");
        Assert.Equal("wrist_3_link – gh_1234_table", bad.Contacts[0].ToString(), "bodies");
        Assert.Near(-0.3, bad.Contacts[0].X, 1e-12, "x turned by pi (world = base_link)");
        Assert.Near(-0.1, bad.Contacts[0].Y, 1e-12, "y");
        Assert.Near(0.2, bad.Contacts[0].Z, 1e-12, "z");

        var limits = MoveIt.ParseCheck(Json("""{"valid":false,"contacts":[],"cost_sources":[],"constraint_result":[]}"""));
        Assert.Equal(1, limits.Problems.Length, "a reason even without contacts");
        Assert.True(MoveIt.ParseCheck(Json("""{"valid":true,"contacts":[]}""")).Valid, "valid");
    }

    [Test]
    public void Plan_RequestHasSixJointConstraints_AndThePathIsReordered()
    {
        var req = MoveIt.PlanRequest(Q, [1, 2, 3, 4, 5, 6], "pilz_industrial_motion_planner", "PTP", 5)["motion_plan_request"]!;
        Assert.Equal("pilz_industrial_motion_planner", (string?)req["pipeline_id"], "pipeline");
        Assert.Equal("PTP", (string?)req["planner_id"], "planner");
        var c = req["goal_constraints"]![0]!["joint_constraints"]!.AsArray();
        Assert.Equal(6, c.Count, "constraints");
        Assert.Equal("wrist_3_joint", (string?)c[5]!["joint_name"], "last joint");
        Assert.Near(6, (double)c[5]!["position"]!, 0, "goal");

        var path = MoveIt.ParsePlan(Json("""
            {"motion_plan_response":{"error_code":{"val":1},"planning_time":0.12,"trajectory":{"joint_trajectory":{
              "joint_names":["shoulder_lift_joint","shoulder_pan_joint","elbow_joint","wrist_1_joint","wrist_2_joint","wrist_3_joint"],
              "points":[{"positions":[2,1,3,4,5,6],"time_from_start":{"sec":0,"nanosec":0}},
                        {"positions":[2.5,1.5,3,4,5,6],"time_from_start":{"sec":1,"nanosec":500000000}}]}}}}
            """));
        Assert.True(path.Result.Success, "success");
        Assert.Equal("1.5,2.5,3,4,5,6", string.Join(",", path.Points[1]), "plugin order");
        Assert.Near(1.5, path.Duration, 1e-12, "duration");

        var failed = MoveIt.ParsePlan(Json("""{"motion_plan_response":{"error_code":{"val":-12},"planning_time":0.0,"trajectory":{}}}"""));
        Assert.Equal("the goal pose is in collision", failed.Result.Message, "message");
    }

    [Test]
    public void Scene_RemovesThenAddsMeshesAndBoxes()
    {
        var mesh = new RosCollisionObject("gh_a_table", [0, 0, 0, 1, 0, 0, 0, 1, 0], [0, 1, 2], []);
        var box = new RosCollisionObject("gh_a_box", [], [], [new RosBox(0.1, 0.2, 0.3, Pose.Translation(1, 2, 3))]);
        var objects = MoveIt.SceneRequest(["gh_a_old"], [mesh, box])["scene"]!["world"]!["collision_objects"]!.AsArray();
        Assert.Equal(3, objects.Count, "remove + 2 adds");
        Assert.Equal(1, (int?)objects[0]!["operation"], "remove first");
        Assert.Equal("gh_a_old", (string?)objects[0]!["id"], "removed id");
        Assert.Equal(0, (int?)objects[1]!["operation"], "add");
        Assert.Equal("base", (string?)objects[1]!["header"]!["frame_id"], "frame");
        Assert.Equal(1, objects[1]!["meshes"]![0]!["triangles"]!.AsArray().Count, "one triangle");
        Assert.Equal(3, objects[1]!["meshes"]![0]!["vertices"]!.AsArray().Count, "three vertices");
        Assert.Equal(1, (int?)objects[2]!["primitives"]![0]!["type"], "BOX");
        Assert.Near(0.3, (double)objects[2]!["primitives"]![0]!["dimensions"]![2]!, 0, "size z");
        Assert.Near(3, (double)objects[2]!["primitive_poses"]![0]!["position"]!["z"]!, 0, "centre z");
    }

    [Test]
    public void JointPath_KeepsOnlyCornersBeyondTheTolerance()
    {
        var line = Enumerable.Range(0, 11).Select(i => new double[] { i * 0.1, 0, 0, 0, 0, 0 }).ToList();
        Assert.Equal("0,10", string.Join(",", JointPath.Simplify(line, 0.001)), "a straight joint move keeps its ends");

        var corner = Enumerable.Range(0, 11).Select(i => new double[] { Math.Min(i, 5) * 0.1, Math.Max(0, i - 5) * 0.1, 0, 0, 0, 0 }).ToList();
        Assert.Equal("0,5,10", string.Join(",", JointPath.Simplify(corner, 0.01)), "a corner is kept");
        Assert.Equal("0,10", string.Join(",", JointPath.Simplify(corner, 0.5)), "unless the tolerance allows cutting it");
        Assert.Near(0.5, JointPath.MaxJointDelta(corner[0], corner[10]), 1e-12, "max joint delta");
    }

    [Test]
    public async Task JointPath_KeepsMorePoints_WhereAStraightMoveIsInvalid()
    {
        // MoveIt's path goes round an obstacle at q0 < 0.45, q1 > 0.05: along q1 = 0, then up at q0 = 0.5.
        var corner = Enumerable.Range(0, 11).Select(i => new double[] { Math.Min(i, 5) * 0.1, Math.Max(0, i - 5) * 0.1, 0, 0, 0, 0 }).ToList();
        int rounds = 0;
        Task<bool[]> Valid(IReadOnlyList<double[]> poses, CancellationToken ct)
        {
            rounds++;
            return Task.FromResult(poses.Select(q => !(q[0] < 0.45 && q[1] > 0.05)).ToArray());
        }
        var (kept, added) = await JointPath.SimplifyCheckedAsync(corner, 1.0, Valid);
        Assert.Equal("0,5,10", string.Join(",", kept), "the cut through the obstacle is replaced by the corner");
        Assert.Equal(1, added, "one point added");
        Assert.Equal(2, rounds, "checked, refined, checked again");

        var (free, none) = await JointPath.SimplifyCheckedAsync(corner, 1.0, (p, _) => Task.FromResult(p.Select(_ => true).ToArray()));
        Assert.Equal("0,10", string.Join(",", free), "nothing in the way: as simple as Simplify");
        Assert.Equal(0, none, "nothing added");

        var (all, _) = await JointPath.SimplifyCheckedAsync(corner, 1.0, (p, _) => Task.FromResult(p.Select(_ => false).ToArray()));
        Assert.Equal(11, all.Length, "never valid: every point of the path");
    }

    // ---- session -----------------------------------------------------------------------------------------------

    sealed class FakeHost(RosEnvironmentStatus status, Func<IRosProcess?>? start = null) : IRosHost
    {
        public int Starts, Stops;
        public RosEnvironmentStatus Check() => status;
        public IRosProcess? Start(RosProfile profile, Action<string> onOutput) { Starts++; onOutput("fake start"); return start?.Invoke(); }
        public void Stop(RosProfile profile) => Stops++;
    }

    sealed class FakeProcess : IRosProcess
    {
        public bool HasExited { get; set; }
        public void Dispose() { }
    }

    static readonly RosEnvironmentStatus Ready = new(19045, true, "3.0.5.0", true, "0.1.0", null);

    /// <summary>What the fake DDU MoveIt relay does: answers or stays silent.</summary>
    sealed class FakeRelay
    {
        public bool Silent;
        /// <summary>A service the relay passes on but MoveIt does not answer.</summary>
        public string? Unanswered;
        public int Requests, Batches;
    }

    /// <summary>A pose is invalid when its first joint is 1 or more.</summary>
    static JsonObject CheckAnswer(JsonNode? request)
    {
        double q0 = (double)request!["robot_state"]!["joint_state"]!["position"]![0]!;
        return q0 < 1
            ? new JsonObject { ["valid"] = true, ["contacts"] = new JsonArray() }
            : new JsonObject
            {
                ["valid"] = false,
                ["contacts"] = new JsonArray(new JsonObject
                {
                    ["header"] = new JsonObject { ["frame_id"] = "base" }, ["position"] = new JsonObject { ["x"] = 0.1, ["y"] = 0.2, ["z"] = 0.3 },
                    ["contact_body_1"] = "wrist_3_link", ["contact_body_2"] = "gh_x_block", ["depth"] = 0.01,
                }),
            };
    }

    static JsonObject FkAnswer() => new()
    {
        ["pose_stamped"] = new JsonArray(new JsonObject
        {
            ["header"] = new JsonObject { ["frame_id"] = "base" },
            ["pose"] = new JsonObject
            {
                ["position"] = new JsonObject { ["x"] = 0.5, ["y"] = 0, ["z"] = 0.4 },
                ["orientation"] = new JsonObject { ["x"] = 0, ["y"] = 0, ["z"] = 0, ["w"] = 1 },
            },
        }),
        ["fk_link_names"] = new JsonArray("tool0"),
        ["error_code"] = new JsonObject { ["val"] = 1 },
    };

    static JsonObject RelayAnswer(string id, JsonNode? values) => new()
    {
        ["op"] = "publish", ["topic"] = MoveIt.RelayResponseTopic,
        ["msg"] = new JsonObject { ["data"] = new JsonObject { ["id"] = id, ["result"] = true, ["values"] = values }.ToJsonString() },
    };

    /// <summary>
    /// A bridge whose /rosapi/services lists MoveIt's services from the <paramref name="readyAfter"/>-th call on, that
    /// answers check_state_validity and compute_fk by call_service, and, with <paramref name="relay"/>, the DDU MoveIt
    /// relay's ping, checks (single and batch) and FK on its topics.
    /// </summary>
    static Func<JsonObject, IEnumerable<JsonObject>> MoveItBridge(int readyAfter = 1, FakeRelay? relay = null)
    {
        int calls = 0;
        return op =>
        {
            if ((string?)op["op"] == "publish" && (string?)op["topic"] == MoveIt.RelayRequestTopic)
            {
                if (relay is null || relay.Silent) return [];
                var request = JsonNode.Parse((string)op["msg"]!["data"]!)!;
                string id = (string)request["id"]!;
                Interlocked.Increment(ref relay.Requests);
                if (relay.Unanswered is not null && (string?)request["service"] == relay.Unanswered) return [];
                switch ((string?)request["service"])
                {
                    case "ping":
                        return [RelayAnswer(id, new JsonObject { ["services"] = new JsonArray(MoveIt.RelayedServices.Select(x => (JsonNode?)x).ToArray()) })];
                    case MoveIt.CheckState when request["batch"] is JsonArray batch:
                        Interlocked.Increment(ref relay.Batches);
                        return [RelayAnswer(id, new JsonArray(batch.Select(r => (JsonNode?)CheckAnswer(r)).ToArray()))];
                    case MoveIt.CheckState:
                        return [RelayAnswer(id, CheckAnswer(request["args"]))];
                    case MoveIt.ComputeFk:
                        return [RelayAnswer(id, FkAnswer())];
                    default:
                        return [];
                }
            }
            if ((string?)op["op"] == "call_service" && (string?)op["service"] is MoveIt.CheckState or MoveIt.ComputeFk)
                return [new JsonObject
                {
                    ["op"] = "service_response", ["id"] = (string?)op["id"], ["result"] = true,
                    ["values"] = (string?)op["service"] == MoveIt.CheckState ? CheckAnswer(op["args"]) : FkAnswer(),
                }];
            if ((string?)op["op"] != "call_service" || (string?)op["service"] != "/rosapi/services") return [];
            bool ready = Interlocked.Increment(ref calls) >= readyAfter;
            var services = new JsonArray(ready ? MoveIt.RequiredServices.Select(s => (JsonNode?)s).ToArray() : [(JsonNode?)"/rosapi/services"]);
            return [new JsonObject { ["op"] = "service_response", ["id"] = (string?)op["id"], ["result"] = true, ["values"] = new JsonObject { ["services"] = services } }];
        };
    }

    static async Task Until(Func<bool> condition, int timeoutMs = 8000, RosSession? session = null)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > end)
                throw new AssertionException("condition not met in time" + (session is null ? "" : $"; {session.State}: {session.Status}; log: {string.Join(" | ", session.RecentLog.TakeLast(6))}"));
            await Task.Delay(20);
        }
    }

    static JsonObject JointStates(double first) => new()
    {
        ["op"] = "publish", ["topic"] = "/joint_states",
        ["msg"] = new JsonObject
        {
            ["name"] = new JsonArray("shoulder_pan_joint", "shoulder_lift_joint", "elbow_joint", "wrist_1_joint", "wrist_2_joint", "wrist_3_joint", "egh_finger_left_joint"),
            ["position"] = new JsonArray(first, 2, 3, 4, 5, 6, 0.039),
        },
    };

    [Test]
    public async Task Session_UsesARunningBridge_WaitsForMoveIt_AndReconnects()
    {
        await using var bridge = new FakeRosbridge(MoveItBridge(readyAfter: 3, new FakeRelay()));
        var host = new FakeHost(Ready);
        using var session = new RosSession(new RosProfile("sim", bridge.Uri, 20), host);
        int changes = 0;
        session.Changed += () => Interlocked.Increment(ref changes);
        session.Start();
        await Until(() => session.IsReady, session: session);
        Assert.Equal(0, host.Starts, "a bridge already answered: nothing started");
        Assert.False(session.StartedEnvironment, "not started here");
        Assert.Equal(1, session.Generation, "first connection");
        Assert.True(session.UsesRelay, "the relay answered its ping");
        Assert.True(changes >= 3, "checking, connecting, waiting, ready");

        await bridge.WaitForOpAsync("subscribe");
        await bridge.SendAsync(JointStates(1.5));
        await Until(() => session.LatestJoints is not null, session: session);
        Assert.True(session.LatestJoints!.TryGetArm(out double[] q) && q[0] == 1.5, "joint states kept");

        bridge.Drop();
        await Until(() => session.IsReady && session.Generation == 2, session: session);
        Assert.True(session.RecentLog.Any(l => l.Contains("[Lost]")), "the lost connection was noticed");
        Assert.Equal(2, bridge.Connections, "reconnected");
        Assert.Equal(2, bridge.Count("advertise"), "the relay's request topic is advertised again after the reconnect");
        Assert.True(session.UsesRelay, "and the relay found again");

        session.Stop();
        Assert.Equal(RosSessionState.Off, session.State, "off");
        Assert.Equal(0, host.Stops, "not stopped: it was not started here");
    }

    static readonly IReadOnlyList<double>[] Poses = [[0.5, 2, 3, 4, 5, 6], [1.5, 2, 3, 4, 5, 6], [0.2, 2, 3, 4, 5, 6]];

    static void AssertChecks(StateValidity[] r, string how)
    {
        Assert.Equal(3, r.Length, how + ": three answers");
        Assert.True(r[0].Valid && !r[1].Valid && r[2].Valid, how + ": in the order of the poses");
        Assert.Equal("wrist_3_link – gh_x_block", r[1].Contacts[0].ToString(), how + ": contacts");
    }

    [Test]
    public async Task Relay_CarriesCallsAndBatches_AndIsDroppedWhenItFallsSilent()
    {
        var relay = new FakeRelay();
        await using var bridge = new FakeRosbridge(MoveItBridge(relay: relay));
        using var session = new RosSession(new RosProfile("sim", bridge.Uri, 20), new FakeHost(Ready));
        session.Start();
        await Until(() => session.IsReady, session: session);
        Assert.True(session.UsesRelay, "relay found");

        AssertChecks(await session.CheckManyAsync(Poses), "batch");
        Assert.Equal(1, relay.Batches, "one batch message for three poses");
        Assert.Near(0.5, (await session.FkAsync(Q, ["tool0"]))[0].X, 1e-12, "FK through the relay");
        Assert.Equal(0, bridge.Count("call_service") - CountRosapi(bridge), "no call_service for MoveIt");

        relay.Silent = true;
        await ThrowsAsync<TimeoutException>(() => session.CheckAsync(Poses[0]));
        Assert.False(session.UsesRelay, "a silent relay is dropped");
        AssertChecks(await session.CheckManyAsync(Poses), "after the fallback");
        Assert.True(bridge.Count("call_service") - CountRosapi(bridge) >= 3, "now by call_service");
    }

    [Test]
    public async Task Relay_IsKept_WhenOnlyMoveItIsSlow()
    {
        var relay = new FakeRelay();
        await using var bridge = new FakeRosbridge(MoveItBridge(relay: relay));
        using var session = new RosSession(new RosProfile("sim", bridge.Uri, 20), new FakeHost(Ready));
        session.Start();
        await Until(() => session.UsesRelay && session.IsReady, session: session);

        relay.Unanswered = MoveIt.CheckState;
        await ThrowsAsync<TimeoutException>(() => session.CheckAsync(Poses[0]));
        Assert.True(session.UsesRelay, "the relay answers pings, so it stays in use");
        relay.Unanswered = null;
        AssertChecks(await session.CheckManyAsync(Poses), "afterwards");
        Assert.Equal(0, bridge.Count("call_service") - CountRosapi(bridge), "still no call_service for MoveIt");
    }

    [Test]
    public void PlanTimeout_LeavesChompTimeToGiveUp()
    {
        Assert.Equal(20.0, RosSession.PlanTimeout("ompl", 5).TotalSeconds, "planning time + 15 s");
        Assert.True(RosSession.PlanTimeout("chomp", 5).TotalSeconds >= 60, "CHOMP takes about 36 s to give up");
    }

    static int CountRosapi(FakeRosbridge bridge) => bridge.Received.Count(o => (string?)o["op"] == "call_service" && (string?)o["service"] == "/rosapi/services");

    [Test]
    public async Task WithoutTheRelay_MoveItIsAskedByCallService()
    {
        await using var bridge = new FakeRosbridge(MoveItBridge());
        using var session = new RosSession(new RosProfile("sim", bridge.Uri, 20), new FakeHost(Ready));
        session.Start();
        await Until(() => session.IsReady, 10000, session);
        Assert.False(session.UsesRelay, "no relay");
        Assert.True(session.Status.Contains("without the DDU MoveIt relay"), session.Status);
        AssertChecks(await session.CheckManyAsync(Poses), "call_service");
        Assert.True(bridge.Count("call_service") - CountRosapi(bridge) >= 3, "one call per pose");
    }

    [Test]
    public async Task Session_StartsDduUr10Ros2_WhenNothingAnswers_AndStopsItAgain()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
        FakeRosbridge? bridge = null;
        var process = new FakeProcess();
        var host = new FakeHost(Ready, () => { bridge = new FakeRosbridge(MoveItBridge(relay: new FakeRelay()), port); return process; });
        using (var session = new RosSession(new RosProfile("sim", new Uri($"ws://127.0.0.1:{port}"), 20), host))
        {
            session.Start();
            await Until(() => session.IsReady);
            Assert.Equal(1, host.Starts, "started");
            Assert.True(session.StartedEnvironment, "started here");
            session.Stop();
            Assert.Equal(1, host.Stops, "stopped what it started");
            Assert.False(session.StartedEnvironment, "no longer running");
        }
        if (bridge is not null) await bridge.DisposeAsync();
    }

    [Test]
    public async Task Session_FailsWithTheEnvironmentProblem_AndDoesNotStartAnything()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
        var host = new FakeHost(new RosEnvironmentStatus(19045, true, "3.0.5.0", false, null, "DDU-UR10-ROS2 is not installed"));
        using var session = new RosSession(new RosProfile("sim", new Uri($"ws://127.0.0.1:{port}"), 20), host);
        session.Start();
        await Until(() => session.State == RosSessionState.Failed);
        Assert.Equal("DDU-UR10-ROS2 is not installed", session.Status, "the environment's own words");
        Assert.Equal(0, host.Starts, "nothing started");
        var e = await ThrowsAsync<RosException>(() => session.FkAsync(Q, ["tool0"]));
        Assert.True(e.Message.Contains("not ready"), e.Message);
    }

    [Test]
    public async Task Session_FailsWhenTheStartedProcessEnds()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
        var host = new FakeHost(Ready, () => new FakeProcess { HasExited = true });
        using var session = new RosSession(new RosProfile("sim", new Uri($"ws://127.0.0.1:{port}"), 20), host);
        session.Start();
        await Until(() => session.State == RosSessionState.Failed);
        Assert.True(session.Status.Contains("stopped") && session.Status.Contains("fake start"), session.Status);
        Assert.Equal(1, host.Stops, "cleaned up");
    }

    static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T e) { return e; }
        catch (Exception e) { throw new AssertionException($"expected {typeof(T).Name}, got {e.GetType().Name}: {e.Message}"); }
        throw new AssertionException($"expected {typeof(T).Name}, nothing was thrown");
    }

    // ---- download ----------------------------------------------------------------------------------------------

    /// <summary>Serves a manifest and an archive; the first archive request breaks after half the bytes.</summary>
    sealed class FakeRelease(byte[] archive, string manifest) : HttpMessageHandler
    {
        public int ArchiveRequests;
        public long? LastRangeFrom;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string name = request.RequestUri!.Segments[^1];
            if (name.EndsWith(".json", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) });
            if (!name.EndsWith(".tar.gz", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            int n = Interlocked.Increment(ref ArchiveRequests);
            long from = request.Headers.Range?.Ranges.First().From ?? 0;
            LastRangeFrom = request.Headers.Range is null ? null : from;
            var rest = archive.AsMemory((int)from).ToArray();
            Stream body = n == 1 ? new BreaksAfter(rest, rest.Length / 2) : new MemoryStream(rest);
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(body) };
            return Task.FromResult(response);
        }

        sealed class BreaksAfter(byte[] data, int limit) : MemoryStream(data)
        {
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (Position >= limit) throw new IOException("connection reset");
                return base.Read(buffer, offset, (int)Math.Min(count, limit - Position));
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                await Task.Yield();
                if (Position >= limit) throw new IOException("connection reset");
                return await base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, limit - Position)], ct);
            }
        }
    }

    [Test]
    public void Manifest_IsChecked()
    {
        string sha = new('a', 64);
        var m = RosArchiveManifest.Parse($$"""{"name":"DDU-UR10-ROS2","version":"0.1.0","file":"DDU-UR10-ROS2-0.1.0.tar.gz","size":12,"sha256":"{{sha}}"}""");
        Assert.Equal(12L, m.Size, "size");
        Assert.Throws<FormatException>(() => RosArchiveManifest.Parse($$"""{"name":"Ubuntu","version":"1","file":"x.tar.gz","size":1,"sha256":"{{sha}}"}"""), "other distro");
        Assert.Throws<FormatException>(() => RosArchiveManifest.Parse($$"""{"name":"DDU-UR10-ROS2","version":"1","file":"../x.tar.gz","size":1,"sha256":"{{sha}}"}"""), "path in file name");
        Assert.Throws<FormatException>(() => RosArchiveManifest.Parse("""{"name":"DDU-UR10-ROS2","version":"1","file":"x.tar.gz","size":1,"sha256":"abc"}"""), "not a hash");
    }

    [Test]
    public async Task Download_GoesOnAfterABreak_AndChecksTheHash()
    {
        var archive = new byte[300_000];
        new Random(7).NextBytes(archive);
        string file = $"DDU-UR10-ROS2-{RosInstaller.ExpectedVersion}.tar.gz";
        string sha = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        string manifest = $$"""{"name":"DDU-UR10-ROS2","version":"{{RosInstaller.ExpectedVersion}}","file":"{{file}}","size":{{archive.Length}},"sha256":"{{sha}}"}""";
        string target = Path.Combine(RosInstaller.DownloadFolder, file);
        bool existed = File.Exists(target) || File.Exists(target + ".part");
        if (existed) throw new AssertionException($"{target} exists: this test would overwrite a real download");
        try
        {
            var handler = new FakeRelease(archive, manifest);
            string got = await RosInstaller.DownloadAsync(null, CancellationToken.None, new Uri("https://example.invalid/rel/"), handler);
            Assert.Equal(target, got, "path");
            Assert.Equal(2, handler.ArchiveRequests, "one break, one resume");
            Assert.True(handler.LastRangeFrom > 0, "resumed with a Range header");
            Assert.Equal(sha, await RosInstaller.Sha256Async(got, CancellationToken.None), "complete and intact");

            var damaged = new FakeRelease(archive, manifest.Replace(sha, new string('0', 64)));
            File.Delete(target);
            await ThrowsAsync<InvalidOperationException>(() => RosInstaller.DownloadAsync(null, CancellationToken.None, new Uri("https://example.invalid/rel/"), damaged));
            Assert.False(File.Exists(target) || File.Exists(target + ".part"), "a damaged download is deleted");
        }
        finally
        {
            File.Delete(target);
            File.Delete(target + ".part");
        }
    }
}
