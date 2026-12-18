# ROS 2 category and the DDU-UR10-ROS2 environment

Status: phase 1 (read-only + planning) works against the simulation. Tracking issue: YL-Lyx/ddu-ur10#1.

## What it is

An optional Grasshopper subcategory **ROS 2** in the DDU UR10 tab. MoveIt 2 finds collision-free paths, does
collision-aware IK and checks whole programs; the results come back as Robots `JointTarget`s, so Create Program,
Program Simulation, EGH Action and Remote stay unchanged. Robot motion stays on the plugin's own path (Robots Remote,
RTDE/URScript) until phase 3.

ROS 2 runs in **DDU-UR10-ROS2**, a WSL 2 distro. Students never type Linux commands: the plugin checks WSL, starts
its installer (Windows asks for administrator rights, then a restart), downloads the distro file, imports it
(`wsl --import`, no administrator rights) and starts and stops it. Without it, the ROS 2 components show
"not connected" and everything else works as before.

```
Grasshopper (Rhino, Windows)                         WSL 2: DDU-UR10-ROS2
  ROS components ── RosbridgeClient ── ws://127.0.0.1:9090 ── rosbridge_server ── move_group (MoveIt 2)
  (DDU.UR10.Core/Ros, BCL only)          (localhost forwarding)                    ur_robot_driver (mock in "sim")
```

## Environment

| Item | Value |
|---|---|
| WSL distro name | `DDU-UR10-ROS2` |
| Base | Ubuntu's official 24.04 WSL image (`releases.ubuntu.com/noble`), checked against `SHA256SUMS` |
| Contents | ROS 2 Jazzy (ros-base, dev tools), MoveIt 2 (move_group, OMPL, Pilz, CHOMP, STOMP, KDL), ur_robot_driver, ur_moveit_config, rosbridge_suite, the DDU packages in `/opt/ddu_ur10_ros2` |
| DDU packages | `ros/src`: `ddu_ur10_description` (UR10 + EGH, gripper as boxes), `ddu_ur10_moveit_config` (groups `ur_manipulator`, `egh_gripper`; TCP link `egh_tcp`, 187.5 mm from `tool0`), `ddu_ur10_bringup` (mock hardware), `ddu_ur10_ros2` (launch files for the plugin) |
| User | `ddu` (uid 1000), passwordless sudo (the Windows user can open a root shell anyway) |
| `/etc/wsl.conf` | no systemd, no Windows PATH |
| Command | `ddu-ur10-ros2 version`, `ddu-ur10-ros2 start sim [port]`, `ddu-ur10-ros2 status` |
| Version | `/etc/ddu-ur10-ros2/version`; installed ROS packages in `/etc/ddu-ur10-ros2/packages.txt` |
| Install folder | `%LOCALAPPDATA%\DDU_UR10\ros2\DDU-UR10-ROS2` |
| Download | GitHub Release asset `DDU-UR10-ROS2-<version>.tar.gz` + `.json` (size, SHA-256); under 2 GB per file |

### Profiles

| Profile | ROS domain | rosbridge | What runs |
|---|---|---|---|
| `sim` | 20 | `ws://127.0.0.1:9090` | mock UR10 + EGH (ros2_control), move_group without RViz, rosbridge + rosapi |
| `real` | – | – | later (phase 3); in phases 1–2 the real robot is driven by the plugin, not ROS |

All WSL distros of a PC share one network, so DDS of different distros on the same domain would mix into one ROS
graph. Domain 20 keeps DDU-UR10-ROS2 apart from a developer's own Ubuntu (DDU uses 0 for its sim and 11 for Ginger).
`ROS_AUTOMATIC_DISCOVERY_RANGE=LOCALHOST` keeps DDS off the LAN. rosbridge listens on 127.0.0.1 only; Windows reaches
it through WSL's localhost forwarding (TCP), with no firewall rule and no portproxy. Use `127.0.0.1`, not `localhost`
(which tries IPv6 first).

### Building

Maintainers only: `pwsh -File ros\distro\build.ps1 -Version <x.y.z>` (WSL 2 and internet needed). It downloads and
checks the Ubuntu image, imports it as the temporary distro `DDU-UR10-ROS2-build`, turns systemd off, runs
`provision.sh` as root (apt + colcon), exports `DDU-UR10-ROS2-<version>.tar.gz`, writes the `.json` and unregisters the
temporary distro. No other distro is started, stopped or changed. Output: `C:\dev\ddu-ur10-ros2-build\out`.

