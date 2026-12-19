# DDU UR10

Grasshopper plugin for DDU's two UR10 CB3 robots (Ginger, Fred):
- DualSense teleoperation, with the same behaviour as the ROS 2 version;
- live robot and EGH gripper display in Rhino, sim and real;
- output that plugs into the Robots (visose) 2.x workflow;
- a phone camera;
- an Agent Connector: Rhino, Grasshopper and the robot as MCP tools for Claude or Codex (desktop or command line).
  Place it, right-click → Connect Claude Desktop (once), choose Access (DESIGN.md section 14).

For Rhino 8.31 or later on Windows and Mac: [installation](docs/release/INSTALL.md). Yak package `DDU-UR10`, Grasshopper tab "DDU UR10". See the [native Robots workflow](docs/teleop_test.md) for the current ports and startup behavior. Design: [docs/DESIGN.md](docs/DESIGN.md) (teleop, packaging),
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
| `tools/egh_sim` | EGH program tests in URSim CB3 (Docker, this PC only): TURCK/EGH Modbus mock, SCHUNK 1.0.2 daemon mock, scenario runner | teleop |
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

On a Mac (.NET SDK 9 or later), build `src/DDU.UR10.GH` and `src/DDU.UR10.Robots` (against Rhino 8 for Mac) and run the Core
and Vision tests; the whole solution and the smoke test need Windows. What ships for the Mac is also built on Windows.
GitHub builds the Mac packages and tests them on Macs on every pull request (`.github/workflows/macos.yml`, DESIGN.md 8.2).

The plugin lands in `artifacts/plugin/Debug/` (`DDU_UR10.gha` + its DLLs). To load it in Grasshopper during
development, add that folder in Grasshopper: File → Special Folders → Developer Settings → Library folders.

## Rules

- Everything is English: code, comments, UI text, commit messages, documents.
- No NuGet packages and no third-party DLLs. `NuGet.config` has no package sources, so a build never downloads anything.
- No internet access at runtime.
- Numbers that become text use InvariantCulture. Data goes to `%APPDATA%\DDU_UR10\` (roaming user data) or
  `%LOCALAPPDATA%\DDU_UR10\` (logs, keys, machine-specific data), never the package folder or OneDrive. On a Mac both are
  `~/Library/Application Support/DDU_UR10/`.

## SCHUNK EGH 80 in Robots 2.4.6

Use the original **Create Program → Program Simulation**: its mesh output moves the jaws. There is no extra
gripper component, timeline or duplicate target. One DDU arm and one EGH 80 with AUB inserts; the two DDU
tutorial tool meshes (drawn at 20.2 and 60.2 mm) are recognized and never edited. Gap range 0–78 mm.

* **Gap per target** — 78 is open, 0 closes on nothing, a value between grips a part that wide. The first
  gap is the start state and is checked before the first move. A command is sent only when the state changes.
  A part must be released (78) before another grip; closing on nothing and then gripping is refused.
* **Manual (workflow A)** — Create Tool → **EGH Action** (Width: one gap per target) → Tool and Command of
  Robots Create Target (enable both inputs on Create Target) → Create Program → Program Simulation.
  A single gap is one action at that target.
* **Teleop (workflow B)** — EGH Gripper → UR Teleop → **Record Targets** → Create Program. The recorder
  stores what the gripper did (last command, part held, force, result). Recordings made before that are read
  by width: 78 open, 0 closed on nothing, other widths refused.
* **Gripper code** — right-click EGH Action or Record Targets: **Preview** (default: animation and waits only),
  **Direct Modbus** (the program drives the TURCK; nothing to install) or **SCHUNK URCap 1.0.2** (the program
  calls the installed URCap). Gripper targets need Zone 0 and MoveJ/MoveL. Force 50 / 75 / 100 % on EGH Action;
  recordings keep their own force.
* **Timing** — full stroke 0.8 s, scaled by travel; the same wait is in the program. After the wait the program
  waits for the gripper to confirm the expected state (up to 3 s), else it stops the gripper and halts with a
  `DDU EGH:` message.
* **TURCK settings…** — IP and IO-Link port in the cell profile (`%APPDATA%\DDU_UR10\cells`), shared by Teleop
  and Direct Modbus. Regenerate saved programs after a change.
* **Tool, TCP and payload** come from Create Tool; the plugin never changes them, nor the pendant's settings.

Not yet run on Ginger. Compatibility, the driver comparison, the problems fixed, test results and the
checks before the first run: [docs/egh_hardware.md](docs/egh_hardware.md). Example programs:
[docs/egh_examples](docs/egh_examples).

Tests: `dotnet run --project tests/DDU.UR10.GH.Smoke -- --egh-example <tutorial.gh> <recording.gh> <new-example.gh>`
(both workflows, both backends, timing), `--check-definition <file.gh>` (opens a definition with Run off and
Mode Sim, exports its recordings in memory, never saves), and `python tools/egh_sim/run_ursim.py`
(URSim CB3 3.15.8 in Docker with TURCK/EGH and URCap mocks on this PC only; `--generated <folder>` runs
programs written by Grasshopper).

