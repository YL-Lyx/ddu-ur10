# Review: what can go wrong when a Grasshopper plugin streams speedj to other people's UR arms

Design under review: Windows PC, own C# RTDE client (30004, 125 Hz, read state, write `input_double_register_24..29` + one int counter), one URScript loop sent over 30002 (`speedj`, stop after 0.2 s without counter change), read-only dashboard checks (29999), manual re-send only when the robot is RUNNING and NORMAL, no inbound connections to the PC, gripper over Modbus TCP to a TURCK box. Reference robot: UR10 CB3, PolyScope 3.15.8.

Research date: 2026-12-14. Only web pages were read; no PDFs or files were downloaded. That means the CB3 script manual and the CB-series dashboard command list, which are PDFs only, were not read directly.

**Status tags:**
- **[V]** verified in official UR documentation or UR-maintained code (Universal_Robots_Client_Library, ROS 2 driver, RTDE reference client).
- **[C]** community source: UR forum, ur_rtde, or a vendor wiki. The source exists and says this, but it is not an official UR statement.
- **[U]** unverified: an inference or engineering judgement, or no source found. Test it on URSim or the robot before relying on it.

---

## 1. Versions, platforms, and connect-time checks

### 1.1 Feature availability by software version

| Feature | CB3 (3.x) | e-Series / UR-Series (5.x) | PolyScope X (10.x) | Status / source |
|---|---|---|---|---|
| RTDE on 30004 | from 3.3 or 3.4; sources differ. The UR reference Python client refuses versions below 3.2.19171 | 5.0+ | yes, but the RTDE service must be enabled | [V] the CVE-2020-10264 record says "CB3 SW Version 3.3 and upwards"; the old UR RTDE guide (search snippet) says 3.4; `rtde.py` checks for 3.2.19171. https://nvd.nist.gov/vuln/detail/CVE-2020-10264 , https://raw.githubusercontent.com/UniversalRobots/RTDE_Python_Client_Library/main/rtde/rtde.py |
| `input_double/int_register_24..47`, `bit_register_64..127` | **3.9.0+** | **5.3.0+** | yes | [V] the RTDE guide gives "Introduced in 5.3.0", https://docs.universal-robots.com/tutorials/communication-protocol-tutorials/rtde-guide.html ; [C] 3.9.0/5.3.0 per the UR forum, https://forum.universal-robots.com/t/ethernet-ip-adapter-reservers-all-rtde-registers/2240 |
| RTDE protocol v2 (adds `output_frequency`) | version introduced not found | yes | yes | [V] the guide describes v2 SETUP_OUTPUTS with a frequency field. [U] which version introduced it. The UR reference client always requests v2 and fails hard if it is refused (`rtde.py`) |
| `safety_status` output | **not on CB3** (5.4.0+) | 5.4.0+ | yes | [V] RTDE guide. `safety_mode` is "deprecated - use safety_status instead" but is still listed, so on CB3 use `safety_mode` |
| Max RTDE clients | 3; **6 in total (RTDE plus fieldbus) from 3.11** | 6 from 5.5 | ? | [C] release-note text quoted on the forum, plus tests: https://forum.universal-robots.com/t/limits-of-rtde-clients/5970 |
| `rtde_set_watchdog(var, min_freq, action='pause')` | present (ur_rtde uses it on CB3); version introduced not found | yes | yes | [V] https://www.universal-robots.com/manuals/EN/HTML/SW5_23/Content/prod-scriptmanual/all_scripts/rtde_set_watchdog_variable_name.htm ; [U] which CB3 version added it |
| `speedj(qd, a, t)` with optional `t` | yes (the "examples of script commands" article, based on Script Manual 3.4.2, shows `t`) | yes | yes (in the PolyScope X script directory) | [V] https://universal-robots.com/articles/ur/programming/examples-of-script-commands ; [U] whether very early CB3 versions required `t` |
| Dashboard `robotmode` / `programState` / `PolyscopeVersion` | 1.6 / 1.8 / 1.8 | 5.0 | **no dashboard server** | [V] version table in UR's client library: https://raw.githubusercontent.com/UniversalRobots/Universal_Robots_Client_Library/master/src/ur/dashboard_client_implementation_g5.cpp |
| Dashboard `safetymode` | 3.0 | 5.0 (deprecated; `safetystatus` from 5.4) | no | [V] same file, plus the e-Series table: https://www.universal-robots.com/manuals/EN/HTML/SW5_25/Content/prod-dashboard/Dashboard_table.htm |
| Dashboard `get robot model`, `get serial number` | **3.12+** | **5.6+** | Robot API only (10.14+ "robot information") | [V] client library table; e-Series dashboard table |
| Dashboard `is in remote control` | n/a (CB3 has no remote control) | 5.6+ | Robot API | [V] client library table. [V] "CB3 doesn't have remote control": https://docs.universal-robots.com/Universal_Robots_ROS2_Documentation/rolling/doc/ur_client_library/doc/architecture/dashboard_client.html |
| Dashboard `version` | – | 5.13+ | – | [V] e-Series table |
| Realtime interface 30003 | yes | yes, deprecated but staying | **removed from 10.16**; for scripts use 30002 | [V] https://docs.universal-robots.com/tutorials/communication-protocol-tutorials/realtime-guide.html ; [C] UR forum EoL notice: https://forum.universal-robots.com/t/end-of-life-notification-realtime-interface-30003-30013-polyscope-x-10-16/43268 |
| Robot API (REST, replaces dashboard) | – | – | 10.11+ (states, load/play); 10.12+ (programs, robot mode); 10.14+ (robot info, popups) | [V] https://raw.githubusercontent.com/UniversalRobots/Universal_Robots_Client_Library/master/doc/polyscope_compatibility.rst |

**Newer arms.**
- UR20 and UR30 need PolyScope 5.15.1 or later; UR UR's release notes call that update mandatory.
- UR15 needs 5.22 or later.
- The 5.26 LTS release covers UR8 Long, UR15, UR18, UR20 and UR30.
- Any e-Series or UR-Series arm can run PolyScope X only with a **CB5.6 control box**.
- Source [V/C, from release-note snippets]: https://www.universal-robots.com/articles/ur/release-notes/release-note-software-version-515xx/ , https://www.universal-robots.com/articles/ur/release-notes/release-note-software-version-522xx/ , https://www.universal-robots.com/articles/ur/release-notes/release-note-software-version-1013x/
- **Impact:** "UR15/UR20/UR30" is not one platform. The plugin will meet these arms on PolyScope 5.x, which behaves like e-Series (remote control, Services), or on PolyScope X (no dashboard server, services off by default).

