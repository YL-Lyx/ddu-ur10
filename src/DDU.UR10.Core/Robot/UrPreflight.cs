using System.Globalization;
using DDU.UR10.Core.Net;
using DDU.UR10.Core.Rtde;
using DDU.UR10.Core.Time;

namespace DDU.UR10.Core.Robot;

public enum UrCheckLevel { Ok, Warning, Error }

/// <summary>One preflight item: a short name ("Model", "Safety mode", ...), a level and an English explanation.</summary>
public sealed record UrCheck(string Name, UrCheckLevel Level, string Text)
{
    public override string ToString() => $"{Level,-7} {Name}: {Text}";
}

/// <summary>
/// Result of <see cref="UrController.RunPreflightAsync"/> (docs/DESIGN.md 5.1). Errors block
/// <see cref="UrController.TryStartProgram"/> only where they concern the robot's identity (<see cref="Refusal"/>);
/// modes and programs are checked again, live, at start.
/// </summary>
public sealed record UrPreflight(
    long Time,
    IReadOnlyList<UrCheck> Checks,
    ControllerVersion? Version,
    string? Model,
    string? PolyscopeVersion,
    RegisterSurvey? Registers)
{
    public bool HasErrors => Checks.Any(c => c.Level == UrCheckLevel.Error);
    public bool HasWarnings => Checks.Any(c => c.Level == UrCheckLevel.Warning);

    /// <summary>Set when the robot is not a supported UR10 CB3 (model or software); real mode is refused.</summary>
    public string? Refusal =>
        Checks.FirstOrDefault(c => c.Level == UrCheckLevel.Error && c.Name is "Model" or "Software")?.Text;

    public RegisterBlock? Block => Registers?.Block;

    public string Summary => string.Join(Environment.NewLine, Checks);
}

