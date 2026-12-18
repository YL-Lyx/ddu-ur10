using System.Diagnostics;
using System.Drawing;
using DDU.UR10.GH.Bridge;
using DDU.UR10.GH.Components.Ros;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Smoke;

/// <summary>
/// The ROS 2 components headless against a running DDU-UR10-ROS2 "sim" profile (<c>--ros</c>), and the hands-on
/// definition for Rhino (<c>--ros-example path</c>). Recipe: an obstacle on a table, two TCP goals on either side,
/// IK, a MoveIt plan around the obstacle, a Robots program from it, and ROS Check of that program. Nothing is sent to
/// a robot: "sim" has none, and no component here can execute.
/// </summary>
internal static partial class Smoke
{
    sealed record RosDefinition(GH_BooleanToggle Run, RosConnectComponent Connect, RosRobotStateComponent State, RosSceneComponent Scene,
        RosIkComponent Ik, RosFkComponent Fk, RosPlanComponent Plan, GH_Component Program, RosCheckComponent CheckPlan,
        GH_Component DirectProgram, RosCheckComponent CheckDirect, GH_Component Simulation);

    // Goals on either side of a block, TCP pointing down (x along world x, z down). Millimetres, robot base = world.
    static readonly Point3d GoalA = new(-600, -500, 300), GoalB = new(300, -800, 300);
    static readonly Box Block = new(new BoundingBox(-310, -890, 0, -110, -690, 500));
    static readonly Box Table = new(new BoundingBox(-1000, -1500, -55, 1000, 500, -5));

    static Plane Down(Point3d p) => new(p, Vector3d.XAxis, -Vector3d.YAxis);

