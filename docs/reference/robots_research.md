# Robots (visose) API compatibility report: 1.9.0 vs latest (2.4.6)

Written for the planned C# Grasshopper plugin "DDU UR10". Everything here was read from the source and the installed files. Nothing in the clone was built, restored or run.

## 0. Conventions, sources, versions

| Item | Value |
|---|---|
| Repository | https://github.com/visose/Robots, cloned read-only to `scratchpad/ext/Robots` |
| **V1** = installed 1.9.0 | tag `1.9.0` = commit `97e14e1747e9b77fd65605f7890695309ad08527` (2025-01-06, "Fix Doosan exception at initialization"). Worktree `scratchpad/ext/v1.9.0` |
| **V2** = latest release 2.4.6 | tag `2.4.6` = commit `f0e67c4402df5ad5a19c5636fca9e15e89ed7419` (2026-12-05, "fix fanuc offset-wrist kinematics (#377)"). Worktree `scratchpad/ext/v2.4.6`. GitHub Releases marks 2.4.6 as "Latest" with no pre-releases. Its only assets are source zip/tar.gz |
| master HEAD | `0aca38e` (2.4.6 plus one commit, NuGet trusted publishing; no API change) |
| Unreleased branch | `origin/feature/motion-and-remote-updates` (`369f02e`, 2026-12-14) refactors RemoteUR internals (new internal `RtdeSession`), motion timing, RhinoMeshPoser and Target. The public signatures of `RemoteUR` (IP, Log, Pause, Play, Upload, Send) and `URRealTimeDataExchange` (ctor `(string, IReadOnlyList<string>)`, ReadOutputs, Outputs, Dispose) look the same as in 2.4.6. Watch this branch for the next release |
| Other tags | 2.0.0 `d35c970` (2026-06-15), 2.1.0, 2.2.0, 2.3.0, 2.4.0 `a1da963` (2026-09-04), 2.4.5 `7490516` |
| Yak (yak.rhino3d.com/versions/Robots) | `Robots-2.4.6-rh8_21-any.yak`; `Robots-2.0.0-rh8_0-any.yak`; `Robots-1.9.0-rh8_0-any.yak` **and** `Robots-1.9.0-rh7_0-any.yak` (two distributions of one version) |

File references are written as `V1:path:line` and `V2:path:line`. Paths are relative to the worktree root.

Abbreviations: **BC** = binary-compatible, meaning a plugin compiled against one version can call the member directly when the other version is loaded. **MME** = `MissingMethodException`. **TLE** = `TypeLoadException`.

### Binary-compatibility rules used in this report
* C# binds every call to the exact IL signature: declaring type, name, parameter types **and** return type. Changing `IEnumerable<T>` to `IReadOnlyList<T>`, `List<T>` to `IReadOnlyList<T>`, or `set` to `init` (the `modreq(IsExternalInit)` changes the setter signature) gives an MME. Adding a parameter, even an optional one, gives an MME, because default values are applied when the caller is compiled. Changing `ref Plane` to `Plane` as a property return type also gives an MME.
* A member called through a base class that no longer exists gives a TLE. Examples are `CobotSystem.Robot` and `TargetAttribute.Name`. The C# compiler emits the declaring type of the member, so `tool.Name` is compiled as `TargetAttribute::get_Name`.
* Neither version is strong-named: `Robots, Version=1.9.0.0, PublicKeyToken=null` and `Robots.Grasshopper, Version=1.9.0.0, PublicKeyToken=null`. This was read with `AssemblyName.GetAssemblyName` on the installed DLL/GHA. Type identity is name-based.
* Generic types from Grasshopper.dll that are closed over Robots types, such as `GH_Goo<RobotSystem>`, are identical in both versions (see §11).

---

## 1. Installed state on this PC

