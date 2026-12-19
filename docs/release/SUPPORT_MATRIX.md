# DDU-UR10 0.1.0 support matrix

Sources checked on 2026-12-15 (dates as shown on each page):
Rhino 8 requirements https://www.rhino3d.com/8/system-requirements/ (Windows 11 and 10; not ARM; not VMs/Remote Desktop) ·
Rhino 9 requirements https://www.rhino3d.com/en/9/system-requirements/ (Windows 11 only; x64 or ARM) and
https://www.rhino3d.com/9/ (Rhino 9 "Available now"; also runs on ARM, Parallels, VMware, Remote Desktop) ·
McNeel .NET guide https://developer.rhino3d.com/en/guides/rhinocommon/moving-to-dotnet-core/ (updated 2026-07-07: Rhino 8.20+
defaults to .NET 8; Rhino 9 defaults to .NET 10) · Microsoft .NET policy https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core
(updated 2026-12-08: .NET 8 end of support 2026-11-10; .NET 10 to 2028-11-14) · Windows 10 Home/Pro lifecycle
https://learn.microsoft.com/en-us/lifecycle/products/windows-10-home-and-pro (end of support 2025-10-14) ·
Yak docs https://developer.rhino3d.com/en/guides/yak/ (manifest, anatomy, restore, push: updated 2026-09-04; CLI reference 2026-12-10).

Three different things are kept apart: **vendor support** (McNeel/Microsoft say the host works), **servicing** (the host
still gets security fixes), **tested** (this release ran there, with evidence).

| Lane | Vendor support | Servicing | Package | Tested for 0.1.0 | Status |
|---|---|---|---|---|---|
| Rhino 8.31+ · Windows 11 x64 | yes | yes | `ddu-ur10-0.1.0-rh8_31-win.yak` | no host available | **BLOCKED** (needs a Windows 11 PC) |
| Rhino 8.31 · Windows 10 x64 (Home 19045) | yes (Rhino 8) | **no** (Windows 10 ended 2025-10-14; ESU unknown) | same | console suites + headless Rhino.Inside from the unpacked package; no Rhino UI session, no package install | **PARTIAL** – observed only, not a supported claim |
| Rhino 8.21–8.30 | Robots needs 8.21+ | yes | not offered (tag minimum 8.31) | — | **EXCLUDED** (R10) |
| Rhino 8 in .NET Framework mode | Rhino allows it | — | cannot load net8.0 | — | **EXCLUDED** with troubleshooting text (R15) |
| Rhino 8 on .NET 10 (`/netcore-10` or later SRs) | McNeel | yes | same file | not tested | **NOT RUN** |
| Rhino 9 · Windows 11 x64 | yes | yes | `…-rh9_0-win.yak` planned (net10.0) | no Rhino 9, no .NET 10 SDK; Robots has no Rhino 9 package | **BLOCKED** (R01, R02) |
| Rhino 9 · Windows 10 | **no** (excluded by McNeel) | no | none | — | **EXCLUDED**: never promised |
| Windows on ARM | Rhino 9 only | — | managed files AnyCPU; relay apphost x64 (emulated) | — | **NOT QUALIFIED** (separate lane) |
| Rhino 8.31+ for Mac · Apple and Intel | yes | yes | `ddu-ur10-0.3.0-rh8_31-mac.yak`, `ddu-ur10-vision-0.2.0-any-mac.yak` (built, not published) | installed with Rhino's Yak and tested without starting Rhino on GitHub's Macs, with its windows, menus and drawing (DESIGN 8.2); no definition solved in Rhino on a Mac | **PARTIAL** – needs a person at a Mac (TESTER_KIT, section Mac) |
| Rhino 9 for Mac · Apple | yes | yes | the same files; Rhino 9's Yak installs them | as above, without the vision models | **PARTIAL** – as above; Robots has no Rhino 9 package of its own |
| Rhino 7, Grasshopper 2, Rhino.Inside, remote/VM sessions | — | — | none | — | **OUT OF SCOPE** |

Robots: 2.4.6 tested (only Rhino 8 distribution exists). Robots 1.x: refused with a message. Missing Robots: plain
Grasshopper data with a message (headless only, R03).

Locale: the dev PC runs `en-DE` with a decimal comma; all generated numbers use InvariantCulture (unit tests and URScript
check); a full comma-locale Rhino session is still to be run (QA21).
