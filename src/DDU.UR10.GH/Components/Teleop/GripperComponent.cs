using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.Teleop;
using DDU.UR10.GH.Bridge;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>
/// ② EGH Gripper: the SCHUNK EGH (real, through the TURCK) or a simulated one, for UR Teleop. ✕ / ○ on the pad (with L1)
/// close and open it. The gripper is not part of UR's safety system: only this plugin stops it.
/// </summary>
public class GripperComponent : GH_Component
{
    protected virtual bool Native => false;
    static readonly Guid Id = new("8d1e3f5a-7b9c-4e2d-a6f8-0c1b3d5e7f92");

    readonly Guid owner = Guid.NewGuid();
    IGripper? gripper;
    string gripperKey = "";
    string? station;
    string? claimed;
    bool enableHeld, primed;
    bool asking;
    System.Threading.Timer? timer;
    string lastSnapshot = "";
    long lastSolveTicks;

    public GripperComponent()
        : base("EGH Gripper", "Gripper",
            "The SCHUNK EGH gripper for UR Teleop: simulated, or the real one through the TURCK (Modbus TCP). " +
            "Connect Gripper to UR Teleop; ✕ closes and ○ opens (with L1). Enable acknowledges and references it (jaws empty!).",
            DDU_UR10Info.Tab, "Grippers")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.hidden;
    protected override Bitmap Icon => TeleopIcons.Gripper;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        if (Native)
        {
            p.AddGenericParameter("Robot", "Robot", "Robots Load Robot System.", GH_ParamAccess.item);
            p.AddGenericParameter("Open Tool", "Open", "Robots Create Tool with the open SCHUNK mesh.", GH_ParamAccess.item);
            p.AddGenericParameter("Close Tool", "Close", "Same TCP with the closed SCHUNK mesh.", GH_ParamAccess.item);
            p.AddTextParameter("Mode", "Mode", "Share the Teleop mode. Sim and Rehearse use a simulated gripper.", GH_ParamAccess.item, "Sim");
            p.AddBooleanParameter("Enable", "Enable", "Momentary button. Confirm the jaws are empty before referencing.", GH_ParamAccess.item, false);
            p.AddIntegerParameter("Force", "Force", "50, 75 or 100 percent.", GH_ParamAccess.item, 50);
            p[0].Optional = p[1].Optional = p[2].Optional = true;
            return;
        }
        p.AddTextParameter("Mode", "Mode", "Sim (also for Rehearse) or Real (the EGH through the TURCK).", GH_ParamAccess.item, "Sim");
        p.AddGenericParameter("Cell", "Cell", "Optional UR Cell: TURCK address, IO-Link port, opening and TCP.", GH_ParamAccess.item);
        p.AddTextParameter("TURCK IP", "IP", "TURCK address; overrides the cell's.", GH_ParamAccess.item);
        p.AddBooleanParameter("Enable", "Enable",
            "Connect a Button. Asks whether the jaws are empty, then acknowledges the gripper and runs the reference move.",
            GH_ParamAccess.item, false);
        p.AddIntegerParameter("Force", "Force", "Grip force for closing: 50, 75 or 100 %.", GH_ParamAccess.item, 50);
        p.AddMeshParameter("Housing", "Housing",
            "Optional gripper housing mesh, in the flange frame at the zero pose (flange at the world origin, flange z = world z).",
            GH_ParamAccess.item);
        p.AddMeshParameter("Left jaw", "Left", "Optional jaw mesh on the -x side, same frame, modelled fully open.", GH_ParamAccess.item);
        p.AddMeshParameter("Right jaw", "Right", "Optional jaw mesh on the +x side, same frame, modelled fully open.", GH_ParamAccess.item);
        for (int i = 1; i < 8; i++) if (i is not 3 and not 4) p[i].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Gripper", "Gripper", "To UR Teleop's Gripper input.", GH_ParamAccess.item);
        if (Native)
        {
            p.AddGenericParameter("Tool", "Tool", "Robots Tool at the measured insert gap for DDU EGH 80 AUB meshes.", GH_ParamAccess.item);
            p.AddNumberParameter("Width", "Width", "Measured opening in mm.", GH_ParamAccess.item);
            p.AddTextParameter("State", "State", "Open, Closed, Intermediate, Moving or Unknown.", GH_ParamAccess.item);
            p.AddTextParameter("Status", "Status", "Connection and last result.", GH_ParamAccess.item);
            return;
        }
        p.AddNumberParameter("Width", "Width", "Opening between the finger inserts, mm.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "State of the gripper and the last result.", GH_ParamAccess.item);
        p.AddGenericParameter("Tool", "Tool", "With Robots: the gripper as a Robots Tool (TCP between the inserts).", GH_ParamAccess.item);
        p.AddGenericParameter("Open", "Open", "With Robots: a command that opens the gripper inside a Robots program (not available yet).",
            GH_ParamAccess.item);
        p.AddGenericParameter("Close", "Close", "With Robots: a command that closes the gripper inside a Robots program (not available yet).",
            GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        string modeText = "Sim";
        object? cellIn = null, openTool = null, closeTool = null;
        string ipIn = "";
        bool enable = false;
        int force = 50;
        Mesh? housing = null, left = null, right = null;
        da.GetData(Native ? 3 : 0, ref modeText);
        da.GetData(Native ? 0 : 1, ref cellIn);
        da.GetData(Native ? 4 : 3, ref enable);
        da.GetData(Native ? 5 : 4, ref force);
        lastSolveTicks = Stopwatch.GetTimestamp();
        CellConfig? cell;
        string? robotName = null;
        bool toolsChecked = false;
        if (!TeleopInputs.Mode(modeText, out var mode))
        {
            Stop();
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Choose Sim, Rehearse or Real.");
            return;
        }
        try
        {
            if (Native)
            {
                var api = RobotBinding.RequireApi();
                robotName = api.RobotInfo(cellIn);
                station = robotName;
                da.GetData(1, ref openTool);
                da.GetData(2, ref closeTool);
                if (openTool != null) api.ToolInfo(openTool);
                if (closeTool != null) api.ToolInfo(closeTool);
                if (openTool != null && closeTool != null &&
                    !api.ToolInfo(openTool).Tcp.EpsilonEquals(api.ToolInfo(closeTool).Tcp, 0.001))
                    throw new ArgumentException("Open Tool and Close Tool must have the same TCP plane.");
                toolsChecked = true;
                cell = RobotBinding.Profile(robotName, mode);
                if (mode == TeleopMode.Real && cell.Gripper.Type != "EGH")
                    throw new ArgumentException("This robot profile does not specify an EGH.");
            }
            else
            {
                da.GetData(2, ref ipIn);
                da.GetData(5, ref housing);
                da.GetData(6, ref left);
                da.GetData(7, ref right);
                cell = TeleopInputs.Cell(cellIn, out string? cellError);
                if (cellError != null) throw new ArgumentException(cellError);
            }
        }
        catch (Exception ex)
        {
            Stop();
            Message = "Off";
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            // A profile problem does not change the Robots tool: it still goes out, so only this component reports
            // the problem and the components after it (UR Teleop, Record Targets, the program) keep working.
            if (toolsChecked && (openTool ?? closeTool) is { } shown)
            {
                try { da.SetData(1, RobotBinding.RequireApi().EghTool(shown, openTool == null ? 0 : EghPlan.OpenWidthMm) ?? shown); }
                catch (Exception) { }
            }
            return;
        }
        bool real = mode == TeleopMode.Real;
        string ip = !string.IsNullOrWhiteSpace(ipIn) ? ipIn.Trim() : cell?.Gripper.TurckIp ?? "";
        int port = cell?.Gripper.IoLinkPort ?? 1;
        double open = cell?.Gripper.OpenWidthMm ?? 78;
        double tcpZ = (cell?.TcpZMm ?? 187.5) / 1000;
        if (real && ip.Length == 0)
        {
            Stop();
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Real: give the TURCK address (TURCK IP, or a cell with one).");
            return;
        }

        string key = real ? $"real|{ip}|{port}|{open}" : $"sim|{open}";
        if (Native && real && (gripper == null || key != gripperKey))
        {
            Stop();
            if (!(primed && enable && !enableHeld))
            {
                enableHeld = enable;
                primed = true;
                Message = "Real · Off";
                // The tool still goes out, so UR Teleop shows and drives the arm before the gripper is enabled.
                if ((openTool ?? closeTool) is { } shown)
                    da.SetData(1, RobotBinding.RequireApi().EghTool(shown, openTool == null ? 0 : open) ?? shown);
                da.SetData(3, "Off");
                da.SetData(4, "Enable explicitly to request hardware access.");
                return;
            }
            if (MessageBox.Show("Connect to the real EGH? This takes control of the gripper.", "EGH Gripper",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                enableHeld = true;
                return;
            }
        }
        if (gripper is null || key != gripperKey)
        {
            Stop();
            try { Start(real, ip, port, open); }
            catch (Exception e)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message);
                Stop();
                return;
            }
            gripperKey = key;
        }
        var g = gripper!;
        if (force is 50 or 75 or 100) g.ForcePercent = force;
        else AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"Force {force}: use 50, 75 or 100. {g.ForcePercent} % is used.");

