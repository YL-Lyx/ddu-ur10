using System.Drawing;
using System.Reflection;
using DDU.UR10.GH.Components.Agent;
using DDU.UR10.GH.Components.Teleop;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Smoke;

/// <summary>
/// Writes the teleop definition for Ginger with the Robots-native components: Robots Load Robot System and two
/// Create Tool (the SCHUNK meshes, open and closed), EGH Gripper, UR Teleop, Record Targets, Create Program,
/// and the Agent Connector (Access Read; it finds UR Teleop itself).
/// One Mode list drives arm and gripper. Saved with Mode Real and Run off: opening it connects to nothing.
/// Then checks it: read back, solved (Real, Run off), and a Sim session that records two targets.
/// </summary>
internal static partial class Smoke
{
    const string RobotsNotes =
        "DDU UR10 teleop, Ginger (Robots)\n\n" +
        "1. Mode: Sim, Rehearse or Real (one list for arm and gripper).\n" +
        "2. Real gripper: press Enable (jaws empty). It asks to connect, then to reference.\n" +
        "3. Run: switch on. In Real it sends the robot program once; it starts halted.\n" +
        "   First time: answer the question about the cell limits.\n" +
        "4. Release the sticks, press L1: armed.\n" +
        "5. Hold L1 and push a stick gently (50 mm/s).\n" +
        "   Let go of L1: the arm stops.\n" +
        "   L1 + Triangle (hold): drive to the home pose.\n" +
        "   L1 + Cross / Circle: close / open the gripper.\n" +
        "   R1 / Square: record / delete a pose.\n" +
        "   Options / Create: faster / slower. Touchpad: status panel.\n" +
        "6. A stop (e-stop, protective stop) or a lost link: fix it on the pendant,\n" +
        "   then switch Run off and on.\n" +
        "7. Run off: the program stops, the arm stays.\n\n" +
        "Recorded targets go to Create Program. Show Program Simulation to preview them.\n\n" + AgentNotes;

    // Extract only passive mesh data from the tutorial. Never load its Remote, scripts or commands.
    /// <summary>
    /// A PC without %APPDATA%\DDU_UR10\cells (any student's PC) and a damaged profile, in scratch folders: Ginger's
    /// profile is written on first use, and EGH Gripper's Tool always reaches UR Teleop, so a profile problem shows on
    /// the gripper only instead of failing every component after it. The user's own cells folder is not touched.
    /// </summary>
    static void NewPcProfile(GH_Document doc, GH_Component gripper, GH_Component teleop)
    {
        string? before = Environment.GetEnvironmentVariable("DDU_UR10_CELLS");
        string scratch = Path.Combine(Path.GetTempPath(), "ddu-smoke-cells-" + Guid.NewGuid().ToString("N"));
        void Again()
        {
            gripper.ExpireSolution(false);
            teleop.ExpireSolution(false);
            Solve(doc);
        }
        try
        {
            string newPc = Path.Combine(scratch, "new-pc");
            Environment.SetEnvironmentVariable("DDU_UR10_CELLS", newPc);
            Again();
            Check(gripper.RuntimeMessages(GH_RuntimeMessageLevel.Error).Count == 0 && Out(gripper, 1).Count == 1
                  && File.Exists(Path.Combine(newPc, "Ginger.json")),
                $"new PC: Ginger profile written on first use, EGH Gripper sends its Tool ({Messages(gripper)})");
            Check(teleop.RuntimeMessages(GH_RuntimeMessageLevel.Error).Count == 0 && Out(teleop, 0).Count == 1,
                $"new PC: UR Teleop gets the Tool, no error ({Messages(teleop)})");

            string damaged = Path.Combine(scratch, "damaged");
            Directory.CreateDirectory(damaged);
            File.WriteAllText(Path.Combine(damaged, "Ginger.json"), "{ not a cell file");
            Environment.SetEnvironmentVariable("DDU_UR10_CELLS", damaged);
            Again();
            Check(gripper.RuntimeMessages(GH_RuntimeMessageLevel.Error).Count == 1 && Out(gripper, 1).Count == 1,
                "damaged profile: EGH Gripper reports it and still sends its Tool");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DDU_UR10_CELLS", before);
            try { Directory.Delete(scratch, true); } catch (IOException) { }
            Again();
        }
    }

