using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace DDU.UR10.Core.Gripper;

/// <summary>The station a direct-Modbus EGH program talks to: the TURCK gateway and the EGH's IO-Link port.</summary>
public readonly record struct EghStation(string Robot, string TurckIp, int IoLinkPort)
{
    /// <summary>Throws unless the address is a unicast IPv4 address and the port is 1-4.</summary>
    public void Validate()
    {
        if (IoLinkPort is < 1 or > 4)
            throw new ArgumentException($"IO-Link port must be 1-4, got {IoLinkPort}.");
        if (!IPAddress.TryParse(TurckIp, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != TurckIp || IPAddress.IsLoopback(ip) || ip.GetAddressBytes()[0] is 0 or >= 224)
            throw new ArgumentException($"TURCK address must be a unicast IPv4 address, got '{TurckIp}'.");
    }
}

/// <summary>How a generated program drives the EGH.</summary>
public enum EghBackend
{
    /// <summary>The UR controller talks Modbus TCP to the TURCK itself. No SCHUNK URCap involved.</summary>
    DirectModbus,
    /// <summary>Calls the SCHUNK "EGH-SCHUNK" URCap 1.0.2 daemon over XML-RPC (127.0.0.1:40408 on the controller).</summary>
    UrCap102,
}

/// <summary>
/// URScript for the SCHUNK EGH 80 on a UR CB3 (PolyScope 3.15). Both backends define the same four calls, so a path
/// is the same text apart from the library:
/// <list type="bullet">
/// <item><c>ddu_egh_start(kind, part)</c> before the first move: the gripper must already be in the path's first state.</item>
/// <item><c>ddu_egh_begin(code, force)</c> on arrival: wait until the arm is at rest, then send the command.</item>
/// <item><c>ddu_egh_finish(kind, part)</c> after the native wait: confirm the new state or stop the EGH and halt.</item>
/// <item><c>ddu_egh_end()</c> after the last target: let go of the gateway.</item>
/// </list>
/// kind: 1 open, 2 closed on nothing, 3 holding a part of <c>part</c> mm. Rules shared with the PC driver
/// (<see cref="EghDriver"/>): four-phase handshake, 0.15 s settle, two equal reads, the same flag meanings.
/// </summary>
public static class EghScript
{
    public const double SettleS = 0.15;
    /// <summary>Confirmation timeout after the handshake (the PC driver's grip and release timeouts).</summary>
    public const double MotionTimeoutS = 3.0;
    /// <summary>Each handshake phase. The PC driver allows 0.3 s; the vendor scripts 2-4 s.</summary>
    public const double EchoTimeoutS = 1.0;
    /// <summary>Flags that equal the ones before the command count only after this (they may be stale).</summary>
    public const double StaleS = 0.6;
    public const int SignalHz = 50;
    /// <summary>Command word with Stop and no execute bit: no command runs, and it is never FastStop (code 0).</summary>
    public const int IdleWord = EghProtocol.CmdStop << 8;
    public const string UrCapEndpoint = "http://127.0.0.1:40408/RPC2";

    static string I(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    static string Mm(double mm) => mm.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Signal names carry the port and never use the SCHUNK URCaps' MOD_* names.</summary>
    public static string Signal(string what, int port) => I($"DDU_EGH_{what}_{port}");

    public static int Kind(EghState state) => state switch { EghState.Open => 1, EghState.ClosedEmpty => 2, _ => 3 };
    static double Part(EghStep step) => step.State == EghState.Holding ? step.WidthMm : 0;

    public static string Start(EghStep first) => I($"ddu_egh_start({Kind(first.State)}, {Mm(Part(first))})");

    public static string Begin(EghStep step) => step.State == EghState.Open
        ? I($"ddu_egh_begin({EghProtocol.CmdRelease}, 0)")
        : I($"ddu_egh_begin({EghProtocol.CmdGrip}, {EghProtocol.ForceCode(step.ForcePercent)})");

    public static string Finish(EghStep step) => I($"ddu_egh_finish({Kind(step.State)}, {Mm(Part(step))})");

    public const string End = "ddu_egh_end()";

    public static string Library(EghBackend backend, EghStation? station) => backend switch
    {
        EghBackend.DirectModbus => ModbusLibrary(station ?? throw new ArgumentException("Direct Modbus needs the TURCK address and IO-Link port.")),
        _ => UrCapLibrary(),
    };

    /// <summary>Tells the two libraries apart in generated text.</summary>
    public static string Header(EghBackend backend) => backend == EghBackend.DirectModbus
        ? "# DDU EGH 80 · direct Modbus"
        : "# DDU EGH 80 · SCHUNK EGH URCap 1.0.2";

    // Shared by both libraries: state rules, the gap check and the arm-at-rest wait.
    static string Common() => I($$"""
        def ddu_egh_is(s, b, e, gap, kind, part):
          if kind == 1:
            return s and e and (gap >= {{Mm(EghPlan.OpenWidthMm - EghPlan.OpenToleranceMm)}})
          elif kind == 2:
            return b and (gap <= {{Mm(EghPlan.ClosedToleranceMm)}})
          end
          return s and b and (not e) and (norm(gap - part) <= {{Mm(EghPlan.PartToleranceMm)}})
        end
        def ddu_egh_why(s, b, e, gap, kind):
          if kind == 1:
            return "Release not confirmed: the jaws did not reach the open end stop."
          elif kind == 2:
            if s and b and (gap > {{Mm(EghPlan.ClosedToleranceMm)}}):
              return "A part is between the jaws, but this step closes on nothing. Use the part width to grip it."
            end
            return "Close not confirmed: the jaws did not close."
          end
          if b and (gap <= {{Mm(EghPlan.ClosedToleranceMm)}}):
            return "Grip failed: the jaws closed on nothing. Check the part."
          elif s and b and (not e):
            return "Grip failed: holding a part of the wrong width. Check the part."
          end
          return "Grip not confirmed: the jaws did not stop on a part."
        end
        def ddu_egh_still():
          local i = 0
          while not is_steady():
            if i >= 100:
              ddu_egh_fail("The arm is still moving at the gripper target. Use Zone 0.")
            end
            sleep(0.02)
            i = i + 1
          end
        end
        """);

    static string ModbusLibrary(EghStation s)
    {
        s.Validate();
        int p = s.IoLinkPort;
        int pdin = EghProtocol.PdinAddress(p), pdout = EghProtocol.PdoutAddress(p);
        string basic = Signal("BASIC", p), status = Signal("STATUS", p), posHi = Signal("POS_HI", p), posLo = Signal("POS_LO", p);
        string control = Signal("CONTROL", p), force = Signal("FORCE", p), targetHi = Signal("TARGET_HI", p), targetLo = Signal("TARGET_LO", p);
        var signals = new[]
        {
            (basic, 0, 2), (status, pdin, 2), (posHi, pdin + 2, 2), (posLo, pdin + 3, 2),
            (control, pdout, 3), (force, pdout + 1, 3), (targetHi, pdout + 2, 3), (targetLo, pdout + 3, 3),
        };
        string delete = string.Join("\n  ", signals.Select(x => I($"modbus_delete_signal(\"{x.Item1}\")")));
        string add = string.Join("\n    ", signals.Select(x => I(
            $"modbus_add_signal(\"{s.TurckIp}\", 255, {x.Item2}, {x.Item3}, \"{x.Item1}\")\n    modbus_set_signal_update_frequency(\"{x.Item1}\", {SignalHz})")));
        int polls = (int)Math.Round(MotionTimeoutS / 0.04), echoPolls = (int)Math.Round(EchoTimeoutS / 0.02);
        int stalePolls = (int)Math.Round(StaleS / 0.04);
        return Header(EghBackend.DirectModbus) + I($$"""
             · TURCK {{s.TurckIp}} · IO-Link port {{p}} · no SCHUNK URCap or daemon
            global ddu_egh_linked = False
            global ddu_egh_ours = False
            global ddu_egh_before = 0
            global ddu_egh_gap0 = 0.0
            global ddu_egh_execute = False
            def ddu_egh_end():
              if ddu_egh_linked and ddu_egh_execute:
                # Ginger's TURCK keeps its outputs (watchdog 0): never leave the execute bit set.
                modbus_set_output_register("{{control}}", {{IdleWord}}, False)
                sleep(0.1)
              end
              global ddu_egh_execute = False
              {{delete}}
              global ddu_egh_linked = False
            end
            def ddu_egh_fail(reason):
              textmsg("DDU EGH: ", reason)
              ddu_egh_end()
              popup(reason, title="DDU EGH", error=True, blocking=True)
              halt
            end
            """) + "\n" + Common() + "\n" + I($$"""
            def ddu_egh_word(name):
              local value = modbus_get_signal_status(name, False)
              if value < 0:
                value = value + 65536
              end
              return value
            end
            def ddu_egh_link():
              if not ddu_egh_linked:
                ddu_egh_end()
                {{add}}
                global ddu_egh_linked = True
                sleep(0.5)
              end
            end
            def ddu_egh_write(word):
              modbus_set_output_register("{{control}}", word, False)
            end
            def ddu_egh_intruder():
              ddu_egh_fail("Another controller sent an EGH command (SCHUNK URCap daemon, Teleop or ur_cell). Stop it, then run again.")
            end
            def ddu_egh_bits():
              local basic = integer_to_binary_list(ddu_egh_word("{{basic}}"))
              if not basic[{{7 + p}}]:
                ddu_egh_fail("TURCK {{s.TurckIp}} port {{p}}: no valid IO-Link data. Check the EGH cable and the gateway.")
              end
              return integer_to_binary_list(ddu_egh_word("{{status}}"))
            end
            def ddu_egh_ready(bits):
              if (not bits[8]) and (not bits[9]) and (not bits[10]):
                ddu_egh_fail("EGH in ERROR. Acknowledge it, then run the program again.")
              end
              if (not bits[8]) or (not bits[9]) or bits[10]:
                ddu_egh_fail("EGH not ready (maintenance or out of specification).")
              end
              if not bits[11]:
                ddu_egh_fail("EGH not referenced. Enable it (acknowledge and reference) first.")
              end
            end
            def ddu_egh_gap():
              local hi = ddu_egh_word("{{posHi}}")
              local lo = ddu_egh_word("{{posLo}}")
              local sign = 1.0
              if hi >= 32768:
                sign = -1.0
                hi = hi - 32768
              end
              local exponent = floor(hi / 128)
              local position = 0.0
              if exponent > 0:
                position = sign * (1.0 + ((hi - exponent * 128) * 65536.0 + lo) / 8388608.0) * pow(2.0, exponent - 127)
              end
              if (exponent == 255) or (position < -5.0) or (position > 45.0):
                ddu_egh_fail("Invalid EGH jaw position")
              end
              return {{Mm(EghPlan.OpenWidthMm)}} - 2.0 * position
            end
            def ddu_egh_flags(bits):
              local f = 0
              if bits[12]:
                f = f + 1
              end
              if bits[13]:
                f = f + 2
              end
              if bits[14]:
                f = f + 4
              end
              return f
            end
            def ddu_egh_echo(value):
              local i = 0
              while i < {{echoPolls}}:
                local bits = ddu_egh_bits()
                if bits[15] == value:
                  return True
                end
                sleep(0.02)
                i = i + 1
              end
              ddu_egh_fail("EGH did not answer the command handshake.")
            end
            def ddu_egh_send(code, force):
              local bits = ddu_egh_bits()
              ddu_egh_ready(bits)
              if bits[15]:
                if ddu_egh_ours:
                  ddu_egh_intruder()
                end
                ddu_egh_write({{IdleWord}})
                ddu_egh_echo(False)
              end
              global ddu_egh_ours = True
              global ddu_egh_before = ddu_egh_flags(ddu_egh_bits())
              global ddu_egh_gap0 = ddu_egh_gap()
              modbus_set_output_register("{{force}}", force * 256, False)
              modbus_set_output_register("{{targetHi}}", 0, False)
              modbus_set_output_register("{{targetLo}}", 0, False)
              ddu_egh_write(code * 256)
              sleep(0.1)
              global ddu_egh_execute = True
              ddu_egh_write(32768 + code * 256)
              ddu_egh_echo(True)
              ddu_egh_write(code * 256)
              global ddu_egh_execute = False
              ddu_egh_echo(False)
            end
            def ddu_egh_start(kind, part):
              ddu_egh_link()
              local bits = ddu_egh_bits()
              ddu_egh_ready(bits)
              if bits[15]:
                ddu_egh_write({{IdleWord}})
                ddu_egh_echo(False)
                bits = ddu_egh_bits()
              end
              global ddu_egh_ours = True
              if not ddu_egh_is(bits[12], bits[14], bits[13], ddu_egh_gap(), kind, part):
                ddu_egh_fail("The gripper does not start as the path expects. Open or close it as the first target shows, then run again.")
              end
            end
            def ddu_egh_begin(code, force):
              ddu_egh_link()
              ddu_egh_still()
              ddu_egh_send(code, force)
            end
            def ddu_egh_finish(kind, part):
              sleep({{Mm(SettleS)}})
              local stable = 0
              local i = 0
              while i < {{polls}}:
                local bits = ddu_egh_bits()
                ddu_egh_ready(bits)
                if bits[15]:
                  ddu_egh_intruder()
                end
                local gap = ddu_egh_gap()
                local fresh = (ddu_egh_flags(bits) != ddu_egh_before) or (norm(gap - ddu_egh_gap0) > 2.0) or (i >= {{stalePolls}})
                if (bits[12] or bits[14]) and fresh:
                  stable = stable + 1
                  if stable >= 2:
                    if not ddu_egh_is(bits[12], bits[14], bits[13], gap, kind, part):
                      ddu_egh_fail(ddu_egh_why(bits[12], bits[14], bits[13], gap, kind))
                    end
                    return True
                  end
                else:
                  stable = 0
                end
                sleep(0.04)
                i = i + 1
              end
              ddu_egh_send({{EghProtocol.CmdStop}}, 0)
              ddu_egh_fail("Gripper step not confirmed in time. The EGH was stopped.")
            end
            """);
    }

    static string UrCapLibrary() => Header(EghBackend.UrCap102) + I($$"""
         · XML-RPC daemon {{UrCapEndpoint}} on the controller
        ddu_egh = rpc_factory("xmlrpc", "{{UrCapEndpoint}}")
        global ddu_egh_linked = False
        def ddu_egh_end():
          global ddu_egh_linked = False
        end
        def ddu_egh_fail(reason):
          textmsg("DDU EGH: ", reason)
          popup(reason, title="DDU EGH", error=True, blocking=True)
          halt
        end
        """) + "\n" + Common() + "\n" + I($$"""
        def ddu_egh_ready():
          if not ddu_egh.is_connected():
            ddu_egh_fail("SCHUNK EGH URCap: the gripper is not connected. Connect it in the installation tab.")
          end
          if ddu_egh.getActStatus() != 3:
            ddu_egh_fail("EGH not ready (error, maintenance or out of specification). Acknowledge it in the SCHUNK URCap.")
          end
          if not ddu_egh.get_Referenced():
            ddu_egh_fail("EGH not referenced. Reference it in the SCHUNK URCap first.")
          end
          if not ddu_egh_linked:
            ddu_egh.resetPrgBreak()
            global ddu_egh_linked = True
          end
        end
        def ddu_egh_gap():
          return {{Mm(EghPlan.OpenWidthMm)}} - 2.0 * ddu_egh.get_CurrentPosition()
        end
        def ddu_egh_start(kind, part):
          ddu_egh_ready()
          if ddu_egh.isCmdActive():
            ddu_egh_fail("Another EGH command is still running.")
          end
          if not ddu_egh_is(ddu_egh.isSuccess(), ddu_egh.isBlocked(), ddu_egh.isEndStop(), ddu_egh_gap(), kind, part):
            ddu_egh_fail("The gripper does not start as the path expects. Open or close it as the first target shows, then run again.")
          end
        end
        def ddu_egh_begin(code, force):
          ddu_egh_ready()
          ddu_egh_still()
          if ddu_egh.isCmdActive():
            ddu_egh_fail("Another EGH command is still running.")
          end
          if code == {{EghProtocol.CmdRelease}}:
            ddu_egh.cmdRelease(0)
          else:
            ddu_egh.set_DesiredPosition(1.0)
            ddu_egh.cmdGrip(0, 0, force)
          end
        end
        def ddu_egh_finish(kind, part):
          sleep({{Mm(SettleS)}})
          local stable = 0
          local i = 0
          while i < {{(int)Math.Round(MotionTimeoutS / 0.04)}}:
            ddu_egh_ready()
            if not ddu_egh.isCmdActive():
              stable = stable + 1
              if stable >= 2:
                local s = ddu_egh.isSuccess()
                local b = ddu_egh.isBlocked()
                local e = ddu_egh.isEndStop()
                local gap = ddu_egh_gap()
                if not ddu_egh_is(s, b, e, gap, kind, part):
                  ddu_egh_fail(ddu_egh_why(s, b, e, gap, kind))
                end
                return True
              end
            else:
              stable = 0
            end
            sleep(0.04)
            i = i + 1
          end
          ddu_egh.cmdStop()
          ddu_egh_fail("Gripper step not confirmed in time. The EGH was stopped.")
        end
        """);
}
