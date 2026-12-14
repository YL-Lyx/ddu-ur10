# Testing the teleop components in Rhino

How to try the Grasshopper teleop workflow, from simulation to the real robot. Each step only needs the one before it.

## The components (tab "DDU UR10", group "Teleop")

| Component | Inputs | Outputs |
|---|---|---|
| **UR Cell** | Name (default `Ginger`, or a path) | Cell, Info, Objects, Keep-out, Home |
| **EGH Gripper** | Mode, Cell, TURCK IP, Enable (Button), Force 50/75/100, Housing / Left jaw / Right jaw meshes | Gripper, Width, Status, Tool, Open, Close |
| **UR Teleop** | Robot (optional), Cell, Obstacles, Gripper, Mode (`Sim` / `Rehearse` / `Real`), Run (Toggle) | Joints, TCP, Target, Status, Session |
| **Teleop Recorder** | Session, Record / Undo / Clear (Buttons), Type (`Joint` / `Cartesian`), Speed, Zone, Tool | Joints, Planes, Gripper, Targets, Info |

Cell files live in `%APPDATA%\DDU_UR10\cells` (right-click UR Cell: open the folder, edit the file, restore the Ginger
example). The arm, gripper and cell are drawn by UR Teleop itself; the Robots input is not needed.

Right-click UR Teleop for: Status panel (also the touchpad on the pad), Controller test, Output refresh, Show the cell,
Send the robot program (replacing a running one), Open the cells folder.

## The pad

| Control | Does |
|---|---|
| Left stick | TCP away from / toward the base, and sideways |
| Right stick | TCP up / down, turn about the vertical |
| D-pad | tilt the tool |
| L1 | dead-man (Rehearse and Real); also arms a halted robot program (sticks released) |
| Triangle (held) | drive to the home pose; let go to stop |
| Cross / Circle (with L1) | close / open the gripper |
| R1 / Square | record a pose / delete the last one (Teleop Recorder) |
| Options / Create | speed one step up / down |
| PS | unlock after a stop; in Real mode, send the robot program |
| Touchpad | status panel on / off |

## 1. Simulation

1. Put down UR Cell, EGH Gripper (Mode `Sim`), UR Teleop, a Toggle on Run, and a Panel on Status.
2. Wire Cell → Gripper.Cell and Teleop.Cell, Gripper → Teleop.Gripper.
3. Connect the DualSense (USB or Bluetooth; close Steam). Right-click UR Teleop → Controller test shows the sticks.
4. Run = true. The arm appears at Ginger's home pose. Release the sticks once (arming), then drive.
   Cross / Circle with L1 close and open the simulated gripper.
5. Add Teleop Recorder: Session → Session. Press R1 (or the Record button) at a few poses; Square deletes the last one.
   With Robots installed, Targets plug into Robots' Create Program; Type `Cartesian` gives linear plane targets.
   The poses are saved in the .gh file.

## 2. Rehearse (simulation with the real rules)

Mode `Rehearse`: hold L1 to move, the start speed is the real one (50 mm/s) and the cell's safety limits apply.
Drive into the wall or the column and watch the arm stop and the Status name the limit.

## 3. Real robot, read-only first

1. Pendant: robot ON, brakes released, RUNNING; no program running. Keep the e-stop in reach.
2. Mode `Real`, Run = true. The first time, a window asks whether the cell's limits describe the real cell: Yes saves
   that in the cell file (asked once).
3. The arm in Rhino now follows the real robot. Status: "the robot program is not running: press PS". Nothing moves.

## 4. Real robot, driving (only with the user at the pendant)

1. Press PS: the teleop program is sent and starts halted. The arm still does not move.
2. Release the sticks, then press L1: armed. Hold L1 and push a stick gently: 50 mm/s.
3. Let go of L1: the arm stops. A protective stop locks the controls: reset it on the pendant, then press PS.
4. Run = false (or closing the file) stops the program; the arm stays where it is.

Real gripper: EGH Gripper Mode `Real` (TURCK from the cell). Press Enable: it asks whether the jaws are empty, then
acknowledges and references the gripper (the jaws open to the end stop).

## Before the first real drive

The robot program has only run against the in-process fake controller. Open questions to check on URSim or with the
arm at slow speed: `rtde_set_watchdog` on CB3 3.15, smooth `speedj` steps, whether the speed slider scales `speedj`,
the stopping distance at `stopj(4.0)`, and whether the TCP set by the program reverts when it ends.

## Automated checks

- `dotnet run --project tests/DDU.UR10.Core.Tests`: core, gripper driver, robot link, and a real-mode session against
  the fake controller.
- `tests/DDU.UR10.GH.Smoke`: starts Rhino headless, builds UR Cell → EGH Gripper → UR Teleop → Teleop Recorder in
  simulation and checks the outputs (also saving and reading the recorded poses).
- `DDU.UR10.Probe teleop-link <robot-ip>`: what real mode sees before PS (state and the read-only preflight).
