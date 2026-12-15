using Robots;
using Custom = Robots.Commands.Custom;
using Group = Robots.Commands.Group;

namespace DDU.UR10.RobotsAdapter;

/// <summary>DDU tutorial 01, clusters 3 and 22. Uses the controller's EGH-SCHUNK 1.0.2
/// daemon. No host socket, direct Modbus writer, I/O reset, reference move or payload change.</summary>
internal static partial class EghUrScript
{
    // One shared declaration per program. Robots indents only the first line of a Custom block.
    static string Block(string text) => text.ReplaceLineEndings("\n  ");
    sealed class Setup(string code, string? station = null) : Custom("DDU_EGH_Library", Manufacturers.UR, declaration: code)
    {
        protected override bool Validate(Program program)
        {
            if (station != null && program.RobotSystem.Name != station)
                throw new ArgumentException($"EGH profile {station} does not match {program.RobotSystem.Name}.");
            ValidatePath(program);
            return base.Validate(program);
        }
    }

    static readonly Setup Library = new(Block("""
        ddu_egh = rpc_factory("xmlrpc", "http://127.0.0.1:40408/RPC2")
        def ddu_egh_fail(reason):
          textmsg("DDU EGH: ", reason)
          popup(reason, title="DDU EGH", error=True, blocking=True)
          halt
        end
        def ddu_egh_check():
          if not ddu_egh.is_connected():
            ddu_egh_fail("SCHUNK disconnected")
          end
          if ddu_egh.getActStatus() != 3:
            ddu_egh_fail("SCHUNK not ready")
          end
          if not ddu_egh.get_Referenced():
            ddu_egh_fail("SCHUNK not referenced")
          end
        end
        def ddu_egh_idle():
          ddu_egh_check()
          if ddu_egh.isCmdActive():
            ddu_egh_fail("Another EGH command is active")
          end
        end
        def ddu_egh_begin():
          ddu_egh_idle()
          if norm(get_actual_joint_speeds()) > 0.01:
            ddu_egh_fail("Robot still moving at EGH target")
          end
        end
        def ddu_egh_done():
          local polls = 0
          while ddu_egh.isCmdActive():
            ddu_egh_check()
            if polls >= 375:
              ddu_egh_fail("EGH completion timeout")
            end
            polls = polls + 1
            sync()
          end
          ddu_egh_check()
        end
        ddu_egh_idle()
        ddu_egh.resetPrgBreak()
        """));

    static readonly Custom Grip = new("DDU_EGH_Grip", Manufacturers.UR, Block("""
        ddu_egh_begin()
        ddu_egh.set_DesiredPosition(1.0)
        sync()
        if not ddu_egh.cmdGrip(0,0,0):
          ddu_egh_fail("Grip request refused")
        end
        """));
    static readonly Custom Release = new("DDU_EGH_Release", Manufacturers.UR, Block("""
        ddu_egh_begin()
        if not ddu_egh.cmdRelease(0):
          ddu_egh_fail("Release request refused")
        end
        """));
    static readonly Custom CheckGrip = new("DDU_EGH_Held", Manufacturers.UR, Block("""
        ddu_egh_done()
        if (not ddu_egh.isSuccess()) or (not ddu_egh.isBlocked()) or ddu_egh.isEndStop():
          ddu_egh_fail("Grip not confirmed. Check workpiece")
        end
        """));
    static readonly Custom CheckRelease = new("DDU_EGH_Released", Manufacturers.UR, Block("""
        ddu_egh_done()
        if (not ddu_egh.isSuccess()) or (not ddu_egh.isOpen()):
          ddu_egh_fail("Release not confirmed")
        end
        """));

    internal static Command Initial(double width)
    {
        if (width != 0 && width != EghGeometry.MaxGap)
            throw new ArgumentException("Start the hardware path with a known gap of 0 or 78 mm.");
        string state = width == 0 ? "isClosed" : "isOpen";
        var check = new Custom("DDU_EGH_Initial", Manufacturers.UR, Block($"""
            if not ddu_egh.{state}():
              ddu_egh_fail("Initial EGH state differs from the path")
            end
            """), runBefore: true);
        return new Group([Library, check]);
    }

    internal static Command Action(EghWait wait, bool holding)
    {
        if (wait.Width == EghGeometry.MaxGap)
            return new Group([Library, Release, wait, CheckRelease]);
        if (wait.Width == 0 || holding)
            return new Group([Library, Grip, wait, CheckGrip]);
        throw new ArgumentException("Ambiguous intermediate gap. Use 0 for grip, 78 for release, or a confirmed recorded grasp. No positioning command was inferred.");
    }

    static void ValidatePath(Program program)
    {
        if (program.RobotSystem is not SystemUR || program.RobotSystem.Name is not ("DDU-UR10-Ginger" or "DDU-UR10-Fred"))
            throw new ArgumentException("SCHUNK export requires a DDU UR10 with the EGH URCap.");
        if (program.Attributes.OfType<Setup>().Count() != 1)
            throw new ArgumentException("Multiple EGH drivers or gateway configurations in one program.");
        foreach (var custom in program.Attributes.OfType<Custom>())
        {
            if (custom is Setup || custom == Grip || custom == Release || custom == CheckGrip || custom == CheckRelease) continue;
            if ((custom.TryGetCommand(Manufacturers.UR, out var code) && IsLegacy(code)) ||
                (custom.TryGetDeclaration(Manufacturers.UR, out var declaration) && IsLegacy(declaration)))
                throw new ArgumentException("Remove the old SCHUNK initialization and Grippers_Cmd before enabling EGH export.");
        }

        static bool IsLegacy(string text) => text.Contains("EGH.", StringComparison.Ordinal) ||
            text.Contains("40408/RPC2", StringComparison.Ordinal) || text.Contains("MOD_CMD_", StringComparison.Ordinal);
        bool hasAction = false;
        foreach (var target in program.Targets)
        {
            var pt = target.ProgramTargets[0];
            var actions = pt.Commands.OfType<EghWait>().ToArray();
            if (actions.Length == 0) continue;
            if (actions.Any(a => !a.Hardware)) throw new ArgumentException("Mixed preview and URCap actions in the same path.");
            hasAction = true;
            if (target.Index == 0 || pt.Target.Zone.Distance != 0 ||
                pt.Target is CartesianTarget { Motion: not (Motions.Joint or Motions.Linear) } ||
                actions.Length != 1 || EghGeometry.Read(pt.Target.Tool) == null)
                throw new ArgumentException($"EGH target {target.Index}: use one action after the first pose, a DDU EGH Tool, MoveJ or MoveL and Zone 0.");
        }
        if (!hasAction) throw new ArgumentException("The selected program has no EGH action after its initial pose.");
    }
}
