# Packaging (teleop session)

Planned (docs/DESIGN.md, section 8), not built yet:
- `ddu-ur10-x.y.z-rh8_21-win.yak`: net8.0, Rhino 8.21+.
- `ddu-ur10-x.y.z-rh9_0-win.yak`: net10.0, Rhino 9 (needs the .NET 10 SDK, stage 5).
- Contents: everything in `artifacts/plugin/Release/` (DDU_UR10.gha, DDU.UR10.*.dll), `manifest.yml`, icon,
  `THIRD-PARTY-NOTICES.md`, UR's graphical documentation terms.
- Never contains RhinoCommon, Grasshopper or Robots assemblies.