    static void RobotsExample(string source, string destination, string? recording = null)
    {
        if (Path.GetFullPath(source).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a separate example path.");
        var edge = new RunEdge();
        Check(!edge.Observe(true, true) && !edge.Observe(true, true), "saved True cannot request a start");
        Check(!edge.Observe(true, false) && edge.Observe(true, true) && !edge.Observe(true, true), "exactly one request per rising edge");
        edge.Observe(false, false);
        Check(!edge.Observe(true, true), "missing wire cannot request a start");
        var file = new GH_Archive();
        if (!file.ReadFromFile(source)) throw new IOException("Cannot read the tutorial");
        var cluster = file.GetRootNode.FindChunk("Definition").FindChunk("DefinitionObjects")
            .FindChunk("Object", 22).FindChunk("Container");
        var data = new GH_Archive();
        if (!data.Deserialize_Binary(cluster.GetByteArray("ClusterDocument"))) throw new IOException("Invalid cluster");
        var objects = data.GetRootNode.FindChunk("DefinitionObjects");
        var asm = AppDomain.CurrentDomain.GetAssemblies().Single(x => x.GetName().Name == "Robots.Grasshopper");
        using var doc = new GH_Document { Enabled = true };

        T Place<T>(T obj, float x, float y) where T : IGH_DocumentObject
        {
            Add(doc, obj);
            obj.Attributes.Pivot = new PointF(x, y);
            return obj;
        }
        GH_Component Native(string id, float x, float y)
        {
            foreach (var t in asm.GetTypes().Where(t => !t.IsAbstract && typeof(GH_Component).IsAssignableFrom(t)
                && t.GetConstructor(Type.EmptyTypes) != null))
            {
                if (Activator.CreateInstance(t) is not GH_Component c || c.ComponentGuid != new Guid(id)) continue;
                Console.WriteLine($"{c.Name}: {string.Join(", ", c.Params.Input.Select(a => a.Name))}");
                return Place(c, x, y);
            }
            throw new Exception("Missing Robots component " + id);
        }
        GH_ValueList List(string nick, float x, float y, int selected, params string[] items)
        {
            var v = new GH_ValueList { NickName = nick, ListMode = GH_ValueListMode.DropDown };
            v.ListItems.Clear();
            foreach (string s in items)
                v.ListItems.Add(new GH_ValueListItem(s, int.TryParse(s, out _) ? s : $"\"{s}\""));
            v.SelectItem(selected);
            return Place(v, x, y);
        }
        GH_Panel Panel(string nick, float x, float y, float w, float h, string text = "")
        {
            var p = new GH_Panel { NickName = nick, UserText = text };
            Add(doc, p);
            p.Attributes.Bounds = new RectangleF(x, y, w, h);
            p.Attributes.Pivot = new PointF(x, y);
            return p;
        }
        void Group(string title, Color colour, params IGH_DocumentObject[] members)
        {
            var g = new GH_Group { NickName = title, Colour = colour };
            g.CreateAttributes();
            foreach (var o in members) g.AddObject(o.InstanceGuid);
            doc.AddObject(g, false);
        }

        if (recording == null) Panel("Notes", 40, 40, 360, 470, RobotsNotes);

        // 1 Robot and tools (Robots)
        var name = Place(new Param_String { NickName = "Robot name" }, 470, 90);
        SetText(name, "DDU-UR10-Ginger");
        var robot = Native("7722D7E3-98DE-49B5-9B1D-E0D1B938B4A7", 620, 90);
        foreach (var old in robot.Params.Input[0].Sources.ToArray())
        {
            robot.Params.Input[0].RemoveSource(old);
            doc.RemoveObject(old, false);
        }
        robot.Params.Input[0].AddSource(name);
        GH_Component Tool(int index, string state, float y)
        {
            var meshParam = new Param_Mesh();
            meshParam.CreateAttributes();
            if (!meshParam.Read(objects.FindChunk("Object", index).FindChunk("Container"))) throw new IOException(state);
            var mesh = new Mesh();
            foreach (var m in meshParam.PersistentData.AllData(true).Cast<GH_Mesh>()) mesh.Append(m.Value);
            if (!mesh.IsValid || mesh.Vertices.Count == 0) throw new Exception("Missing mesh " + state);
            var plane = Plane.WorldXY;
            plane.OriginZ = 187.5;
            plane.Rotate(Math.PI / 2, Vector3d.ZAxis);
            mesh.Rotate(Math.PI / 2, Vector3d.ZAxis, plane.Origin);
            Console.WriteLine($"{state} {mesh.Vertices.Count} mesh vertices");
            var c = Native("E59E634B-7AD5-4682-B2C1-F18B73AE05C6", 620, y);
            c.NickName = "EGH " + state;
            SetText(c.Params.Input[0], "Drawing_Gripper" + state);
            Set<Param_Plane, GH_Plane>(c.Params.Input[1], new GH_Plane(plane));
            Set<Param_Number, GH_Number>(c.Params.Input[3], new GH_Number(0.95));
            Set<Param_Mesh, GH_Mesh>(c.Params.Input[5], new GH_Mesh(mesh));
            return c;
        }
        var open = Tool(43, "Open", 200);
        if (recording != null)
        {
            robot.Hidden = open.Hidden = true;
            EghExample(doc, recording, destination, robot, open, Native);
            return;
        }
        var close = Tool(44, "Close", 330);
        robot.Hidden = open.Hidden = close.Hidden = true;
        Group("1  Robot and gripper tools (Robots)", Color.FromArgb(150, 200, 200, 200), name, robot, open, close);

        // 2 Mode, for arm and gripper
        var mode = List("Mode", 470, 470, 2, "Sim", "Rehearse", "Real");
        Group("2  Mode", Color.FromArgb(150, 255, 210, 160), mode);

        // 3 Gripper
        var enable = Place(new GH_ButtonObject { NickName = "Enable" }, 800, 430);
        var force = List("Force", 800, 470, 0, "50", "75", "100");
        var gr = Place(new RobotsGripper(), 980, 380);
        gr.Params.Input[0].AddSource(robot.Params.Output[0]);
        gr.Params.Input[1].AddSource(open.Params.Output[0]);
        gr.Params.Input[2].AddSource(close.Params.Output[0]);
        gr.Params.Input[3].AddSource(mode);
        gr.Params.Input[4].AddSource(enable);
        gr.Params.Input[5].AddSource(force);
        var grStatus = Panel("Gripper status", 1120, 400, 300, 120);
        grStatus.AddSource(gr.Params.Output[4]);
        Group("3  EGH Gripper", Color.FromArgb(150, 200, 230, 200), enable, force, gr, grStatus);

        // 4 Teleop
        var run = Place(new GH_BooleanToggle { NickName = "Run", Value = false }, 980, 170);
        var tele = Place(new RobotsTeleop(), 1180, 130);
        tele.Params.Input[0].AddSource(robot.Params.Output[0]);
        tele.Params.Input[1].AddSource(gr.Params.Output[1]);
        tele.Params.Input[2].AddSource(gr.Params.Output[0]);
        tele.Params.Input[3].AddSource(mode);
        tele.Params.Input[4].AddSource(run);
        var status = Panel("Teleop status", 1360, 40, 380, 250);
        status.AddSource(tele.Params.Output[4]);
        Group("4  UR Teleop (Run off and on starts a session)", Color.FromArgb(150, 170, 200, 230), run, tele, status);

        // 5 Record targets, program
        var rec = Place(new RecordTargets(), 1600, 470);
        var record = Place(new GH_ButtonObject { NickName = "Record" }, 1420, 560);
        var undo = Place(new GH_ButtonObject { NickName = "Undo" }, 1420, 600);
        var speed = Place(new Param_Number { NickName = "Speed (mm/s)" }, 1420, 640);
        Set<Param_Number, GH_Number>(speed, new GH_Number(50));
        rec.Params.Input[0].AddSource(tele.Params.Output[3]);
        rec.Params.Input[1].AddSource(record);
        rec.Params.Input[2].AddSource(undo);
        rec.Params.Input[4].AddSource(speed);
        var recStatus = Panel("Record status", 1760, 600, 220, 50);
        recStatus.AddSource(rec.Params.Output[2]);
        var program = Native("7E7D6476-7667-493E-8BCD-88244BB16138", 1820, 470);
        program.Params.Input[1].AddSource(robot.Params.Output[0]);
        program.Params.Input[2].AddSource(rec.Params.Output[0]);
        var simulation = Native("6CE35140-A625-4686-B8B3-B734D9A36CFC", 2020, 470);
        simulation.Hidden = true;
        simulation.Params.Input[0].AddSource(program.Params.Output[0]);
        Set<Param_Number, GH_Number>(simulation.Params.Input[1], new GH_Number(0));
        Group("5  Record targets → Robots program", Color.FromArgb(150, 230, 200, 230),
            record, undo, speed, rec, recStatus, program, simulation);

        // 6 Agent Connector: Claude or Codex use Rhino, this definition and the robot (Access Read)
        var agentGroup = AddAgentGroup(doc, 980, 740);
        var agent = agentGroup.Agent;

        // Robots' own kinematics, only to check that the arm and the SCHUNK meshes pose (not saved).
        var kin = Native("EFDA05EB-B281-4703-9C9E-B5F98A9B2E1D", 1600, 250);
        kin.Params.Input[0].AddSource(robot.Params.Output[0]);
        kin.Params.Input[1].AddSource(tele.Params.Output[0]);
        SetBool(kin.Params.Input[3], true);
        kin.Hidden = true;
        Solve(doc);
        void Report(GH_Document d)
        {
            foreach (var c in d.Objects.OfType<IGH_Component>())
                Console.WriteLine($"{c.Name}: {Messages(c)} [{string.Join(", ", c.Params.Output.Select(o => o.VolatileDataCount))}]");
        }
        Report(doc);
        Check(tele.RuntimeMessages(GH_RuntimeMessageLevel.Error).Count == 0 && Out(tele, 0).Count == 1 && Out(tele, 2) is [GH_Plane],
            "Real, Run off: Robots target and TCP, no error");
        Check(gr.Message == "Real · Off" && Out(gr, 1).Count == 1, "real gripper stays off until Enable; its tool still goes out");
        Check(tele.Session == null, "Real, Run off: no session");
        Check(Out(kin, 0).Count >= 8, "Robots UR10 links and SCHUNK mesh");
        string agentStatus = Out(agent, 0) is [GH_String ast] ? ast.Value : "";
        Check(agent.Message == "Read" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank && agentStatus.Contains("found in this document"),
            $"Agent Connector: Read, finds UR Teleop without a wire, no warning or error ({agent.Message}, {agent.RuntimeMessageLevel})");
        NewPcProfile(doc, gr, tele);
        if (failures != 0) return;
        doc.RemoveObject(kin, false);

        foreach (var o in doc.Objects) o.Attributes.ExpireLayout();
        foreach (var o in doc.Objects) o.Attributes.PerformLayout();
        if (!new GH_DocumentIO(doc).SaveQuiet(destination)) throw new IOException(destination);
        Console.WriteLine("Saved " + destination);
        agent.Locked = true;   // after saving: frees the server for the read-back copy

        RegisterPluginProxies();
        var io = new GH_DocumentIO();
        if (!io.Open(destination)) throw new IOException("Cannot read back the example.");
        using (var loaded = io.Document)
        {
            var copy = loaded.Objects.OfType<RobotsTeleop>().Single();
            var lists = loaded.Objects.OfType<GH_ValueList>().ToList();
            var toggles = loaded.Objects.OfType<GH_BooleanToggle>().ToDictionary(t => t.NickName, t => t.Value);
            Check(loaded.ObjectCount == doc.ObjectCount && !toggles["Run"]
                  && lists.Single(l => l.NickName == "Mode").FirstSelectedItem.Name == "Real"
                  && loaded.Objects.OfType<GH_Group>().Count() == 6,
                "saved: all objects, 6 groups, Mode Real, Run off");
            var agentCopy = loaded.Objects.OfType<AgentConnectorComponent>().Single();
            Check(lists.Single(l => l.NickName == "Access").FirstSelectedItem.Name == "Read" && !agentCopy.Locked
                  && agentCopy.Params.Input[0].SourceCount == 1 && agentCopy.Params.Input[1].SourceCount == 0,
                "saved: Agent Connector enabled, Access Read, no Session wire");
            loaded.Enabled = true;
            Solve(loaded);
            Report(loaded);
            var grCopy = loaded.Objects.OfType<RobotsGripper>().Single();
            Check(copy.Session == null && Out(copy, 0).Count == 1 && Out(copy, 2) is [GH_Plane] && grCopy.Message == "Real · Off",
                "opened file solves: arm shown, no session, gripper off");
            Check(agentCopy.Message == "Read" && loaded.Objects.OfType<GH_ValueList>().Count(l => l.NickName == "Access") == 1,
                "opened file: Agent Connector runs with Read, no second Access list");
            agentCopy.Locked = true;
        }
        agent.Locked = false;
        agent.ExpireSolution(false);

        // Sim session on the in-memory copy: two poses, one open and one closed.
        mode.SelectItem(0);
        mode.ExpireSolution(false);
        Solve(doc);
        run.Value = true;
        run.ExpireSolution(false);
        Solve(doc); Pump(.35); tele.ExpireSolution(false); Solve(doc);
        Check(tele.Session?.Mode == Core.Teleop.TeleopMode.Sim, "Sim session started");
        var session = tele.Session;
        rec.Params.Input[1].RemoveAllSources();
        for (int i = 0; i < 2; i++)
        {
            SetBool(rec.Params.Input[1], true); Solve(doc);
            SetBool(rec.Params.Input[1], false); Solve(doc);
            if (i == 0 && session?.Arm is Core.Teleop.SimArm sim)
            {
                var q = (double[])session.Status!.Q.Clone(); q[0] += 0.01; sim.Teleport(q);
                session.Gripper!.TryStart(Core.Gripper.GripperAction.Close, out _);
                Pump(1.15); gr.ExpireSolution(false); Solve(doc);
            }
        }
        Report(doc);
        foreach (var w in Out(program, 3)) Console.WriteLine("Robots warning: " + w);
        var tools = Out(rec, 0).Select(t => t.ScriptVariable()).Select(t => t.GetType().GetProperty("Tool")?.GetValue(t))
            .Select(t => t?.GetType().GetProperty("Name")?.GetValue(t)?.ToString()).ToArray();
        Check(tools is ["Drawing_GripperClose", "Drawing_GripperClose"], $"recorded tools {string.Join(", ", tools)}");
        Check(session != null && tele.Session == session, "same session across tool changes");
        Check(Out(rec, 0).Count == 2 && Out(rec, 1).Count == 2, "two recorded targets and widths");
        Check(Out(program, 0).Count == 1 && Out(program, 3).Count == 0 && Out(program, 4).Count == 0 && Out(simulation, 0).Count >= 8,
            "Create Program and Program Simulation");

        rec.Export = EghExport.UrCap102;
        rec.ExpireSolution(false);
        Solve(doc);
        var export = string.Join("\n", Out(program, 1).Cast<GH_String>().Select(item => item.Value));
        int closeAt = export.IndexOf("ddu_egh_begin(4, ", StringComparison.Ordinal);
        Check(export.Split("ddu_egh_begin(4, ").Length == 2 && !export.Contains("ddu_egh_begin(3, ")
              && export.Contains("ddu_egh_finish(2, 0)") && export.IndexOf("ddu_egh_start(1, 0)", StringComparison.Ordinal) is > 0 and var first
              && first < export.IndexOf("movej(", StringComparison.Ordinal)
              && export.LastIndexOf("movej(", StringComparison.Ordinal) < closeAt
              && Out(simulation, 0).Count == 8, "live Sim recording: open start, one close on nothing after arrival, still animates");
        rec.Export = EghExport.Preview;
        rec.ExpireSolution(false);
        Solve(doc);

        // The Agent Connector on the Sim session (connector.json is in the smoke run's temporary folder).
        try
        {
            agentGroup.Access.SelectItem(2);
            agentGroup.Access.ExpireSolution(false);
            Solve(doc);
            string agentText = Out(agent, 0) is [GH_String st] ? st.Value : "";
            Check(agent.Message == "Robot · confirm" && agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank
                  && agentText.Contains("Agent Connector: on") && agentText.Contains("UR Teleop Sim"),
                "Access Robot (confirm), sees the Sim session: " + agentText.Split('\n')[0]);
            var info = Core.Agent.AgentConnectorFile.Read();
            if (info is not null)
            {
                agentHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{info.Port}/") };
                agentHttp.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", info.Token);
                Rpc("initialize", new System.Text.Json.Nodes.JsonObject { ["protocolVersion"] = "2025-06-18" });
                var (err, text) = Call("robot_state");
                Check(!err && text.Contains("\"mode\": \"Sim\"") && text.Contains("\"access\": \"Robot (confirm)\""),
                    "robot_state through the connector: Sim, Robot (confirm)");
            }
            else Check(false, "connector.json written");
            agent.Locked = true;
            Check(agent.Message == "Off", "Ctrl+E: off");
        }
        finally
        {
            agentHttp?.Dispose();
            agentHttp = null;
        }
        run.Value = false; run.ExpireSolution(false); Solve(doc);
    }
}