**Minimum versions used by UR's own driver.**
- UR's client library and ROS driver require CB3 3.14.3, e-Series 5.9.4 or PolyScope X 10.7.0.
- External control on PolyScope X needs a separate URCapX that is still "in development / open beta".
- Source [V]: https://raw.githubusercontent.com/UniversalRobots/Universal_Robots_Client_Library/master/README.md , polyscope_compatibility.rst (above).
- **Fix:** set a supported matrix for the plugin. Suggested: CB3 ≥ 3.9 as a hard minimum (registers 24..47), recommended ≥ 3.14; e-Series ≥ 5.9. Treat PolyScope X as experimental until it has been tested on URSim X.

### 1.2 e-Series and PolyScope X: Remote and Local control

- **Finding [V]:** "In e-Series, there are remote and local modes." In Local mode the robot does not accept URScript, and connections to 30001/30002/30003 are lost. Ports 30004 and 30011–30013 work in both modes. Source: https://www.universal-robots.com/articles/ur/interface-communication/remote-control-via-tcpip/
- **Finding [C]:** The error text is *"Socket is read-only when robot is in local (Teach pendant) control"*. The socket keeps the local/remote state it had at connect time, so you must "establish the connection after switching to Remote mode and not before". Source: https://forum.universal-robots.com/t/c210a0-socket-is-read-only-when-robot-is-in-local-teach-pendant-control/3815
- **Finding [V]:** Dashboard `load` and `play` are "Only Remote Control". The read-only queries (`robotmode`, `programState`, `safetystatus`, `get robot model`, and so on) are not restricted. Source: e-Series dashboard table (above).
- **Finding [V]:** To enable it: Settings > System > Remote Control (admin password), then switch Local/Remote in the top-right corner of the pendant. Source: https://docs.universal-robots.com/Universal_Robots_ROS2_Documentation/rolling/doc/ur_client_library/doc/setup/robot_setup.html . Since 5.17 all System screens, including Remote Control, need the admin password, which must first be changed from the default. Source [V]: https://www.universal-robots.com/articles/ur/release-notes/release-note-software-version-517xx/
- **CB3:** there is no remote/local concept. Anyone on the network can send a script to 30002 at any time ([V] client library docs).
- **Impact:** on e-Series the plugin's 30002 send fails silently or with "read-only" while the pendant is in Local. A send socket opened before the user switched to Remote stays read-only.
- **Fix:**
  - On 5.6+, query `is in remote control` before sending.
  - Open a fresh 30002 socket for every send, after the check, and close it afterwards.
  - Read 30011 for the "read-only" text and the runtime-exception message (see 3.9).
  - Message: *"Robot is in Local control. On the pendant, enable Remote Control (Settings > System > Remote Control) and switch to Remote in the top-right corner, then press Send again."*

### 1.3 Security "Services" and controller firewall

- **PolyScope 5.10+ [V]:** added "Enabling/disabling remote access to the standard services of the robot such as the Dashboard Server" and "Restricting inbound network access based on subnet and port ranges". Source: https://www.universal-robots.com/articles/ur/release-notes/release-note-software-version-510xx/
- **Secure-setup guidance [V]:**
  - Settings > Security > Services lists the services. The Dashboard Server and the Primary, Secondary and Realtime client interfaces are named in UR's guidance; the RTDE guide adds RTDE.
  - "Restrict inbound network access to this subnet": connections from outside that subnet are refused.
  - "Disable inbound access to additional interfaces (by port)".
  - "Any enabled service, in the Services tab, with a corresponding open port, takes precedence over port blocking."
  - Source: https://www.universal-robots.com/articles/ur/cybersecurity/secure-setup-of-ur-cobots/ , https://universal-robots.com/articles/ur/cybersecurity/securely-enable-external-access-to-services-on-ur-cobots
- **PolyScope 5.17+ [V]:** "the default administrator settings are now set in secure state (updating a robot will not change settings)". New products ship with System settings locked. Source: same "securely enable" article and the 5.17 release notes.
  - [C] One forum user reports "UR made a Polyscope update that defaults them all to Disabled": https://forum.universal-robots.com/t/ur-script-socket-issue/41662
  - [U] the exact default per service on a new 5.17+ robot was not found in an official page.
- **RTDE guide [V]:** "Connecting an RTDE client from an external PC requires enabling the RTDE service in the robot security settings."
- **PolyScope X 10.7+ [V]:** "Note that all services are disabled by default to provide maximum security." Source: https://www.universal-robots.com/articles/ur/release-notes/release-note-software-version-107x/
- **What UR's own driver asks users to enable [V]:**
  - PolyScope 5.10+: Dashboard Server, Primary Client Interface, RTDE.
  - PolyScope X: Primary Client Interface, RTDE.
  - CB3: nothing.
  - Source: client library robot_setup page (above).
  - Our plugin sends on **30002**, so it needs the **Secondary** client interface, plus Primary or the read-only port if we read 30011.
- **Fieldbus services [C]:** PROFINET, EtherNet/IP and Modbus services can block RTDE inputs (see 2.4).
- **Impact:** on many e-Series robots delivered since 2024 and on every PolyScope X robot, a TCP connect to 29999, 30002 or 30004 can be *refused* even though the robot pings fine.
- **Fix:**
  - Tell "connection refused" (port closed: service disabled or port blocked) apart from "timeout" (no route or wrong IP).
  - Message for refused: *"The robot answered but port 30004 (RTDE) is closed. On PolyScope 5.10+ or PolyScope X: Settings > Security > Services, enable 'RTDE' and 'Secondary Client Interface' (and 'Dashboard Server' on PolyScope 5). Also check that the inbound subnet / blocked-ports settings under Security allow this PC."*

### 1.4 What the plugin should check at connect time (suggested order and messages)

