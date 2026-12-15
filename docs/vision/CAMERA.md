# Phone Camera: phone camera component design (v0.5, 2026-12-14)

v0.5: renamed after the naming rules in `COMPONENTS.md`: the component DDU Camera is now **Phone Camera** in the
**Camera** panel; the data type DDU Camera Frame is now **Image** (as ROS `sensor_msgs/Image`); the output Frame is now
Image and the old Image output is now Bitmap; the input Mount is now **Hand-Eye**; Intrinsics is now **Camera Info**.
In code: `PhoneCameraComponent`, `CameraImage`, `GH_CameraImage`. The component GUID is unchanged.
v0.4: moved into the repo; stages C0 and C1 built (section 9 says what exists). Changes found while building: own QR
encoder instead of QRCoder, data folders confirmed, firewall rule limited to private addresses instead of the local
subnet, Intrinsics input deferred to the Calibrate component.

**What it is:** a Grasshopper component in the DDU UR10 plugin. Drop it on the canvas and it shows a QR code; scan it with a
phone, tap "Open camera", and the live picture arrives in Rhino. Every Image carries when it was taken and where the camera
was and where it looked, so recognition, localisation, grasping and Robots programming downstream all take their data from here.

It is the C# version of today's `phone_vision` (Python hub + phone web page). It runs inside the Rhino process, so users
need no Python. It is also the common entry point for the vision features the project already has (following people,
gestures, finding the block, grasping, camera self-calibration; see section 7) when they move into the plugin.
Teleoperation is in `../DESIGN.md` (owned by the other session); this file covers vision only.

**Language:** code, comments, UI text (phone page, component descriptions, hints, errors) and these design documents are
all in English, because the plugin is published on Yak and used by DDU students and staff.

---

## 0. Agreed with the teleop session (2026-12-14)

**Repository and ownership**
- Main repo `C:\dev\ddu-ur10` stays on `main` and is used for merges only. Worktrees: `C:\dev\ddu-ur10-teleop` on branch
  `teleop` (teleop session), `C:\dev\ddu-ur10-vision` on branch `vision` (vision session). The vision session reports
  "builds and tests pass", the teleop session merges into `main`; the vision session merges `main` into `vision` when it
  needs teleop changes. Remote (GitHub or not) is Yuxi's decision; until then local only.
- Solution `DDU.UR10.sln`, namespace = project name:

| Path | Owner | Content |
|---|---|---|
| `src/DDU.UR10.Core` | teleop | Rhino-free: pad, teleop, limits, servo, RTDE, Modbus, kinematics, joint history, shared clock |
| `src/DDU.UR10.Vision` | **vision** | Rhino-free: hub, certificates, pairing, frames. May reference Core; Core never references Vision |
| `src/DDU.UR10.Robots` | teleop | Robots 2.x adapter, loaded by reflection only when Robots 2.x is present |
| `src/DDU.UR10.GH` (assembly `DDU_UR10.gha`) | teleop, except `Components/Vision/` | SDK-style project with default globbing, so vision component files need no .csproj edit |
| `src/DDU.UR10.GH/Components/Vision/` | **vision** | Vision components |
| `tests/DDU.UR10.Vision.Tests` | **vision** | |
| `docs/vision/` | **vision** | This file and later vision designs |
| `.sln`, root files, `packaging/`, CI, `THIRD-PARTY-NOTICES.md` | teleop | The vision session asks for changes there |

- The teleop session creates the skeleton (including the Vision project stub) at the start of its stage 0, once Yuxi
  gives the go, and sends the path and first commit.