### 1.1 Robots 1.9.0
`C:\Users\de_li\AppData\Roaming\McNeel\Rhinoceros\packages\8.0\Robots\1.9.0\`
* Files: `ABB.Robotics.Controllers.PC.dll`, `Renci.SshNet.dll`, `RobotStudio.Services.RobApi.dll`, `RobotStudio.Services.RobApi.Desktop.dll`, `Robots.dll`, `Robots.gha`, `iconRobot.png`, `manifest.yml`.
* `manifest.yml`: name `Robots`, version `1.9.0`, authors "Robots Authors", url github.com/visose/robots. It has no platform key.
* Assembly metadata: `Robots.dll` is "Robots, Version=1.9.0.0", `.NETFramework,Version=v4.8`. `Robots.gha` is assembly **`Robots.Grasshopper`**, Version 1.9.0.0, .NET Framework 4.8.
* `packages\8.0\Robots\settings.json` = `{"LocalLibraryPath": "C:\\Users\\de_li\\OneDrive\\文档\\Robots"}`. `manifest.txt` = `1.9.0`. There is no `libraries\` subfolder, so nothing was downloaded from the online library.

### 1.2 Robot library actually used (important)
* Robots reads its **local** library from `LocalLibraryPath`. In V1 this is `Settings.Load().LocalLibraryPath` (`V1:src/Robots/IO/FileIO.cs:60`). The default is `MyDocuments\Robots` (`V1:src/Robots/IO/Settings.cs:31-37`). The **online** library is `{PluginPath}\libraries` (`V1:src/Robots/IO/FileIO.cs:63`).
* On this PC, MyDocuments is redirected to `C:\Users\de_li\OneDrive\文档`, and settings.json points there too. **Robots loads `C:\Users\de_li\OneDrive\文档\Robots\DDU_Robots.xml/.3dm`, not `C:\Users\de_li\Documents\Robots`.** The two copies are currently byte-identical (MD5: xml `a2b2e0a7dfee810cc49ddd33ee72d1aa`, 3dm `c652cbabbbf8c56601e3b3b7e92dce8b`). The OneDrive folder also contains `IBOIS.xml/.3dm` (cell `IBOIS-IRB6400`). The DDU plugin should use `FileIO.LocalLibraryPath` (BC, see §3) rather than a hard-coded path.
* V2 resolves the path the same way: `V2:src/Robots/IO/Settings.cs:99-115` gives PluginPath `%AppData%\McNeel\Rhinoceros\packages\{major}.0\Robots`, and `:119`, `:143-155` read `localLibraryPath` or `LocalLibraryPath` with System.Text.Json. On Rhino 9 the settings file would be looked for under `packages\9.0\Robots`. If it is absent, the default `MyDocuments\Robots` applies, which is the same folder here.

### 1.3 DDU_Robots.xml (user library)
Root element `<RobotSystems>`. It defines `<RobotCell name="DDU-IRB120" manufacturer="ABB">`, `<RobotCell name="DDU-UR10-Fred" manufacturer="UR">` and `"DDU-UR10-Ginger"`. The two UR cells are identical (file lines 24-67):
* `RobotArm model="UR10" manufacturer="UR" payload="10"`, Base x/y/z = 0, q1 = 1 (identity).
* Joints 1..6: a = 0, -612, -572.3, 0, 0, 0; d = 127.3, 0, 0, 163.941, 115.7, 92.2; minrange -360, maxrange 360; maxspeed 120, 120, 180, 180, 180, 180 (deg/s).
* IO: DO/DI named "0".."16", AO/AI named "0", "1".
* V2's stricter parser checks (`V2:src/Robots/IO/RobotSystemParser.cs:13-58, 104-194`) are: at least one mechanical group, groups numbered from 0, arm manufacturer equal to system manufacturer, maxspeed > 0, finite and increasing ranges, sign in {-1, 0, 1}, and arm joints numbered consecutively from 1 (`:167`). By reading, the UR cells appear to satisfy all of these. **Not verified by running V2.**

### 1.4 RobotsExtended 1.6.7.2 (`packages\8.0\RobotsExtended\1.6.7.2\re.gha`)
* Author: **Victor (Yu Chieh) Lin**, https://github.com/lin-ycv/RobotsExtended. Manifest description is "Extension for Robots plugin", platform any. Assembly `RobotsExtended, Version=1.0.0.0`, .NET Framework 4.8.
* What it adds (from strings in the binary; source not read):
  * KUKA-oriented utilities: "Remote KUKA" (KukaVarProxy client, `D746BC1B-CA90-401D-ACDC-9320D2AD0844`) and "Merge KRL / FoldKRL" (`309454cf-ea5e-470f-80a8-fc19e3729dfc`).
  * Tool helpers: "Deconstruct tool" (DeTool, `753CDC90-7278-45C4-91D4-B476BA34D396`) and "Update tool" (TCP, weight, centroid, mesh, tool number in controller).
  * "Define joints" (DefJoints, axis sliders in degrees) and "Render Colour" (`5AE1E121-11B3-499A-AB30-82B02FAD533A`).
  * Rotate_Euler, UpdateFrame and a speed approximation.
* It references `Robots`, `Robots.Grasshopper`, `TargetAttribute`, `GH_Tool` and `Robots.Commands`. Because `TargetAttribute` was renamed in 2.x (§8), it **is likely to break with Robots 2.x**. Unverified: it was not run against 2.x.

---

## 2. Packaging, frameworks, Rhino 8 / Rhino 9

| | V1 1.9.0 | V2 2.4.6 |
|---|---|---|
| Version source | `V1:Directory.Build.props:5` | `V2:src/Package.props:5` |
| Robots.dll TFMs | `netstandard2.0;net48` (`V1:src/Robots/Robots.csproj:4`) | `net8.0` (`V2:src/Robots/Robots.props:5`). NuGet "Robots" builds with Rhino3dm (`V2:src/Robots/Robots.csproj:11`, Rhino3dm 8.17.0). Rhino build `Robots.Rhino.csproj` (AssemblyName `Robots`, define RHINOCOMMON, `:5-6`) |
| Rhino refs | Rhino3dm 7.15.0 for netstandard2.0 (`:19`); RhinoCommon 7.0.20314.3001 with runtime assets excluded for net48 (`:24`) | RhinoCommon 8.21.25188.17001 (`V2:src/Robots/Robots.Rhino.csproj:11`) |
| Robots.gha | `net48` (`V1:src/Robots.Grasshopper/Robots.Grasshopper.csproj:4`), PackageId `Robots.Rhino` (`:7`), Grasshopper 7.0.20314.3001 (`:17`), renamed to `Robots.gha` (`:42-44`) | `net8.0` (`V2:src/Robots.Grasshopper/Robots.Grasshopper.csproj:5`), PackageId `Robots.Rhino` (`:6`), Grasshopper/RhinoCommon 8.21.25188.17001 (`:22-23`), renamed to Robots.gha (`:40-42`). Also publishes an `abb-remote` helper (net10.0-windows, `:44-47`) |
| SSH lib | SSH.NET 2024.0.0 (`V1:src/Robots/Robots.csproj:15`) | SSH.NET 2026.0.0 (`V2:src/Robots/Robots.props:12`) |
| Yak tags | `rh7_0-any`, `rh8_0-any` (`V1:build/Robots.Build/Program.cs:23-42`) | `rh8_21-any` only (`V2:build/Robots.Build/Program.cs:24-37`) |
| Release text | "Rhino 7 or 8" (`V1:build/Robots.Build/Program.cs:60`) | "can only be installed ... in **Rhino 8**" (`V2:build/Robots.Build/Program.cs:55`). RELEASE notes: 2.0.0 "Dropped Rhino 7 and .NET Framework plug-in builds"; 2.1.1 "Rhino package to target Rhino 8.21 or newer" |
| Bundled DLLs | Robots.dll, Robots.gha, ABB PC SDK DLLs, Renci.SshNet.dll, icon (`V1:build/Robots.Build/Program.cs:23-42`) | ABB SDK and Newtonsoft removed (2.0.0 RELEASE notes); *.pdb and *.deps.json excluded (`V2:build/Robots.Build/Program.cs:24-37`) |
| Build SDK | RhinoPackager 1.4.0 | `global.json` SDK 10.0.100 |
| Rhino 9 | no mention | only a "Rhino 9 WIP" debug profile (`V2:src/Robots.Grasshopper/Properties/launchSettings.json:11-17`). **No Rhino 9 package exists** |

Implications for "DDU UR10" (web sources in §14):
* Rhino 8 (Windows) runs plug-ins on .NET Core by default (.NET 7, later .NET 8; the exact cutover release is **unverified**). It can load net48 plug-ins, which is why the installed 1.9.0 works. Robots 2.4.6 needs Rhino ≥ 8.21 and .NET 8 (tag `rh8_21`).
* Rhino 9 BETA targets .NET 10 and deprecates .NET Framework. Yak packages for Rhino 9 should use tag `rh9_0` (McNeel forum "Rhino 9 BETA developer links").
  * **Unverified:** whether Rhino 9's package manager offers `rh8_*` packages such as Robots 2.4.6. One forum report says Rhino 8 packages worked in the Rhino 9 WIP, but this is anecdotal.
  * **Unverified:** whether net48 Robots 1.9.0 loads under .NET 10.
* Recommended for DDU: target `net8.0`, which loads in Rhino 8.21+ and, by .NET forward compatibility, most likely in Rhino 9 (unverified). Publish **two Yak distributions of the same version**, `rh8_0-any` (or `rh8_21-any`) and `rh9_0-any`. Robots itself shipped one version with two distributions (1.9.0 on Yak).
* Do **not** bundle Robots.dll or Robots.gha. Reference them with `Private=false` and let Rhino resolve the installed copy. If one of them were copied into the DDU package, Robots types would exist twice and goo casts would fail. This failure mode is standard .NET behaviour; it was not tested here.

---

## 3. Library loading (FileIO), library folders, XML parsing

Namespace `Robots` in both versions.

| Member | V1 | V2 | BC? |
|---|---|---|---|
| `enum ElementType { RobotSystem, Tool, Frame }` | `V1:src/Robots/IO/FileIO.cs:8` | `V2:src/Robots/IO/FileIO.cs:6` | yes |
| `static class FileIO` | `:10` | (same file) | yes |
| `static List<string> List(ElementType)` | `:14` | `:10` | yes |
| `static RobotSystem ParseRobotSystem(string xml, Plane basePlane, IPostProcessor? postProcessor = null)` | `:30` | `:12` | yes |
| `ParseRobotSystem(string, Plane, File3dm meshDoc, IPostProcessor? = null)` | none | `:15` (new) | V2 only |
| `static Tool ParseTool(string xml, File3dm)` | none | `:18` (new) | V2 only |
| `static RobotSystem LoadRobotSystem(string name, Plane basePlane, bool loadMeshes, IPostProcessor? postProcessor)` | `:36` (no defaults) | `:21` (`loadMeshes = true, postProcessor = null`) | **yes**, if all 4 arguments are passed explicitly |
| `static Tool LoadTool(string name)` | `:42` | `:28` | yes |
| `static Frame LoadFrame(string name)` | `:48` | `:34` | yes |
| `static string LocalLibraryPath` | `:60` | `:44` | yes |
| `static string OnlineLibraryPath` | `:63` | `:46` | yes |
| `static readonly Mesh EmptyMesh` | `:12` | removed (now internal `GeometryUtil.EmptyMesh`, `V2:src/Robots/Geometry/GeometryUtil.cs:9`) | **no** |

Behaviour:
* **Search order.** Local folder first, then the online folder. All `*.xml` files are scanned, and the first file whose element name matches wins. Name matching is case-insensitive. Both `<RobotSystem>` and `<RobotCell>` elements are accepted. In V1 this is `V1:src/Robots/IO/FileIO.cs:66-120`; the error is ArgumentException `{type} "{name}" not found`. In V2 the logic moved to internal `RobotLibrary` (`V2:src/Robots/IO/RobotLibrary.cs:7-8, 24-74`), with the error `{type} "{name}" was not found.`
* **System creation.** UR systems become `new SystemUR(attributes, (RobotUR)mechanicalGroups[0].Robot)` in V1 (`V1:src/Robots/IO/FileIO.cs:122-161`). V2 uses the parser plus `SystemUR(SystemAttributes, MechanicalGroup)` (`V2:src/Robots/Manufacturers/UR/UR.cs:34`).
* **Joint attributes.** a, d, α, θ, sign, minrange, maxrange, maxspeed, number. In V1 this is `V1:src/Robots/IO/FileIO.cs:174-242`. V2 adds an optional `solver` attribute and the validations listed in §1.3 (`V2:src/Robots/IO/RobotSystemParser.cs:104-194`).
* **Meshes** come from the 3dm with the same name as the XML.
  * Layer `"{mechanism}.{manufacturer}.{model}"` (e.g. `RobotArm.UR.UR10`) with child layers `"0".."6"`, where 0 is the base (`V1:src/Robots/IO/FileIO.cs:353-381`).
  * Tool meshes come from layer `Tool.{name}` (`:266-288`).
  * V2 keeps this and adds `.Collision` layers (`V2:src/Robots/IO/MeshIO.cs:9, 56-69`).
* **Planes** are parsed from x, y, z, q1..q4 as a quaternion (`V1:src/Robots/IO/FileIO.cs:312-325`; V2 `XmlExtensions.cs:47` → `GeometryUtil.QuaternionToPlane`).
* **Online library.** V1 has `LibraryItem` (`V1:src/Robots/IO/OnlineLibrary.cs:12`) and `OnlineLibrary` (`:24`) with `Task UpdateLibraryAsync()` (`:37`), `Task DownloadLibraryAsync(LibraryItem)` (`:45`) and `RemoveDownloadedLibrary` (`:63`). It downloads from the GitHub `libraries` branch (`:78`, `:179`). V2 has `OnlineLibrary : IDisposable` (`V2:src/Robots/IO/OnlineLibrary.cs:26`) with **`UpdateLibrary()`** (`:41`), **`DownloadLibrary(LibraryItem)`** (`:51`) and `RemoveDownloadedLibrary` (`:128`). The `Async` suffix was dropped.

---

## 4. Robot system classes

### 4.1 Class hierarchy
* **V1:** `RobotSystem` (abstract) → `CobotSystem` (abstract, `V1:src/Robots/RobotSystems/CobotSystem.cs:5`) → `SystemUR` (`V1:src/Robots/RobotSystems/SystemUR.cs:6`). Industrial robots use `IndustrialSystem : RobotSystem` (`V1:src/Robots/RobotSystems/IndustrialSystem.cs:5`) with `MechanicalGroup`.
* **V2:** `RobotSystem` → `IndustrialSystem` → `SingleGroupSystem` (abstract, `V2:src/Robots/RobotSystems/SingleGroupSystem.cs:3-6`) → `SystemUR` (`V2:src/Robots/Manufacturers/UR/UR.cs:32`). **`CobotSystem` was removed.**
* **Names that do not exist in either version:** `RobotCell` (abstract class) and `RobotSystemUR` existed up to tag 1.5.2 (`1.5.2:src/Robots/RobotSystems/RobotCell.cs:5`, `RobotSystemUR.cs:6`) and were replaced in 1.6.0. `RobotCellUR`, `LoadFromLibrary`, `RobotLibraries`, `RobotSystem.Load` and `DisplayGeometry` exist in neither 1.9.0 nor 2.4.6. Only the XML element `<RobotCell>` survives.

### 4.2 RobotSystem members
V1 is `V1:src/Robots/RobotSystems/RobotSystem.cs`; V2 is `V2:src/Robots/RobotSystems/RobotSystem.cs`.

| Member | V1 | V2 | BC? |
|---|---|---|---|
| `string Name {get;}` | :21 | :15 | yes |
| `string? Controller {get;}` | :22 | :16 | yes |
| `abstract Manufacturers Manufacturer {get;}` | :23 | :17 | yes (enum values: see 4.5) |
| `IO IO {get;}` | :24 | :18 | yes |
| `ref Plane BasePlane` | :25 | :19 | yes (both ref) |
| `Mesh DisplayMesh {get;}` | :26 | :20 | yes |
| `DefaultPose DefaultPose {get;}` | :27 | :21 | getter yes; **record contents differ** (4.4) |
| `IRemote? Remote {get; protected set;}` | :28 | :22 | yes |
| `int RobotJointCount` | `virtual => 6` :29 | `=> GetRobotJointCount(0)` :23 | yes (same getter signature) |
| `Plane CartesianLerp(Plane,Plane,double,double,double)` | virtual :47 | :33 | yes (unverified for V2 virtuality; signature same) |
| **Kinematics** | `abstract List<KinematicSolution> Kinematics(IEnumerable<Target> target, IEnumerable<double[]>? prevJoints = null)` :69 (CobotSystem override uses `IEnumerable<double[]?>?`, `V1:src/Robots/RobotSystems/CobotSystem.cs:40`) | `List<KinematicSolution> Kinematics(IReadOnlyList<Target> targets, IReadOnlyList<double[]?>? prevJoints = null)` :145. Non-abstract; validates counts and **throws ArgumentException** | **no**, use reflection |
| `double DegreeToRadian(double degree, int i, int group = 0)` | abstract :70 | :173 | yes (pass all 3 args) |
| `double[] PlaneToNumbers(Plane)` | :71 | :174 | yes |
| `Plane NumbersToPlane(double[])` | :72 | :175 | yes |
| static ctor sets InvariantCulture | :31-35 | removed (culture set only inside code generation) | behaviour change |

* `IPostProcessor`: V1 has `List<List<List<string>>> GetCode(RobotSystem, Program)` (`V1:src/Robots/RobotSystems/RobotSystem.cs:7-10`). V2 has the same method plus default interface members (Commands, SupportsToolNumbers, SupportsFrameNumbers, Validate, Save) (`V2:src/Robots/PostProcessors/IPostProcessor.cs:3-16`). Passing `null` is safe in both.
* `IO` ctor: `IO(Manufacturers, bool useControllerNumbering, string[] do, di, ao, ai)` with DO/DI/AO/AI/UseControllerNumbering in both (`V1:src/Robots/RobotSystems/IO.cs:4`, `V2:src/Robots/RobotSystems/IO.cs:4-14`).

### 4.3 SystemUR, CobotSystem / SingleGroupSystem, RobotUR, RobotArm
| Member | V1 | V2 | BC? |
|---|---|---|---|
| `SystemUR` ctor | internal `(SystemAttributes, RobotUR)` `V1:src/Robots/RobotSystems/SystemUR.cs:8` | internal `(SystemAttributes, MechanicalGroup)` `V2:src/Robots/Manufacturers/UR/UR.cs:34` | internal in both; get instances from FileIO |
| `Remote = new RemoteUR()` | `V1:src/Robots/RobotSystems/SystemUR.cs:11` | `V2:src/Robots/Manufacturers/UR/UR.cs:37` | |
| `PlaneToNumbers` / `NumbersToPlane` (metres + axis-angle) | `V1:src/Robots/RobotSystems/SystemUR.cs:153-168` | `V2:src/Robots/Manufacturers/UR/UR.cs:43-54` (adds validation) | yes (declared on RobotSystem) |
| **`RobotArm Robot`** | `{get;}` declared on **CobotSystem** (`V1:src/Robots/RobotSystems/CobotSystem.cs:7`) | `=> MechanicalGroup.Robot` declared on **SingleGroupSystem** (`V2:src/Robots/RobotSystems/SingleGroupSystem.cs:6`) | **no** (TLE). Use `sys.GetType().GetProperty("Robot")` |
| `MechanicalGroup MechanicalGroup` | none | `V2:src/Robots/RobotSystems/SingleGroupSystem.cs:5` | V2 only |
| `IndustrialSystem.MechanicalGroups` | `List<MechanicalGroup>` (`V1:src/Robots/RobotSystems/IndustrialSystem.cs:7`) | `IReadOnlyList<MechanicalGroup>` (`V2:src/Robots/RobotSystems/IndustrialSystem.cs:7`) | **no** |
| `MechanicalGroup.Externals / Joints` | `List<Mechanism>`, `List<Joint>` (`V1:src/Robots/RobotSystems/MechanicalGroup.cs:10-11`) | `Mechanism[]`, `Joint[]` (`V2:src/Robots/RobotSystems/MechanicalGroup.cs:10-11`) | **no** |
| `class RobotUR : RobotArm` | `V1:src/Robots/RobotArms/RobotUR.cs:7`, internal ctor `(string, double, Plane basePlane, Mesh baseMesh, Joint[])` | `V2:src/Robots/Manufacturers/UR/UR.cs:19`, internal ctor `(string model, double payload, MechanismBase, Joint[])` :21 | type BC; ctor internal in both |
| UR solver | `OffsetWristKinematics` (`V1:src/Robots/RobotArms/RobotUR.cs:7-17`) | `OffsetWristKinematics` (`V2:src/Robots/Manufacturers/UR/UR.cs:24`) | |
| UR `DegreeToRadian` / `RadianToDegree` | `deg*(PI/180)`, `rad*(180/PI)` (`V1:src/Robots/RobotArms/RobotUR.cs:13-14`) | same (`V2:src/Robots/Manufacturers/UR/UR.cs:25-26`) | yes |
| `abstract class RobotArm : Mechanism`, `SetStartPlanes()` | `V1:src/Robots/RobotArms/RobotArm.cs:5, 10-19` | `V2:src/Robots/RobotArms/RobotArm.cs:12-21` | same logic |

### 4.4 DefaultPose (mesh rest pose)
* V1: `public record DefaultPose(List<List<Plane>> Planes, List<List<Mesh>> Meshes)` (`V1:src/Robots/RobotSystems/RobotSystem.cs:14`). For UR it is built as `[WorldXY, joint[0].Plane..joint[5].Plane]` and `[BaseMesh, joint[0].Mesh..joint[5].Mesh]` (`V1:src/Robots/RobotSystems/CobotSystem.cs:17-23`).
* V2: `public record DefaultPose(Plane[][] Planes, Mesh[][] Meshes) { Mesh[][] CollisionMeshes {get;init;} = Meshes; }` (`V2:src/Robots/RobotSystems/RobotSystem.cs:6-9`). The content is the same for a single UR group: externals first (none for UR), then WorldXY + joint planes and BaseMesh + joint meshes (`V2:src/Robots/RobotSystems/IndustrialSystem.cs:36-45`).
* **Not BC.** Read `Planes` and `Meshes` through reflection as `IEnumerable` of `IEnumerable<Plane>` / `IEnumerable<Mesh>`. Simpler: do not use DefaultPose at all. Rebuild it from `Robot.BaseMesh` and `Robot.Joints[i].Plane/.Mesh` (BC, see 4.6), which gives the same data in both versions.

### 4.5 Enums
* `Manufacturers`:
  * V1 `{ ABB, KUKA, UR, Staubli, FrankaEmika, Doosan, Fanuc, Igus, All }` (`V1:src/Robots/RobotSystems/RobotSystem.cs:12`).
  * V2 `{ ABB, KUKA, UR, Staubli, FrankaEmika, Doosan, Fanuc, Igus, Jaka, All }` (`V2:src/Robots/Manufacturers/Manufacturer.cs:5`).
  * UR = 2 in both. **`All` changed from 8 to 9.** Never pass `Manufacturers.All` as a compiled constant; use `Enum.Parse(type, "All")`.
* `RobotConfigurations` `[Flags] { None=0, Shoulder=1, Elbow=2, Wrist=4, Undefined=8 }`: same in both (`V1:src/Robots/Targets/CartesianTarget.cs:6`, `V2:src/Robots/Targets/CartesianTarget.cs:6`). V2 rejects `Undefined` on a CartesianTarget.
* `Motions`: V1 `{ Joint, Linear, Circular, Spline }` (`V1:src/Robots/Targets/CartesianTarget.cs:7`); V2 `{ Joint, Linear, Process }` (`V2:src/Robots/Targets/CartesianTarget.cs:7`). Joint = 0 and Linear = 1 match. Value 2 is Circular in V1 and Process in V2. Use only Joint and Linear, or parse by name.

### 4.6 Mechanism and Joint
| Member | V1 `src/Robots/Mechanisms/Mechanism.cs` | V2 same path | BC? |
|---|---|---|---|
| `Manufacturers Manufacturer {get;}` | :10 | :9 | yes |
| `double Payload {get;}` | :11 | :10 | yes |
| `ref Plane BasePlane` | :12 | :11 | yes |
| `Mesh BaseMesh {get;}` | :13 | :12 | yes |
| `Mesh BaseCollisionMesh` | none | :13 | V2 only |
| `Joint[] Joints {get;}` | :14 | :14 | yes |
| `bool MovesRobot {get;}` | :15 | :15 | yes |
| `Mesh DisplayMesh {get;}` | :16 | :16 | yes |
| `string Model` (`"{Manufacturer}.{model}"`, e.g. "UR.UR10") | `=>` :17 | `{get;}` :17 | yes (same getter) |
| `KinematicSolution Kinematics(Target target, double[]? prevJoints = null, Plane? basePlane = null)` | :86 | :85-115 (validates; **throws ArgumentException**) | yes |
| `abstract double DegreeToRadian(double, int)` / `RadianToDegree` | :95-96 | present | yes |

Joint (`src/Robots/Mechanisms/Joints.cs`, both): `abstract class Joint` (:5).

| Member | Line (both) | BC? |
|---|---|---|
| `int Index {get;set;}` | :7 | yes |
| `int Number {get;set;}` | :8 | yes |
| `Interval Range {get; internal set;}` (radians for revolute joints) | :14 | yes |
| `double MaxSpeed {get; internal set;}` (rad/s after init) | :15 | yes |
| `Plane Plane {get;set;}` (rest pose) | :16 | yes |
| `Mesh Mesh {get;set;}` | :17 | yes |
| `Mesh CollisionMesh` | V2 only, :18 | V2 only |

* A, D, Alpha, Theta and Sign are internal in both. Subclasses are `BaseJoint` (V1 :20), `RevoluteJoint : Joint` (V1 :24) and `PrismaticJoint : Joint` (V1 :28).
* Unit conversion at init: MaxSpeed is converted to rad/s and Range through DegreeToRadian (`V1:src/Robots/Mechanisms/Mechanism.cs:51, 63-64`; `V2:...:50, 62-63`).

---

## 5. Kinematics

### 5.1 KinematicSolution (namespace `Robots`)
| Member | V1 `src/Robots/Kinematics/KinematicSolution.cs` | V2 | BC? |
|---|---|---|---|
| `double[] Joints {get; internal set;}` | :7 | :11 | yes |
| `Plane[] Planes {get; internal set;}` | :8 | :12 | yes |
| `Errors` | `List<string> {get; internal set;}` :9 | `IReadOnlyList<string>` (getter only) :13 | **no**. Read via `GetProperty("Errors").GetValue(sol) as IEnumerable<string>` |
| `RobotConfigurations Configuration {get; internal set;}` | :10 | :14 | yes |
| `Deconstruct(out double[], out Plane[], out List<string>/IReadOnlyList<string>, out RobotConfigurations)` | :12 | :27 | **no** (do not use deconstruction syntax) |

### 5.2 FK/IK entry points
* **There is no separate public FK or IK method.** A `JointTarget` gives FK and a `CartesianTarget` gives IK, both through `RobotSystem.Kinematics(...)` (not BC) or `Mechanism.Kinematics(Target, double[]?, Plane?)` (BC, but you need `Robot`, which needs reflection).
* **Error strings** in V1 are "Axis {i+1} is outside the permitted range." (`V1:src/Robots/Kinematics/MechanismKinematics.cs:67-80`) and, from the UR solver, "Overhead singularity.", "Overhead singularity 2." and "Target out of reach." (`V1:src/Robots/Kinematics/OffsetWristKinematics.cs:7-133`).
  * V1 returns errors inside the solution.
  * V2 also does that for kinematic errors. For invalid **inputs** (wrong target or prevJoints count, wrong joint-array length) V2 **throws ArgumentException** (`V2:src/Robots/RobotSystems/RobotSystem.cs:145`, `V2:src/Robots/Mechanisms/Mechanism.cs:85-115`). The V1 CobotSystem adds an error string instead (`V1:src/Robots/RobotSystems/CobotSystem.cs:49-51`). Wrap calls in try/catch (`TargetInvocationException` when invoked by reflection).
* **Planes layout for a single UR (8 planes)** = `[0] base plane (world), [1..6] joint planes, [7] tool TCP plane (world)`. The flange is `Planes[6]` = `Planes[^2]`.
  * V1: `CobotSystem.Kinematics` calls `Robot.Kinematics(target, prevJoint, BasePlane)` (7 planes) and appends `Tool.Tcp` oriented to the last plane, or duplicates the last plane when there is no tool (`V1:src/Robots/RobotSystems/CobotSystem.cs:56-70`).
  * V2: `planes = new Plane[jointCount + externals + 2]`, with the tool plane appended (`V2:src/Robots/Kinematics/MechanicalGroupKinematics.cs:12, 48-51`).
* **IK details** (V1 `V1:src/Robots/Kinematics/RobotKinematics.cs`):
  * The TCP is rotated π about Z (:21). The target plane is oriented into `Frame.Plane`.
  * If a configuration is given, or there are no prevJoints, the solver uses that configuration. Otherwise it picks the closest of the 8 solutions and unwraps relative to prevJoints with `JointTarget.GetAbsoluteJoints` (:43, :102).
  * Planes are rotated π about their own Z (:73).
* **UR solver.** V2 `OffsetWristKinematics` is a `ConfigurationKinematics` with the same math: `_flangeRot = RotationZ(-π/2)` (`V2:src/Robots/Kinematics/OffsetWristKinematics.cs:13`), FK `t[5] *= _flangeRot` (`:156-159`). Joints are wrapped to [-π, π].

### 5.3 Joint-angle representation and UR DH
* **Radians, identical to the UR controller's joint values.** There is no offset and no sign flip:
  * `DefaultSign` is all 1.
  * `DegreeToRadian` is a plain `deg·π/180` (`V1:src/Robots/RobotArms/RobotUR.cs:13`).
  * The URScript post-processor writes `movej([j0..j5], ...)` with the joint values directly (`V1:src/Robots/PostProcessors/URScriptPostProcessor.cs:106-108`; `V2:src/Robots/Manufacturers/UR/UrScript.cs:124-126`).

  So RTDE `actual_q` can be used directly as `JointTarget.Joints`.
* **DH.** Standard DH with `DefaultAlpha = [π/2, 0, 0, π/2, −π/2, 0]` and `DefaultTheta = [0, −π/2, 0, −π/2, 0, 0]`. Theta is used **only** for the start/display pose: `SetStartPlanes` builds `new JointTarget(thetas)` (`V1:src/Robots/RobotArms/RobotArm.cs:10-19`; `V2:src/Robots/RobotArms/RobotArm.cs:12-21`). XML `a` is negative for UR (a2 = -612, a3 = -572.3).
* `Target.Default = new JointTarget([0, π/2, 0, 0, 0, 0])` (`V1:src/Robots/Targets/Target.cs:7`; `V2:src/Robots/Targets/Target.cs:19`). This is not a sensible UR home pose. Use your own joints.

---

## 6. Target properties: Tool, Frame, Speed, Zone (base class renamed)

* **Base class:** V1 `public abstract class TargetAttribute` (`V1:src/Robots/TargetAttributes/TargetAttribute.cs:3`; Name, HasName, `CloneWithName<T>` :30). V2 `public abstract class TargetProperty` (`V2:src/Robots/TargetAttributes/TargetProperty.cs:3`; same members plus protected Check* helpers).
* **Not BC.** Any compiled reference to `TargetAttribute`, including reading `tool.Name`, `speed.Name` or `frame.Name`, gives a TLE on V2. Read `Name` through reflection: `obj.GetType().GetProperty("Name")`.

### Tool
| | V1 `src/Robots/TargetAttributes/Tool.cs` | V2 |
|---|---|---|
| `static Tool Default` | :7 | :7 |
| `Plane Tcp`, `double Weight`, `Point3d Centroid`, `Mesh Mesh` | :9-12 | :9-12 (BC) |
| `Mesh CollisionMesh` | none | :13 |
| `bool UseController`, `int? Number` | :17, :22 | :18, :23 (BC) |
| ctor | `Tool(Plane tcp, string name = "DefaultTool", double weight = 0, Point3d? centroid = null, Mesh? mesh = null, IList<Plane>? calibrationPlanes = null, bool useController = false, int? number = null)` :24 | `Tool(Plane tcp, string name = "DefaultTool", double weight = 0, Point3d? centroid = null, Mesh? mesh = null, IReadOnlyList<Plane>? calibrationPlanes = null, bool useController = false, int? number = null, Mesh? collisionMesh = null)` :25. Validates that tcp is valid and weight ≥ 0 |

The ctor is **not BC**. Use reflection or `FileIO.LoadTool` (BC). Weight is in kg; Centroid is in the tool's coordinates (mm).

### Frame
| | V1 `src/Robots/TargetAttributes/Frame.cs` | V2 |
|---|---|---|
| ctor `Frame(Plane plane, int coupledMechanism = -1, int coupledMechanicalGroup = -1, string? name = null, bool useController = false, int? number = null)` | :31 | :28 (validates). **BC** |
| `Plane` | `ref Plane Plane => ref _plane` :14 | `Plane Plane {get;}` :13 |
| `Default`, `CoupledMechanism`, `CoupledMechanicalGroup`, `UseController`, `Number`, `IsCoupled` | :7, :15-29 | :7, :14-26 (BC) |
| `ShallowClone()` | :44 | removed |

`Frame.Plane` is **not BC** because the getter return type changed from `Plane&` to `Plane`. Fallbacks:
1. `PropertyInfo.GetValue`. This works for V2. For a V1 ref-return getter on .NET Core it is believed to work and returns a boxed Plane; on .NET Framework it throws NotSupportedException. **Unverified.**
2. Read the backing field: `_plane` in V1, `<Plane>k__BackingField` in V2.

### Speed
* V1 `Speed(double translation = 100, double rotationSpeed = PI, double translationExternal = 5000, double rotationExternal = PI*6, string? name = null)` (`V1:src/Robots/TargetAttributes/Speed.cs:5`). Properties TranslationSpeed, RotationSpeed, TranslationExternal, RotationExternal, TranslationAccel (= 1000), AxisAccel (= π) and Time all have `{get;set;}`.
* V2 `Speed(double translation = 100, double rotationSpeed = PI, double translationExternal = 5000, double rotationExternal = PI*6, string? name = null, double translationAccel = 2500, double axisAccel = 4*PI, double time = 0)` (`V2:src/Robots/TargetAttributes/Speed.cs:5-13`). Properties are `{get;init;}` with validation, and the default accelerations changed.
* ctor and setters are **not BC**; getters are BC.
* Units: mm/s and rad/s. Robots converts them to URScript `a`/`v` in metres.

### Zone
* `Zone(double distance, double? rotation = null, double? rotationExternal = null, string? name = null)` in both (`V1:src/Robots/TargetAttributes/Zone.cs:5`, `V2:src/Robots/TargetAttributes/Zone.cs:5`). **The ctor is BC.**
* Getters `Distance`, `Rotation`, `RotationExternal` and `IsFlyBy` are BC. The setters are `set` in V1 and `init` in V2, so they are not BC.

---

## 7. Commands

The base `Command` is in namespace `Robots`; concrete commands are in `Robots.Commands`, in both versions.

| Type | V1 | V2 | BC? |
|---|---|---|---|
| `abstract class Command` | `(string? name = null) : TargetAttribute` `V1:src/Robots/Commands/Command.cs:4`; `Default` :6; `bool RunBefore {get;set;}` :14 | `(string? name = null, bool runBefore = false) : TargetProperty` `V2:src/Robots/Commands/Command.cs:3`; `Default` :5; `RunBefore {get;init;}` :6 | type yes; RunBefore getter yes, setter **no** |
| `SetDO` | `SetDO(int @do, bool value)` `V1:src/Robots/Commands/SetDO.cs:3` (DO, Value) | `SetDO(int @do, bool value, bool runBefore = false)` `V2:src/Robots/Commands/SetDO.cs:3` | **no** |
| `Wait` | `Wait(double seconds)` `V1:.../Wait.cs:3` (Seconds) | `Wait(double seconds, bool runBefore = false)` `V2:.../Wait.cs:3` | **no** |
| `Custom` | `Custom(string name = "CustomCommand", Manufacturers manufacturer = Manufacturers.All, string? command = null, string? declaration = null)` :9; `AddCommand(Manufacturers, string?, string?)` :14 | same + `bool runBefore = false` `V2:.../Custom.cs:8`; adds TryGetCommand/TryGetDeclaration | **no** (and the `All` default value differs, §4.5) |
| `Group` | `Group()` :9, `Group(IEnumerable<Command>)` :11; `: IList<Command>` with Add/AddRange (:28, :36) | `Group(IReadOnlyList<Command>) : IReadOnlyList<Command>` :5, `Group()` :9; immutable, no Add | `Group()` yes; others **no** |
| `Message` | `Message(string message)` (no public text property) | `Message(string text, bool runBefore = false)`, `Text` | **no** |
| `PulseDO` | `(int @do, double length = 0.2)` | `(int, double = 0.2, bool runBefore = false)`, `Length` | **no** |
| `SetAO` | `(int ao, double value)` | `(int, double, bool runBefore = false)` | **no** |
| `WaitDI` | `(int di, bool value = true)` | `(int, bool = true, bool runBefore = false)` | **no** |
| `Stop` | `Stop()` | `Stop(bool runBefore = false)` | **no** |
| `SpeedProportionalAO` | none | new | V2 only |

* The DO index is an index into the system's `IO.DO` names, unless `UseControllerNumbering` is set.
* A custom URScript line is `new Custom("name", Manufacturers.UR, "set_tool_digital_out(0, True)")`. Construct it via reflection.

---

## 8. Targets, Toolpaths, Program

### 8.1 Target base
| | V1 `src/Robots/Targets/Target.cs` | V2 |
|---|---|---|
| declaration | `abstract class Target(Tool?, Speed?, Zone?, Command?, Frame?, IEnumerable<double>? external) : IToolpath` :5 | `abstract class Target : IToolpath` with `protected Target(Tool?, Speed?, Zone?, Command?, Frame?, double[]? external, string[]? externalCustom)` :5-7 |
| `Tool`, `Frame`, `Speed`, `Zone`, `Command` | `{get;set;}` :9-13 | `{get;init;}` :21-25. Getters BC, setters **no** |
| `double[] External`, `string[]? ExternalCustom` | `{get;set;}` :14-15 | `{get;init;}` :26-27 |
| `Targets` | `IEnumerable<Target>` :17 | `IReadOnlyList<Target>` :29. **no** |
| `AppendCommand(Command)` :19, `ShallowClone()` :41 | present | removed (V2 has `WithExternal`/`WithExternalCustom`) |

### 8.2 JointTarget / CartesianTarget
* **JointTarget** (`src/Robots/Targets/JointTarget.cs`):
  * V1 `JointTarget(double[] joints, Tool? tool = null, Speed? speed = null, Zone? zone = null, Command? command = null, Frame? frame = null, IEnumerable<double>? external = null)` :10, and `JointTarget(double[] joints, Target target, IEnumerable<double>? external = null)` :19. `double[] Joints {get;set;}` :8. V1 silently resizes the array to 6 unless it has 6 or 7 values. Static `Lerp`, `GetAbsoluteJoint` and `GetAbsoluteJoints` are at :22, :36, :45.
  * V2 `JointTarget(double[] joints, Tool? = null, Speed? = null, Zone? = null, Command? = null, Frame? = null, double[]? external = null, string[]? externalCustom = null)` :10, and `JointTarget(double[] joints, Target target, double[]? external = null)` :24. `Joints {get; init;}` with finite-value validation and no resize :8.
  * **Both ctors are not BC. The `Joints` getter is BC.**
* **CartesianTarget** (`src/Robots/Targets/CartesianTarget.cs`):
  * V1 primary ctor `CartesianTarget(Plane plane, RobotConfigurations? configuration = null, Motions motion = Motions.Joint, Tool? tool = null, Speed? speed = null, Zone? zone = null, Command? command = null, Frame? frame = null, IEnumerable<double>? external = null)` :9, and `CartesianTarget(Plane plane, Target target, RobotConfigurations? configuration = null, Motions motion = Motions.Joint, IEnumerable<double>? external = null)` :16. `Plane`, `Configuration` and `Motion` have `{get;set;}` :12-14.
  * V2: same first ctor but `double[]? external = null, string[]? externalCustom = null` :9, and `(Plane, Target, RobotConfigurations? = null, Motions = Joint, double[]? external = null)` :16. Properties are `init` with validation :12-14.
  * **Ctors are not BC. Getters `Plane`, `Configuration` and `Motion` are BC.**
* `ExternalAxes` static helpers are public in V2 only (`V2:src/Robots/Targets/ExternalAxes.cs`).

### 8.3 IToolpath / SimpleToolpath
* V1 `interface IToolpath { IEnumerable<Target> Targets {get;} IToolpath ShallowClone(List<Target>? targets = null); }` (`V1:src/Robots/Targets/Toolpath.cs:5`).
* V1 `SimpleToolpath : IToolpath, IEnumerable<Target>` (:11) has `SimpleToolpath()` :16, `SimpleToolpath(IEnumerable<IToolpath>)` :18, `Add(Target)` :23 and `ShallowClone` :31.
* V2 `interface IToolpath { IReadOnlyList<Target> Targets {get;} }` (`V2:src/Robots/Targets/Toolpath.cs:5`), without ShallowClone.
* V2 `SimpleToolpath : IToolpath, IReadOnlyList<Target>` has `()` :18, `(params Target[])` :23, `(IReadOnlyList<Target>)` :28 and `(IReadOnlyList<IToolpath>)` :33. It has **no Add**.
* **Not BC**: implementing `IToolpath` in DDU breaks, and so do `Add` and the list ctors.
* Fallback: a `Target` *is* an `IToolpath` in both versions, so pass a `List<IToolpath>` of targets straight to the Program ctor. Do not implement `IToolpath` yourself.

### 8.4 Program (namespace `Robots`)
| Member | V1 `src/Robots/Program/Program.cs` | V2 | BC? |
|---|---|---|---|
| `IProgram` (Name, RobotSystem, Code, HasSimulation, MultiFileIndices, Save) | :7-15; `List<int> MultiFileIndices` | :7-15; `IReadOnlyList<int>` | interface type yes; `MultiFileIndices` **no** |
| `static bool IsValidIdentifier(string name, out string error)` (≤ 32 chars, starts with a letter, `[A-Z0-9_]`) | :20 | present | yes |
| `string Name`, `RobotSystem RobotSystem` | :56-57 | :67-68 | yes |
| `Targets` | `List<SystemTarget>` :58 | `IReadOnlyList<SystemTarget>` :69 | **no** |
| `MultiFileIndices`, `Attributes`, `InitCommands` | `List<int>`, `List<TargetAttribute>`, `List<Command>` :59-61 | `IReadOnlyList<int>`, `IReadOnlyList<TargetProperty>`, `IReadOnlyList<Command>` :70-72 | **no** |
| `Warnings`, `Errors` | `List<string>` :62-63 | `IReadOnlyList<string>` :73-74 | **no**; read as `IEnumerable<string>` via reflection |
| `List<List<List<string>>>? Code` (`[file][group][line]`; for UR `Code[0][0]` is the URScript lines) | :64 | :75 | yes |
| `double Duration` | :65 | :76 | yes |
| `IMeshPoser? MeshPoser {get;set;}` | :67 | :79 | yes |
| `SimulationPose CurrentSimulationPose` | :68 | :80 | yes |
| `bool HasSimulation` | :71 | :83 | yes |
| **ctor** | `Program(string name, RobotSystem robotSystem, IEnumerable<IToolpath> toolpaths, Commands.Group? initCommands = null, IEnumerable<int>? multiFileIndices = null, double stepSize = 1.0)` :73 | `Program(string name, RobotSystem robotSystem, IReadOnlyList<IToolpath> toolpaths, Commands.Group? initCommands = null, IReadOnlyList<int>? multiFileIndices = null, double stepSize = 1.0)` :85; preflight plus `ProgramMotionPlanner` :97-121 | **no** |
| `IProgram CustomCode(List<List<List<string>>>)` | :187 | (not re-checked) | unverified |
| `void Animate(double time, bool isNormalized = true)` | :189-203 | :317-333 | yes (pass both args) |
| `CheckCollisions(...)` | `IEnumerable<int>?` :205 | `IReadOnlyList<int>?` :335 | **no** |
| `void Save(string folder)` | :210 | :345 (via PostProcessor) | yes |

* **SystemTarget** (`src/Robots/Program/CellTarget.cs:5`):
  * `ProgramTargets` is `List<ProgramTarget>` (V1 :7) vs `IReadOnlyList<ProgramTarget>` (V2 :7). **Not BC.**
  * `Index`, `TotalTime`, `DeltaTime`, `Planes` and `Joints` (:8-14) are BC.
* **ProgramTarget:**
  * `Commands` is `List<Command>` (V1 :14) vs `IReadOnlyList<Command>` (V2 :16). **Not BC.**
  * `Target`, `Group`, `Index`, `IsJointMotion`, `WorldPlane`, `Kinematics`, `Plane` and `ForcedConfiguration` are in both.
  * `ShallowClone`, `GetPrevPlane` and `Lerp` are public only in V1.
* **SimulationPose** (`src/Robots/Program/Simulation.cs:6`):
  * ctor `(List<KinematicSolution>, int)` (V1) vs `(IReadOnlyList<KinematicSolution>, int)` (V2).
  * `Kinematics` is `List<KinematicSolution>` (V1 :8) vs `IReadOnlyList<KinematicSolution>` (V2 :8). **Not BC.**
  * `TargetIndex`, `CurrentTime` and `GetLastPlane(int)` (:9-11) are BC.

---

## 9. Mesh posing and drawing

* **IMeshPoser.** V1 `interface IMeshPoser { void Pose(List<KinematicSolution> solutions, Tool[] tools); }` (`V1:src/Robots/Visualization/MeshPoser.cs:3-6`) plus extension `Pose(this IMeshPoser, List<KinematicSolution>, SystemTarget)` (:8-15). V2 `void Pose(IReadOnlyList<KinematicSolution>, Tool[])` (`V2:src/Robots/Visualization/MeshPoser.cs:5`) plus a C# 14 extension block (:8-18). **Do not implement `IMeshPoser` in DDU**: the interface method differs, so the class would fail to load on the other version.
* **RhinoMeshPoser** (`src/Robots/Visualization/RhinoMeshPoser.cs`):
  * V1 `static List<Mesh> Pose(RobotSystem robot, List<KinematicSolution> solutions, IList<Target> targets)` :7; `List<Mesh> Meshes` :17; ctor `RhinoMeshPoser(RobotSystem robot)` :21; `Pose(List<KinematicSolution>, Tool[])` :29.
  * V2 `static Mesh[] Pose(RobotSystem, IReadOnlyList<KinematicSolution>, IReadOnlyList<Target>)` :7; `Mesh[] Meshes` :17; ctor `(RobotSystem)` :23; `Pose(IReadOnlyList<KinematicSolution>, Tool[])` :36.
  * **Only the ctor is BC.** Read `Meshes` as `IEnumerable<Mesh>` via reflection. Invoke the static `Pose` via reflection, passing `List<KinematicSolution>` and `List<Target>` (these satisfy both signatures) and reading the result as `IEnumerable<Mesh>`.
* **The posing algorithm, identical in both** (`V1:src/Robots/Visualization/RhinoMeshPoser.cs:29-55`; `V2:...:47-66`):
  ```
  for i in 0 .. planes.Length-2:            // base + 6 links for UR (planes has 8 entries)
      mesh_i = defaultMeshes[i].Duplicate(); mesh_i.Transform(Transform.PlaneToPlane(defaultPlanes[i], planes[i]))
  toolMesh = tool.Mesh.Duplicate(); toolMesh.Transform(planes[^2].ToTransform())   // flange plane
  ```
  * `defaultPlanes` = `[WorldXY, Joint[0..5].Plane]` and `defaultMeshes` = `[BaseMesh, Joint[0..5].Mesh]` (§4.4). `planes` = `KinematicSolution.Planes`.
  * V2's `PlaneToPlane` helper is `to.ToTransform() * from.ToInverseTransform()` (`V2:src/Robots/Geometry/GeometryUtil.cs:472-475`), which is equivalent to RhinoCommon `Transform.PlaneToPlane`.
  * **For DDU, re-implement these ~10 lines yourself** using BC members only: `Robot` (reflection), `Robot.BaseMesh`, `Robot.Joints[i].Plane/.Mesh`, `KinematicSolution.Planes` and `Tool.Mesh`. This gives the same picture as Robots in both versions.
* **"PoseMeshes" / "DisplayGeometry".** `PoseMeshes` exists only as a private method in `V2:src/Robots/Program/Collision.cs:171,178`. `DisplayGeometry` does not exist in either version.
* **How Robots draws:**
  * **Program Simulation** sets `p.MeshPoser ??= new RhinoMeshPoser(p.RobotSystem); p.Animate(_time, false); ... DA.SetDataList(0, ((RhinoMeshPoser)p.MeshPoser).Meshes)` (`V1:src/Robots.Grasshopper/Program/Simulation.cs:73-94`; V2 `if (p.MeshPoser is not RhinoMeshPoser meshPoser) ...`, `V2:src/Robots.Grasshopper/Program/Simulation.cs:62-85`). Playback re-expires the solution from a timer (DateTime delta × Speed).
  * There is **no custom DrawViewport code**. The robot is the Grasshopper default preview of the "System meshes" output.
  * The only custom draw is `GH_RobotSystem.DrawViewportMeshes` → `args.Pipeline.DrawMeshShaded(Value.DisplayMesh, args.Material)` (`V1:src/Robots.Grasshopper/Goos/GH_RobotSystem.cs:44`; `V2:...:12`).
  * For a live robot in DDU, either output the posed meshes, or override `DrawViewportMeshes` and call `args.Display.DrawMeshShaded(mesh, material)` for each posed mesh (plus a `ClippingBox` override). Alternatively use a `Rhino.Display.DisplayConduit` for drawing that is independent of solutions.
* **Kinematics component** (`RobotSystem/Kinematics.cs`):
  * V1 `:31-83` calls `robotSystem.Kinematics(targets, prevJoints)` and caches the previous solution per system. On "Target out of reach." it reuses the previous solution. It calls `RhinoMeshPoser.Pose(robotSystem, kinematics, targets)` when M is true.
  * V2 `:37-71` caches per (RobotSystem, Iteration). Errors are thrown and shown as component errors. It makes the same Pose call.

---

## 10. Remote UR

* **`IRemote`** (both `src/Robots/Remotes/IRemote.cs:3-10`): `List<string> Log`, `string? IP {get;set;}`, `Upload(IProgram)`, `Pause()`, `Play()`. V2 adds `IRemoteNotifier { Action? Update }` (:12-15).
* **`RemoteUR : IRemote`** (V1 `src/Robots/Remotes/RemoteUR.cs:12`; V2 `src/Robots/Manufacturers/UR/RemoteUR.cs:14`). Methods `Pause()`, `Play()`, `Upload(IProgram)` and `Send(string message)` are BC.
  * **`IP` getter:** V1 `throw new NotImplementedException()` (`V1:...RemoteUR.cs:18`). V2 returns the stored value (`:18`). Never read `IP` on V1.
  * **`IP` setter:**
    * `null` is ignored in V1 and clears the backend in V2.
    * `sftp://user:pass@ip/path` → SFTP backend (`new User(value)`, `V1:...:26-27`).
    * Anything else → secondary-client backend. V1 falls back on *any* exception (`:31`); V2 only on `UriFormatException` (`V2:...:36`).
  * **No IP set:** V1 logs "Error: IP not set." (`:64`). V2 **throws** `InvalidOperationException("IP is not set.")` (`V2:...:53`).
  * `Log` is newest-first with a timestamp (V1 `:36`, V2 `:43`).
