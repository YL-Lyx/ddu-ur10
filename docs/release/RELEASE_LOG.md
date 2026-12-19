# DDU-UR10 release log (resumable)

Newest state first. Evidence paths `evidence\…` = `C:\dev\ddu-ur10-release-evidence\…` (private, not distributed).

## 2026-12-19 – Mac published on Yak

The Mac files from the candidate below are live. Windows distributions remain unchanged.
Both staging and production downloads matched the two SHA-256 values in GATE_C_2026-12-19_MAC.md.
Evidence is in the 0.3.0-mac/mac-publish directory. The first production Vision upload returned HTTP 500.
After a version lookup returned 404, a retry succeeded. The release script now checks the exact distribution
in the version API because a CLI search immediately after upload can miss or misidentify an indexed version.

- [Core on Yak](https://yak.rhino3d.com/versions/DDU-UR10/0.3.0)
- [Vision on Yak](https://yak.rhino3d.com/versions/DDU-UR10-Vision/0.2.0)
- [Test server installs](https://github.com/YL-Lyx/ddu-ur10/actions/runs/50504337246)
- [Production installs and tests](https://github.com/YL-Lyx/ddu-ur10/actions/runs/50504921419)

R26 remains open for licensed Rhino, interactive Grasshopper and hardware checks.

## Candidate – 2026-12-19: DDU-UR10 0.3.0 and DDU-UR10-Vision 0.2.0, Rhino 8 for Windows and Mac (from 133c2aa)

Not published, not merged: both need the owner's word. The Mac files are the ones built and tested by
[run 50483572833](https://github.com/YL-Lyx/ddu-ur10/actions/runs/50483572833); all four are kept in `evidence\0.3.0-mac\packages`.

| File | SHA-256 |
|---|---|
| `ddu-ur10-0.3.0-rh8_31-win.yak` | `e116367002e3af3139d02674736d5e172ee493392320e2e68595c802e24951bc` |
| `ddu-ur10-0.3.0-rh8_31-mac.yak` | `c3bd3334179834788e6552b296394b06d019ddef2c4776536d6f6fb75dcf1015` |
| `ddu-ur10-vision-0.2.0-any-win.yak` | `1d88116ca79303ad9cd4b71dd745641d30be5078b9f3101b02069209071f67c9` |
| `ddu-ur10-vision-0.2.0-any-mac.yak` | `18746f7ae56e3772f3cd36a7de5af3721d9ab6a7e2da2c1f4864bb93e13b53fb` |

| Where | Result |
|---|---|
| Windows | Core 138/138; Test-Package 30/30 with smoke 93/93 and 94/94; with the packaged Vision runtime: Vision 53/53 and 29 of 29 model numbers (the two depth models were not run with it) |
| Rhino 8 for Mac, Apple and Intel | installed with Rhino's Yak; every call of the package found; Core 138/138; stand-in DualSense 3/3; Vision 53/53; 35 of 35 model numbers as on Windows |
| Rhino 9 for Mac, Apple | as Rhino 8, without the model numbers |
| Windows, menus and drawing (Apple, Rhino 8 and 9) | 26 components, 4 windows and the preview pictures; Robots 2.4.6 found |
| Not tested | the plugin inside a running Rhino on a Mac (R26), a real controller, a real phone |

To publish: `yak push` the four files one by one, after the test server; then the Mac install check on a real Mac.

## Models published – 2026-12-15 15:45 UTC (owner request, R23 closed)

- GitHub Release `models-v1` on `YL-Lyx/ddu-ur10` (public, not marked latest): https://github.com/YL-Lyx/ddu-ur10/releases/tag/models-v1
- 24 assets (1.49 GB) from `evidence\models-v1-assets`, checked against `catalog.json` before the upload (`evidence\models-v1-upload.log`).
- After the upload: every asset `uploaded`, size and GitHub SHA-256 digest equal the catalog; every URL as the plugin builds it answers 200 with that length, no login.
- Through `ModelDownloads` of the published 0.2.0 `DDU.UR10.Vision.dll` into a scratch store: aliked-n16 (1.1 s), rtmpose-hand-m (11.8 s), owlv2-base (64.6 s), all Installed and verified (`evidence\models-v1-download-check.log`; scratch store deleted).

## Merged into main – 2026-12-15 (owner request)

- `main` = `6e6ff0d`: merge of `release` `fb15f62`. The EGH work that was uncommitted in `main` (identical to `c537c79`) was kept as
  `stash@{0}` ("main uncommitted EGH work …") before the merge; `main` now has its audited version (`e0eb8c8`) and the R25 fix.
- `main` Debug build: Core 130/130, Vision 48/48, smoke 93/93; new-PC profile `--robots-example` 26/26, `--egh-example` 72/72.

## PUBLISHED – 2026-12-15 15:21 UTC: DDU-UR10 0.2.0 (from 5f1e879) and DDU-UR10-Vision 0.1.0, Rhino 8

Owner request (chat): other PCs have no Ginger profile, so EGH Gripper sends no Tool and the components after it fail;
fix it and publish the update under the same version, 0.2.0.

| Step | Result |
|---|---|
| Defect | R25: only the hidden legacy UR Cell wrote `%APPDATA%\DDU_UR10\cells\Ginger.json`; reproduced with an empty cells folder (`evidence\fresh-profile\*-before-fix.log`) |
| Fix | `5f1e879`: shipped Ginger profile written on first use by every component (`CellConfig.Find`); EGH Gripper sends its Tool on a profile error |
| Tests | Core 130/130; Test-Package 30/30; smoke 93/93 and 94/94; from the package, new-PC and normal profile: `--robots-example` 26/26, `--egh-example` 72/72 |
| Gate C | `GATE_C_2026-12-15_0.2.0_5f1e879.md`: GO; supersedes the `6af8e8d` build for DDU-UR10 |
| Test server | the rebuilt 0.2.0 cannot go there: 409, 0.2.0 already exists (the `6af8e8d` build, never public) |
| Public server | `Publish-Package.ps1`: "Successfully published DDU-UR10 (0.2.0)", search-after `DDU-UR10 (0.2.0, 0.1.0)`; `yak push` DDU-UR10-Vision (0.1.0) succeeded |
| Hosted files | `https://files.mcneel.com/yak/packages/DDU-UR10-0.2.0-rh8_31-win.yak` SHA-256 `c95d8eb5af9618fe73974efb057e342542e8ee137642af9cf1ba52f76aa8645d`; `https://files.mcneel.com/yak/packages/DDU-UR10-Vision-0.1.0-any-win.yak` SHA-256 `8bfa94d4bb5fa9b4582d23117ba64c442d4ec576ffd521e2ac3cec898108de15`; both identical to the tested files |
| Still open | R23 model files not hosted (model downloads answer 404); R24 / Gate D clean-profile install; 0.1.0 stays public with the R25 defect (versions are immutable) |
## 0.2.0 – 2026-12-15 (UTC ≈ 14:45): vision merged, both packages on the test server, public push pending

Owner request (chat): "merge and publish 0.2.0".

| Step | Result |
|---|---|
| Merge | `vision` `8a0e415` into `release` as `33bfd6b`; conflicts `DDU.UR10.sln` (both project sets kept), `LICENSE` (release kept) |
| Version | `6af8e8d`: `Directory.Build.props` 0.2.0; manifest text names the vision components and the optional runtime package |
| Tests | Core 129/129; Vision 48/48; package runtime inference + calibration 11/11; Test-Package 30/30; smoke 93/93 and 94/94; examples 23/23 and 72/72; Rhino UI vision smoke from the packages: 15 components, no errors |
| DDU-UR10 0.2.0 | `artifacts\release\0.2.0\rh8\6af8e8de21-20261215T141502Z\out\ddu-ur10-0.2.0-rh8_31-win.yak`, SHA-256 `e89cc250ba5469e11c380ddc225d35774eef73abbe656e6aafc577e604b8b99b` |
| DDU-UR10-Vision 0.1.0 | `artifacts\packages\ddu-ur10-vision-0.1.0-any-win.yak` (41 MB), SHA-256 `8bfa94d4bb5fa9b4582d23117ba64c442d4ec576ffd521e2ac3cec898108de15` |
| Test server | both pushed 14:32 UTC; hosted files downloaded back, SHA-256 identical |
| Gate C | `GATE_C_2026-12-15_0.2.0.md`: GO (Rhino 8) |
| Models | R23: GitHub Release `models-v1` missing (24 × 404); assets staged and verified in `evidence\models-v1-assets` |
| Public server | not pushed yet |

Observation: the first headless Rhino start from the new unpacked folder took 111 s (later starts 6–20 s from the same
folder); recorded, not investigated further.
## PUBLISHED – 2026-12-15 13:37 UTC: DDU-UR10 0.1.0 for Rhino 8 (ASSISTED install)

| Step | Result |
|---|---|
| Firewall | at the owner's request the outbound rule "Rhino 8 Yak" `{1CEB31E2-9FB9-4817-9CC3-2020036441BB}` was disabled (inbound rule and the Rhino.exe rule unchanged); re-enable with `Enable-NetFirewallRule -Name '{1CEB31E2-9FB9-4817-9CC3-2020036441BB}'` |
| Login | owner ran the browser login (`yak login`), Rhino Account of the owner |
| Test server | pushed; listed; hosted file SHA-256 identical (`evidence\publish-test-c8f6d2d.log`) |
| Gate C | `GATE_C_2026-12-15_GO.md`: GO for the Rhino 8 file only |
| Public server | `yak push` "Successfully published DDU-UR10 (0.1.0) to https://yak.rhino3d.com/"; the script's immediate search-after found nothing yet (index lag, reported as failure – no retry was made); 30 s later `yak search` lists `DDU-UR10 (0.1.0)` and `https://yak.rhino3d.com/versions/DDU-UR10` lists `DDU-UR10-0.1.0-rh8_31-win.yak` (`evidence\publish-public-c8f6d2d.log`) |
| Hosted file | `https://files.mcneel.com/yak/packages/DDU-UR10-0.1.0-rh8_31-win.yak`, SHA-256 `a3677d7a702ede7b5f2706503468967ea5b9b4ebe631638304c0865c57017a3b` = tested file |
| Rhino 9 | not published (R01, R02) |
| Gate D | not run: a fresh install from the public source needs a clean PC (TESTER_KIT.md) |

Known tooling issue: `Publish-Package.ps1` checks the listing once, right after the push; the public index can lag.

## Update – 2026-12-15 (UTC ≈ 13:45): release candidate `c8f6d2d`

- Owner decisions: licence AGPL-3.0 (R05 closed); licence/asset questions closed (R04); publish the current version
  once the owner is logged in to the Rhino Account.
- `release` = `9a77247` (licence) + `356d48c` (R21 fix) + `e0eb8c8` (EGH audit, R20) → merge `c8f6d2d`.
- Package `artifacts\release\0.1.0\rh8\c8f6d2d676-20261215T132817Z\out\ddu-ur10-0.1.0-rh8_31-win.yak`,
  SHA-256 `a3677d7a702ede7b5f2706503468967ea5b9b4ebe631638304c0865c57017a3b` (releasable: licence files present).
- Test-Package 30/30; smoke from the unpacked package 93/93 (Robots) and 94/94 (`--no-robots`); `--robots-example`
  23/23; `--egh-example` 72/72; EGH session on `c8f6d2d`: EghPlan 8/8, definitions 7/7 + 11/11, smoke 93/93.
- Publishing blocked on this PC by the Windows Firewall block rule "Rhino 8 Yak" (R13); Rhino 9 still blocked (R01, R02).

## State – 2026-12-15 (UTC ≈ 12:50)

**Public state:** nothing published. Rhino 8: private prototype built and validated locally. Rhino 9: blocked.
**Installation outcome:** ASSISTED at best (Robots separate); not accepted by the owner yet. **Gate C: HOLD**
(`GATE_C_2026-12-15.md`).

### Candidate

| Item | Value |
|---|---|
| Baseline | `main` `4ecce8f` + uncommitted EGH work found in `C:\dev\ddu-ur10` |
| Frozen input | `c537c79` (branch `egh-audit`): byte-identical to that working tree (tracked diff empty, 6 untracked files equal by blob hash) |
| Release branch | `release` in worktree `C:\dev\ddu-ur10-release` (main's working tree untouched) |
| Version / name | 0.1.0 / `DDU-UR10` (free on yak.rhino3d.com and test.yak.rhino3d.com, HTTP 404, 2026-12-15; not reserved) |
| R8 package | `ddu-ur10-0.1.0-rh8_31-win.yak`, built from `f1e9154`, payload reproducible (two builds identical per file; the .yak differs only by zip timestamps) |
| Tools | .NET SDK 9.0.321, Rhino 8.31.26126.13431, Yak 0.15.0, Robots 2.4.6, Windows 10 Home 19045 x64, en-DE |

### Done in this assignment

1. Audit of repo, worktrees, uncommitted work, build, dependency loading, startup, listeners, data folders, assets,
   driver evidence (`E:\EGH Gripper`), licences; official docs rechecked (SUPPORT_MATRIX.md lists sources and dates).
2. Fixes (each with a regression test, all suites repeated):
   - **R07** camera TLS / certificate store (`src/DDU.UR10.Vision/Certificates.cs`), test
     `CertificateTests.ContextLeavesTheWindowsCertificateStoresAlone`.
   - Relay tests bound to Debug (`tests/DDU.UR10.Core.Tests/RelayTests.cs`).
   - Second-copy diagnosis at load (`src/DDU.UR10.GH/InstallCheck.cs`, `DDU_UR10Info.cs`), smoke `install check` cases.
   - Smoke harness: load from a package folder (`DDU_UR10_PLUGIN_DIR`), assembly-location report, honest `--no-robots`.
3. Packaging: `packaging/Build-Package.ps1`, `Test-Package.ps1`, `Publish-Package.ps1`, `payload.json`,
   `manifest.template.yml`, `icon.png`.
4. Docs: this folder.

### Test results on Rhino 8.31 / Windows 10 (this PC)

| Suite | First run on `c537c79` | Latest |
|---|---|---|
| Core | 119/121 – relay tests looked in `Debug` (fixed) | 121/121 |
| Vision | 19/20 – `CertificateTests.NewAddressReissuesAndKeepsTheOldOne` (R07, fixed) | 21/21, three runs |
| GH smoke (Robots) | 87/87 | 92/92 from the unpacked package (harness `R22` fix) |
| GH smoke `--no-robots` | 87/87 (Robots was in fact loadable) | from the unpacked package: 92/93 once (R21, `Ctrl+E (Disable) closes the port`), then 93/93 three times; Robots loaded later only by Grasshopper's own library loader |
| `--robots-example` (tutorial copy) | — | 23/23 from the unpacked package, every DDU assembly from the package |
| `--egh-example` (tutorial + recording copies) | — | 52/52 from the unpacked package; arrival gap 0 → 39 → 78 mm, rewind 0, blended action targets rejected for hardware export |
| Test-Package | — | 28/30: `licence-files` (prototype) and the R21 smoke run |

The package file was not rebuilt for the harness fix: `7eeacb2c…` (from `f1e9154`) was re-tested with the harness of the
commit that follows `564f111`. Logs: `evidence\*.log`, package reports in `artifacts\release\0.1.0\rh8\<stage>\out\`.

Acceptance results: 51 rows appended to the owner's `release-planning\RELEASE_ACCEPTANCE.csv` (original 45 definitions
unchanged; 9 PASS, 5 FAIL, 37 BLOCKED; copy before the change: `evidence\RELEASE_ACCEPTANCE.before-results.csv`).

### Not done / blocked (see RISK_REGISTER.md)

- Rhino 9 build and tests (R01, R02). Real Rhino UI install from a package source, restart, example in the UI: Rhino
  runs as administrator on this PC and the dev profile has a Grasshopper developer folder; needs a clean PC/account.
- Independent testers, Windows 11, ARM, Smart App Control, offline/proxy cases, update/uninstall: TESTER_KIT.md ready.
- Test-server and public push: licence, rights, publisher account undecided; Yak.exe firewalled here (R13).
- Hardware: none (by assignment).

### Next actions (owner decisions first)

1. Decide the licence and add `packaging/legal/LICENSE.txt` + `THIRD-PARTY-NOTICES.txt` (R05); confirm RTDE provenance.
2. Name the publishing Rhino Account, author text and support contact (R06).
3. Accept or reject the ASSISTED installation promise (R03).
4. Clear or replace the example assets: `DDU_Robots.xml/.3dm` and the SCHUNK meshes (R04).
5. Decide on real station addresses in the public binary (R09) and on listeners at definition open (R08, with the
   vision and teleop owners).
6. Merge the EGH audit's result into `release` and repeat every suite (R20).
7. Provide a Windows 11 x64 PC with Rhino 8 (latest SR) and Rhino 9; approve the .NET 10 SDK download (R02).
8. Then: Gate A on both hosts → test server (from a PC where Yak.exe may connect) → testers → Gate C → publish → Gate D.
9. Optional cleanup on this PC (owner OK needed): remove the 101 stale "DDU UR10 Camera Local CA" certificates from the
   CurrentUser and LocalMachine Intermediate CA stores (R07).
