using System.Drawing;
using System.Windows.Forms;
using GH_IO.Serialization;
using Grasshopper.Kernel;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>Manual programming counterpart to the EGH timeline in Record Targets.</summary>
public sealed class EghAction : GH_Component
{
    public EghAction() : base("EGH Action", "EGH Action",
        "Animate DDU SCHUNK EGH 80 in Robots Program Simulation. Right-click to include SCHUNK commands in exported programs.",
        DDU_UR10Info.Tab, "Grippers") { }

    public override Guid ComponentGuid => new("aa7c557d-9f4f-4fa8-b7d7-83eace8e3724");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => TeleopIcons.Gripper;

    internal bool ExportEgh { get; set; }
    internal bool DirectEgh { get; set; } = true;
    string DriverLabel => DirectEgh ? "EGH 1.2.1" : "EGH 1.0.2";
    string Station { get; set; } = "DDU-UR10-Ginger";
    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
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
        foreach (var station in new[] { "DDU-UR10-Ginger", "DDU-UR10-Fred" })
            Menu_AppendItem(menu, "Profile · " + station, (_, _) =>
            {
                RecordUndoEvent("Change EGH profile");
                Station = station;
                ExpireSolution(true);
            }, true, Station == station);
        Menu_AppendItem(menu, "TURCK settings…", (_, _) => EghConnection.Edit(this, Station));
    }

    public override bool Write(GH_IWriter writer)
    {
        writer.SetString("EghStation", Station);
        writer.SetBoolean("ExportEgh", ExportEgh);
        writer.SetBoolean("DirectEgh", DirectEgh);
        return base.Write(writer);
    }
    public override bool Read(GH_IReader reader)
    {
        Station = reader.ItemExists("EghStation") ? reader.GetString("EghStation") : "DDU-UR10-Ginger";
        DirectEgh = !reader.ItemExists("DirectEgh") || reader.GetBoolean("DirectEgh");
        ExportEgh = reader.ItemExists("ExportEgh") && reader.GetBoolean("ExportEgh");
        return base.Read(reader);
    }

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Tool", "Tool", "Robots Create Tool with either DDU SCHUNK EGH 80 AUB mesh.", GH_ParamAccess.item);
        p.AddNumberParameter("Width", "Width", "Insert gap in mm (0–78). Supply one value per target. The first sets the initial state. A single value creates one action.", GH_ParamAccess.list);
        p.AddNumberParameter("Seconds", "Seconds", "Full travel duration for a list, or duration of a single action. Adds a wait to generated code.", GH_ParamAccess.item, .8);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Tool", "Tool", "To Create Target Tool. Use the same tool for the entire path.", GH_ParamAccess.item);
        p.AddGenericParameter("Command", "Command", "To Create Target Command. After arrival. Preview waits by default. Right-click for SCHUNK export.", GH_ParamAccess.list);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        Message = ExportEgh ? DriverLabel : "Preview · waits only";
        object? tool = null;
        var widths = new List<double>();
        double seconds = .8;
        if (!da.GetData(0, ref tool) || tool == null || !da.GetDataList(1, widths) || !da.GetData(2, ref seconds)) return;
        try
        {
            var sequence = RobotBinding.RequireApi().EghSequence(tool, widths.ToArray(), seconds, widths.Count == 1,
                ExportEgh ? new bool[widths.Count] : null, ExportEgh && DirectEgh ? EghConnection.Load(Station) : null);
            da.SetData(0, sequence.Tool);
            da.SetDataList(1, sequence.Commands);
        }
        catch (ArgumentException e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message); }
    }
}