* **Secondary-client backend, port 30002** (`V1:src/Robots/Remotes/RemoteURPrimaryClient.cs:6-58` class `RemoteURSecondaryClient`, `const int _secondaryPort = 30002` :8; `V2:...RemoteUR.cs:132-184`, :134):
  * Upload sends `string.Join("\n", program.Code[0][0])` (V1 :20, V2 :146) over a new `TcpClient` per send, ASCII with a trailing `\n`.
  * Pause sends `"pause program"` and Play sends `"resume program"` (V1 :24-25, V2 :150-151).
  * It **never reads anything back.**
* **SFTP + dashboard backend, port 29999** (`V1:src/Robots/Remotes/RemoteURFtp.cs:8`, `V2:...RemoteUR.cs:63`):
  * Upload sends the `.urp` over SSH.NET `SftpClient` (port 22, 5 s timeout; `V1:src/Robots/Remotes/Ftp.cs:13,25`), then sends `load {ProgramsDir}/{name}.urp` to the dashboard (V1 :24, V2 :79). Pause sends `"pause"` and Play sends `"play"`.
  * It reads the dashboard greeting and the reply into Log.
  * User defaults are `root` / `easybot` / `/programs` (`src/Robots/Remotes/User.cs:6-8`, both).
* **Port 30003:** `[Obsolete] class URRealTime` (`V1:src/Robots/Remotes/URRealTime.cs:8`, ctor `(string IP)` :18, `UpdateFeedback()` :24, `Send` :32, `FeedbackType` :114). It was **removed in V2**.
* **RTDE, port 30004: `URRealTimeDataExchange : IDisposable`**
  * V1 `src/Robots/Remotes/URRealTimeDataExchange.cs`:
    * `VariableType` :7 and `VariableOutput` :15 are classes. VariableOutput has `Name`, internal `TypeCode Type` and `double[] Values`.
    * `static IEnumerable<VariableType> GetAllVariables()` :49.
    * `VariableOutput[] Outputs` :104 and `List<string> Log` :105.
    * ctor **`(string IP, IList<string> variables)`** :107. It connects to port 30004, waits 1 s, then sends the output setup and start. No frequency field is sent, so it presumably uses protocol v1 (inferred, **unverified**).
    * `ReadOutputs()` :125 drains the buffered packets and parses the last one. `Dispose()` :153.
  * V2 `src/Robots/Manufacturers/UR/URRealTimeDataExchange.cs`:
    * `record VariableType(string Name, string Type, string Comment, string Version = "1")` :8.
    * `record VariableOutput(string Name, RtdeType Type, double[] Values)` :10.
    * `enum RtdeType { Bool, U8, U32, U64, I32, F64 }` :12. `GetAllVariables` :48, `VariableOutput[] Outputs` :95.
    * ctor **`(string IP, IReadOnlyList<string> variables)`** :98 (port 30004 :107). `ReadOutputs()` :116, `Dispose` :142.
  * The ctor is **not BC**: invoke via reflection with a `List<string>`. `Outputs`, `ReadOutputs`, `Dispose` and `VariableOutput.Name/.Values` getters are BC. `VariableOutput.Type` is not.
  * The variables list `URRTDE.csv` is identical in both (`diff` exit 0). It includes `timestamp`, `actual_q` (rad), `actual_qd`, `actual_TCP_pose` (m + axis-angle; convert with `SystemUR.NumbersToPlane`, BC), `robot_mode`, `actual_digital_output_bits` and `runtime_state`.
