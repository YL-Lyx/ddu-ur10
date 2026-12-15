using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Teleop;
using DDU.UR10.GH.Bridge;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>One recorded pose: joints, TCP pose (metres, robot base) and the gripper opening at that moment.</summary>
internal sealed record RecordedPoint(double[] Q, Pose Tcp, double GripperMm, DateTime Utc)
{
    public bool Held { get; init; }
    public bool Unsettled { get; init; }
    public string? ToolName { get; init; }
    public string? SystemName { get; init; }
    public string Serialize()
    {
        var c = CultureInfo.InvariantCulture;
        double[] t = [Tcp.R00, Tcp.R01, Tcp.R02, Tcp.R10, Tcp.R11, Tcp.R12, Tcp.R20, Tcp.R21, Tcp.R22, Tcp.X, Tcp.Y, Tcp.Z];
        return string.Join(";",
            string.Join(",", Q.Select(x => x.ToString("R", c))),
            string.Join(",", t.Select(x => x.ToString("R", c))),
            GripperMm.ToString("R", c),
            Utc.ToString("o", c));
    }

    public static RecordedPoint Parse(string s)
    {
        var c = CultureInfo.InvariantCulture;
        var parts = s.Split(';');
        var q = parts[0].Split(',').Select(x => double.Parse(x, c)).ToArray();
        var t = parts[1].Split(',').Select(x => double.Parse(x, c)).ToArray();
        if (q.Length != 6 || t.Length != 12) throw new FormatException("bad recorded point");
        var pose = new Pose(t[0], t[1], t[2], t[3], t[4], t[5], t[6], t[7], t[8], t[9], t[10], t[11]);
        double g = double.Parse(parts[2], c);
        var utc = DateTime.Parse(parts[3], c, DateTimeStyles.RoundtripKind);
        return new RecordedPoint(q, pose, g, utc);
    }
}

/// <summary>
/// ③ Teleop Recorder: records poses while you drive (Record button, or R1 on the pad; □ / Undo deletes the last one).
/// Outputs plain data and, with Robots, a list of targets. The points are saved in the .gh file.
/// </summary>
public class RecorderComponent : GH_Component
{
    protected virtual bool Native => false;
    static readonly Guid Id = new("3e7a9c1b-5d2f-4b8e-a0c6-2f4d6e8a1b3c");
    const int Format = 1;

    readonly List<RecordedPoint> points = [];
    TeleopSession? subscribed;
    TeleopHandle? source;
    internal bool ExportEgh { get; set; }
    internal bool DirectEgh { get; set; } = true;
    string DriverLabel => DirectEgh ? "EGH 1.2.1" : "EGH 1.0.2";
    string Station => source?.Binding?.Name ?? points.FirstOrDefault()?.SystemName ?? "DDU-UR10-Ginger";
    bool recordHeld, undoHeld, clearHeld, primed;
    string lastEvent = "";

