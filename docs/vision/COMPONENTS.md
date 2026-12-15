# DDU UR10 vision: panels, components and models (v0.8, 2026-12-14)

v0.8: all components are built (Detect Anomalies, RealSense Camera and USB Camera stay later); the model list, sizes
and checks are the measured ones (sections 3.2 and 9); inputs added while building are marked *new* in section 5.5.

v0.7: the model files are hosted as GitHub Release assets of the public repository YL-Lyx/ddu-ur10, taken from
community ONNX exports where they exist (section 3.4).
v0.6: model files are downloaded inside the plugin on demand, from a model manager window, with Import from folder
for the lab PCs (Yuxi's decision); the Yak package DDU-UR10-Vision holds only ONNX Runtime (section 3).
v0.5: model files in optional Yak packages (replaced by v0.6); the GH tab stays "DDU UR10" (Yuxi's decision).
v0.4: inputs and outputs of every component (section 5.5).
v0.3: one component per camera device, all giving the same Image type (colour + optional depth); the Vision 3D
components choose their depth method from the Image (sections 5.1, 5.4, 7).
v0.2: names follow Grasshopper / Robots conventions and standard vision terms; data types are named after the matching
ROS messages; Detect and Find merged into Detect Objects; new section 7 on depth (the phone is not a depth camera).

**What it is:** the plan for everything that comes after the camera component: which Grasshopper panels exist, which
components sit in each, which model each component uses, and what data passes between them. Nothing here is built yet
except the camera itself (v0.8: now built, see section 10). `CAMERA.md` covers the camera component; `../DESIGN.md` covers teleoperation (owned by the
other session). The camera was renamed to these rules on 2026-12-14 (Phone Camera, Image, Bitmap, Hand-Eye).

**Main decisions**
- Perception (what is in the picture) uses pretrained vision models. No hand-tuned colour thresholds or template
  matching in the plugin; today's `objects.py` and `find_block.py` are replaced, not ported.
- Coordinates (where it is in the cell) use exact geometry: camera calibration, rays, planes, triangulation with the
  arm's known poses. Models give pixels; the robot needs millimetres, and the arm's poses make the millimetres right.
- One component per task, named after the task, not the model. Each task has **one default model**.
- Every model must work for every user on Windows, straight after one click on Download in the plugin: no
  applications, no gated downloads, no research-only licences, no Linux, no Python.

---

## 1. Naming rules

Based on Grasshopper's own components (Construct Point, Deconstruct Plane), the Robots plugin (Create Target, Create
Tool, Load Robot System, Deconstruct Target, Check Collisions) and the standard task names of the vision field.

1. **Devices are named after the device:** Phone Camera, RealSense Camera, UR Teleop, EGH Gripper. One component
   per device family (all RealSense models share RealSense Camera), never one component with a device drop-down.
2. **Everything else is verb + object, Title Case**, using the standard term of the field: Detect Objects (object
   detection), Estimate Depth (depth estimation), Calibrate Camera (camera calibration), Plan Grasp (grasp planning).
3. **No model names in component names.** The model in use is shown in the component's message bar; where a component
   can use two models, the right-click menu or an input chooses.
4. **No plugin prefix.** The tab is "DDU UR10" and Grasshopper's search shows the tab.
5. **Data types are named after the matching ROS message** (Image, CameraInfo, Detection2D, Detection3D), so anyone
   who knows ROS reads them correctly. Where no ROS message exists, Rhino or Robots types are used (Plane, PointCloud,
   Mesh, Target).
6. **Words with a fixed meaning in robotics keep it.** "Frame" means a coordinate frame (as in Robots' Create Frame,
   "a frame or work plane", and in ROS tf); a picture is an Image.
7. **Nickname** = the most distinctive word of the name, at most 9 letters, unique in the plugin.
8. **Parameters** use full words, and the same thing has the same name on every component (Image, Calibration,
   Detections, Work Plane, Surface, Run, Status).
9. **Names are fixed before the first Yak release.** Afterwards only display names may change; GUIDs never change, so
   saved GH files keep working.

## 2. Rules for choosing a model

A model is used only if all five hold:

| Rule | Why |
|---|---|
| Runs on Windows in ONNX Runtime | Users install one Yak package and click Download, nothing else. No Python, no Docker, no WSL |
| Licence Apache-2.0, MIT or BSD, weights available without an account or request | We may publish our ONNX exports of the weights; nobody fills in forms; no copyleft obligations for the plugin |
| Fits a 6 GB laptop GPU next to Rhino (and still runs, slower, on the CPU) | The project PC is an RTX 3060 Laptop; many users have less |
| Widely used in robotics or vision work today | Known behaviour, maintained, examples exist |
| Covers several tasks where possible | Fewer downloads, less GPU memory, fewer things to learn |

## 3. Runtime and model files

- **ONNX Runtime with the DirectML execution provider**, inside the plugin. DirectML runs on any DirectX 12 GPU (NVIDIA,
  AMD, Intel) and needs no CUDA install. Microsoft keeps DirectML supported; new work moves to Windows ML, which uses the
  same ONNX Runtime API. CUDA / TensorRT are faster on NVIDIA but need large CUDA DLLs; an option later, never required.
- **Packages:** the main package DDU-UR10 stays free of third-party DLLs (as agreed in `../DESIGN.md`). The optional
  Yak package **DDU-UR10-Vision** holds ONNX Runtime with DirectML (and camera SDKs such as the RealSense DLL later):
  native code that must match the plugin version. It holds **no model files**. Without it the Phone Camera, the
  Calibration geometry and the Vision 3D geometry still work; a model component says which package is missing.
- **The adapter loads in its own .NET load context**, with its own Microsoft.ML.OnnxRuntime, onnxruntime.dll and
  DirectML.dll from the package folder. Other Grasshopper plugins may load another ONNX Runtime first: LunchBox ships
  1.19 for the CPU only, and in the shared context the models silently ran on the CPU, about 100 times slower
  (measured 2026-12-14). `dotnet run -- foreign <LunchBox folder>` in the vision tests checks this.
- **Model files are downloaded inside the plugin, on demand** (Yuxi's decision, 2026-12-14). This is the usual pattern
  in apps with local models: Blender's Dream Textures downloads each model from its preferences, Photoshop's Neural
  Filters download each filter before its first use, ComfyUI Manager installs the models a workflow is missing. Each user
  downloads only the models of the components they use, and nothing downloads until they click.

### 3.1 Model manager

A window, "DDU UR10 vision models", lists every model the plugin version knows:

| Column | Content |
|---|---|
| Model | name and version, e.g. RF-DETR Seg Small 1.0 |
| Used by | the components that need it, e.g. Detect Objects |
| Size | download size |
| Licence | name, with a link to the full text stored next to the model |
| State | not installed (Download button) / downloading (progress, Cancel) / installed (Delete) / newer version available (Update) |

Above the list: **Import from folder** (for PCs without internet, see 3.3) and the disk space the models use.

**How users get there:**
- A model component whose model is missing still loads. It turns orange and shows "Needs RF-DETR Seg Small (70 MB)"
  and a **Get model** button on its face; the button opens the window at that model.
- The right-click menu of every model component has **Models...**.
- Nothing else opens the window, and the plugin never checks for updates in the background.

**What a download does:**
1. Only after the user clicks Download (or Get model, then Download). The first time, the window shows the licence and
   the size before it starts.
2. Runs in the background; Rhino and Grasshopper stay usable; progress and Cancel in the window and on the component.
   An interrupted download resumes where it stopped.
3. Fetches the files over HTTPS from one fixed, project-owned address only, using the Windows proxy settings.
4. Checks every file against the SHA-256 in the model list compiled into the plugin. A file that does not match is
   deleted and the window says so; nothing unverified is ever loaded.
5. Stores the model in `%LOCALAPPDATA%\DDU_UR10\vision\models\<model>\<version>\` with its licence and NOTICE
   files (Apache-2.0 requires both), then the waiting components recompute.

**The model list is compiled into the plugin**, not fetched: each plugin version names exactly which model files and
versions it works with, with their sizes and SHA-256. A plugin update can bring a new model version; the window then
offers Update, and Delete for the old one. The user's own trained models (Detect Objects on their own objects) live in
`%LOCALAPPDATA%\DDU_UR10\vision\models\user\` and are never touched by Update or Delete.

### 3.2 Models and sizes

Measured: the files as downloaded (fp16 weights where the export has them), each verified on the RTX 3060 with
DirectML against the original's Python pipeline (section 9).

| Model (id) | Used by | Download | Licence | Files from |
|---|---|---|---|---|
| ALIKED n16 + LightGlue (`aliked-n16`, `lightglue-aliked`) | Reconstruct Scene | about 50 MB | BSD-3-Clause / Apache-2.0 | exported by this project |
| RF-DETR Seg Small (`rfdetr-seg-small`) | Detect Objects (COCO names, or no Objects), Estimate Human Pose (finds the people); boxes only, no masks | 123 MB | Apache-2.0 | exported by this project (rfdetr 1.13.2), 384 x 384 |
| OWLv2 base (`owlv2-base`, version 2) | Detect Objects (any other words) | 309 MB | Apache-2.0 | Xenova/owlv2-base-patch16, fp16; the patch grid follows the picture (`tools/vision/owl_grid.py`) |
| SAM 2.1 small (`sam21-small`) | none since Segment Objects was removed (2026-12-15); kept in the list for grasping later | 92 MB | Apache-2.0 | onnx-community/sam2.1-hiera-small-ONNX, fp16 |
| Depth Anything 3 Metric-Large (`da3-metric-large`) | Estimate Depth | 669 MB | Apache-2.0 | Heliosoph/da3metric-large-onnx, fp16 |
| Depth Anything 3 Base (`da3-base`) | Reconstruct Scene (without a depth camera) | 207 MB | Apache-2.0 | Heliosoph/da3-base-onnx, fp16 |
| RTMPose-m body and hand (`rtmpose-body-m`, `rtmpose-hand-m`) | Estimate Human Pose | 54 + 55 MB | Apache-2.0 | OpenMMLab mmdeploy ONNX |
| PatchCore with DINOv2-S | Detect Anomalies (later) | | Apache-2.0 | not prepared |

The list compiled into the plugin is `src/DDU.UR10.Vision/Models/catalog.json`, written by
`tools/vision/make_catalog.py` from the prepared model folders (size and SHA-256 of every file).

Components that need no model (Phone Camera, Capture Views, Create Calibration Poses, Check Calibration, Locate
Objects, Estimate Object Pose on a plane, Plan Grasp) work without DDU-UR10-Vision and without any download. Calibrate
Camera and Measure Work Surface need no model but need OpenCV (OpenCvSharp 4.14, Apache-2.0), which ships in the
DDU-UR10-Vision package as `DDU.UR10.Vision.OpenCv.dll` with `OpenCvSharpExtern.dll` (69 MB, without the video module).

### 3.3 PCs without internet (the lab PCs)

On the lab PCs every connection Rhino starts to an address outside 192.168.1.x is blocked (`../DESIGN.md` section 8),
so a download there cannot work. The plugin handles this on purpose:
- When the connection is refused by the firewall (error 10013) or cannot reach the address, the window says "This network
  blocks downloads. Import the models from the DDU shared drive." and never reports it as a broken model or a bug.
- **Import from folder** takes a folder with the same layout (one subfolder per model and version), checks every file
  against the SHA-256 in the model list, and copies it into the models folder. The project puts the complete folder on
  the DDU shared drive, next to the .yak files and the offline install guide.
- A user can also download on another PC (at home, on eduroam) and copy the models folder over.

### 3.4 Where the files come from

The model files are assets of a GitHub Release of this project's public repository,
[github.com/YL-Lyx/ddu-ur10](https://github.com/YL-Lyx/ddu-ur10) (Yuxi's decision, 2026-12-14); downloading them needs
no account. GitHub allows files up to 2 GiB per asset and sets no limit on a release's total size or bandwidth. Model
files are never committed to git: GitHub refuses files over 100 MB, and the code repository stays small.

- Where a good community ONNX export exists, the project takes that file, checks it on DirectML against the original
  model's results, and uploads it to the Release with its licence and NOTICE: OWLv2 (Xenova), SAM 2.1
  (onnx-community), Depth Anything 3 (Heliosoph), RTMPose (OpenMMLab's own ONNX files).
- Where none exists (RF-DETR Seg Small; ALIKED + LightGlue), the project exports the model from the official weights
  once and uploads it the same way.
- Users never download from the community repositories directly, so a removed or changed community file cannot break
  the plugin. The download address and SHA-256 of every file are in the model list compiled into the plugin.

### 3.5 GPU memory

A model is loaded when a component first needs it and unloaded when no component uses it. If memory
runs out, the component says so instead of crashing Rhino.

### 3.6 Speed on a live camera

- DirectML runs on the high-performance GPU (the RTX 3060, not the integrated Intel GPU that Windows lists first); the
  component's Status names it. The GPU sessions use one CPU thread and no spinning, so several models do not starve
  Rhino.
- Each model component runs in the background. A new picture never cancels a running job: when the job finishes, the
  newest picture that arrived meanwhile is computed next. Models open one at a time, each only once.
- Per phone picture (540 x 960) on the RTX 3060 Laptop with DirectML, one model at a time, including pre- and
  post-processing (`dotnet run -- livebench 8 <model>` in the vision tests, 2026-12-15):

| Model | Time | Of which the model |
|---|---|---|
| RF-DETR Seg Small | 70 ms | 32 ms |
| OWLv2 base, version 2, one prompt | 127 ms | 113 ms (version 1, 60 x 60 patches: 349 ms) |
| SAM 2.1 small, one box | 177 ms | 108 + 30 ms |
| RTMPose-m body + hand | 51 ms | 10 + 13 ms |
| Depth Anything 3 Metric-Large, one pass | 177 ms | 164 ms (three tiles: 565 ms) |

- Several models at once share the GPU: the rates add up to about one GPU's worth (all five at once: roughly 1 to 2
  results a second each).
- Depth Anything 3 runs one pass over the whole picture by default; "Sharper depth (tiles)" in the component menu
  runs three overlapping passes for more detail. A native 280 x 504 input would be faster still, but the export
  fixes the 504 x 504 square inside the graph.

## 4. Panels

The GH tab is "DDU UR10" for every component of the plugin, including any made for Robots (Yuxi's decision,
2026-12-14). `../DESIGN.md` currently agrees on two panels, "Teleop" and "Vision"; this plan proposes five
and has to be agreed with the teleop session. Phone Camera already sits in "Camera"; there is no "Vision" panel any more:

| Panel | Contents | Owner |
|---|---|---|
| Calibration | camera calibration, work plane, checks; robot-side calibration such as the tool TCP | vision + teleop |
| Camera | one component per camera device, the camera as a Robots tool, Deconstruct Image | vision |
| Teleop | UR Teleop, EGH Gripper, Cell | teleop |
| Vision 2D | models on one image; results in pixels | vision |
| Vision 3D | pixels to Rhino world (= robot base) coordinates | vision |

Grasshopper sorts panels alphabetically, which gives the order above.

## 5. Components

### 5.1 Camera

| Component | Nickname | Does | Gives depth | Needs |
|---|---|---|---|---|
| Phone Camera | Camera | the phone as a camera over Wi-Fi; QR pairing on the component face (built; was "DDU Camera") | no | nothing extra |
| RealSense Camera | RealSense | later, if the lab has one: Intel RealSense D400 cameras over USB (D405 for the wrist, D435 / D455 further away), picked by serial number; depth preview on the component face | yes, aligned to the colour image | RealSense SDK DLL (librealsense, Apache-2.0) in the optional package |
| USB Camera | USB | later: any webcam or industrial USB camera | no | nothing extra |
| Capture Views | Capture | takes a picture each time the arm has stopped at a new place, while a Robots program runs the calibration targets; the pictures, each with its robot pose | | |
| Create Camera Tool | CamTool | the calibrated camera as a Robots Tool (TCP at the optical centre, Z = line of sight), so viewing poses can be programmed as Robots targets | | |
| Deconstruct Image | DeImage | colour Bitmap, depth (as a PointCloud in world coordinates and as a depth Bitmap), time, joints, camera pose | | |

**One component per camera device, one Image type for all of them.** The devices only differ in where the image comes
from, not in what is done with it. This is how ROS does it: each camera has its own driver (`realsense2_camera`,
`usb_cam`, `orbbec_camera`), and all of them publish the same `sensor_msgs/Image` and `CameraInfo`, so nothing
downstream knows or cares which camera it was. Firefly in Grasshopper also has one component per device. Compared with
the other two options:

| | One camera component with a device drop-down | **One component per device (chosen)** | A separate "Depth Camera" panel |
|---|---|---|---|
| Inputs | mixed: pairing PIN, Wi-Fi and Snapshot for the phone, serial number, resolution, laser and exposure for RealSense; most are useless for the chosen device | only what that device needs | same as chosen |
| Component face | the QR code only makes sense for the phone; the face changes completely with the device | the phone shows its QR, RealSense its depth preview | same as chosen |
| Install | the one component depends on every camera SDK | the RealSense DLL lives in the optional package; the phone never needs it | same as chosen |
| A new camera later | the same component keeps growing | a new component; nothing else changes | first decide whether it counts as "depth" |
| Downstream | unchanged | unchanged | invites depth versions of the processing components, doubling them |
| Two cameras at once | two copies, each set to a device | two different components | same as chosen |

In code all camera components share one base class: the Session and Calibration inputs, time and pose handling, building
the Image and the status text are written once; each device only adds how it connects and what its face shows.
Switching from the phone to a depth camera means replacing the camera component; every wire after it stays.

### 5.2 Calibration

Since 2026-12-15 the calibration uses printed targets and OpenCV instead of matching natural features: a ChArUco board
for the camera and hand-eye, AprilTags for the table. Printed targets give exact, known 3D points, so every number can
be checked against a ruler, and the result does not depend on the texture of the table.

| Component | Nickname | Does | Needs | Owner |
|---|---|---|---|---|
| Create Calibration Poses | Poses | the viewing poses around the board as Robots targets: turns about the line of sight, tilts with the TCP in place, shifts that look back at the board, some views higher. It never moves the arm | nothing | vision |
| Calibrate Camera | Calibrate | camera calibration (intrinsics) and hand-eye calibration (camera pose in the flange frame) from pictures of the ChArUco board: OpenCV `calibrateCamera` and `calibrateHandEye` (Park), then one least-squares fit of intrinsics, hand-eye and board pose through the robot's flange poses. A quarter of the views is held out and predicted from the rest | OpenCV | vision |
| Measure Work Surface | Surface | the table: AprilTags spread over it, each located from every picture that sees it; a best-fit plane (connects to Plane inputs) and a mesh through the tags for the height anywhere. Makes the targets above each tag from an overview picture | OpenCV | vision |
| Check Calibration | Check | the whole chain against gaps measured with gauge blocks under the TCP: predicted minus measured gap at each point | nothing | vision |
| Tool TCP | (teleop) | the gripper TCP (187.5 mm today) | nothing | teleop, to be agreed |

**How a calibration runs.**

1. Print the board (Calibrate Camera's menu: Save the board as PDF, A4 at 100 %), measure one square and tape the board
   flat on the table. Put the TCP over the board so it is in the middle of the picture: that is the Look Pose.
2. Create Calibration Poses gives 40 targets. Run them with Robots at low speed, waiting 3 s at each. Capture Views,
   wired to Phone Camera's Camera, takes a picture whenever the arm has been still for 1 s at a new place.
3. Calibrate Camera with the measured Square; press Run. Status gives the held-out error in mm and px; the component
   face shows the worst view with the found corners (green) and the predicted ones (red).
4. Wire the Calibration to Phone Camera. From now on every Image has a camera pose.
5. Print the tags (Measure Work Surface's menu: Save tags as PDF), measure one, spread them flat over the work area.
   Take one overview picture; Measure Work Surface makes a target above each tag. Run them with Capture Views as before.
6. Check Calibration with a few gauge-block gaps measured under the TCP, away from the tags.

Tested on rendered pictures of Ginger's geometry (`tests/DDU.UR10.Vision.Tests/CalibrationTests.cs`): from 30 views the
focal length is found to 0.6 px, the hand-eye to 0.3 mm and 0.015 degrees, and held-out views are predicted to 0.05 px;
25 tags on a table tilted 0.3 degrees with bumps of 0.8 mm give the heights to 0.3 mm.

### 5.3 Vision 2D

All results are in pixels of the Image (origin top left, x right, y down) and keep the Image they came from.

| Component | Nickname | Task (standard term) | Default model |
|---|---|---|---|
| Detect Objects | Detect | object detection: each name in Objects goes to the model that knows it; COCO class names to RF-DETR, other words to OWLv2 (zero-shot) | RF-DETR Seg (boxes only; COCO classes, fast); OWLv2 ("wooden block", no training, slower) |
| Estimate Human Pose | HumanPose | human pose estimation: body and hand keypoints; open palm / fist from the keypoints | RTMPose; the people are found with RF-DETR unless given |
| Detect Anomalies | Anomaly | later: anomaly detection, marks where a surface differs from good examples (wood defects) | PatchCore on DINOv2 features |
| Deconstruct Detection | DeDetect | class and score of a Detection2D or Detection3D; for a Detection3D also its pose and box (secondary) | none |

Removed on 2026-12-15: Segment Objects (masks are for grasping and come back inside Plan Grasp when needed) and Match
Features (nothing downstream used its output). Their library code stays: Reconstruct Scene uses the feature matcher.

When the same objects are used often, prompted detections and their masks can be saved as a labelled dataset and an
RF-DETR model trained on it, so Detect Objects does the same job without a prompt and much faster. Training runs outside
Rhino and is a later, optional tool.

### 5.4 Vision 3D

**How a Vision 3D component gets depth.** Each task has one component whatever the camera; the component picks its
method from the Image it receives, in this order:

| Method | Used when | Shown in the message bar |
|---|---|---|
| measured | the Image carries depth from a depth camera | `measured` |
| plane / multi-view | no depth, but a Work Plane is connected or two or more Images from different arm poses are given | `plane` or `multi-view` |
| estimated | neither of the above; Estimate Depth fills in a model depth, with the scale error described in section 7 | `estimated` |

The right-click menu can force a method (for example multi-view even with a depth camera, to compare). Every output
says which method made it, so an estimated position is never mistaken for a measured one.

| Component | Nickname | Does (standard term) | Without a depth camera (section 7) | Model |
|---|---|---|---|---|
| Locate Objects | Locate | object localization: one Image + Work Plane gives each object on the plane (x, y and turn from its mask); two or more Images from different arm poses triangulate without a plane; with depth, each object's 3D position comes straight from its pixels | works | none (geometry) |
| Estimate Depth | Depth | depth estimation for one Image; scale corrected with the Work Plane. If the Image already has measured depth it passes it through and says so | it is the substitute | Depth Anything 3 Metric-Large |
| Reconstruct Scene | Scene | 3D reconstruction from several Images with known arm poses; depth Images are fused when present | works, slower, needs texture | Depth Anything 3 Base without depth; none with depth |
| Estimate Object Pose | ObjPose | 6D object pose estimation: first for objects lying on the Work Plane (from Locate); later any pose, by fitting the object's Rhino mesh to the point cloud inside its mask | on the plane only; any pose is weak (multi-view point cloud) | none (geometry) |
| Plan Grasp | Grasp | grasp planning: object pose times the grasp taught on that object gives Pre-Grasp, Grasp and Retreat targets (as `block_arm.py`) | works | none |

A Detection3D is taken apart by Deconstruct Detection in the Vision 2D panel (one component for both kinds).

### 5.5 Inputs and outputs

Parameter names are the same on every component (rule 8). Status (text) and Preview (a Bitmap with the result drawn
on it) are for people to read; every other output is meant to be wired on. "Optional" inputs may stay empty. Model
components recompute only when their Image changes; the model size is chosen in the right-click menu, not by an input.
The names in square brackets are Phone Camera's parameter names before the rename. Inputs marked *new* were added
while building; an input added to a component that already shipped goes at the end, so saved files keep their wires.

**Camera**
- **Phone Camera** (built)
  - In: Run, Session (optional, from UR Teleop), Calibration (optional, from Calibrate Camera), Rate, Snapshot
  - Out: Image, Camera (the live camera, for Capture Views), Status
- **RealSense Camera** (later)
  - In: Run, Serial (optional; empty = the first camera found), Session (optional), Calibration (optional), Rate, Snapshot
  - Out: Image (colour + measured depth; intrinsics from the device), Camera, Status
- **USB Camera** (later)
  - In: Run, Device, Session (optional), Calibration (optional), Rate, Snapshot
  - Out: the same as Phone Camera
- **Capture Views**
  - In: Camera, Reset (a Button)
  - Out: Images (one per place the arm stopped at, oldest first, each with its robot pose)
- **Create Camera Tool**
  - In: Calibration, Tool (optional, the gripper's Robots Tool, whose weight and mesh are kept), Range (length of the
    drawn field of view)
  - Out: Tool (a Robots Tool with its TCP at the optical centre), Frustum (the camera's field of view, for preview)
- **Deconstruct Image**
  - In: Image
  - Out: Bitmap, Depth (a depth Bitmap), Points (PointCloud in world coordinates), Time, Joints, Pose, Still
- **Load Image**
  - In: File (a JPEG or PNG), Pose (optional, the camera pose when it was taken), Calibration (optional)
  - Out: Image (for testing the 2D and 3D components on saved pictures)

**Calibration**
- **Create Calibration Poses**
  - In: Look Pose (TCP plane with the board in the middle of the picture), Count (40), Tilt (20 degrees), Shift
    (60 mm), Rise (80 mm), Tool (optional)
  - Out: Targets (Robots targets, in order around the board; the component never moves the arm)
- **Calibrate Camera**
  - In: Images (from Capture Views), Square (measured side of one square, 35 mm as printed), Run (a Button)
  - Out: Calibration (intrinsics and hand-eye; kept in the GH file), Status
  - Menu: Save the board as PDF
- **Measure Work Surface**
  - In: Images (an overview first, then the views above each tag), Tag Size (measured, 40 mm as printed), Look Height
    (300 mm), Tool (optional)
  - Out: Targets (the camera straight above each tag of the first picture; they stay put while pictures come in),
    Surface (connects to Plane inputs as the best-fit plane, to Mesh inputs as the mesh through the tags; kept in the
    GH file)
  - Menu: Save tags as PDF
- **Check Calibration**
  - In: Surface, Points (TCP tips where the gaps were measured), Measured (the gaps)
  - Out: Errors (predicted minus measured gap); RMSE and max in the message bar
- **Tool TCP**: owned by the teleop session, which defines its parameters.

**Vision 2D** (results in pixels of the Image)
- **Detect Objects**
  - In: Image, Objects (text list; COCO names go to RF-DETR, other words to OWLv2; empty = all 80 COCO classes),
    Threshold (optional; empty = 0.5 for RF-DETR and 0.1 for OWLv2, whose scores run lower: when a word finds nothing
    the best score is named in a remark)
  - Out: Detections (Detection2D list, best first); the picture with the boxes is on the component face
- **Estimate Human Pose**
  - In: Image, People (optional, person Detections from Detect Objects; empty = found here), Hands (default off)
  - Out: People (with 17 body keypoints), Hands (left and right hand, 21 keypoints each), Gestures (open or fist, same
    order as Hands)
- **Detect Anomalies** (later)
  - In: Image, Good Images (examples without defects), Threshold
  - Out: Detections (the regions that differ), Heatmap, Score, Status
- **Deconstruct Detection**
  - In: Detection (Detection2D or Detection3D)
  - Out: Class, Score, Pose and Box (Detection3D only, in Rhino world)

**Vision 3D** (results in Rhino world coordinates = robot base)
- **Locate Objects**
  - In: Detections (from one or more Images), Work Plane (optional), Height (*new*: the object's height above the Work
    Plane; its top face is located and the pose sits at half height)
  - Out: Detections (Detection3D), Points (centres), Method (measured, plane, multi-view or estimated), Status
- **Estimate Depth**
  - In: Image, Work Plane (optional, corrects the scale; must be in view)
  - Out: Image (with depth added and marked estimated), Points (PointCloud), Preview (*new*, the depth in colours),
    Status
- **Reconstruct Scene**
  - In: Images (from different arm poses), Spacing (point spacing in mm)
  - Out: Points (PointCloud), Anchors (*new*, replaces Mesh: the triangulated feature points the model depth is scaled
    to), Method, Status
- **Estimate Object Pose**
  - In: Detections (Detection3D), Model (optional, the object's Rhino Mesh), Points (optional, a PointCloud),
    Work Plane
  - Out: Detections (with the full pose), Planes, Models (*new*, the Model placed at each pose), Fit Error, Status
- **Plan Grasp**
  - In: Pose (the object's pose, a Plane or Detection3D), Grasp (the taught grasp, in the object's own frame),
    Taught Pose (*new*, optional: the object's pose when the grasp was shown; then Grasp is the TCP plane in world, as
    `block_arm.py teach` records it), Approach (mm), Retreat (mm)
  - Out: Pre-Grasp, Grasp, Retreat (Planes that connect straight to Robots' Create Target), Status
## 6. Data types

Named after the ROS messages they correspond to. Fields that ROS keeps elsewhere (time, camera pose) travel with the
data, because Grasshopper has no tf tree.

| Type | ROS counterpart | Content | From | To |
|---|---|---|---|---|
| Image | `sensor_msgs/Image` for colour and for depth, + `CameraInfo`, header stamp and the camera's tf pose | colour JPEG and size; optional depth aligned to the colour image (measured, or estimated by Estimate Depth, and marked which); the intrinsics from the Calibration or the device; time, sharpness, joints, camera pose, still | any camera component | everything |
| Calibration | `sensor_msgs/CameraInfo` + the static tf from `tool0` to the camera optical frame | width, height, focal length, principal point, distortion; the hand-eye (camera pose in the flange frame; casts to a Plane); the board pose and the held-out errors | Calibrate Camera | every camera component, Load Image, Create Camera Tool; its intrinsics travel inside every Image |
| Work Surface | a work object / user frame + a height map | the located tags, the best-fit plane (casts to a Plane, Z up) and a mesh through the tags | Measure Work Surface | the Work Plane inputs of Vision 3D, Check Calibration |
| Detection2D | `vision_msgs/Detection2D` (+ mask and keypoints, which ROS has no field for) | class, score, rotated box, mask, keypoints, the source Image | Vision 2D | Vision 3D |
| Detection3D | `vision_msgs/Detection3D` | class, score, pose, 3D box | Vision 3D | Plan Grasp, Robots |
| point cloud | `sensor_msgs/PointCloud2` | Rhino PointCloud | Deconstruct Image, Depth, Scene | any GH component |

A Detection3D wired into a Plane input converts to its pose, so it connects straight to Robots' Create Target.

## 7. Depth: what the phone can and cannot do

The phone is an ordinary colour camera, not a depth camera. Many standard 3D methods (FoundationPose, learned grasp
detection on point clouds, most bin picking) assume a depth image. Three things give us 3D without one:

1. **A known plane.** An object lying on the Work Plane is found from one Image exactly (ray meets plane). This is how
   `find_block.py` / `block_arm.py` grasp the block today.
2. **Several Images from known arm poses.** The arm moves the camera, and the known poses turn matching points into 3D
   points (triangulation). On Ginger this self-calibration reached a statistical position error below 0.5 mm, and
   `heights.py` measured the table and block heights this way. It needs a still scene, a few seconds of arm motion, and
   surfaces with some texture.
3. **A depth model.** Estimate Depth gives a depth for every pixel of one Image, but monocular metric depth is often
   wrong in scale: about 12 % error in a 2026 benchmark (Depth Anything 3 Metric-Large), about 4-6 % once the scale is
   corrected. At a 300 mm working distance that is several centimetres before correction and about 12-18 mm after:
   fine for a rough scene or collision checks, not for grasping.

| 3D task | Phone only | With a depth camera |
|---|---|---|
| object lying on the table: x, y, turn | yes, one Image | same |
| height or 3D point of any feature | yes, two or more Images from different arm poses | one Image |
| point cloud of the scene | yes, several Images, still scene, textured surfaces | one Image per view; plain white or uniform surfaces work |
| depth of every pixel from one Image | estimated only (scale error) | measured |
| 6D pose of an object in any orientation | weak: single-image RGB pose estimation is not yet good enough to grasp with (2025 study); possible through a multi-view point cloud | the standard way |
| grasping from a cluttered heap | research only (multi-view RGB methods appeared in 2026) | what deployed systems use |
| moving objects, real-time 3D | no | yes |

**Consequence for the design:** the 3D components do not care where depth comes from. Depth travels inside the Image,
aligned to the colour image and at the same moment, for the same reason the camera pose does. A Vision 3D component
uses measured depth when the Image has it, otherwise a Work Plane or several arm poses, and only as a last resort
Estimate Depth, and it says which (section 5.4). A depth camera is added as one more camera component (section 5.1)
without changing anything downstream. The usual wrist choice is a close-range stereo camera such as the RealSense D405
(ideal range 7-50 cm); a long-baseline camera such as the Orbbec Gemini 335L is meant for 0.25-6 m and fits the wrist
poorly.

## 8. Task to model

| Task | Model | Licence | Why this one |
|---|---|---|---|
| Object detection and instance masks | RF-DETR Seg, sizes Nano to Large | Apache-2.0 (XL / 2XL excluded: other licence) | top real-time detector on COCO in 2026, official ONNX export, DINOv2 backbone, made to be fine-tuned |
| Zero-shot object detection (prompt) | OWLv2 | Apache-2.0 | the most stable open-vocabulary detector across prompt wording in a 2026 study |
| Promptable segmentation | SAM 2.1 | Apache-2.0 | standard promptable segmenter; ONNX encoder / decoder exports exist |
| Feature matching | LightGlue + ALIKED | Apache-2.0 / BSD-3 | fast, widely used, ONNX exports exist; SuperPoint is not used (restrictive licence) |
| Depth estimation, one Image | Depth Anything 3 Metric-Large | Apache-2.0 | strong metric depth in a 2026 benchmark |
| 3D reconstruction, several Images | Depth Anything 3 Base | Apache-2.0 | multi-view model; the arm's poses fix the scale |
| Human pose estimation | RTMPose | Apache-2.0 code (weights licence to confirm) | runs in ONNX Runtime on Windows, body and hand models |
| Anomaly detection | PatchCore (Anomalib) | Apache-2.0 | needs only good examples |

### 8.1 Considered and not used

| Model | Why not |
|---|---|
| SAM 3 | best open-vocabulary segmenter, but the official weights need an access request, the SAM License is not Apache, and it was measured at about 8 GB of memory |
| FoundationPose | the usual 6D pose model, but it needs depth, its setup builds CUDA extensions (nvdiffrast, PyTorch3D) through Docker on Linux, and the GitHub weights are for research use |
| YOLO26, YOLOE, YOLO-World | AGPL / GPL licences put obligations on the plugin |
| Grounding DINO | Apache-2.0, but its ONNX export hits unsupported operators; OWLv2 does the same task |
| Depth Anything 3 Large / Giant, UniDepth V2 | CC BY-NC (non-commercial) |
| Depth Pro | Apple's own licence |
| Qwen3-VL, Molmo2 (ask or point in words) | Qwen3-VL is Apache-2.0 and useful later, but there is no proven Windows ONNX path yet; Molmo2's licence was not confirmed |

## 9. To check before building (one short test each, on the RTX 3060 with Rhino open)

1. RF-DETR Seg Small exported to ONNX runs on DirectML; time per frame and memory.
2. OWLv2 base exported to ONNX runs on DirectML.
3. SAM 2.1 small encoder and decoder on DirectML.
4. LightGlue + ALIKED on DirectML; matches on the Ginger calibration pictures against today's SIFT result.
5. Depth Anything 3 Metric-Large and Base on DirectML; whether the Base export keeps multi-view input; depth error on
   the Ginger table against the known table height.
6. RTMPose weights licence confirmed.
7. All of them loaded together: total GPU memory next to Rhino.
8. fp16 against fp32 on DirectML: same detections, masks and depth within tolerance; if not, that model ships in fp32.
9. Model download inside Rhino: a 700 MB file downloads in the background with Rhino usable, resumes after a cancel,
   goes through the Windows proxy, and a changed file fails the SHA-256 check.
10. On a lab PC (or with Rhino blocked by a firewall rule here): the window shows the "network blocks downloads" text,
   and Import from folder from a shared-drive copy installs the same models.
11. The DDU-UR10-Vision Yak package with ONNX Runtime and DirectML (about 50 MB) installs, and its DLLs load next to
   the plugin on Rhino 8 (and Rhino 9 when it ships).

Any model that fails here is replaced before its component is built.

## 10. Stages

| Stage | Content | What you can try |
|---|---|---|
| V1 | DDU-UR10-Vision package (ONNX Runtime); model manager with download and Import from folder; LightGlue + ALIKED; Create Calibration Poses, Calibrate Camera, Check Calibration, Measure Work Plane; Locate Objects | calibrate the phone on Ginger in Rhino, click a pixel and see the point on the table |
| V2 | RF-DETR Seg, OWLv2, SAM 2.1 in the model list; Detect Objects, Segment Objects; Estimate Object Pose on the plane; Plan Grasp | find the wooden block by name and get Robots targets |
| V3 | Depth Anything 3 Metric-Large and Base in the model list; Estimate Depth, Reconstruct Scene; Estimate Object Pose in any orientation; RealSense Camera if the lab has one, and the camera base class it shares with Phone Camera | point cloud of the table; pose of a meshed object; the same GH file with the phone swapped for the depth camera |
| V4 | RTMPose and PatchCore in the model list; Estimate Human Pose, Match Features, Detect Anomalies; training for Detect Objects | gestures, reference comparison, defect marks |

## Sources

- Naming: [Robots plugin source](https://github.com/visose/Robots),
  [Grasshopper Name / NickName / Description](https://www.grasshopper3d.com/xn/detail/2985220:Comment:73566),
  [Hugging Face task list](https://app.unpkg.com/@huggingface/tasks@0.21.28/files/src/pipelines.ts),
  [ROS vision_msgs Detection2D](https://docs.ros.org/en/jazzy/p/vision_msgs/msg/Detection2D.html),
  [MoveIt hand-eye calibration](https://moveit.picknik.ai/main/doc/examples/hand_eye_calibration/hand_eye_calibration_tutorial.html),
  [RealSense projection and deprojection](https://www.Github.com/IntelRealSense/librealsense/wiki/Projection-in-RealSense-SDK-2.0),
  [reference frames across robot brands (RoboDK)](https://robodk.com/doc/en/Robot-Programs-Set-Reference-Frame.html)
- Detection: [Roboflow, best object detection models 2026](https://roboflow.com/blog/best-object-detection-models),
  [RF-DETR docs](https://rfdetr.roboflow.com/latest/)
- Open vocabulary: [LexiDet-OVD](https://arxiv.org/pdf/2611.29851), [SAM 3 paper](https://arxiv.org/abs/2511.16719),
  [SAM 3 vs fine-tuned YOLO (memory)](https://arxiv.org/pdf/2512.11884),
  [SAM 2.1 ONNX models](https://huggingface.co/vietanhdev/segment-anything-2.1-onnx-models)
- Depth: [Jetson depth benchmark 2026](https://arxiv.org/html/2610.27199v1),
  [What the Averages Hide](https://arxiv.org/pdf/2611.20518), [Depth Anything 3](https://arxiv.org/abs/2511.10647v1),
  [DA3-BASE model card](https://huggingface.co/depth-anything/DA3-BASE/blob/main/README.md)
- RGB vs RGB-D for grasping: [Is image-based object pose estimation ready to support grasping?](https://arxiv.org/abs/2512.01856),
  [MG-Grasp](https://arxiv.org/abs/2603.16270), [Pickalo (UR5e wrist camera)](https://www.mdpi.com/2218-6581/15/10/197)
- Depth cameras: [RealSense D405](https://www.realsenseai.com/products/stereo-depth-camera-d405/),
  [stereo camera selection guide](https://www.enostech.com/stereo-camera-selection-for-robotic-bin-picking-and-palletizing-a-practical-guide-for-system-integrators/)
- 6D pose: [FoundationPose repository](https://github.com/NVlabs/FoundationPose),
  [FoundationPose weights licence (mirror)](https://huggingface.co/gpue/foundationpose-weights/blob/main/README.md)
- Matching: [LightGlue](https://github.com/cvg/LightGlue); people: [rtmlib](https://github.com/Tau-J/rtmlib)
- Model delivery in other apps: [Dream Textures (download in preferences)](https://github.com/carson-katri/dream-textures/blob/main/docs/SETUP.md),
  [Photoshop Neural Filters (download before first use)](https://helpx.adobe.com/gr_en/photoshop/using/neural-filters-list-and-faq.html),
  [ComfyUI Manager](https://docs.comfy.org/manager/),
  [Chrome: inform users of model download](https://developer.chrome.com/docs/ai/inform-users-of-model-download),
  [offline deployment behind firewalls (Aspose)](https://docs.aspose.com/llm/net/use-cases/offline-deployment/),
  [Yak custom package sources (a folder)](https://developer.rhino3d.com/guides/yak/package-sources/);
  model sizes: [RF-DETR Seg Nano ONNX](https://huggingface.co/Younicorn/rf-detr-seg-nano-ONNX),
  [OWLv2 base ONNX](https://huggingface.co/Xenova/owlv2-base-patch16/tree/main/onnx),
  [SAM 2.1 small ONNX](https://huggingface.co/gumka/sam2.1-small-onnx),
  [DA3 Metric-Large](https://huggingface.co/APaul1/DA3METRIC-LARGE), [DA3-BASE](https://huggingface.co/depth-anything/DA3-BASE/blob/main/README.md)
- Runtime: [ONNX Runtime DirectML](https://onnxruntime.ai/docs/execution-providers/DirectML-ExecutionProvider.html),
  [Windows ML execution providers](https://learn.microsoft.com/en-in/windows/ai/new-windows-ml/supported-execution-providers)