/// <summary>Runs the read-only checks. Never throws; every failure becomes an item.</summary>
static class UrPreflightRunner
{
    public static UrPreflight Run(UrController controller, CancellationToken cancel)
    {
        var checks = new List<UrCheck>();
        void Add(string name, UrCheckLevel level, string text) => checks.Add(new UrCheck(name, level, text));
        var options = controller.Options;
        var reader = controller.Reader;
        string host = controller.Host;
        ControllerVersion? version = null;
        string? model = null, polyscope = null;
        RegisterSurvey? survey = null;

        try
        {
            // 1. RTDE: the always-on reader gives the version and the modes.
            controller.Connect();
            WaitFor(() => reader.Latest is not null && reader.Version is not null && reader.Stats.LastPacketAgeMs < 500
                          || reader.Status == RtdeReaderStatus.Faulted, 3, cancel);
            var state = reader.Latest;
            version = reader.Version;
            bool fresh = state is not null && reader.Stats.LastPacketAgeMs < 500;
            if (!fresh || version is null)
            {
                Add("RTDE", UrCheckLevel.Error,
                    $"No robot state from {host}:{options.RtdePort}: {reader.LastError ?? reader.Status.ToString()}. " +
                    "RTDE (port 30004) must be reachable; on PolyScope 5.10+ enable it under Settings > Security > Services.");
            }
            else
            {
                var stats = reader.Stats;
                Add("RTDE", UrCheckLevel.Ok,
                    $"protocol {reader.ProtocolVersion}, controller {version}, {stats.RateHz.ToString("F0", CultureInfo.InvariantCulture)} Hz");
            }

            // 2. Software: only UR10 CB3 with PolyScope 3.9 or newer.
            if (version is ControllerVersion v)
            {
                if (v.Major == 5)
                    Add("Software", UrCheckLevel.Error, $"Controller {v} is an e-Series / UR-Series robot (PolyScope 5): not supported, only UR10 CB3. Sim mode still works.");
                else if (v.Major >= 10)
                    Add("Software", UrCheckLevel.Error, $"Controller {v} runs PolyScope X: not supported, only UR10 CB3. Sim mode still works.");
                else if (v.Major != 3)
                    Add("Software", UrCheckLevel.Error, $"Controller {v} is not a CB3 (PolyScope 3.x): not supported.");
                else if (!v.AtLeast(3, 9))
                    Add("Software", UrCheckLevel.Error, $"PolyScope {v} is too old: 3.9 or newer is needed (RTDE registers 24-47). Update the robot software.");
                else if (!v.AtLeast(3, 14, 3))
                    Add("Software", UrCheckLevel.Warning, $"PolyScope {v}: supported, but the program uses get_steptime(), which UR's own driver only relies on from 3.14.3. Untested below that.");
                else
                    Add("Software", UrCheckLevel.Ok, $"CB3, PolyScope {v}");
            }

            // 3. Dashboard (optional): model, version and modes as PolyScope shows them.
            try
            {
                using var dash = DashboardClient.Connect(host, options.DashboardPort, TimeSpan.FromSeconds(3), cancel);
                polyscope = dash.PolyscopeVersion();
                string modelAnswer = dash.RobotModel();
                string robotMode = dash.RobotMode();
                string safetyMode = dash.SafetyMode();
                string program = dash.ProgramState();
                Add("Dashboard", UrCheckLevel.Ok,
                    $"{polyscope}; robot mode {robotMode}; safety mode {safetyMode}; program {program}");
                if (DashboardClient.NotUnderstood(modelAnswer) || modelAnswer.Length == 0)
                {
                    Add("Model", UrCheckLevel.Warning, "The dashboard does not report the model (needs PolyScope 3.12+); make sure this is a UR10.");
                }
                else
                {
                    model = modelAnswer;
                    if (modelAnswer == "UR10")
                        Add("Model", UrCheckLevel.Ok, "UR10");
                    else
                        Add("Model", UrCheckLevel.Error, $"The robot is a {modelAnswer}: only UR10 CB3 is supported. Sim mode still works.");
                }
            }
            catch (Exception e)
            {
                string why = e is ConnectFailureException { Kind: ConnectFailureKind.Refused }
                    ? "the Dashboard service is off or absent (PolyScope X has none)"
                    : e.Message;
                Add("Dashboard", UrCheckLevel.Warning, $"Not available (optional): {why}");
                Add("Model", UrCheckLevel.Warning, "Could not check the model without the dashboard; make sure this is a UR10.");
            }

            // 4. Modes and program, from RTDE.
            if (fresh && state is not null)
            {
                if (state.RobotMode == RobotModes.Running)
                    Add("Robot mode", UrCheckLevel.Ok, "RUNNING");
                else
                    Add("Robot mode", UrCheckLevel.Error, $"{state.RobotModeName}: the arm is not powered or the brakes are not released. On the pendant: ON, then START.");

                if (state.SafetyMode == RobotModes.Normal)
                    Add("Safety mode", UrCheckLevel.Ok, "NORMAL");
                else
                    Add("Safety mode", UrCheckLevel.Error, SafetyText(state.SafetyMode));

                if (controller.ProgramIsOurs)
                    Add("Program", UrCheckLevel.Ok, $"our teleop program runs (session {controller.SessionId})");
                else if (state.RuntimeState == 1)
                    Add("Program", UrCheckLevel.Ok, "no program running");
                else if (state.RuntimeState < 0)
                    Add("Program", UrCheckLevel.Warning, "the controller does not report whether a program runs");
                else
                    Add("Program", UrCheckLevel.Warning, $"another program is {state.RuntimeStateName}: starting teleop stops it (ask first)");

                double fraction = state.TargetSpeedFraction;
                if (double.IsNaN(fraction))
                    Add("Speed slider", UrCheckLevel.Ok, "not reported");
                else if (fraction < 0.995)
                    Add("Speed slider", UrCheckLevel.Warning,
                        $"at {(fraction * 100).ToString("F0", CultureInfo.InvariantCulture)} %: the arm moves slower than commanded (speedj is scaled by the slider).");
                else
                    Add("Speed slider", UrCheckLevel.Ok, "100 %");
            }

            // 5. Registers: which block is free (input SETUP only, on its own connection, closed at once).
            if (controller.Block is RegisterBlock ours)
            {
                Add("Registers", UrCheckLevel.Ok, $"in use by our program: {ours}");
            }
            else if (fresh && version is ControllerVersion rv && rv.Major == 3 && rv.AtLeast(3, 9))
            {
                try
                {
                    survey = RegisterSearch.Survey(host, options.RtdePort, options.FirstRegister, cancel);
                    Add("Registers", survey.Block is null ? UrCheckLevel.Error : UrCheckLevel.Ok, survey.Describe());
                }
                catch (Exception e)
                {
                    Add("Registers", UrCheckLevel.Error, $"Could not check the RTDE registers: {e.Message}");
                }
            }
        }
        catch (Exception e)
        {
            Add("Preflight", UrCheckLevel.Error, $"The checks stopped early: {e.Message}");
        }

        return new UrPreflight(MonoClock.Now, checks, version, model, polyscope, survey);
    }

    static string SafetyText(int mode) => mode switch
    {
        2 => "REDUCED: reduced mode is active; teleop needs NORMAL.",
        3 => "PROTECTIVE_STOP: find the cause, then unlock it on the pendant. This plugin never unlocks a stop.",
        5 => "SAFEGUARD_STOP: a safeguard input stopped the robot; clear it first.",
        6 or 7 => $"{RobotModes.SafetyModeName(mode)}: an emergency stop is pressed; release it and restart on the pendant.",
        _ => $"{RobotModes.SafetyModeName(mode)}: teleop needs NORMAL. Clear it on the pendant.",
    };

    static void WaitFor(Func<bool> condition, double seconds, CancellationToken cancel)
    {
        long end = MonoClock.Now + MonoClock.FromSeconds(seconds);
        while (!condition() && MonoClock.Now < end && !cancel.IsCancellationRequested) Thread.Sleep(20);
    }
}
