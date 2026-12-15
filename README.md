# DDU UR10

Grasshopper plugin for DDU's two UR10 CB3 robots (Ginger, Fred):
- DualSense teleoperation, with the same behaviour as the ROS 2 version;
- live robot and EGH gripper display in Rhino, sim and real;
- output that plugs into the Robots (visose) 2.x workflow;
- a phone camera;
- an Agent Connector: Rhino, Grasshopper and the robot as MCP tools for Claude or Codex (desktop or command line).
  Place it, right-click → Connect Claude Desktop (once), choose Access (DESIGN.md section 14).

Yak package `DDU-UR10`, Grasshopper tab "DDU UR10". See the [native Robots workflow](docs/teleop_test.md) for the current ports and startup behavior. Design: [docs/DESIGN.md](docs/DESIGN.md) (teleop, packaging),
[docs/vision/](docs/vision/) (camera). Trying the teleop components in Rhino: [docs/teleop_test.md](docs/teleop_test.md).

## Layout

| Path | What | Owner |
|---|---|---|
| `src/DDU.UR10.Core` | Rhino-free core: pad, teleop, limits, servo, RTDE, Modbus, kinematics, joint history, `MonoClock` | teleop |
| `src/DDU.UR10.Vision` | Rhino-free camera hub | vision |
| `src/DDU.UR10.Robots` | Robots 2.x adapter, loaded only when Robots 2.x is present | teleop |
| `src/DDU.UR10.GH` | the plugin, `DDU_UR10.gha`; `Components/Teleop/`, `Components/Vision/`, `Components/Agent/` | teleop; `Components/Vision/` vision |
| `tests/DDU.UR10.TestKit` | tiny test runner (no NuGet packages) | teleop |
| `tests/DDU.UR10.Core.Tests`, `tests/DDU.UR10.Vision.Tests` | tests | teleop, vision |
| `tests/DDU.UR10.GH.Smoke` | headless Rhino check of the teleop components (Rhino.Inside, simulation only) | teleop |
| `tools/DDU.UR10.AgentRelay` | stdio relay that Claude Desktop, Codex and Claude Code start for the Agent Connector; built into the plugin folder | teleop |
| `tools/DDU.UR10.Probe` | diagnostics: `rtde <robot-ip>`, `dashboard <robot-ip>` (queries only), `registers <robot-ip>` (input SETUP only, no START), `script` (prints the teleop URScript, offline), `egh <turck-ip>`, `pad`, `teleop-link <robot-ip>` (read-only state and preflight); never moves the arm or the gripper, never sends a program | teleop |
| `docs/` | design documents; `docs/vision/` | teleop; vision |
| `packaging/` | Yak manifest and build scripts | teleop |

Branches: `main` (merges only, in `C:\dev\ddu-ur10`), `teleop` (worktree `C:\dev\ddu-ur10-teleop`), `vision` (worktree
`C:\dev\ddu-ur10-vision`). Neither side edits the other's files.

## Build and test

Requires the .NET SDK 8 or later (net8.0 targeting pack) and Rhino 8.21+ installed in the default location; Robots 2.x
(Package Manager) for the adapter. Override `RhinoSystemDir`, `GrasshopperDir` or `RobotsDir` if installed elsewhere.

```
dotnet build DDU.UR10.sln
dotnet run --project tests/DDU.UR10.Core.Tests
dotnet run --project tests/DDU.UR10.Vision.Tests
dotnet run --project tests/DDU.UR10.GH.Smoke
```

The plugin lands in `artifacts/plugin/Debug/` (`DDU_UR10.gha` + its DLLs). To load it in Grasshopper during
development, add that folder in Grasshopper: File → Special Folders → Developer Settings → Library folders.

## Rules

