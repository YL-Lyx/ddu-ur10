# DDU UR10: Grasshopper plugin design (v0.4, 2026-12-14)

> For the current Robots-native components, ports and Run behavior see [Teleop integration](teleop_test.md). The design below also includes historical and proposed features.


v0.4: translated to English (all development material is English; chat with Yuxi stays Chinese). Robots 2.4.6 is now
installed on Yuxi's PC. Content otherwise as v0.3: web review fixes, Yuxi's decisions, split with the vision session.

**Decisions (Yuxi, 2026-12-14):**
- DDU-internal, but published publicly on Yak so DDU users can install it with the Package Manager.
- No code-signing certificate.
- Supports only DDU's two UR10 CB3 (Ginger, Fred).
- Robots upgraded to 2.x (2.4.6).
- The SCHUNK gripper model is not shipped; users connect the model they already have in their GH files.

**What it is:** a Rhino / Grasshopper plugin.
- Teleoperates a UR arm with a DualSense controller from Grasshopper. The first robot is Ginger: UR10 CB3 + SCHUNK EGH 80.
- Controls behave and feel the same as the current ROS 2 version.
- The Rhino viewport shows the arm and gripper live: the simulated pose in sim, the pose read back from the robot in real mode.
- Taught points go straight into the Robots workflow (Create Program → Program Simulation → Remote UR).

Sources (all in `reference/`):
- `teleop_spec.md`: the current ROS code written out as a behaviour spec (688 lines, every item with source line numbers).
- `robots_research.md`: Robots 1.9.0 vs 2.4.6 source comparison (50 differences and fallbacks).
- `review_install.md`, `review_pad.md`, `review_ur.md`: the 2026-12-14 web review (install and runtime, controller,
  UR robot and network). Every item has sources.
- Section 10 lists the problems that review found and the fixes. Section 11 lists the decisions.

---

## 1. Architecture

```
DualSense ─USB / Bluetooth HID (own reader thread, keeps only the newest report, validates every report)─> pad reader
                    │
                    ▼
              Teleop logic (port of gamepad_teleop.py) + limits (port of cell_limits.py)
                    │ TCP velocity
                    ▼
              Servo core (port of MoveIt Servo behaviour: singularity slow-down, joint limits, velocity and acceleration limits)
                    │ joint velocities
          ┌─────────┴──────────┐
          ▼                    ▼
      Simulated arm          Real robot: RTDE reader thread (125 Hz, the robot's clock)
                               └─> one joint-velocity write per received packet ─> URScript program on the robot runs speedj
      Gripper: simulated, or Modbus TCP ──> TURCK ──> EGH
                    │
                    ▼ (handed to the UI thread only, rate-limited)
      Rhino viewport (active view only, ≤ 30 redraws/s, only on change) + status panel (Eto)
      Grasshopper outputs: plain data (joints, planes, numbers); with Robots installed also Robots Target / Tool / Command
```

- **No ROS, WSL or Python, and no third-party DLLs.** The pad, RTDE and Modbus code are all our own.
- **Teleop only opens outbound connections, all to 192.168.1.x.** The robot never connects back to the PC, so teleop
  needs no firewall rule and no port forwarding. The exception is the vision part's phone camera: the phone connects
  into the PC, so Rhino.exe needs one inbound rule (section 8).
- **The robot sets the real-robot control rate.**
  - The plugin writes one command per RTDE packet (125 Hz) and does not use a Windows timer: Windows 11 lowers timer
    precision for minimized windows, so `Sleep` is unreliable.
  - Only sim mode uses a high-resolution timer.

---

## 2. Three components

The GH tab is called **DDU UR10**. The Yak package is **DDU-UR10**, because package names cannot contain spaces.

### ① UR Teleop (main component)

| Input | Meaning | Default |
|---|---|---|
| Robot | Robots RobotSystem, or the plugin's built-in model | built-in UR10 |
| Cell | cell config (section 4): robot IP, limits, home, obstacles, gripper | none: sim only |
| Obstacles | extra obstacles: Box / Brep / Mesh (bounding box is used) | none |
| Gripper | output of ② | no gripper |
| Mode | Sim / Real | Sim |
| Run | toggle | false |

| Output | Meaning |
|---|---|
| Joints | 6 joint angles in radians, identical to the UR controller values |
| TCP | Plane in robot base coordinates (= pendant Base frame) |
| Target | with Robots: Robots JointTarget (with Tool); empty without Robots |
| Status | text, same fields as the current panel |
| Session | for ③ |

- **Viewport display, live:** arm, gripper (opening updates live), obstacles (transparent) and any limit being hit (red).
- **Right-click menu:**
  - Status panel: same fields, colours and buttons as the current panel.
  - Controller test (section 6).
- **Controller buttons exactly as now:**
  - L1 dead-man, sticks, D-pad.
  - ✕/○ gripper, △ home.
  - Options/Create speed steps, touchpad panel. A fresh Run requests a halted program.
- **One connection per robot in Rhino.** A second Teleop component created by copy, paste or undo only shows "already
  connected by another component" and never connects again.

### ② EGH Gripper

| Input | Default |
|---|---|
| Mode | same as ① |
| TURCK IP | from the Cell config |
| Enable | button: first asks "Is the gripper empty?", then acknowledge and reference run |
| Force | 50 / 75 / 100 % |
| Housing / Left jaw / Right jaw | gripper meshes, connected from the SCHUNK model already in the user's GH file (the plugin ships no SCHUNK model). Without them the plugin draws its own simplified shape |

| Output | Meaning |
|---|---|
| Gripper | to ①'s Gripper input (controlled by ✕/○ on the pad) |
| Width, Status | opening in mm, state |
| Tool / Open / Close | with Robots: Robots Tool (TCP 187.5 mm) and gripper commands |

- The gripper is not part of UR's safety system. Its stop relies only on the plugin (Ginger's TURCK keeps its outputs,
  see 5.5); the docs say so.
- Users without an EGH leave this component out. ① works as usual.

### ③ Teleop Recorder

| Input | Meaning |
|---|---|
| Session | from ① |
| Record / Undo / Clear | buttons. On the pad, R1 records a point and □ deletes the last one (new; the ROS version has none) |
| Type | Joint or Cartesian |
| Speed / Zone | with Robots: Robots Speed / Zone |

| Output | Meaning |
|---|---|
| Joints, Planes, Gripper states | per recorded point (plain data, always available) |
| Targets | with Robots: list of Robots Targets, with ②'s commands where the gripper acted |

