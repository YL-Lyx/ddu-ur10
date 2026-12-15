# Robots teleoperation in Grasshopper

The new components appear under **DDU UR10 → Teleoperation** and **DDU UR10 → Grippers**.
Existing files keep their original component IDs and wire positions. Place the new components to use the new ports.
The startup change also applies to the legacy UR Teleop component.

## Simulation example

Open artifacts/DDU_Robots_Teleop_Sim.gh in a millimetre Rhino document with Robots 2.4.6 and the DDU library.
The definition starts in Sim with Run off. It contains no Remote connection, custom commands or robot scripts.
The two Create Tool components contain the open and closed meshes from the local DDU tutorial.
Their TCP is 187.5 mm along Z with a 90 degree rotation about Z. The 0.95 kg value follows that file and has not
been verified against the installed hardware. Keep this example inside DDU.

| Output | Connect to |
|---|---|
| Load Robot System → Robot System | EGH Gripper and UR Teleop → Robot, Kinematics and Create Program → Robot System |
| Create Tool → Tool (open and closed) | EGH Gripper → Open Tool and Close Tool |
| EGH Gripper → Tool and Gripper | UR Teleop → Tool and Gripper |
| UR Teleop → Target | Kinematics → Target |
| UR Teleop → Session | Record Targets → Session |
| Record Targets → Targets | Create Program → Targets |
| Create Program → Program | Program Simulation → Program |

The Teleop preview uses native Robots meshes. The external Kinematics and Simulation previews are hidden to
avoid duplicate arms. To inspect the simulation hide Teleop preview and enable Program Simulation preview.
Record distinct poses before simulating. Record Targets accepts optional Speed, Zone and Tool overrides.
The sample sets 50 mm/s for simulation. Clear is in the recorder context menu.
The two tool states switch at half width. Intermediate widths are numeric measurements.
Targets store tool choices and widths. The example generates no physical gripper commands.
A single Create Tool or the original cluster Tool output can also feed UR Teleop directly without an EGH handle.
Reconnect the original tool definitions when reopening saved records.

## Ginger definition

`DDU_UR10_Teleop_Ginger.gh` is the same wiring for the real robot, in six groups:
Robots (Load Robot System `DDU-UR10-Ginger`, two Create Tool), Mode, EGH Gripper, UR Teleop, Record Targets → Create Program,
and Agent Connector (DESIGN.md section 14: the component with its Access list on Read; it finds UR Teleop without a
wire and runs when the file opens; Ctrl+E switches it off).
One Mode list (Sim, Rehearse, Real) feeds both UR Teleop and EGH Gripper. It is saved with Mode Real and Run off,
so opening it connects to nothing. The real gripper stays off until Enable; its tool still goes to UR Teleop, so the
arm can be driven before the gripper is enabled (Cross and Circle then do nothing).
Create Program shows an error until the first pose is recorded.
Regenerate it with `DDU.UR10.GH.Smoke.exe --robots-example <tutorial .gh> <output .gh>`; this also checks it.
To add only the Agent group to a definition you have changed and saved, use
`DDU.UR10.GH.Smoke.exe --add-agent <your .gh> <output .gh>`: every object of the file is kept.

## Run behavior

Real is opt-in. A fresh false-to-true Run requests one halted program after device checks.
PS has no start or unlock action. A saved True, repeated solves and a dropped link do not request another start.
A fault requires a new Run after the issue is resolved. No other program is replaced.
The request expires after five seconds if no usable robot and controller input arrives.
L1 must be released and sticks centered at startup. The independent re-arm interlock still applies.
Controller Test is available with Run off. A hardware EGH requires explicit Enable and confirmation.
Profiles live under %APPDATA%\DDU_UR10\cells. Fred needs its own verified local profile for Rehearse or Real.
Only UR10 without external axes is supported. Teleop assumes an axial TCP with Z in [0,500) mm.
The real and rehearsal TCP length must agree with the profile. The native TCP output uses Robots orientation.
The control panel reports the underlying control frame in robot base coordinates.
Camera history remains in robot base coordinates. Account for a non-default Base before combining camera and world data.

## Verification

Run the Core and Vision tests and the GH smoke project after building the solution.
For the native simulation use the GH smoke project's --robots-example option followed by the path
to 01-ur10-gripper-basics.gh and a separate output .gh path. The generator is specific to the DDU tutorial.
It reads only the two mesh parameters, builds a new document and runs the simulated checks in memory.

## The pad

| Control | Does |
|---|---|
| Left stick | TCP away from / toward the base, and sideways |
| Right stick | TCP up / down, turn about the vertical |
| D-pad | tilt the tool |
| L1 | dead-man (Rehearse and Real); also arms a halted robot program (sticks released) |
| Triangle (held) | drive to the home pose; let go to stop |
| Cross / Circle (with L1) | close / open the gripper |
| R1 / Square | record a pose / delete the last one (Record Targets) |
| Options / Create | speed one step up / down |
| PS | No teleop action |
| Touchpad | status panel on / off |

## Before the first real drive

The robot program has only run against the in-process fake controller. Open questions to check on URSim or with the
arm at slow speed: `rtde_set_watchdog` on CB3 3.15, smooth `speedj` steps, whether the speed slider scales `speedj`,
the stopping distance at `stopj(4.0)`, and whether the TCP set by the program reverts when it ends.