        // The first solve only takes the button state: a toggle saved as true does not ask on opening the file.
        if (enable && !enableHeld && primed) AskEnable();
        enableHeld = enable;
        primed = true;

        var snap = g.Snapshot;
        lastSnapshot = SnapshotKey(snap);
        var handle = new GripperHandle(g, open, housing, left, right)
            { RobotName = robotName, OpenTool = openTool, CloseTool = closeTool };
        da.SetData(0, new GH_Gripper(handle));
        if (Native)
        {
            string state = !snap.Connected || !double.IsFinite(snap.WidthMm) ? "Unknown" :
                snap.Busy ? "Moving" : snap.WidthMm >= open - 0.1 ? "Open" :
                snap.WidthMm <= 0.1 ? "Closed" : "Intermediate";
            if (handle.PreviewTool(snap.WidthMm) is { } tool) da.SetData(1, tool);
            if (double.IsFinite(snap.WidthMm)) da.SetData(2, snap.WidthMm);
            da.SetData(3, state);
            da.SetData(4, StatusText(g, snap));
            Message = $"{mode} · {state}";
            if (snap.Level is GripperLevel.Error or GripperLevel.Offline)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, snap.Message);
            return;
        }
        if (double.IsFinite(snap.WidthMm)) da.SetData(1, snap.WidthMm);
        da.SetData(2, StatusText(g, snap));
        Message = (real ? "Real " : "Sim ") + (double.IsFinite(snap.WidthMm) ? snap.WidthMm.ToString("F1", CultureInfo.InvariantCulture) + " mm" : "-");
        if (snap.Level is GripperLevel.Error or GripperLevel.Offline) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, snap.Message);

        var robots = RobotsBridge.Current;
        if (robots is not null)
        {
            double units = TeleopInputs.UnitsPerMetre;
            Mesh? toolMesh = null;
            foreach (var m in new[] { housing, left, right })
            {
                if (m is null) continue;
                toolMesh ??= new Mesh();
                toolMesh.Append(m);
            }
            da.SetData(3, robots.MakeTool("EGH", new Plane(new Point3d(0, 0, tcpZ * units), Vector3d.XAxis, Vector3d.YAxis), toolMesh, 1.3, null));
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark,
                "Open / Close inside a Robots program are not available yet; use the pad (✕ / ○ with L1) to grip.");
        }
    }

    void Start(bool real, string ip, int port, double open)
    {
        if (real)
        {
            string key = "turck " + ip;
            if (!RealLinks.TryClaim(key, owner, out string reason)) throw new InvalidOperationException(reason);
            claimed = key;
            gripper = RealLinks.CreateGripper(ip, port, open);
        }
        else gripper = new SimGripper(open);
        PluginLifetime.Register(gripper);
        timer ??= new System.Threading.Timer(_ => Tick(), null, 100, 100);
    }

    void Stop()
    {
        var g = gripper;
        gripper = null;
        gripperKey = "";
        if (g is not null)
        {
            PluginLifetime.Unregister(g);
            try { g.Dispose(); } catch (Exception) { }
        }
        if (claimed is not null)
        {
            RealLinks.Release(claimed, owner);
            claimed = null;
        }
        timer?.Dispose();
        timer = null;
    }

    static string SnapshotKey(GripperSnapshot s) =>
        $"{Math.Round(s.WidthMm, 1)}|{s.Busy}|{s.Ready}|{s.Level}|{s.Message}|{s.LastResult}|{s.Connected}";

    void Tick()
    {
        var g = gripper;
        if (g is null) return;
        string key = SnapshotKey(g.Snapshot);
        double since = (Stopwatch.GetTimestamp() - lastSolveTicks) / (double)Stopwatch.Frequency;
        if (key == lastSnapshot || since < 0.1) return;
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            var doc = OnPingDocument();
            if (doc is null || !doc.Enabled || Locked || gripper is null) return;
            lastSolveTicks = Stopwatch.GetTimestamp();
            doc.ScheduleSolution(1, _ => ExpireSolution(false));
        }));
    }

    void AskEnable()
    {
        if (asking || gripper is null) return;
        asking = true;
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            try
            {
                var g = gripper;
                if (g is null) return;
                var answer = MessageBox.Show(
                    "Are the jaws empty?\n\nEnabling acknowledges the alarm and runs the reference move: the jaws open to the mechanical stop.",
                    "EGH Gripper", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes) return;
                if (!g.TryEnable(out string reason))
                    MessageBox.Show("The gripper was not enabled: " + reason, "EGH Gripper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                asking = false;
                ExpireSolution(true);
            }
        }));
    }

    static string StatusText(IGripper g, GripperSnapshot s)
    {
        var c = CultureInfo.InvariantCulture;
        var lines = new List<string>
        {
            g.Description,
            "State: " + s.Message + (s.Busy ? " (moving)" : ""),
            "Opening: " + (double.IsFinite(s.WidthMm) ? s.WidthMm.ToString("F1", c) + " mm" : "-") +
            $" of {g.OpenWidthMm.ToString("F1", c)} mm, force {g.ForcePercent} %",
            "Last result: " + (s.LastResult.Length > 0 ? s.LastResult : "-"),
            "Ready for open / close: " + (s.Ready ? "yes" : "no"),
        };
        return string.Join(Environment.NewLine, lines);
    }

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        var g = gripper;
        if (Native && station is { } robot)
            Menu_AppendItem(menu, "TURCK settings…", (_, _) => EghConnection.Edit(this, robot));
        Menu_AppendItem(menu, "Open now", (_, _) => Act(GripperAction.Open), g is not null);
        Menu_AppendItem(menu, "Close now", (_, _) => Act(GripperAction.Close), g is not null);
        Menu_AppendItem(menu, "Stop", (_, _) => gripper?.Stop(), g is not null);
        Menu_AppendItem(menu, "Acknowledge (take the gripper back)", (_, _) =>
        {
            if (gripper is { } x && !x.TryAcknowledge(out string reason))
                MessageBox.Show(reason, "EGH Gripper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            ExpireSolution(true);
        }, g is not null);
    }

    void Act(GripperAction action)
    {
        if (gripper is { } g && !g.TryStart(action, out string reason))
            MessageBox.Show(reason, "EGH Gripper", MessageBoxButtons.OK, MessageBoxIcon.Information);
        ExpireSolution(true);
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        Stop();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) Stop();
        base.DocumentContextChanged(document, context);
    }
}
