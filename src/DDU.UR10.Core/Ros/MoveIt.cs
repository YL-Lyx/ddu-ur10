using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DDU.UR10.Core.Kinematics;

namespace DDU.UR10.Core.Ros;

/// <summary>A pose MoveIt could not reach or a call MoveIt refused, with MoveIt's error code.</summary>
public sealed record MoveItResult(int Code, string Message)
{
    public bool Success => Code == 1;
    public override string ToString() => Success ? "success" : Message;
}

/// <summary>Inverse kinematics: the six arm joints (radians, plugin order) when <see cref="Result"/> succeeded.</summary>
public sealed record IkSolution(MoveItResult Result, double[]? Joints);

/// <summary>Two bodies that touch or overlap. Position in metres in the robot base frame (<c>base</c>).</summary>
public sealed record RosContact(string Body1, string Body2, double X, double Y, double Z, double Depth)
{
    public override string ToString() => $"{Body1} – {Body2}";
}

/// <summary>check_state_validity: valid, or the contacts that make the state invalid.</summary>
public sealed record StateValidity(bool Valid, RosContact[] Contacts, string[] Problems);

/// <summary>A planned joint path: points in plugin joint order (radians) with times from the start (seconds).</summary>
public sealed record PlannedPath(MoveItResult Result, double[][] Points, double[] Times, double PlanningTime)
{
    public double Duration => Times.Length == 0 ? 0 : Times[^1];
}

/// <summary>One planning pipeline of move_group and the planner ids it offers.</summary>
public sealed record PlannerPipeline(string PipelineId, string Name, string[] PlannerIds);

/// <summary>
/// A collision object for MoveIt's planning scene, in metres in the robot base frame (<c>base</c> = Rhino world).
/// Meshes: <see cref="Vertices"/> as x, y, z triples and <see cref="Triangles"/> as index triples.
/// Boxes: one <see cref="RosBox"/> each.
/// </summary>
public sealed record RosCollisionObject(string Id, double[] Vertices, int[] Triangles, RosBox[] Boxes)
{
    public int TriangleCount => Triangles.Length / 3;
}

/// <summary>A box: full side lengths (metres) and the pose of its centre in <c>base</c>.</summary>
public sealed record RosBox(double SizeX, double SizeY, double SizeZ, Pose Centre);

/// <summary>
/// Requests to MoveIt's move_group services (moveit_msgs, ROS 2 Jazzy) as rosbridge JSON, and their answers.
/// Poses are sent in the frame <c>base</c> (the controller's Base, Rhino's world in this plugin) and IK is solved for
/// <c>tool0</c> (the flange): the caller moves the TCP target back to the flange, so any Robots tool works.
/// </summary>
public static class MoveIt
{
    public const string ArmGroup = "ur_manipulator";
    public const string BaseFrame = "base";
    public const string FlangeLink = "tool0";
    public const string GripperTcpLink = "egh_tcp";

    /// <summary>Flange to the EGH's TCP (egh_tcp) along the flange z, metres; the same as the plugin's default.</summary>
    public const double GripperTcpZ = 0.1875;

    public const string ComputeFk = "/compute_fk", ComputeFkType = "moveit_msgs/srv/GetPositionFK";
    public const string ComputeIk = "/compute_ik", ComputeIkType = "moveit_msgs/srv/GetPositionIK";
    public const string CheckState = "/check_state_validity", CheckStateType = "moveit_msgs/srv/GetStateValidity";
    public const string Plan = "/plan_kinematic_path", PlanType = "moveit_msgs/srv/GetMotionPlan";
    public const string ApplyScene = "/apply_planning_scene", ApplySceneType = "moveit_msgs/srv/ApplyPlanningScene";
    public const string QueryPlanners = "/query_planner_interface", QueryPlannersType = "moveit_msgs/srv/QueryPlannerInterfaces";

    /// <summary>The services the plugin's ROS components need; "ready" means all of them exist.</summary>
    public static readonly string[] RequiredServices = [ComputeFk, ComputeIk, CheckState, Plan, ApplyScene];

    /// <summary>
    /// The DDU MoveIt relay (ddu_ur10_ros2/scripts/ddu_moveit_relay in DDU-UR10-ROS2): the same services over two
    /// std_msgs/String topics, with service clients kept open. rosbridge's call_service makes a new client per call
    /// and waits for DDS discovery each time (8 to 400 ms); through the relay a call costs a few ms, and a batch of
    /// state checks is one message each way.
    /// </summary>
    public const string RelayRequestTopic = "/ddu/moveit/request", RelayResponseTopic = "/ddu/moveit/response";
    public const string RelayMessageType = "std_msgs/msg/String";
    public static readonly string[] RelayedServices = [ComputeFk, ComputeIk, CheckState, Plan, ApplyScene, QueryPlanners];

