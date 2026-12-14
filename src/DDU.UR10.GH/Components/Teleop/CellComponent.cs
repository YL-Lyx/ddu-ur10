using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using DDU.UR10.Core.Teleop;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>
/// UR Cell: reads a cell file (%APPDATA%\DDU_UR10\cells\&lt;name&gt;.json) for UR Teleop: robot address, limits, home,
/// surroundings and gripper. Ginger is written there as an example the first time.
/// </summary>
public sealed class CellComponent : GH_Component
{
    static readonly Guid Id = new("b2c4e6a8-1d3f-4a5b-8c7d-9e0f1a2b3c4d");

    public CellComponent()
        : base("UR Cell", "Cell",
            "Reads a robot cell file for UR Teleop: robot address, limits, home pose, surroundings, gripper. " +
            "Files are in %APPDATA%\\DDU_UR10\\cells (right-click: open the folder, edit the file).",
            DDU_UR10Info.Tab, "Teleoperation")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.hidden;
    protected override Bitmap Icon => TeleopIcons.Cell;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddTextParameter("Name", "Name", "Cell name (file name without .json) or a full path to a cell file.", GH_ParamAccess.item, "Ginger");
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Cell", "Cell", "To UR Teleop's Cell input (and EGH Gripper's).", GH_ParamAccess.item);
        p.AddTextParameter("Info", "Info", "What the cell file says, in words.", GH_ParamAccess.item);
        p.AddBoxParameter("Objects", "Objects", "The surroundings the arm keeps away from (robot base = Rhino world).", GH_ParamAccess.list);
        p.AddBoxParameter("Keep-out", "KeepOut", "Keep-out zones of the cell's limits.", GH_ParamAccess.list);
        p.AddNumberParameter("Home", "Home", "Home pose, 6 joint angles in radians.", GH_ParamAccess.list);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        string name = "Ginger";
        da.GetData(0, ref name);
        CellConfig.EnsureExamples();
        CellConfig cell;
        try { cell = CellConfig.LoadByName(name.Trim()); }
        catch (Exception e)
        {
            string have = string.Join(", ", CellConfig.ListCells());
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message + (have.Length > 0 ? $" Cells: {have}." : ""));
            return;
        }
        double units = TeleopInputs.UnitsPerMetre;
        da.SetData(0, new GH_Cell(cell));
        da.SetData(1, Describe(cell));
        da.SetDataList(2, cell.Objects.Select(o =>
        {
            var (lo, hi) = o.ToMetres();
            return new GH_Box(new Box(new BoundingBox(lo.X * units, lo.Y * units, lo.Z * units, hi.X * units, hi.Y * units, hi.Z * units)));
        }));
        da.SetDataList(3, (cell.Limits?.KeepOut ?? []).Select(k => new GH_Box(new Box(new BoundingBox(
            k.XMm[0] / 1000 * units, k.YMm[0] / 1000 * units, k.ZMm[0] / 1000 * units,
            k.XMm[1] / 1000 * units, k.YMm[1] / 1000 * units, k.ZMm[1] / 1000 * units)))));
        da.SetDataList(4, cell.HomeRad.Select(x => new GH_Number(x)));
        Message = cell.Name;
        if (cell.Limits is null) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "No limits in this cell: simulation only.");
        else if (!cell.ConfirmedByUser) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Not confirmed yet: real mode asks once.");
    }

    internal static string Describe(CellConfig c)
    {
        var ci = CultureInfo.InvariantCulture;
        var lines = new List<string>
        {
            $"Cell {c.Name}: {c.Description}",
            $"File: {c.FilePath}",
            $"Robot: {(c.RobotIp.Length > 0 ? c.RobotIp : "(no address: simulation only)")}, {c.RobotModel}",
            $"TCP: {c.TcpZMm.ToString("F1", ci)} mm along the flange z",
            "Home: " + string.Join(", ", c.HomeDeg.Select(d => d.ToString("F3", ci))) + " deg",
            string.Format(ci, "Speeds: start {0:F0} mm/s (real), {1:F0} mm/s (sim), cap {2:F0} mm/s, joints {3:F2} rad/s",
                c.Speeds.SlowMps * 1000, c.Speeds.NormalMps * 1000, c.Speeds.CapMps * 1000, c.Speeds.JointRps),
            "Limits: " + (c.Limits is null ? "none" : new CellLimits(c).Describe()),
            "Keep-out: " + (c.Limits is null || c.Limits.KeepOut.Length == 0 ? "none" : string.Join(", ", c.Limits.KeepOut.Select(k => $"{k.Name} ({string.Join(" ", k.Points)})"))),
            $"Gripper: {c.Gripper.Type}" + (c.Gripper.Type == "EGH" ? $", TURCK {c.Gripper.TurckIp} port {c.Gripper.IoLinkPort}, open {c.Gripper.OpenWidthMm.ToString("F1", ci)} mm" : ""),
            "Confirmed for real mode: " + (c.ConfirmedByUser ? $"yes ({c.ConfirmedAtUtc})" : "not yet"),
        };
        return string.Join(Environment.NewLine, lines);
    }

    internal static void OpenCellsFolder()
    {
        try
        {
            CellConfig.EnsureExamples();
            Process.Start(new ProcessStartInfo(CellConfig.CellsFolder) { UseShellExecute = true });
        }
        catch (Exception e) { MessageBox.Show(e.Message, "UR Cell"); }
    }

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        Menu_AppendItem(menu, "Open the cells folder", (_, _) => OpenCellsFolder());
        Menu_AppendItem(menu, "Edit this cell file (Notepad)", (_, _) => EditFile());
        Menu_AppendItem(menu, "Restore the Ginger example…", (_, _) => RestoreGinger());
        Menu_AppendItem(menu, "Reload", (_, _) => ExpireSolution(true));
    }

    void EditFile()
    {
        string name = "Ginger";
        if (Params.Input[0].VolatileData.AllData(true).FirstOrDefault() is GH_String s) name = s.Value;
        try
        {
            var cell = CellConfig.LoadByName(name.Trim());
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{cell.FilePath}\"") { UseShellExecute = true });
            MessageBox.Show("Save the file in Notepad, then right-click this component and choose Reload.\n\n" +
                            "Changing limits or the robot address resets the confirmation for real mode only if you set " +
                            "\"confirmed_by_user\" to false.", "UR Cell");
        }
        catch (Exception e) { MessageBox.Show(e.Message, "UR Cell"); }
    }

    void RestoreGinger()
    {
        string path = Path.Combine(CellConfig.CellsFolder, "Ginger.json");
        if (File.Exists(path) && MessageBox.Show($"Replace {path} with the shipped Ginger example?\n\nYour changes to that file are lost.",
                "UR Cell", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try
        {
            CellConfig.Ginger().Save(path);
            ExpireSolution(true);
        }
        catch (Exception e) { MessageBox.Show(e.Message, "UR Cell"); }
    }
}
