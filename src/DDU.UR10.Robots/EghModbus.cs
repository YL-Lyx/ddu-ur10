using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Robots;
using Custom = Robots.Commands.Custom;
using Group = Robots.Commands.Group;

namespace DDU.UR10.RobotsAdapter;

// SCHUNK Gripper 1.2.1, PolyScope 3.15.8. The controller is the only Modbus writer.
// Port/address mapping and signed execute words checked against the supplied EGHcmd.script.
internal static partial class EghUrScript
{
    static readonly ConcurrentDictionary<(string Robot, string Ip, int Port), Setup> Libraries = new();

    internal static Command Modbus(double initial, EghWait? wait, bool held, (string Robot, string Ip, int Port) station)
    {
        if (station.Port is < 1 or > 4 || !IPAddress.TryParse(station.Ip, out var ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != station.Ip ||
            IPAddress.IsLoopback(ip) || ip.GetAddressBytes()[0] is 0 or >= 224)
            throw new ArgumentException("Expected a unicast TURCK IPv4 address and IO-Link port 1–4.");
        var setup = Libraries.GetOrAdd(station, s => new Setup(ModbusLibrary(s.Ip, s.Port), s.Robot));
        if (wait == null)
        {
            if (initial != 0 && initial != EghGeometry.MaxGap)
                throw new ArgumentException("Start the path with a known gap of 0 or 78 mm.");
            return new Group([setup, initial == 0 ? StartClosed : StartOpen]);
        }
        if (wait.Width == EghGeometry.MaxGap) return new Group([setup, OpenIol, wait, FinishOpen]);
        if (wait.Width == 0 || held) return new Group([setup, GripIol, wait, FinishGrip]);
        throw new ArgumentException("Unconfirmed intermediate width. Use 0 for grip, 78 for release, or record a confirmed grasp.");
    }

    static readonly Custom StartOpen = new("DDU_OpenStart", Manufacturers.UR, "ddu_initial(True)", runBefore:true);
    static readonly Custom StartClosed = new("DDU_ClosedStart", Manufacturers.UR, "ddu_initial(False)", runBefore:true);
    static readonly Custom GripIol = new("DDU_IOL_Grip", Manufacturers.UR, Block("""
        ddu_begin(-31744, 1024)
        ddu_worker = run ddu_echo()
        """));
    static readonly Custom OpenIol = new("DDU_IOL_Release", Manufacturers.UR, Block("""
        ddu_begin(-32000, 768)
        ddu_worker = run ddu_echo()
        """));
    static readonly Custom FinishOpen = new("DDU_IOL_Released", Manufacturers.UR, Block("""
        join ddu_worker
        ddu_finish(True)
        """));
    static readonly Custom FinishGrip = new("DDU_IOL_Held", Manufacturers.UR, Block("""
        join ddu_worker
        ddu_finish(False)
        """));

    static string ModbusLibrary(string ip, int port)
    {
        int input = 1 + 16 * (port - 1), output = 2049 + 16 * (port - 1);
        var lines = new List<string> { "# DDU SCHUNK 1.2.1 / TURCK direct mapping" };
        void Signal(string name, int address, int type)
        {
            lines.Add(FormattableString.Invariant($"modbus_add_signal(\"{ip}\", 255, {address}, {type}, \"{name}_{port}\")"));
            lines.Add(FormattableString.Invariant($"modbus_set_signal_update_frequency(\"{name}_{port}\", 20)"));
        }
        Signal("DDU_VALID", 0, 2);
        Signal("MOD_STATE", input, 2);
        Signal("MOD_ACT_POS_H", input + 2, 2);
        Signal("MOD_ACT_POS_L", input + 3, 2);
        Signal("MOD_FORCE", output + 1, 3);
        Signal("MOD_DES_POS_H", output + 2, 3);
        Signal("MOD_DES_POS_L", output + 3, 3);
        Signal("MOD_CMD", output, 3);
        // Keep the handshake concurrent with the native wait. Always clear the execute edge
        // before reporting handshake failure. A stale SUCCESS alone cannot release the next move.
        lines.Add(FormattableString.Invariant($$"""
            def ddu_fail(reason):
              textmsg("DDU EGH: ", reason)
              popup(reason, title="DDU EGH", error=True, blocking=True)
              halt
            end
            def ddu_state():
              local valid = integer_to_binary_list(modbus_get_signal_status("DDU_VALID_{{port}}"))
              local bits = integer_to_binary_list(modbus_get_signal_status("MOD_STATE_{{port}}"))
              if (not valid[{{8+port}}]) or (not bits[11]) or (not bits[8]) or (not bits[9]) or bits[10]:
                ddu_fail("Check EGH link, reference and device state")
              end
              return bits
            end
            def ddu_position():
              local hi = modbus_get_signal_status("MOD_ACT_POS_H_{{port}}")
              local lo = modbus_get_signal_status("MOD_ACT_POS_L_{{port}}")
              if (hi < 0) or (hi > 16932) or (lo < 0) or (lo > 65535):
                ddu_fail("Invalid jaw position")
              end
              local exponent = floor(hi / 128)
              if exponent == 0:
                return 0.0
              end
              return (1.0 + ((hi - exponent * 128) * 65536.0 + lo) / 8388608.0) * pow(2.0, exponent - 127)
            end
            def ddu_initial(opened):
              local state = ddu_state()
              local position = ddu_position()
              if state[15] or (opened and (position > 0.2)) or ((not opened) and (position < 38.8)):
                ddu_fail("Initial EGH state differs from the path")
              end
            end
            global ddu_low = 0
            global ddu_accepted = False
            def ddu_begin(edge, low):
              local state = ddu_state()
              if state[15] or (norm(get_actual_joint_speeds()) > 0.01):
                ddu_fail("EGH busy or robot still moving")
              end
              global ddu_low = low
              global ddu_accepted = False
              modbus_set_output_register("MOD_CMD_{{port}}", edge, False)
            end
            thread ddu_echo():
              local ticks = 0
              while (ticks < 125) and (not ddu_accepted):
                local bits = integer_to_binary_list(modbus_get_signal_status("MOD_STATE_{{port}}"))
                if bits[15] and (not bits[12]):
                  global ddu_accepted = True
                end
                ticks = ticks + 1
                sync()
              end
              modbus_set_output_register("MOD_CMD_{{port}}", ddu_low, False)
            end
            def ddu_finish(opened):
              if not ddu_accepted:
                ddu_fail("EGH did not acknowledge the command")
              end
              local ticks = 0
              local stable = 0
              while ticks < 500:
                local state = ddu_state()
                local done = (not state[15]) and state[12]
                if opened:
                  done = done and state[13] and (ddu_position() < 0.2)
                else:
                  done = done and state[14] and (not state[13])
                end
                if done:
                  stable = stable + 1
                  if stable >= 2:
                    return True
                  end
                else:
                  stable = 0
                end
                sleep(0.06)
                ticks = ticks + 8
              end
              ddu_fail("Release or grasp not confirmed")
            end
            sleep(0.15)
            ddu_first = ddu_state()
            if ddu_first[15]:
              ddu_fail("EGH handshake already active")
            end
            modbus_set_output_register("MOD_FORCE_{{port}}", 512, False)
            modbus_set_output_register("MOD_DES_POS_H_{{port}}", 0, False)
            modbus_set_output_register("MOD_DES_POS_L_{{port}}", 0, False)
            sleep(0.1)
            """));
        return Block(string.Join("\n", lines));
    }
}
