using System.Text.Json;
using DDU.UR10.Core.Agent;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Teleop;
using DDU.UR10.GH.Components.Teleop;
using static DDU.UR10.GH.Components.Agent.Args;

namespace DDU.UR10.GH.Components.Agent;

/// <summary>
/// Robot tools over the UR Teleop session wired into the connector. Moves run in the teleop engine with the
/// controller's limits and speed cap; the user's permission (Off, Confirm, Direct) is checked here before each one.
/// </summary>
internal static class AgentRobotTools
{
    const int ApprovalSeconds = 60;
    const double Deg = Math.PI / 180;

    /// <summary>For tests: answers the Confirm dialog instead of a person (null = show the dialog).</summary>
    internal static Func<string, bool>? TestApprover;

    public static void Register(McpServer s, AgentContext ctx)
    {
        s.Add(new McpTool
        {
            Name = "robot_state",
            Group = "read",
            ReadOnly = true,
            Description = "The robot as UR Teleop sees it: mode (Sim, Rehearse, Real), connection, lock and its reason, joints " +
                          "(deg), TCP pose in the robot base frame (mm; rotation vector in rad like the pendant; and as a plane), " +
                          "speed cap, gripper, whether the controller is connected, and the Access the user set (Read, Edit, " +
                          "Robot (confirm), Robot (direct)). Call it before moving.",
            Handler = (_, _) => Task.FromResult(State(ctx)),
        });

        s.Add(new McpTool
        {
            Name = "robot_move",
            Group = "robot",
            Destructive = true,
            Description = "Moves the arm. Give joints_deg (6 angles: a joint move) or a TCP target in the robot base frame: " +
                          "pose [x, y, z mm, rx, ry, rz rad rotation vector] or plane {origin, x_axis, y_axis} in mm " +
                          "(a straight-line move). speed_mm_s is capped at the session's speed. In Confirm mode the user " +
                          "approves in Rhino first. The cell limits apply; any controller button stops the move. Waits until " +
                          "the move ends and says where the arm is. Give a short reason: the user sees it.",
            InputSchema = """
                {"type":"object","properties":{
                  "joints_deg":{"type":"array","items":{"type":"number"},"minItems":6,"maxItems":6},
                  "pose":{"type":"array","items":{"type":"number"},"minItems":6,"maxItems":6},
                  "plane":{"type":"object","properties":{
                     "origin":{"type":"array","items":{"type":"number"}},
                     "x_axis":{"type":"array","items":{"type":"number"}},
                     "y_axis":{"type":"array","items":{"type":"number"}}},"required":["origin","x_axis","y_axis"]},
                  "speed_mm_s":{"type":"number"},
                  "reason":{"type":"string"}}}
                """,
            Handler = (a, ct) => MoveAsync(ctx, ParseMove(a), Str(a, "reason") ?? "", ct),
        });

        s.Add(new McpTool
        {
            Name = "robot_home",
            Group = "robot",
            Destructive = true,
            Description = "Drives the arm to the cell's home pose (a joint move), like Triangle on the controller.",
            InputSchema = """{"type":"object","properties":{"speed_mm_s":{"type":"number"},"reason":{"type":"string"}}}""",
            Handler = (a, ct) =>
            {
                var t = Teleop(ctx);
                var m = new AgentMove { Joints = (double[])t.Session.Engine.Home.Clone(), SpeedMps = (Num(a, "speed_mm_s") ?? 0) / 1000, Label = "home" };
                return MoveAsync(ctx, m, Str(a, "reason") ?? "", ct);
            },
        });

        s.Add(new McpTool
        {
            Name = "robot_stop",
            Group = "stop",
            Description = "Stops the running agent move now; the arm decelerates and stays. Always allowed.",
            Handler = (_, _) =>
            {
                var session = ctx.Teleop()?.Session;
                if (session is null) return Task.FromResult(McpToolResult.Text("No teleop session: nothing moves."));
                bool was = session.AgentActive;
                session.AgentStop("stopped by the agent");
                return Task.FromResult(McpToolResult.Text(was ? "Stopped." : "No agent move was running."));
            },
        });

        s.Add(new McpTool
        {
            Name = "gripper",
            Group = "robot",
            Destructive = true,
            Description = "Opens or closes the gripper connected to UR Teleop (EGH Gripper). In Confirm mode the user approves first. " +
                          "Waits until it stops and returns the opening in mm.",
            InputSchema = """{"type":"object","properties":{"action":{"type":"string","enum":["open","close"]},"reason":{"type":"string"}},"required":["action"]}""",
            Handler = (a, ct) => GripAsync(ctx, Str(a, "action"), Str(a, "reason") ?? "", ct),
        });
    }

    // ==================================================================== state

    sealed record Live(TeleopSession Session, TeleopHandle Handle);

