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
