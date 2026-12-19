# Packaging

Yak distributions of the same name and version (docs/DESIGN.md, section 8):
- `ddu-ur10-<ver>-rh8_<minor>-win.yak`: net8.0, built against the installed Rhino 8; the minor comes from the
  referenced Grasshopper (31 on the build PC today, so the package requires Rhino 8.31 or later).
- `ddu-ur10-<ver>-rh8_<minor>-mac.yak`: the same DLLs for Rhino 8.31+ for Mac, without the Windows relay program
  (`-Platform mac`). Built on Windows; Rhino 9 for Mac installs it too.
- `ddu-ur10-<ver>-rh9_<minor>-win.yak`: net10.0, Rhino 9 on Windows 11; needs the .NET 10 SDK (not built yet).
- Never contains RhinoCommon, Grasshopper or Robots assemblies. Contents are exactly the allowlist in `payload.json`.

| File | Purpose |
|---|---|
| `payload.json` | the only files a package may contain, those only for Windows, host defaults, expected tags |
| `manifest.template.yml` | reviewed manifest; `{{VERSION}}` and `{{MIN_RHINO}}` are filled by the build |
| `icon.png` | 64 × 64 package icon (drawn for this package) |
| `legal/` | `LICENSE.txt` and `THIRD-PARTY-NOTICES.txt` (may say "none"; keep UR's graphical documentation terms in mind) – **to be added by the owner**, release blocker R05 |
| `Build-Package.ps1` | git-archive snapshot → Release build → allowlisted payload → `yak build --platform <win or mac>` → `release-record.json` |
| `Test-Package.ps1` | contents, manifest, hashes, references, privacy scan; `-Smoke` runs the headless Grasshopper suite from the unpacked package |
| `Publish-Package.ps1` | one file to one named server; dry run unless `-Execute`; public server only with a Gate C "GO" file |

Process, gates and commands: `docs/release/RELEASE.md`. Current state: `docs/release/RELEASE_LOG.md`.

The Mac packages are built by `.github/workflows/macos.yml` with these scripts, installed and tested on Macs, and kept as
the artifact `mac-packages` (with `release-record.json` and `test-report.json`). Publish that file, not a later build.