    public RecorderComponent() : this("Teleop Recorder") { }
    protected RecorderComponent(string title)
        : base(title, "Recorder",
            "Records poses from UR Teleop: press Record (or R1 on the pad) to add the current pose, Undo (or □) to delete the last. " +
            "Outputs joints, TCP planes, gripper openings and, with Robots, targets. Saved in the .gh file.",
            DDU_UR10Info.Tab, "Teleoperation")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.hidden;
    protected override Bitmap Icon => TeleopIcons.Recorder;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Session", "Session", "Session output of UR Teleop.", GH_ParamAccess.item);
        p.AddBooleanParameter("Record", "Record", "Connect a Button: adds the current pose (R1 on the pad does the same).", GH_ParamAccess.item, false);
        p.AddBooleanParameter("Undo", "Undo", "Connect a Button: deletes the last pose (□ on the pad does the same).", GH_ParamAccess.item, false);
        if (!Native) p.AddBooleanParameter("Clear", "Clear", "Connect a Button: deletes all poses (asks first).", GH_ParamAccess.item, false);
        p.AddTextParameter("Type", "Type", "Joint: Robots joint targets (MoveJ). Cartesian: TCP plane targets, linear (MoveL).",
            GH_ParamAccess.item, "Joint");
        p.AddGenericParameter("Speed", "Speed", "With Robots: a Robots Speed, or a number in mm/s.", GH_ParamAccess.item);
        p.AddGenericParameter("Zone", "Zone", "With Robots: a Robots Zone, or a number in mm.", GH_ParamAccess.item);
        p.AddGenericParameter("Tool", "Tool", "Optional Robots Tool override. Otherwise inherit the recorded tool from Session.", GH_ParamAccess.item);
        for (int i = Native ? 4 : 5; i < (Native ? 7 : 8); i++) p[i].Optional = true;
        p[0].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        if (Native)
        {
            p.AddGenericParameter("Targets", "Targets", "Connect to Robots Create Program.", GH_ParamAccess.list);
            p.AddNumberParameter("Widths", "Widths", "One opening per pose in mm. NaN when unavailable.", GH_ParamAccess.list);
            p.AddTextParameter("Status", "Status", "Record count and last event.", GH_ParamAccess.item);
            return;
        }
        p.AddNumberParameter("Joints", "Joints", "One branch per pose: 6 joint angles in radians.", GH_ParamAccess.tree);
        p.AddPlaneParameter("Planes", "Planes", "TCP plane per pose, robot base = Rhino world.", GH_ParamAccess.list);
        p.AddNumberParameter("Gripper", "Gripper", "Gripper opening per pose in mm (empty without a gripper).", GH_ParamAccess.list);
        p.AddGenericParameter("Targets", "Targets", "With Robots: one target per pose.", GH_ParamAccess.list);
        p.AddTextParameter("Info", "Info", "Number of poses and the last event.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        if (Native && ExportEgh) Message = DriverLabel;
        object? sessionIn = null;
        da.GetData(0, ref sessionIn);
        bool record = false, undo = false, clear = false;
        da.GetData(1, ref record);
        da.GetData(2, ref undo);
        if (!Native) da.GetData(3, ref clear);
        string type = "Joint";
        da.GetData(Native ? 3 : 4, ref type);
        object? speed = null, zone = null, tool = null;
        da.GetData(Native ? 4 : 5, ref speed);
        da.GetData(Native ? 5 : 6, ref zone);
        da.GetData(Native ? 6 : 7, ref tool);

        var handle = sessionIn switch
        {
            GH_TeleopSession s => s.Value,
            TeleopHandle h => h,
            _ => null,
        };
        if (sessionIn is not null && handle is null)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Session: connect the Session output of UR Teleop.");
        source = handle;
        Subscribe(handle?.Session);

        // The first solve after adding or opening only takes the button states: a toggle saved as true is not a press.
        if (primed)
        {
            if (record && !recordHeld) Record(handle);
            if (undo && !undoHeld) Undo();
            if (clear && !clearHeld && points.Count > 0) AskClear();
        }
        primed = true;
        recordHeld = record;
        undoHeld = undo;
        clearHeld = clear;

        bool cartesian = type.Trim().StartsWith("c", StringComparison.OrdinalIgnoreCase) || type.Trim().StartsWith("l", StringComparison.OrdinalIgnoreCase);
        if (!cartesian && !type.Trim().StartsWith("j", StringComparison.OrdinalIgnoreCase))
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"Type '{type}': use Joint or Cartesian. Joint is used.");