1. **Ping/TCP probe of 30004 with a 2 s timeout.** Timeout: *"No answer from <ip>. Check cable, robot IP, and that this PC has an address in the robot's subnet (see the network checklist)."* Refused: see 1.3.
2. **RTDE_REQUEST_PROTOCOL_VERSION(2).** If rejected, retry with v1 and accept the native rate. **RTDE_GET_URCONTROL_VERSION** gives the major version: 3 = CB3, 5 = e-Series or UR-Series, 10 = PolyScope X. Gate features on it, for example *"CB3 software 3.8 detected; this plugin needs 3.9 or newer (registers 24–47). Update PolyScope or use a supported robot."*
3. **Output recipe.** Use `safety_mode` on CB3 and `safety_status` on 5.4+. If any field comes back `NOT_FOUND`: *"Field X is not available on this software version"*, naming the field.
4. **Input recipe.** If any field comes back `IN_USE`: *"input_double_register_25 is already controlled by another client: a fieldbus (EtherNet/IP or PROFINET in Installation > Fieldbus), a URCap (OnRobot, Remote TCP, Robotiq, ActiNav…), the ROS driver, ur_rtde, or another PC. Pick another register block in settings, or disable that client."* Then automatically try the next register block (see 2.4).
5. **Watch the first ~2 s.** If the robot closes the connection right after START, it is probably the client limit (see 2.6): *"The robot dropped the RTDE connection: too many RTDE/fieldbus clients connected."*
6. **Primary read-only 30011** (works in Local mode): Version message, ConfigurationData `robotType`, and KinematicsInfo. Run the model and FK check from section 4 and **refuse** on mismatch.
7. **Dashboard 29999** (optional; absent on PolyScope X): read and discard the welcome line, then send `PolyscopeVersion`. On 5.6+ also send `is in remote control`. Treat "refused" as *"Dashboard service disabled (optional)"*, not as an error.
8. **States from RTDE**, not the dashboard:
   - `robot_mode` must be RUNNING (7): *"Arm is not powered or brakes not released. Use the pendant: ON → START."*
   - Safety must be NORMAL (1). For REDUCED: *"Reduced mode active, speeds are limited"*. For PROTECTIVE_STOP: *"Protective stop – find the cause, then unlock on the pendant."* Never unlock remotely (see 7.3).
9. **Is a program running** (`runtime_state` = 2 RUNNING/PLAYING) and the heartbeat is not ours: *"Another program is running on the robot. Sending the control program will stop it. Continue?"* (see 3.8).
10. **`speed_scaling` / `target_speed_fraction` < 1:** *"Speed slider at 30 %: motion will be slower than commanded."*
11. **2-s network quality test:** spread of packet inter-arrival times, and the number of gaps above 3 periods. Warn on Wi-Fi-like jitter (see 5.5).

---

## 2. RTDE protocol details

**2.1 Negotiation and recipes [V]** (all from the RTDE guide).
- The client sends `RTDE_REQUEST_PROTOCOL_VERSION`; the reply is accepted = 1 or 0.
- "At the moment the CON only supports one output recipe."
- "The CON supports 255 different input recipes (0 is reserved)."
- "If a variable has been claimed by another EE, then the variable type will be "IN_USE"". The recipe is then invalid and its ID is 0.
- For outputs, any `NOT_FOUND` makes the recipe invalid "and the RTDE will not output this data".
- The controller requires at least one output subscription.
- **Fix:** parse the type-list reply of both setups. Never assume success. A recipe ID of 0 means failure.

**2.2 Inputs keep their last value [V].** "Inputs retain their last received value, and only one RTDE client can control a specific variable at any time." (RTDE guide)
- **Impact:** after the PC disconnects, registers 24..29 still hold the last joint speeds. A script sent later reads stale speeds. Our counter logic protects against this only if the script refuses to move until it has *seen the counter change* after start.
- **Fix:**
  - Write zeros and a new session ID first.
  - In URScript, do not call `speedj` until the counter has changed at least N times after program start.
  - On disconnect, write zeros before closing.

**2.3 Registers 0–23 vs 24–47 [V].**
- Double and int registers 0–23 are "reserved for Fieldbus/PLC"; 24–47 are "for external RTDE clients".
- Bits 0–63 are for fieldbus; bits 64–127 are for RTDE clients.
- Source: RTDE guide.

**2.4 Register conflicts. Our 24..29 block collides with common URCaps (CRITICAL).**
- [C] The forum wiki "Overview of used RTDE registers" lists, approximately (column alignment on the page was hard to read, ±1 register):

  | URCap | Input doubles | Input ints |
  |---|---|---|
  | **OnRobot** | 24–35 | 24–27 |
  | **Remote TCP** | 24–31 | 24–26 |
  | **ActiNav** | 36–47 | 44–46 |
  | **Robotiq** | 40–45 | 40–42 |

  Source: https://forum.universal-robots.com/t/overview-of-used-rtde-registers/9016
- [V] ur_rtde with `FLAG_UPPER_RANGE_REGISTERS` moves its whole register map to offset 24, for example its watchdog on `input_int_register_24`. Default ur_rtde uses 0..23. Source: https://gitlab.com/sdurobotics/ur_rtde/-/raw/master/scripts/rtde_control.script
- [V] The UR ROS 2 driver's input recipe claims `speed_slider_mask/fraction`, the standard, configurable and tool digital outputs, and the analog outputs, but no registers. Source: https://raw.githubusercontent.com/UniversalRobots/Universal_Robots_ROS2_Driver/main/ur_robot_driver/resources/rtde_input_recipe.txt
- [C] An enabled EtherNet/IP adapter "will reserve all fieldbus available input fields from RTDE". PROFINET does so only for configured fields. Disabling the unused fieldbus (Installation > Fieldbus) fixes this. Sources: https://forum.universal-robots.com/t/inconsistent-behavior-between-ursim-and-real-robot-on-rtde-interface/13533 , https://forum.universal-robots.com/t/rtde-input-parameters-already-in-use-reseting-rtde/2043
- [C] UR staff-like answer: "Only one client can access a certain input register."
- [C] Output registers cannot be reserved: "anyone can write to these registers". Source: https://forum.universal-robots.com/t/rtde-output-register-conflict/5119
- **Impact:**
  - A student whose robot has OnRobot or Remote TCP URCaps (common) gets `IN_USE`. That is the good case.
  - Worse, a URCap daemon that only claims registers while its program node runs could later find **its** inputs taken by us, or we read **its** values. [U] whether all URCaps claim at boot.
  - Our heartbeat in an output register can be overwritten by another writer.
- **Fix:**
  - Make the register block configurable: one double base index and one int index.
  - Embed the chosen indices into the generated URScript at send time. The script is generated anyway, so this costs nothing.
  - Auto-probe candidate blocks on `IN_USE`.
  - Show which URCaps typically use which ranges.
  - Put a random 31-bit session ID into the script and have the script echo it, plus a heartbeat counter, in an output int register. The PC then checks both (see 3.8).

