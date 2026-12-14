using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using DDU.UR10.Core.Agent;
using DDU.UR10.GH.Components.Agent;
using DDU.UR10.GH.Components.Teleop;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;

namespace DDU.UR10.GH.Smoke;

/// <summary>The Agent Connector headless: MCP over HTTP and through the relay, edits with undo, Sim moves per permission.</summary>
internal static partial class Smoke
{
    static HttpClient? agentHttp;
    static int rpcId;

    /// <summary>One JSON-RPC call; pumps Rhino's UI queue meanwhile (the tools run on the UI thread).</summary>
    static JsonNode Rpc(string method, JsonNode? args = null, double seconds = 60)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++rpcId, ["method"] = method };
        if (args is not null) msg["params"] = args;
        var task = agentHttp!.PostAsync("mcp", new StringContent(msg.ToJsonString(), Encoding.UTF8, "application/json"));
        var end = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
        while (!task.IsCompleted && Stopwatch.GetTimestamp() < end) Pump(0.01);
        if (!task.IsCompleted) throw new TimeoutException(method + " did not answer");
        var res = task.Result;
        string body = res.Content.ReadAsStringAsync().Result;
        return JsonNode.Parse(body) ?? throw new InvalidOperationException($"{(int)res.StatusCode}: {body}");
    }

    /// <summary>tools/call: (isError, text of the first content item).</summary>
    static (bool Error, string Text) Call(string tool, JsonObject? args = null, double seconds = 60)
    {
        var r = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args ?? new JsonObject() }, seconds);
        if (r["error"] is { } e) return (true, "rpc error: " + (string?)e["message"]);
        var res = r["result"]!;
        string text = res["content"]?.AsArray().Select(c => (string?)c!["text"]).FirstOrDefault(t => t is not null) ?? "";
        return ((bool?)res["isError"] ?? false, text);
    }

    static JsonNode J(string text) => JsonNode.Parse(text)!;

    static void Agent()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ddu-agent-smoke-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "connector.json");
        Environment.SetEnvironmentVariable("DDU_UR10_AGENT_FILE", file);   // never the user's real connector.json
        AgentConnectorComponent.TestDirectAnswer = () => true;
        var doc = new GH_Document { Enabled = true };
        AgentConnectorComponent? agent = null;
        try
        {
            Console.WriteLine("Agent Connector");
            var cell = Add(doc, new CellComponent());
            var teleop = Add(doc, new TeleopComponent());
            teleop.Params.Input[1].AddSource(cell.Params.Output[0]);
            SetBool(teleop.Params.Input[5], true);
            agent = Add(doc, new AgentConnectorComponent());
            var enable = Add(doc, new GH_BooleanToggle { Value = true });
            agent.Params.Input[0].AddSource(enable);
            agent.Params.Input[1].AddSource(teleop.Params.Output[4]);
            SetText(agent.Params.Input[4], "Direct");
            Solve(doc);
            Pump(1.0);
            Solve(doc);

            var info = AgentConnectorFile.Read();
            Check(info is not null && info.Port is >= 8792 and <= 8799, $"server on 127.0.0.1:{info?.Port}, connector.json written");
            Check(agent.Message == "Direct", "Message says Direct: " + agent.Message);
            Check(agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank,
                "Direct does not colour the component (no warning, no error): " + agent.RuntimeMessageLevel);
            if (info is null) return;
            agentHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{info.Port}/") };
            agentHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", info.Token);

            var init = Rpc("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "smoke", ["version"] = "1" },
            });
            Check((string?)init["result"]?["serverInfo"]?["name"] == "ddu-ur10", "initialize");
            var tools = Rpc("tools/list")["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!).ToList();
            Check(tools.Count == 16, $"16 tools: {string.Join(", ", tools)}");

            // ---- read
            var (rdErr, rd) = Call("rhino_document");
            Console.WriteLine("    rhino_document: " + (rd.Length > 120 ? rd[..120] + "…" : rd).Replace("\n", " "));
            Check(!rdErr || rd.Contains("No Rhino document"), "rhino_document answers");
            var (ghErr, gh) = Call("gh_document");
            var objs = ghErr ? [] : J(gh)["objects"]!.AsArray();
            bool Prot(Guid id) => objs.Any(o => (string?)o!["id"] == id.ToString() && (bool)o["protected"]!);
            Check(!ghErr && objs.Count == 4, $"gh_document lists 4 objects ({objs.Count})");
            Check(Prot(agent.InstanceGuid) && Prot(teleop.InstanceGuid) && Prot(enable.InstanceGuid) && Prot(cell.InstanceGuid),
                "connector, teleop and what feeds them are protected");
            var (stErr, st) = Call("robot_state");
            var state = stErr ? null : J(st);
            Check(state is not null && (string?)state["mode"] == "Simulation" || (string?)state?["mode"] == "Sim",
                $"robot_state: mode {state?["mode"]}, permission {state?["permission"]}");
            Check((string?)state?["permission"] == "Direct", "permission Direct");

            // ---- edit
            var (offErr, offText) = Call("gh_add", new JsonObject { ["name"] = "Number Slider" });
            Check(offErr && offText.Contains("Edit is off"), "Edit off refuses: " + offText);
            SetBool(agent.Params.Input[3], true);
            Solve(doc);
            int undo0 = doc.UndoServer.UndoCount;
            var (aErr, aText) = Call("gh_add", new JsonObject { ["name"] = "Number Slider", ["nickname"] = "agent_x" });
            Check(!aErr, "gh_add Number Slider: " + Short(aText));
            var (bErr, bText) = Call("gh_add", new JsonObject { ["name"] = "Addition", ["category"] = "Maths" });
            Check(!bErr, "gh_add Addition: " + Short(bText));
            if (!aErr && !bErr)
            {
                string slider = (string)J(aText)["id"]!, add = (string)J(bText)["id"]!;
                var c1 = Call("gh_connect", new JsonObject { ["from_id"] = slider, ["to_id"] = add, ["to_input"] = 0 });
                Check(!c1.Error, "gh_connect slider -> Addition.A: " + c1.Text);
                var s1 = Call("gh_set", new JsonObject { ["id"] = slider, ["value"] = 3.5, ["min"] = 0, ["max"] = 10 });
                Check(!s1.Error, "gh_set slider 3.5: " + s1.Text);
                var s2 = Call("gh_set", new JsonObject { ["id"] = add, ["input"] = "B", ["value"] = 2 });
                Check(!s2.Error, "gh_set Addition.B = 2: " + s2.Text);
                var sol = Call("gh_solve");
                Check(!sol.Error, "gh_solve");
                var vb = Call("gh_values", new JsonObject { ["id"] = add, ["param"] = "B", ["side"] = "input" });
                Check(!vb.Error && vb.Text.Contains("\"value\": 2"), "Addition.B holds 2: " + Short(vb.Text));
                var v = Call("gh_values", new JsonObject { ["id"] = add });
                double? result = v.Error ? null : (double?)J(v.Text)["items"]![0]!["value"];
                Check(result == 5.5, $"gh_values Addition = 5.5 ({result})");
                Check(doc.UndoServer.UndoCount == undo0 + 5, $"one undo step per edit ({doc.UndoServer.UndoCount - undo0})");
                doc.Undo();
                var undone = Call("gh_solve");
                var v2 = Call("gh_values", new JsonObject { ["id"] = add });
                double? r2 = v2.Error ? null : (double?)J(v2.Text)["items"]![0]!["value"];
                Check(r2 == 3.5, $"one Ctrl+Z takes back the whole gh_set: Addition = {r2}");

                var p1 = Call("gh_set", new JsonObject { ["id"] = enable.InstanceGuid.ToString(), ["value"] = false });
                Check(p1.Error && p1.Text.Contains("protected"), "the agent cannot switch the connector's Enable: " + p1.Text);
                var p2 = Call("gh_set", new JsonObject { ["id"] = agent.InstanceGuid.ToString(), ["input"] = "Robot", ["value"] = "Direct" });
                Check(p2.Error && p2.Text.Contains("protected"), "nor its Robot permission");
                var p3 = Call("gh_connect", new JsonObject { ["from_id"] = slider, ["to_id"] = teleop.InstanceGuid.ToString(), ["to_input"] = "Run" });
                Check(p3.Error && p3.Text.Contains("protected"), "nor wire into UR Teleop");
                var p4 = Call("gh_add", new JsonObject { ["name"] = "Agent Connector" });
                Check(p4.Error, "nor add another Agent Connector: " + p4.Text);

                var del = Call("gh_delete", new JsonObject { ["ids"] = new JsonArray(slider) });
                Check(!del.Error && doc.FindObject(Guid.Parse(slider), true) is null, "gh_delete");
                doc.Undo();
                Check(doc.FindObject(Guid.Parse(slider), true) is GH_NumberSlider, "Ctrl+Z brings it back");
            }

            // ---- robot, Direct (Sim)
            var home = state?["home_joints_deg"]!.AsArray().Select(x => (double)x!).ToArray() ?? new double[6];
            var target = (double[])home.Clone();
            target[0] += 5;
            var mv = Call("robot_move", new JsonObject
            {
                ["joints_deg"] = new JsonArray(target.Select(x => (JsonNode)x).ToArray()),
                ["speed_mm_s"] = 100,
                ["reason"] = "smoke test",
            }, 90);
            var mj = mv.Error && !mv.Text.StartsWith('{') ? null : J(mv.Text);
            Check(!mv.Error && (bool?)mj?["reached"] == true, "Direct joint move reached: " + Short(mv.Text));
            double q0 = (double?)mj?["joints_deg"]?[0] ?? double.NaN;
            Check(Math.Abs(q0 - target[0]) < 0.05, $"joint 1 at {q0:F3} deg (target {target[0]:F3})");

            double[] pose = mj?["tcp"]?["pose"]?.AsArray().Select(x => (double)x!).ToArray() ?? new double[6];
            pose[2] += 20;
            var lin = Call("robot_move", new JsonObject
            {
                ["pose"] = new JsonArray(pose.Select(x => (JsonNode)x).ToArray()),
                ["reason"] = "up 20 mm",
            }, 90);
            var lj = lin.Text.StartsWith('{') ? J(lin.Text) : null;
            double z = (double?)lj?["tcp"]?["pose"]?[2] ?? double.NaN;
            Check(!lin.Error && Math.Abs(z - pose[2]) < 0.3, $"straight move up 20 mm: z {z:F2} (target {pose[2]:F2})");

            // ---- Confirm
            SetText(agent.Params.Input[4], "Confirm");
            Solve(doc);
            Check(agent.Message == "Confirm" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank, "Confirm: " + agent.Message);
            string? asked = null;
            AgentRobotTools.TestApprover = text => { asked = text; return false; };
            var no = Call("robot_home", new JsonObject { ["reason"] = "back home" });
            Check(no.Error && no.Text.Contains("did not approve"), "Confirm, declined: not moved");
            Check(asked?.Contains("Simulation") == true && asked.Contains("back home"), "the user sees mode and reason");
            AgentRobotTools.TestApprover = _ => true;
            var yes = Call("robot_home", new JsonObject { ["speed_mm_s"] = 200 }, 120);
            Check(!yes.Error && yes.Text.Contains("\"reached\": true"), "Confirm, approved: home reached " + Short(yes.Text));

            // ---- Off, stop, Direct declined, Read off
            SetText(agent.Params.Input[4], "Off");
            Solve(doc);
            var off = Call("robot_move", new JsonObject { ["joints_deg"] = new JsonArray(home.Select(x => (JsonNode)x).ToArray()) });
            Check(off.Error && off.Text.Contains("Off"), "Off refuses moves: " + off.Text);
            Check(!Call("robot_stop").Error, "robot_stop is always allowed");
            Check(agent.Message == "Robot off" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank, "Off: " + agent.Message);

            AgentConnectorComponent.TestDirectAnswer = () => false;
            SetText(agent.Params.Input[4], "Direct");
            Solve(doc);
            Check(agent.Message == "Confirm" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank,
                "Direct declined: works as Confirm, still no colour: " + agent.Message);
            AgentRobotTools.TestApprover = _ => false;
            Check(Call("robot_home").Text.Contains("did not approve"), "and asks before each move");

            SetBool(agent.Params.Input[2], false);
            Solve(doc);
            var ro = Call("gh_document");
            Check(ro.Error && ro.Text.Contains("Read is off"), "Read off: " + ro.Text);
            SetBool(agent.Params.Input[2], true);
            Solve(doc);

            // ---- relay
            Relay(info);

            // ---- log, switch off
            Solve(doc);
            Check(Out(agent, 1).Count > 10, $"log lists the calls ({Out(agent, 1).Count})");
            string status = Out(agent, 0) is [GH_String s] ? s.Value : "";
            Check(status.Contains("smoke 1"), "status names the client");
            Console.WriteLine("    " + status.Replace("\n", "\n    "));
            enable.Value = false;
            enable.ExpireSolution(false);
            Solve(doc);
            bool closed;
            try
            {
                using var probe = new System.Net.Sockets.TcpClient();
                probe.Connect("127.0.0.1", info.Port);
                closed = false;
            }
            catch (System.Net.Sockets.SocketException)
            {
                closed = true;
            }
            Check(closed && agent.Message == "Off", "Enable false closes the port");
        }
        finally
        {
            AgentRobotTools.TestApprover = null;
            AgentConnectorComponent.TestDirectAnswer = null;
            agentHttp?.Dispose();
            agentHttp = null;
            teleopStop(doc);
            doc.Dispose();
            Environment.SetEnvironmentVariable("DDU_UR10_AGENT_FILE", null);
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    static void teleopStop(GH_Document doc)
    {
        foreach (var o in doc.Objects.OfType<IGH_Component>().ToList()) doc.RemoveObject(o, false);
    }

    static string Short(string s)
    {
        s = s.Replace("\r", "").Replace("\n", " ");
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        return s.Length > 160 ? s[..160] + "…" : s;
    }

    /// <summary>The stdio relay against the running connector, as Claude Desktop starts it.</summary>
    static void Relay(AgentConnectorInfo info)
    {
        string exe = Path.Combine(Path.GetDirectoryName(typeof(AgentConnectorComponent).Assembly.Location)!, "DDU.UR10.AgentRelay.exe");
        if (!File.Exists(exe))
        {
            Check(false, "relay built next to the .gha: " + exe);
            return;
        }
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        using var p = Process.Start(psi)!;
        string? Line()
        {
            var t = p.StandardOutput.ReadLineAsync();
            var end = Stopwatch.GetTimestamp() + 20 * Stopwatch.Frequency;
            while (!t.IsCompleted && Stopwatch.GetTimestamp() < end) Pump(0.01);
            return t.IsCompleted ? t.Result : null;
        }
        p.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"relay-smoke","version":"1"}}}""");
        p.StandardInput.Flush();
        string? i = Line();
        p.StandardInput.WriteLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        p.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"robot_state","arguments":{}}}""");
        p.StandardInput.Flush();
        string? r = Line();
        Check(i?.Contains("ddu-ur10") == true && r?.Contains("Simulation") == true || r?.Contains("Sim") == true,
            "relay: initialize and robot_state over stdio");
        p.StandardInput.Close();
        Check(p.WaitForExit(5000), "relay exits with its client");
    }
}