* **Grasshopper "Remote" component** (V1 `Program/Remote.cs`; V2 `Program/Remote.cs:35-65`): only IP, Upload, Play, Pause and Log output. **Robots reads no robot state in Grasshopper in either version.** V2 throws `NotSupportedException` if `RobotSystem.Remote` is null.
* **Recommendation for DDU:** implement its own RTDE (30004, protocol v2 with frequency) and dashboard (29999) clients. They are small, version-independent and do not depend on Robots internals. Use Robots only for kinematics, meshes and URScript generation. If you reuse `URRealTimeDataExchange`, invoke the ctor via reflection. URScript sent to 30002 replaces the running program on the controller; the robot must be in Remote Control mode on e-Series. That is general UR behaviour and is not in the Robots source.

---

## 11. Grasshopper side (Robots.gha = assembly `Robots.Grasshopper`)

Namespaces are `Robots.Grasshopper` and `Robots.Grasshopper.Commands` in both. The plug-in info is `RobotsInfo`, Id `0c4dd17f-db66-4895-9565-412eb167503f`, Name "Robots" (`V1:src/Robots.Grasshopper/RobotsInfo.cs:28`, `V2:...:27`). The category is "Robots" with subcategories Components, Commands, Parameters and Utility.

### 11.1 Goo types
| Goo | V1 (`Goos/*.cs`) | V2 (`Goos/*.cs`, base `Goo<T,TGoo> : GH_Goo<T>`, `V2:src/Robots.Grasshopper/Goos/GH_Goos.cs:5`) |
|---|---|---|
| GH_RobotSystem | `: GH_Goo<RobotSystem>, IGH_PreviewData`; ctors `()`, `(GH_RobotSystem)`, `(RobotSystem)` (`GH_RobotSystem.cs:6-10`) | `GH_RobotSystem() : Goo<RobotSystem,GH_RobotSystem>("Robot System"), IGH_PreviewData` (`GH_RobotSystem.cs:5`). **Parameterless ctor only** |
| GH_Target | `GH_Goo<Target>`; `()` (= Target.Default), `(GH_Target)`, `(Target)` (`GH_Target.cs:6-10`); CastFrom Target, GH_Point, GH_Plane, GH_String "j1,…,j6" | `GH_Target()`; same CastFrom set |
| GH_Tool, GH_Frame, GH_Speed, GH_Zone, GH_Joints (`GH_Goo<double[]>`), GH_Toolpath (`GH_Goo<IToolpath>`), GH_Program (`GH_Goo<IProgram>`), GH_PostProcessor, GH_Command | `()` plus `(T native)` ctors | **only `()`**, except `GH_Command()` + `GH_Command(Command)` (`GH_Goos.cs:64`). Sealed GH_PostProcessor (:69) and GH_Program (:74) |