**2.5 What happens if the client does not read fast enough [V].**
- "If the controller lacks computational resources, it will skip some output packages and only send the most recent data."
- "The client should read data periodically from the socket. The connection is closed by the robot controller when the receive buffer overflows."
- Source: RTDE guide.
- **Impact:** a Grasshopper solve, a Rhino redraw, or a .NET GC pause on the reading thread can make the robot close RTDE. Our script then stops after 0.2 s, which is safe but surprising.
- **Fix:**
  - Use a dedicated background reader thread that does nothing but `recv` and parse into a lock-free latest-state slot.
  - Use a separate writer, driven by received packets (see 2.8).
  - Never touch sockets from the GH solve thread.
  - [U] The UR reference client counts skipped packages (`skipped_package_count`). Do the same and expose it as a diagnostic.

**2.6 Number of RTDE clients [C].**
- 3 clients before 3.11 / 5.5. After that, "six in total" RTDE plus fieldbus clients (release-note text quoted on the forum).
- "Activating Profinet or Ethernet/IP will act as one client."
- Extra clients "receive an OK… connection is closed by the UR after maybe 1 second".
- Sources: https://forum.universal-robots.com/t/limits-of-rtde-clients/5970 , https://forum.universal-robots.com/t/rtde-outputs-only-two-clients/3673
- **Fix:** use one RTDE connection for both directions. Detect a close soon after START and report the likely cause.

**2.7 Rates [V].**
- CB3 sends at 125 Hz; e-Series at 500 Hz. Source: remote-control article table, https://www.universal-robots.com/articles/ur/interface-communication/remote-control-via-tcpip/ ; ur_rtde quick start.
- With protocol v2 the output frequency can be 1..500 Hz, and the controller sends every floor(500/f) cycles (RTDE guide).
- URScript minimal step: "For the e-series the minimal timestep is 2ms and the CB series is 8ms." [C] https://forum.universal-robots.com/t/how-to-track-a-pre-computed-trajectory-using-speedj-command/13838 ; [V] the same 0.008/0.002 split is in UR's `external_control.urscript`.
- **Fix:** request 125 Hz on all platforms. That is enough for speedj streaming, and on e-Series it lowers Windows load. In the script, use `get_steptime()`, never a hard-coded 0.008.

**2.8 Stale-data detection.**
- [V] `timestamp` (DOUBLE) is "Time elapsed since the controller was started [s]".
- **Fix [U]:**
  - Flag stale if `timestamp` does not increase, or if two consecutive packets are more than 3 periods apart.
  - Flag "controller restarted" if `timestamp` jumps backwards.
  - Record the PC arrival time as well; the spread between the two clocks shows network jitter.

**2.9 Windows timing and sockets.**
- [V] `timeBeginPeriod`: since Windows 10 2004 it is per process, and "Starting with Windows 11, if a window-owning process becomes fully occluded, minimized… Windows does not guarantee a higher resolution than the default system resolution." Source: https://learn.microsoft.com/en-us/windows/win32/api/timeapi/nf-timeapi-timebeginperiod
  - **Impact:** a `Sleep(8)`-driven writer can drop to ~64 Hz when Rhino is minimised.
  - **Fix:** write one input package per received output package, so the robot is the clock. That is the pattern of ur_rtde and the UR client library.
- [V] Nagle is on by default (`Socket.NoDelay` = false), and Windows delayed-ACK can add up to ~200 ms to small writes. Source: https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.nodelay , https://learn.microsoft.com/en-US/troubleshoot/windows/win32/data-segment-tcp-winsock
  - **Fix:** set `NoDelay = true` on the RTDE, 30002 and dashboard sockets.
- [V] ur_rtde suggests REALTIME_PRIORITY_CLASS on Windows, which "might need to run as Administrator". Source: https://sdurobotics.gitlab.io/ur_rtde/pages/core_concepts/guides/realtime_setup.html
  - [U] For a GH plugin, AboveNormal/Highest *thread* priority on the I/O thread is enough. Do not raise Rhino's process class.

**2.10 Register precision [C/U].** A forum user reports a double written to `input_double_register_24` came back with float precision. Irrelevant for joint speeds; do not use the registers for high-precision positions without testing. Source: https://forum.universal-robots.com/t/rtde-precision-lost-from-double-to-float-precision/7623

**2.11 No authentication [V].**
- CVE-2020-10264: the RTDE interface on 30004 allows unauthenticated reading and writing of registers and outputs on CB3 3.3+ and e-Series 5.0+. UR's mitigation is SSH tunnelling or restricting access. Source: https://nvd.nist.gov/vuln/detail/CVE-2020-10264
- The same applies to 30002 on CB3 (no Local mode).
- **Impact:** any device on the student network can write our registers, or replace our program.
- **Fix:** document "use an isolated robot network". On 5.10+, recommend the inbound-subnet restriction (1.3).

---

## 3. Motion: speedj, slider, stops, program replacement

**3.1 speedj semantics.**
- [V] Parameters: `qd` joint speeds [rad/s]; `a` "joint acceleration [rad/s^2] (of leading axis)"; `t` "time [s] before the function returns (optional)". Source: ur_rtde API copy of the manual text, https://sdurobotics.gitlab.io/ur_rtde/pages/reference/api.html
- [C] "The function will return either when the target speed is reached or after the specified time." (forum, 13838)
- **Impact (CRITICAL):** without `t`, or with a large `t`, `speedj` blocks until the target speed is reached. At a = 0.5 rad/s² and qd = 1 rad/s that is 2 s, during which our loop **cannot check the counter**. The 0.2 s timeout becomes 2 s or more.
- **Fix:** in the loop use `speedj(qd, a, get_steptime())`, one call per controller cycle. This is the UR pattern:
  - `external_control.urscript` uses `speedj(qd, 40.0, steptime)`.
  - ur_rtde's speed thread loops `speedj(target, a=acceleration, t=time)`.
  - Sources [V]: https://raw.githubusercontent.com/UniversalRobots/Universal_Robots_Client_Library/master/resources/external_control.urscript , https://gitlab.com/sdurobotics/ur_rtde/-/raw/master/scripts/rtde_control.script
- [C] One forum user found `t = 0` produced no motion, so never send 0.
- [U] Whether the arm keeps moving or decelerates when `speedj` returns and the next statement is not a motion command was not found in an HTML source. Always end with an explicit `stopj(a)`.

**3.2 Acceleration and jerk [V/U].**
- `a` limits only the leading axis' acceleration. There is no jerk limit, so a step in commanded speed produces an acceleration step.
- UR's driver uses a = 40 rad/s² and relies on the client to send smooth velocity profiles.
- [C] "high accelerations with sudden change of trajectory" are a documented cause of C153 protective stops: https://www.universal-robots.com/articles/ur/robot-care-maintenance/preventive-actions-for-error-code-c153-protective-stop-joint-positions-deviates-from-path/
- **Fix:**
  - Rate-limit and low-pass the target velocity on the PC (jerk-limited ramp).
  - Use a moderate `a` in the script (for example 1–3 rad/s²) as a second limit.
  - Clamp per-joint `qd` to a user-set maximum well below the robot's limits.