Recorded points are stored in the .gh file. The stored format carries a version number, so later versions always read
old files.

---

## 3. Relationship with Robots

**Problem (from the review):**
- The Package Manager auto-updates plugins, so most Rhino 8 users already run Robots 2.x (.NET 8, API incompatible
  with 1.9.0); a few are still on 1.9.0.
- Robots very likely cannot be installed in Rhino 9: there is no Rhino 9 package, and the rh8 package probably does not
  show in Rhino 9 (to be confirmed in Rhino 9).

**Approach (two layers, simplified now that DDU uses Robots 2.x):**
1. **Base layer: plain Grasshopper data.** Joint angles (radians), planes, numbers, text. Works everywhere and connects
   directly to Robots' Create Target (Joints / Plane inputs).
2. **Robots layer: Robots 2.x only.**
   - `DDU.UR10.Robots.dll` is compiled against Robots 2.4.6. Changes between 2.x minor versions are covered by reflection.
   - If Robots is 1.9.0, missing, or fails to load: plain data only. The component states the reason and the Robots
     version, and suggests "upgrade Robots to 2.x".
   - Robots.dll / Robots.gha are never packed into our package.
   - No 1.9.0 adapter (half the compatibility code gone).
3. Test with Robots 2.1 and 2.4.x and list both in the release notes.
4. Ask the Robots author (visose) for a Rhino 9 package (rh9_0). Until then Rhino 9 has the base layer only.