Version-safe usage:
* **Reading.** Take the input as `IGH_Goo` (generic param) and cast to the Grasshopper generic, e.g. `goo is GH_Goo<RobotSystem> g ? g.Value : null`. `GH_Goo<T>` lives in Grasshopper.dll and is the base in both versions, so this cast does not touch Robots.gha at all. `.Value` is `GH_Goo<T>.Value` in both.
* **Writing.** Either set the native object on a Robots parameter (see 11.2), or create a goo with the **parameterless** ctor and fill it.
  * Preferred: `var g = new GH_Target(); g.CastFrom(target);`. In V2, `CastFrom(T)` calls `SetValue` → `Validate` (`V2:src/Robots.Grasshopper/Goos/GH_Goos.cs:40-46, 58`). In V1, each goo's `CastFrom` accepts the native type.
  * Also possible: `g.Value = target`. The public `GH_Goo<T>.Value` setter works in both but skips V2's `Validate`.
  * Avoid the `(T native)` ctors, which do not exist in V2 (MME).
* Wrapping in `GH_ObjectWrapper` and relying on Robots inputs to unwrap it is **unverified**. Prefer real Robots parameter types for outputs.

### 11.2 Parameters (same class names and GUIDs in both)
V1 has one file per parameter in `src/Robots.Grasshopper/Parameters/`. V2 has all of them in `V2:src/Robots.Grasshopper/Parameters/Parameters.cs:3-65`, with base classes `Param<T,TGoo>` / `PersistentParam<T,TGoo>` / `PreviewParam<T,TGoo>` (`V2:src/Robots.Grasshopper/Param.cs:7, 47, 63`). All have public parameterless ctors, so `new TargetParameter()` is BC.

