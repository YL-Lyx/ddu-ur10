using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Robots;
using Custom = Robots.Commands.Custom;
using Group = Robots.Commands.Group;

namespace DDU.UR10.RobotsAdapter;

/// <summary>
/// Wraps the URScript that DDU_UR10.gha generates (DDU.UR10.Core EghScript) in native Robots commands. The adapter
/// knows nothing about Modbus or XML-RPC: it places the text, reserves the time and checks the path.
/// </summary>
internal static class EghCommands
{
    static readonly ConditionalWeakTable<Command, object> Ours = new();
    static readonly ConcurrentDictionary<(string? Robot, string Code), Setup> Libraries = new();
    static readonly ConcurrentDictionary<(string Code, bool Before), Custom> Lines = new();

    // Robots indents only the first line of a Custom block.
    static string Block(string text) => text.ReplaceLineEndings("\n  ");

    /// <summary>The program-level library: one declaration per program.</summary>
    sealed class Setup(string code, string? robot) : Custom("DDU_EGH_Library", Manufacturers.UR, declaration: Block(code))
    {
        protected override bool Validate(Program program)
        {
            ValidatePath(program, robot);
            return base.Validate(program);
        }
    }

    internal static Command Library(string code, string? robot) =>
        Mark(Libraries.GetOrAdd((robot, code), k => new Setup(k.Code, k.Robot)));

    /// <summary>One line of generated code. Same text, same instance, so Robots sees one attribute.</summary>
    internal static Command Line(string code, bool runBefore = false) => Mark(Lines.GetOrAdd((code, runBefore), k =>
    {
        string name = Regex.Replace(k.Code, "[^A-Za-z0-9]+", "_").Trim('_');
        name = (k.Before ? "B_" : "") + name;
        return new Custom(name.Length > 32 ? name[..32] : name, Manufacturers.UR, Block(k.Code), runBefore: k.Before);
    }));

    static T Mark<T>(T command) where T : Command
    {
        Ours.AddOrUpdate(command, true);
        return command;
    }

    internal static Command Group(List<Command> commands) => commands.Count switch
    {
        0 => Command.Default,
        1 => commands[0],
        _ => new Group(commands),
    };

    static void ValidatePath(Program program, string? robot)
    {
        if (program.RobotSystem is not SystemUR)
            throw new ArgumentException("EGH hardware export needs a UR robot system.");
        if (robot != null && program.RobotSystem.Name != robot)
            throw new ArgumentException($"EGH export is set up for {robot}, but the program uses {program.RobotSystem.Name}.");
        if (program.Attributes.OfType<Setup>().Count() != 1)
            throw new ArgumentException("Two EGH libraries in one program (different backend or gateway). Use one EGH setting per program.");
        foreach (var custom in program.Attributes.OfType<Custom>())
        {
            if (Ours.TryGetValue(custom, out _)) continue;
            if ((custom.TryGetCommand(Manufacturers.UR, out var code) && IsLegacy(code)) ||
                (custom.TryGetDeclaration(Manufacturers.UR, out var declaration) && IsLegacy(declaration)))
                throw new ArgumentException("Remove the old SCHUNK initialization and Grippers_Cmd commands: the program would drive the EGH twice.");
        }

        static bool IsLegacy(string text) => text.Contains("EGH.", StringComparison.Ordinal) ||
            text.Contains("40408/RPC2", StringComparison.Ordinal) || text.Contains("MOD_CMD_", StringComparison.Ordinal) ||
            text.Contains("ddu_egh", StringComparison.Ordinal) || text.Contains("ddu_begin", StringComparison.Ordinal);

        bool hasAction = false;
        foreach (var target in program.Targets)
        {
            var pt = target.ProgramTargets[0];
            var actions = pt.Commands.OfType<EghWait>().ToArray();
            if (actions.Length == 0) continue;
            if (actions.Any(a => !a.Hardware))
                throw new ArgumentException("Preview-only and hardware EGH actions are mixed in one program. Set every EGH Action and Record Targets to the same export.");
            hasAction = true;
            if (actions.Length != 1)
                throw new ArgumentException($"Target {target.Index}: one EGH action per target.");
            if (pt.Target.Zone.Distance != 0)
                throw new ArgumentException($"Target {target.Index}: the gripper acts here, so the zone must be 0 mm. With a blend the arm would still move while the jaws close.");
            if (pt.Target is CartesianTarget { Motion: not (Motions.Joint or Motions.Linear) })
                throw new ArgumentException($"Target {target.Index}: use MoveJ or MoveL where the gripper acts.");
            if (EghGeometry.Read(pt.Target.Tool) == null)
                throw new ArgumentException($"Target {target.Index}: use the EGH Tool from EGH Action or Record Targets.");
        }
        if (!hasAction) throw new ArgumentException("The program has an EGH library but no EGH action.");
    }
}
