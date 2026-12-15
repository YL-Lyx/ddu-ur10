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
        string? previousFile = Environment.GetEnvironmentVariable("DDU_UR10_AGENT_FILE");
        Environment.SetEnvironmentVariable("DDU_UR10_AGENT_FILE", file);   // never the user's real agent folder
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
            agent = Add(doc, new AgentConnectorComponent());   // as dropped from the toolbar: nothing wired
            Pump(0.3);
            Solve(doc);
            Pump(1.0);
            Solve(doc);

            var access = agent.Params.Input[0].Sources.OfType<GH_ValueList>().SingleOrDefault();
            Check(access is not null && access.NickName == "Access" && access.FirstSelectedItem.Name == "Read"
                  && access.ListItems.Select(i => i.Name).SequenceEqual(AgentConnectorComponent.Levels),
                "placed: an Access list (Read, Edit, Robot (confirm), Robot (direct)) is created and wired, Read selected");
            string status0 = Out(agent, 0) is [GH_String s0] ? s0.Value : "";
            Check(agent.Params.Input[1].SourceCount == 0 && status0.Contains("UR Teleop Sim") && status0.Contains("found in this document"),
                "UR Teleop found without a wire: " + status0.Split('\n').FirstOrDefault(l => l.StartsWith("Robot")));
            var info = AgentConnectorFile.Read();
            Check(info is not null && info.Port is >= 8792 and <= 8799, $"runs at once: 127.0.0.1:{info?.Port}, connector.json written");
            Check(agent.Message == "Read" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank, "Message Read, no colour: " + agent.Message);
            Check(File.Exists(Path.Combine(dir, "relay", AgentSetup.RelayExe)), "relay copied to the stable folder");
            if (info is null || access is null) return;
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

            void Level(int i)
            {
                access.SelectItem(i);
                access.ExpireSolution(false);
                Solve(doc);
            }

            // ---- Read
            var (rdErr, rd) = Call("rhino_document");
            Console.WriteLine("    rhino_document: " + (rd.Length > 120 ? rd[..120] + "…" : rd).Replace("\n", " "));
            Check(!rdErr || rd.Contains("No Rhino document"), "rhino_document answers");
            var (ghErr, gh) = Call("gh_document");
            var objs = ghErr ? [] : J(gh)["objects"]!.AsArray();
            bool Prot(Guid id) => objs.Any(o => (string?)o!["id"] == id.ToString() && (bool)o["protected"]!);
            Check(!ghErr && objs.Count == 4, $"gh_document lists 4 objects ({objs.Count})");
            Check(Prot(agent.InstanceGuid) && Prot(access.InstanceGuid) && Prot(teleop.InstanceGuid) && Prot(cell.InstanceGuid),
                "connector, its Access list, teleop and what feeds it are protected");
            var (stErr, st) = Call("robot_state");
            var state = stErr ? null : J(st);
            Check((string?)state?["mode"] is "Sim" or "Simulation" && (string?)state?["access"] == "Read",
                $"robot_state: mode {state?["mode"]}, access {state?["access"]}");
            var home = state?["home_joints_deg"]!.AsArray().Select(x => (double)x!).ToArray() ?? new double[6];
            var readMove = Call("robot_home");
            Check(readMove.Error && readMove.Text.Contains("Access is Read"), "Read refuses moves: " + readMove.Text);

            // ---- Edit
            var (offErr, offText) = Call("gh_add", new JsonObject { ["name"] = "Number Slider" });
            Check(offErr && offText.Contains("Access is Read"), "Read refuses edits: " + offText);
            Level(1);
            Check(agent.Message == "Edit" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank, "Edit: " + agent.Message);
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
                Call("gh_solve");
                var v2 = Call("gh_values", new JsonObject { ["id"] = add });
                double? r2 = v2.Error ? null : (double?)J(v2.Text)["items"]![0]!["value"];
                Check(r2 == 3.5, $"one Ctrl+Z takes back the whole gh_set: Addition = {r2}");

                var p1 = Call("gh_set", new JsonObject { ["id"] = access.InstanceGuid.ToString(), ["value"] = "Robot (direct)" });
                Check(p1.Error && p1.Text.Contains("protected"), "the agent cannot change its Access list: " + p1.Text);
                var p2 = Call("gh_set", new JsonObject { ["id"] = agent.InstanceGuid.ToString(), ["input"] = "Access", ["value"] = "Robot (direct)" });
                Check(p2.Error && p2.Text.Contains("protected"), "nor the connector's Access input");
                var p3 = Call("gh_connect", new JsonObject { ["from_id"] = slider, ["to_id"] = teleop.InstanceGuid.ToString(), ["to_input"] = "Run" });
                Check(p3.Error && p3.Text.Contains("protected"), "nor wire into UR Teleop");
                var p4 = Call("gh_add", new JsonObject { ["name"] = "Agent Connector" });
                Check(p4.Error, "nor add another Agent Connector: " + p4.Text);

                var del = Call("gh_delete", new JsonObject { ["ids"] = new JsonArray(slider) });
                Check(!del.Error && doc.FindObject(Guid.Parse(slider), true) is null, "gh_delete");
                doc.Undo();
                Check(doc.FindObject(Guid.Parse(slider), true) is GH_NumberSlider, "Ctrl+Z brings it back");
            }
            var editMove = Call("robot_home");
            Check(editMove.Error && editMove.Text.Contains("Access is Edit"), "Edit refuses moves: " + editMove.Text);
            Check(!Call("robot_stop").Error, "robot_stop is always allowed");

            // ---- Robot (direct), Sim
            Level(3);
            Check(agent.Message == "Robot · direct" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank,
                $"Robot (direct) does not colour the component (no warning, no error): {agent.Message}, {agent.RuntimeMessageLevel}");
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

            // ---- Robot (confirm)
            Level(2);
            Check(agent.Message == "Robot · confirm" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank, "Robot (confirm): " + agent.Message);
            string? asked = null;
            AgentRobotTools.TestApprover = text => { asked = text; return false; };
            var no = Call("robot_home", new JsonObject { ["reason"] = "back home" });
            Check(no.Error && no.Text.Contains("did not approve"), "Confirm, declined: not moved");
            Check(asked?.Contains("Simulation") == true && asked.Contains("back home"), "the user sees mode and reason");
            AgentRobotTools.TestApprover = _ => true;
            var yes = Call("robot_home", new JsonObject { ["speed_mm_s"] = 200 }, 120);
            Check(!yes.Error && yes.Text.Contains("\"reached\": true"), "Confirm, approved: home reached " + Short(yes.Text));

            // ---- Direct declined: works as Robot (confirm)
            Level(1);
            AgentConnectorComponent.TestDirectAnswer = () => false;
            Level(3);
            Check(agent.Message == "Robot · confirm" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank,
                "Direct declined: works as Robot (confirm), still no colour: " + agent.Message);
            AgentRobotTools.TestApprover = _ => false;
            Check(Call("robot_home").Text.Contains("did not approve"), "and asks before each move");

            // ---- which UR Teleop: several need a wire
            var teleop2 = Add(doc, new TeleopComponent());
            Pump(0.3);
            Solve(doc);
            string status2 = Out(agent, 0) is [GH_String s2s] ? s2s.Value : "";
            Check(agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Remark && status2.Contains("2 UR Teleop"),
                $"two UR Teleop: a remark asks for a wire ({agent.RuntimeMessageLevel})");
            Check(Call("robot_home").Text.Contains("No UR Teleop"), "and robot tools wait for it");
            agent.Params.Input[1].AddSource(teleop.Params.Output[4]);
            Solve(doc);
            string status3 = Out(agent, 0) is [GH_String s3s] ? s3s.Value : "";
            Check(status3.Contains("UR Teleop Sim") && status3.Contains("(wired)") && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank,
                "Session wired: that one is used");
            agent.Params.Input[1].RemoveAllSources();
            doc.RemoveObject(teleop2, false);
            Pump(0.3);
            Solve(doc);
            string status4 = Out(agent, 0) is [GH_String s4s] ? s4s.Value : "";
            Check(status4.Contains("found in this document"), "one UR Teleop again: found without a wire");

            // ---- a second connector, a pasted copy
            var agent2 = Add(doc, new AgentConnectorComponent());
            Pump(0.3);
            Solve(doc);
            Check(agent2.RuntimeMessageLevel == GH_RuntimeMessageLevel.Error && Messages(agent2).Contains("already runs")
                  && agent.Message != "Off", "a second connector says the first one runs; the first keeps running");
            var list2 = agent2.Params.Input[0].Sources.FirstOrDefault();
            doc.RemoveObject(agent2, false);
            if (list2 is not null) doc.RemoveObject(list2, false);
            var chunk = new GH_IO.Serialization.GH_LooseChunk("copy");
            agent.Write(chunk);
            var pasted = new AgentConnectorComponent();
            pasted.CreateAttributes();
            pasted.Read(chunk);
            pasted.NewInstanceGuid();
            foreach (var prm in pasted.Params) prm.NewInstanceGuid();
            doc.AddObject(pasted, false);
            Pump(0.3);
            Solve(doc);
            Check(doc.Objects.OfType<GH_ValueList>().Count() == 1, "pasted or opened: no extra Access list");
            doc.RemoveObject(pasted, false);
            Solve(doc);

            // ---- the relay: plugin folder, stable copy, Claude Desktop extension
            Relay(Path.Combine(AgentConnect.PluginFolder, AgentSetup.RelayExe), "plugin folder");
            Relay(Path.Combine(dir, "relay", AgentSetup.RelayExe), "stable copy");
            string mcpb = Path.Combine(dir, "ddu-ur10.mcpb");
            AgentSetup.BuildMcpb(AgentConnect.PluginFolder, "0.1.0", mcpb);
            string unpacked = Path.Combine(dir, "mcpb");
            System.IO.Compression.ZipFile.ExtractToDirectory(mcpb, unpacked);
            Relay(Path.Combine(unpacked, "server", AgentSetup.RelayExe), "Claude extension (.mcpb)");

            // ---- log, Ctrl+E
            Solve(doc);
            Check(Out(agent, 1).Count > 10, $"log lists the calls ({Out(agent, 1).Count})");
            string status = Out(agent, 0) is [GH_String s] ? s.Value : "";
            Check(status.Contains("smoke 1"), "status names the client");
            Console.WriteLine("    " + status.Replace("\n", "\n    "));
            bool Open(int port)
            {
                try
                {
                    using var probe = new System.Net.Sockets.TcpClient();
                    probe.Connect("127.0.0.1", port);
                    return true;
                }
                catch (System.Net.Sockets.SocketException)
                {
                    return false;
                }
            }
            agent.Locked = true;
            Check(!Open(info.Port) && agent.Message == "Off", "Ctrl+E (Disable) closes the port");
            // R21: a solution that started before Ctrl+E can still reach Acquire on a server thread when the host has no
            // UI thread (as here); it must not start the server again.
            string? late = AgentService.Acquire(agent);
            Check(late is not null && !Open(info.Port), "after Ctrl+E a late solve cannot start the server again" + (late is null ? " (it did)" : ""));
            agent.Locked = false;
            agent.ExpireSolution(false);
            Solve(doc);
            var again = AgentConnectorFile.Read();
            Check(again is not null && Open(again.Port) && agent.Message == "Robot · confirm" && again.Token == info.Token,
                $"Enable opens it again, same token ({agent.Message})");
        }
        finally
        {
            if (agent is not null) agent.Locked = true;
            AgentRobotTools.TestApprover = null;
            AgentConnectorComponent.TestDirectAnswer = null;
            agentHttp?.Dispose();
            agentHttp = null;
            teleopStop(doc);
            doc.Dispose();
            Environment.SetEnvironmentVariable("DDU_UR10_AGENT_FILE", previousFile);
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Starts the relay like Claude or Codex do and asks for robot_state over stdio.</summary>
    static void Relay(string exe, string where)
    {
        if (!File.Exists(exe))
        {
            Check(false, $"relay in the {where}: {exe}");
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
        Check(i?.Contains("ddu-ur10") == true && r?.Contains("Sim") == true, $"relay from the {where}: initialize and robot_state over stdio");
        p.StandardInput.Close();
        if (!p.WaitForExit(5000)) p.Kill();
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
}