| Class | GUID | V1 base | V2 base |
|---|---|---|---|
| RobotSystemParameter | 3DBDF573-248C-44B5-8D46-184657A56BCB | GH_Param, IGH_PreviewObject | PreviewParam |
| TargetParameter | BEB590A9-905E-42ED-AB08-3E999EA94553 | GH_PersistentParam | **Param (non-persistent)** |
| ToolParameter | 073A02A6-2166-4387-9482-2EE3282E9209 | persistent | **Param** |
| ProgramParameter | 9C4F1BB6-5FA2-44DA-B7EA-421AF31DA054 | GH_Param | Param |
| FrameParameter | 6A012ECB-D161-4F93-BB60-D03391DF1A7C | persistent | PersistentParam |
| JointsParameter | 2A47BF40-61D3-46D2-AA32-AF794C2F240B | persistent | PersistentParam |
| SpeedParameter | 0B329813-13A0-48C4-B89A-65F289A4FF28 | persistent | PersistentParam |
| ZoneParameter | 458855D3-F671-4A50-BDA1-6AD3B7A5EC70 | persistent | PersistentParam |
| CommandParameter | F5865990-90F3-4736-9AFF-4DD9ECEDA799 | persistent | **Param** |
| ToolpathParameter | 715AEDCE-14E8-400B-A226-9806FC3CB7B3 | persistent | **Param** |
| PostProcessorParameter | 12E20F7A-82C9-400C-BBEE-C6BA46B78046 | GH_Param | Param |

