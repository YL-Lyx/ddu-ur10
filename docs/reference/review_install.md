# DDU UR10: what can go wrong when other people install and run it (Rhino 8 + Rhino 9, Yak)

Review date: 14 Dec 2026. Read-only web research: McNeel developer docs, discourse.mcneel.com, yak.rhino3d.com, NuGet, GitHub (visose/Robots), Microsoft Learn.

**Verification tags used below**

- **[V]** stated in the cited source (I read it).
- **[I]** my inference from the cited sources (the logic is sound, but no source states it directly and I did not test it).
- **[U]** not verified. Treat it as a hypothesis.

Forum posts are user reports unless a McNeel staff member wrote them. Staff names are given where known.

---

## 0. The short version: what breaks the plan as written

1. **Robots version mismatch (critical).** You compile against Robots 1.9.0 (net48), but the Package Manager now gives almost every Rhino 8 user Robots 2.x (net8.0 only, with breaking API changes), and it auto-updates existing 1.9.0 installs. Rhino 9 has **no installable Robots at all**. Details are in §1.6, §2.6 and the matrix in §1.7.
2. **Package name "DDU UR10" is invalid.** Spaces are not allowed. Use `DDU-UR10` or `ddu-ur10`. The name is currently free (§3.1).
3. **Distribution tags decide who can install what.** `rh8_*` packages are not offered in Rhino 9 and `rh9_*` packages are not offered in Rhino 8. A wrong `any-any` tag leaks the package to everyone. YAK-368 (missing `rh9` tag) was fixed only in the Rhino 9 beta (§2.5, §3.3).
4. **Grasshopper loads same-named DLLs by "highest AssemblyVersion wins", and DLLs from all plug-ins share one context.** Your own helper DLLs need unique names and an AssemblyVersion that goes up with every release (§4).
5. **Threading.** An unhandled exception on the 125 Hz thread terminates Rhino. You also need cleanup on document close and Rhino close, and UI-thread marshalling for ExpireSolution, Eto and redraw (§8).
6. **Locked-down PCs.** Smart App Control and App Control (WDAC) can block unsigned DLLs. On .NET Framework, Mark-of-the-Web blocks manual installs. Non-admin users cannot open firewall ports (§5, §9.6).

---

## 1. Rhino 8 runtimes

### 1.1 Which .NET each Rhino 8 SR uses by default
- **Finding [V]:** "Rhino 8.19 or older uses .NET Core 7 by default." 8.20 to 8.35 use .NET Core 8. "Rhino 8.36 and later uses .NET Core 10 by default, as .NET 8 has reached end of life." "Rhino 8 supports .NET 7, 8, and 10 (Rhino 8.36 or later). It does not support running on the .NET 9 Runtime." Starting with 8.12, users can select a non-default runtime, but they must install that .NET Desktop Runtime themselves.
  - Sources: https://www.rhino3d.com/docs/guides/netcore and https://developer.rhino3d.com/guides/rhinocommon/moving-to-dotnet-core/ (Rhino 8.20 installs and defaults to .NET 8.0.14+).
- **Finding [V]:** RH-96415 "Updated Rhino 8 to run on .NET 10". Wim Dekeyser (29 Oct 2026): Rhino 8.36 and Rhino 9 use .NET 10 by default. https://discourse.mcneel.com/t/net-8-eol-and-rhino-8/221665
- **Finding [V]:** 8.36 shipped around 20 Oct 2026 (build 8.36.26293.11001). https://discourse.mcneel.com/t/rhino-8-36-is-loading-wrong-plugin-version/224029 and https://www.nuget.org/packages/RhinoCommon. The latest Rhino 8 on NuGet is 8.38.26343.13001 (9 Dec 2026), with 8.39 RC.
- **Finding [V]:** The 8.36 release candidate broke IronPython on .NET 10 (RH-99401, fixed in SR36). The workaround was switching back to .NET 8. https://discourse.mcneel.com/t/8-36-26279-07001-broken-python-and-plugins/223378
- **Impact:** Your Rhino 8 users can be running .NET Framework 4.8, .NET 7, .NET 8 or .NET 10, depending on their SR and settings.
- **Fix:** Test every build under `/netfx`, `/netcore-7`, `/netcore-8` and `/netcore-10` (see §1.2). Log `RuntimeInformation.FrameworkDescription` at load and show it in your About/diagnostics panel.

### 1.2 How users or IT switch runtimes
- **Finding [V]:** There are three ways to switch:
  - The `SetDotNetRuntime` command, then restart Rhino.
  - The launch flags `/netfx`, `/netcore`, `/netcore-10` (8.36+), `/netcore-8` and `/netcore-7`. These override the setting for one start.
  - Registry values under `HKCU\Software\McNeel\Rhinoceros\8.0\Global Options`: `DotNetRuntime` = `netfx`, and `DotNetCoreVersion` = `10`/`8`/`7`.
  - Source: https://www.rhino3d.com/docs/guides/netcore
- **Fix:** Put these commands in your troubleshooting page.

### 1.3 Does a net7.0 build load under .NET 8 or .NET 10?
- **Finding [V]:** Microsoft defines binary compatibility as an existing consumer running on a newer version without recompiling. "Maintaining forward compatibility is not a goal of .NET Core." https://learn.microsoft.com/en-us/dotnet/core/compatibility/categories
- **Finding [V]:** Dale Fugier (McNeel, 3 Sep 2026) recommends shipping "a net48 build and a net7.0 build in the standard runtime subfolders", and says Rhino loads the one matching its runtime. That was when Rhino 8 defaulted to .NET 8, so net7.0 builds are expected to run on .NET 8. https://discourse.mcneel.com/t/suppress-rhino-plugin-compatibility-checks/222377
- **Finding [V, user report]:** On Rhino 8 SR31 (May 2026), one developer's net7 and net8 plug-ins failed with `System.Runtime` FileNotFoundException. The thread has no resolution. https://discourse.mcneel.com/t/rhino-8-sr31-net7-net8-plug-ins-fail/218881
- **Inference [I]:** A net7.0 build loads on .NET 8 and .NET 10, subject to behavioural breaking changes in .NET 8, 9 and 10. One example: BinaryFormatter is disabled by default in .NET 9+. Standalone Rhino re-enables it, but Rhino.Inside hosts may not (moving-to-dotnet-core page).
- **Inference [I]:** A **net8.0** build will *not* load on .NET 7 (Rhino 8.0 to 8.19 default). Curtis Wensley (McNeel, Aug 2024) agrees: .NET 8 targets "will probably not work" there. https://discourse.mcneel.com/t/does-rhino-common-nuget-support-net-core/190255
- **Fix:** Keep **net7.0** (not net8.0) as the .NET Core target of the Rhino 8 package if you support SRs older than 8.20. Do not use BinaryFormatter.

### 1.4 Does a net48 build load in .NET Core mode?
- **Finding [V]:** On Windows, "some older plug-ins will not run when .NET Core is active". https://www.rhino3d.com/docs/guides/netcore
- **Finding [V]:** Rhino 8 and 9 scan each plug-in for APIs that don't exist under .NET Core. A flagged plug-in is **blocked before it loads**, and "there's no way to suppress that check" (Dale Fugier, 3 Sep 2026). The findings are written to `%TEMP%\RhinoCompat\<plugin>.txt`. https://discourse.mcneel.com/t/suppress-rhino-plugin-compatibility-checks/222377
- **Finding [V]:** Multi-targeted packages (`net48/` and `net7.0/` subfolders with `manifest.yml` at the top level) are supported from Rhino 8. Steve Baer said "implemented in 8.2" (RH-76604). https://developer.rhino3d.com/guides/yak/the-anatomy-of-a-package and https://discourse.mcneel.com/t/net-multi-targeting-for-yak-packages/166183
- **Finding [V]:** `yak build` packs everything in the directory it is run from. Run it from the folder that *contains* `net48/` and `net7.0/`, otherwise the subfolders get flattened. https://discourse.mcneel.com/t/yak-not-respecting-net-targeting/203231
- **Fix:** In CI, run `compat.exe -q --check-system-assemblies DDU.UR10.gha` from `C:\Program Files\Rhino 8\System\netcore` on both builds (command from the moving-to-dotnet-core page). Fail the build if anything is flagged.

