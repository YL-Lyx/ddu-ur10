using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using DDU.UR10.Core.Teleop;
using DDU.UR10.GH.Bridge;
using DDU.UR10.GH.Components.Teleop;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Runtime.InProcess;

namespace DDU.UR10.GH.Smoke;

/// <summary>
/// Builds UR Cell → EGH Gripper → UR Teleop → Teleop Recorder in a headless Grasshopper document, solves it and checks
/// the outputs, in simulation. Never connects to a robot or a gripper.
/// </summary>
internal static partial class Smoke
{
    static int failures, passes;

    static void Check(bool ok, string what)
    {
        if (ok) passes++;
        else failures++;
        Console.WriteLine($"  {(ok ? "pass" : "FAIL")}  {what}");
    }

    static string pluginFolder = "";

    public static int Run(string[] args, string robotsDir, string pluginDir)
    {
        pluginFolder = pluginDir;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        // Agent Connectors start when a definition opens: never touch the user's real connector.json.
        string agentDir = Path.Combine(Path.GetTempPath(), "ddu-smoke-agent-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("DDU_UR10_AGENT_FILE", Path.Combine(agentDir, "connector.json"));
        var sw = Stopwatch.StartNew();
        using var core = new RhinoCore(["/nosplash"], WindowStyle.NoWindow);
        if (args.Length >= 2 && args[0] == "--write-example") return Example.Write(args[1]);
        Console.WriteLine($"Rhino {RhinoApp.Version} started headless in {sw.ElapsedMilliseconds} ms");
        noRobots = args.Contains("--no-robots");
        if (!noRobots)
        {
            try
            {
                Assembly.LoadFrom(Path.Combine(robotsDir, "Robots.dll"));
                Assembly.LoadFrom(Path.Combine(robotsDir, "Robots.gha"));
            }
            catch (Exception e) { Console.WriteLine("Robots not loaded: " + e.Message); }
        }
        Console.WriteLine("Robots bridge: " + RobotsBridge.Status);
        try
        {
            if (args is ["--robots-example", var source, var dest]) RobotsExample(source, dest);
            else if (args is ["--egh-example", var tutorial, var record, var example]) RobotsExample(tutorial, example, record);
            else if (args is ["--add-agent", var gh, var output]) AddAgentTo(gh, output);
            else if (args is ["--teleop-notes", var teleop, var teleopOut]) TeleopNotes(teleop, teleopOut);
            else if (args is ["--check-definition", var definition]) CheckDefinition(definition, null);
            else if (args is ["--check-definition", var definition2, var prefix]) CheckDefinition(definition2, prefix);
            else if (args.Contains("--agent")) Agent();
            else if (args.Contains("--ros")) RosLive();
            else if (args is ["--ros-example", var rosExample]) RosExample(rosExample);
            else
            {
                InstallChecks();
                Body(RobotsBridge.Current is not null);
                Agent();
            }
        }
        catch (Exception e)
        {
            failures++;
            Console.WriteLine("  FAIL  unexpected " + e);
        }
        try { if (Directory.Exists(agentDir)) Directory.Delete(agentDir, true); } catch (Exception) { }
        LoadedFrom();
        Console.WriteLine($"{passes} passed, {failures} failed ({sw.ElapsedMilliseconds} ms)");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>Where every DDU and Robots assembly came from. Release checks need to know that the tested copy is the
    /// packaged one, and a second copy of the same assembly (e.g. from a Grasshopper developer folder) is a failure.</summary>
    static void LoadedFrom()
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.GetName().Name is { } n && (n.StartsWith("DDU", StringComparison.Ordinal) || n.StartsWith("Robots", StringComparison.Ordinal)))
            .Where(a => a.GetName().Name != "DDU.UR10.GH.Smoke")
            .Select(a => (Name: a.GetName().Name!, Version: a.GetName().Version, Location: a.IsDynamic ? "(dynamic)" : a.Location))
            .OrderBy(a => a.Name).ToList();
        foreach (var a in loaded) Console.WriteLine($"    loaded {a.Name} {a.Version} from {a.Location}");
        var twice = loaded.GroupBy(a => a.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Check(twice.Count == 0, "each DDU and Robots assembly is loaded once" + (twice.Count > 0 ? ": twice " + string.Join(", ", twice) : ""));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pluginFolder)) + Path.DirectorySeparatorChar;
        var elsewhere = loaded.Where(a => a.Name.StartsWith("DDU", StringComparison.Ordinal)
                                          && !a.Location.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                              .Select(a => a.Name).ToList();
        Check(elsewhere.Count == 0, "every DDU assembly comes from the plugin folder"
                                    + (elsewhere.Count > 0 ? ": not " + string.Join(", ", elsewhere) : ""));
        if (noRobots)
        {
            // A PC without Robots cannot be faked once Grasshopper loads its libraries: on a PC that has Robots it
            // appears then. Required: nothing of ours pulls it in, and the plain-data checks above ran before that.
            Check(RobotsLoadedBy is null or "Grasshopper's library loader",
                "--no-robots: Robots was not loaded by DDU code" + (RobotsLoadedBy is null ? " (never loaded)" : $" (later loaded by {RobotsLoadedBy}, as installed on this PC)"));
        }
    }