        double units = TeleopInputs.UnitsPerMetre;
        var tree = new GH_Structure<GH_Number>();
        var planes = new List<GH_Plane>();
        var grip = new List<GH_Number>();
        var targets = new List<IGH_Goo>();
        var robots = RobotsBridge.Current;
        var binding = Native ? handle?.Binding : null;
        if (Native && tool != null)
        {
            try { RobotBinding.RequireApi().ToolInfo(tool); }
            catch (Exception e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message); return; }
        }
        var asset = tool ?? binding?.Pair?.CloseTool ?? binding?.Pair?.OpenTool ?? binding?.Tool;
        bool egh = Native && asset != null && robots?.IsEgh(asset) == true;
        bool unresolved = false;
        for (int i = 0; i < points.Count; i++)
        {
            var pt = points[i];
            tree.AppendRange(pt.Q.Select(x => new GH_Number(x)), new GH_Path(i));
            var plane = TeleopDisplay.ToPlane(pt.Tcp, Native ? 1000 : units);
            planes.Add(new GH_Plane(plane));
            if (Native || double.IsFinite(pt.GripperMm)) grip.Add(new GH_Number(pt.GripperMm));
            object? selected = tool ?? binding?.ToolAt(pt.GripperMm);
            if (Native && tool == null)
            {
                if (binding == null || (pt.SystemName != null && binding.Name != pt.SystemName)) unresolved = true;
                else if (pt.ToolName != null)
                {
                    if (pt.ToolName.Length == 0) selected = null;
                    else if (egh && pt.ToolName is "Drawing_GripperClose" or "Drawing_GripperOpen" &&
                             binding.Api.ToolInfo(asset).Name is "Drawing_GripperClose" or "Drawing_GripperOpen")
                    {
                        // The old recording stores one tool name per end state. Either drawing is sufficient.
                        selected = asset;
                    }
                    else
                    {
                        selected = new[] { selected, binding.Pair?.OpenTool, binding.Pair?.CloseTool }
                            .FirstOrDefault(t => t != null && binding.Api.ToolInfo(t).Name == pt.ToolName);
                        if (selected == null) unresolved = true;
                    }
                }
            }
            if (robots is not null && !unresolved)
                targets.Add(cartesian
                    ? robots.MakeCartesianTarget(plane, selected, speed, zone, linear: true)
                    : robots.MakeJointTarget((double[])pt.Q.Clone(), selected, speed, zone));
        }
        if (Native)
        {
            if (unresolved) targets.Clear();
            if (unresolved) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Reconnect the original Session or Tool to rebuild the saved targets.");
            if (robots == null) AddRuntimeMessage(GH_RuntimeMessageLevel.Error, RobotsBridge.Status);
            string animation = "";
            if (ExportEgh && points.Count > 0)
            {
                string? error = handle?.Session?.Mode == TeleopMode.Real || binding?.Pair?.Gripper is EghGripper
                    ? "Stop real Teleop and disconnect its TURCK driver before exporting SCHUNK commands."
                    : !egh || targets.Count != points.Count ? "SCHUNK export requires a resolved EGH Tool for every target."
                    : points.Any(p => p.Unsettled || !double.IsFinite(p.GripperMm) || p.GripperMm is < 0 or > 78)
                    ? "Cannot export an unknown, moving or invalid EGH state. Record after the jaws settle." : null;
                if (error != null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error); return; }
            }
            if (robots != null && targets.Count > 0 && grip.Any(w => double.IsFinite(w.Value)))
            {
                var widths = grip.Select(w => w.Value).ToArray();
                if (asset != null && egh)
                {
                    if (widths.Any(w => !double.IsFinite(w) || w < 0 || w > 78))
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Missing or out-of-range gap. EGH animation disabled for this recording.");
                    else
                    {
                        // A held part can settle slightly. Do not send a second grip on sensor jitter.
                        for (int i = 1; i < widths.Length; i++)
                            if (points[i].Held && points[i - 1].Held && Math.Abs(widths[i] - widths[i - 1]) < 0.5)
                                widths[i] = widths[i - 1];
                        try
                        {
                            var sequence = robots.EghSequence(asset, widths, .8, false,
                                ExportEgh ? points.Select(p => p.Held).ToArray() : null,
                                ExportEgh && DirectEgh ? EghConnection.Load(Station) : null);
                            for (int i = 0; i < targets.Count; i++)
                                targets[i] = robots.EghTarget(targets[i], sequence.Tool, sequence.Commands[i]);
                            animation = ExportEgh ? " · " + DriverLabel + " export" : " · EGH preview · waits only, no hardware commands";
                        }
                        catch (ArgumentException e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message); return; }
                    }
                }
                else if (GripperChanges() > 0)
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Connect the DDU EGH 80 AUB Tool for continuous gripper animation.");
            }
            da.SetDataList(0, targets);
            da.SetDataList(1, grip);
            da.SetData(2, $"{points.Count} poses · {lastEvent}{animation}");
            Message = ExportEgh ? $"{points.Count} poses · {DriverLabel}" : $"{points.Count} poses";
            if (!ExportEgh && animation.Length != 0 && GripperChanges() > 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "EGH preview only. Animation adds waits to generated code. No hardware gripper commands.");
            return;
        }
        da.SetDataTree(0, tree);
        da.SetDataList(1, planes);
        da.SetDataList(2, grip);
        da.SetDataList(3, targets);
        da.SetData(4, $"{points.Count} poses" + (lastEvent.Length > 0 ? "; " + lastEvent : "") +
                      (robots is null ? "; Robots not available: " + RobotsBridge.Status : ""));
        Message = $"{points.Count} poses";
        if (GripperChanges() > 0)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark,
                "The gripper opening changes between some poses; gripper commands inside a Robots program are not available yet.");
    }

    int GripperChanges()
    {
        int n = 0;
        for (int i = 1; i < points.Count; i++)
            if (double.IsFinite(points[i].GripperMm) && double.IsFinite(points[i - 1].GripperMm) &&
                Math.Abs(points[i].GripperMm - points[i - 1].GripperMm) > 1) n++;
        return n;
    }

    void Subscribe(TeleopSession? s)
    {
        if (ReferenceEquals(s, subscribed)) return;
        if (subscribed is not null) subscribed.RecorderRequest -= OnPad;
        subscribed = s;
        if (s is not null) s.RecorderRequest += OnPad;
    }

    void OnPad(TeleopRequest r) => RhinoApp.InvokeOnUiThread((Action)(() =>
    {
        var s = subscribed;
        if (s is null) return;
        if (r == TeleopRequest.Record) Record(s);
        else if (r == TeleopRequest.UndoRecord) Undo();
        ExpireSolution(true);
    }));

    void Record(TeleopHandle? handle) => Record(handle?.Session);

    void Record(TeleopSession? s)
    {
        var st = s?.Status;
        if (st is null)
        {
            lastEvent = "nothing recorded: UR Teleop is not running";
            return;
        }
        double width = st.Gripper is { } g ? g.WidthMm : double.NaN;
        var tcp = st.Tcp;
        string? recordedTool = null, recordedSystem = null;
        if (Native && source?.Binding is { } binding)
        {
            var selected = binding.ToolAt(width);
            recordedTool = selected == null ? "" : binding.Api.ToolInfo(selected).Name;
            recordedSystem = binding.Name;
            var plane = binding.Tcp(st.Q, selected);
            var x = plane.XAxis;
            var y = plane.YAxis;
            var z = plane.ZAxis;
            tcp = new Pose(x.X, y.X, z.X, x.Y, y.Y, z.Y, x.Z, y.Z, z.Z,
                plane.OriginX / 1000, plane.OriginY / 1000, plane.OriginZ / 1000);
        }
        points.Add(new RecordedPoint((double[])st.Q.Clone(), tcp, width, DateTime.UtcNow)
            {
                ToolName = recordedTool, SystemName = recordedSystem,
                Unsettled = st.Gripper is { Busy: true } or { Connected: false } or { Ready: false },
                Held = s!.Gripper is EghGripper { LastCommand: { Outcome: EghOutcome.Gripped } result }
                    && Math.Abs(result.WidthMm - width) < .5
            });
        lastEvent = $"pose {points.Count} recorded";
        s!.Engine.Log("info", $"recorder: pose {points.Count} recorded");
        RecordUndo("Record pose");
    }

    void Undo()
    {
        if (points.Count == 0)
        {
            lastEvent = "nothing to delete";
            return;
        }
        points.RemoveAt(points.Count - 1);
        lastEvent = $"last pose deleted, {points.Count} left";
        subscribed?.Engine.Log("info", "recorder: " + lastEvent);
    }

    void AskClear()
    {
        int n = points.Count;
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            if (MessageBox.Show($"Delete all {n} recorded poses?", "Teleop Recorder", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            points.Clear();
            lastEvent = "all poses deleted";
            ExpireSolution(true);
        }));
    }

    void RecordUndo(string name) => OnPingDocument()?.Modified();

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        if (!Native) { AppendRecorderItems(menu); return; }
        void Mode(bool export, bool direct)
        {
            RecordUndoEvent("Change EGH export");
            ExportEgh = export;
            DirectEgh = direct;
            ExpireSolution(true);
        }
        Menu_AppendItem(menu, "Preview only", (_, _) => Mode(false, true), true, !ExportEgh);
        Menu_AppendItem(menu, "Export SCHUNK 1.2.1 · Modbus", (_, _) => Mode(true, true), true, ExportEgh && DirectEgh);
        Menu_AppendItem(menu, "Export EGH 1.0.2 · XML-RPC", (_, _) => Mode(true, false), true, ExportEgh && !DirectEgh);
        Menu_AppendItem(menu, "TURCK settings…", (_, _) => EghConnection.Edit(this, Station));
        AppendRecorderItems(menu);
    }

    void AppendRecorderItems(ToolStripDropDown menu)
    {
        Menu_AppendItem(menu, "Record the current pose", (_, _) => { Record(subscribed); ExpireSolution(true); }, subscribed is not null);
        Menu_AppendItem(menu, "Delete the last pose", (_, _) => { Undo(); ExpireSolution(true); }, points.Count > 0);
        Menu_AppendItem(menu, "Delete all poses…", (_, _) => AskClear(), points.Count > 0);
    }

    public override bool Write(GH_IWriter writer)
    {
        if (Native) writer.SetBoolean("ExportEgh", ExportEgh);
        if (Native) writer.SetBoolean("DirectEgh", DirectEgh);
        writer.SetInt32("RecorderFormat", Format);
        writer.SetInt32("Count", points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            writer.SetString("Point", i, points[i].Serialize());
            if (points[i].Held) writer.SetBoolean("Held", i, true);
            if (points[i].Unsettled) writer.SetBoolean("Unsettled", i, true);
            if (points[i].ToolName is { } tool) writer.SetString("ToolName", i, tool);
            if (points[i].SystemName is { } robot) writer.SetString("SystemName", i, robot);
        }
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        points.Clear();
        DirectEgh = !reader.ItemExists("DirectEgh") || reader.GetBoolean("DirectEgh");
        ExportEgh = Native && reader.ItemExists("ExportEgh") && reader.GetBoolean("ExportEgh");
        if (reader.ItemExists("RecorderFormat"))
        {
            int count = reader.ItemExists("Count") ? reader.GetInt32("Count") : 0;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    points.Add(RecordedPoint.Parse(reader.GetString("Point", i)) with
                    {
                        Held = reader.ItemExists("Held", i) && reader.GetBoolean("Held", i),
                        Unsettled = reader.ItemExists("Unsettled", i) && reader.GetBoolean("Unsettled", i),
                        ToolName = reader.ItemExists("ToolName", i) ? reader.GetString("ToolName", i) : null,
                        SystemName = reader.ItemExists("SystemName", i) ? reader.GetString("SystemName", i) : null
                    });
                }
                catch (Exception) { lastEvent = "some saved poses could not be read"; }
            }
        }
        return base.Read(reader);
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        Subscribe(null);
        base.RemovedFromDocument(document);
    }
}