### 1.5 Declaring a minimum Rhino 8 SR
- **Finding [V]:** `manifest.yml` has no minimum-version field. Its fields are name, version, authors, description, url, keywords and icon (`icon_url` is obsolete). https://developer.rhino3d.com/guides/yak/the-package-manifest/
- **Finding [V]:** The only mechanism is the distribution tag in the file name, `rh<major>_<minor>-<platform>`. The minor version is "optional and is useful if a plug-in relies on an SDK change made in a service release", for example `rh7_14-mac` means Rhino 7.14+. https://developer.rhino3d.com/guides/yak/the-anatomy-of-a-package and https://discourse.mcneel.com/t/new-feature-distributions/98252
- **Finding [V]:** `yak build` infers the tag from the RhinoCommon.dll or Grasshopper.dll version your project references. https://developer.rhino3d.com/guides/yak/creating-a-grasshopper-plugin-package. Will Pearson: the rh version "should be the version of RhinoCommon that you built against". https://discourse.mcneel.com/t/yak-package-for-r7-and-r8/198365
- **Impact:** If you build against RhinoCommon 8.0 and use subfolders, users on 8.0 or 8.1 can install a package their Rhino cannot load [I].
- **Fix:** Reference the RhinoCommon/Grasshopper NuGet of your real minimum SR. Use at least 8.2 for subfolder packages. Use **8.21** if you adopt Robots 2.x, because Robots.Rhino 2.x needs RhinoCommon ≥ 8.21 (§1.6). Check the produced file name before every push.