    // ---- requests ----------------------------------------------------------------------------------------------

    static JsonArray Array<T>(IEnumerable<T> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    /// <summary>A moveit_msgs/RobotState with the six arm joints (plugin order).</summary>
    public static JsonObject RobotState(IReadOnlyList<double> arm)
    {
        if (arm.Count != 6) throw new ArgumentException("six arm joints", nameof(arm));
        return new JsonObject
        {
            ["joint_state"] = new JsonObject
            {
                ["name"] = Array(RosJointState.ArmJoints),
                ["position"] = Array(arm),
            },
            ["is_diff"] = true,
        };
    }

    /// <summary>GetPositionFK: poses of <paramref name="links"/> in <see cref="BaseFrame"/>.</summary>
    public static JsonObject FkRequest(IReadOnlyList<double> arm, IEnumerable<string> links) => new()
    {
        ["header"] = new JsonObject { ["frame_id"] = BaseFrame },
        ["fk_link_names"] = Array(links),
        ["robot_state"] = RobotState(arm),
    };

    /// <summary>GetPositionIK for the flange (<see cref="FlangeLink"/>) at <paramref name="flange"/> in base.</summary>
    public static JsonObject IkRequest(in Pose flange, IReadOnlyList<double> seed, bool avoidCollisions, double timeoutSeconds) => new()
    {
        ["ik_request"] = new JsonObject
        {
            ["group_name"] = ArmGroup,
            ["robot_state"] = RobotState(seed),
            ["avoid_collisions"] = avoidCollisions,
            ["ik_link_name"] = FlangeLink,
            ["pose_stamped"] = new JsonObject
            {
                ["header"] = new JsonObject { ["frame_id"] = BaseFrame },
                ["pose"] = RosGeometry.PoseToMsg(flange),
            },
            ["timeout"] = Duration(timeoutSeconds),
        },
    };

    /// <summary>GetStateValidity for the arm joints, against the current planning scene.</summary>
    public static JsonObject CheckRequest(IReadOnlyList<double> arm) => new()
    {
        ["robot_state"] = RobotState(arm),
        ["group_name"] = ArmGroup,
    };

    /// <summary>
    /// GetMotionPlan from <paramref name="start"/> to the joint goal <paramref name="goal"/> (both plugin order).
    /// <paramref name="pipeline"/> e.g. "ompl", "pilz_industrial_motion_planner", "chomp", "stomp";
    /// <paramref name="planner"/> e.g. "" (pipeline default), "PTP", "LIN".
    /// </summary>
    public static JsonObject PlanRequest(IReadOnlyList<double> start, IReadOnlyList<double> goal, string pipeline, string planner,
        double planningSeconds, double velocityScale = 1, double accelerationScale = 1, double tolerance = 1e-4)
    {
        if (goal.Count != 6) throw new ArgumentException("six goal joints", nameof(goal));
        var constraints = new JsonArray();
        for (int j = 0; j < 6; j++)
            constraints.Add(new JsonObject
            {
                ["joint_name"] = RosJointState.ArmJoints[j],
                ["position"] = goal[j],
                ["tolerance_above"] = tolerance,
                ["tolerance_below"] = tolerance,
                ["weight"] = 1.0,
            });
        return new JsonObject
        {
            ["motion_plan_request"] = new JsonObject
            {
                ["start_state"] = RobotState(start),
                ["goal_constraints"] = new JsonArray(new JsonObject { ["joint_constraints"] = constraints }),
                ["pipeline_id"] = pipeline,
                ["planner_id"] = planner,
                ["group_name"] = ArmGroup,
                ["num_planning_attempts"] = 1,
                ["allowed_planning_time"] = planningSeconds,
                ["max_velocity_scaling_factor"] = velocityScale,
                ["max_acceleration_scaling_factor"] = accelerationScale,
            },
        };
    }

    /// <summary>
    /// ApplyPlanningScene as a diff: removes <paramref name="remove"/> (ids) and adds or replaces <paramref name="add"/>.
    /// </summary>
    public static JsonObject SceneRequest(IEnumerable<string> remove, IEnumerable<RosCollisionObject> add)
    {
        var objects = new JsonArray();
        foreach (string id in remove)
            objects.Add(new JsonObject
            {
                ["header"] = new JsonObject { ["frame_id"] = BaseFrame },
                ["id"] = id,
                ["operation"] = 1,   // REMOVE
            });
        foreach (var o in add) objects.Add(CollisionObject(o));
        return new JsonObject
        {
            ["scene"] = new JsonObject
            {
                ["is_diff"] = true,
                ["robot_state"] = new JsonObject { ["is_diff"] = true },
                ["world"] = new JsonObject { ["collision_objects"] = objects },
            },
        };
    }

    static JsonObject CollisionObject(RosCollisionObject o)
    {
        if (o.Vertices.Length % 3 != 0 || o.Triangles.Length % 3 != 0) throw new ArgumentException($"{o.Id}: vertices and triangles come in threes");
        var meshes = new JsonArray();
        var meshPoses = new JsonArray();
        if (o.Triangles.Length > 0)
        {
            var triangles = new JsonArray();
            for (int i = 0; i < o.Triangles.Length; i += 3)
                triangles.Add(new JsonObject { ["vertex_indices"] = Array(new[] { o.Triangles[i], o.Triangles[i + 1], o.Triangles[i + 2] }) });
            var vertices = new JsonArray();
            for (int i = 0; i < o.Vertices.Length; i += 3)
                vertices.Add(new JsonObject { ["x"] = o.Vertices[i], ["y"] = o.Vertices[i + 1], ["z"] = o.Vertices[i + 2] });
            meshes.Add(new JsonObject { ["triangles"] = triangles, ["vertices"] = vertices });
            meshPoses.Add(RosGeometry.PoseToMsg(Pose.Identity));
        }
        var primitives = new JsonArray();
        var primitivePoses = new JsonArray();
        foreach (var b in o.Boxes)
        {
            primitives.Add(new JsonObject { ["type"] = 1, ["dimensions"] = Array(new[] { b.SizeX, b.SizeY, b.SizeZ }) });   // BOX
            primitivePoses.Add(RosGeometry.PoseToMsg(b.Centre));
        }
        return new JsonObject
        {
            ["header"] = new JsonObject { ["frame_id"] = BaseFrame },
            ["pose"] = RosGeometry.PoseToMsg(Pose.Identity),
            ["id"] = o.Id,
            ["meshes"] = meshes,
            ["mesh_poses"] = meshPoses,
            ["primitives"] = primitives,
            ["primitive_poses"] = primitivePoses,
            ["operation"] = 0,   // ADD (replaces an object with the same id)
        };
    }

    static JsonObject Duration(double seconds)
    {
        long sec = (long)Math.Floor(seconds);
        return new JsonObject { ["sec"] = sec, ["nanosec"] = (long)Math.Round((seconds - sec) * 1e9) };
    }

    // ---- answers -----------------------------------------------------------------------------------------------

    /// <summary>moveit_msgs/MoveItErrorCodes with a readable message (MoveIt's own if it sent one).</summary>
    public static MoveItResult ParseError(JsonElement errorCode)
    {
        int code = errorCode.GetProperty("val").GetInt32();
        string message = errorCode.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        return new MoveItResult(code, code == 1 ? "success" : message.Length > 0 ? $"{Describe(code)}: {message}" : Describe(code));
    }

    public static Pose[] ParseFk(JsonElement values)
    {
        var r = ParseError(values.GetProperty("error_code"));
        if (!r.Success) throw new RosException("compute_fk: " + r.Message);
        return values.GetProperty("pose_stamped").EnumerateArray().Select(ps => RosGeometry.PoseFromMsg(ps.GetProperty("pose"))).ToArray();
    }

    public static IkSolution ParseIk(JsonElement values)
    {
        var r = ParseError(values.GetProperty("error_code"));
        if (!r.Success) return new IkSolution(r, null);
        var js = RosJointState.Parse(values.GetProperty("solution").GetProperty("joint_state"));
        return js.TryGetArm(out double[] q)
            ? new IkSolution(r, q)
            : new IkSolution(new MoveItResult(-17, "the IK answer has no arm joints"), null);
    }

    public static StateValidity ParseCheck(JsonElement values)
    {
        bool valid = values.GetProperty("valid").GetBoolean();
        var contacts = new List<RosContact>();
        if (values.TryGetProperty("contacts", out var cs))
            foreach (var c in cs.EnumerateArray())
            {
                var p = c.GetProperty("position");
                string frame = c.TryGetProperty("header", out var h) && h.TryGetProperty("frame_id", out var f) ? f.GetString() ?? "" : "";
                var at = Pose.Translation(p.GetProperty("x").GetDouble(), p.GetProperty("y").GetDouble(), p.GetProperty("z").GetDouble());
                // MoveIt reports contacts in the planning frame (the model root, "world" = base_link here), not in base.
                if (frame != BaseFrame) at = RosGeometry.BaseFromBaseLink(at);
                contacts.Add(new RosContact(c.GetProperty("contact_body_1").GetString() ?? "", c.GetProperty("contact_body_2").GetString() ?? "",
                    at.X, at.Y, at.Z, c.TryGetProperty("depth", out var d) ? d.GetDouble() : 0));
            }
        var problems = new List<string>();
        if (values.TryGetProperty("constraint_result", out var cr))
            foreach (var r in cr.EnumerateArray())
                if (r.TryGetProperty("result", out var ok) && ok.ValueKind == JsonValueKind.False)
                    problems.Add("violates a constraint");
        if (!valid && contacts.Count == 0 && problems.Count == 0) problems.Add("outside the joint limits or another problem MoveIt does not name");
        return new StateValidity(valid, [.. contacts], [.. problems]);
    }

    public static PlannedPath ParsePlan(JsonElement values)
    {
        var response = values.GetProperty("motion_plan_response");
        var r = ParseError(response.GetProperty("error_code"));
        double planningTime = response.TryGetProperty("planning_time", out var pt) ? pt.GetDouble() : 0;
        if (!r.Success) return new PlannedPath(r, [], [], planningTime);
        var jt = response.GetProperty("trajectory").GetProperty("joint_trajectory");
        string[] names = jt.GetProperty("joint_names").EnumerateArray().Select(n => n.GetString() ?? "").ToArray();
        int[] index = new int[6];
        for (int j = 0; j < 6; j++)
        {
            string want = RosJointState.ArmJoints[j];
            index[j] = System.Array.FindIndex(names, n => n == want || n.EndsWith("_" + want, StringComparison.Ordinal));
            if (index[j] < 0) return new PlannedPath(new MoveItResult(-17, $"the plan has no {want}"), [], [], planningTime);
        }
        var points = new List<double[]>();
        var times = new List<double>();
        foreach (var p in jt.GetProperty("points").EnumerateArray())
        {
            double[] all = p.GetProperty("positions").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            points.Add(index.Select(i => all[i]).ToArray());
            var t = p.GetProperty("time_from_start");
            times.Add(t.GetProperty("sec").GetDouble() + t.GetProperty("nanosec").GetDouble() * 1e-9);
        }
        return new PlannedPath(r, [.. points], [.. times], planningTime);
    }

    public static bool ParseSceneApplied(JsonElement values) => values.GetProperty("success").GetBoolean();

    public static PlannerPipeline[] ParsePlanners(JsonElement values) =>
        values.GetProperty("planner_interfaces").EnumerateArray().Select(p => new PlannerPipeline(
            p.GetProperty("pipeline_id").GetString() ?? "",
            p.GetProperty("name").GetString() ?? "",
            p.GetProperty("planner_ids").EnumerateArray().Select(x => x.GetString() ?? "").ToArray())).ToArray();

    /// <summary>moveit_msgs/MoveItErrorCodes in words.</summary>
    public static string Describe(int code) => code switch
    {
        1 => "success",
        99999 => "failure",
        -1 => "failure",
        -2 => "no path found",
        -3 => "the path is not valid",
        -4 => "the path was invalidated by a change in the scene",
        -5 => "control failed",
        -6 => "no sensor data",
        -7 => "timed out",
        -8 => "preempted",
        -10 => "the start pose is in collision",
        -11 => "the start pose violates the path constraints",
        -12 => "the goal pose is in collision",
        -13 => "the goal violates the path constraints",
        -14 => "the goal constraints are violated",
        -15 => "unknown planning group",
        -16 => "invalid goal constraints",
        -17 => "invalid robot state",
        -18 => "unknown link",
        -19 => "unknown object",
        -21 => "frame transform failed",
        -22 => "collision checking is not available",
        -23 => "the robot state is stale",
        -24 => "the sensor data is stale",
        -25 => "communication failure",
        -26 => "the start pose is not valid (joint limits or collision)",
        -27 => "the goal pose is not valid (joint limits or collision)",
        -28 => "unrecognised goal type",
        -29 => "the planner crashed",
        -30 => "aborted",
        -31 => "no IK solution (out of reach, or every solution collides)",
        _ => "MoveIt error " + code.ToString(CultureInfo.InvariantCulture),
    };
}

/// <summary>Joint-space paths.</summary>
public static class JointPath
{
    /// <summary>
    /// Indices of the points to keep so that straight joint-space segments between them (what a UR movej does)
    /// stay within <paramref name="tolerance"/> radians of every dropped point (Ramer–Douglas–Peucker in joint space).
    /// Always keeps the first and the last point.
    /// </summary>
    public static int[] Simplify(IReadOnlyList<double[]> points, double tolerance)
    {
        if (points.Count <= 2) return Enumerable.Range(0, points.Count).ToArray();
        var keep = new bool[points.Count];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int A, int B)>();
        stack.Push((0, points.Count - 1));
        while (stack.Count > 0)
        {
            var (a, b) = stack.Pop();
            int worst = -1;
            double worstDistance = tolerance;
            for (int i = a + 1; i < b; i++)
            {
                double d = DistanceToSegment(points[i], points[a], points[b]);
                if (d > worstDistance) { worstDistance = d; worst = i; }
            }
            if (worst < 0) continue;
            keep[worst] = true;
            stack.Push((a, worst));
            stack.Push((worst, b));
        }
        return Enumerable.Range(0, points.Count).Where(i => keep[i]).ToArray();
    }