* V2 `PreferredCast` accepts the native `T` directly (`V2:src/Robots.Grasshopper/Param.cs:34-35`). V1 goes through each goo's `CastFrom`, which accepts the native type. So `DA.SetData(i, nativeTarget)` on a `TargetParameter` output works in both (V1 by reading; not run).
* Display names changed from V1 "Target parameter" (`V1:.../TargetParameter.cs:5`) to V2 `"{nickname} Parameter"` (`V2:src/Robots.Grasshopper/Param.cs:12`).

### 11.3 Main components
| Component | V1 name / nickname / GUID / file | V2 name / GUID / file | Notes |
|---|---|---|---|
| Load robot system | "Load robot system" / LoadRobot / **7722D7E3-98DE-49B5-9B1D-E0D1B938B4A7** (`RobotSystem/LoadRobotSystem.cs:10-12`). Inputs Name (N, text), Base (P, WorldXY), PostProcessor (Ps, optional); output R. Calls `FileIO.LoadRobotSystem(name, basePlane, true, postProcessor)` :46 | "Load Robot System", same GUID (`RobotSystem/LoadRobotSystem.cs:5-9`); `FileIO.LoadRobotSystem(DA.Get<string>(0), DA.Get<Plane>(1), postProcessor: ...)` :34 | GUID stable |
| Create target | "Create target" / Target / **BC68DC2C-EED6-4717-9F49-80A2B21B75B6** (`Target/CreateTarget.cs:13-32`). Variable inputs Target, Joints, Plane, RobConf (Cf), Motion, Tool, Speed, Zone, Command, Frame, External | "Create Target" / **7DBB445D-C659-4A1E-A69B-185B2C7B9D18** (`ComponentIds.cs:5-15`, `Target/CreateTarget.cs:8-14`; inputs `Target/TargetInputs.cs:27-37`, "RobConf" renamed "Configuration"). The old GUID becomes hidden obsolete `ObsoleteCreateTarget` (`Obsolete/CreateTarget.cs:6-11`) | **GUID changed** |
| Deconstruct target | "Deconstruct target" / DeTarget / **3252D880-59F9-4C9A-8A92-A6CD4C0BA591** (`Target/DeconstructTarget.cs:9-25`) | "Deconstruct Target" / **75EE3337-2E99-42CF-96DB-3A6E2AFDD141** (`Target/DeconstructTarget.cs:6-12`, outputs `Target/TargetOutputs.cs:14-27`); old one obsolete (`Obsolete/DeconstructTarget.cs`) | **GUID changed** |
| Create tool | "Create tool" / Tool / E59E634B-7AD5-4682-B2C1-F18B73AE05C6 (`Target/CreateTool.cs:8-10`). Inputs Name (default "DefaultGHTool"), TCP, Calibration, Weight, Centroid, Mesh; `new Tool(tcp, name, weight, centroid, mesh, planes)` :50 | "Create Tool", same GUID (`Target/CreateTool.cs:5-10`, call :33) | stable |
| Deconstruct tool | none | new, 55B259ED-4349-4024-A50B-688A7679B50B (`Target/DeconstructTool.cs`) | V2 only |
| Create program | "Create program" / Program / 7E7D6476-7667-493E-8BCD-88244BB16138 (`Program/CreateProgramVariable.cs:10-12`). Inputs Name, Robot system, Targets (ToolpathParameter list, variable), Init commands, Multi-file indices, Step size; outputs Program, Code, Duration, Warnings, Errors. Ctor call :125 | "Create Program", same GUID (`Program/CreateProgramVariable.cs:5-11`) | stable |
| Program simulation | "Program simulation" / Sim / 6CE35140-A625-4686-B8B3-B734D9A36CFC (`Program/Simulation.cs:14-17`). Inputs Program, Time, Normalized; outputs System meshes, Joint rotations, Plane, Index, Time, Program, Errors | "Program Simulation", same GUID (`Program/Simulation.cs:4-9`) | stable |
| Remote | "Remote connection" / Remote / 19A5E3A3-E2BC-4798-8C54-13873FD2973A (`Program/Remote.cs:7-9`) | "Remote Connection", same GUID (`Program/Remote.cs:3-8`) | stable |
| Kinematics | "Kinematics" / K / EFDA05EB-B281-4703-9C9E-B5F98A9B2E1D | same | stable |
| Others (same GUID in both) | Load tool 542AA5FD-4F02-4EE5-A2A0-02B0FAC8777F; Load frame 71C2364B-BC32-48E7-9049-406EF7059381; Create frame 467237C8-08F5-4104-A553-8814AACAFE51; Create speed 2849CAC0-4006-4531-A2A3-A37CD7E31031; Deconstruct toolpath 78AC97C6-AA8E-4048-88E7-5EEFF1F8686C; Save program 1DE69EAA-AA4C-44F2-8748-F19B041F8F58; Check collisions 2848F557-8DF4-415A-800B-261E782E92F8; Custom code FF997511-4A84-4426-AB62-AF94D19FF58F; Deconstruct program targets B78BF8E5-D5F2-4DE6-8589-26E069BA3D5B; DegreesToRadians C10B3A17-5C19-4805-ACCF-839B85C4D21C; FromPlane 03353E74-E816-4E0A-AF9A-8AFB4C111D0B; GetPlane F271BD0B-7249-4647-B273-577D8EA6328F; LibraryParam 5DD377EC-F6AF-43F8-8E92-FC6669013E61; ConfigParam 0381B555-BF9C-4D68-8E5C-10B2FCB16F30; Simple trail 20F09C83-25A5-453B-B0C9-673CD784A52F; commands SetDO C2F263E3-BF97-4E48-B2CB-42D3A5FE6190, Wait 5E7BA355-7EAC-4A5D-B736-286043AB0A45, Custom 713A6DF0-…, Group 17485955-…, Message CFAABB24-…, PulseDO 3CBDCD59-…, SetAO CAA1A764-…, Stop 80E4E1AD-…, WaitDI 8A930C8F-… | | V2 `ComponentIds.cs:5-15` keeps CreateProgram, CreateSpeed and CustomCommand. `Obsolete/UpgradeObjects.cs` maps legacy to new |

* To place Robots components programmatically, use `Grasshopper.Instances.ComponentServer.EmitObject(guid)`. For Create/Deconstruct Target, try the V2 GUID first and fall back to the V1 GUID (or look up by name).
* V2 base `Component(name, [nickname], description, subcategory, id, exposure)` is at `V2:src/Robots.Grasshopper/Component.cs:8-26`.

---

## 12. Breaking differences 1.9.0 → 2.4.6 and suggested fallbacks

Compile DDU against **one** version; 1.9.0 is suggested because it is the lower assembly version. Call every member below only through the fallback. Helper idea: `Invoke(object/Type, name, params (string paramName, object value)[])`. The helper picks the overload whose parameter names cover the supplied values, fills the rest with `ParameterInfo.DefaultValue` (or `Type.Missing`), passes collections as `List<T>` (which satisfies `IEnumerable<T>`, `IList<T>` and `IReadOnlyList<T>`), and unwraps `TargetInvocationException`.