## Plugin side (DDU.UR10.Core/Ros)

| Class | Job |
|---|---|
| `RosbridgeClient` | rosbridge v2 over `ClientWebSocket` + System.Text.Json: subscribe (with `throttle_rate`, `queue_length`), call_service (matched by id, timeout), reconnect re-subscribes. Callbacks run on the receive thread: store the newest value only |
| `RosJointState`, `RosGeometry`, `MoveItRequests` | sensor_msgs/JointState (arm joints reordered by name), geometry_msgs/Pose ↔ `Pose`, `base` ↔ `base_link` (π about z), GetPositionFK |
| `RosEnvironment` | `Check()` (Windows build, WSL, distro, version, plain-words problem), `StartSim()`, `Stop()` (`wsl --terminate DDU-UR10-ROS2`), `Import()`, `Remove()`, `StartWslInstall()` (UAC) |

Frames: Rhino world = pendant Base = UR `base`. Ask MoveIt for poses in `base` (`header.frame_id: base`); MoveIt's
own planning frame is `base_link`.

Diagnostics: `DDU.UR10.Probe ros-env`, `DDU.UR10.Probe ros [ws-uri] [seconds]` (subscribes and calls `/compute_fk`
only) and `DDU.UR10.Probe ros-moveit` (FK, IK, scene, checks and every planner; nothing moves).

### Components (phase 1)

| Component | Job |
|---|---|
| ROS Connect | `Run` finds a running bridge or starts DDU-UR10-ROS2, waits for MoveIt, shares one session; menu: install, import, remove |
| ROS Robot State | live joints, TCP plane, gripper opening |
| ROS Scene | boxes and meshes as obstacles; deleting it removes them; IK, Check and Plan run again when the scene changes |
| ROS IK / ROS FK | planes → JointTargets (optionally collision-free, gripper flip); joints → planes, compared with the plugin's own FK |
| ROS Plan | OMPL, PTP, LIN, CHOMP, STOMP → JointTargets (LIN: one linear Cartesian target per line) |
| ROS Check | targets or a whole Robots program (sampled) → valid / contacts |

Work runs in the background (`RosJobComponent`): a result is kept per input, session and scene version, and the canvas
stays usable. Nothing here sends motion; the targets go through Create Program and Remote as before.

- **Path points.** Plan drops points within `Tolerance`, then has MoveIt check the straight joint moves between the
  kept ones and puts points back where a move would collide (`JointPath.SimplifyCheckedAsync`).
- **OMPL's check step.** MoveIt's default checks a motion every 0.3 rad here; 22–31 % of the plans round the test block
  were then refused by MoveIt's final check. `moveit.launch.py` sets
  `ompl.ur_manipulator.longest_valid_segment_fraction` to 0.001 (0.03 rad): 3 of 150 refused (2 %), median planning
  time 0.3 s instead of 0.1 s. `totg.path_tolerance` made no difference. Plan tries OMPL and STOMP up to three times.
- **PTP, LIN and CHOMP** do not search: they fail when the direct way is blocked (the message says so). LIN also fails
  from the straight-up start pose (singular). CHOMP ignores the planning time and can need 36 s to give up.

### DDU MoveIt relay

