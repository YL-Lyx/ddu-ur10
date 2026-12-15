# How to release DDU-UR10

Everything an engineer needs to repeat a release without this conversation. Status of the current release:
`RELEASE_LOG.md`. Risks: `RISK_REGISTER.md`. Acceptance rows: `release-planning\RELEASE_ACCEPTANCE.csv` (owner's folder).

## Inputs → outputs

| Input | Where | Output |
|---|---|---|
| Source at one commit (never the working tree) | branch `release` in `C:\dev\ddu-ur10-release` | `artifacts\release\<ver>\rh<N>\<sha10>-<utc>\src` (git archive) |
| Rhino N's RhinoCommon/Grasshopper, Robots 2.x, Rhino N's Yak.exe | installed copies | referenced at build only, never shipped |
| `packaging\payload.json` (allowlist), `manifest.template.yml`, `icon.png`, `packaging\legal\*` | repo | `…\payload\` (exact allowlist) |
| `yak build --platform win` | Rhino N's Yak | `…\out\ddu-ur10-<ver>-rh<N>_<minor>-win.yak`, `manifest.packaged.yml`, `release-record.json` |
| `Test-Package.ps1 -Smoke` | repo | `…\out\test-report.json`, `smoke-unpacked-*.log`, `unpacked-*\` |
| `Publish-Package.ps1` | one file, one server | `…\out\publish-log.jsonl` |

Private evidence (logs of suites, examples built from DDU tutorials and recordings) goes to
`C:\dev\ddu-ur10-release-evidence`, never into the repo or a package.

## Stage commands (PowerShell 7, repository root)

```powershell
# 0. Suites against the build folder (Release)
dotnet build DDU.UR10.sln -c Release
dotnet run --project tests/DDU.UR10.Core.Tests -c Release
dotnet run --project tests/DDU.UR10.Vision.Tests -c Release
dotnet run --project tests/DDU.UR10.GH.Smoke -c Release
dotnet run --project tests/DDU.UR10.GH.Smoke -c Release -- --no-robots
# Workflows from private inputs (copies only; outputs to new paths):
dotnet run --project tests/DDU.UR10.GH.Smoke -c Release -- --robots-example <tutorial-copy.gh> <new-manual-example.gh>
dotnet run --project tests/DDU.UR10.GH.Smoke -c Release -- --egh-example <tutorial-copy.gh> <recording-copy.gh> <new-egh-example.gh>

# 1. Package (one per Rhino major; Rhino 9 needs Rhino 9 + .NET 10 SDK on Windows 11)
pwsh packaging/Build-Package.ps1 -RhinoMajor 8
pwsh packaging/Build-Package.ps1 -RhinoMajor 9

# 2. Validate each file (contents, manifest, hashes, references, privacy, headless load from the unpacked package)
pwsh packaging/Test-Package.ps1 -Package <out\…yak> -Smoke

# 3. Opposite build order (QA04): build 9 then 8 in new staging folders, compare release-record.json payload hashes.

# 4. Test server (Gate B), after `yak login` in a browser with the publishing account
pwsh packaging/Publish-Package.ps1 -File <yak> -ExpectedSha256 <hash> -Source https://test.yak.rhino3d.com            # dry run
pwsh packaging/Publish-Package.ps1 -File <yak> -ExpectedSha256 <hash> -Source https://test.yak.rhino3d.com -AccountConfirmed -Execute

# 5. Public server (Gate C file must say "Decision: GO" and list the hash)
pwsh packaging/Publish-Package.ps1 -File <yak> -ExpectedSha256 <hash> -Source https://yak.rhino3d.com -GateC docs/release/GATE_C_<date>.md -AccountConfirmed -Execute
```

`Build-Package.ps1` refuses to build a releasable package without `packaging/legal/LICENSE.txt` and
`THIRD-PARTY-NOTICES.txt`; `-AllowMissingLegal` makes a private prototype that `Publish-Package.ps1` never sends to the
public server.

## Gates

- **A – local qualification:** reviewed snapshot; rights and publisher metadata approved; reproducible payloads (both build
  orders); dependency outcome (AUTOMATIC / ASSISTED / BLOCKED) accepted by the owner; clean local package install on a
  real Rhino per host; all suites and both workflows; negative cases.
- **B – test server:** name checked on both servers (case-insensitive, prereleases); account confirmed; exact hashes;
  clean-profile install from the test source for each distribution; independent first attempts (TESTER_KIT.md).
- **C – go/no-go:** dated file `GATE_C_<date>.md` naming the pair of hashes and the decision.
- **D – public verification:** new profile, production source only, prerelease off, search → install → restart → both
  workflows; record listing URL, UTC time, version, tag, hash.

## Clean-machine guide

`TESTER_KIT.md`. Use a separate Windows account or PC; never strip the developer's own Rhino settings to fake a clean
profile. Restore any package-source setting you change afterwards.
