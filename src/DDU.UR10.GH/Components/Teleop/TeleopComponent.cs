using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Teleop;
using DDU.UR10.GH.Bridge;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>
/// ① UR Teleop: drive a UR10 with a DualSense, in simulation or on the real robot, and show it live in Rhino.
/// The arm only moves from the controller; this component never moves it by itself.
/// </summary>
public sealed class TeleopComponent : GH_Component
{
    static readonly Guid Id = new("5f0c2b8e-3a71-4d8e-9b0a-6c1d2e4f7a90");

    readonly Guid owner = Guid.NewGuid();          // this object, also after copy / paste (InstanceGuid may repeat)
    readonly TeleopHandle handle;
    TeleopSession? session;
    string sessionKey = "";
    string? claimedRobot;
    CellConfig? cell;                               // the cell the session runs with (obstacles added)
    TeleopDisplay.CellScene? scene;
    BoundingBox bounds = BoundingBox.Empty;
    GripperHandle? gripper;
    System.Threading.Timer? timer;
    long lastSolveTicks;
    string lastSignature = "";
    string lastDrawSignature = "";
    double refreshHz = 10;
    bool showCell = true;
    bool awake;
    bool confirmPending;
    bool confirmDeclined;   // "No" to the cell question: not asked again until Run goes off and on
    readonly object logGate = new();
    readonly List<TeleopMessage> recent = [];
    double[]? idleJoints;                           // drawn while not running

    public TeleopComponent()
        : base("UR Teleop", "Teleop",
            "Drives a UR10 with a DualSense controller, in simulation or on the real robot, and shows the arm live in Rhino. " +
            "Hold L1 (real robot / rehearsal) and use the sticks; the arm never moves by itself. Right-click for the status panel.",
            DDU_UR10Info.Tab, "Teleop")
    {
        handle = new TeleopHandle(owner, () => session);
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => TeleopIcons.Teleop;

    internal TeleopSession? Session => session;
    internal TeleopHandle Handle => handle;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Robot", "Robot",
            "Optional Robots RobotSystem (UR10). Not needed: the plugin has its own UR10 model.", GH_ParamAccess.item);
        p.AddGenericParameter("Cell", "Cell",
            "The robot cell: a UR Cell component, or a cell name such as Ginger (file in %APPDATA%\\DDU_UR10\\cells). " +
            "Gives the robot address, limits, home pose and surroundings. Without it: simulation only, no limits.",
            GH_ParamAccess.item);
        p.AddGeometryParameter("Obstacles", "Obstacles",
            "Extra obstacles (boxes, Breps, meshes): the arm keeps away from their bounding boxes, like from the cell's objects.",
            GH_ParamAccess.list);
        p.AddGenericParameter("Gripper", "Gripper", "Output of EGH Gripper. ✕ closes, ○ open (with L1).", GH_ParamAccess.item);
        p.AddTextParameter("Mode", "Mode",
            "Sim = simulation. Rehearse = simulation with the real-robot rules (hold L1, slow start, the cell's limits). " +
            "Real = the robot of the cell.", GH_ParamAccess.item, "Sim");
        p.AddBooleanParameter("Run", "Run", "Connect a Toggle. True starts the controller and the arm; false stops them.",
            GH_ParamAccess.item, false);
        for (int i = 0; i < 4; i++) p[i].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddNumberParameter("Joints", "Joints", "6 joint angles in radians, the same values as on the UR controller.", GH_ParamAccess.list);
        p.AddPlaneParameter("TCP", "TCP", "The TCP (between the finger inserts) in robot base coordinates = Rhino world.", GH_ParamAccess.item);
        p.AddGenericParameter("Target", "Target", "With Robots installed: a Robots JointTarget of the current pose (with the gripper's tool).",
            GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "Mode, controller, speed, dead-man, lock, limits, robot, gripper and the latest messages.",
            GH_ParamAccess.item);
        p.AddGenericParameter("Session", "Session", "For Teleop Recorder and DDU Camera: the run's joint history and status.",
            GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? robotIn = null, cellIn = null, gripperIn = null;
        da.GetData(0, ref robotIn);
        da.GetData(1, ref cellIn);
        var obstacles = new List<GeometryBase>();
        da.GetDataList(2, obstacles);
        da.GetData(3, ref gripperIn);
        string modeText = "Sim";
        da.GetData(4, ref modeText);
        bool run = false;
        da.GetData(5, ref run);
        lastSolveTicks = Stopwatch.GetTimestamp();
        double units = TeleopInputs.UnitsPerMetre;

        da.SetData(4, new GH_TeleopSession(handle));

        var baseCell = TeleopInputs.Cell(cellIn, out string? cellError);
        if (cellError is not null) AddRuntimeMessage(GH_RuntimeMessageLevel.Error, cellError);
        if (!TeleopInputs.Mode(modeText, out var mode))
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Mode '{modeText}': use Sim, Rehearse or Real.");
            StopSession();
            return;
        }
        gripper = TeleopInputs.Gripper(gripperIn);
        if (gripperIn is not null && gripper is null)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Gripper: connect the output of EGH Gripper.");
        if (robotIn is not null)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Robot: the built-in UR10 model is used for motion and display.");