### 1.6 Users on SR < 8.21, or on .NET Framework mode, and the Robots package
- **Finding [V]:** Robots distributions on the Yak server (https://yak.rhino3d.com/versions/Robots):
  - 2.1.1 to 2.4.6: `rh8_21-any`
  - 2.0.0 and 2.1.0: `rh8_0-any`
  - 1.1.7 to 1.9.0: `rh7_0-any` and `rh8_0-any`
  - 1.0.4 to 1.1.3: `any-any`
- **Finding [V]:** Robots 2.0.0 (15 Jun 2026) "Dropped Rhino 7 and .NET Framework plug-in builds; this release targets Rhino 8 on .NET 8". It also lists breaking API changes ("core library, package layout, collections, and serialization were modernized"), removes the bundled Newtonsoft.Json and ABB SDK DLLs, and ships a RhinoCommon developer package (Robots.Rhino). https://github.com/visose/Robots/releases/tag/2.0.0
- **Finding [V]:** Robots.Rhino 1.9.0 is net48 only. Robots.Rhino 2.4.6 is net8.0 only and depends on RhinoCommon/Grasshopper ≥ 8.21.25188.17001. https://www.nuget.org/packages/Robots.Rhino/1.9.0 and https://www.nuget.org/packages/Robots.Rhino
- **Finding [V]:** "Installed plug-ins will update automatically when new versions are available." https://docs.mcneel.com/rhino/8/help/en-us/commands/packagemanager.htm
- **Finding [V]:** A Yak-installed plug-in disappeared from Plugin Manager because the user had switched Rhino to .NET Framework after another plug-in's ".NET Core compatibility" warning (28 Jul 2026). https://discourse.mcneel.com/t/yak-plugin-not-showing-in-package-manager/221267
- **Inference [I]:**
  - A fresh Robots install on Rhino 8.0 to 8.20 gets **2.1.0** (net8.0), the latest version with a compatible distribution.
  - On 8.21+ it gets **2.4.6**.
  - Existing 1.9.0 installs are auto-updated to these versions at the next start, unless the user turned updates off.
  - On 8.0 to 8.19 (.NET 7 default), Robots 2.0/2.1 cannot load because net8.0 does not run on .NET 7.
  - In .NET Framework mode, no Robots 2.x loads.
  - **So the 1.9.0 API you compile against is now on few machines.**
- **Inference [I]:** On .NET Core, a reference to Robots 1.9.0.0 resolves to the loaded Robots 2.x, because the name matches and the version is higher. Every method of yours that touches a changed Robots member then throws `MissingMethodException`, `TypeLoadException` or `MissingFieldException` when the JIT compiles it, which can happen mid-solution. On .NET Framework, non-strong-named references also bind across versions [U whether Robots.dll is strong-named].
- **Fix (pick one, in order of robustness):**
  1. **No compile-time reference to Robots.** Consume Robots output through Grasshopper wires as plain data: joint values, planes, numbers, and generated program text. Grasshopper casts Robots' Goo types to Plane/Number/Text where Robots provides the casts [U: check per component].
  2. **Two adapter DLLs:**
     - `DDU.UR10.Robots1.dll`: net48, compiled against Robots 1.9.
     - `DDU.UR10.Robots2.dll`: net8.0, compiled against the Robots.Rhino 2.4.x NuGet with `ExcludeAssets=runtime`.
     - At start-up, read the version of the already-loaded `Robots` assembly from `AppDomain.CurrentDomain.GetAssemblies()` and load only the matching adapter by reflection.
     - The core .gha never references Robots types.
  3. At minimum: catch `MissingMethodException` and `TypeLoadException` around all Robots calls, and show "Robots x.y detected, DDU UR10 needs …" on the component (Runtime message) instead of failing silently.

### 1.7 Robots compatibility matrix (what users will really have)

| Robots | Yak tag | TFM | R8 netfx | R8.0–8.19 (.NET 7) | R8.20 (.NET 8) | R8.21–8.35 (.NET 8) | R8.36+ (.NET 10) | Rhino 9 |
|---|---|---|---|---|---|---|---|---|
| 1.9.0 | rh7_0, rh8_0 | net48 | loads | loads [I] | loads [I] | loads [I] | loads [I] | not offered [I] |
| 2.0.0–2.1.0 | rh8_0 | net8.0 | no | install offered, **cannot load** [I] | ok | ok | ok [I] | not offered [I] |
| 2.1.1–2.4.6 | rh8_21 | net8.0 | no | hidden | hidden | ok | ok | not offered [I] |
| 1.0.4–1.1.3 | any-any | old | – | – | – | – | – | **may be offered** [I] |

"Not offered in Rhino 9" is inferred from the official warning that an `rh6*` package "will not be installable for Rhino 7" (§2.3).

---

## 2. Rhino 9

### 2.1 Release status
- **Finding [V]:** Rhino 9 was released for Windows and Mac on **28 Oct 2026** (AEC Magazine: https://aecmag.com/cad/rhino-world-2026-mcneel-lets-ai-in/). NuGet RhinoCommon 9.0.26300.9401 is dated 28 Oct 2026.
- **Finding [V]:** Service Release 1 (9.1.26314) was announced 4 Dec 2026. https://discourse.mcneel.com/t/rhino-9-service-release-available/225468
- **Finding [V]:** NuGet RhinoCommon/Grasshopper 9.2.26342.13001 was released 9 Dec 2026, with 9.3 RC. https://www.nuget.org/packages/RhinoCommon
- **Impact:** Rhino 9 is a shipping product, not a beta. Users who buy now get Rhino 9.

### 2.2 Runtime, .NET Framework and Grasshopper 1
- **Finding [V]:** In Rhino 9, .NET 10 is the default and `/netcore` means .NET 10. `/netfx` and `SetDotNetRuntime` still work but are deprecated, and the guide says "use of .NET Framework in Rhino 9 is strongly discouraged". https://developer.rhino3d.com/guides/rhinocommon/moving-to-dotnet-core/
- **Finding [V]:** David Rutten: "GH1 is always available on R8 and R9" (8 Jun 2026). https://discourse.mcneel.com/t/yak-grasshopper-2-and-1/219727. AEC Magazine also says GH1 is still maintained and Grasshopper 2 ships alongside it.
- **Impact:** Your GH1 .gha works in Rhino 9. A Rhino 9 user who switched to `/netfx` will not load a net10.0-only build [I].
- **Fix:** Accept the netfx case and document it.

### 2.3 Does the Rhino 9 Package Manager offer rh8 packages?
- **Finding [V]:** The official guide warns: "Currently, if you publish a package with a `rh6*` distribution tag, it will not be installable for Rhino 7." To mark a package as compatible, copy the .yak and rename the tag. https://developer.rhino3d.com/guides/yak/creating-a-grasshopper-plugin-package
- **Finding [V]:** Will Pearson (McNeel, Aug 2026) advised giving Rhino 9 packages an `rh9`/`rh9_0` tag so that Rhino 8 users do not auto-install them. The answer was to a developer whose build had produced an `any` tag. https://discourse.mcneel.com/t/rhino-9-beta-developer-links/221320
- **Inference [I]:** Tags gate by major version. The Rhino 9 Package Manager does **not** offer `rh8_*` packages (yours or Robots'), and Rhino 8 does not offer `rh9_*`. Packages tagged `any-any` are offered everywhere.
- **Not verified [U]:** I did not confirm this in a running Rhino 9. Check it once with `_PackageManager` → search "Robots".

### 2.4 Do net7.0/net8.0 plug-ins load on .NET 10?
- **Finding [V]:** David Birch reported a smooth move to .NET 10, about 10% faster than Rhino 8. https://discourse.mcneel.com/t/rhino-9-beta-developer-links/221320. Rhino 8.36 itself runs net7 plug-ins on .NET 10 by default (§1.1).
- **Finding [V]:** On Rhino 8.36, a plug-in shipping net7 (Rhino 8) and net10 (Rhino 9) builds with the **same assembly name and version** got the wrong copy loaded, because .NET reuses the first copy it loaded. https://discourse.mcneel.com/t/rhino-8-36-is-loading-wrong-plugin-version/224029
- **Fix:** Build the Rhino 9 package as net10.0, as planned. Keep each Rhino version's files in its own package; never put both builds where one Rhino can see them (see §4.4 on the shared Libraries folder).

### 2.5 Building, testing and tagging for Rhino 9
- **Finding [V]:**
  - The developer guide says target net10.0 and use Visual Studio 2026 or VS Code. https://developer.rhino3d.com/guides/rhinocommon/moving-to-dotnet-core/
  - The current NuGet **RhinoCommon/Grasshopper 9.2.26342.13001 contains only net48 and net8.0 assets** (no net10.0 folder). A net10.0 project can reference the net8.0 asset. https://www.nuget.org/packages/RhinoCommon and https://www.nuget.org/packages/Grasshopper
- **Finding [V]:** Will Pearson (4 Aug 2026) said the tag should be "rh9" (or "rh9_0"). He also said **YAK-368**, which stopped `yak build` applying the rh9 tag, is fixed "in the latest Rhino BETA", and that "The spec command will now look inside net10.0/ folders" (21 Aug 2026). https://discourse.mcneel.com/t/rhino-9-beta-developer-links/221320
- **Finding [V]:**
  - Standalone yak CLI 0.20.0 runs on .NET 10, and 0.15.1 on .NET 8. https://developer.rhino3d.com/guides/yak/yak-cli-reference/
  - On Windows the guide uses `"C:\Program Files\Rhino 9\System\Yak.exe"`. https://developer.rhino3d.com/guides/yak/creating-a-grasshopper-plugin-package
  - A yak.exe copied out of Rhino's System folder produced `any-any` for one developer. https://discourse.mcneel.com/t/net-multi-targeting-for-yak-packages/166183
- **Fix:**
  - Reference `RhinoCommon` and `Grasshopper` 9.x with `ExcludeAssets="runtime"` (or `Private=false`) so the DLLs are not copied.
  - Build with Rhino 9's own Yak.exe (or 0.20.0) using `--platform win`.
  - **Assert in CI** that file names match `ddu-ur10-<ver>-rh8_<n>-win.yak` and `ddu-ur10-<ver>-rh9_0-win.yak`, and never `any-any` or `rh*-any`. Rename the file if needed; the tag is only the file name.

### 2.6 Robots in Rhino 9
- **Finding [V]:** Robots has no `rh9` distribution (https://yak.rhino3d.com/versions/Robots). Its README mentions only Rhino 8 (https://github.com/visose/Robots).
- **Inference [I]:** Rhino 9 users cannot install a current Robots through the Package Manager. If `any-any` 1.0.4 to 1.1.3 are offered, a Rhino 9 user searching "Robots" may get a 2020-era build that matches neither your 1.9 nor any 2.x API.
- **Impact:** The Robots-dependent parts of your Rhino 9 package cannot work for a normal user.
- **Fix:**
  - Make DDU UR10 fully usable without Robots (it already talks to the robot directly over RTDE and Modbus).
  - Ask visose to publish an `rh9_0-any` copy of 2.4.x. The guide's documented method is copying the .yak and renaming the tag; Robots is open source, so you can offer a pull request or issue.
  - Detect a missing or old Robots and show a clear component message.

---

## 3. Yak (the Rhino Package Manager)

### 3.1 Package name
- **Finding [V]:** "Package name can only include letters, numbers, dashes, and underscores". The first uploaded version sets the case, and later queries are case-insensitive. https://developer.rhino3d.com/guides/yak/the-package-manifest/
- **Finding [V]:** On 14 Dec 2026, `https://yak.rhino3d.com/packages/ddu-ur10` returned HTTP 404, while `/packages/robots` resolves. The full public list at `https://yak.rhino3d.com/packages` contains nothing with "ddu" or "ur10". A related package exists: `UR-RTDE-Grasshopper` (author lasaths, v1.6.3.6).
- **Finding [V]:** "The first person to push a package becomes its owner." https://developer.rhino3d.com/guides/yak/pushing-a-package-to-the-server/
- **Impact:** "DDU UR10" fails `yak build`/`push`. Until you push, anyone else can claim the name.
- **Fix:**
  - Use `name: DDU-UR10`. Push the first version with exactly the capitalisation you want shown.
  - Keep "DDU UR10" as the Grasshopper display name in `GH_AssemblyInfo.Name` [I: the manifest has no display-name field].
  - Add `owner add` for a second maintainer's e-mail.

### 3.2 Multiple distributions per version, platform tag
- **Finding [V]:** One version can carry several distributions, for example `-rh8-win` and `-rh9-win`. Push them side by side (Will Pearson, Jan 2025: https://discourse.mcneel.com/t/yak-package-for-r7-and-r8/198365).
- **Finding [V]:** Platforms are `win`, `mac` and `any`. `yak build --platform win` adds the platform to the tag. https://developer.rhino3d.com/guides/yak/yak-cli-reference/
- **Finding [V]:** Only versions with at least one compatible distribution are shown in `_PackageManager`. https://developer.rhino3d.com/guides/yak/the-anatomy-of-a-package
- **Finding [V, user report]:** Drag-and-drop does not enforce the platform (a Mac package installed on Windows). https://discourse.mcneel.com/t/bug-package-manager-happily-installs-mac-package-on-windows/169821
- **Fix:**
  - Always use `--platform win`, because hid.dll, setupapi.dll and winmm.dll are Windows-only.
  - Push the rh8 and rh9 files with the **same version number**, so one version number means the same features everywhere.
  - Write "Windows only" in the description and keywords.

### 3.3 Declaring a dependency on Robots
- **Finding [V]:** There is no dependency field in the manifest reference and no dependency option in the CLI reference. https://developer.rhino3d.com/guides/yak/the-package-manifest/ and https://developer.rhino3d.com/guides/yak/yak-cli-reference/
- **Finding [V]:**
  - RobotsExtended, which needs Robots, tells users to install both through `_PackageManager` (README via https://awesome.ecosyste.ms/projects/github.com%2Flin-ycv%2Frobotsextended).
  - On the McNeel forum, the advice for other dependencies was to invoke them from the core component or tell the user to install them. https://discourse.mcneel.com/t/questions-regarding-yak-rhino-plugin-installation-best-practices/179970
- **Fix:**
  - At load, check whether a `Robots` assembly is present and which version (see §1.6).
  - Put a "Requires Robots (any version) – optional for X/Y features" line in the description.
  - Never ship Robots.dll yourself (agreed in your plan).

### 3.4 Publishing: account, login, ownership, yanking, private feeds
- **Finding [V]:**
  - You need a Rhino Account. `yak login` stores an OAuth token in `%APPDATA%\McNeel\yak.yml`, valid for about 30 days.
  - `yak login --ci` prints a non-expiring key; CI reads it from `YAK_TOKEN`.
  - The test server `https://test.yak.rhino3d.com` is wiped nightly.
  - "it's not possible to delete or overwrite versions"; you must bump the version.
  - Sources: https://developer.rhino3d.com/guides/yak/pushing-a-package-to-the-server/ and https://developer.rhino3d.com/guides/yak/yak-cli-reference/
- **Finding [V]:**
  - `yank <package> <version>` hides a version from search. It stays installable by exact version and cannot be re-pushed. `unyank` reverses it.
  - `owner add/remove/list` manages owners, and "New owners can do everything that the original owner can do."
  - Source: https://developer.rhino3d.com/guides/yak/yak-cli-reference/
- **Finding [V]:**
  - Private packages: no private packages on the public server are documented.
  - The documented route is a **custom source**: a folder of `.yak` files on a local disk or UNC share, added to `Rhino.Options.PackageManager.Sources`, with `yak cache` for an index. https://developer.rhino3d.com/guides/yak/package-sources/
- **Fix:**
  - Test every release on the test server first.
  - Keep a pre-release channel with semver `x.y.z-beta.n`. The Package Manager shows pre-releases only with "Include pre-releases" ticked (https://docs.mcneel.com/rhino/8/help/en-us/commands/packagemanager.htm).

### 3.5 Auto-update and version pinning
- **Finding [V]:** "Installed plug-ins will update automatically when new versions are available." (Rhino 8 and Rhino 9 help: https://docs.mcneel.com/rhino/8/help/en-us/commands/packagemanager.htm and https://docs.mcneel.com/rhino/9/help/en-us/commands/packagemanager.htm)
- **Finding [V]:** Will Pearson (24 Apr 2024): set `Rhino.Options.PackageManager.CheckForUpdates` to false, or use Administrator-Enforced Settings. There is no per-package pin; the user's workaround was uninstall and reinstall the wanted version. https://discourse.mcneel.com/t/undesired-automatic-update-to-the-latest-available-plugin-version/180631
- **Finding [V]:** Old package versions can stay on disk after an auto-update (RH-83489). Grasshopper could then see two versions; 8.22 de-duplicates them (Will Pearson, Jul 2025) and RH-85306 was fixed in SR23. https://discourse.mcneel.com/t/yak-problem-with-referencing-dlls-in-different-package-versions/207325
- **Impact:** Every release you push lands on every user at their next Rhino start, including mid-project and on lab PCs. The same mechanism silently replaces Robots 1.9 with 2.x (§1.6).
- **Fix:**
  - Never break saved `.gh` files: keep component GUIDs and Read/Write compatibility (§8.1, §8.2).
  - Yank broken versions within hours. Use pre-release versions for risky changes.
  - Document `CheckForUpdates` for labs that need frozen versions.

### 3.6 Install location and rights
- **Finding [V]:** Packages go to `%APPDATA%\McNeel\Rhinoceros\packages\<8.0|9.0>\<name>\<version>\`. Forum example paths: `...\packages\8.0` (https://discourse.mcneel.com/t/yak-plugin-not-showing-in-package-manager/221267) and `C:\Users\…\AppData\Roaming\McNeel\Rhinoceros\packages\9.0\eleFront-Rhino-6-Legacy\4.3.0\Elefront_430.gha` (https://discourse.mcneel.com/t/grasshopper-plugin-error-assembly-with-same-name-is-already-loaded/209491). The official guide says only "a special folder" that Yak controls.
- **Inference [I]:** Installs are per user and per Rhino major version, and need no admin rights. The folder is **versioned**, so anything you write into it is lost on update.
- **Fix:** Keep config, logs and calibration in your own folder, for example `%APPDATA%\DDU_UR10\`. Never write next to the .gha.

### 3.7 Offline or blocked networks
- **Finding [V]:** The Package Manager needs an internet connection (Rhino 8/9 help). Users behind company firewalls reported 401 errors, and a McNeel moderator suggested checking access to `https://yak.rhino3d.com` (search snippets, thread list at https://discourse.mcneel.com/tag/package-manager; I did not open the individual thread).
- **Finding [V]:** Offline install options:
  - `yak install <file.yak>` (since 0.13.0). https://developer.rhino3d.com/guides/yak/yak-cli-reference/
  - Drag the `.yak` into Rhino. Dropped packages **don't auto-update** because the Package Manager doesn't know where they came from (https://discourse.mcneel.com/t/yak-exe-source-broke-in-rhino-8-sr-15/198102).
  - A local folder source. Network-drive sources failed for one user, and RH-85602 was fixed in SR16. Their workaround was copying the files to a local `C:\` folder.
  - Rhino loads new packages only at the next start. https://developer.rhino3d.com/guides/yak/installing-and-managing-packages/
- **Finding [V, user report]:** Dragging a `.yak` straight out of a zip preview fails silently. Copy it out of the zip first.
- **Fix:**
  - Attach both `.yak` files to each GitHub release.
  - Document the three offline methods.
  - Show the installed version in the UI, because offline users won't get updates.

---

## 4. Assembly-loading conflicts (Rhino 8/9 on .NET Core, and .NET Framework)

### 4.1 One shared context, no per-plug-in isolation
- **Finding [V]:** Curtis Wensley (McNeel, Feb 2024) said separate AssemblyLoadContexts per plug-in "would be more ideal" and filed RH-80178 "to look into". I found no evidence it shipped [U on current status]. Users report a global, name-based context. https://discourse.mcneel.com/t/resolving-dependencies-fixed-in-net-7/170983
- **Finding [V]:** Rhino's own copies can win:
  - Azure.Core and IdentityModel assemblies from Rhino's folder were used instead of the plug-in's copies (https://discourse.mcneel.com/t/rhino-8-loading-incompatible-azure-core-assembly-version-for-plugin/168594, https://discourse.mcneel.com/t/rhino-8-bundled-identitymodel-assemblies-and-plugin-dependency-conflicts/215606).
  - In SR11, Rhino loaded its own Microsoft.Bcl.AsyncInterfaces 7.0 from the netcore folder even for a .NET Framework plug-in (RH-84187, fixed in SR14). https://discourse.mcneel.com/t/rhino-8-net-framework-plug-in-support-regression-sr3-to-sr11/191770
- **Finding [V]:** In .NET Core, a static reference loads through the context that loaded the referring assembly, then the Default context's probing, then `Resolving` and `AssemblyResolve` handlers. https://learn.microsoft.com/en-us/dotnet/core/dependency-loading/loading-managed

### 4.2 Grasshopper's rule for same-named dependent DLLs
- **Finding [V]:** Kike Garcia (McNeel, 31 Jul 2026):
  - Since 2022, when the same dependent assembly is found more than once, "The assembly with the most recent assembly version" is used. On a tie, the most recently saved file wins.
  - A `.dll` next to the `.gha` gets no priority.
  - This can't be changed in v8.
  - In that thread the cause was an AssemblyVersion that reverted to 1.0.0 after the .NET Core migration, so an old installed copy won.
  - Source: https://discourse.mcneel.com/t/gh-ignores-dev-dll-uses-installed-package-version-instead/221178
- **Finding [V]:** eleFront failed with "Assembly with same name is already loaded" from SR 8.23 on. McNeel fixed it by giving the .gha a new assembly name (eleFront 5.2.0, Jan 2026). https://discourse.mcneel.com/t/grasshopper-plugin-error-assembly-with-same-name-is-already-loaded/209491
- **Finding [V]:** Karamba's native and managed DLLs loaded "at random" when two package versions were present (Jul 2025). https://discourse.mcneel.com/t/yak-problem-with-referencing-dlls-in-different-package-versions/207325
- **Impact on your plan:** Your own helper DLLs will collide with other plug-ins only if their names are generic, for example `Modbus.dll`, `Rtde.dll` or `Hid.dll`. They will collide with *your own older copies* (a leftover package version, a copy in Libraries, a dev build) whenever the AssemblyVersion is not higher.
- **Fix:**
  1. Prefer **one assembly**: put all code into `DDU.UR10.gha`. That removes dependent-DLL resolution entirely.
  2. If you keep separate DLLs, use unique names such as `DDU.UR10.Rtde.dll` and `DDU.UR10.Hid.dll`.
  3. Set `<AssemblyVersion>` equal to the package version and increase it with **every** release. Do not leave it at 1.0.0.0.
  4. Keep the Rhino 8 and Rhino 9 builds in separate packages; never put them side by side in one folder Rhino scans.

### 4.3 Your "no third-party DLLs" rule and config parsing
- **Finding [V]:**
  - The System.Text.Json NuGet package on .NET Framework pulls in Microsoft.Bcl.AsyncInterfaces, System.Memory, System.Buffers and others (NuGet listings, e.g. https://www.nuget.org/packages/System.Text.Json/4.7.0).
  - Those are exactly the assemblies Rhino ships its own versions of (RH-84187 above).
  - On .NET Core targets, System.Text.Json is part of the shared framework, with no package dependencies for netcoreapp3.0+ (same listings).
- **Finding [U]:** Rhino 8 includes its own `YamlDotNet.dll` (seen in a macOS crash report's assembly list, not confirmed on Windows).
- **Fix:**
  - Use **JSON**, not YAML.
  - net7.0/net10.0 builds: in-box `System.Text.Json`.
  - net48 build: in-box `System.Runtime.Serialization.Json.DataContractJsonSerializer`, or a small hand-written JSON reader (about 200 lines) shared by all targets [I: DataContractJsonSerializer is in-box on .NET Framework; I did not re-check the docs page].
  - Do not ship System.Text.Json.dll or YamlDotNet.dll.

### 4.4 Duplicate .gha copies: Components or Libraries folder plus Yak
- **Finding [V]:** Rhino 7 and 8 load the identical `%APPDATA%\Grasshopper\Libraries` folder (https://discourse.mcneel.com/t/special-folder-libraries-identical-between-rhino7-and-rhino8/171325). I infer the same for Rhino 9 [I].
- **Finding [V]:** Common causes of double loads are a copy in Libraries plus a Yak copy, stray copies in Downloads, or old package versions. The fix is to delete duplicates; `_GrasshopperLoadOneByOne` helps find them. (Summarised from https://discourse.mcneel.com/t/parakeet-causing-grasshopper-breakpoint-after-most-recent-rhino-8-update/220058 and the eleFront thread.)
- **Impact:** A user who once dropped your net48 `.gha` into Libraries has it loaded by Rhino 7, 8 and 9. That copy competes with the Yak copy by the AssemblyVersion rule, and a net48 copy in Rhino 9 may be blocked by the compat check or run on the wrong runtime.
- **Fix:**
  - Distribute **only** via Yak or `.yak` files; never a loose `.gha` zip.
  - At load, enumerate `AppDomain.CurrentDomain.GetAssemblies()` for a second `DDU.UR10` and warn with both paths. Under COFF loading, `Location` can be empty (§4.5).

### 4.5 "Memory load *.GHA assemblies using COFF byte arrays"
- **Finding [V]:** David Rutten (2018): the load method can be chosen per GHA in Grasshopper Preferences (Solver). The setting "_never_ applies to additional referenced assemblies"; those always load from disk. It existed mainly for untrusted network drives. https://discourse.mcneel.com/t/force-direct-loading-on-dependent-dlls/64405
- **Finding [V]:** "If the assembly is loaded from a byte array … the value returned is an empty string." https://learn.microsoft.com/en-us/dotnet/api/system.reflection.assembly.location. On .NET Core, `Assembly.Load(byte[])` loads into a **new AssemblyLoadContext instance**. https://learn.microsoft.com/en-us/dotnet/core/dependency-loading/loading-managed
- **Finding [V, user report]:** `Assembly.GetAssembly(typeof(...)).Location` returned an empty string for a .gha. https://discourse.mcneel.com/t/get-path-to-grasshopper-plugin-gha-file/191554
- **Impact:**
  - Code like `Path.GetDirectoryName(typeof(X).Assembly.Location)` returns "" and breaks config or icon loading.
  - If the .gha sits in its own context while a helper DLL is in Default, type identity can break when two copies exist ("cannot cast DDU.X to DDU.X") [I].
- **Fix:**
  - Embed icons as resources.
  - Read config from `%APPDATA%\DDU_UR10\`.
  - Single-assembly design (§4.2).
  - If you need the folder, fall back to `Grasshopper.Instances.ComponentServer` lookups or the package path pattern [U].

---

## 5. Windows blocking

### 5.1 Mark-of-the-Web ("Unblock")
- **Finding [V]:** In .NET Framework 4+, loading an assembly that is not from the MyComputer zone throws FileLoadException/NotSupportedException unless `<loadFromRemoteSources>` is enabled. "If an application has been copied from the web, it is flagged by Windows as being a web application". https://learn.microsoft.com/en-us/dotnet/framework/configure-apps/file-schema/runtime/loadfromremotesources-element
- **Finding [V]:** Code access security is not supported in .NET 6+. https://learn.microsoft.com/en-us/dotnet/core/porting/net-framework-tech-unavailable
- **Inference [I]:** The .NET Core runtime itself does not refuse MOTW-flagged assemblies. The `/netfx` path (Rhino 8 netfx mode, Rhino 7) does.
- **Finding [V, search snippets only]:** McNeel's long-standing advice, attributed to Giulio Piacentino, is to unblock the .gha **and every dependent .dll**, or to unblock the zip before extracting (or extract it with 7-Zip). This comes from search snippets of older discourse.mcneel.com and grasshopper3d.com threads; I did not open the individual pages.
- **Not verified [U]:**
  - Whether files the Package Manager downloads carry MOTW. Files written by Rhino's own HTTP client normally don't.
  - Whether a browser-downloaded `.yak` that is dragged into Rhino passes MOTW on to the extracted files.
- **Fix:** Distribute through the Package Manager. For manual downloads, say "Unblock the .yak/.zip *before* extracting". MOTW matters for your net48 build in particular.

### 5.2 Smart App Control, App Control for Business (WDAC), AppLocker
- **Finding [V]:**
  - Smart App Control evaluates "all code (DLLs, scripts, etc)" loaded by the OS loader. Unsigned files load only if the Microsoft Intelligent Security Graph knows them as trustworthy.
  - Sign with SHA-256 and a certificate chaining to Microsoft's Trusted Root program; "avoid ECC for code-signing".
  - Since Windows 11 25H2 (Apr 2026), Smart App Control can be turned back on after being switched off.
  - Source: https://textslashplain.com/2026/04/28/smart-app-control/ (Eric Lawrence)
- **Finding [V]:** Smart App Control blocked McNeel's **managed** `RhinoCycles.rhp` on Rhino 8 SR34 under Windows 11 (Code Integrity event 3077). A later Rhino 8 SR fixed it (Nov 2026). https://discourse.mcneel.com/t/windows-blocks-rhinocycles-rhp-id-already-in-use-error/223959
- **Finding [V]:**
  - App Control for Business enforces on IL files and native images. Its separate "Dynamic Code Security" option applies policy to libraries .NET loads from external or remote sources and always blocks unsigned Reflection.Emit assemblies.
  - On Windows 10 and Windows 11 before 24H2, that option has no audit mode; it is enforced even in an audit-mode policy.
  - Source: https://learn.microsoft.com/en-us/windows/security/application-security/application-control/app-control-for-business/design/appcontrol-and-dotnet
- **Finding [V]:** The AppLocker DLL rule collection is not enabled by default because of performance. https://learn.microsoft.com/en-us/windows/security/application-security/application-control/app-control-for-business/applocker/understanding-applocker-rule-collections
- **Impact:** On managed university PCs and on fresh Windows 11 PCs with Smart App Control on, a brand-new unsigned `DDU.UR10.gha` in `%APPDATA%` can be refused with no reputation to fall back on [I]. Grasshopper then just reports a load error.
- **Fix:**
  1. Authenticode-sign the .gha and every DLL with an RSA certificate from a public CA. Options include Microsoft Artifact Signing (formerly Trusted Signing; Basic tier = 5,000 signatures per month; price not shown on the page [U]; https://azure.microsoft.com/en-us/pricing/details/artifact-signing/) or an OV certificate.
  2. Publish your publisher name and the package path for IT allow-lists.
  3. Don't use Reflection.Emit.
  4. McNeel's free McNeel code-signing certificates are only for LAN Zoo licensed plug-ins and are not needed here (https://developer.rhino3d.com/guides/rhinocommon/digitally-signing-plugins-for-zoo/, from search snippet).

### 5.3 SmartScreen and antivirus
- **Inference [I]:** SmartScreen judges downloaded executables launched by the user, not DLLs that Rhino loads. Your risk is Smart App Control and WDAC above. Heuristic antivirus flagging of a DLL that does raw HID and sockets is possible but not documented [U].

---

## 6. System requirements and platforms

### 6.1 Windows versions
- **Finding [V]:** Rhino 8 supports Windows 11 and 10. Windows 8.1, Windows Server, ARM processors and virtualization (VMware, Remote Desktop, Parallels) are not supported. https://www.rhino3d.com/8/system-requirements
- **Finding [V]:** Rhino 9 supports Windows 11 only: "Windows 10 and older" and Windows Server are not supported. Processor: "64-bit Intel, AMD, or ARM". https://www.rhino3d.com/9/system-requirements
- **Finding [V]:** Japhy (McNeel, June 2026) said Rhino 9 "will run fine in Windows 10" but is not on the official supported list. https://discourse.mcneel.com/t/rhino-9-system-requirements-in-windows/219848
- **Impact:** Lab PCs still on Windows 10 run Rhino 9 unsupported.
- **Fix:** State "Windows 10/11 (Rhino 8), Windows 11 (Rhino 9)".

### 6.2 Windows on ARM
- **Finding [V]:** Dale Fugier (McNeel, 23 Oct 2026): "Rhino 9 on Windows ARM runs as an x64 application under Windows' built-in emulation". Plug-ins load as on Intel or AMD and "don't need a separate ARM build". https://discourse.mcneel.com/t/rhino-9-on-arm-snapdragon-x2-extreme/223866
- **Finding [V]:**
  - Windows 11 on Arm emulates x64 (Prism).
  - System binaries are Arm64X files "that can be loaded into both x64 and Arm64 processes".
  - Emulation is user-mode only; drivers must be Arm64.
  - Windows 10 on Arm emulates only x86.
  - Source: https://learn.microsoft.com/en-us/windows/arm/apps-on-arm-x86-emulation
- **Inference [I]:** P/Invoke from x64 Rhino into hid.dll, setupapi.dll, winmm.dll and kernel32.dll works on Windows 11 Arm. The HID class driver is part of the OS. Rhino 8 on ARM is unsupported.
- **Fix:**
  - Compile AnyCPU or x64 only.
  - **Never** ship a native x64-only helper DLL plus an Arm64 variant.
  - Test the 125 Hz loop on one Snapdragon laptop. Emulation overhead on tight loops is not documented [U].

### 6.3 Mac users
- **Finding [V]:** A version is listed only if one of its distributions is compatible (§3.2). Rhino 9 for Mac is Apple Silicon only. https://www.rhino3d.com/9/system-requirements
- **Impact and fix:** Mac users will not see `-win` packages in the Package Manager [I]. Say "Windows only" on Food4Rhino and in the README.

### 6.4 Timer resolution for the 125 Hz loop
- **Finding [V]:**
  - Since Windows 10 2004, `timeBeginPeriod` is per process.
  - "Starting with Windows 11, if a window-owning process becomes fully occluded, minimized, or otherwise invisible or inaudible to the end user, Windows does not guarantee a higher resolution than the default system resolution."
  - Source: https://learn.microsoft.com/en-us/windows/win32/api/timeapi/nf-timeapi-timebeginperiod
- **Impact:** With Rhino minimized, a `Thread.Sleep(8)` loop can slip to the default timer granularity (typically about 15.6 ms) [I], and the robot link misses cycles.
- **Fix:** Let the robot pace the loop: block on the RTDE output stream, which arrives at the frequency you request (125 Hz on CB3) [U: from UR RTDE docs, not re-checked here]. Don't rely on `Sleep` or `timeBeginPeriod`.

---

## 7. Locale and paths

### 7.1 Decimal comma
- **Finding [V]:**
  - Rhino.Compute/Hops printed commas instead of decimal points on a Finnish-only Windows (COMPUTE-313, Mar 2025). https://discourse.mcneel.com/t/hops-bug-converting-dot-to-comma/200971
  - A plug-in parsing "1.23" misbehaved on German machines; Dale Fugier suggested `RhinoMath.TryParseNumber`. https://discourse.mcneel.com/t/conversion-to-double-causing-trouble-in-german-version/153128
  - A user reported that running Grasshopper changes `CultureInfo.CurrentCulture` [V user report]. https://discourse.mcneel.com/t/grasshopper-decimal-separator/147530
- **Impact:** Any number you put into text goes wrong under a German, French, Italian or similar locale. That includes URScript sent to ports 30001/30002/30003, the RTDE recipe setup (names only, so it is safe), log files and JSON written by hand. `p[0,4,0,1,…]` is a URScript syntax error, or worse, a wrong pose.
- **Fix:**
  - Use `CultureInfo.InvariantCulture` in **every** `ToString`, `string.Format`, `Parse` and `TryParse`, or use the `"R"`/`"G17"` formats with invariant culture.
  - Never set `Thread.CurrentCulture` globally, because it is shared with Rhino's UI thread.
  - Add a unit test that runs under `de-DE`.

### 7.2 Non-ASCII user names and paths (OneDrive\文档, umlauts)
- **Finding [V]:** .NET marshals strings to native code as ANSI by default: C# uses `CharSet.None`, which behaves like Ansi, meaning the Windows ANSI code page. https://learn.microsoft.com/en-us/dotnet/standard/native-interop/charset
- **Finding [V]:** Plug-ins from other vendors (Ladybug Tools, which is Python-based) failed for users with non-ASCII user names. https://discourse.ladybug.tools/t/installation-issues-with-non-ascii-characters/11274 (from search snippet)
- **Finding [V]:** OneDrive Known Folder Move redirects Desktop and Documents into OneDrive. https://learn.microsoft.com/en-us/sharepoint/redirect-known-folders
- **Fix:**
  - Declare every Win32 P/Invoke with `CharSet = CharSet.Unicode` and the `W` entry points (`SetupDiGetDeviceInterfaceDetailW`, `CreateFileW`, and so on), or use `[LibraryImport]` with `StringMarshalling.Utf16`.
  - Read and write config with explicit `Encoding.UTF8`.
  - Get folders from `Environment.GetFolderPath(...)`; never build `C:\Users\<name>\Documents`.
  - Don't store config in Documents: with Files On-Demand it can be a cloud-only placeholder when offline [U].

### 7.3 Redirected or roaming AppData
- **Finding [V]:** Rhino on folder-redirected profiles still resolves some `%APPDATA%` paths locally. A lab moved to local AppData as a workaround (June 2026). https://discourse.mcneel.com/t/attempts-to-load-cuda-kernels-every-time-for-folder-redirection-users/219834
- **Inference [I]:** Packages live in *Roaming* AppData. On labs with network-redirected AppData, your DLLs load from a share: the Local Intranet zone runs in full trust in .NET Framework 4.5+, and the load is slower. On non-persistent lab images, packages vanish at logoff.
- **Fix:** Note in the IT section that the plug-in installs per user under `%APPDATA%\McNeel\Rhinoceros\packages`. For labs, use a custom package source plus a login script running `yak install`.

---

## 8. Grasshopper specifics for a long-running device plug-in

### 8.1 Component GUIDs
- **Finding [V]:** `ComponentGuid` must be a "unique and unchanging ID". https://developer.rhino3d.com/api/grasshopper/html/P_Grasshopper_Kernel_GH_DocumentObject_ComponentGuid.htm
- **Fix:**
  - Hard-code GUIDs as constants and never change them, including between the Rhino 8 and Rhino 9 builds, so one `.gh` opens in both.
  - Never reuse a GUID for a different component.
  - To change parameters incompatibly, add a new component with a new GUID and hide the old one (`GH_Exposure.hidden`, obsolete) [I].
  - Keep `GH_AssemblyInfo.Id` constant as well.

### 8.2 Saving state in .gh (Write/Read)
- **Finding [V]:** Override `Write(GH_IWriter)` and `Read(GH_IReader)` and **always call base**. David Rutten: Write is called on Save, on creating an Undo record and on Copy; Read is called on Open, on Undo and on Paste. https://developer.rhino3d.com/api/grasshopper/html/M_Grasshopper_Kernel_GH_Component_Write.htm (plus Rutten's grasshopper3d.com answer, from search snippets)
- **Finding [V]:** BinaryFormatter is disabled by default in .NET 9+ (moving-to-dotnet-core page). Goo types are not `[Serializable]`.
- **Impact:** Copy-paste or Undo of your "connection" component creates a second instance with the same settings. That gives **two threads talking to the same robot** [I].
- **Fix:**
  - Store only plain settings (IP, ports, rates) with `writer.SetString/SetDouble`, plus a schema version integer, and read defensively (`reader.ItemExists`).
  - Hold connections in one **process-wide manager keyed by robot IP** with reference counting. Components only subscribe.

### 8.3 Cleaning up threads and sockets
- **Finding [V]:** Each hook covers a different case:
  - `RemovedFromDocument`: "called when an object is removed from a document". Undo can add the object back. https://developer.rhino3d.com/api/grasshopper/html/M_Grasshopper_Kernel_GH_DocumentObject_RemovedFromDocument.htm
  - `GH_Document.ObjectsDeleted`: raised after objects are removed. https://developer.rhino3d.com/api/grasshopper/html/E_Grasshopper_Kernel_GH_Document_ObjectsDeleted.htm
  - `DocumentContextChanged` with `GH_DocumentContext`: **Close** means "the document has been unloaded from memory"; **Unloaded** means only unloaded "from the Canvas", for example when switching tabs. https://developer.rhino3d.com/api/grasshopper/html/T_Grasshopper_Kernel_GH_DocumentContext.htm
  - `RhinoApp.Closing`: "raised when the application is about to close"; `RhinoApp.IsClosing` can be true earlier. https://developer.rhino3d.com/api/rhinocommon/rhino.rhinoapp/closing
- **Finding [V]:** A background task calling `ExpireSolution` via `InvokeOnUiThread` froze Rhino and threw a NullReferenceException at the save-on-close prompt. Rutten suggested cancelling on `Unloaded`. That fired too late; the working fix was cancelling in `RhinoDoc.CloseDocument` (Feb 2021). https://discourse.mcneel.com/t/nullreferenceexception-in-grasshopper-component-upon-closing-rhino/118379
- **Finding [V]:** "An unhandled exception in either foreground or background threads results in termination of the application." For socket-monitoring threads, set `IsBackground = true`. https://learn.microsoft.com/en-us/dotnet/standard/threading/foreground-and-background-threads
- **Inference [I]:** Rhino never unloads plug-ins, and the Default AssemblyLoadContext cannot unload, so there is no "plug-in unload" event to rely on.
- **Fix:**
  - Write one idempotent `Shutdown()` on the connection manager and call it from:
    - `RemovedFromDocument`, the last subscriber leaving;
    - `DocumentContextChanged(Close)` (not `Unloaded`);
    - `GH_DocumentServer.DocumentRemoved`;
    - `RhinoDoc.CloseDocument`;
    - `RhinoApp.Closing`.
  - Use `IsBackground = true` threads, a `CancellationToken`, socket timeouts so that `Receive` returns, and a top-level `try/catch` in the 125 Hz loop that logs and stops instead of crashing Rhino.
  - Before stopping the robot link, send a safe stop (e.g. `stopj`) [I].

### 8.4 ExpireSolution and ScheduleSolution from a background thread
- **Finding [V]:**
  - New solutions can only be started on the UI thread.
  - `ScheduleSolution(ms, callback)` runs after the current solution and is the recommended route; calling `ExpireSolution(true)` at tight intervals "more or less freezes the UI".
  - Source: https://developer.rhino3d.com/api/grasshopper/html/M_Grasshopper_Kernel_GH_Document_ScheduleSolution_1.htm and https://discourse.mcneel.com/t/can-t-quite-figure-out-how-to-use-schedulesolution/105590 (search snippets)
- **Finding [V]:** `RhinoApp.InvokeOnUiThread` runs immediately when already on the UI thread; "From any other thread it is posted to the UI thread and this returns without waiting for it to run." https://developer.rhino3d.com/api/rhinocommon/rhino.rhinoapp/invokeonuithread
- **Fix:**
  - The 125 Hz thread only writes the latest state into a lock-protected snapshot and sets a `pending` flag.
  - At most every 50 to 100 ms, `RhinoApp.InvokeOnUiThread(() => doc.ScheduleSolution(1, d => comp.ExpireSolution(false)))`. Skip it if a schedule is already pending, or if the document is closing or `RhinoApp.IsClosing` is set.
  - Never recompute Grasshopper at 125 Hz.

### 8.5 Eto panel
- **Finding [V]:**
  - Use `Application.Instance.Invoke` or `AsyncInvoke` for UI work.
  - Calling `Application.Instance.RunIteration` in that flow is unnecessary and crashes.
  - `AsyncInvoke(async () => …)` carries the `async void` crash risk.
  - Sources: https://developer.rhino3d.com/guides/scripting/advanced-async/ and https://developer.rhino3d.com/guides/eto/async/ (search snippets)
- **Finding [V, search snippet, user report]:** Writing to the document from background threads left the layer table corrupt and crashed later (Rhino 8.9). A reply said Eto does not handle anything from multiple threads. https://discourse.mcneel.com/t/rhino-8-9-layer-table-window-not-updating-and-crashing/188596
- **Fix:** Throttle the panel refresh to 10 to 20 Hz with one `UITimer` that reads the snapshot. Do not post 125 `AsyncInvoke`s per second.

### 8.6 DisplayConduit at 30 fps
- **Finding [V]:**
  - `Views.Redraw()` measured about 10 to 12 ms, and `ActiveView.Redraw()` about 0 ms (forum, Aug 2023).
  - Steve Baer: there is no way to redraw only the overlay (RH-75014 wish).
  - Source: https://discourse.mcneel.com/t/redraw-drawoverlay-without-the-rest-of-the-conduit/153987
  - Don't call Redraw inside a conduit. https://discourse.mcneel.com/t/when-where-to-redraw/23372 (search snippet)
- **Inference [I]:** `Views.Redraw()` at 30 Hz can cost about 300 to 360 ms of UI-thread time per second (30 to 36%) on a 4-view layout with a heavy model. That makes Grasshopper and the Eto panel sluggish.
- **Fix:**
  - Redraw only `doc.Views.ActiveView` (or a view the user chooses), from a UI-thread timer at 20 to 30 Hz, only when the pose changed.
  - Precompute meshes once and draw them with a transform, so no geometry is allocated per frame.
  - Implement `CalculateBoundingBox` to include the robot, or it gets clipped [U].
  - Provide an "animation off" toggle for weak laptops.

---

## 9. Other distribution problems reported by plug-in authors

### 9.1 Breakage between Rhino 8 service releases
- **Finding [V]:** Examples from 2024 to 2026:
  - SR11 changed dependency resolution for .NET Framework plug-ins (RH-84187, fixed in SR14).
  - 8.23 assembly-name resolution broke eleFront.
  - SR31 net7/net8 load failure (unresolved user report).
  - SR34 Smart App Control block, fixed in a later SR.
  - 8.36 switched the default to .NET 10 (IronPython RH-99401; wrong build loaded for vTools).
  - Sources are linked in §1 and §4.
- **Fix:** Before each release, and whenever an 8.x RC appears (8.39 RC is out), run a smoke test: load, connect to URSim, run one program, close Rhino. Do this on Rhino 8 latest, Rhino 8 RC and Rhino 9 latest, under `/netcore-10` and `/netfx`.

### 9.2 Users who switched Rhino 8 to .NET Framework
- **Finding [V]:** Rhino's own compatibility warning about *other* plug-ins pushes users to switch to netfx, which then hides .NET Core-only plug-ins (§1.6). https://discourse.mcneel.com/t/yak-plugin-not-showing-in-package-manager/221267
- **Fix:** Keep the net48 build. On load, display the runtime and, if Robots 2.x is installed while Rhino runs netfx, say "switch back with SetDotNetRuntime".

### 9.3 Evaluation licences
- **Finding [V]:** The Rhino 8 evaluation is 90 days. After that, "saving and plugins stop working unless you buy a license key". In expired-evaluation mode Rhino acts as a viewer and does not load third-party plug-ins or Grasshopper. https://rhino3d.com/download and https://discourse.mcneel.com/t/rhino-8-evaluation-after-the-90-day-trial-expires/181869 (search snippets)
- **Fix:** Add an FAQ entry along the lines of "Grasshopper/DDU tab missing → check licence".

### 9.4 Several Rhino versions side by side
- **Finding [V]:** A Rhino 9 licence also runs Rhino 6, 7 and 8 (AEC Magazine), so Rhino 8 and 9 side by side will be common. Packages are per major version (`packages\8.0`, `packages\9.0`), but the GH Libraries folder is shared (§4.4).
- **Fix:** Release both distributions under the same version number. Tell users to install separately in each Rhino version.

### 9.5 Rhino 7
- **Finding [V]:** Without an `rh7` distribution, the package is not listed in Rhino 7 (§3.2).
- **Fix:** Nothing to do. Write "Rhino 8 and 9 only".

### 9.6 Firewall
- **Finding [V]:** The first time an app listens for inbound traffic, Windows asks; "if the user isn't a local admin and they are prompted, block rules are created". https://learn.microsoft.com/en-us/windows/security/operating-system-security/network-security/windows-firewall/rules (search snippet)
- **Impact:**
  - Your Modbus (502) and RTDE (30004) **client** connections are outbound and are not affected [I].
  - Any design where the robot connects back to the PC is blocked for non-admin users on lab PCs. Examples are URScript `socket_open` to the PC and the External Control reverse interface.
- **Fix:** Keep the PC as the client only. If a listener is unavoidable, document the exact inbound rule for IT.

### 9.7 Build toolchain notes
- **Finding [V]:** RhinoCommon 9.x NuGet ships only net48 and net8.0 assets (§2.5). Visual Studio 2026 or VS Code is needed for Rhino 9 (moving-to-dotnet-core page).
- **Not verified [U]:** Targeting net7.0 (out of support) with the .NET 10 SDK gives an end-of-life warning but builds.

---

## 10. Prioritized fix list

### Critical (blocks users or crashes Rhino)
1. **Decouple from the Robots .NET API** (§1.6, §1.7, §2.6). Most Rhino 8 users now have Robots 2.x (net8.0, breaking API), auto-updated, and Rhino 9 cannot install Robots at all.
   - Preferred: exchange only plain Grasshopper data with Robots.
   - Otherwise: two reflection-loaded adapters (Robots 1.9 net48 and Robots 2.x net8.0), selected at runtime, with clear messages when Robots is missing or has the wrong version.
   - Ask visose for an `rh9_0` distribution.
2. **Use a valid package name** (`DDU-UR10`) and **push to claim it soon** (§3.1). It is free as of 14 Dec 2026.
3. **Correct distribution tags**: `…-rh8_<min>-win.yak` and `…-rh9_0-win.yak`, built with the matching Rhino's Yak.exe, with a CI check against `any` (§1.5, §2.5, §3.2).
   - The minimum for subfolder packages is 8.2.
   - Use 8.21 if you adopt Robots 2.x.
4. **Thread safety and lifetime** (§8.3, §8.4):
   - try/catch around the whole 125 Hz loop.
   - `IsBackground` threads.
   - One shared connection manager, so no duplicate connections after copy, paste or undo.
   - `Shutdown()` from RemovedFromDocument, DocumentContextChanged(Close), DocumentServer.DocumentRemoved, RhinoDoc.CloseDocument and RhinoApp.Closing.
   - All Grasshopper, Eto and document work marshalled to the UI thread and throttled.
5. **Invariant culture everywhere numbers become text** (URScript, logs, config) (§7.1).

### Important (affects many installs or support load)
6. Keep **net48 + net7.0** for Rhino 8 (not net8.0) and **net10.0** for Rhino 9. Run `compat.exe` in CI. Test `/netfx`, `/netcore-8` and `/netcore-10` (§1.3, §1.4).
7. **Assembly hygiene** (§4.2):
   - Preferably a single `DDU.UR10.gha`; otherwise uniquely named DLLs.
   - AssemblyVersion bumped every release.
   - No System.Text.Json or YamlDotNet shipped; JSON via in-box APIs (§4.3).
   - No reliance on `Assembly.Location` (§4.5).
8. **Config and logs in `%APPDATA%\DDU_UR10\`**, not in the versioned package folder or in Documents/OneDrive. Use UTF-8 and `Environment.GetFolderPath` (§3.6, §7.2).
9. **Unicode P/Invoke** (`CharSet.Unicode`, W APIs) for SetupAPI and HID (§7.2).
10. **Authenticode-sign** the .gha and DLLs (RSA, public CA, e.g. Artifact Signing), and write an IT note with publisher, path and firewall needs (§5.2, §9.6).
11. **Duplicate-install detection** and the user rule "install only via the Package Manager, never copy into Grasshopper\Libraries" (§4.4).
12. **Release discipline for auto-update** (§3.5):
    - Test server first.
    - Pre-release tags.
    - Yank quickly.
    - Never change component GUIDs or break Read/Write.
13. **Pace the 125 Hz loop by the RTDE stream**, not Sleep or timeBeginPeriod, because Windows 11 throttles minimized windows (§6.4).
14. **Redraw only the active view at 30 Hz or less, and only on change** (§8.6).
15. **Offline and lab install guide**: drag-drop `.yak` (no auto-update), `yak install <file>`, local package source, unblock-before-extract (§3.7, §5.1).

### Minor (edge cases or documentation)
16. Rhino 9 in `/netfx` mode will not load the net10.0 build; document it (§2.2).
17. Windows on ARM: works on Rhino 9 via x64 emulation; Rhino 8 is unsupported. Test HID once (§6.2).
18. Rhino 9 officially supports Windows 11 only (§6.1).
19. Mac and Rhino 7 users won't see the package; say so (§6.3, §9.5).
20. An expired evaluation hides all plug-ins; add an FAQ entry (§9.3).
21. Name or keyword overlap with `UR-RTDE-Grasshopper`; choose distinct keywords (§3.1).
22. Redirected or roaming AppData on labs: note it in the IT guide (§7.3).

---

## 11. Not verified or open questions (check these yourself)
- Whether the Rhino 9 Package Manager really hides `rh8_*` packages and whether it offers Robots `any-any` 1.0.4–1.1.3. Check in Rhino 9: `_PackageManager` → "Robots".
- Whether Robots.dll is strong-named. This affects .NET Framework binding behaviour.
- Whether files installed by the Package Manager or by drag-and-drop carry Mark-of-the-Web.
- Exact price of Microsoft Artifact Signing and eligibility for individuals.
- Whether Rhino 8 for Windows ships its own YamlDotNet.dll.
- The current status of RH-80178 (per-plug-in AssemblyLoadContext).
- The actual cost of `ActiveView.Redraw()` with your robot meshes. Measure it on the target lab PC.