    static RosDefinition BuildRos(GH_Document doc, bool run)
    {
        var robotsAsm = AppDomain.CurrentDomain.GetAssemblies().Single(x => x.GetName().Name == "Robots.Grasshopper");
        T Place<T>(T obj, float x, float y) where T : IGH_DocumentObject
        {
            Add(doc, obj);
            obj.Attributes.Pivot = new PointF(x, y);
            return obj;
        }
        GH_Component Robots(string id, float x, float y)
        {
            foreach (var t in robotsAsm.GetTypes().Where(t => !t.IsAbstract && typeof(GH_Component).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null))
                if (Activator.CreateInstance(t) is GH_Component c && c.ComponentGuid == new Guid(id)) return Place(c, x, y);
            throw new Exception("Missing Robots component " + id);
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

        Panel("Notes", 40, 40, 380, 300, RosNotes);

        // 1 Connect
        var runToggle = Place(new GH_BooleanToggle { NickName = "Run", Value = run }, 470, 85);
        var connect = Place(new RosConnectComponent(), 640, 85);
        connect.Params.Input[0].AddSource(runToggle);
        var status = Panel("ROS status", 800, 40, 380, 90);
        status.AddSource(connect.Params.Output[1]);
        Group("1  ROS Connect (Run starts DDU-UR10-ROS2 if needed)", Color.FromArgb(150, 170, 200, 230), runToggle, connect, status);

        // 2 Robot state
        var state = Place(new RosRobotStateComponent(), 640, 240);
        state.Params.Input[0].AddSource(connect.Params.Output[0]);
        var stateInfo = Panel("State", 800, 210, 380, 60);
        stateInfo.AddSource(state.Params.Output[4]);
        Group("2  ROS Robot State (live /joint_states)", Color.FromArgb(150, 200, 230, 200), state, stateInfo);

        // 3 Scene: a table and a block
        var obstacles = Place(new Param_Box { NickName = "Obstacles" }, 470, 375);
        obstacles.PersistentData.Append(new GH_Box(Table));
        obstacles.PersistentData.Append(new GH_Box(Block));
        var names = Place(new Param_String { NickName = "Names" }, 470, 410);
        names.PersistentData.Append(new GH_String("table"));
        names.PersistentData.Append(new GH_String("block"));
        var scene = Place(new RosSceneComponent(), 640, 392);
        scene.Params.Input[0].AddSource(connect.Params.Output[0]);
        scene.Params.Input[1].AddSource(obstacles);
        scene.Params.Input[2].AddSource(names);
        var sceneInfo = Panel("Scene", 800, 367, 380, 50);
        sceneInfo.AddSource(scene.Params.Output[1]);
        Group("3  ROS Scene (obstacles for IK, Check and Plan)", Color.FromArgb(150, 230, 210, 170), obstacles, names, scene, sceneInfo);

        // 4 IK for two goals
        var goals = Place(new Param_Plane { NickName = "Goals" }, 470, 530);
        goals.PersistentData.Append(new GH_Plane(Down(GoalA)));
        goals.PersistentData.Append(new GH_Plane(Down(GoalB)));
        var flip = Place(new GH_BooleanToggle { NickName = "Flip", Value = true }, 470, 575);
        var ik = Place(new RosIkComponent(), 640, 550);
        ik.Params.Input[0].AddSource(connect.Params.Output[0]);
        ik.Params.Input[1].AddSource(goals);
        ik.Params.Input[5].AddSource(flip);
        var ikError = Panel("IK", 800, 525, 380, 50);
        ikError.AddSource(ik.Params.Output[3]);
        var fk = Place(new RosFkComponent(), 640, 680);
        fk.Params.Input[0].AddSource(connect.Params.Output[0]);
        fk.Params.Input[1].AddSource(ik.Params.Output[0]);
        var fkInfo = Panel("FK", 800, 655, 380, 50);
        fkInfo.AddSource(fk.Params.Output[3]);
        Group("4  ROS IK → ROS FK (frames, TCP and units agree: 0 mm)", Color.FromArgb(150, 230, 200, 230), goals, flip, ik, ikError, fk, fkInfo);

        // 5 Plan around the block → Robots program → ROS Check
        var planner = Place(new GH_ValueList { NickName = "Planner", ListMode = GH_ValueListMode.DropDown }, 450, 870);
        planner.ListItems.Clear();
        foreach (string p in new[] { "OMPL", "PTP", "LIN", "CHOMP", "STOMP" }) planner.ListItems.Add(new GH_ValueListItem(p, $"\"{p}\""));
        planner.SelectItem(0);
        var plan = Place(new RosPlanComponent(), 640, 870);
        plan.Params.Input[0].AddSource(connect.Params.Output[0]);
        plan.Params.Input[2].AddSource(ik.Params.Output[0]);
        plan.Params.Input[3].AddSource(planner);
        var planInfo = Panel("Plan", 800, 815, 380, 110);
        planInfo.AddSource(plan.Params.Output[3]);
        var robotName = Place(new Param_String { NickName = "Robot name" }, 1240, 840);
        robotName.PersistentData.Append(new GH_String("DDU-UR10-Ginger"));
        var robot = Robots("7722D7E3-98DE-49B5-9B1D-E0D1B938B4A7", 1400, 840);
        foreach (var old in robot.Params.Input[0].Sources.ToArray())
        {
            robot.Params.Input[0].RemoveSource(old);
            doc.RemoveObject(old, false);
        }
        robot.Params.Input[0].AddSource(robotName);
        var program = Robots("7E7D6476-7667-493E-8BCD-88244BB16138", 1400, 1010);
        program.NickName = "Planned program";
        program.Params.Input[1].AddSource(robot.Params.Output[0]);
        program.Params.Input[2].AddSource(plan.Params.Output[0]);
        var simulation = Robots("6CE35140-A625-4686-B8B3-B734D9A36CFC", 1620, 980);
        simulation.Params.Input[0].AddSource(program.Params.Output[0]);
        var slider = Place(new GH_NumberSlider(), 1320, 1100);
        slider.Slider.Minimum = 0;
        slider.Slider.Maximum = 1;
        slider.Slider.DecimalPlaces = 3;
        slider.SetSliderValue(0);
        slider.NickName = "Time";
        simulation.Params.Input[1].AddSource(slider);
        var checkPlan = Place(new RosCheckComponent(), 1620, 1150);
        checkPlan.Params.Input[0].AddSource(connect.Params.Output[0]);
        checkPlan.Params.Input[1].AddSource(program.Params.Output[0]);
        var checkPlanInfo = Panel("Planned program check", 1780, 1120, 300, 60);
        checkPlanInfo.AddSource(checkPlan.Params.Output[2]);
        Group("5  ROS Plan → Robots program → ROS Check", Color.FromArgb(150, 200, 230, 230),
            planner, plan, planInfo, robotName, robot, program, simulation, slider, checkPlan, checkPlanInfo);

        // 6 For comparison: the same two goals as a program without planning (straight joint move through the block)
        var direct = Robots("7E7D6476-7667-493E-8BCD-88244BB16138", 1400, 1330);
        direct.NickName = "Unplanned program";
        direct.Params.Input[1].AddSource(robot.Params.Output[0]);
        direct.Params.Input[2].AddSource(ik.Params.Output[0]);
        var checkDirect = Place(new RosCheckComponent(), 1620, 1330);
        checkDirect.Params.Input[0].AddSource(connect.Params.Output[0]);
        checkDirect.Params.Input[1].AddSource(direct.Params.Output[0]);
        var checkDirectInfo = Panel("Unplanned program check", 1780, 1300, 300, 60);
        checkDirectInfo.AddSource(checkDirect.Params.Output[2]);
        Group("6  For comparison: the goals without planning", Color.FromArgb(150, 240, 190, 190), direct, checkDirect, checkDirectInfo);

        return new RosDefinition(runToggle, connect, state, scene, ik, fk, plan, program, checkPlan, direct, checkDirect, simulation);
    }

    const string RosNotes =
        "ROS 2 phase 1 (simulation only)\n\n" +
        "1. Set Run to true: ROS Connect starts DDU-UR10-ROS2 (WSL) if it is not running and connects; " +
        "about 10 s the first time.\n" +
        "2. ROS Robot State shows the simulated robot.\n" +
        "3. ROS Scene puts the table and the block into MoveIt.\n" +
        "4. ROS IK solves the two goal planes (TCP down) without collisions; ROS FK checks them (0 mm).\n" +
        "5. ROS Plan finds a way around the block; Create Program and Program Simulation show it; ROS Check " +
        "checks the whole program (should be all valid).\n" +
        "6. The same goals without planning go straight through the block: ROS Check shows where.\n\n" +
        "Planner: OMPL, PTP, LIN, CHOMP, STOMP. Nothing here moves a real robot.";

    static readonly System.Reflection.MethodInfo? ScheduleTick = typeof(GH_Document).GetMethod("ScheduleTimerTickThreadSafe",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    static readonly int ScheduleInactive = typeof(GH_Document).GetField("ScheduleInactive",
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(null) is int i ? i : -1;

    /// <summary>
    /// Pumps Rhino until <paramref name="done"/> or the time is up. Never solves the document on its own: ROS answers
    /// and scene changes must bring the components up to date themselves. Headless Rhino has no Grasshopper editor,
    /// whose timer runs <see cref="GH_Document.ScheduleSolution(int, GH_Document.GH_ScheduleDelegate)"/>, so this does
    /// what that timer does, and only when a component asked for it.
    /// </summary>
    static bool WaitFor(GH_Document doc, Func<bool> done, double seconds, string what)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            Pump(0.05);
            if (doc.ScheduleDelay != ScheduleInactive && ScheduleTick is not null)
            {
                scheduled++;
                if (Trace) Console.WriteLine($"      {traceClock.Elapsed.TotalSeconds,7:0.000}  (schedule tick, delay {doc.ScheduleDelay})");
                ScheduleTick.Invoke(doc, null);
            }
            if (Trace) TraceMessages(doc);
            if (done()) { Console.WriteLine($"  … {what}: {sw.Elapsed.TotalSeconds:0.00} s"); return true; }
        }
        Console.WriteLine($"  … {what}: not after {seconds:0} s");
        return false;
    }

    static int scheduled;
    static readonly bool Trace = Environment.GetEnvironmentVariable("DDU_SMOKE_TRACE") == "1";
    static readonly Stopwatch traceClock = Stopwatch.StartNew();
    static readonly Dictionary<Guid, string> lastMessages = [];

    /// <summary>With DDU_SMOKE_TRACE=1: every change of a component's message, with the time.</summary>
    static void TraceMessages(GH_Document doc)
    {
        foreach (var c in doc.Objects.OfType<GH_Component>())
        {
            string m = $"{c.Message} [{c.RuntimeMessageLevel}] {c.Params.Output.Sum(o => o.VolatileDataCount)}";
            if (lastMessages.TryGetValue(c.InstanceGuid, out var old) && old == m) continue;
            lastMessages[c.InstanceGuid] = m;
            Console.WriteLine($"      {traceClock.Elapsed.TotalSeconds,7:0.000}  {c.NickName,-20} {m}");
        }
    }

    static void RosLive()
    {
        if (Trace)
            RosJobComponent.JobStarted = (c, key) =>
                Console.WriteLine($"      {traceClock.Elapsed.TotalSeconds,7:0.000}  {c.NickName,-20} job start {(key.Length > 110 ? key[..110] + "…" : key)}");
        if (Trace)
            RosJobComponent.JobFinished = (c, seconds) =>
                Console.WriteLine($"      {traceClock.Elapsed.TotalSeconds,7:0.000}  {c.NickName,-20} job done after {seconds * 1000:0} ms" +
                    $" (schedule pending: {c.OnPingDocument()?.ScheduleDelay != ScheduleInactive})");
        using var doc = new GH_Document { Enabled = true };
        var d = BuildRos(doc, run: true);
        Solve(doc);

        Check(WaitFor(doc, () => d.Connect.Message == "ready", 150, "ROS Connect ready"), $"ROS Connect: {d.Connect.Message}; {Messages(d.Connect)}");
        Check(WaitFor(doc, () => Out(d.State, 0).Count == 6, 10, "robot state"), $"ROS Robot State: six joints ({Messages(d.State)})");
        Check(Out(d.State, 2) is [GH_Plane] && Out(d.State, 3) is [GH_Number g] && g.Value > 0, "ROS Robot State: TCP plane and gripper opening");
        Check(WaitFor(doc, () => d.Scene.Message == "2 objects", 20, "scene"), $"ROS Scene: table and block sent ({d.Scene.Message}; {Messages(d.Scene)})");
        Check(WaitFor(doc, () => Out(d.Ik, 2).Count == 2, 20, "IK"), $"ROS IK answered ({Messages(d.Ik)})");
        Check(Out(d.Ik, 2).All(v => v is GH_Boolean { Value: true }) && Out(d.Ik, 0).Count == 2, "ROS IK: both goals solved, two JointTargets");
        Check(WaitFor(doc, () => Out(d.Fk, 2).Count == 2, 20, "FK"), "ROS FK answered");
        Check(Out(d.Fk, 2).All(v => v is GH_Number { Value: < 0.001 }), $"ROS FK: MoveIt = plugin FK ({string.Join(", ", Out(d.Fk, 2))} mm)");
        var fkTcp = Out(d.Fk, 0).Cast<GH_Plane>().Select(p => p.Value).ToArray();
        Check(fkTcp.Length == 2 && fkTcp[0].Origin.DistanceTo(GoalA) < 0.5 && fkTcp[1].Origin.DistanceTo(GoalB) < 0.5,
            $"IK + FK: the TCP lands on the goals ({string.Join(", ", fkTcp.Select(p => p.Origin.ToString()))})");
        Check(WaitFor(doc, () => d.Plan.Message.EndsWith("targets", StringComparison.Ordinal) || d.Plan.RuntimeMessageLevel == GH_RuntimeMessageLevel.Error, 60, "plan"),
            $"ROS Plan answered ({d.Plan.Message}; {Messages(d.Plan)})");
        Console.WriteLine("    " + string.Join(" / ", Out(d.Plan, 3)).Replace("\n", " / "));
        Check(Out(d.Plan, 0).Count >= 3 && Out(d.Plan, 2) is [GH_Curve], $"ROS Plan: {Out(d.Plan, 0).Count} targets and a TCP path");
        Check(d.Program.RuntimeMessages(GH_RuntimeMessageLevel.Error).Count == 0 && Out(d.Program, 0).Count == 1,
            $"Robots Create Program takes the planned targets ({Messages(d.Program)})");
        if (Trace && Out(d.Program, 0) is [var programGoo] && RobotsBridge.Current is { } rb && d.Program.RuntimeMessages(GH_RuntimeMessageLevel.Error).Count == 0)
        {
            var timer = Stopwatch.StartNew();
            int samples = rb.SampleProgram(programGoo, 0.1).Length;
            Console.WriteLine($"      SampleProgram: {samples} samples in {timer.ElapsedMilliseconds} ms");
        }
        Check(WaitFor(doc, () => d.CheckPlan.Message.Contains("valid"), 60, "check planned program"), $"ROS Check of the planned program answered ({d.CheckPlan.Message}; {Messages(d.CheckPlan)})");
        Check(d.CheckPlan.Message.EndsWith(" valid", StringComparison.Ordinal) && !d.CheckPlan.Message.Contains("invalid"),
            $"ROS Check: the planned program is free of collisions ({d.CheckPlan.Message}; {Messages(d.CheckPlan)})");
        Check(WaitFor(doc, () => d.CheckDirect.Message.Contains("valid"), 60, "check unplanned program"), $"ROS Check of the unplanned program answered ({d.CheckDirect.Message}; {Messages(d.CheckDirect)})");
        string hit = string.Join(" ", Out(d.CheckDirect, 2).OfType<GH_String>().Select(s => s.Value).Where(s => s.Length > 0).Distinct().Take(2));
        Check(d.CheckDirect.Message.Contains("invalid") && hit.Contains("block"), $"ROS Check: the unplanned program hits the block ({d.CheckDirect.Message}: {hit})");

        // Delete the scene component: its objects leave MoveIt, and the unplanned program becomes valid.
        doc.RemoveObject(d.Scene, false);
        Check(WaitFor(doc, () => d.CheckDirect.Message.EndsWith(" valid", StringComparison.Ordinal) && !d.CheckDirect.Message.Contains("invalid"), 30, "scene removed"),
            $"ROS Scene deleted: its objects are gone ({d.CheckDirect.Message})");

        if (Trace && Out(d.Connect, 0) is [GH_RosConnection { Value: { } traced }])
            foreach (var line in traced.RecentLog) Console.WriteLine("      log: " + line);
        d.Run.Value = false;
        d.Run.ExpireSolution(false);
        doc.NewSolution(false);
        Pump(0.5);
        Check(d.Connect.Message == "off" && Out(d.Connect, 0).Count == 0, "Run false: disconnected");
        Console.WriteLine($"  (scheduled solutions run for the missing editor: {scheduled})");
    }

    static void RosExample(string path)
    {
        using var doc = new GH_Document { Enabled = true };
        BuildRos(doc, run: false);
        // Claude or Codex can read this definition and Rhino while someone tests it (Access Read).
        var agent = AddAgentGroup(doc, 470, 1330).Agent;
        foreach (var g in doc.Objects.OfType<GH_Group>().Where(g => g.NickName.Contains("Agent Connector"))) g.NickName = "7  Agent Connector (Claude, Codex)";
        Solve(doc);
        foreach (var o in doc.Objects) o.Attributes.ExpireLayout();
        foreach (var o in doc.Objects) o.Attributes.PerformLayout();
        if (!new GH_DocumentIO(doc).SaveQuiet(path)) throw new IOException(path);
        agent.Locked = true;
        Check(File.Exists(path), "saved " + path);
    }
}