        var extra = obstacles.Where(g => g is not null).Select((g, i) => ($"obstacle {i + 1}", g.GetBoundingBox(true)))
            .Where(x => x.Item2.IsValid).ToList();
        var effective = WithObstacles(baseCell, extra, units);

        if (!run)
        {
            StopSession();
            confirmDeclined = false;
            cell = effective;
            scene = TeleopDisplay.BuildCell(effective, extra, units);
            bounds = TeleopDisplay.Bounds(effective, extra, units);
            idleJoints ??= effective?.HomeRad ?? TeleopEngine.SimHome;
            Message = "Off";
            da.SetData(3, "Off. Set Run to true to start (" + ModeName(mode) + ").");
            OutputPose(da, idleJoints, effective, units);
            return;
        }

        if (mode == TeleopMode.Real && !CheckReal(effective, out string realProblem))
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, realProblem);
            StopSession();
            Message = "Real: refused";
            da.SetData(3, realProblem);
            return;
        }
        if (mode == TeleopMode.Real && effective is { ConfirmedByUser: false } && confirmDeclined)
        {
            StopSession();
            Message = "Real: off";
            string off = $"Real mode is off: you answered that the limits of cell {effective.Name} do not describe the real cell. " +
                         "Correct the cell file (right-click UR Cell), then set Run to false and true again.";
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, off);
            da.SetData(3, off);
            return;
        }
        if (mode == TeleopMode.Real && effective is { ConfirmedByUser: false })
        {
            StopSession();
            Message = "Confirm the cell";
            da.SetData(3, "Waiting for your answer: do the limits of cell " + effective.Name + " describe the real cell?");
            AskConfirmation(baseCell!);
            return;
        }

        string key = $"{mode}|{effective?.ToJson()}";
        if (session is null || key != sessionKey)
        {
            StopSession();
            try { StartSession(mode, effective); }
            catch (Exception e)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message);
                StopSession();
                Message = "Error";
                da.SetData(3, e.Message);
                return;
            }
            sessionKey = key;
            cell = effective;
            scene = TeleopDisplay.BuildCell(effective, extra, units);
            bounds = TeleopDisplay.Bounds(effective, extra, units);
        }
        session!.Gripper = gripper?.Gripper;

        var st = session.Status;
        if (st is null)
        {
            Message = ModeName(mode);
            da.SetData(3, "Starting…");
            return;
        }
        OutputPose(da, st.Q, cell, units);
        da.SetData(3, StatusText(st));
        Message = ShortStatus(st);
        lastSignature = Signature(st);
        if (st.Locked.Length > 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "LOCKED: " + st.Locked + " (PS unlocks)");
        if (!st.PadConnected) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, st.PadText);
    }

    void OutputPose(IGH_DataAccess da, double[] q, CellConfig? c, double units)
    {
        double tcpZ = (c?.TcpZMm ?? 187.5) / 1000;
        da.SetDataList(0, q.Select(x => new GH_Number(x)));
        var tcp = UR10Kinematics.Forward(q) * Pose.Translation(0, 0, tcpZ);
        da.SetData(1, TeleopDisplay.ToPlane(tcp, units));
        var robots = RobotsBridge.Current;
        if (robots is not null)
        {
            IGH_Goo? tool = gripper is null ? null
                : robots.MakeTool("EGH", new Plane(new Point3d(0, 0, tcpZ * units), Vector3d.XAxis, Vector3d.YAxis));
            da.SetData(2, robots.MakeJointTarget((double[])q.Clone(), tool, null, null));
        }
    }

    static CellConfig? WithObstacles(CellConfig? baseCell, List<(string Name, BoundingBox Box)> extra, double units)
    {
        if (extra.Count == 0) return baseCell;
        var c = baseCell is null ? CellConfig.Simulation() : CellConfig.FromJson(baseCell.ToJson());
        c.ConfirmedByUser = baseCell?.ConfirmedByUser ?? false;
        double mm = 1000 / units;
        c.Objects = c.Objects.Concat(extra.Select(x => new BoxMm
        {
            Name = x.Name,
            Box = [x.Box.Min.X * mm, x.Box.Min.Y * mm, x.Box.Min.Z * mm, x.Box.Max.X * mm, x.Box.Max.Y * mm, x.Box.Max.Z * mm],
        })).ToArray();
        return c;
    }

    bool CheckReal(CellConfig? c, out string problem)
    {
        problem = "";
        if (c is null) problem = "Real mode needs a cell: connect a UR Cell component (or a cell name) to Cell.";
        else if (c.Limits is null) problem = $"Cell {c.Name} has no limits: real mode is refused. Add the limits to its file.";
        else if (string.IsNullOrWhiteSpace(c.RobotIp)) problem = $"Cell {c.Name} has no robot address (robot_ip).";
        else if (!RealLinks.IsFree("robot " + c.RobotIp, owner, out problem)) { }
        else return true;
        return false;
    }

    void StartSession(TeleopMode mode, CellConfig? c)
    {
        IArmLink? arm = null;
        if (mode == TeleopMode.Real)
        {
            string key = "robot " + c!.RobotIp;
            if (!RealLinks.TryClaim(key, owner, out string reason)) throw new InvalidOperationException(reason);
            claimedRobot = key;
            arm = RealLinks.CreateArm(c);
        }
        var s = new TeleopSession(mode, c, arm, pad: null, gripper: gripper?.Gripper);
        s.Message += OnMessage;
        s.PanelToggled += OnPanelToggled;
        session = s;
        PluginLifetime.Register(s);
        s.Start();
        if (!awake)
        {
            KeepAwake.Acquire();
            awake = true;
        }
        timer ??= new System.Threading.Timer(_ => Tick(), null, 33, 33);
        if (mode == TeleopMode.Real || s.Engine.Panel) RhinoApp.InvokeOnUiThread((Action)(() => StatusPanel.ShowFor(this)));
    }

    void StopSession()
    {
        var s = session;
        session = null;
        sessionKey = "";
        if (s is not null)
        {
            idleJoints = s.Status?.Q;
            s.Message -= OnMessage;
            s.PanelToggled -= OnPanelToggled;
            PluginLifetime.Unregister(s);
            s.Dispose();
        }
        if (claimedRobot is not null)
        {
            RealLinks.Release(claimedRobot, owner);
            claimedRobot = null;
        }
        if (awake)
        {
            KeepAwake.Release();
            awake = false;
        }
        timer?.Dispose();
        timer = null;
    }

    void OnMessage(TeleopMessage m)
    {
        lock (logGate)
        {
            recent.Add(m);
            if (recent.Count > 12) recent.RemoveAt(0);
        }
    }

    void OnPanelToggled(bool on) => RhinoApp.InvokeOnUiThread((Action)(() =>
    {
        if (on) StatusPanel.ShowFor(this);
        else StatusPanel.CloseFor(this);
    }));

    void AskConfirmation(CellConfig c)
    {
        if (confirmPending) return;
        confirmPending = true;
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            try
            {
                var lim = new CellLimits(c);
                string text =
                    $"First real connection to cell {c.Name} (robot {c.RobotIp}).\n\n" +
                    "Do these values describe the real cell?\n\n" +
                    $"{lim.Describe()}\n\n" +
                    $"Home: {string.Join(", ", c.HomeDeg.Select(d => d.ToString("F1", CultureInfo.InvariantCulture)))} deg\n" +
                    $"Speed cap {c.Speeds.CapMps * 1000:F0} mm/s, start speed {c.Speeds.SlowMps * 1000:F0} mm/s\n\n" +
                    $"File: {c.FilePath ?? "(not saved)"}\n\n" +
                    "Yes: they describe the cell (saved in the cell file; you are asked once). No: real mode stays off.";
                var answer = MessageBox.Show(text, "UR Teleop: real cell", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (answer == DialogResult.Yes)
                {
                    c.ConfirmedByUser = true;
                    c.ConfirmedAtUtc = DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture);
                    try { c.Save(); }
                    catch (Exception e) { MessageBox.Show("Could not save the cell file: " + e.Message, "UR Teleop"); }
                }
                else confirmDeclined = true;
            }
            finally
            {
                confirmPending = false;
                ExpireSolution(true);
            }
        }));
    }

    // ------------------------------------------------------------------ live refresh

    void Tick()
    {
        try
        {
            var st = session?.Status;
            if (st is null) return;
            string draw = DrawSignature(st);
            bool redraw = draw != lastDrawSignature;
            lastDrawSignature = draw;
            double since = (Stopwatch.GetTimestamp() - lastSolveTicks) / (double)Stopwatch.Frequency;
            string sig = Signature(st);
            bool expire = sig != lastSignature && (refreshHz <= 0 ? st.Motion == TeleopMotion.None && !Moving(st) : since >= 1.0 / refreshHz);
            if (!redraw && !expire) return;
            RhinoApp.InvokeOnUiThread((Action)(() => OnUi(redraw, expire)));
        }
        catch (Exception e)
        {
            Debug.WriteLine("UR Teleop timer: " + e.Message);
        }
    }

    static bool Moving(TeleopStatus st) => st.Qd.Any(v => Math.Abs(v) > 1e-4);

    void OnUi(bool redraw, bool expire)
    {
        if (session is null) return;
        var doc = OnPingDocument();
        if (doc is null) return;
        if (expire && doc.Enabled && !Locked)
        {
            lastSolveTicks = Stopwatch.GetTimestamp();
            doc.ScheduleSolution(1, _ => ExpireSolution(false));
        }
        else if (redraw && !Hidden) RhinoDoc.ActiveDoc?.Views.ActiveView?.Redraw();
    }

    static string Signature(TeleopStatus st)
    {
        var sb = new StringBuilder();
        foreach (double v in st.Q) sb.Append(Math.Round(v, 5).ToString(CultureInfo.InvariantCulture)).Append(',');
        sb.Append(st.Locked).Append('|').Append(st.Servo).Append('|').Append(st.PadConnected).Append('|').Append(st.LinkState)
          .Append('|').Append(st.Deadman).Append('|').Append(st.Speed).Append('|').Append(st.WaitingForNeutral).Append(st.WaitingForArm)
          .Append('|').Append(st.LimitHit is null ? "-" : string.Join(",", st.LimitHit)).Append('|').Append(st.RobotProblem)
          .Append('|').Append(st.Gripper is { } g ? Math.Round(g.WidthMm, 1) + g.Message + g.LastResult : "");
        return sb.ToString();
    }

    static string DrawSignature(TeleopStatus st)
    {
        var sb = new StringBuilder();
        foreach (double v in st.Q) sb.Append(Math.Round(v, 5).ToString(CultureInfo.InvariantCulture)).Append(',');
        sb.Append(st.LimitHit is null ? "" : string.Join(",", st.LimitHit));
        if (st.Gripper is { } g) sb.Append('|').Append(Math.Round(g.WidthMm, 1));
        return sb.ToString();
    }

    // ------------------------------------------------------------------ display

    public override BoundingBox ClippingBox => bounds.IsValid ? bounds : new BoundingBox(-2000, -2000, -2000, 2000, 2000, 2000);

    public override bool IsPreviewCapable => true;

    public override void DrawViewportMeshes(IGH_PreviewArgs args)
    {
        if (Hidden || Locked) return;
        double units = TeleopInputs.UnitsPerMetre;
        var st = session?.Status;
        double[]? q = st?.Q ?? idleJoints;
        if (showCell && scene is not null) TeleopDisplay.DrawCell(args.Display, scene, st?.LimitHit);
        if (q is null) return;
        foreach (var (m, mat) in TeleopDisplay.Arm(q, units)) args.Display.DrawMeshShaded(m, mat);
        double tcpZ = (cell?.TcpZMm ?? 187.5) / 1000;
        var g = st?.Gripper ?? gripper?.Gripper.Snapshot;
        double open = gripper?.OpenWidthMm ?? 78;
        if (gripper is not null || cell?.Gripper.Type == "EGH")
            foreach (var (m, mat) in TeleopDisplay.Gripper(q, tcpZ, g?.WidthMm ?? open, open, gripper, units))
                args.Display.DrawMeshShaded(m, mat);
    }

    public override void DrawViewportWires(IGH_PreviewArgs args)
    {
        if (Hidden || Locked) return;
        var q = session?.Status?.Q ?? idleJoints;
        if (q is null) return;
        TeleopDisplay.DrawTcp(args.Display, q, (cell?.TcpZMm ?? 187.5) / 1000, TeleopInputs.UnitsPerMetre);
    }

    // ------------------------------------------------------------------ status text

    internal static string ModeName(TeleopMode m) => m switch
    {
        TeleopMode.Sim => "simulation",
        TeleopMode.Rehearse => "simulation, real-robot rules",
        _ => "REAL ROBOT",
    };

    static string ShortStatus(TeleopStatus st)
    {
        if (st.Locked.Length > 0) return "LOCKED";
        if (!st.PadConnected) return "No controller";
        if (st.WaitingForNeutral) return "Let go of the sticks";
        if (st.WaitingForArm) return "Press L1";
        string m = st.Mode switch { TeleopMode.Sim => "Sim", TeleopMode.Rehearse => "Rehearse", _ => "REAL" };
        return $"{m} {st.Speed * 1000:F0} mm/s";
    }

    internal string StatusText(TeleopStatus st)
    {
        var c = CultureInfo.InvariantCulture;
        var lines = new List<string>
        {
            $"Mode: {ModeName(st.Mode)}, cell {st.CellName}",
            "Controller: " + (st.PadConnected ? st.PadText + (st.BatteryPercent is int b ? $", battery {b} %" : "") : "NOT CONNECTED: " + st.PadText),
            string.Format(c, "Speed: {0:F0} mm/s, turning {1:F0} deg/s (cap {2:F0} mm/s)", st.Speed * 1000, st.TurnDegS, st.Cap * 1000),
            "Dead-man (L1): " + (!st.DeadmanRequired ? "not needed (simulation)" : st.Deadman ? "held" : "released: the arm does not move"),
            "Lock: " + (st.Locked.Length > 0 ? $"LOCKED: {st.Locked} (PS unlocks)" : "not locked"),
        };
        if (st.WaitingForNeutral) lines.Add("Arming: let go of the sticks" + (st.DeadmanRequired ? ", then press L1" : ""));
        else if (st.WaitingForArm) lines.Add("Arming: press L1 (sticks neutral) to let the robot follow");
        lines.Add("Servo: " + ServoCore.Describe(st.Servo));
        lines.Add("Cell limits: " + (st.LimitHit is null ? "off" : st.LimitHit.Count == 0 ? "clear" : "at: " + string.Join(", ", st.LimitHit)));
        lines.Add($"Robot: {st.LinkText}" + (st.RobotProblem.Length > 0 ? $" ({st.RobotProblem})" : ""));
        if (st.Mode == TeleopMode.Real)
            lines.Add(string.Format(c, "Robot mode {0}, safety {1}, speed scaling {2:F0} %", st.RobotMode, st.SafetyMode, st.SpeedScaling * 100));
        var tcp = st.Tcp;
        lines.Add(string.Format(c, "TCP: {0:F1} {1:F1} {2:F1} mm, {3:F0} mm/s", tcp.X * 1000, tcp.Y * 1000, tcp.Z * 1000, st.TcpSpeed * 1000));
        lines.Add("Joints: " + string.Join("  ", st.Q.Select(v => (v * 180 / Math.PI).ToString("F2", c))) + " deg");
        if (st.Gripper is { } g)
            lines.Add($"Gripper: {(double.IsFinite(g.WidthMm) ? g.WidthMm.ToString("F1", c) + " mm" : "-")}, {g.Message}" +
                      (g.LastResult.Length > 0 ? $", last: {g.LastResult}" : ""));
        else lines.Add("Gripper: none");
        lines.Add(string.Format(c, "Control loop: {0:F0} Hz", st.CycleHz));
        lock (logGate)
        {
            if (recent.Count > 0)
            {
                lines.Add("");
                lines.AddRange(recent.Skip(Math.Max(0, recent.Count - 8))
                    .Select(m => $"{Time(m.T)} {m.Level}: {m.Text}"));
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    internal static string Time(long t) => Core.Time.MonoClock.ToUtc(t).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ menu

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        Menu_AppendItem(menu, "Status panel…", (_, _) => StatusPanel.ShowFor(this));
        Menu_AppendItem(menu, "Controller test…", (_, _) => ControllerTestWindow.ShowFor(this));
        Menu_AppendSeparator(menu);
        var refresh = Menu_AppendItem(menu, "Output refresh");
        foreach (var (label, hz) in new[] { ("10 per second", 10.0), ("2 per second", 2.0), ("Only when the arm stops", 0.0) })
            Menu_AppendItem(refresh.DropDown, label, (_, _) => { refreshHz = hz; }, true, refreshHz == hz);
        Menu_AppendItem(menu, "Show the cell", (_, _) => { showCell = !showCell; RhinoDoc.ActiveDoc?.Views.Redraw(); }, true, showCell);
        Menu_AppendSeparator(menu);
        Menu_AppendItem(menu, "Send the robot program, replacing the running one…", (_, _) => ReplaceProgram(),
            session?.Arm.IsReal == true);
        Menu_AppendItem(menu, "Open the cells folder", (_, _) => CellComponent.OpenCellsFolder());
        Menu_AppendItem(menu, "Robots: " + RobotsBridge.Status, null, false);
    }

    void ReplaceProgram()
    {
        var s = session;
        if (s is null || !s.Arm.IsReal) return;
        if (MessageBox.Show(
                "Stop the program that runs on the robot now and send the DDU UR10 teleop program instead?\n\n" +
                "The robot does not move: the new program starts halted. Hold L1 with the sticks released to arm it.",
                "UR Teleop", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        Task.Run(() =>
        {
            bool ok = s.Arm.TryStartProgram(replaceRunning: true, out string reason);
            s.Engine.Log(ok ? "info" : "warn", ok ? "robot program sent (halted until armed)" : "could not send the robot program: " + reason);
        });
    }

    // ------------------------------------------------------------------ lifetime

    public override void RemovedFromDocument(GH_Document document)
    {
        StopSession();
        StatusPanel.CloseFor(this);
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) StopSession();
        base.DocumentContextChanged(document, context);
    }

    public override bool Write(GH_IWriter writer)
    {
        writer.SetDouble("RefreshHz", refreshHz);
        writer.SetBoolean("ShowCell", showCell);
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        if (reader.ItemExists("RefreshHz")) refreshHz = reader.GetDouble("RefreshHz");
        if (reader.ItemExists("ShowCell")) showCell = reader.GetBoolean("ShowCell");
        return base.Read(reader);
    }
}