| # | Item | 1.9.0 | 2.4.6 | Kind | Fallback |
|---|---|---|---|---|---|
| 1 | Cobot base class | `CobotSystem` (`V1:src/Robots/RobotSystems/CobotSystem.cs:5`) | removed; `SingleGroupSystem : IndustrialSystem` (`V2:src/Robots/RobotSystems/SingleGroupSystem.cs`) | removed / moved | Never reference either type. Treat systems as `RobotSystem`; check UR with `Manufacturer == Manufacturers.UR` or `GetType().Name == "SystemUR"` |
| 2 | `SystemUR.Robot` | `CobotSystem.Robot {get;}` :7 | `SingleGroupSystem.Robot =>` :6 | declaring type moved (TLE) | `(RobotArm)sys.GetType().GetProperty("Robot").GetValue(sys)`. Fallback: `MechanicalGroups[0].Robot` via reflection |
| 3 | `RobotSystem.Kinematics` | `(IEnumerable<Target>, IEnumerable<double[]>?)` abstract :69 | `(IReadOnlyList<Target>, IReadOnlyList<double[]?>?)` :145; throws on bad input | signature + behaviour | `GetMethod("Kinematics")` (single public overload in each version), invoke with `new List<Target>{t}` and `new List<double[]>{prev}` or null; cast result to `List<KinematicSolution>` (same return type); catch exceptions |
| 4 | `KinematicSolution.Errors` | `List<string>` :9 | `IReadOnlyList<string>` :13 | type | Reflection → `IEnumerable<string>` |
| 5 | `KinematicSolution.Deconstruct` | `out List<string>` :12 | `out IReadOnlyList<string>` :27 | signature | Don't deconstruct; read properties |
| 6 | `DefaultPose` | `(List<List<Plane>>, List<List<Mesh>>)` :14 | `(Plane[][], Mesh[][])` + CollisionMeshes :6-9 | type | Reflection → `IEnumerable`, or rebuild from `Robot.BaseMesh` + `Joints[i].Plane/Mesh` |
| 7 | `IndustrialSystem.MechanicalGroups`, `MechanicalGroup.Externals/Joints` | `List<...>` | `IReadOnlyList<...>` / arrays | type | Reflection → `IEnumerable` (not needed for UR) |
| 8 | `TargetAttribute` | base of Tool/Frame/Speed/Zone/Command (`V1:.../TargetAttribute.cs:3`) | renamed `TargetProperty` (`V2:.../TargetProperty.cs:3`) | renamed (TLE) | Never reference it; read `.Name` via `GetProperty("Name")`. `Program.Attributes` via reflection as `IEnumerable` |
| 9 | `Tool` ctor | `IList<Plane>?` calibration, 8 params :24 | `IReadOnlyList<Plane>?`, + `Mesh? collisionMesh`, 9 params :25 | signature | Reflection by param name (tcp, name, weight, centroid, mesh), defaults for the rest. Or `FileIO.LoadTool` (BC) |
| 10 | `Frame.Plane` | `ref Plane` :14 | `Plane {get;}` :13 | return type | `PropertyInfo.GetValue` (V2 OK; V1 on .NET Core believed OK, unverified) → else field `_plane` / `<Plane>k__BackingField` |
| 11 | `Frame.ShallowClone()` | :44 | removed | removed | Construct a new `Frame` (ctor is BC) |
| 12 | `Speed` ctor / setters | 5 params; `{get;set;}` | 8 params; `{get;init;}`; new defaults (accel 2500, 4π) | signature | Reflection by param name; set accel/time via ctor params (V2) or property setter (V1, `PropertyInfo.SetValue` also works for init) |
| 13 | `Zone` setters | `set` | `init` | setter signature | Use the ctor (BC) |
| 14 | `Command` ctors (`SetDO`, `Wait`, `Custom`, `PulseDO`, `SetAO`, `WaitDI`, `Stop`, `Message`) | no `runBefore` | + `bool runBefore = false` | signature | `Activator`/reflection: choose ctor with most params, fill by name, default the rest |
| 15 | `Command.RunBefore` setter | `set` | `init` | setter signature | `PropertyInfo.SetValue`, or ctor param `runBefore` (V2) |
| 16 | `Commands.Group` | `IList<Command>`, `Group(IEnumerable<Command>)`, `Add`, `AddRange` | immutable `IReadOnlyList<Command>`, `Group(IReadOnlyList<Command>)` | signature / removed | Reflection ctor with `List<Command>`; never call `Add` |
| 17 | `Custom` default manufacturer | `All` = 8 | `All` = 9 | enum value | `Enum.Parse(typeof(Manufacturers), "UR")` or pass UR explicitly |
| 18 | `Motions` enum | `Joint, Linear, Circular, Spline` | `Joint, Linear, Process` | values changed | Use only Joint/Linear (0/1); parse others by name |
| 19 | `Target` setters (Tool, Frame, Speed, Zone, Command, External, ExternalCustom) | `set` | `init` | setter signature | Create new targets with the ctor instead (reflection). `PropertyInfo.SetValue` works on init setters if needed |
| 20 | `Target.Targets` | `IEnumerable<Target>` | `IReadOnlyList<Target>` | type | Reflection → `IEnumerable<Target>` |
| 21 | `Target.AppendCommand`, `Target.ShallowClone` | present | removed | removed | Build a new target with a `Group` command |
| 22 | `JointTarget` ctors | `IEnumerable<double>? external` | `double[]? external` (+ `string[]? externalCustom`) | signature | Reflection ctor whose first param is `double[]`, by name; V1 resizes non-6/7 arrays, V2 validates |
| 23 | `CartesianTarget` ctors | `IEnumerable<double>? external` | `double[]? external, string[]? externalCustom` | signature | Reflection by name (plane, configuration, motion, tool, speed, zone, command, frame); V2 rejects `Undefined` config |
| 24 | `CartesianTarget.Plane/Configuration/Motion`, `JointTarget.Joints` setters | `set` | `init` + validation | setter signature | Getters are BC; don't use setters |
| 25 | `IToolpath` | `IEnumerable<Target> Targets` + `ShallowClone(List<Target>?)` | `IReadOnlyList<Target> Targets` only | interface changed | Do not implement `IToolpath`; pass targets (which are `IToolpath`) |
| 26 | `SimpleToolpath` | `()`, `(IEnumerable<IToolpath>)`, `Add` | `()`, `(params Target[])`, `(IReadOnlyList<Target>)`, `(IReadOnlyList<IToolpath>)`; no Add | signature / removed | Avoid it; or reflection: V2 `(IReadOnlyList<Target>)`, V1 `()` + `Add` |
| 27 | `Program` ctor | `IEnumerable<IToolpath>`, `IEnumerable<int>?` :73 | `IReadOnlyList<IToolpath>`, `IReadOnlyList<int>?` :85 | signature | Reflection: `(name, system, new List<IToolpath>(targets), null, null, stepSize)` |
| 28 | `Program.Targets/Errors/Warnings/MultiFileIndices/Attributes/InitCommands` | `List<...>` | `IReadOnlyList<...>` | type | Reflection → `IEnumerable<T>` |
| 29 | `Program.CheckCollisions` | `IEnumerable<int>?` | `IReadOnlyList<int>?` | signature | Reflection with `List<int>` |
| 30 | `SystemTarget.ProgramTargets`, `ProgramTarget.Commands`, `SimulationPose.Kinematics` | `List<...>` | `IReadOnlyList<...>` | type | Reflection → `IEnumerable` |
| 31 | `IMeshPoser.Pose` | `List<KinematicSolution>` | `IReadOnlyList<KinematicSolution>` | interface changed | Don't implement; pose meshes yourself (§9) |
| 32 | `RhinoMeshPoser.Meshes` / static `Pose` / instance `Pose` | `List<Mesh>`; `(RobotSystem, List<KS>, IList<Target>)` | `Mesh[]`; `(RobotSystem, IReadOnlyList<KS>, IReadOnlyList<Target>)` | type / signature | Reflection with `List<>` args; read result as `IEnumerable<Mesh>` |
| 33 | `FileIO.EmptyMesh` | public :12 | removed | removed | `new Mesh()` |
| 34 | `FileIO.LoadRobotSystem` defaults | none | `loadMeshes = true, postProcessor = null` | compile-time only | Always pass all 4 args (BC) |
| 35 | `OnlineLibrary` methods | `UpdateLibraryAsync`, `DownloadLibraryAsync` | `UpdateLibrary`, `DownloadLibrary`; class is `IDisposable` | renamed | Reflection: try new name, then `+ "Async"` |
| 36 | `RemoteUR.IP` getter | throws NotImplementedException | returns value | behaviour | Never read it; keep your own copy |
| 37 | `RemoteUR` with no IP | logs "Error: IP not set." | throws InvalidOperationException | behaviour | Set IP first; catch |
| 38 | `URRealTime` (30003) | `[Obsolete]` public | removed | removed | Don't use; use RTDE |
| 39 | `URRealTimeDataExchange` ctor | `(string, IList<string>)` | `(string, IReadOnlyList<string>)` | signature | Reflection with `List<string>`, or own RTDE client |
| 40 | `VariableType` / `VariableOutput` | classes; `TypeCode Type` | records; `RtdeType Type` | type | Use only `Name` / `Values` getters (BC) |
| 41 | `Robots.Geometry` namespace (CircumcentreSolver) | present | removed (internal `GeometryMath`) | removed | Don't use |
| 42 | GH goo ctors `(T native)`, `(GH_X other)` | present (all goos) | removed (only `()`; `GH_Command(Command)` kept) | removed | `new GH_X()` then `.Value = x`; or read via `GH_Goo<T>` |
| 43 | GH Create Target / Deconstruct Target GUIDs | BC68DC2C… / 3252D880… | 7DBB445D… / 75EE3337… (old ones hidden obsolete) | changed | Try new GUID, fall back to old |
| 44 | GH params Target/Tool/Command/Toolpath | persistent | non-persistent (volatile) | base class | Don't rely on persistent data in these params |
| 45 | Component/param display names | e.g. "Create target", "Target parameter" | e.g. "Create Target", "Target Parameter" | renamed | Match by GUID, not name |
| 46 | `IPostProcessor` | 1 method | + default interface members | widened | Don't implement it in DDU; pass null |
| 47 | `Manufacturers` | no Jaka; `All` = 8 | + `Jaka`; `All` = 9 | enum shift | Compare by name for anything after Igus |
| 48 | Target framework | net48 (Robots.dll also netstandard2.0) | net8.0 | runtime | DDU net8.0. Robots 1.9.0 then runs only in Rhino 8's .NET Core mode (the default) |
| 49 | XML validation | lenient | strict (§1.3); throws on invalid library | behaviour | Catch exceptions from `LoadRobotSystem` and show the message |
| 50 | InvariantCulture | set globally by RobotSystem static ctor | not set globally | behaviour | Format numbers yourself with `CultureInfo.InvariantCulture` |

**BC members (safe to call directly with either version):**
* `FileIO.List/ParseRobotSystem(string, Plane, IPostProcessor?)/LoadRobotSystem(4 args)/LoadTool/LoadFrame/LocalLibraryPath/OnlineLibraryPath`.
* `RobotSystem.Name/Controller/Manufacturer/IO/BasePlane/DisplayMesh/DefaultPose (getter)/Remote/RobotJointCount/DegreeToRadian/PlaneToNumbers/NumbersToPlane`.
* `Mechanism.*` (§4.6), including `Kinematics(Target, double[]?, Plane?)`, and `Joint.*`.
* `KinematicSolution.Joints/Planes/Configuration`.
* `Tool.Default/Tcp/Weight/Centroid/Mesh/UseController/Number`.
* `Frame` ctor, `Zone` ctor, all property getters of Speed, Zone, Target, JointTarget and CartesianTarget.
* `Program.Name/RobotSystem/Code/Duration/MeshPoser/CurrentSimulationPose/HasSimulation/Animate/Save`, and `SimulationPose.TargetIndex/CurrentTime/GetLastPlane`.
* `RhinoMeshPoser(RobotSystem)` ctor, `IRemote` members, `RemoteUR.Send`, `URRealTimeDataExchange.ReadOutputs/Outputs/Dispose`.
* All parameter classes' parameterless ctors and GUIDs, and `GH_Goo<T>.Value`.

---

## 13. Things not verified

1. Whether Rhino 9 offers or installs `rh8_*` Yak packages (Robots 2.4.6 is tagged `rh8_21-any`), and whether net48 Robots 1.9.0 or net8.0 Robots 2.4.6 loads in Rhino 9 (.NET 10). No Robots release targets Rhino 9.
2. The exact Rhino 8 service release where the .NET Core runtime moved from 7 to 8.
3. `PropertyInfo.GetValue` on a ref-returning property (`V1 Frame.Plane`) under .NET 8: believed supported, not tested.
4. Whether Robots inputs unwrap a `GH_ObjectWrapper` containing a native Robots object.
5. RTDE protocol version used by Robots' client (v1 inferred from the absence of a frequency field).
6. RobotsExtended 1.6.7.2 compatibility with Robots 2.x. It was read only from binary strings; there was no source and nothing was run.
7. That `DDU_Robots.xml` passes the V2 parser's validation (by reading only).
8. .NET Core assembly binding when DDU is compiled against `Robots 1.9.0.0` and Rhino has loaded `Robots 2.4.6.0`, or the reverse. Both are unsigned and Rhino/Grasshopper resolve plug-in assemblies by name, so this is expected to work, but it was not tested. Compiling against the lower version (1.9.0) is the safer choice.
9. `Program.CustomCode` in V2 (not re-checked).
10. The V2 `CartesianLerp` signature was compared by name only.

## 14. Sources
* Repository and tags: https://github.com/visose/Robots (tags `1.9.0`, `2.4.6`; branch `feature/motion-and-remote-updates`), and the releases page https://github.com/visose/Robots/releases
* Yak versions: https://yak.rhino3d.com/versions/Robots
* Rhino 9 BETA developer links (.NET 10, `rh9` tag, .NET Framework deprecated): https://discourse.mcneel.com/t/rhino-9-beta-developer-links/221320
* Rhino 9 Grasshopper plug-in migration thread: https://discourse.mcneel.com/t/rhino-9-grasshopper-plugin-migration/217366
* Yak package anatomy (distribution tags, multi-targeting): https://developer.rhino3d.com/guides/yak/the-anatomy-of-a-package/
* Installed files: `%AppData%\McNeel\Rhinoceros\packages\8.0\Robots\1.9.0\*`, `...\RobotsExtended\1.6.7.2\*`, `C:\Users\de_li\OneDrive\文档\Robots\*`, `C:\Users\de_li\Documents\Robots\*`
