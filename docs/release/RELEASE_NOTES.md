# Mac release on 19 December 2026 – DDU-UR10 0.3.0 and DDU-UR10-Vision 0.2.0

These versions are available on Yak for macOS. Windows remains on DDU-UR10 0.2.0 and DDU-UR10-Vision 0.1.0.
In Rhino's PackageManager, install Robots 2.4.6 and DDU-UR10. For camera calibration and vision models,
also install DDU-UR10-Vision (macOS 13.4 or newer). Quit Rhino with Cmd+Q, then reopen it and start Grasshopper.

**New: Rhino 8 for Mac** (8.31 or later, Apple and Intel processors). Every component is there; definitions and component
identities are the same on both systems. Install it as on Windows: [INSTALL.md](INSTALL.md).

On a Mac:
- UR Teleop reads the DualSense over a USB data cable or Bluetooth, without a driver.
- Agent Connector connects Claude Desktop, Codex and Claude Code; the relay uses the .NET inside Rhino.
- DDU-UR10-Vision runs all models on the processor, not on the graphics chip. On GitHub's small virtual Macs one picture
  took about 1 to 2 s for Detect Objects, 8 to 14 s for a text search and 6 to 49 s for a depth picture.

**Pending Windows changes**
- Search by text (OWLv2) now also works on PCs without a usable DirectX 12 graphics card. It failed to open there before.
- The plugin works with DDU-UR10-Vision 0.1.0 as well; only the text search fix needs 0.2.0.

**Important**
- The Mac version was tested on GitHub's Macs without starting Rhino (DESIGN.md 8.2). A whole definition in Rhino, a real
  controller and a real phone on a Mac have not been tried yet.
- Simulation and code generation only are verified. Real robot and gripper operation must be commissioned on site.

---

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
