using DDU.UR10.Core.Gripper;
using DDU.UR10.GH.Bridge;
using Grasshopper.Kernel.Types;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>What EGH Action and Record Targets put into exported programs.</summary>
internal enum EghExport
{
    /// <summary>Animation and native waits only. No gripper code.</summary>
    Preview,
    /// <summary>The controller drives the TURCK over Modbus TCP itself. No SCHUNK URCap.</summary>
    DirectModbus,
    /// <summary>Calls the SCHUNK EGH-SCHUNK URCap 1.0.2 daemon.</summary>
    UrCap102,
}

/// <summary>
/// The one place that turns gripper states into Robots commands, for both workflows (EGH Action and Record Targets):
/// same actions, same timing, same hardware code.
/// </summary>
internal static class EghPathBuilder
{
    /// <summary>SCHUNK: 0.8 s to close, 0.8 s to open (without PLC reaction time).</summary>
    internal const double FullStrokeSeconds = 0.8;

    // Saved definitions store ExportEgh + DirectEgh; keep those keys.
    internal static EghExport FromSaved(bool export, bool direct) =>
        !export ? EghExport.Preview : direct ? EghExport.DirectModbus : EghExport.UrCap102;

    internal static string Label(EghExport export, EghStation? station) => export switch
    {
        EghExport.Preview => "Preview",
        EghExport.DirectModbus => station is { } s ? $"Modbus · {s.TurckIp} · port {s.IoLinkPort}" : "Modbus",
        _ => "URCap 1.0.2",
    };

    internal static string MenuLabel(EghExport export) => export switch
    {
        EghExport.Preview => "Preview only (no gripper code)",
        EghExport.DirectModbus => "Export · direct Modbus to the TURCK (no URCap)",
        _ => "Export · SCHUNK EGH URCap 1.0.2 (XML-RPC)",
    };

    /// <summary>
    /// Commands for <paramref name="states"/> (one per target). <paramref name="single"/>: one action that starts from
    /// whatever state the gripper is in (no start check; the program lets go of the gateway after it).
    /// </summary>
    internal static (IGH_Goo Tool, IGH_Goo[] Commands, EghStation? Station) Build(RobotsBridge api, object tool,
        IReadOnlyList<EghStep> states, double fullSeconds, EghExport export, string robot, bool single)
    {
        if (!double.IsFinite(fullSeconds) || fullSeconds <= 0) throw new ArgumentException("Seconds must be positive.");
        // A single action runs whatever the start: the mesh only guesses it, and the hardware confirms the end state.
        var actions = single ? [null, states[1]] : EghPlan.Actions(states);
        int n = states.Count;
        var widths = states.Select(s => s.WidthMm).ToArray();
        var seconds = new double[n];
        for (int i = 0; i < n; i++)
            if (actions[i] != null)
                seconds[i] = single ? fullSeconds
                    : Math.Max(0.1, fullSeconds * Math.Abs(widths[i] - widths[i - 1]) / EghPlan.OpenWidthMm);
        if (export == EghExport.Preview)
        {
            var preview = api.EghPath(tool, widths, actions.Select(a => a != null).ToArray(), seconds, null, null, null, null, null, null);
            return (preview.Tool, preview.Commands, null);
        }
        EghStation? station = export == EghExport.DirectModbus ? EghConnection.Load(robot) : null;
        var backend = export == EghExport.DirectModbus ? EghBackend.DirectModbus : EghBackend.UrCap102;
        string library = EghScript.Library(backend, station);
        var begin = actions.Select(a => a is { } step ? EghScript.Begin(step) : null).ToArray();
        var finish = actions.Select(a => a is { } step ? EghScript.Finish(step) : null).ToArray();
        var path = api.EghPath(tool, widths, actions.Select(a => a != null).ToArray(), seconds, robot, library,
            single ? null : EghScript.Start(states[0]), begin, finish, EghScript.End);
        return (path.Tool, path.Commands, station);
    }
}