    static Live Teleop(AgentContext ctx)
    {
        var h = ctx.Teleop() ?? throw new InvalidOperationException(
            "No UR Teleop: the Grasshopper document has none, or several and none is wired to the Agent Connector's Session.");
        var s = h.Session ?? throw new InvalidOperationException("UR Teleop is off: the user sets its Run to true.");
        return new Live(s, h);
    }

    static object TcpJson(Pose tcp)
    {
        var ur = tcp.ToUrPose();
        return new
        {
            pose = new[] { R(ur[0] * 1000, 2), R(ur[1] * 1000, 2), R(ur[2] * 1000, 2), R(ur[3], 5), R(ur[4], 5), R(ur[5], 5) },
            plane = new
            {
                origin = new[] { R(tcp.X * 1000, 2), R(tcp.Y * 1000, 2), R(tcp.Z * 1000, 2) },
                x_axis = new[] { R(tcp.R00, 5), R(tcp.R10, 5), R(tcp.R20, 5) },
                y_axis = new[] { R(tcp.R01, 5), R(tcp.R11, 5), R(tcp.R21, 5) },
                z_axis = new[] { R(tcp.R02, 5), R(tcp.R12, 5), R(tcp.R22, 5) },
            },
        };
    }

    static McpToolResult State(AgentContext ctx)
    {
        var h = ctx.Teleop();
        var session = h?.Session;
        string permission = ctx.Permission().ToString();
        if (session?.Status is not { } st)
            return McpToolResult.Json(new
            {
                connected = false,
                why = h is null ? "No UR Teleop in the Grasshopper document (or several, none wired to the Agent Connector)."
                                : "UR Teleop is off (Run is false) or starting.",
                access = ctx.Access(),
                permission,
            });
        var g = st.Gripper;
        var b = h!.Binding?.Base;
        return McpToolResult.Json(new
        {
            connected = true,
            mode = st.Mode.ToString(),
            cell = st.CellName,
            link = st.LinkState.ToString(),
            link_text = st.LinkText,
            locked = st.Locked,
            robot_problem = st.RobotProblem,
            robot_mode = st.RobotMode,
            safety_mode = st.SafetyMode,
            controller_connected = st.PadConnected,
            waiting_for_arming = st.WaitingForArm || (st.DeadmanRequired && st.WaitingForNeutral),
            motion = st.Motion.ToString(),
            agent_move_running = session.AgentActive,
            speed_cap_mm_s = R(st.Speed * 1000, 1),
            joints_deg = R(st.Q.Select(x => x / Deg), 3),
            home_joints_deg = R(session.Engine.Home.Select(x => x / Deg), 3),
            tcp = TcpJson(st.Tcp),
            tcp_offset_mm = R(session.TcpZ * 1000, 2),
            limits_hit = st.LimitHit,
            gripper = g is null ? null : new { width_mm = R(g.WidthMm, 1), state = g.Message, busy = g.Busy, ready = g.Ready, last = g.LastResult },
            robot_base = b is { } p
                ? (object)new { origin = AgentDocumentTools.P(p.Origin), x_axis = AgentDocumentTools.P(p.XAxis), y_axis = AgentDocumentTools.P(p.YAxis), note = "Robots base plane in Rhino world, mm" }
                : "robot base = Rhino world",
            access = ctx.Access(),
            permission,
        });
    }

    // ==================================================================== moves

    static AgentMove ParseMove(JsonElement a)
    {
        double speed = (Num(a, "speed_mm_s") ?? 0) / 1000;
        string label = Str(a, "reason") ?? "";
        if (Numbers(a, "joints_deg") is { } j)
        {
            if (j.Length != 6 || j.Any(x => !double.IsFinite(x))) throw new ArgumentException("joints_deg needs 6 numbers.");
            return new AgentMove { Joints = j.Select(x => x * Deg).ToArray(), SpeedMps = speed, Label = label };
        }
        if (Numbers(a, "pose") is { } p)
        {
            if (p.Length != 6 || p.Any(x => !double.IsFinite(x))) throw new ArgumentException("pose needs [x, y, z mm, rx, ry, rz rad].");
            return new AgentMove { Tcp = Pose.FromUrPose([p[0] / 1000, p[1] / 1000, p[2] / 1000, p[3], p[4], p[5]]), SpeedMps = speed, Label = label };
        }
        if (Get(a, "plane") is { ValueKind: JsonValueKind.Object } pl)
        {
            double[] V(string n) => Numbers(pl, n) is { Length: 3 } v && v.All(double.IsFinite) ? v : throw new ArgumentException($"plane.{n} needs 3 numbers.");
            var o = V("origin");
            var x = Unit(V("x_axis"));
            var z = Unit(Cross(x, V("y_axis")));
            var y = Cross(z, x);
            return new AgentMove
            {
                Tcp = new Pose(x[0], y[0], z[0], x[1], y[1], z[1], x[2], y[2], z[2], o[0] / 1000, o[1] / 1000, o[2] / 1000),
                SpeedMps = speed,
                Label = label,
            };
        }
        throw new ArgumentException("Give joints_deg, pose or plane.");
    }