rosbridge 2.7.1 creates and destroys a service client for every `call_service`, so each call waits for DDS discovery:
8–10 ms after a start, 28–380 ms after an hour. `ddu_moveit_relay` (package `ddu_ur10_ros2`) keeps the clients and
takes requests as JSON on `/ddu/moveit/request`, answers on `/ddu/moveit/response` (std_msgs/String), also in batches:
1000 checks in about 1.1 s. It relays six asking services only (FK, IK, check, plan, scene, planner list), none that
moves a robot, and keeps at most six requests in flight (move_group's queue holds ten and drops the rest). Without the
relay the plugin uses `call_service`. A request that times out drops the relay only when a ping fails too.

The scene belongs to MoveIt, not to one Rhino: two Rhino sessions on the same bridge see each other's obstacles.

### Phase 1 results (2026-12-18, simulation only, Rhino 9.2 with .NET 10 and Robots 2.4.6)

| Check | Result |
|---|---|
| Rhino 9 with the editor, example definition | Run → planned and checked in 1.7 s (bridge already running); longest UI stall 0.18 s |
| Planned program (OMPL, STOMP) | 4 and 9 targets round the block; 343 and 253 of all samples valid |
| The same goals without planning | 34 of 96 samples collide with the block |
| PTP, LIN, CHOMP on this task | fail with an explanation, as expected; CHOMP after 15 s |
| Run off and on again | disconnects, reconnects, same results |
| ROS FK against the plugin's FK | < 0.001 mm |
| Headless: `DDU.UR10.GH.Smoke -- --ros` | 20/20 |
| Core tests | 156/156 |

### Environment archive, rebuilt 2026-12-18 (not published)

| Check | Result |
|---|---|
| `build.ps1 -Version 0.1.0 -Clean` in one go | 31 min (apt 12.5 min, export 9 min) |
| `DDU-UR10-ROS2-0.1.0.tar.gz` | 966,379,520 bytes, sha256 `4b0695449dab2cd9cf39910f5224b7ee9591adc145ba8c146fc8e4f9c7f5a72a` |
| Imported as a temporary distro | 40 s; 3.4 GB; all 20 files of `ros/src` equal the repository |
| 60 OMPL plans round the test block | 59 succeed (the relay and the OMPL setting are in the archive) |
| Headless: `DDU.UR10.GH.Smoke -- --ros` against it | 20/20, with no other Rhino on the bridge |

Not tested: Rhino 8 with the editor, a PC without WSL, the `real` profile, execution on URSim or a robot.

Try it: `DDU.UR10.GH.Smoke -- --ros-example <file.gh>` writes the definition,
`tools/rhino/Open-Rhino.ps1 -Gh <file.gh> -Rhino <Rhino.exe> -Plugin <build folder>` opens it. Headless Rhino never runs
`GH_Document.ScheduleSolution`, so the smoke test calls the document's timer tick itself.

## Phase 0 results (2026-12-17, Yuxi's PC: Windows 10 19045, WSL 3.0.5, `.wslconfig` memory 6 GB)

| Check | Result |
|---|---|
| First build (`build.ps1 -Version 0.1.0`) | 924 MB (3.4 GB unpacked), without the relay; replaced by the 2026-12-18 build above |
| Packages | move_group 2.12.4, ur_robot_driver 3.10.0, rosbridge_server 2.7.1 (Jazzy apt, 2026-11-05 sync) |
| Import (`wsl --import`, no admin) | 23 s; the target folder must exist first (`RosEnvironment.Import` creates it) |
| First start + `ddu-ur10-ros2 version` | 1.9 s |
| `RosEnvironment.Check()` | Windows 19045, WSL 3.0.5.0, DDU-UR10-ROS2 0.1.0, ready |
| `ddu-ur10-ros2 start sim` | rosbridge on port 9090 after ~4 s, MoveIt "You can start planning now!" after ~8 s |
| Connect from Windows to `ws://127.0.0.1:9090` (bridge bound to 127.0.0.1 in WSL) | 73–103 ms; no portproxy, no firewall rule |
| `/joint_states`, throttle 40 ms | 25.2 Hz (126 messages in 5 s); arm joints reordered by name |
| `/compute_fk` in frame `base`, 3 joint sets | tool0 equals the plugin's nominal UR10 FK: 0.000 mm, 0.0000°; `egh_tcp` = tool0 + 187.5 mm along z: 0.000 mm |
| `/compute_fk` round trip | 30 calls: min 6.3 ms, median 8.1 ms, max 45.4 ms |
| Memory while running | DDU processes ≈ 0.55 GB RSS (ros2_control 113 MB, move_group 94 MB, two Python nodes ~100 MB each) |
| Stop (`wsl --terminate DDU-UR10-ROS2`) | 0.2 s; other distros untouched |
| Client tests (fake rosbridge) | 10/10 pass |

Found on the way:
- **MoveIt finds no controllers** in the sim ("No controller_names specified", "Returned 0 controllers"): planning
  works, executing a trajectory through move_group would not. Not needed before phase 3; the same launch file is
  used by the development setup in `~/DDU_UR10`.
- A JSON request object can sit in one tree only: `CallServiceAsync` now copies its arguments (test added).
- `wsl.exe` started from a Linux working directory prints "Failed to translate '\\wsl.localhost\…'"; harmless, and
  Rhino starts it from a Windows folder.