- Everything is English: code, comments, UI text, commit messages, documents.
- No NuGet packages and no third-party DLLs. `NuGet.config` has no package sources, so a build never downloads anything.
- No internet access at runtime.
- Numbers that become text use InvariantCulture. Data goes to `%APPDATA%\DDU_UR10\` (roaming user data) or
  `%LOCALAPPDATA%\DDU_UR10\` (logs, keys, machine-specific data), never the package folder or OneDrive.

## SCHUNK EGH 80 in Robots 2.4.6

Use the original **Create Program → Program Simulation**. The M output includes the moving jaws.
No extra preview component or duplicate pose is needed. This integration is for one DDU arm and one
EGH 80 with AUB inserts. It recognizes the two DDU tutorial exports in flange coordinates (mm).
It moves the inserts, finger carriers and carriages rigidly, measuring the gap at the inner faces.
The drawings named Close and Open have gaps of 20.2 and 60.2 mm. The installed AUB gap range
is 0–78 mm (see docs/reference/teleop_spec.md, gripper section). The input meshes are never edited.

* **Manual programming** — Connect either tutorial Create Tool to **EGH Action** under Grippers.
  Give Width one list per path with one gap per target in mm. Connect Tool and Command to the
  matching inputs on Robots Create Target. Enable these inputs via its context menu. Keep the
  target and width lists aligned, including repeated widths. The first entry sets the initial gap.
  A list such as 0, 78, 78, 0 opens after the second move target and closes at the last target.
  For a single action supply one width and use the same starting Tool throughout the path.
  A single width requests a timed action. For an entire path use a single list, not grafted values.
* **Teleop** — Connect the original EGH Gripper and UR Teleop session to Record Targets as usual.
  The recorder takes initial state and changes from Widths. An explicit Tool override with either
  supported mesh can also rebuild saved records without running the teleop session.
* **Timing** — A width change adds a post-motion Robots Wait. Full travel defaults to 0.8 seconds.
  Lists scale time by absolute travel divided by 78. A single action uses the supplied Seconds.
  The dynamic mesh is for visualization only. Robots collision tests still use static collision geometry.
* **Export** — Right-click EGH Action or Record Targets. Preview only is the default for new
  components and pre-export definitions. Explicit selections are saved in the GH file. Keep Remote
  disconnected during editing. Do not mix the tutorial initialization or Grippers_Cmd with export.
  Use Zone 0, MoveJ or MoveL on action targets. This plugin generates code only.
* **Export SCHUNK 1.2.1 · Modbus** — Based on the supplied EGH.script and EGHcmd.script for
  PolyScope 3.15.8. The controller talks directly to a TURCK FEN20-4IOL using direct mapping.
  No PC relay or 1.0.2 daemon is used. Grip force defaults to 50% (word 512), unlike the vendor
  sample's 100%. The live controller force input only affects Teleop. The EGH must already be
  powered, referenced and ready. Do not run competing writers, including the PC's TURCK driver.
* **TURCK settings…** — Edit the local station profile once from EGH Gripper, EGH Action or
  Record Targets. The IP and IO-Link port (1–4) apply to Teleop and the next Modbus export.
  Manual export defaults to Ginger. Profile and Robot System must match. Recompute other open
  definitions and regenerate previously saved programs. Pendant installation settings are separate.
* **Export EGH 1.0.2 · XML-RPC** — The legacy route requires the tutorial's compatible SCHUNK
  service on the controller (localhost port 40408). Its gateway is configured on the pendant.
  No automatic fallback. 1.0.1 lacks the same isCmdActive method. Neither route resets global
  robot I/O, TCP, gravity or payload. Robots owns the Tool. Verify the actual installation TCP
  before commissioning (sample 200.12 mm vs. GH 187.5 mm).
* **Semantics** — The first list width is checked before motion and must already match the physical
  open (78) or closed (0) state. Later transitions to 0 request a grip, 78 requests release.
  The tutorial grip parameters are used, not the live controller force setting. Gripping an empty
  space halts on unconfirmed grasp. A new measured grasp with a positive held width retains grip
  semantics. Unmarked intermediate widths remain preview-only. A single manual action belongs
  on a subsequent target, never the first pose. Do not repeat a single command across a list.
* **Timing** — Native movement completes before the command. The simulation wait is the minimum
  dwell, followed by feedback checks. Delayed completion can lengthen the real cycle. Animation
  does not measure actual contact or controller latency. Verify the generated program on the
  configured controller before production use.
* **Regression** — Build the solution, then run
  `dotnet run --project tests/DDU.UR10.GH.Smoke -- --egh-example <tutorial.gh> <recording.gh> <new-example.gh>`
  with the DDU basics tutorial and a Ginger recording with at least three poses and a final gap change.
  The example includes joint data from the recording. Only passive mesh and recording data are read.