    static double[] Cross(double[] a, double[] b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];

    static double[] Unit(double[] v)
    {
        double n = Math.Sqrt(v.Sum(x => x * x));
        if (n < 1e-9) throw new ArgumentException("The plane's axes must not be zero or parallel.");
        return v.Select(x => x / n).ToArray();
    }

    /// <summary>Permission check for a robot action: null = go ahead, else why not.</summary>
    static async Task<string?> PermitAsync(AgentContext ctx, TeleopSession session, string what, string reason)
    {
        switch (ctx.Permission())
        {
            case RobotPermission.Off:
                return $"Robot tools are not allowed: Access is {ctx.Access()}. Only the user changes Access, in Grasshopper.";
            case RobotPermission.Direct:
                return null;
        }
        string mode = session.Mode switch { TeleopMode.Real => "REAL ROBOT", TeleopMode.Rehearse => "Rehearse (simulation)", _ => "Simulation" };
        string text = $"{mode}: the agent wants to {what}." + (reason.Length > 0 ? $"\n\nIts reason: {reason}" : "") +
                      "\n\nThe cell limits and the speed cap apply. Any controller button stops the move.";
        bool ok;
        if (TestApprover is { } test) ok = test(text);
        else ok = await Ui.Run(() => AgentApproval.Ask("Agent Connector: approve", text, ApprovalSeconds), ApprovalSeconds + 30);
        return ok ? null : "The user did not approve it (declined, or no answer within 60 s). Do not retry without asking the user.";
    }

    static string Describe(AgentMove m, TeleopSession session)
    {
        var q = session.Status?.Q;
        double speed = (m.SpeedMps > 0 ? Math.Min(m.SpeedMps, session.Engine.Speed) : session.Engine.Speed) * 1000;
        if (m.Joints is { } j)
        {
            string angles = string.Join(", ", j.Select(x => (x / Deg).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)));
            string far = q is null ? "" : $", largest joint change {j.Select((x, i) => Math.Abs(x - q[i]) / Deg).Max():F1} deg";
            return $"move the joints to [{angles}] deg{far}, at most {speed:F0} mm/s";
        }
        var t = m.Tcp!.Value;
        string dist = q is null ? "" : $", {(UR10Kinematics.Forward(q) * Pose.Translation(0, 0, session.TcpZ)).DistanceTo(t) * 1000:F0} mm away";
        return $"move the TCP in a straight line to x {t.X * 1000:F0}, y {t.Y * 1000:F0}, z {t.Z * 1000:F0} mm{dist}, at most {speed:F0} mm/s";
    }

    static async Task<McpToolResult> MoveAsync(AgentContext ctx, AgentMove move, string reason, CancellationToken ct)
    {
        var live = Teleop(ctx);
        var session = live.Session;
        string? no = await PermitAsync(ctx, session, Describe(move, session), reason);
        if (no is not null) return McpToolResult.Error(no);
        var task = session.AgentMoveAsync(move);
        AgentMoveResult r;
        try
        {
            r = await task.WaitAsync(TimeSpan.FromSeconds(330), ct);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            session.AgentStop(e is TimeoutException ? "no answer from the control loop" : "the agent's request was cancelled");
            r = task.IsCompleted ? task.Result : new AgentMoveResult(true, false, "stopped: no answer from the control loop", null, null, 0);
        }
        var result = new
        {
            started = r.Started,
            reached = r.Reached,
            reason = r.Reason,
            seconds = R(r.Seconds, 2),
            mode = session.Mode.ToString(),
            joints_deg = r.Q is null ? null : R(r.Q.Select(x => x / Deg), 3),
            tcp = r.Tcp is { } t ? TcpJson(t) : null,
        };
        return McpToolResult.Json(result, isError: !r.Reached);
    }

    static async Task<McpToolResult> GripAsync(AgentContext ctx, string? action, string reason, CancellationToken ct)
    {
        var a = action switch
        {
            "open" => GripperAction.Open,
            "close" => GripperAction.Close,
            _ => throw new ArgumentException("action is open or close."),
        };
        var session = Teleop(ctx).Session;
        if (session.Gripper is null) return McpToolResult.Error("No gripper is connected to UR Teleop.");
        string? no = await PermitAsync(ctx, session, $"{action} the gripper", reason);
        if (no is not null) return McpToolResult.Error(no);
        string? refused = session.AgentGrip(a);
        if (refused is not null) return McpToolResult.Error("Gripper refused: " + refused);
        var g = session.Gripper!;
        var until = DateTime.UtcNow.AddSeconds(8);
        await Task.Delay(150, ct);
        while (g.Snapshot.Busy && DateTime.UtcNow < until) await Task.Delay(50, ct);
        var snap = g.Snapshot;
        return McpToolResult.Json(new { action, width_mm = R(snap.WidthMm, 1), state = snap.Message, busy = snap.Busy, last = snap.LastResult },
            isError: snap.Busy);
    }
}