    /// <summary>Euclidean distance in joint space from <paramref name="p"/> to the segment a–b.</summary>
    public static double DistanceToSegment(double[] p, double[] a, double[] b)
    {
        double ab2 = 0, apab = 0;
        for (int j = 0; j < p.Length; j++)
        {
            double ab = b[j] - a[j];
            ab2 += ab * ab;
            apab += (p[j] - a[j]) * ab;
        }
        double t = ab2 < 1e-18 ? 0 : Math.Clamp(apab / ab2, 0, 1);
        double d2 = 0;
        for (int j = 0; j < p.Length; j++)
        {
            double e = p[j] - (a[j] + t * (b[j] - a[j]));
            d2 += e * e;
        }
        return Math.Sqrt(d2);
    }

    /// <summary>Largest single-joint difference, radians.</summary>
    /// <summary>Joint step between the poses checked along a straight joint move (radians, largest joint).</summary>
    public const double CheckStep = 0.02;

    /// <summary>
    /// <see cref="Simplify"/>, then checks the straight joint moves between the kept points with
    /// <paramref name="valid"/> (one call per round, a pose every <see cref="CheckStep"/> rad). Where a move is not
    /// valid, the path point farthest from it is kept too, and the moves are checked again. Neighbouring path points
    /// count as valid: the planner checked its own steps. Returns the kept indices and how many were added; every
    /// point when ten rounds do not settle it.
    /// </summary>
    public static async Task<(int[] Kept, int Added)> SimplifyCheckedAsync(IReadOnlyList<double[]> points, double tolerance,
        Func<IReadOnlyList<double[]>, CancellationToken, Task<bool[]>> valid, CancellationToken ct = default)
    {
        int[] simple = Simplify(points, tolerance);
        var kept = new SortedSet<int>(simple);
        for (int round = 0; round < 10; round++)
        {
            int[] list = [.. kept];
            var samples = new List<double[]>();
            var owner = new List<int>();
            for (int k = 0; k + 1 < list.Length; k++)
            {
                int a = list[k], b = list[k + 1];
                if (b == a + 1) continue;
                int n = Math.Max(2, (int)Math.Ceiling(MaxJointDelta(points[a], points[b]) / CheckStep));
                for (int s = 1; s < n; s++)
                {
                    double t = s / (double)n;
                    samples.Add(points[a].Zip(points[b], (x, y) => x + (y - x) * t).ToArray());
                    owner.Add(k);
                }
            }
            if (samples.Count == 0) return (list, list.Length - simple.Length);
            bool[] ok = await valid(samples, ct).ConfigureAwait(false);
            if (ok.Length != samples.Count) throw new InvalidOperationException($"{ok.Length} answers for {samples.Count} poses");
            var bad = new SortedSet<int>();
            for (int i = 0; i < ok.Length; i++) if (!ok[i]) bad.Add(owner[i]);
            if (bad.Count == 0) return (list, list.Length - simple.Length);
            foreach (int k in bad)
            {
                int a = list[k], b = list[k + 1], far = a + 1;
                double best = -1;
                for (int i = a + 1; i < b; i++)
                {
                    double d = DistanceToSegment(points[i], points[a], points[b]);
                    if (d > best) { best = d; far = i; }
                }
                kept.Add(far);
            }
        }
        return (Enumerable.Range(0, points.Count).ToArray(), points.Count - simple.Length);
    }

    public static double MaxJointDelta(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        double m = 0;
        for (int j = 0; j < Math.Min(a.Count, b.Count); j++) m = Math.Max(m, Math.Abs(a[j] - b[j]));
        return m;
    }
}