**3.3 Stop behaviour and stopping distance (CRITICAL to document).**
- [V] UR's driver, on loss of the PC, calls `stopj(STOPJ_ACCELERATION)` with `STOPJ_ACCELERATION = 4.0` and then exits the script. ur_rtde's `speedStop(a)` kills the speed thread and calls `stopj(a)`.
- [U] Our worst case is s ≈ v·T_timeout + v²/(2a). Example: 1 rad/s, 0.2 s timeout, a = 2 rad/s² gives 0.45 rad ≈ 26° of base rotation. At 1.3 m reach (UR10) that is about 0.6 m of tool travel after the PC dies.
- **Fix:**
  - Default timeout 0.05–0.1 s (6–12 CB3 cycles), still far above normal jitter.
  - Default speed cap, for example 0.3 rad/s, in a "student" mode.
  - Deceleration 3–4 rad/s².
  - Show the computed worst-case stopping distance in the UI.
  - After a timeout the script should **stop and exit**, not resume when the counter starts moving again. UR requires a deliberate action to resume (7.3).

**3.4 Own counter vs `rtde_set_watchdog` [V].**
- `rtde_set_watchdog(variable_name, min_frequency, action='pause')`, with actions "ignore", "pause" or "stop".
- "All watchdogs are removed on program stop."
- "Only one watchdog is necessary per RTDE input package…" (manual page above).
- ur_rtde uses it only on request (`setWatchdog`): `rtde_set_watchdog("input_int_register_0"|"…_24", watchdog_min_frequency, "stop")`.
- [C] A missing-update watchdog in "pause" mode surfaces as protective stop "C207A0/C207AD Fieldbus input disconnected": https://forum.universal-robots.com/t/protective-stopfieldbus-input-disconnected/320
- **Impact:**
  - The watchdog only checks that *RTDE packets* arrive. It does not catch a frozen GH logic while the I/O thread keeps sending.
  - Our counter catches a frozen app only if the counter is incremented by the *application* path, not by the I/O thread.
  - [U] Which deceleration the "stop" action uses is not documented in HTML.
- **Fix:**
  - Keep our counter as the main mechanism, with a controlled `stopj`. Increment it only when the GH side has produced a fresh target within, say, 100 ms; otherwise send zero speeds.
  - Add `rtde_set_watchdog("input_int_register_<n>", 5, "stop")` as a backup for the case where our script loop itself is stuck.

**3.5 Speed slider and speed scaling.**
- [V] "The robot will scale down the execution speed if its safety limits or speed slider require it." This is stated for the `speedl` twist controller; [U] it is very likely the same for `speedj`, so test it.
- [V] RTDE `speed_scaling` "should be equal to the value shown by the speed slider position", and `target_speed_fraction` is "the fraction to which execution gets slowed down by the controller". Source: https://raw.githubusercontent.com/UniversalRobots/Universal_Robots_ROS2_Driver/main/ur_controllers/doc/index.rst
- An RTDE client can claim `speed_slider_mask/fraction`. The ROS driver does, so the two would conflict.
- **Impact:** the PC's predicted pose drifts from the real one if it integrates commanded speeds. Users think the plugin is "laggy".
- **Fix:** never integrate commands for position; always use `actual_q`. Show the slider value. Do not claim the slider in the input recipe unless the user enables it.

**3.6 Joint limits and singularities.**
- [V] Protective-stop codes: "C150 position close to joint limits" and "C154 position in singularity". Source: https://www.universal-robots.com/articles/ur/robot-care-maintenance/understanding-protective-stops/
- [V] "Moving too close to singularity can result in an unexpected increase in joint speed which will generate Protective Stops." Source: https://www.universal-robots.com/articles/ur/robot-care-maintenance/protective-stop-cb3-service-note/
- [V] Joint position limits account for stopping distance, so "the robot motion will slow down before the limit is reached". Joint Speed Limit exists to limit risks such as singularities. Source: https://www.universal-robots.com/manuals/EN/HTML/SW10_11/Content/prod-usr-man/complianceUR5e/PolyX_SW/psx_safety_func.htm
- **Impact:** if the plugin turns Cartesian or gamepad input into joint speeds through a Jacobian inverse, joint speeds blow up near wrist, elbow or shoulder singularities. The result is protective stops, or real hazards at high speed.
- **Fix:**
  - Damped least squares with a manipulability threshold.
  - Scale the whole velocity vector, not individual joints, so the direction is kept.
  - Predict `q + qd·(T_timeout + stop time)` and zero any component that would cross the installation's joint limits plus a margin. CB3 defaults are ±360°; users may have tighter safety limits.

**3.7 Program replacement (CRITICAL).**
- [V] Sending URScript to the primary or secondary interface "stops any running program on the robot"; to avoid this, send a secondary program (`sec`), which "may not take any physical time". Sources: https://raw.githubusercontent.com/UniversalRobots/Universal_Robots_ROS2_Driver/main/ur_robot_driver/doc/usage/script_code.rst , https://www.universal-robots.com/articles/ur/programming/secondary-program/
- Consequences:
  - Our send kills whatever the owner of the robot was running.
  - Any later send, by the Robots plugin, another student or RoboDK, kills our loop.
  - Pressing Play on the pendant also starts a different program. [U] On e-Series in Remote mode the pendant cannot start programs.
- **Fix:**
  - Before sending, if `runtime_state == 2` and the session heartbeat is not ours, ask for confirmation.
  - The Robots-plugin upload path must first stop our streaming (zero speeds, let the script exit) and then send.
- **Detection:**
  - Script echoes the session ID and an incrementing heartbeat in an output int register.
  - The PC requires both, plus `runtime_state == 2` and bit 1 of `robot_status_bits` (program running).
  - Wrong ID or stalled heartbeat means *"Our program is no longer running (replaced or stopped)"*.

**3.8 Do not use dashboard `programState` for scripts.**
- [C] For a script sent over 30002, `programState` returns `STOPPED` while `running` returns true. The report is from a UR5e: https://forum.universal-robots.com/t/difference-between-programstate-and-running-dashboard-server/21422 . [U] Same on CB3 3.15.
- **Impact:** check (d) in our design would report "not running" while our script moves the robot.
- **Fix:** use RTDE `runtime_state` plus the heartbeat. At most use dashboard `running`. Make the dashboard optional; it does not exist on PolyScope X.

