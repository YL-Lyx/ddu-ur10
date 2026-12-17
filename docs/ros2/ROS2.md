# ROS 2 category and the DDU-UR10-ROS2 environment

Status: phase 0 (groundwork). Tracking issue: YL-Lyx/ddu-ur10#1.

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

Diagnostics: `DDU.UR10.Probe ros-env` and `DDU.UR10.Probe ros [ws-uri] [seconds]` (subscribes and calls `/compute_fk`
only).

## Phase 0 results (2026-12-17, Yuxi's PC: Windows 10 19045, WSL 3.0.5, `.wslconfig` memory 6 GB)

| Check | Result |
|---|---|
| Build (`build.ps1 -Version 0.1.0`) | `DDU-UR10-ROS2-0.1.0.tar.gz` **924 MB** (3.4 GB unpacked), sha256 `1227b3d95b7a43ac24eae42a3cacae84d10fba42674cf3a50cd99871f211b4be`. The clean build was cut twice (dropped download; WSL shut down from outside at 16:30) and finished by resuming: last part 8 min. A clean build in one go is not timed yet |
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
