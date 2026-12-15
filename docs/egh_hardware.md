# SCHUNK EGH 80 programs on Ginger: hardware notes

What the plugin writes into a Robots program for the EGH, what was tested and how,
and what still needs the real cell. Ginger: UR10 CB3, PolyScope 3.15.8. The EGH 80 has AUB inserts and is
connected through a TURCK FEN20-4IOL, IO-Link port 1.

**Status: no generated EGH program has run on Ginger.** Every export has run in URSim CB3 3.15.8
against a mock of the TURCK/EGH or of the SCHUNK 1.0.2 daemon. The checks in
[Before the first run on Ginger](#before-the-first-run-on-ginger) come first.

## 1. One model for both workflows

EGH Action (manual) and Record Targets (teleop) both describe the gripper as one state per target:

| Gap (mm) | State | Program checks after the action |
|---|---|---|
| 78 (≥ 77.5) | Open | Success, end stop, gap ≥ 76 |
| 0 (≤ 0.5) | Closed on nothing | Blocked, gap ≤ 1 (a close on nothing reads about −2 mm on Ginger) |
| between | Holding a part that wide | Success, blocked, not at the end stop, gap within 3 mm of the part |

- The first state is the start state. The program checks it before the first move and halts if the gripper
  differs. The first target never has an action.
- A gripper command is sent only when the state changes. Repeated gaps send nothing.
- Open → Holding grips, Holding → Open releases, Open ↔ Closed closes or opens. Holding → Holding of another
  width, and Closed → Holding, are refused: the jaws must open first.
- Recordings store what the gripper did, not only its width. They store the last command, whether a part
  was held, the force, the gripper and the result. A recording made before this was stored is read
  by its width: 78 is Open and 0 is closed on nothing. Any other width is refused, because it is not
  clear what happened at that pose.
- Every gripper target needs Zone 0 and MoveJ or MoveL. The program waits until the arm is still before the
  command (`is_steady()`, up to 2 s).

Both workflows go through the same code, so preview, simulation timing and hardware code cannot drift apart:
`EghPlan` (states), `EghPathBuilder` (tool and commands per target), `EghScript` (URScript) and the Robots
adapter `EghPath`.

### Timing

| | Value | Source |
|---|---|---|
| Full stroke in the simulation | 0.8 s, scaled by travel / 78 | SCHUNK: 0.8 s to close, 0.8 s to open |
| Native wait in the program | the same time (`EghWait…`) | keeps Program Simulation and the real cycle aligned |
| Settle before reading flags | 0.15 s | |
| Echo of the execute bit | 1 s | |
| Confirmation | up to 3 s, two equal reads | then Stop and halt |
| Stale-flag window | 0.6 s | flags from before the command are not taken as a result |

The program never finishes an action on the wait alone: it ends only when the gripper confirms the expected state.

## 2. Backends

Right-click EGH Action or Record Targets → **Gripper code**:

| | Preview (default) | Direct Modbus | SCHUNK URCap 1.0.2 |
|---|---|---|---|
| What runs | nothing: animation and waits only | the program writes the TURCK registers through CB3 Modbus signals | the program calls the SCHUNK 1.0.2 daemon by XML-RPC |
| Needs on the controller | nothing | nothing (CB3 3.15 built-ins) | URCap 1.0.2 installed, gateway set on the pendant |
| TURCK address and port | not used | from the cell profile (TURCK settings…) | from the pendant installation |
| Force | not used | 50, 75 or 100 % (codes 2, 1, 0) | same |
| Must not run at the same time | n/a | PC driver (EGH Gripper Real), URCap 1.0.2 daemon, URCap 1.2.1 | PC driver, Direct Modbus |
| Tested | GH smoke | URSim + TURCK/EGH mock, 20 scenarios | URSim + daemon mock, 5 scenarios |
| Status on Ginger | n/a | HARDWARE REQUIRED | HARDWARE REQUIRED |

Example programs, written by Grasshopper + Robots from `DDU_UR10_EGH_Manual.gh`:
[Direct Modbus](egh_examples/manual_direct_modbus.script),
[URCap 1.0.2](egh_examples/manual_urcap_102.script).

### Driver comparison

| | PC driver (`EghDriver`, EGH Gripper in Teleop) | Direct Modbus export | URCap 1.0.2 export | SCHUNK URCap 1.2.1 (not generated) |
|---|---|---|---|---|
| Who writes the TURCK | the PC, Modbus TCP | the robot controller, during the program only | the 1.0.2 daemon, always | the URCap's own `MOD_*` signals, in every program |
| Write rate | every 0.12 s | 50 Hz | every 50 ms, from boot | 20 Hz |
| Handshake | force/target → command → execute → echo → result | same order as the vendor script | daemon (`cmdGrip`, `cmdRelease`) | vendor script |
| Waits for the result | yes | yes, and checks the expected state | yes (`isCmdActive`), then checks the state | popup only |
| On program stop | n/a | deletes its signals (normal end and every halt) | nothing | observer deletes `MOD_*` signals |
| Tested on Ginger | yes (earlier sessions, teleop) | no | no | no |

Register layout (TURCK direct mapping, port n): process data in at 0x0001 + 0x10·(n−1), process data out at
0x0801 + 0x10·(n−1). The IO-Link validity bit (DVS) of port n is bit 8 + n − 1 of input register 0.
The command is the high byte of output word 0, and the execute bit is 0x8000. The force code is the high byte of word 1.
Words 2–3 hold the target as a float. The Direct Modbus program uses the same words and byte order
as the PC driver, which was tested on Ginger.

## 3. Problems found and changes

Bug: wrong in Codex's version, shown by a test or by reading the code. Hardening: a case it did not handle.

| # | Kind | Severity | Where | Problem | Change | Test |
|---|---|---|---|---|---|---|
| 1 | Bug | Critical | Modbus export | DVS read from the next port's bit: the program halted on a good link | bit 7 + port of the bit list | URSim: Codex's program halts, the fixed one runs; port-mapping unit test |
| 2 | Bug | Critical | Modbus export | joint-speed check right after `movej` halted every action ("still moving") | `is_steady()` wait, up to 2 s | URSim, all Modbus scenarios |
| 3 | Bug | High | Modbus export | signal names `MOD_CMD_n` … are the ones URCap 1.2.1 adds in every program | own `DDU_EGH_…_port` names (≤ 20 characters) | unit test |
| 4 | Bug | High | Modbus export | added signals kept writing after the program ended | `ddu_egh_end()` deletes them at the end and before every halt | URSim: repeat run, every halt scenario |
| 5 | Bug | High | both exports | gap 0 always meant "grip": the manual example (0, 78, 78, 78, 0) closes on nothing and would halt as "grasp not confirmed" | three states (open, closed on nothing, holding) with their own checks | unit + URSim: close on nothing, wrong part width, no part, unexpected part |
| 6 | Bug | Medium | both exports | negative jaw positions (close on nothing reads about −2 mm) were rejected as invalid | accepted from −5 to 45 mm per jaw | URSim: close on nothing |
| 7 | Bug | Medium | both exports | grip force differed: URCap export 100 % (tutorial), Modbus 50 % | one force setting for both, 50 / 75 / 100 %, saved | GH smoke |
| 8 | Bug | Medium | Record Targets | recordings stored only the width: a grip on a part and a close on nothing looked alike | the recorder stores last command, held, force, gripper, result | GH smoke round-trip |
| 9 | Hardening | Medium | Modbus export | a leftover execute bit from a stopped program | recover with Stop (no execute), wait for the echo to clear | URSim: leftover execute bit |
| 10 | Hardening | Medium | Modbus export | flags from before the command read as the result | settle time, change check, stale window | URSim: stale flags 0.5 s, echo 400 ms |
| 11 | Hardening | Medium | both exports | a gripper that never confirms | Stop, then halt with a message after 3 s | URSim: too slow to finish, echo too slow |
| 12 | Hardening | Low | settings | TURCK IP could be loopback, multicast or the robot's own IP; a backup per save | validated; one backup | GH smoke |
| 13 | Hardening | Medium | Modbus export | a halt during the handshake left the execute bit set; Ginger's TURCK keeps outputs, so it stayed | before deleting its signals the program writes Stop without execute | URSim: every scenario checks the last control word |

Not bugs, verified: Codex's handshake order matches the SCHUNK vendor script. Grasshopper GUIDs, saved keys
(`ExportEgh`, `DirectEgh`, `EghStation`) and the recordings in the existing definitions still load.

## 4. Known limits

- **A Stop pressed on the pendant during an action** leaves the Modbus signals writing their last words.
  The PC driver then sees another master. The next DDU program deletes and re-adds the signals at its start.
  A restart of PolyScope also clears them.
- **A second writer** is detected only while a command waits for its echo. A writer that starts later is
  not detected; it shows up as a wrong or unconfirmed state, and the program halts.
- **TURCK output watchdog**: Ginger's was read on 2026-12-14 as 0 ms (outputs are kept) with connection mode 0
  (any client may write). So nothing falls back to FastStop when a writer stops: the last words stay. After a
  normal end and after every halt, the program leaves the command without the execute bit, which does nothing.
  With the TURCK default (500 ms) the outputs would drop to 0 = FastStop after every program, as with the vendor
  URCaps; read the value again if the TURCK is replaced or reset.
- **Robots sets the tool**: the program starts with `set_tcp` and `set_payload` from the Grasshopper Create Tool.
  The DDU tutorial tool has TCP z 187.5 mm, rz 180°, 0.95 kg, CoG z 187.5 mm. The pendant installation (and
  `ur_cell/config/robot_profile.yaml`) has rz 0, 1.35 kg, CoG z 70 mm. The SCHUNK sample used TCP z 200.12 mm.
  The plugin does not change any of them; the person who knows the cell chooses the Create Tool values.
- The animation shows the commanded width. It does not model contact force, slip or controller latency.
- 25 % force is not offered (same as the PC driver).

## 5. How it was tested

| Test | Result |
|---|---|
| Core unit tests (`tests/DDU.UR10.Core.Tests`) | 129/129 |
| GH smoke, headless Rhino 8.31 + Robots 2.4.6 | 87/87 |
| GH EGH example (`--egh-example`, workflows A and B, both backends, timing, persistence) | 70/70 |
| Existing definitions (`--check-definition`, offline profile) | Manual 5/5, Teleop 9/9 |
| URSim CB3 3.15.8, Modbus scenarios (`tools/egh_sim/run_ursim.py`), incl. "no execute bit left" | 20/20 |
| URSim, URCap 1.0.2 scenarios (daemon mock in the container) | 5/5 |
| URSim, programs written by Grasshopper (manual, recording, Teleop recordings, both backends) | 6/6 |

URSim runs on this PC only (127.0.0.1); the mocks listen on the PC's loopback. No test opens a connection
to Ginger (192.168.1.101) or the TURCK (192.168.1.252).

Modbus scenarios: grip part, plus variants where the gripper starts at the rising edge, flags are stale for 0.5 s,
and the echo comes after 400 ms; close on nothing, plus the rising-edge model; start closed; no start check;
leftover execute bit; repeat run; no part to grip; unexpected part; wrong part width; start state differs;
no IO-Link data; not referenced; gripper error; echo too slow; too slow to finish; another writer.
Every failure scenario ends in a controlled halt with a `DDU EGH:` message, and no scenario sends FastStop.

## Before the first run on Ginger

All HARDWARE REQUIRED. Read-only checks first; nothing here changes the pendant.

1. **URCaps on Ginger's pendant**: which SCHUNK URCap is installed (none, 1.0.2 or 1.2.1)? With 1.0.2 connected
   or 1.2.1 installed, do not use Direct Modbus: they write the same TURCK outputs.
2. **TURCK**: confirm the watchdog (0x1120, 0 on 2026-12-14) and connection mode (0x1130, 0) still read the same,
   with `DDU.UR10.Probe egh <turck-ip>` (reads only). Port 1 mapping must be the one the PC driver uses.
3. **After a program**: the EGH Gripper (Real) should take over without reporting another master.
4. **TCP and payload**: measure the TCP (187.5 vs 200.12 mm) and weigh the gripper (0.95 vs 1.35 kg), then
   choose the Create Tool values. Robots writes them into every program.
5. **First run**: the PC driver off (EGH Gripper Off), arm clear, 0.05 m/s, a two-target program (open → close
   on nothing) in Direct Modbus, then the same with a part. Watch the pendant log for `DDU EGH:` lines.
6. **Stop test**: press Stop on the pendant during an action, then start the PC driver: it should report
   another master until the next DDU program or a PolyScope restart.
7. **URCap 1.0.2** only if it is installed and its gateway is set: the same two programs with the URCap backend.