**3.9 Script errors are only visible on the primary interface [V].**
- Runtime Exception messages (line, column, text) are "primary only" (30001/30011). The secondary interface 30002 carries only state and Version. Source: https://docs.universal-robots.com/tutorials/communication-protocol-tutorials/primary-secondary-guide.html
- **Fix:** keep a reader on 30011 (read-only, available in Local mode) and show runtime exceptions in GH, for example a register index out of range on CB3 < 3.9.
- [C] PolyScope updates have broken uploaded scripts before; ur_rtde failed to start its script on 5.22: https://gitlab.com/sdurobotics/ur_rtde/-/work_items/334

**3.10 servoj vs speedj (best practice) [V/C].**
- `servoj(q, t, lookahead_time [0.03,0.2], gain [100,2000])` tracks positions. [C] Its gain and lookahead behave similarly in URSim and on the real robot.
- speedj is the natural choice for jog or teleoperation and is what UR's `forward_velocity_controller` uses.
- **Fix:** keep speedj for interactive velocity streaming. Use servoj only for time-parameterised paths, with a lookahead of about 0.1 s.

---

## 4. Robot identification and kinematics

**4.1 Model and serial.**
- [V] Dashboard `get robot model` / `get serial number`: CB3 ≥ 3.12, e-Series ≥ 5.6 (client library table; e-Series dashboard table). PolyScope X: Robot API only.
- [U] Whether `get robot model` distinguishes UR10 from UR10e. Combine it with the major version.

**4.2 Primary interface data [V]** (source: primary-secondary guide).
- **Version message:** "the first package sent on both the primary and secondary client interfaces". It carries the major, minor, bugfix and build numbers.
- **ConfigurationData:** sent "once after the client connection is established". It includes `robotType`:
  - UR5 = 1 (also UR7e)
  - **UR10 = 2 (also UR12e)**
  - UR3 = 3
  - UR16 = 4
  - UR18 = 5
  - UR8 Long = 6
  - UR20 = 7
  - UR30 = 8
  - UR15 = 9
  - `robotSubType` is undocumented.
- **KinematicsInfo:** checksum, DH (theta, a, d, alpha) and calibrationStatus. Sent "upon leaving initialization mode and when the kinematics configuration has changed".
- [V] UR's calibration extractor requires "The robot must be powered on (can be idle)". Source: https://docs.universal-robots.com/Universal_Robots_ROS2_Documentation/rolling/doc/ur_robot_driver/ur_robot_driver/doc/installation/robot_setup.html
- [U] KinematicsInfo may not arrive while the robot is still initialising.

**4.3 Calibrated DH values cannot be compared one by one [V].**
- The DH data from the robot can contain "quite large" compensating `d` values on joints 2 and 3. UR's example has one link at "439 m" from the base. Source: https://raw.githubusercontent.com/UniversalRobots/Universal_Robots_ROS2_Driver/main/ur_calibration/doc/algorithm.rst
- [V] Without the calibration, end-effector positions "might be off in the magnitude of centimeters" (ur_calibration README).
- **Fix:** do not check `|dh − nominal| < tol` per parameter. Instead:
  - (a) `robotType` + major version must match the selected model (CB3 UR10 = type 2 on major 3);
  - (b) compute FK with the *received* calibrated DH at `actual_q`, add RTDE `tcp_offset`, and compare with `actual_TCP_pose`. This tests the parser and TCP. Within 0.5 mm and 0.1° expected [U];
  - (c) compute FK with the plugin's *nominal* model at the same `q`. A difference over about 5 mm means a wrong model, wrong mounting, or that the calibrated chain must be used.

**4.4 Why refuse on mismatch.**
- With the wrong model, IK and collision checks in Grasshopper are wrong by centimetres to decimetres.
- Joint speed limits differ between models, so a profile validated for one can trigger protective stops on another.
- The `robotType` collision (UR10 vs UR12e, UR5 vs UR7e) means type alone is not enough.
- **Fix:** refuse with *"Connected robot is a UR10 (CB3, PolyScope 3.15.8) but the definition selected in Grasshopper is UR10e. Select the matching robot, or the calibrated kinematics read from the robot."* Offer "use robot's calibrated kinematics".

---

## 5. Network on student laptops

**5.1 Subnet collisions [V/U].**
- Robots are often set to 192.168.1.x or 192.168.0.x, the same as most home routers [U].
- With Wi-Fi and Ethernet both in the same /24, Windows picks the route by metric. Automatic metric is based on link speed and usually prefers wired [V]. The wireless route can still win, and replies can leave through the wrong NIC. Source: https://learn.microsoft.com/en-US/troubleshoot/windows-server/networking/automatic-metric-for-ipv4-routes
- **Fix:**
  - At connect, list the local adapters (`NetworkInterface.GetAllNetworkInterfaces`). Warn if more than one adapter has an address in the robot's subnet, or if the best route to the robot uses a Wi-Fi or VPN adapter: *"Your Wi-Fi is on the same subnet as the robot (192.168.1.0/24). Turn Wi-Fi off, or give the robot a subnet such as 10.10.x.x."*
  - Recommend lab robots use an uncommon subnet.
  - Avoid 192.168.56.0/24, which is the VirtualBox host-only default; UR's URSim docs also use it.

