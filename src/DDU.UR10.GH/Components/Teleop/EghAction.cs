using System.Drawing;
using System.Windows.Forms;
using GH_IO.Serialization;
using DDU.UR10.Core.Gripper;
using Grasshopper.Kernel;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>
/// Manual programming of the DDU SCHUNK EGH 80 (Workflow A). The same states, timing and hardware code as Record
/// Targets (Workflow B), from <see cref="EghPathBuilder"/>.
/// </summary>
public sealed class EghAction : GH_Component
{
    public EghAction() : base("EGH Action", "EGH Action",
        "The DDU SCHUNK EGH 80 along a Robots path: animates it in Program Simulation and, if set (right-click), adds the gripper code to the program.",
        DDU_UR10Info.Tab, "Grippers") { }

    public override Guid ComponentGuid => new("aa7c557d-9f4f-4fa8-b7d7-83eace8e3724");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => TeleopIcons.Gripper;

    internal EghExport Export { get; set; } = EghExport.Preview;
    internal int ForcePercent { get; set; } = EghPlan.DefaultForcePercent;
    string Station { get; set; } = "DDU-UR10-Ginger";

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        foreach (var export in Enum.GetValues<EghExport>())
            Menu_AppendItem(menu, EghPathBuilder.MenuLabel(export), (_, _) =>
            {
                RecordUndoEvent("Change EGH export");
                Export = export;
                ExpireSolution(true);
            }, true, Export == export);
        Menu_AppendSeparator(menu);
        foreach (int force in new[] { 50, 75, 100 })
            Menu_AppendItem(menu, $"Grip force · {force} %", (_, _) =>
            {
                RecordUndoEvent("Change EGH grip force");
                ForcePercent = force;
                ExpireSolution(true);
            }, true, ForcePercent == force);
        Menu_AppendSeparator(menu);
        foreach (var station in new[] { "DDU-UR10-Ginger", "DDU-UR10-Fred" })
            Menu_AppendItem(menu, "Robot · " + station, (_, _) =>
            {
                RecordUndoEvent("Change EGH robot");
                Station = station;
                ExpireSolution(true);
            }, true, Station == station);
        Menu_AppendItem(menu, "TURCK settings…", (_, _) => EghConnection.Edit(this, Station));
    }

    public override bool Write(GH_IWriter writer)
    {
        writer.SetString("EghStation", Station);
        writer.SetBoolean("ExportEgh", Export != EghExport.Preview);
        writer.SetBoolean("DirectEgh", Export != EghExport.UrCap102);
        writer.SetInt32("EghForce", ForcePercent);
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        Station = reader.ItemExists("EghStation") ? reader.GetString("EghStation") : "DDU-UR10-Ginger";
        Export = EghPathBuilder.FromSaved(reader.ItemExists("ExportEgh") && reader.GetBoolean("ExportEgh"),
            !reader.ItemExists("DirectEgh") || reader.GetBoolean("DirectEgh"));
        ForcePercent = reader.ItemExists("EghForce") && EghPlan.IsValidForce(reader.GetInt32("EghForce"))
            ? reader.GetInt32("EghForce") : EghPlan.DefaultForcePercent;
        return base.Read(reader);
    }

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Tool", "Tool", "Robots Create Tool with the DDU SCHUNK EGH 80 AUB mesh.", GH_ParamAccess.item);
        p.AddNumberParameter("Width", "Width",
            "Gap between the inserts after each target, mm: 78 opens, 0 closes on nothing, a value between grips a part of that width. " +
            "One value per target; the first is the start. A single value is one action, starting from the state the Tool mesh shows.",
            GH_ParamAccess.list);
        p.AddNumberParameter("Seconds", "Seconds", "Time reserved for a full 0–78 mm stroke (SCHUNK: 0.8 s). Shorter strokes get their share.",
            GH_ParamAccess.item, EghPathBuilder.FullStrokeSeconds);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Tool", "Tool", "To Create Target Tool, for every target of the path.", GH_ParamAccess.item);
        p.AddGenericParameter("Command", "Command", "To Create Target Command, one per target. The gripper acts after the arm stops at the target.", GH_ParamAccess.list);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        Message = EghPathBuilder.Label(Export, null);
        object? tool = null;
        var widths = new List<double>();
        double seconds = EghPathBuilder.FullStrokeSeconds;
        if (!da.GetData(0, ref tool) || tool == null || !da.GetDataList(1, widths) || !da.GetData(2, ref seconds)) return;
        try
        {
            var api = RobotBinding.RequireApi();
            bool single = widths.Count == 1;
            if (single)
            {
                double start = api.EghGap(tool);
                if (!double.IsFinite(start)) throw new ArgumentException("Expected the DDU SCHUNK EGH 80 AUB mesh in the flange frame (mm).");
                widths.Insert(0, start);
            }
            var states = widths.Select(w => EghPlan.FromWidth(w, ForcePercent)).ToArray();
            var path = EghPathBuilder.Build(api, tool, states, seconds, Export, Station, single);
            Message = EghPathBuilder.Label(Export, path.Station);
            if (path.Station is { } station && EghConnection.InUse(station) is { } warning)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, warning);
            da.SetData(0, path.Tool);
            da.SetDataList(1, single ? path.Commands.Skip(1) : path.Commands);
        }
        catch (ArgumentException e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message); }
    }
}
