# DDU UR10 vision: panels, components and models (draft v0.5, 2026-12-14)

v0.5: model files ship inside optional Yak packages and are never downloaded by the plugin (Yuxi's decision, in line
with `../DESIGN.md` section 8); the GH tab stays "DDU UR10" (Yuxi's decision).
v0.4: inputs and outputs of every component (section 5.5).
v0.3: one component per camera device, all giving the same Image type (colour + optional depth); the Vision 3D
components choose their depth method from the Image (sections 5.1, 5.4, 7).
v0.2: names follow Grasshopper / Robots conventions and standard vision terms; data types are named after the matching
ROS messages; Detect and Find merged into Detect Objects; new section 7 on depth (the phone is not a depth camera).

**What it is:** the plan for everything that comes after the camera component: which Grasshopper panels exist, which
components sit in each, which model each component uses, and what data passes between them. Nothing here is built yet
except the camera itself. `CAMERA.md` covers the camera component; `../DESIGN.md` covers teleoperation (owned by the
other session). The camera was renamed to these rules on 2026-12-14 (Phone Camera, Image, Bitmap, Hand-Eye).

**Main decisions**
- Perception (what is in the picture) uses pretrained vision models. No hand-tuned colour thresholds or template
  matching in the plugin; today's `objects.py` and `find_block.py` are replaced, not ported.
- Coordinates (where it is in the cell) use exact geometry: camera calibration, rays, planes, triangulation with the
  arm's known poses. Models give pixels; the robot needs millimetres, and the arm's poses make the millimetres right.
- One component per task, named after the task, not the model. Each task has **one default model**.
- Every model must work for every user on Windows, straight after installing its Yak package: no applications, no gated
  downloads, no research-only licences, no Linux, no Python. The plugin itself never downloads anything.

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
8. **Parameters** use full words, and the same thing has the same name on every component (Image, Camera Info,
   Hand-Eye, Detections, Work Plane, Run, Status).
9. **Names are fixed before the first Yak release.** Afterwards only display names may change; GUIDs never change, so
   saved GH files keep working.

## 2. Rules for choosing a model

A model is used only if all five hold:

| Rule | Why |
|---|---|
| Runs on Windows in ONNX Runtime | Users install a Yak package, nothing else. No Python, no Docker, no WSL |
| Licence Apache-2.0, MIT or BSD, weights available without an account or request | We may ship the weights inside our own package; nobody fills in forms; no copyleft obligations for the plugin |
| Fits a 6 GB laptop GPU next to Rhino (and still runs, slower, on the CPU) | The project PC is an RTX 3060 Laptop; many users have less |
| Widely used in robotics or vision work today | Known behaviour, maintained, examples exist |
| Covers several tasks where possible | Smaller packages, less GPU memory, fewer things to learn |

## 3. Runtime

- **ONNX Runtime with the DirectML execution provider**, inside the plugin. DirectML runs on any DirectX 12 GPU (NVIDIA,
  AMD, Intel) and needs no CUDA install. Microsoft keeps DirectML supported; new work moves to Windows ML, which uses the
  same ONNX Runtime API. CUDA / TensorRT are faster on NVIDIA but need large CUDA DLLs; an option later, never required.
- **No downloads, ever.** Model files ship inside optional Yak packages, like ONNX Runtime itself. The plugin never
  opens a connection to fetch a model. This follows `../DESIGN.md` section 8: on the lab PCs every connection Rhino starts
  to an address outside 192.168.1.x is blocked, model downloads included.
- **Packages:** the main package stays free of third-party DLLs (as agreed in `../DESIGN.md`). Vision comes as one
  runtime package plus one model package per group of tasks, so users install only what they use and no single package
  is huge. Sizes are estimates for fp16 ONNX files (fp32 is twice as large); the spike (section 9) measures them.

  | Yak package | Contains | Size (estimate) | Needed for | Stage |
  |---|---|---|---|---|
  | DDU-UR10 | the plugin; no third-party DLLs | small | Phone Camera, teleop, Create Calibration Poses, Measure Work Plane, Check Calibration, Locate Objects on a plane, Plan Grasp | built |
  | DDU-UR10-Vision | ONNX Runtime + DirectML; LightGlue + ALIKED | 50-100 MB | Calibrate Camera, Match Features; every model package below needs it | V1 |
  | DDU-UR10-Vision-2D | RF-DETR Seg Small, OWLv2 base, SAM 2.1 small | about 450 MB | Detect Objects, Segment Objects | V2 |
  | DDU-UR10-Vision-Depth | Depth Anything 3 Metric-Large and Base | about 1 GB | Estimate Depth, Reconstruct Scene (without a depth camera) | V3 |
  | DDU-UR10-Vision-People | RTMPose body and hand models | about 100 MB | Estimate Human Pose | V4 |
  | DDU-UR10-Vision-Inspect | PatchCore with a DINOv2-S backbone | about 50 MB | Detect Anomalies | V4 |

  Camera SDKs such as the RealSense DLL go into DDU-UR10-Vision as well when that camera is built. A component whose
  package is missing still loads, turns orange and names the package to install.
- **Where the plugin finds the models:** in the folders of the installed packages (Yak installs them under Rhino's
  package folder), plus one user folder, `%LOCALAPPDATA%\DDU_UR10\vision\models\`, for models the user trains
  (Detect Objects on their own objects) and for copies placed by hand.
- **Lab PCs without internet:** the .yak files also go onto the DDU shared drive with the offline install guide
  (`../DESIGN.md` section 8); Yak installs from a folder used as a package source.
- **Where the files come from:** the project exports each model to ONNX once from the official weights, checks the
  outputs against the original PyTorch model, and puts the files with their licence texts and NOTICE files (Apache-2.0
  requires both) into the packages. Community ONNX exports are not used as the source.
- **GPU memory:** a model is loaded when a component first needs it and unloaded when no component uses it. If memory
  runs out, the component says so instead of crashing Rhino.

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
| Create Camera Tool | CamTool | the calibrated camera as a Robots Tool (TCP at the optical centre, Z = line of sight), so viewing poses can be programmed as Robots targets | | |
| Deconstruct Image | DeImage | colour Bitmap, depth (as a PointCloud in world coordinates and as a depth Bitmap), Camera Info, time, joints, camera pose | | |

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

In code all camera components share one base class: the Session and Hand-Eye inputs, time and pose handling, building
the Image and the status text are written once; each device only adds how it connects and what its face shows.
Switching from the phone to a depth camera means replacing the camera component; every wire after it stays.

### 5.2 Calibration

| Component | Nickname | Does | Model | Owner |
|---|---|---|---|---|
| Create Calibration Poses | Poses | the viewing poses for a calibration (as `look_around.py`: 20 mm to each side, 8 degree tilts, 12 degree turns, 50 mm up) as Robots targets. It never moves the arm; the user runs them through Robots or Teleop | none | vision |
| Calibrate Camera | Calibrate | camera calibration (Camera Info: focal length, distortion) and hand-eye calibration (Hand-Eye: camera pose in the flange frame, eye-in-hand) from those Images. Point matches from a model, then a least-squares solve with the arm's known poses (as `solve_views.py`). When the Images already carry Camera Info from the device (depth cameras ship factory intrinsics), only Hand-Eye is solved | LightGlue + ALIKED | vision |
| Measure Work Plane | WorkPlane | the table or work surface (a work object / user frame): from Reconstruct Scene, or from three points touched with the TCP. Outputs a Plane, and a Robots Frame when Robots is installed | none | vision |
| Check Calibration | Check | reprojection error, and a point shown by the TCP tip against the same point seen by the camera | none | vision |
| Tool TCP | (teleop) | the gripper TCP (187.5 mm today) | none | teleop, to be agreed |

### 5.3 Vision 2D

All results are in pixels of the Image (origin top left, x right, y down) and keep the Image they came from.

| Component | Nickname | Task (standard term) | Default model |
|---|---|---|---|
| Detect Objects | Detect | object detection; zero-shot object detection when the Prompt input has text | RF-DETR Seg without a prompt (COCO classes or the user's trained classes, fast); OWLv2 with a prompt ("wooden block", no training, slower) |
| Segment Objects | Segment | promptable segmentation: a mask for each box from Detect Objects, or for a point the user picks | SAM 2.1 |
| Estimate Human Pose | HumanPose | human pose estimation: body and hand keypoints; open palm / fist from the keypoints | RTMPose (people boxes from Detect Objects) |
| Match Features | Match | feature matching between two Images, e.g. today's picture and the taught reference | LightGlue + ALIKED |
| Detect Anomalies | Anomaly | later: anomaly detection, marks where a surface differs from good examples (wood defects) | PatchCore on DINOv2 features |
| Deconstruct Detection2D | DeDet2D | class, score, box, mask, outline, keypoints and source Image as Rhino and GH types | none |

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
| Deconstruct Detection3D | DeDet3D | class, score, pose Plane, Box, source Detection2D | works | none |

### 5.5 Inputs and outputs

Parameter names are the same on every component (rule 8). Status (text) and Preview (a Bitmap with the result drawn
on it) are for people to read; every other output is meant to be wired on. "Optional" inputs may stay empty. Model
components recompute only when their Image changes; the model size is chosen in the right-click menu, not by an input.
Only Phone Camera is built; the names in square brackets are its parameter names before the rename.

**Camera**
- **Phone Camera** (built)
  - In: Run, Session (optional, from UR Teleop), Hand-Eye [Mount] (optional), Camera Info (new, optional, from
    Calibrate Camera), Rate, Snapshot
  - Out: Image [Frame], Bitmap [Image], Pose, Camera (the live camera, for components that take pictures on their own),
    Status
- **RealSense Camera** (later)
  - In: Run, Serial (optional; empty = the first camera found), Session (optional), Hand-Eye (optional), Rate, Snapshot
  - Out: Image (colour + measured depth; Camera Info from the device), Bitmap, Pose, Camera, Status
- **USB Camera** (later)
  - In: Run, Device, Session (optional), Hand-Eye (optional), Camera Info (optional), Rate, Snapshot
  - Out: the same as Phone Camera
- **Create Camera Tool**
  - In: Hand-Eye, Camera Info (optional, to draw the field of view), Tool (optional, the gripper's Robots Tool, whose
    weight and mesh are kept)
  - Out: Tool (a Robots Tool with its TCP at the optical centre), Frustum (the camera's field of view, for preview)
- **Deconstruct Image**
  - In: Image
  - Out: Bitmap, Depth (a depth Bitmap), Points (PointCloud in world coordinates), Camera Info, Time, Joints, Pose,
    Still

**Calibration**
- **Create Calibration Poses**
  - In: Look Pose (Plane the views are taken around), Shift (20 mm), Tilt (8 degrees), Turn (12 degrees),
    Rise (50 mm), Tool (optional)
  - Out: Targets (Robots Targets; the component never moves the arm), Planes
- **Calibrate Camera**
  - In: Images (taken at those poses), Camera Info (optional; when given, only Hand-Eye is solved), Run (a Button)
  - Out: Camera Info, Hand-Eye, Error (reprojection in px and position in mm), Status
- **Measure Work Plane**
  - In: Points (optional, three points touched with the TCP), Scene (optional, the PointCloud from Reconstruct Scene)
  - Out: Work Plane (Plane), Frame (a Robots Frame, only when Robots is installed), Error, Status
- **Check Calibration**
  - In: Image, Tip (the TCP tip in world coordinates)
  - Out: Distance (mm between where the camera sees the tip and where the robot says it is), Reprojection (px),
    Preview, Status
- **Tool TCP**: owned by the teleop session, which defines its parameters.

**Vision 2D** (results in pixels of the Image)
- **Detect Objects**
  - In: Image, Prompt (optional text such as "wooden block"; empty uses RF-DETR, text uses OWLv2), Classes (optional,
    which classes to keep), Threshold (0.5)
  - Out: Detections (Detection2D list), Preview, Status
- **Segment Objects**
  - In: Image, Detections (optional, their boxes as prompts), Points (optional, pixel points as prompts)
  - Out: Detections (with masks added), Preview, Status
- **Estimate Human Pose**
  - In: Image, Detections (the people boxes), Hands (also find hand keypoints)
  - Out: Detections (with keypoints), Gesture (open, fist or none, per hand), Preview, Status
- **Match Features**
  - In: Image, Reference (the reference Image)
  - Out: Points, Reference Points (matched pairs, same order), Transform (shift and turn), Preview, Status
- **Detect Anomalies**
  - In: Image, Good Images (examples without defects), Threshold
  - Out: Detections (the regions that differ), Heatmap, Score, Status
- **Deconstruct Detection2D**
  - In: Detection
  - Out: Class, Score, Box (rotated rectangle in pixels), Mask, Outline, Keypoints, Image

**Vision 3D** (results in Rhino world coordinates = robot base)
- **Locate Objects**
  - In: Detections (from one or more Images), Work Plane (optional)
  - Out: Detections (Detection3D), Points (centres), Method (measured, plane or multi-view), Status
- **Estimate Depth**
  - In: Image, Work Plane (optional, corrects the scale)
  - Out: Image (with depth added and marked estimated), Points (PointCloud), Status
- **Reconstruct Scene**
  - In: Images (from different arm poses), Spacing (point spacing in mm)
  - Out: Points (PointCloud), Mesh (optional), Method, Status
- **Estimate Object Pose**
  - In: Detections (Detection3D), Model (optional, the object's Rhino Mesh), Points (optional, a PointCloud),
    Work Plane
  - Out: Detections (with the full pose), Planes, Fit Error, Status
- **Plan Grasp**
  - In: Pose (the object's pose, a Plane or Detection3D), Grasp (the taught grasp, in the object's own frame),
    Approach (mm), Retreat (mm)
  - Out: Pre-Grasp, Grasp, Retreat (Planes that connect straight to Robots' Create Target), Status
- **Deconstruct Detection3D**
  - In: Detection
  - Out: Class, Score, Pose (Plane), Box, Detection2D (the 2D result it came from)

## 6. Data types

Named after the ROS messages they correspond to. Fields that ROS keeps elsewhere (time, camera pose) travel with the
data, because Grasshopper has no tf tree.

| Type | ROS counterpart | Content | From | To |
|---|---|---|---|---|
| Image | `sensor_msgs/Image` for colour and for depth, + `CameraInfo`, header stamp and the camera's tf pose | colour JPEG and size; optional depth aligned to the colour image (measured, or estimated by Estimate Depth, and marked which); Camera Info if the device provides it; time, sharpness, joints, camera pose, still | any camera component | everything |
| CameraInfo | `sensor_msgs/CameraInfo` | width, height, focal length, principal point, distortion | Calibrate Camera, or the device | Phone Camera, USB Camera, Calibrate Camera, Create Camera Tool; inside every Image for the rest |
| Hand-Eye | static tf from `tool0` to the camera optical frame | a plain Rhino Plane in the flange frame | Calibrate Camera | every camera component, Create Camera Tool |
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
9. A test package of about 1 GB pushed to the Yak test server and installed from a shared-folder package source
   (McNeel forum reports that large pushes can fail); if it fails, the Depth package is split per model or offered on
   the shared drive only.
10. The plugin finds the model folder of an installed package on Rhino 8 (and Rhino 9 when it ships).

Any model that fails here is replaced before its component is built.

## 10. Stages

| Stage | Content | What you can try |
|---|---|---|
| V1 | DDU-UR10-Vision package (ONNX Runtime, LightGlue + ALIKED); Create Calibration Poses, Calibrate Camera, Check Calibration, Measure Work Plane; Locate Objects | calibrate the phone on Ginger in Rhino, click a pixel and see the point on the table |
| V2 | DDU-UR10-Vision-2D package; Detect Objects, Segment Objects; Estimate Object Pose on the plane; Plan Grasp | find the wooden block by name and get Robots targets |
| V3 | DDU-UR10-Vision-Depth package; Estimate Depth, Reconstruct Scene; Estimate Object Pose in any orientation; RealSense Camera if the lab has one, and the camera base class it shares with Phone Camera | point cloud of the table; pose of a meshed object; the same GH file with the phone swapped for the depth camera |
| V4 | DDU-UR10-Vision-People and -Inspect packages; Estimate Human Pose, Match Features, Detect Anomalies; training for Detect Objects | gestures, reference comparison, defect marks |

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
- Packages: [Yak custom package sources (a folder)](https://developer.rhino3d.com/guides/yak/package-sources/),
  [large Yak pushes failing](https://discourse.mcneel.com/t/if-uploading-takes-a-long-time-pushing-to-yak-will-fail/208775);
  model sizes: [RF-DETR Seg Nano ONNX](https://huggingface.co/Younicorn/rf-detr-seg-nano-ONNX),
  [OWLv2 base ONNX](https://huggingface.co/Xenova/owlv2-base-patch16/tree/main/onnx),
  [SAM 2.1 small ONNX](https://huggingface.co/gumka/sam2.1-small-onnx),
  [DA3 Metric-Large](https://huggingface.co/APaul1/DA3METRIC-LARGE), [DA3-BASE](https://huggingface.co/depth-anything/DA3-BASE/blob/main/README.md)
- Runtime: [ONNX Runtime DirectML](https://onnxruntime.ai/docs/execution-providers/DirectML-ExecutionProvider.html),
  [Windows ML execution providers](https://learn.microsoft.com/en-in/windows/ai/new-windows-ml/supported-execution-providers)