**Upgrading Robots on DDU PCs to 2.4.6** (done on Yuxi's PC 2026-12-14; 1.9.0 and RobotsExtended removed):
- **Rhino with internet:** `_PackageManager` → search Robots → pick 2.4.6 → Install → restart Rhino.
  Needs Rhino 8.21 or later.
- **Rhino without internet (section 8.1):**
  1. Download `https://files.mcneel.com/yak/packages/Robots-2.4.6-rh8_21-any.yak` (3.3 MB) with a browser.
  2. Unblock it (right-click → Properties → Unblock), close Grasshopper and drag the .yak into the Rhino window.
  3. Restart Rhino.
  - Alternative: `yak install --source=<folder> Robots 2.4.6`.
- **Before upgrading:**
  - Check whether course GH files use RobotsExtended components. RobotsExtended is a KUKA-oriented extension built for
    Robots 1.6.7 and is not compatible with Robots 2.x.
  - Open one course file after the upgrade. 2.x replaced the old Create Target / Deconstruct Target; the old ones stay
    as hidden obsolete components.
- **If something breaks:** uninstall and reinstall 1.9.0 from the Package Manager.

**Where Robots is used (when installed):**
- Reading the RobotSystem and kinematics.
- Mesh display, the Robots way: each link mesh moved from its rest plane to the solved plane.
- Target / Tool / Command outputs, and finally running the program with Remote UR.
- Robots reads no robot state, so live sync always uses our own RTDE.

**Robot model (other users do not have Yuxi's Robots library):**
- The plugin ships its own UR10 model and meshes. UR allows its meshes to be redistributed inside a software package
  that includes the full text of UR's terms; the panel's About shows UR's copyright notice.
- Users can also connect their own Robots RobotSystem, e.g. the UR10 from the Robots online library.
- The DDU cell files (DDU-UR10-Ginger / Fred) are optional content. They are copied into the Robots library folder only
  after the user presses a button and agrees.

---

## 4. Cell config (replaces hard-coded Ginger data)

**Problem:** real mode was planned to read ur_cell's safety.yaml, the taught home and ginger_cell.yaml. Other users have
none of these, and the values are only valid for Ginger.

**Approach:**
- **One config file per robot:** `%APPDATA%\DDU_UR10\cells\<name>.json`, UTF-8.
  - Not in Documents / OneDrive.
  - Not in the package install folder, which is replaced on package updates.
- **Contents:**
  - Robot: robot IP, expected model (e.g. UR10 CB3).
  - Limits: workspace, keep-out zones, tilt limit, joint limits, speed cap.
  - Other: home joint angles, obstacles, gripper (TURCK IP or none).
- **Examples:** the plugin ships **Ginger** and **Fred** as examples, with values from the current safety.yaml and the
  Rhino model.
- **Editing:** in the Cell component or from ①'s right-click menu. Import from ur_cell's safety.yaml is possible.
- **Before real mode is allowed:**
  - A config exists, and the user confirmed it on the first connection to that robot ("Do these limits describe your
    cell?").
  - Ginger's values are never applied to another robot by default.
- **JSON** is read and written with built-in APIs; no YamlDotNet / System.Text.Json DLLs are shipped.

---

## 5. Real robot connection

**Measured on Ginger, read-only (2026-12-14, `tools/DDU.UR10.Probe`):** controller 3.15.8, RTDE protocol 2, 125.0 Hz,
worst gap 9.1 ms over 5 s; all nine output variables available. The pendant TCP seen through our nominal FK is
(3.8, −0.4, 185.2) mm against 187.5 mm on the pendant: frames and joint order are right, and the ~4 mm is Ginger's
calibration. Nominal FK is therefore good to a few mm for display; anything that needs better uses the controller's
`actual_TCP_pose` or the calibration.

### 5.1 Checks before every connection

| Check | How | On failure |
|---|---|---|
| Network | connect to 30004; tell "refused" apart from "timeout" | refused → "RTDE is disabled on the robot (PolyScope 5.10+ Services)"; timeout → network hints (5.4) |
| Model and version | read-only port 30011: model, software version; then compare FK of the current joints with the TCP the robot reports | model differs from the Cell → real mode refused |
| Software version | only UR10 CB3, PolyScope ≥ 3.9 (registers 24–47); DDU only has Ginger and Fred | other models, e-Series, PolyScope X: "not supported", real mode refused (sim still works) |
| Robot state | RUNNING + NORMAL (`safety_mode` on CB3, `safety_status` from 5.4) | locked as today; the plugin never resets the robot |
| Running program | RTDE `runtime_state` + Dashboard (Dashboard optional; PolyScope X has none) | another program running → ask the user before replacing it |
| Registers | from 24 up, find a free block of input registers (URCaps such as OnRobot or Remote TCP, and fieldbuses, take some; the robot answers IN_USE) | pick another block automatically; all taken → say which plugin holds them |

### 5.2 The program on the robot

The plugin generates a small URScript program, with the register indices written in, and sends it via 30002.

- **Motion:** `speedj(qd, a, get_steptime())` once per cycle. The time argument is required: without it `speedj` waits
  until the target speed is reached, which defeats the watchdog.
- **What the plugin writes every packet:** 6 joint velocities, an incrementing counter and the session id.
- **What the program writes back:** a heartbeat and the session id in output registers. This lets the plugin confirm
  that the program running is ours.
- **Stops:**
  - **0.1 s** without a new counter → `stopj` with bounded deceleration, then a halted state; **the program never moves
    again on its own.** It resumes only on a new re-arm token from the plugin, sent after the user releases the sticks
    and presses L1 again. Same as today's 0.1 s MoveIt Servo stop.
  - **1 s** without any heartbeat → the program exits. A new Run is required.
  - `rtde_set_watchdog(…, "stop")` as a second layer.
- **Registers** are zeroed at start and end, because they keep their last values.
- **Stopping distance:**
  - The panel shows the worst-case stopping distance at the current speed. Estimate at 0.25 m/s: about 4–6 cm = 2.5 cm
    travelled in 0.1 s + deceleration.
  - Measured on URSim and on the real robot.

### 5.3 Handover to Robots Remote UR

Sending a program to 30002 replaces the running one.
- Before the Recorder runs a Robots program, the plugin stops teleop, zeroes the registers and releases the gripper's
  Modbus connection.
- After a program ends, starting another session requires a fresh Run.

### 5.4 Network (common problems on student laptops)

| Problem | Plugin's hint |
|---|---|
| The robot subnet (192.168.1.x) is the same as the home or campus Wi-Fi subnet, so traffic leaves on the wrong adapter | show which adapter the route actually uses; suggest disconnecting Wi-Fi or changing the subnet |
| A VPN captures the robot subnet | suggest turning the VPN off |
| A static IP needs admin rights, which school PCs may not grant | docs recommend DHCP on the lab network; a note for IT |
| Robot reached over Wi-Fi: high latency jitter | warn when real mode runs over a wireless adapter; recommend a cable |
| RTDE and 30002 have no authentication | docs: the robot network must be separated from the campus network |

### 5.5 Gripper (Modbus)

- C# port of egh_driver.py: four-step handshake, 0.12 s refresh, takeover and "another master" detection.
- Still open: how a Robots program opens and closes the gripper. Either a Robots Custom URScript command lets the
  controller write the TURCK itself, or the plugin executes the program. To be verified on the real gripper in stage 4.
- **Measured on Ginger's TURCK (read-only, 2026-12-14):** output watchdog 0x1120 = **0 ms** (outputs are kept),
  connection mode 0x1130 = 0 (any Modbus client may write), connection timeout 0 s, map version 2. This settles the
  open question in teleop_spec.md 5.3: the 500 ms FastStop the ROS driver relies on does not happen on this module.
  When the writer stops or crashes, the last command stays. So the plugin writes STOP itself on every exit path and
  never relies on the TURCK; the "another master" check stays, because anyone can write. Changing 0x1120 is a cell
  setting for Yuxi, not something the plugin does.

---

## 6. Controller

**No driver needed:** Windows 10 / 11's built-in HID driver recognises the DualSense over USB and Bluetooth, with no
admin rights. On macOS the same reports come through IOKit, also built in (`MacHid.cs`); everything after the raw report
is the same code.

**Reading (changed after the review):**
- **Only raw HID drives the arm.** winmm is for diagnosis only: it cannot tell "data frozen" from "stick held". After a
  Bluetooth drop or a Steam mode switch it keeps returning old data.
- **Accepted devices:** only DualSense (054C:0CE6) and DualSense Edge (054C:0DF2). Virtual pads from DS4Windows / DSX
  (054C:05C4) are rejected.
- **Every report is validated:**
  - Report ID and length match.
  - CRC on Bluetooth full reports.
  - The report's counter or timestamp advances.
  - All-zero or short buffers are dropped. All zeros would decode as both sticks pushed to the top left + D-pad up.
- **Bluetooth has two report formats**, simple 0x01 and full 0x31, and both are parsed. Over Bluetooth the plugin
  **never** reads a feature report and never sends an output report, because either switches the pad to 0x31 until it
  powers off.
- **Own reader thread that keeps only the newest report.** Windows buffers 32 reports per handle, so reading one per
  cycle at 50 Hz lags by about 0.1 s. Timeouts are judged by report arrival time.
- **Arming:** after connect, reconnect or any fault, sticks must be neutral and L1 pressed again. Disconnect, timeout or
  a different pad → velocity zero immediately, then re-arm.
- **One pad bound per session.** If the same pad is on both USB and Bluetooth, USB wins. The plugin never switches to
  another pad automatically.
- **No sleep while connected:** Windows sleep is blocked, because pad input does not count as user activity.
- **Measured on Yuxi's DualSense over USB (2026-12-14):** `InputReportByteLength` 64; 250 reports/s, also while nothing
  is touched (continuous stream); the sensor timestamp (bytes 28–31) changed on every one of 1000 reports; worst gap
  4.4 ms. So "the timestamp advances" is a valid freshness test over USB. Bluetooth (simple and full) is still to be
  measured.

**Problems on other PCs:**

| Situation | Plugin's handling |
|---|---|
| Charge-only cable | "No controller found: use a data cable, or pair over Bluetooth" |
| Bluetooth | works, slightly more latency; USB recommended for the real robot; hint to turn off the Bluetooth adapter's power saving |
| Steam running | may switch the pad mode, turn the pad into mouse/keyboard clicks in Rhino, and react to PS → warn when steam.exe is found; no arming until the user confirms |
| DS4Windows / DSX / HidHide | the pad is hidden → hint to close them |
| PlayStation Accessories (firmware updates), PS Remote Play | hint to close them; never update pad firmware while using the robot |
| Remote Desktop / VM | Rhino 8 does not support them, and the pad does not reach the remote PC → real mode refused |
| Battery < 20 % | warning |

**Controller test page:** shows every button, the sticks, USB / Bluetooth, battery, report rate and the largest gap,
live. On a new PC, check here first, without the arm.

The lightbar is not a safety indicator, because Steam and other software change it.

---

## 7. Running reliably inside Rhino

- **Exceptions:** all background-thread code is wrapped in try/catch. One unhandled exception on a background thread
  crashes all of Rhino.
- **Shutdown:** connections always close when the component is deleted, the GH file closes, the Rhino document closes
  or Rhino exits. The robot side still has the 0.1 s / 1 s watchdogs as a backstop.
- **UI thread:** GH recompute, panel updates and viewport redraws run only on the UI thread, rate-limited. Only the
  active view is redrawn; redrawing all views costs about 10–12 ms each time.
- **Numbers:** every number written into URScript, logs or configs uses InvariantCulture. German and similar locales use
  a decimal comma, which breaks URScript.
- **Paths and Windows APIs are Unicode:** user paths may contain Chinese characters or German umlauts.
- **No reliance on `Assembly.Location`:** it is empty when GH loads a .gha from memory.
- **Data folders** (never the package folder, never OneDrive):
  - `%APPDATA%\DDU_UR10\` (Roaming) for small user data that may follow the user to another PC: `cells\` (section 4),
    `vision\` (camera calibrations, settings).
  - `%LOCALAPPDATA%\DDU_UR10\` (Local, non-roaming) for machine-specific or bulky data: `logs\`, and `vision\hub\`
    (the camera hub's CA and server keys, its certificate with this PC's IP addresses, paired-phone tokens). On lab PCs
    with roaming profiles, Roaming would copy private keys and logs to the profile server and to every PC the student
    logs into.
- **Logs** go to `%LOCALAPPDATA%\DDU_UR10\logs`, so users can send them to us.
- **First real connection:** the user must acknowledge a safety note first: e-stop, cell config, gripper not in UR's
  safety system.

---

## 8. Installation and release

| Item | Approach |
|---|---|
| Package name | `DDU-UR10` (unused today; the first upload claims it); keywords distinct from the existing `UR-RTDE-Grasshopper` package |
| Rhino 8 package | `ddu-ur10-x.y.z-rh8_21-win.yak`, net8.0. Same requirement as Robots 2.x: Rhino 8.21+, .NET Core mode; 8.36+ defaults to .NET 10, which also loads net8.0. Rhino 8.20 and older, or PCs switched to .NET Framework mode, are not supported; the plugin asks to update Rhino / switch back to .NET Core. Compiled against RhinoCommon 8.21 |
| Rhino 9 package | `ddu-ur10-x.y.z-rh9_0-win.yak`, net10.0 (Rhino 9 defaults to .NET 10); packed with Rhino 9's yak.exe |
| Files | ideally one `DDU_UR10.gha`; the Robots adapter DLL and other DLLs have unique names; AssemblyVersion bumped every release |
| Third-party DLLs | none |
| Signing | none (Yuxi's decision). Consequence: Windows 11 with Smart App Control, or centrally managed school PCs, may block the plugin → stage 5 installs it once on every kind of DDU PC; if blocked, IT adds the plugin folder to the allow list (steps in the docs) |
| Public on Yak | anyone can download it (Yak has no private packages). The description says it is made for DDU's two UR10s; the model check and the cell-config confirmation keep it from being used casually on other robots |
| Release process | Yak test server first, then the public release; a bad version can be yanked at once (users auto-update by default); component GUIDs never change, old .gh files always open |
| CI | every build checks the produced file names (so nothing ships as `any-any`) and load-tests under `/netcore-8` and `/netcore-10` |
| Offline install | docs: drag the .yak into Rhino, or `yak install <file>`; labs can use a local package source |
| Duplicate install | if both a Package Manager install and a manual copy in Libraries are found, ask the user to delete the manual one |
| System requirements | Windows 10 / 11 + Rhino 8 (Rhino 8 does not support ARM, Remote Desktop or VMs); Rhino 9: officially Windows 11 only, x64 emulation on ARM. Rhino 7 is not supported; the description says so. **macOS** (decided 2026-12-18): the same net8.0 build, as its own package for Rhino 8.31+ for Mac, Apple and Intel, see 8.2 |
| Notes for IT | publisher, install location, why HID access is needed. Ports: **teleop is outbound only**, all to 192.168.1.x (RTDE 30004, script 30002, read-only 30011, Dashboard 29999, Modbus 502 to the TURCK). **The phone camera needs inbound** TCP 8443 (8444–8450 if taken), local subnet only; on managed PCs IT may have to add this one rule. The local API on 127.0.0.1:8791 is loopback only and off by default (see docs/vision/CAMERA.md). Optional: outbound HTTPS to the project's model address when a user downloads a vision model; not needed when the models are imported from the DDU shared drive |
| Code repository | outside OneDrive (`C:\dev\ddu-ur10`, git): build folders inside OneDrive get locked by sync |

### 8.1 PCs where Rhino has no internet (found on Yuxi's PC, 2026-12-14)

Windows Firewall rules (read only):
- `Rhino.exe` outbound: **everything blocked except 192.168.1.0–192.168.1.255.** Rhino reaches the robot subnet (Ginger
  192.168.1.101, TURCK 192.168.1.252) but not the internet.
- `Yak.exe` (the Package Manager's command-line tool) and `RmaErrorReporting.exe`: blocked both ways.

Consequences and approach:
- **The plugin never needs the internet at runtime.** No update checks, no telemetry. The one download is a vision model file, and only when the user clicks Download in the model window; on PCs like this it is blocked, so that window offers Import from folder (docs/vision/COMPONENTS.md section 3.3).
  - The robot and the gripper are on 192.168.1.x, so they connect fine.
  - Fred's IP must also be in 192.168.1.x.
- **The Package Manager cannot download on such PCs, and auto-update never happens.** Install and upgrade offline:
  - Download the .yak with a browser (every Yak version has a direct link, e.g.
    `https://files.mcneel.com/yak/packages/<package>-<version>-rh8_21-win.yak`), or take it from the DDU shared drive.
  - Unblock it (right-click → Properties → Unblock), drag it into the Rhino window and restart Rhino.
  - Or `yak install --source=<folder> <package> <version>`. A local folder (shared drive or USB stick) can also be added
    as a package source; no internet needed.
- **The plugin recognises a firewall block.** If Windows returns "access forbidden" (error 10013) on connect, it says
  "Windows Firewall is blocking Rhino from connecting to this address" and explains that this PC's rules must allow the
  robot subnet (as on Yuxi's PC). This is never mixed up with "robot off" or "cable unplugged".
- **Release:** besides Yak, the .yak goes onto the DDU shared drive with a one-page offline install guide.
- **For the camera:**
  - TCP connections the phone opens into Rhino are not affected by this outbound rule: the firewall is stateful and
    allows replies on accepted connections.
  - Anything Rhino starts itself to an address outside 192.168.1.x is blocked: a connection back to a phone on eduroam,
    UDP, time sync, model downloads.
  - So the camera part must not initiate connections outside 192.168.1.x either, and the hub itself serves all of the
    phone page's content. The only exception is a vision model download that the user starts (see 8.1).

### 8.2 macOS

One net8.0 build serves both systems: it is compiled on Windows, and the same DLLs go into the `win` and the `mac` package.
Rhino for Mac brings its own `System.Windows.Forms` and `System.Drawing.Common`; on Windows .NET supplies them.

| Part | On a Mac |
|---|---|
| Cell, simulation, robot connection, gripper, recorder | same code |
| UR Teleop (DualSense) | IOKit instead of the Windows HID driver, read only, opened shared. A pad is recognised again by connection and serial number (or USB port) |
| Phone camera | same code; the adapter names (Wi-Fi, iPhone USB, Internet Sharing) come from System Configuration. No firewall rule to add: macOS asks by itself |
| Pictures (JPEG, PNG, resizing) | Image I/O and Core Graphics instead of GDI+, without colour management, so the models see the same pixels |
| Agent Connector | the relay is a .NET DLL started by `/bin/sh relay.sh`, which looks for the .NET of the running Rhino, then for Rhino 8 and 9 in Applications, then for an installed .NET. Claude Desktop gets an extension for macOS; Codex and Claude Code get `/bin/sh` with the script as argument |
| DDU-UR10-Vision | its own Mac package: ONNX Runtime 1.23.2 (the last one for Intel Macs) on the processor, and OpenCV; libraries for Apple and Intel in `osx-arm64` and `osx-x64` |
| Data | `~/Library/Application Support/DDU_UR10` |

**OpenCV on Intel Macs.** The library of OpenCvSharp for Intel is linked against Homebrew's libavif, which hardly any Mac
has, and macOS then refuses to load it. `packaging/vision/build.ps1` makes that link optional (2 + 21 bytes), and the
plugin hands OpenCV grey pixels instead of a JPEG, so no picture decoder of OpenCV is used on a Mac.

**Checks.** `.github/workflows/macos.yml` runs on every pull request and on `main`:
1. Windows: both Mac packages are built with the release scripts and their contents are checked.
2. On Macs with Rhino 8 (Apple and Intel) and Rhino 9 (Apple): Rhino's own Yak installs Robots and both packages. Then
   - every Rhino, Grasshopper, Robots, Windows Forms and System.Drawing call of the installed plugin is looked up in the
     libraries of Rhino for Mac, as is every macOS function it calls (`tests/DDU.UR10.MacCheck`);
   - the Core and Vision tests run with the installed DLLs on Rhino's own .NET; the relay is started by its script;
   - a stand-in for the DualSense (`tests/DDU.UR10.Core.Tests/Mac/fakepad.c`) is read, unplugged and plugged in again;
   - all nine vision models are downloaded by the plugin and run on one picture; 35 numbers must be as on Windows;
   - a small Mac app (`tests/DDU.UR10.MacUi`) makes and draws every component, reads its menu, opens the plugin's windows,
     connects to the Robots plugin and checks the colours of the preview pictures, with the libraries inside Rhino for Mac. The pictures are kept as the
     artifacts `pictures-rhino8` and `pictures-rhino9`.

Rhino itself is not started there, because it needs a licence: solving a definition, the geometry in the viewport, a real
controller and a real phone still need a person at a Mac (`docs/release/TESTER_KIT.md`, section Mac).

macOS 15 and later ask once whether Rhino may use the local network; without it every robot connection fails with "no
route". The other questions macOS asks are in `docs/release/INSTALL.md`, section 2.

---

## 9. Testing

1. **Value-by-value comparison:**
   - Feed the same pad input sequence to the Python and the C# version and compare TCP velocity, limits and button
     handling at every step (tolerance < 1e-9).
   - Re-run the existing 30 limit checks and 9 button checks in C#.
2. **Controller hardware tests (still unverified in the review):**
   - Error code on unplug.
   - Whether Bluetooth simple mode keeps streaming while idle, and whether the counter byte advances every report.
   - Timing while Rhino is minimized.
   - Behaviour with Steam running.
3. **URSim (CB3 3.15, Docker):**
   - Covers: register IN_USE, the 0.1 s / 1 s stops, stopping distance, detection of a replaced program, and the
     speed-slider effect on `speedj`.
   - URSim has no safety board, so safety stops are tested on the real robot.
4. **Install matrix (DDU PCs + one clean PC):**
   - Rhino 8.21–8.35 (.NET 8), 8.36+ (.NET 10), Rhino 9.
   - Robots 2.1 / 2.4.x / 1.9.0 (should ask to upgrade) / not installed.
   - Windows 10 / 11; German locale; user path with Chinese characters; whether the unsigned plugin gets blocked.
5. **Real robot:** read-only sync first, then slow teleop, the same 9 checks as last time, with Yuxi at the e-stop.

---

## 10. Problems found by the review and fixes (2026-12-14)

| # | Problem | Original plan | Fix | Section |
|---|---|---|---|---|
| 1 | Most users already run Robots 2.x; Rhino 9 may not get Robots at all | compile against 1.9.0 only + reflection | plain data + a Robots 2.x adapter (DDU upgrades to 2.x) | 3 |
| 2 | Other users have no ur_cell, safety.yaml, taught home or Yuxi's Robots library | Ginger's data hard-coded | per-robot cell config + built-in UR10 model | 3, 4 |
| 3 | The connected robot may not be the one in the config | no check | model, version and FK check; refuse on mismatch | 5.1 |
| 4 | Registers 24–29 collide with OnRobot, Remote TCP, fieldbuses | fixed 24–29 | find a free block automatically | 5.1 |
| 5 | `speedj` without a time argument blocks the watchdog | not specified | `speedj(qd, a, get_steptime())` | 5.2 |
| 6 | 0.2 s timeout + automatic resume: long stopping distance | 0.2 s | stop after 0.1 s and stay stopped, exit after 1 s; show the stopping distance | 5.2 |
| 7 | No detection of our program being replaced | Dashboard programState | session id + heartbeat + runtime_state | 5.2 |
| 8 | e-Series needs Remote mode; newer PolyScope closes ports by default; PolyScope X has no Dashboard | not considered | only UR10 CB3; other robots are recognised and refused for real mode | 5.1 |
| 9 | Network problems on student laptops | not considered | diagnostics and hints | 5.4 |
| 10 | winmm cannot tell frozen from held | fallback that drives the arm | diagnosis only | 6 |
| 11 | Two Bluetooth formats; reading a feature report switches permanently | not considered | parse both; send no requests over Bluetooth | 6 |
| 12 | Windows buffers 32 reports: stale data | read one report per 50 Hz cycle | own thread, newest report only | 6 |
| 13 | Steam takes over the pad and emulates a mouse in Rhino | hint only | block arming while detected | 6 |
| 14 | All-zero data = sticks pushed fully | not considered | per-report validation + neutral sticks to arm | 6 |
| 15 | A background-thread exception crashes Rhino; copying a component connects twice | not considered | try/catch, one connection manager, disconnect on close | 7 |
| 16 | Decimal comma in German and similar locales | not considered | invariant number format | 7 |
| 17 | Package names cannot contain spaces | "DDU UR10" | package DDU-UR10, tab DDU UR10 | 8 |
| 18 | net8.0-only fails to load in Rhino 8.19 and older | net7.0 / net8.0 undecided | net8.0 for Rhino 8.21+ (same as Robots 2.x); net10.0 for Rhino 9 | 8 |
| 19 | DLL name clashes, unsigned DLLs blocked, auto-update pushes a bad version | not considered | single .gha; without signing, test on every kind of DDU PC + IT allow list; Yak test server; yank fast | 8 |
| 20 | Timers are imprecise for minimized windows on Windows 11 | 125 Hz timer | paced by RTDE packets | 1 |
| 21 | The SCHUNK gripper model is CC BY-ND 4.0: modified versions may not be distributed (we split it) | ship the current meshes | see section 11 | 11 |
| 22 | UR meshes require UR's terms to be included | not considered | include the full terms and the copyright notice | 3 |
| 23 | The pad does not reach a Remote Desktop session or VM | not considered | refuse real mode | 6 |
| 24 | Build folders inside OneDrive | in OneDrive | code in `C:\dev`; OneDrive holds documents only | 8 |
| 25 | On Yuxi's PC the firewall blocks Rhino from the internet (only 192.168.1.x allowed); the Package Manager cannot download | install and update via the Package Manager | no internet needed at runtime; offline install (.yak dragged into Rhino); recognise firewall error 10013 | 8.1 |

---

## 11. Decisions

| # | Question | Decision (2026-12-14) |
|---|---|---|
| 1 | Audience | DDU-internal, published publicly on Yak for easy installation |
| 2 | SCHUNK gripper model (CC BY-ND 4.0, no modified redistribution) | not shipped. Users connect the model from their own GH file to ②'s mesh inputs; the plugin only ships its own simplified shape. GH files containing the SCHUNK model stay inside DDU |
| 3 | Gripper fingers (SCHUNK AUB EGH top jaws, drawn by us from SCHUNK's drawing) | same as 2: part of the gripper model, not shipped, so no issue |
| 4 | Code signing | none; replaced by testing and an IT allow list (section 8) |
| 5 | Supported robots | only UR10 CB3 (Ginger, Fred) |
| 6 | Robots version | upgrade to 2.x (2.4.6); the plugin has a 2.x adapter only |
| 7 | Language | all development material is English: code, comments, UI text, commit messages, design documents. Chat with Yuxi stays Chinese |
| 8 | Licence for our own code | open. MIT suggested (code adapted from Robots' RTDE class must keep its MIT notice) |
| 9 | Fred | to be supplied: Fred's IP, PolyScope version (≥ 3.9 needed) and its own cell config |

---

## 12. Stages

| Stage | Content | What Yuxi can try | Touches the robot? |
|---|---|---|---|
| 0 | Code repo (outside OneDrive), CI, packages for both Rhino versions, upload to the Yak test server and claim the name; base-layer outputs; Robots 2.x adapter; frame and kinematics comparison | install in Rhino 8; arm and gripper displayed, joint sliders move them; Robots Target output | no |
| 1 | Controller (HID, validation, Controller test, Steam detection), teleop logic, limits, Servo core, simulated gripper, display, panel, cell config; value-by-value comparison with Python; controller hardware tests | drive the sim with the pad, compare with the ROS sim | no |
| 2 | Real EGH gripper (Modbus) | open and close the real gripper with the pad | gripper only |
| 3 | RTDE + URScript: URSim first (register conflicts, stops, program replacement), then Ginger read-only sync, then slow teleop; measure the stopping distance | the arm in Rhino follows the real one; then drive the real arm with the pad | yes, Yuxi at the e-stop |
| 4 | Recorder, gripper commands in Robots programs, handover to Remote UR | teach → program → simulation check → real robot | yes |
| 5 | Rhino 9 package, install matrix, docs (install, network, IT notes, FAQ), public release | install on another PC and in Rhino 9 | no |

**Downloads (each asked first):** URSim Docker image (stage 3), .NET 10 SDK and Rhino 9 (stage 5).
This PC has .NET SDK 9.0.321, which builds net8.0, so everything is net8.0 until stage 5.

---

## 13. Split with the vision part (phone camera), agreed with the vision session 2026-12-14

The vision part belongs to another session (the one that built phone_vision); its design is `vision/CAMERA.md`. The two
sides touch only here:

| Item | Agreement |
|---|---|
| Repository | one repo `C:\dev\ddu-ur10` (`main` for merges only); worktrees `C:\dev\ddu-ur10-teleop` (branch `teleop`, this session) and `C:\dev\ddu-ur10-vision` (branch `vision`, vision session); this session merges into main; whether to add a remote such as GitHub is Yuxi's decision |
| Projects | `DDU.UR10.Core` (Rhino-free: pad, teleop, limits, Servo, RTDE, Modbus, kinematics, joint history, shared clock), `DDU.UR10.Vision` (Rhino-free, may reference Core), `DDU.UR10.Robots` (Robots 2.x adapter), `DDU.UR10.GH` (builds DDU_UR10.gha; `Components/Teleop/` and `Components/Vision/`), two test projects |
| Ownership | .sln, GH project, Robots adapter, packaging and CI belong to this session; the two Vision projects and `Components/Vision/` belong to the vision session; neither side edits the other's files |
| Docs | move into the repo: `docs/DESIGN.md`, `docs/reference/`, `docs/vision/` |
| Shared clock | `MonoClock`: all internal times are Stopwatch ticks (they do not jump when Windows syncs time); UTC only for display and files. RTDE states are mapped from the robot's own timestamp onto this clock, about ±1 ms |
| Interfaces for vision | joint history (last 60 s: joints, flange pose and "was the arm still" at any time); forward kinematics (base = pendant Base = Rhino world, flange = UR tool0); `IRobotsBridge.MakeTool` (camera as a Robots Tool) |
| Session wire (agreed 2026-12-14) | ①'s Session output is a goo whose value has a public `IJointHistory History` property (the RTDE reader's history), and whose `ScriptVariable()` returns that `IJointHistory`. Phone Camera's Session input accepts an `IJointHistory`, a goo whose `ScriptVariable()` returns one, or an object with such a property, so both routes work. In read-only mode the history's flange pose is nominal FK (`calibrated = false`) |
| Flange pose accuracy | while our URScript program runs it sets `set_tcp(0)`, so the reported actual_TCP_pose is the controller's calibrated flange pose (a few mm better than nominal kinematics); camera calibration prefers it |
| GH tab | both in "DDU UR10"; teleop uses subcategory "Teleop", the camera "Camera"; further vision panels (Calibration, Vision 2D, Vision 3D) are proposed in docs/vision/COMPONENTS.md and need your OK |
| Third-party code | none: the vision session wrote its own QR encoder (output bit-identical to Python qrcode). ONNX Runtime + DirectML go in the separate optional package DDU-UR10-Vision, with their notices; model files are not in any package, they are downloaded on demand |
| Shared rules | no internet at runtime, except vision model files the user downloads in the model window; data folders as in section 7: Roaming `%APPDATA%\DDU_UR10\` for `cells\` and `vision\` (calibrations, settings), Local `%LOCALAPPDATA%\DDU_UR10\` for `logs\` and `vision\hub\` (keys, certificate, pairings); section 7's rules apply to both; a copied component must not open a second listener on 8443 |

---

## 14. Agent Connector (Claude, Codex), decided with Yuxi 2026-12-14, simplified 2026-12-15

**What it is:** one component, DDU UR10 → Agent → **Agent Connector**. It makes Rhino, the open Grasshopper document and
a UR Teleop session available to an AI agent as MCP tools. The agent itself runs where the user already works: Claude
or Codex desktop, Claude Code or the Codex CLI. The plugin runs no model, stores no API key and calls no AI service.

The connector serves both ways of working, and the agent picks per task:

| | Agent uses the cell (A) | Agent builds the definition (B) |
|---|---|---|
| Acts on | the robot, the gripper, what Rhino shows | the GH document: components, wires, values |
| Role | operator of a finished definition | developer of the definition |
| Result | a move, a grip, targets | a new or changed definition |
| A mistake | the arm moved: cannot be undone | Ctrl+Z in Grasshopper |

**For the user it is three steps:** place the component, right-click → Connect Claude Desktop (once per PC), choose
Access. Nothing has to be wired and no settings file has to be edited by hand.

### 14.1 Connection

- MCP over Streamable HTTP at `http://127.0.0.1:8792/mcp` (loopback only; the next free port up to 8799 if taken).
  JSON-RPC 2.0, one JSON response per request (no SSE stream; GET answers 405). Protocol versions 2025-06-18 and
  2025-03-26.
- **Token:** every request needs `Authorization: Bearer <token>`. The token (32 random bytes) is created once and kept
  with the port in `%LOCALAPPDATA%\DDU_UR10\agent\connector.json`, which only the Windows user can read. "New token" in
  the component menu replaces it. The relay reads it there, so the apps never hold the token.
- **Browser guard:** the Host header must be `127.0.0.1:<port>` or `localhost:<port>`; a request with an Origin header
  or a cross-site `Sec-Fetch-Site` is refused (no web page can reach the tools).
- **Stdio relay:** desktop apps start local MCP servers as programs, so the plugin ships `DDU.UR10.AgentRelay.exe`.
  It reads JSON-RPC from stdin, forwards it with the token from `connector.json` (read for every request) and writes
  the answer to stdout. Requests run in parallel, so `robot_stop` passes while a move waits. If Rhino or the connector
  is off, the client stays connected: tool calls answer that the connector is off, the tool list holds only
  `connector_status`, and once the connector is on the relay sends `notifications/tools/list_changed`. After Rhino
  restarts it replays the client's `initialize` by itself.
- **Stable relay path:** the plugin folder's name changes with every package version, so the apps do not start the
  relay there. When the server starts, the plugin copies the relay (exe, dll, runtimeconfig, deps) to
  `%LOCALAPPDATA%\DDU_UR10\agent\relay\` if it is missing or different; a copy in use is left as it is. The relay is
  framework-dependent and needs the .NET 8 runtime, which Rhino 8 already requires.
- The agent needs the internet; the connector does not. On PCs without internet (8.1) an agent cannot run.

### 14.2 Connecting the apps (once per PC)

The component menu has one item per app. Each says what it changes before anything changes; only the user clicks.

| Menu item | What happens |
|---|---|
| Connect Claude Desktop | builds the Claude Desktop extension `%LOCALAPPDATA%\DDU_UR10\agent\ddu-ur10.mcpb` (MCPB 0.3: `manifest.json` and the relay in `server/`) and opens it; Claude shows its own Install dialog. No JSON editing, no restart. If Windows does not open `.mcpb` files with Claude, Explorer shows the file and a message says where to install it (Settings → Extensions → Advanced settings → Install Extension) |
| Connect Codex… | shows the `[mcp_servers.ddu-ur10]` section and the file (`%USERPROFILE%\.codex\config.toml`); OK writes it, keeps every other line and saves the old file as `config.toml.bak`. Running it again changes nothing |
| Connect Claude Code… | shows the command `claude mcp add --scope user ddu-ur10 -- <relay>`; OK runs it (an older entry is removed first). Without Claude Code on the PC the command goes to the clipboard |
| Manual setup (copy) | all three setups as text, for other MCP apps |
| New token, Open the agent folder | as named |

On a Mac the files are in `~/Library/Application Support/DDU_UR10/agent` and `~/.codex/config.toml`, and Finder takes the
place of Explorer. `<relay>` is `/bin/sh <folder>/relay/relay.sh` there.

The extension and the Codex and Claude Code entries all start the relay; the relay finds the running connector.

### 14.3 The component

| Input | Meaning |
|---|---|
| Access | what the agent may do: Read (default), Edit, Robot (confirm), Robot (direct). A value list with these four items is created and wired when the component is placed |
| Session | optional: UR Teleop's Session. Without a wire the connector uses the UR Teleop in the same document |

| Output | Meaning |
|---|---|
| Status | address, connected apps, access, robot, last tool call |
| Log | recent tool calls with their results |

- **On and off:** the server runs as soon as the component is in the active document (listening on loopback only;
  nothing connects out). Ctrl+E (Grasshopper's Disable) stops it, Enable starts it again; closing or unloading the
  document stops it too. There is no Enable input.
- **Which robot:** with no Session wire the connector takes the one UR Teleop in the document, and looks again when a
  UR Teleop is added or deleted. With several and no wire it shows a remark (not a warning) and has no robot until one
  is wired. With none, the robot tools answer that there is no UR Teleop.
- **The Access list** is created only when the component is placed (from the toolbar or the search). A pasted,
  duplicated or opened component keeps its own wires and gets no new list.
- The message under the component reads Read, Edit, Robot · confirm, Robot · direct, or Off. It never changes colour
  for an access level: Robot (direct) is a normal setting, not a warning. One Agent Connector per Rhino runs the
  server; a second one shows an error until the first is disabled.

### 14.4 Access

Each level includes the ones above it.

| Access | What the agent can do | Each move |
|---|---|---|
| Read | read Rhino, Grasshopper and the robot state | refused |
| Edit | also change the Grasshopper document (each change one Ctrl+Z) | refused |
| Robot (confirm) | also move, home, gripper | Rhino asks with a dialog (target, distance, speed, the agent's reason); Yes runs it, No or 60 s refuses it |
| Robot (direct) | also move, home, gripper | runs at once |

- Only the user sets Access, in Grasshopper. No tool changes it: the list and the connector are protected (14.5).
- Robot (direct) asks once when it takes effect: "Let the agent move the robot without asking? Valid until Rhino
  closes." A file saved with Robot (direct) therefore never starts in Direct. Declined, it works as Robot (confirm);
  choose another level and Robot (direct) again to be asked again.
- `robot_stop` is always allowed.

Fixed in every mode (the agent cannot change them; only the user, in Grasshopper or the cell file):

- The cell limits apply to every cycle of an agent move, with the same code as the controller (LimitJog for joint
  moves, LimitTwist for linear moves). A joint target past a limit is refused before anything moves.
- The speed cap is the session's current speed (50 mm/s at start on the real robot). The agent may go slower, never
  faster. Joint moves also keep every point of the arm and gripper at or below that speed.
- Before a move: no lock (robot RUNNING, safety NORMAL, program running and armed), the arm still and not being driven
  from the controller, no other agent move running.
- The controller is the stop: any button or stick ends an agent move at once. In Rehearse and Real the controller
  must be connected; after Run the program is armed once with L1 as before. L1 does not have to be held for an agent
  move: the approval (Confirm) or Direct replaces it.
- A protective stop, an e-stop or a lost link ends the move with the reason. The agent cannot reset the robot; the
  user resets it and cycles Run, as with the controller.
- The robot program's watchdog stays in Rhino: if Rhino stalls, the program halts within 0.1 s.
- Every move result says where the arm ended (joints and TCP).

### 14.5 Tools

| Group | Tool | What it does |
|---|---|---|
| Read | `rhino_document` | file, units, layers, selected objects |
| Read | `rhino_objects` | objects by id, layer or selection: type, layer, name, bounding box, key geometry (points, planes, curves) |
| Read | `rhino_view` | a picture of the active viewport (PNG) |
| Read | `gh_document` | the GH document: components and parameters, positions, wires, data counts, errors and warnings |
| Read | `gh_values` | the data of one parameter or component output (also the outputs of the vision components) |
| Read | `robot_state` | mode, link, lock, joints, TCP, speed cap, gripper, access |
| Edit | `gh_add`, `gh_connect`, `gh_disconnect`, `gh_set`, `gh_delete`, `gh_solve` | change the definition; each call is one Grasshopper undo step |
| Robot | `robot_move` | to joint angles (joint move) or to a TCP pose (linear move), robot base frame, mm |
| Robot | `robot_home` | to the cell's home pose |
| Robot | `robot_stop` | stop now |
| Robot | `gripper` | open or close |

The agent can read everything but never changes what belongs to the user's robot setup: the Agent Connector, UR
Teleop, EGH Gripper and every object wired into them are marked `protected` in `gh_document`, and edit tools refuse
them (so no tool can raise Access, switch to Real, start Run or change the tool). `gh_add` does not add those
three components either.

Coordinates are the robot base frame in mm, which is Rhino world for the DDU robots (base at the origin). Poses are
given as `[x, y, z, rx, ry, rz]` like the pendant (mm and a rotation vector in radians) or as a plane (origin, x axis,
y axis). The camera and vision results are read through `gh_values` for now; dedicated vision tools follow with the
vision branch.

### 14.6 Code

- `DDU.UR10.Core/Agent/`: the MCP server (HTTP on a `TcpListener`, JSON-RPC, tool registry) and `AgentSetup` (the
  stable relay copy, the `.mcpb` extension, the Codex section, the Claude Code command), Rhino-free and tested in the
  core tests. Agent moves live in the teleop engine (`TeleopMotion.Agent`) and are started through
  `TeleopSession.AgentMoveAsync`, so they run on the control thread with the controller's checks.
- `DDU.UR10.GH/Components/Agent/`: the component and the Rhino / Grasshopper tools (run on the UI thread).
- `tools/DDU.UR10.AgentRelay/`: the stdio relay, our own code, no third-party DLLs. Built into the plugin folder, so
  it ships next to `DDU_UR10.gha`.
- Tests: `AgentMoveTests` (moves in the engine), `McpServerTests` (protocol and guards over real sockets),
  `RelayTests` (the relay exe against a real server, Rhino restarts included), `AgentSetupTests` (relay copy, the
  extension's contents, Codex config add and replace) and the GH smoke test's Agent part (`--agent`: the component
  headless as placed by a user, the Access list, the UR Teleop found without a wire, every access level, undo, Sim
  moves, a second connector, a pasted copy, the relay started from the plugin folder, the stable copy and the unpacked
  extension, Ctrl+E). The environment variable `DDU_UR10_AGENT_FILE` moves the whole agent folder for tests.