**5.2 Static IP needs admin rights [V/C].**
- [V] Adding an IP address fails with ERROR_ACCESS_DENIED: "The user attempting to make the function call is not an administrator." Source: https://learn.microsoft.com/en-us/windows/win32/api/iphlpapi/nf-iphlpapi-addipaddress
- [C] Membership of "Network Configuration Operators" can delegate this, but the behaviour is inconsistent on Windows 10/11 (Q&A threads, for example https://learn.microsoft.com/en-us/answers/questions/1300752/how-to-allow-user-to-change-his-ip-address-on-wind).
- **Impact:** students on university-managed laptops may not be able to set a static IP at all.
- **Fix:**
  - Lab-side DHCP. A small router or switch with DHCP on the robot network is best: the robot keeps a static IP and the PC gets an address automatically.
  - Or lab-provided pre-configured USB-Ethernet adapters.
  - Document the `netsh interface ipv4 set address` one-liner for those who have admin rights.

**5.3 VPNs [V/C].**
- Full-tunnel corporate or university VPNs can capture the local subnet.
- Cisco Secure Client has an "Allow local (LAN) access when using VPN (if configured)" option, and even with it, full-tunnel setups may still block LAN access. Source: https://www.cisco.com/c/en/us/support/docs/security/secure-client-5/221024-configure-local-lan-access-for-secure-cl.html , https://www.cisco.com/c/en/us/support/docs/security/secure-access/225498-enable-local-lan-access-for-printing.html
- **Fix:** detect a VPN adapter on the route to the robot (5.1) and tell the user to disconnect.

**5.4 PC firewall [V].**
- Windows Firewall blocks unsolicited inbound traffic and allows outbound by default. Source: https://learn.microsoft.com/windows/security/operating-system-security/network-security/windows-firewall
- Our outbound-only design avoids the firewall prompts that External Control and the ROS driver need, since the robot connects back to the PC there.
- [U] Third-party or corporate endpoint firewalls may still block outbound traffic to private ports. The "refused vs timeout" diagnostic helps here.

**5.5 Wi-Fi, latency, jitter [V/C].**
- [V] UR does not guarantee primary/secondary/realtime timing; for time-critical work, use RTDE (remote-control article).
- [V] UR's client library recommends a direct connection "to minimize network disturbances".
- [C] Wi-Fi shows much higher jitter than wired links (general literature, for example https://arxiv.org/pdf/1707.07540).
- **Impact:** with a 0.05–0.2 s timeout, Wi-Fi drop-outs cause stops. That is safe, but it frustrates users.
- **Fix:**
  - Require wired Ethernet for streaming. Allow Wi-Fi only for state display.
  - Use the 2-s inter-arrival test at connect.
  - Keep the counter timeout ≥ 10 cycles, so that one or two late packets do not trip it.

**5.6 Robot network isolation.** See 2.11: nothing on 29999/30002/30004 is authenticated.

---

## 6. URSim for testing

- **Images [V]:**
  - `universalrobots/ursim_cb3` (`-e ROBOT_MODEL=UR10`; ports 5900 VNC, 6080 web VNC; "-p 29999:29999 … similar approach can be used to expose other interface ports"): https://hub.docker.com/r/universalrobots/ursim_cb3 . [C] The tags page lists `3.15` and `3.15.8` (search snippet).
  - `universalrobots/ursim_e-series`.
  - `universalrobots/ursim_polyscopex`: `--privileged`, web UI on port 80, the PolyScope X SDK is "currently in beta", and SDK licence terms apply. Source: https://hub.docker.com/r/universalrobots/ursim_polyscopex
- **Ports and safety [V]:** UR's script publishes 30001–30004 (and 29999 for CB3 / PolyScope 5). Bind the GUI to `127.0.0.1` ("keeps the GUI off your LAN"). Source: https://raw.githubusercontent.com/UniversalRobots/Universal_Robots_Client_Library/master/doc/setup/ursim_docker.rst
- Suggested command [U, assembled]: `docker run --rm -it -e ROBOT_MODEL=UR10 -p 127.0.0.1:6080:6080 -p 127.0.0.1:29999:29999 -p 127.0.0.1:30001-30004:30001-30004 -p 127.0.0.1:30011-30013:30011-30013 universalrobots/ursim_cb3:3.15.8`, then connect the plugin to 127.0.0.1.
- **Windows [C]:** Docker Desktop and WSL2 users could not reach the container's private IP. Fixes: a custom Docker network with a static IP, or the WSL virtual adapter IP. Port-mapping to localhost is the simplest path. Source: https://forum.universal-robots.com/t/cannot-access-robot-interface-from-docker-running-on-windows/27124
- [C] The e-Series image can abort with "unable to allocate file descriptor table – out of memory". Fix: raise the max open files (for example `--ulimit nofile=…`). Source: https://forum.universal-robots.com/t/docker-ursim-e-series-library-initialization-failed-unable-to-allocate-file-descriptor-table-out-of-memory/36232
- **Limitations [C]** (forum, https://forum.universal-robots.com/t/expected-modifications-when-moving-from-ursim-offline-simulator-to-actual-hardware-robot/13352):
  - force mode and force feedback do not work;
  - the EtherNet/IP driver does not work;
  - cycle times are idealised;
  - "You will not see many safety related stops because the safety control board system is not present in the simulator";
  - joint efforts ignore payload (https://forum.universal-robots.com/t/what-behaviors-does-ur-sim-simulate/20709).
  - [U] A container on a Windows laptop is not real-time, so RTDE timing statistics from URSim are not representative.
- **What URSim is good for:**
  - recipe and version gating;
  - `IN_USE` handling (a forum user reproduced the fieldbus conflict in URSim by enabling PROFINET or EtherNet/IP);
  - Remote/Local and Services behaviour on the e-Series and X images;
  - program replacement and heartbeat;
  - speed slider effect;
  - stopping behaviour after a PC kill.
- **What URSim is not good for:** protective-stop thresholds, singularity stops, network jitter, and final stopping distances. Test those on the real arm at low speed.

---

## 7. Safety and liability

**7.1 What the robot's safety system covers [V].**
- Safety functions are "constructed according to EN ISO13849-1 with Performance Level d (PLd) using a category 3 architecture": joint position and speed limits, safety planes, tool orientation, TCP speed and force, momentum, power, stopping time and distance.
- A violation or fault gives Stop Category 0.
- Limits slow the motion before they are reached.
- **"The end effector is not protected by the UR safety system."**
- Source: https://www.universal-robots.com/manuals/EN/HTML/SW10_11/Content/prod-usr-man/complianceUR5e/PolyX_SW/psx_safety_func.htm
- **Impact:** the safety configuration on each user's robot is the real limit. The plugin cannot rely on the robot to stop collisions with fixtures or people beyond its force and power limits. The TURCK/Modbus gripper is entirely outside UR's safety system; an e-stop of the arm does not stop the gripper unless it is wired to do so [U].

**7.2 Integrator responsibility [V].**
- "The application risk assessment is the responsibility of the integrator", using ISO 12100 and ISO 10218-2 (ISO/TS 15066 for collaborative applications).
- It "must be conducted before the robot application is powered on for the first time".
- Source: https://www.universal-robots.com/manuals/EN/HTML/SW5_24/Content/prod-cable40m/risk_assessment.htm
- [V] "Test all functions and the robot program separately"; using untested external machinery "can increase the risk of injury". Source: https://www.universal-robots.com/manuals/EN/HTML/SW10_12_1/Content/prod-CB5/cb_warnings_cautions.htm
- [V] UR on external TCP/IP control: "These options are for advanced users…" and "These options are NOT directly supported by UR." (remote-control article).

**7.3 Protective stops [V].** "A deliberate action by a user shall be required to resume operation." A protective stop warning "SHALL NOT be reset without a review to determine the fault's root cause." Source: https://www.universal-robots.com/articles/ur/robot-care-maintenance/understanding-protective-stops/ . Our manual re-send button is consistent with this. **Never** send `unlock protective stop`, `power on` or `brake release` automatically.

**7.4 Practices of other tools [V/C].**
- RoboDK's game-controller add-in:
  - hold-to-move trigger ("Please press the safety trigger!");
  - blocks moves that change robot configuration (wrist flip);
  - refuses targets near singularities.
  - Source: https://robodk.com/doc/en/Addin-Game-Controller-Safety-Features.html
- ur_rtde recommends testing against the simulator "before touching a real robot" (quick start).
- UR's driver exits its script and calls `stopj(4.0)` when the PC stops talking.
- The Robots plugin (visose) is MIT-licensed, and its README shows no safety disclaimer [V].
  - [C] Its users report that programs over ~2000 lines must be uploaded by SFTP (robot SSH, default password `easybot`), not by socket: https://forum.universal-robots.com/t/how-to-run-a-long-script-from-grasshopper-in-ur10e/34046
  - **Impact for "later: Robots plugin uploads via 30002":** large programs fail silently. SFTP needs SSH, which is often disabled or uses a changed password on 5.17+. Every upload kills our streaming script (3.7).

**7.5 Recommended warnings and UI safeguards.**
- First-run dialog to acknowledge:
  - *"This plugin moves a real robot directly from your PC. The robot's safety configuration is your only hard limit; the plugin is not a safety device. You (the integrator/user) must perform a risk assessment (ISO 12100 / ISO 10218-2) before use. Keep the e-stop within reach, start at low speed, test in URSim first. The gripper is not covered by the robot's safety system."*
- Hold-to-enable (deadman) button or gamepad trigger in GH. Release means zero speed, then stop.
- Default speed cap; deceleration and timeout as in 3.3, plus the worst-case stopping distance shown in the UI.
- Show the robot's safety mode, speed slider value, and "who owns the program" (heartbeat) at all times.
- Log every send and every stop with its cause.

---

## Prioritised list

### Critical
1. **Register collision.** The fixed `input_double_register_24..29` and int counter clash with OnRobot (24–35 / 24–27), Remote TCP (24–31 / 24–26), ur_rtde upper-range, and fieldbus claims. **Fix:** configurable register block embedded into the generated script; auto-probe on `IN_USE`; clear message (2.4).
2. **`speedj` blocking.** Without `t` it blocks until the target speed is reached, which disables the 0.2 s watchdog. **Fix:** `speedj(qd, a, get_steptime())` once per cycle; explicit `stopj(a)`; never `t = 0` (3.1).
3. **Stopping distance and auto-resume.** **Fix:** shorter timeout (0.05–0.1 s), speed caps, show worst-case distance, script **exits** after a timeout and never resumes by itself (3.3, 7.3).
4. **Program replacement and status detection.** Any 30001/30002 send stops the running program; dashboard `programState` shows STOPPED for socket scripts. **Fix:** session ID + heartbeat in an output register + RTDE `runtime_state`; confirm before replacing a foreign program; coordinate with the Robots upload (3.7, 3.8).
5. **Platform preconditions.** e-Series needs Remote mode, and the 30002 socket must be opened after switching. 5.10+/5.17+/PolyScope X may have services disabled; PolyScope X has no dashboard. **Fix:** "refused vs timeout" diagnosis, `is in remote control`, dashboard optional, specific messages (1.2–1.4).
6. **Robot or model mismatch.** **Fix:** `robotType` + major version + FK check against `actual_TCP_pose` with `tcp_offset`; refuse on mismatch; never compare calibrated DH per parameter (4.3–4.4).
7. **RTDE reader starvation.** The robot closes RTDE on buffer overflow. **Fix:** dedicated reader thread; writer clocked by received packets; app-level freshness gates the counter (2.5, 2.9, 3.4).

### Important
8. **Version gating.** CB3 ≥ 3.9 for the registers; `safety_mode` on CB3 vs `safety_status` on 5.4+; handle `NOT_FOUND`; try protocol v2 with v1 fallback (1.1, 2.1).
9. **Stale inputs.** Registers keep their last values. Zero them at start and end; the script waits for counter changes before the first `speedj` (2.2).
10. **RTDE client limit.** 3 before 3.11/5.5, 6 total after, fieldbus counts. Use one connection; detect early close (2.6).
11. **Network diagnostics.** Same-subnet Wi-Fi, VPN capture, no admin rights for a static IP, Wi-Fi jitter. Recommend lab DHCP and wired links (5.1–5.5).
12. **Singularity and joint-limit handling on the PC.** DLS, vector scaling, predicted-limit clamp (3.6). Jerk-limited ramps (3.2).
13. **Speed slider.** Display `speed_scaling` and `target_speed_fraction`; do not claim the slider input; use `actual_q`, not integrated commands (3.5).
14. **Runtime-exception reader on 30011.** Show script errors in GH (3.9).
15. **Security.** Unauthenticated RTDE and 30002 (CVE-2020-10264). Isolated robot network; 5.10+ subnet restriction (2.11, 1.3).
16. **Safety UX.** First-run acknowledgement, deadman, defaults, logging. The gripper is outside UR safety (7.1, 7.5).

### Minor
17. `Socket.NoDelay = true` on all sockets (2.9).
18. Windows timer behaviour when Rhino is minimised (Windows 11). The packet-clocked writer avoids it (2.9).
19. Backup `rtde_set_watchdog(..., "stop")` in addition to the counter (3.4).
20. URSim: bind ports to 127.0.0.1; FD-limit issue; know the limitations (no safety board, idealised timing) (6).
21. Possible float precision of RTDE registers (unverified) (2.10).
22. Dashboard client: read the welcome line first; use timeouts; treat it as optional (1.4).

### Items left unverified (test on URSim or the robot)
- The CB3 version that introduced RTDE protocol v2 / `output_frequency`, and `rtde_set_watchdog`.
- Whether `t` was ever required for `speedj` on early CB3. Whether the arm keeps moving or decelerates after `speedj` returns with no follow-up motion command.
- Whether the speed slider scales `speedj` (documented for `speedl`; very likely the same).
- The deceleration used by the `rtde_set_watchdog` "stop" action.
- Dashboard `programState` vs `running` behaviour for socket scripts on CB3 3.15 (reported on a UR5e).
- Whether `get robot model` distinguishes UR10 from UR10e.
- The exact default on/off state of each Service on new PolyScope 5.17+ robots.
- Whether 30002 on PolyScope X needs Remote mode, and which Service toggle covers it.
- Whether a half-open RTDE connection (cable pulled) keeps registers claimed (`IN_USE`) until the controller times it out.
- Whether URCaps claim their registers at boot or only while their program node runs.