- Build: only the .NET 9 SDK is installed here, which builds net8.0. No .NET 10 SDK until stage 5 (download needs
  Yuxi's OK), so net8.0 only until then. Rhino 8.31 here runs .NET 8.0.34.

**Shared rules (teleop DESIGN.md section 7, they apply to vision code too)**
- No internet at runtime, with one exception: vision model files, downloaded only when the user clicks Download in the
  model window (`COMPONENTS.md` section 3). The camera itself never connects to the internet; its web pages ship in the
  plugin.
- Data under `DDU_UR10\`, never in the package folder or OneDrive. Vision (confirmed in `../DESIGN.md` section 7):
  machine-specific hub state (CA and server keys, the certificate with this PC's IPs, paired-phone tokens) in
  `%LOCALAPPDATA%\DDU_UR10\vision\hub\`; user data that may roam (camera calibrations, settings) in
  `%APPDATA%\DDU_UR10\vision\`. Reason: `ApplicationData` is the roaming folder and `LocalApplicationData` the
  non-roaming one, so on lab PCs with roaming profiles keys would otherwise be copied to the profile server; and pairings
  only work on the PC whose IP the phone's cookie is bound to.
- Every internal timestamp is `long` Stopwatch ticks from `DDU.UR10.Core.Time.MonoClock.Now`. UTC only for display, logs
  and files, through `MonoClock.ToUtc` / `FromUtc`. (`DateTime.UtcNow` can jump when Windows syncs the clock.)
- `CultureInfo.InvariantCulture` wherever a number becomes text. Unicode paths. No `Assembly.Location` (the phone page
  is an embedded resource anyway).
- try/catch around every background thread loop: an unhandled exception there kills Rhino.
- Everything shuts down when the component is removed, the document closes or Rhino closes, through
  `PluginLifetime.Register(IDisposable)` in the GH project.
- One owner per resource: copy, paste or undo of a Phone Camera must not open a second listener on 8443 (like teleop's
  one connection per robot).

---

## 1. How the user works with it

Requirement: the PC and the phone are on the same network (campus eduroam, lab Wi-Fi, or a phone hotspot).

```
Drop Phone Camera --> QR code on the component --> scan with the phone camera --> first time: accept the certificate warning
      --> paired automatically --> tap "Open camera" --> live thumbnail on the component, outputs start updating
```

- A pairing is remembered for 30 days (as today): next time the phone only opens the page and taps "Open camera".
- If the PC has several usable network adapters (for example Wi-Fi and a phone hotspot), the component shows one QR code
  per address (today's panel does the same).
- The phone page keeps today's script logic and protocol; only its text changes from Chinese to English. iPhone and
  Android need no app.

### The component tells where it is stuck

The hub sees from the server side how far the phone got, so when the connection fails it can name the cause instead of
leaving the user to guess:

| What the hub sees | Where it is stuck | Hint on the component |
|---|---|---|
| QR code shown for 30 s, no connection at all | Network: firewall, not the same network, or the campus network blocks device-to-device traffic | Check the firewall first (section 5, one-click fix); if the firewall is fine, suggest a phone hotspot |
| TLS handshake started, then aborted by the phone | The phone has not accepted the certificate | "On the phone, tap Advanced, then Proceed" |
| Page loaded, pairing failed | QR code already used (each code works once) or wrong PIN | Show a new code and a new PIN |
| Paired, no frames | "Open camera" not tapped, or camera permission denied | "On the phone, tap Open camera and allow the camera"; on iPhone, if the camera is refused, explain the certificate install (as in today's README) |
| Frames stopped for 3 s | Phone locked, page in the background, or network lost | "Phone disconnected: keep the page in front and the screen on" |

---

## 2. Implementing it in C# with the same behaviour

Principle: **the phone page logic, the network protocol, the pairing and the certificate rules stay the same**; only the
PC side moves from Python to C#. So one phone page works with both hubs, and the existing Python tools (`client.py`,
`look.py`, `rtc_video.py`, `track.py`) connect to the C# hub unchanged, which makes them the comparison test.

### 2.1 Item by item

| Today (Python) | In the plugin (C#) | Same / different |
|---|---|---|
| `static/phone.html` | Embedded resource in the .gha, served to the phone | Same script logic and protocol; same `{{V}}` version replacement; text translated to English |
| aiohttp HTTPS server (port 8443) | Own small HTTP/1.1 server: `TcpListener` + `SslStream` | Same endpoints and responses: `/` `/me` `/pair` `/frame` `/rtc` `/ca.crt`; same security headers; 3 MB frame limit |
| `certs.py` (local CA + server certificate holding the LAN IPs) | `CertificateRequest`; name constraints written with `System.Formats.Asn1` (both part of .NET 8 / 10) | Same scheme: ECDSA P-256; the CA is name-constrained to private IP ranges; server certificate valid 390 days (iOS refuses long validity); re-issued when the IPs change |
| Pairing (QR key or 8-digit PIN, each used once; device cookie for 30 days; 5 failures per minute lock the IP) | Ported rule by rule | Same |
| `/frame` rules (JPEG only; one streaming phone at a time, a second one gets 409; late frames dropped by page id and frame number; `X-Hi`, `X-Lag`) | Ported rule by rule | Same |
| Frame buffer (last 40 frames; no new frame for 3 s = disconnected) | Same | Same |
| Sharpness (Laplacian variance) and change score (OpenCV) | Own code on a 240 px grey image, no OpenCV | Down-scaling differs slightly from OpenCV's, so the thresholds are calibrated on the same recorded frames (2.3) |
| WebRTC signalling (`/rtc`, `/api/rtc/offer`, `/api/rtc/answer`; `.local` names replaced by real IPs) | Ported (it only passes SDP text along) | Same |
| PC preview panel `panel.html` (WebRTC picture in a browser) | Eto WebView window in Rhino loading the same `panel.html` | Rhino 8 ships WebView2 (Edge), which decodes the WebRTC video, so C# needs no video decoder |
| Local API on 127.0.0.1:8791 (token, DNS-rebinding guard) | Ported; off by default, switched on from the context menu | When on, Python tools, ComfyUI nodes and Claude can take frames from Rhino |
| `psutil`, adapters chosen by name (Wi-Fi / Bluetooth / hotspot) | `NetworkInterface`, adapters chosen by **type**, not by name | Improvement: adapter names differ on German and other Windows languages. The wired port used for the robot stays excluded (only USB / Bluetooth tethering adapters are allowed besides Wi-Fi) |
| `qrcode` library | Own encoder `QrCode` (byte mode, versions 1-10, all four error levels); its matrices are bit-identical to Python `qrcode` for every level and mask tested | No third-party code at all, so no notice; the package ships no third-party DLLs (agreed) |
| Every 4 s: check for network changes and re-bind | Same, plus the `NetworkChange` events | Same |
| Exits after 2 h without frames | Stops when the component is deleted, Run = false, or Rhino closes | Follows the component |
| Keys and pairings in `~/.phone_vision` | `%LOCALAPPDATA%\DDU_UR10\vision\hub\` (section 0) | Still outside OneDrive |

### 2.2 Why these choices

- **Not `HttpListener`:** listening on anything but localhost first needs `netsh http add urlacl` run as administrator,
  which is not realistic on other people's PCs.
- **Not Kestrel (ASP.NET Core):** Rhino does not ship the ASP.NET Core runtime. `TcpListener` + `SslStream` are part of
  .NET 8 (Rhino 8.21+) and .NET 10 (Rhino 8.36+ default, Rhino 9), need no administrator rights and no extra dependency.
- **No WebRTC video decoding in C# in the first version:** the C# WebRTC library (SIPSorcery) decodes H.264 through FFmpeg,
  which would have to be installed on the user's PC. Frames for the component and for recognition use the JPEG path
  (about 15 frames/s, decoded by .NET itself); the low-latency preview uses WebRTC in the WebView2 window.
  Measured on 2026-12-14: tracking processes only 5 to 9 frames/s (CPU-bound), so the JPEG rate is enough.
- **The hub never starts a connection.** It only answers connections the phone opens. On the development PC, Rhino.exe
  has an outbound block rule for every address outside 192.168.1.x (the robot network); replies on connections the phone
  opened still pass because the firewall is stateful, but anything Rhino.exe started towards a phone on eduroam would
  fail. The WebRTC preview runs in WebView2's own process (`msedgewebview2.exe`), which that rule does not cover.
  `phone.html` and `panel.html` contain no external URLs (checked 2026-12-14): everything is served by the hub.
- **A Windows pitfall:** when `SslStream` is the server, the certificate's private key must not be an ephemeral key,
  or the handshake fails with `No credentials are available` (a Schannel issue). After creating the certificate it is
  re-imported with a persisted key.

### 2.3 Proving the behaviour is the same

1. **Protocol comparison:** a fake-phone script pushes the same JPEG sequence the way `phone.html` does, once to the
   Python hub and once to the C# hub, and compares every answer: pairing rules (single use, lock after 5 failures), 409,
   late-frame dropping, cookie attributes, security headers, every field of `/api/status`.
2. **Existing tools connect directly:** with the local API on, `look.py`, `rtc_video.py` and `track.py` connect to the
   C# hub without a code change, see frames and track.
3. **Sharpness and change score:** compare C# and OpenCV scores on the same recorded frames and calibrate the thresholds
   to the same decisions.
4. **Real phones:** an iPhone (Chrome, Safari) and an Android phone, on eduroam and on a phone hotspot: certificate
   warning, pairing, WebRTC preview in the preview window.

---

## 3. Component design

```
              +------------------------------+
  Run --------+                              +-- Image     Image (one picture with pose and time)
  Session ----+         Phone Camera         +-- Bitmap    Bitmap (for other plugins)
  Hand-Eye ---+  [QR code / live thumbnail]  +-- Pose      Plane (camera position and direction in Rhino world)
  Camera Info +   iPhone . 15 fps . 80 ms    +-- Camera    live stream handle (for continuously running components)
  Rate -------+                              +-- Status    text
  Snapshot ---+                              |
              +------------------------------+
```

| Input | Type | Default | Meaning |
|---|---|---|---|
| Run | Boolean | true | Starts and stops the hub. It starts when the component is dropped, so "drop it and scan" works |
| Session | Session of the teleop component | not connected | Connected = the camera is on the arm (eye-in-hand); each Image uses the joint angles at the moment it was taken |
| Hand-Eye | Plane | not connected | Hand-eye calibration (eye-in-hand): the camera pose in the **flange frame** (phone on the gripper, as in the project today). Comes from Calibrate Camera; Ginger's value can be converted from what `solve_views.py` already solved (4.1). Without Session or Hand-Eye, Pose is empty and only the picture is output |
| Camera Info | CameraInfo (from Calibrate Camera) | not connected | Not built yet. Without it only pixels are given, no rays |
| Rate | Number (Hz) | 2 | How often per second the Grasshopper outputs refresh. 0 = only when Snapshot is pressed |
| Snapshot | Button | | Asks the phone for a fresh high-resolution frame (1600 px), like today's `fresh()` that Claude uses to look |

| Output | Type | Meaning |
|---|---|---|
| Image | Image | Section 4. Connect it to the vision components |
| Bitmap | System.Drawing.Bitmap | The type Rhino and many Grasshopper plugins accept |
| Pose | Plane | Camera optical centre and direction when the picture was taken; empty without Hand-Eye |
| Camera | Camera | Continuously running components (tracking, detection) use it to take pictures on a background thread at their own rate, outside Grasshopper solutions |
| Status | Text | Phone model, frame rate, resolution, latency, address; when not connected, the hint from the table in section 1 |

**Look of the component:** while not connected it draws the QR code and the PIN; once connected it shows a live
thumbnail with one status line below.

**Context menu:**
- Show preview window: WebRTC picture in a WebView2 window (same as `panel.html`).
- Show pairing: large QR code and PIN, for scanning from a distance.
- Network: which adapter address to use.
- Allow phone connections: add the firewall rule in one click, needs an administrator (section 5).
- Forget paired phones: clear the pairings (same as `/api/unpair`).
- Local API for other tools: open the 127.0.0.1:8791 local API.

**Two performance decisions:**
- The live picture in the viewport (camera frustum + image texture) is redrawn by a DisplayConduit and does **not**
  trigger Grasshopper solutions.
- Outputs refresh at Rate, 2 per second by default. Otherwise 15 solutions per second would slow Rhino down as soon as a
  Robots simulation component sits downstream.

**One hub per Rhino:** several Phone Camera components in a file share one hub. Like today, the first version takes frames
from one phone at a time. The data already carries a camera id, so several phones can be added later.

---

## 4. Data type: Image

Named after ROS `sensor_msgs/Image`. Unlike it, it also carries the capture time, the camera pose and the arm's
state, because Grasshopper has no tf tree to look them up in. In code: `CameraImage`, wrapped as `GH_CameraImage`.

**Design rule: an Image describes itself, so every later vision task needs nothing else.** That is: the picture, when it
was taken, where the camera was and where it looked, how pixels map to 3D rays, and the state of the arm at that moment.

| Field | Type | Meaning |
|---|---|---|
| Camera | Text | Which phone (model + pairing id) |
| Seq | Integer | Hub frame number |
| Jpeg | byte[] | The phone's original JPEG, not re-compressed |
| Width, Height | Integer | |
| Captured | long (`MonoClock` ticks) | Estimated capture time = arrival time minus the transfer time the phone measured (`X-Lag`) |
| Arrived | long (`MonoClock` ticks) | `MonoClock.Now` when the JPEG was fully received. Both times have UTC properties for display only |
| Sharpness | Double | Same as today's `sharp`, to pick frames that are not blurred |
| Hi | Boolean | Whether it is a high-resolution Snapshot frame |
| Camera Info | f, cx, cy, k1 (the camera model of `solve_views.py`), scaled to this picture's size | May be empty; not built yet |
| Pose | Plane | Camera optical centre and direction, Rhino world, mm; may be empty |
| Joints | 6 angles (radians) | Joint angles at capture time; may be empty |
| Still | Boolean | Whether the arm stood still around the capture time |

### 4.1 Conventions (aligned with Robots and ROS)

- **Units mm; Rhino world = pendant base frame:** the same frame as the Teleop TCP output in `../DESIGN.md` and as Robots
  target planes.
- **Camera axes follow the optical convention:** Z forward (line of sight), X to the image right, Y to the image bottom,
  the same as OpenCV and the `_optical` frames of ROS REP 103. So the `Pose` plane can be used directly as a Robots target
  plane, with the line of sight as the Robots tool Z axis.
- **Joint angles in radians:** as in Robots and on the UR controller (the other session checked that Robots joint values
  are the controller's radians).
- **The project's existing camera model is kept:** `solve_views.py`, `find_block.py` and `heights.py` share one model:
  one focal length f, principal point cx, cy, one radial distortion k1, with the same Z forward, X right, Y down axes.
  The plugin uses the same model, so Ginger's existing calibration carries over.
- **Different reference point:** the existing calibration stores the camera pose in the **tool frame** (origin at the
  fingertip TCP, 187.5 mm along the flange z axis). In the plugin, Hand-Eye is stored in the **flange frame**, so changing
  the tool or the TCP does not require a new calibration. It is converted once.
- **Intrinsics follow the picture size:** the phone scales its frames between 480 and 960 px depending on the network,
  Snapshot frames are 1600 px, and Ginger was calibrated on 540 x 960 frames. Intrinsics are therefore stored for one
  reference size and scaled to each frame's width and height; when the phone switches between portrait and landscape the
  picture turns by 90 degrees and the intrinsics turn with it.

### 4.2 How it connects to the Robots data flow

```
Phone Camera --Image--> (later) Detect Objects / Locate Objects --> object Plane (world) --> Robots Create Target --> Create Program
     |
     +-- Hand-Eye can also become a Robots Tool with Create Camera Tool (TCP = camera optical centre) --> Robots targets with it = "put the camera here, looking this way"
```

- Robots has no camera or image type, so vision results end up as things Robots knows: **Plane** (for Create Target),
  **Tool** and **JointTarget**.
- **The camera as a Robots Tool:** TCP at the optical centre, Z axis = line of sight. Users can then program "viewing
  poses" directly in Robots: the target plane says where the camera is and where it looks, and Robots solves the inverse
  kinematics. In one program, grasping uses the EGH tool and viewing uses the camera tool. Robots is supported only in
  2.x (decision in `../DESIGN.md` section 11); the Tool is built through the other session's Robots 2.x adapter.

### 4.3 Time, and whether the arm stood still

Already seen while grasping the block: **right after the arm stops, the picture is off by up to 20 mm, so the grasp
waits 4 s** (recorded in the grasp skill). The picture arrives later than the joint angles. Therefore:
- each frame looks up the joint angles at its **estimated capture time** in the Session's joint history
  (`IJointHistory.TryGetJoints`, section 6), not the latest joint angles. Robot states carry the controller's own sample
  time mapped onto the same `MonoClock` (about 1 ms), so both sides are on one clock;
- the estimate is tens of milliseconds off (the phone camera's own delay cannot be measured), so there is also `Still`
  (`IJointHistory.IsStill`): true only if no joint moved faster than 0.002 rad/s in a window around the capture time.
  The window is moved into the past, because the unmeasured camera delay only makes the real capture earlier. Precise
  tasks (grasping, calibration) use only frames with `Still = true`; tracking people may use all frames;
- for `Pose`, the calibrated flange pose (`TryGetFlangePose`, calibrated = true while the teleop program runs on the
  robot) is preferred over the nominal forward kinematics, which can differ by a few mm.

---

## 5. On other people's PCs: network, firewall, installation

### 5.1 Firewall (the most likely blocker)

The phone **connects into the PC**. That differs from teleoperation, which only connects outwards and needs no firewall
setting.

- Measured on the development PC: Windows classifies eduroam as a **Public** network. The only inbound allow rules are
  for `python.exe` (Public, TCP/UDP); **Rhino.exe has no allow rule**. Today's hub works because Python was allowed once.
  In the plugin, Rhino.exe listens, so it has to be allowed again.
- When Rhino first listens, Windows shows "Windows Defender Firewall has blocked some features of this app":
  - **Public networks** must be ticked (eduroam is Public); ticking only Private does not help.
  - A standard user (not an administrator) cannot add the rule from this prompt; an administrator is needed.
  - Pressing Cancel may make Windows add a **block** rule for the program, and block rules win over allow rules. The
    prompt then never appears again and connections silently fail.
- **What the plugin does:**
  - On start, read-only checks: is the current network Public or Private, is there an allow rule for Rhino.exe, is there
    a block rule.
  - Problems are shown on the component, and the context menu offers **Allow phone connections**: one UAC prompt adds a
    rule that allows only Rhino.exe, TCP 8443-8450, from private addresses only (10/8, 172.16/12, 192.168/16, 192.0.0/24,
    the same ranges the certificate is limited to). Not "local subnet": campus networks may put the phone in another
    private subnet. A block rule found is reported for removal.
  - Managed lab PCs without administrator rights need IT to add this rule once. The installation guide says so.

### 5.2 Campus networks that block device-to-device traffic

- Whether devices can reach each other is set by each university's network; eduroam itself has no common rule. Here,
  eduroam allowed it on 2026-12-14 (phone to 172.16.16.41).
- Fallbacks when it fails, in the order of today's README:
  1. **Phone hotspot**, PC joins it. The PC then uses the phone's mobile data.
  2. **Windows Mobile Hotspot**, phone joins the PC. The PC can stay on eduroam without using mobile data (depends on
     the Wi-Fi adapter; to be tested).
  3. Bluetooth tethering: slow, about one frame per second.
- The hub moves to the new address by itself and the QR code on the component follows.
- These hotspot networks do not clash with the robot's wired network (192.168.1.x): iPhone hotspot 172.20.10.x,
  Windows hotspot 192.168.137.x.

### 5.3 Certificate

- The first time, the phone warns that the connection is not secure; the user taps Proceed. It is the PC's own
  self-signed certificate, as today.
- If an iPhone loads the page but refuses the camera: install `/ca.crt` and switch it on under Certificate Trust
  Settings. This CA can only sign private IP addresses, so even if it leaked it could not impersonate a public website.

### 5.4 Runtime

| Item | Status |
|---|---|
| Rhino 8.21+ (.NET 8; .NET 10 by default from 8.36), Rhino 9 (.NET 10) | The APIs used (`TcpListener`, `SslStream`, `CertificateRequest`, `System.Formats.Asn1`, `NetworkInterface`, `System.Drawing`) are all available. Built for net8.0 only until teleop stage 5 adds net10.0 |
| WebView2 | Ships with Rhino 8, used for the preview window; to be confirmed for Rhino 9. Without WebView2 only the preview window is disabled; the component works |
| Dependencies | None: no third-party code or DLLs, no native DLLs, no Python, no FFmpeg, no internet |
| Port | If 8443 is taken, try 8444 to 8450; the QR code carries the port |
| OS | Windows only in the first version (as the teleop part) |
| Privacy | Frames stay in memory, nothing is recorded. Only a save component the user wires up writes to disk. Ask people before filming them (in the user guide) |

---

## 6. Interfaces from the teleop side (agreed 2026-12-14)

| Interface (owner: teleop) | Used for |
|---|---|
| `DDU.UR10.Core.Time.MonoClock`: `Now` (long Stopwatch ticks), `ToUtc(long)`, `FromUtc(DateTime)` | Frame times on the same clock as robot states |
| `IJointHistory` in Core: `TryGetJoints(long t, out double[] q)` (6 rad, interpolated; false outside the 60 s buffer or across a gap > 20 ms), `TryGetFlangePose(long t, out Pose p, out bool calibrated)`, `IsStill(long t, double windowSec = 0.2, double maxJointSpeed = 0.002)`, `Range`. Fed by RTDE at 125 Hz, or by the simulation | `Joints`, `Pose` and `Still` of each frame |
| `UR10Kinematics.Forward(q)` in Core: nominal UR10 CB3 DH, base = pendant Base = Rhino world, flange = UR `tool0`; GH helper `PoseToPlane(Pose, docUnits)` | Pose = flange Plane x Hand-Eye when no calibrated pose is available |
| `IRobotsBridge` in the GH project: `RobotsBridge.Current` (null without Robots 2.x), `MakeTool(name, tcpInFlangeFrame, mesh, massKg, centroid)` | Camera as a Robots Tool. Vision components always output the plain Plane and Mesh, the Tool only when `Current` is not null |
| `PluginLifetime.Register(IDisposable)` in the GH project | The hub stops with the component, the document and Rhino |
| "Notes for IT" in `../DESIGN.md` section 8 (changed by teleop): teleop outbound only, to 192.168.1.x; camera **inbound TCP 8443** (fallback 8444-8450) into Rhino.exe from private addresses; local API 127.0.0.1:8791 loopback only, off by default | Firewalls on university PCs |
| Grasshopper tab "DDU UR10" for the whole plugin (Yuxi confirmed this on 2026-12-14); Phone Camera is in the "Camera" panel (teleop uses "Teleop"; the other vision panels are planned in `COMPONENTS.md`) | Packaging |

Vision code lives in `src/DDU.UR10.Vision` and `src/DDU.UR10.GH/Components/Vision/`; it does not change teleop files.

---

## 7. Vision features the project already has, and where they go in the plugin

All of these were built and tested on Ginger in the last days, all with the phone on the gripper. The Image has
to feed each of them:

| Script today | What it does | Plugin component (names from `COMPONENTS.md`) | What it needs from the Image |
|---|---|---|---|
| `phone_vision/` (hub + phone page) | Wireless phone connection, pairing, live picture | **Phone Camera (this file)** | |
| `track.py` + `me.py` | Faces, recognising one enrolled person (embeddings stored on this PC only), hands, gestures | Estimate Human Pose (face recognition not planned yet) | Camera handle (takes frames in the background at its own rate) |
| `look_for_face.py`, `hello.py` | Turn the gripper to find and follow a person, wave hello | Estimate Human Pose + teleop motion interface | Its keypoints |
| `hand_gripper.py` | Open palm = open, fist = close | Estimate Human Pose (Gesture) into EGH Gripper | Gesture |
| `objects.py` | Finds wooden blocks by colour (centre, angle), plus everyday objects with EfficientDet | Detect Objects | Jpeg |
| `look_around.py` + `solve_views.py` | **Camera self-calibration without a calibration board**: the arm takes 13 pictures at known poses, and the camera pose on the tool, focal length and distortion are solved together (Ginger: f about 685 px, statistical position error below 0.5 mm) | Create Calibration Poses + Calibrate Camera | Jpeg, Joints, Still |
| `heights.py` | Table and block heights from several pictures (table at about -235.5 mm) | Reconstruct Scene / Locate Objects | Camera Info, Pose |
| `over_block.py` | Small test moves, watching how the block moves in the picture, then moves the gripper over the block | Locate Objects + teleop motion interface | Pose, Still, Snapshot |
| `find_block.py` + `block_arm.py` | From the viewing pose, compares the block with the reference picture taken when teaching: how far it moved and turned; the taught grasp is moved and turned the same way | Match Features (reference comparison) + Plan Grasp | Jpeg, Camera Info, Pose |

What this table requires from the Camera component:
- **Snapshot** (a fresh sharp frame) and **Still**: `over_block`, `find_block` and the self-calibration all depend on
  the frame taken after the arm has settled;
- **Joints / Pose**: the self-calibration and `heights` use the arm pose at each picture;
- **the existing camera model** (4.1), so Ginger's calibration and reference pictures carry over;
- **the Camera handle**: following people and gestures run continuously and cannot be driven by Grasshopper solutions.

Today these use Python with OpenCV and MediaPipe. In the plugin:
- geometry (re-projection, ray intersection, picture comparison) is rewritten in C# or uses OpenCvSharp;
- models (faces, hands, objects) run with ONNX Runtime.

The details belong to the design of those components. ONNX Runtime and OpenCvSharp ship native DLLs, so (agreed with
the teleop session) those components go into a separate, optional package, DDU-UR10-Vision; the main package stays free of
third-party DLLs. Model files are not in any package: the plugin downloads each one when the user clicks Download,
with Import from folder for PCs without internet (Yuxi's decision, 2026-12-14; `COMPONENTS.md` section 3).

---

## 8. Not verified yet, to test first

| Question | How to test |
|---|---|
| Can iPhone and Android connect to `SslStream` with our own certificate in Rhino 8 (.NET 8 and .NET 10) and Rhino 9 | The first small test |
| Can `panel.html` in the WebView2 window open a WebRTC connection to the phone (`iceServers` empty, LAN only), and does Windows show a firewall prompt for `msedgewebview2.exe` on a Public network | Same |
| How the read-only firewall check and the one-click rule behave for a standard user and for an administrator | A new standard user account on this PC |
| Can Windows Mobile Hotspot run while the PC is on eduroam | Try it |
| How accurate the estimated capture time is | Move the arm slowly while filming a fixed marker; compare positions |

## 9. Steps

| Stage | Content | What you can try |
|---|---|---|
| C0 | C# hub (HTTPS, certificate, pairing, `/frame`) running outside Rhino; protocol comparison tests | The phone connects to the C# hub, `look.py` sees frames |
| C1 | Phone Camera component: QR code, thumbnail, Image / Bitmap / Status outputs, automatic diagnosis, firewall check | Drop the component in Rhino, scan, see the picture |
| C2 | Preview window (WebView2 + WebRTC), local API, camera frustum and picture in the viewport | Low-latency preview; Python tools take frames from Rhino |
| C3 | Teleop Session: Pose, Joints, Still; camera as a Robots Tool | The camera in Rhino moves with the real arm |

C0 to C2 do not touch the robot. C3 only reads the robot state and does not move the robot.

**Built so far (2026-12-14), branch `vision`:**
- C0 done: `DDU.UR10.Vision` (`CameraHub`, `Certificates`, `PhoneNetworks`, `QrCode`, `FrameAnalysis`, `Http`), English
  phone and preview pages embedded in the assembly. Tests: `tests/DDU.UR10.Vision.Tests` (unit tests) and
  `tests/DDU.UR10.Vision.Tests/conformance/` (protocol comparison with the Python hub, QR comparison, fake phone).
  `dotnet run --project tests/DDU.UR10.Vision.Tests -- hub --local-api` runs the hub without Rhino.
- C1 built and tried in Rhino (the phone paired and streamed on 2026-12-14): `Components/Vision/PhoneCameraComponent`
  with the face (QR code and PIN, then live thumbnail), Image / Bitmap / Pose / Camera / Status, Rate, Snapshot, pairing window (double-click the face), firewall
  check and "Allow phone connections", local API toggle, "Open live preview in the browser" (instead of the WebView2
  window for now), log in `%LOCALAPPDATA%\DDU_UR10\logs\camera.log`.
- C3 partly built: `CameraImage.Locate` and the Session and Hand-Eye inputs (Session accepts an `IJointHistory`, a goo
  wrapping one, or an object with a public `IJointHistory` property). Needs the teleop Session output to try in Rhino.
- Inputs differ from section 3 in one point: **Camera Info** is left out until Calibrate Camera is built.

---

## Sources

- The current implementation: `phone_vision/hub.py`, `certs.py`, `static/phone.html`, `README.md`
- Firewall rules and network category of the development PC: read-only with `Get-NetConnectionProfile` and
  `Get-NetFirewallRule` on 2026-12-14
- Ginger's camera calibration: `~/.phone_vision/grasp/solved.npz` (output of `solve_views.py`)
- Existing vision scripts: `ur_cell/scripts/` (`look_for_face.py`, `hello.py`, `hand_gripper.py`, `look_around.py`,
  `over_block.py`, `block_arm.py`) and `~/.voicemode/live/` (`track.py`, `me.py`, `objects.py`, `solve_views.py`,
  `heights.py`, `find_block.py`)
- [HttpListener needs a urlacl for non-localhost prefixes (Microsoft docs)](https://learn.microsoft.com/en-us/dotnet/fundamentals/runtime-libraries/system-net-httplistener),
  [Octopus troubleshooting notes](https://octopus.com/docs/support/troubleshooting-access-denied-starting-http-listener)
- [SslStream with ephemeral-key certificates fails with "No credentials are available" (Microsoft docs)](https://learn.microsoft.com/en-us/dotnet/core/extensions/sslstream-troubleshooting)
- [Rhino 8 ships WebView2, used by Eto on Windows (McNeel forum)](https://discourse.mcneel.com/t/webview2-rhino-8-python-or-c/193763)
- Firewall prompt, and a block rule after Cancel (third-party guides; no Microsoft source found):
  [GeekRewind](https://geekrewind.com/what-to-do-when-windows-firewall-blocks-apps-you-need/),
  [MakeUseOf](https://www.makeuseof.com/windows-defender-firewall-blocked-features-app/);
  [only Administrators or Network Operators can add the rule from the prompt (Microsoft TechNet)](https://technet.microsoft.com/library/cc766312.aspx)
- [Device isolation on campus Wi-Fi is set by each university (Cambridge UIS)](https://help.uis.cam.ac.uk/service/wifi/fix-your-wifi-connection)
- [SIPSorcery decodes H.264 through FFmpeg](https://github.com/sipsorcery-org/SIPSorceryMedia.FFmpeg)
- [ROS REP 103: optical frames are Z forward, X right, Y down](https://www.ros.org/reps/rep-0103.html)