    /// <summary>Second copies (package + developer folder, user + all users) are found; the loaded copy is not.</summary>
    static void InstallChecks()
    {
        string root = Path.Combine(Path.GetTempPath(), "ddu-install-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            string package = Path.Combine(root, "packages", "8.0", "DDU-UR10"), dev = Path.Combine(root, "dev folder ü");
            Directory.CreateDirectory(Path.Combine(package, "0.1.0"));
            Directory.CreateDirectory(dev);
            string packaged = Path.Combine(package, "0.1.0", InstallCheck.FileName), manual = Path.Combine(dev, InstallCheck.FileName);
            File.WriteAllText(packaged, "");
            Check(InstallCheck.OtherCopies(packaged, [package], [dev]).Count == 0, "install check: one copy, nothing reported");
            File.WriteAllText(manual, "");
            var others = InstallCheck.OtherCopies(packaged, [package], [dev, "", Path.Combine(root, "missing")]);
            Check(others.Count == 1 && others[0] == Path.GetFullPath(manual), "install check: a developer-folder copy next to the package is reported");
            Check(InstallCheck.Describe(packaged, others).Contains("Package Manager"), "install check: the message says how to keep one");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    static bool noRobots;
    internal static string? RobotsLoadedBy;

    static T Add<T>(GH_Document doc, T obj) where T : IGH_DocumentObject
    {
        obj.CreateAttributes();
        doc.AddObject(obj, false);
        return obj;
    }

    static void Set<TParam, TGoo>(IGH_Param p, TGoo value) where TParam : GH_PersistentParam<TGoo> where TGoo : class, IGH_Goo
    {
        var param = (TParam)p;
        param.PersistentData.Clear();
        param.PersistentData.Append(value);
        param.ExpireSolution(false);
    }

    static void SetBool(IGH_Param p, bool v) => Set<Param_Boolean, GH_Boolean>(p, new GH_Boolean(v));
    static void SetText(IGH_Param p, string v) => Set<Param_String, GH_String>(p, new GH_String(v));

    static List<IGH_Goo> Out(IGH_Component c, int i) => c.Params.Output[i].VolatileData.AllData(true).ToList();

    static string Messages(IGH_ActiveObject c) =>
        string.Join(" | ", c.RuntimeMessages(GH_RuntimeMessageLevel.Error).Concat(c.RuntimeMessages(GH_RuntimeMessageLevel.Warning)));

    static void Solve(GH_Document doc)
    {
        doc.NewSolution(false);
        Pump(0.02);
    }

    static void Pump(double seconds)
    {
        var end = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
        do
        {
            RhinoApp.Wait();
            Thread.Sleep(5);
        } while (Stopwatch.GetTimestamp() < end);
    }

    static void Body(bool robots)
    {
        var doc = new GH_Document();
        doc.Enabled = true;

        Console.WriteLine("UR Cell");
        var cell = Add(doc, new CellComponent());
        Solve(doc);
        var cellOut = Out(cell, 0);
        Check(cellOut.Count == 1 && cellOut[0] is GH_Cell { Value.Name: "Ginger" }, "cell Ginger read from %APPDATA%\\DDU_UR10\\cells");
        Check(Out(cell, 2).Count == 12, $"12 cell objects ({Out(cell, 2).Count})");
        Check(Out(cell, 3).Count == 1, "1 keep-out zone (base_column)");
        Check(Out(cell, 4).Count == 6, "home: 6 joints");
        Console.WriteLine("    " + ((GH_String)Out(cell, 1)[0]).Value.Replace("\n", "\n    "));

        Console.WriteLine("EGH Gripper (Sim)");
        var gripper = Add(doc, new GripperComponent());
        gripper.Params.Input[1].AddSource(cell.Params.Output[0]);
        Solve(doc);
        Check(Messages(gripper) == "", "no errors: " + Messages(gripper));
        Check(Out(gripper, 1) is [GH_Number { Value: 78.0 }], "width 78 mm");
        Check(Out(gripper, 0) is [GH_Gripper], "gripper output");
        Check(!robots || Out(gripper, 3).Count == 1, "Robots tool");

        Console.WriteLine("UR Teleop (Sim, Run)");
        var teleop = Add(doc, new TeleopComponent());
        teleop.Params.Input[1].AddSource(cell.Params.Output[0]);
        teleop.Params.Input[3].AddSource(gripper.Params.Output[0]);
        SetBool(teleop.Params.Input[5], true);
        Solve(doc);
        Pump(1.3);
        Solve(doc);
        string msg = Messages(teleop);
        Check(!msg.Contains("Error", StringComparison.OrdinalIgnoreCase) &&
              teleop.RuntimeMessages(GH_RuntimeMessageLevel.Error).Count == 0, "no errors (warnings: " + msg + ")");
        var joints = Out(teleop, 0).OfType<GH_Number>().Select(n => n.Value).ToArray();
        var home = CellConfig.Ginger().HomeRad;
        Check(joints.Length == 6 && joints.Zip(home, (a, b) => Math.Abs(a - b)).Max() < 1e-6, "joints = Ginger home (the arm did not move)");
        Check(Out(teleop, 1) is [GH_Plane], "TCP plane");
        if (Out(teleop, 1) is [GH_Plane tcp])
            Check(Math.Abs(tcp.Value.Origin.Y - (-820.0)) < 1.0 && Math.Abs(tcp.Value.Origin.Z - 210.06) < 1.0,
                $"TCP at (x, -820, 210) mm: {tcp.Value.Origin}");
        Check(!robots || Out(teleop, 2).Count == 1 && Out(teleop, 2)[0].TypeName.Contains("Target"), "Robots target: " +
              string.Join(",", Out(teleop, 2).Select(g => g.TypeName)));
        string status = Out(teleop, 3) is [GH_String s] ? s.Value : "";
        Check(status.Contains("Mode: simulation"), "status says simulation");
        Console.WriteLine("    " + status.Replace("\n", "\n    "));
        Check(Out(teleop, 4) is [GH_TeleopSession { Value.Session: not null }], "session output with a running session");
        var session = teleop.Session;
        Check(session?.Status?.CycleHz > 100, $"sim control loop {session?.Status?.CycleHz:F0} Hz");
        Check(session?.History.Range.Last > 0, "joint history filled");

        Console.WriteLine("Display meshes");
        Check(TeleopDisplay.Arm(home, 1000).Count == 8, "arm: 8 meshes");
        Check(TeleopDisplay.Gripper(home, 0.1875, 40, 78, null, 1000).Count == 3, "simple gripper: 3 meshes");
        var scene = TeleopDisplay.BuildCell(CellConfig.Ginger(), [], 1000);
        Check(scene.Objects.Count == 12 && scene.KeepOut.Count == 1, "cell scene: 12 objects, 1 keep-out");

        Console.WriteLine("Teleop Recorder");
        var rec = Add(doc, new RecorderComponent());
        rec.Params.Input[0].AddSource(teleop.Params.Output[4]);
        rec.Params.Input[7].AddSource(gripper.Params.Output[3]);
        Solve(doc);
        Check(Out(rec, 1).Count == 0, "starts empty");
        SetBool(rec.Params.Input[1], true);
        Solve(doc);
        SetBool(rec.Params.Input[1], false);
        Solve(doc);
        SetBool(rec.Params.Input[1], true);
        Solve(doc);
        Check(Out(rec, 1).Count == 2, $"2 poses after two presses ({Out(rec, 1).Count})");
        Check(Out(rec, 2).Count == 2, "gripper opening per pose");
        Check(!robots || Out(rec, 3).Count == 2, "2 Robots targets");
        SetBool(rec.Params.Input[2], true);
        Solve(doc);
        Check(Out(rec, 1).Count == 1, "Undo deletes the last pose");
        SetText(rec.Params.Input[4], "Cartesian");
        Solve(doc);
        Check(!robots || Out(rec, 3).Count == 1 && Out(rec, 3)[0].ToString()!.Contains("Cartesian", StringComparison.OrdinalIgnoreCase),
            "Cartesian target: " + (Out(rec, 3).FirstOrDefault()?.ToString() ?? "-"));

        var archive = new GH_Archive();
        archive.AppendObject(rec, "rec");
        string xml = archive.Serialize_Xml();
        var archive2 = new GH_Archive();
        archive2.Deserialize_Xml(xml);
        var rec2 = new RecorderComponent();
        archive2.ExtractObject(rec2, "rec");
        rec2.CreateAttributes();
        var doc2 = new GH_Document { Enabled = true };
        doc2.AddObject(rec2, false);
        doc2.NewSolution(false);
        Check(Out(rec2, 1).Count == 1, $"recorded pose survives saving and reading the .gh ({Out(rec2, 1).Count}; {Messages(rec2)}; {(Out(rec2, 4) is [GH_String info] ? info.Value : "-")})");
        doc2.Dispose();

        Console.WriteLine("Rehearse and Real");
        SetText(teleop.Params.Input[4], "Rehearse");
        Solve(doc);
        Pump(0.3);
        Solve(doc);
        status = Out(teleop, 3) is [GH_String s2] ? s2.Value : "";
        Check(status.Contains("real-robot rules") && status.Contains("Dead-man (L1): released"), "rehearse: dead-man needed");
        SetBool(teleop.Params.Input[5], false);
        Solve(doc);
        SetText(teleop.Params.Input[4], "Real");
        SetBool(teleop.Params.Input[5], true);
        var noLimits = CellConfig.Simulation();
        Set<Param_GenericObject, IGH_Goo>(teleop.Params.Input[1], new GH_Cell(noLimits));
        teleop.Params.Input[1].RemoveAllSources();
        Solve(doc);
        Check(teleop.RuntimeMessages(GH_RuntimeMessageLevel.Error).Any(m => m.Contains("no limits")), "real refused without limits: " + Messages(teleop));
        Check(teleop.Session is null, "no session in refused real mode");

        Console.WriteLine("Stop");
        SetText(teleop.Params.Input[4], "Sim");
        teleop.Params.Input[1].AddSource(cell.Params.Output[0]);
        SetBool(teleop.Params.Input[5], false);
        Solve(doc);
        Check(teleop.Session is null && Out(teleop, 3) is [GH_String { Value: var off }] && off.StartsWith("Off"), "Run false stops the session");
        Check(Out(teleop, 0).Count == 6, "joints still shown when off");

        doc.RemoveObject(teleop, false);
        doc.RemoveObject(gripper, false);
        doc.Dispose();
    }
}
