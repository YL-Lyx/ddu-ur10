using System.Globalization;
using DDU.UR10.Core.Gripper;
using DDU.UR10.Core.State;
using DDU.UR10.Core.Teleop;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>
/// What ① UR Teleop's Session output carries. Stable for the component's lifetime: it always points at the
/// component's current run, so downstream components need no new value when the run restarts.
/// </summary>
public sealed class TeleopHandle
{
    static readonly JointHistory Empty = new(2);
    readonly Func<TeleopSession?> current;

    internal TeleopHandle(Guid owner, Func<TeleopSession?> current)
    {
        Owner = owner;
        this.current = current;
    }

    /// <summary>Instance id of the UR Teleop component.</summary>
    public Guid Owner { get; }
    internal RobotBinding? Binding { get; set; }

    /// <summary>The running session, or null while Run is false.</summary>
    public TeleopSession? Session => current();

    /// <summary>Recent joint states of the arm (real or simulated). Empty while nothing runs. Agreed with the camera.</summary>
    public IJointHistory History => (IJointHistory?)current()?.History ?? Empty;

    public TeleopStatus? Status => current()?.Status;

    /// <summary>Flange to TCP along the flange z, metres.</summary>
    public double TcpZ => current()?.TcpZ ?? 0.1875;

    public override string ToString()
    {
        var s = current();
        if (s is null) return "UR Teleop session (not running)";
        string mode = s.Mode switch { TeleopMode.Sim => "simulation", TeleopMode.Rehearse => "rehearsal", _ => "REAL" };
        return $"UR Teleop session ({mode}, {s.Cell?.Name ?? "no cell"})";
    }
}

public sealed class GH_TeleopSession : GH_Goo<TeleopHandle>
{
    public GH_TeleopSession() { }
    public GH_TeleopSession(TeleopHandle handle) : base(handle) { }

    public override bool IsValid => Value is not null;
    public override string TypeName => "UR Teleop Session";
    public override string TypeDescription => "A UR Teleop run: joint history, status and the recorder link.";
    public override IGH_Goo Duplicate() => new GH_TeleopSession(Value);
    public override string ToString() => Value?.ToString() ?? "Null session";

    /// <summary>The joint history (DESIGN.md section 13: what the camera reads).</summary>
    public override object ScriptVariable() => Value?.History!;
}

/// <summary>What ② EGH Gripper hands to ① UR Teleop: the gripper and how to draw it.</summary>
public sealed class GripperHandle
{
    internal GripperHandle(IGripper gripper, double openWidthMm, Mesh? housing, Mesh? leftJaw, Mesh? rightJaw)
    {
        Gripper = gripper;
        OpenWidthMm = openWidthMm;
        Housing = housing;
        LeftJaw = leftJaw;
        RightJaw = rightJaw;
    }

    public IGripper Gripper { get; }
    internal string? RobotName { get; init; }
    internal object? OpenTool { get; init; }
    internal object? CloseTool { get; init; }
    internal object? ToolAt(double width) => !double.IsFinite(width) || width >= OpenWidthMm * 0.5
        ? OpenTool ?? CloseTool : CloseTool ?? OpenTool;
    internal object? PreviewTool(double width)
    {
        var tool = ToolAt(width);
        return DDU.UR10.GH.Bridge.RobotsBridge.Current?.EghTool(tool, width) ?? tool;
    }
    public double OpenWidthMm { get; }

    /// <summary>User meshes in the flange frame at the zero pose (flange at the world origin, flange z = world z), jaws open.</summary>
    public Mesh? Housing { get; }
    public Mesh? LeftJaw { get; }
    public Mesh? RightJaw { get; }

    public override string ToString() => $"EGH Gripper ({Gripper.Description})";
}

public sealed class GH_Gripper : GH_Goo<GripperHandle>
{
    public GH_Gripper() { }
    public GH_Gripper(GripperHandle handle) : base(handle) { }

    public override bool IsValid => Value is not null;
    public override string TypeName => "EGH Gripper";
    public override string TypeDescription => "A gripper for UR Teleop (simulated or the SCHUNK EGH via TURCK).";
    public override IGH_Goo Duplicate() => new GH_Gripper(Value);
    public override string ToString() => Value?.ToString() ?? "Null gripper";
    public override object ScriptVariable() => Value?.Gripper!;
}

public sealed class GH_Cell : GH_Goo<CellConfig>
{
    public GH_Cell() { }
    public GH_Cell(CellConfig cell) : base(cell) { }

    public override bool IsValid => Value is not null;
    public override string TypeName => "UR Cell";
    public override string TypeDescription => "A robot cell: robot address, limits, home pose, surroundings, gripper.";
    public override IGH_Goo Duplicate() => new GH_Cell(Value);
    public override string ToString() => Value is null ? "Null cell" : $"UR Cell {Value.Name}";
}

internal static class TeleopInputs
{
    /// <summary>Document units per metre (1000 for a millimetre document).</summary>
    public static double UnitsPerMetre =>
        RhinoMath.UnitScale(UnitSystem.Meters, RhinoDoc.ActiveDoc?.ModelUnitSystem ?? UnitSystem.Millimeters);

    /// <summary>A cell from the Cell input: a UR Cell, a cell name or a path to a cell file. Null when nothing is connected.</summary>
    public static CellConfig? Cell(object? value, out string? error)
    {
        error = null;
        switch (value)
        {
            case null:
                return null;
            case GH_Cell c:
                return c.Value;
            case CellConfig c:
                return c;
            case GH_String s:
                return Cell(s.Value, out error);
            case string text when !string.IsNullOrWhiteSpace(text):
                try
                {
                    CellConfig.EnsureExamples();
                    return CellConfig.LoadByName(text.Trim());
                }
                catch (Exception e)
                {
                    error = $"Cell '{text}': {e.Message}";
                    return null;
                }
            case IGH_Goo goo when goo.ScriptVariable() is { } inner && !ReferenceEquals(inner, goo):
                return Cell(inner, out error);
            default:
                error = $"Cell input: {value.GetType().Name} is not a cell. Connect a UR Cell component or a cell name.";
                return null;
        }
    }

    public static GripperHandle? Gripper(object? value) => value switch
    {
        GH_Gripper g => g.Value,
        GripperHandle h => h,
        _ => null,
    };

    /// <summary>Sim / Rehearse / Real from text or a number (0, 1, 2).</summary>
    public static bool Mode(string? text, out TeleopMode mode)
    {
        mode = TeleopMode.Sim;
        if (string.IsNullOrWhiteSpace(text)) return true;
        switch (text.Trim().ToLowerInvariant())
        {
            case "sim": case "simulation": case "0": mode = TeleopMode.Sim; return true;
            case "rehearse": case "rehearsal": case "1": mode = TeleopMode.Rehearse; return true;
            case "real": case "2": mode = TeleopMode.Real; return true;
            default: return false;
        }
    }

    public static string F(double v, string format = "F1") => v.ToString(format, CultureInfo.InvariantCulture);
}
