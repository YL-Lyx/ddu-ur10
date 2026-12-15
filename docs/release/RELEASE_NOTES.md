# DDU-UR10 0.1.0 – release notes (draft, not published)

Grasshopper components for DDU's two UR10 CB3 cells (Ginger, Fred) with a SCHUNK EGH 80 gripper.

**Requirements:** Rhino 8.31 or later on Windows, Robots 2.x (install it from the Package Manager; Grasshopper also offers
it when you open a definition that uses it). One Rhino restart after installing. A Rhino 9 version will follow once Robots
is available for Rhino 9.

**What's in it**
- UR Teleop, EGH Gripper and Record Targets: drive the simulated arm with a DualSense controller, record targets and feed
  them into Robots' own Create Program and Program Simulation.
- EGH Action: gripper open/close actions on Robots targets; the jaws move in Program Simulation only after the arm has
  arrived; export of the gripper commands for the SCHUNK 1.2.1 (Modbus) or 1.0.2 (XML-RPC) controller setups.
- Phone Camera: the phone's picture with the robot pose at capture time.
- Agent Connector: lets Claude or Codex use Rhino, Grasshopper and the robot session with the access you set.

**Fixed in this release**
- The phone camera's secure connection could fail at random on PCs that had used the camera before; the plug-in no
  longer adds certificates to the Windows certificate store.

**Important**
- Verified in simulation and code generation only. Generated robot programs and real robot or gripper operation must be
  checked and commissioned on site before use.
- The plug-in files are not code-signed; managed PCs may need an IT allow rule (see the install guide).
