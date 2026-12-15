#! python3
"""Rhino smoke test of the DDU UR10 vision components (offline, read-only: no camera, no robot).

Run inside Rhino 8 with the vision build loaded by Grasshopper:
    Rhino.exe /nosplash /runscript="_-RunPythonScript <this file>"   (quote the path if it has spaces)
Builds a GH document on Ginger's saved look-pose picture (Load Image with the camera pose and Camera Info), runs the
model-free and model components, waits for the background model work, logs every component's message, warnings and
outputs to rhino_smoke.log next to the saved definition, and saves the definition as vision_smoke.gh.
"""
import os
import time
import traceback

OUT = os.environ.get("DDU_SMOKE_OUT", r"C:\dev\ddu-ur10-vision\artifacts\smoke")
os.makedirs(OUT, exist_ok=True)
LOG = os.path.join(OUT, "rhino_smoke.log")
HOME = os.path.expanduser("~")
REFERENCE = os.path.join(HOME, ".phone_vision", "grasp", "reference.jpg")
SKIER = os.environ.get("DDU_SMOKE_PERSON", "")


def log(s):
    with open(LOG, "a", encoding="utf-8") as f:
        f.write(time.strftime("%H:%M:%S ") + s + "\n")


open(LOG, "w").close()
log("start")

import clr
clr.AddReference("Grasshopper")
import System
import Rhino
import Grasshopper
from Grasshopper.Kernel import GH_Document, GH_DocumentIO, GH_RuntimeMessageLevel
from Grasshopper.Kernel.Types import GH_String, GH_Number, GH_Plane, GH_Boolean, GH_Point
log("imports done")


def main():
    Rhino.RhinoDoc.ActiveDoc.ModelUnitSystem = Rhino.UnitSystem.Millimeters

    gh = Grasshopper.Plugin.GH_RhinoScriptInterface()
    gh.LoadEditor()
    gh.ShowEditor()
    log("grasshopper loaded")

    srv = Grasshopper.Instances.ComponentServer
    doc = GH_Document()
    Grasshopper.Instances.DocumentServer.AddDocument(doc)
    Grasshopper.Instances.ActiveCanvas.Document = doc

    comps = {}


    def add(name, guid, x, y):
        obj = srv.EmitObject(System.Guid(guid))
        if obj is None:
            log(f"MISSING component {name} {guid}")
            return None
        obj.CreateAttributes()
        obj.Attributes.Pivot = System.Drawing.PointF(x, y)
        doc.AddObject(obj, False)
        comps[name] = obj
        return obj


    def inp(c, name):
        for p in c.Params.Input:
            if p.Name == name:
                return p
        raise KeyError(f"{c.Name} has no input {name}")


    def out(c, name):
        for p in c.Params.Output:
            if p.Name == name:
                return p
        raise KeyError(f"{c.Name} has no output {name}")


    def put(c, name, *goos):
        p = inp(c, name)
        for g in goos:
            p.PersistentData.Append(g)


    def wire(src, src_out, dst, dst_in):
        inp(dst, dst_in).AddSource(out(src, src_out))


    def plane(o, x, y):
        return Rhino.Geometry.Plane(Rhino.Geometry.Point3d(*o), Rhino.Geometry.Vector3d(*x), Rhino.Geometry.Vector3d(*y))


    # Ginger at the look pose (2026-12-11): camera pose and intrinsics from solve_views.py; table at z = -235.5 mm.
    camera = plane((-113.2892, -847.0437, 330.2283), (0.040012548, 0.978341698, 0.203092388), (0.997310431, -0.026611837, -0.06829139))
    info = "540 960 685.4307778746479 685.4307778746479 266.8507789394363 483.13515373793155 -0.009297989259648014 0 0 0 0 solve_views"
    table = Rhino.Geometry.Plane(Rhino.Geometry.Point3d(0, 0, -235.5), Rhino.Geometry.Vector3d.ZAxis)

    load = add("Load Image", "58b918fe-e52f-435c-9ed8-452f3d91a897", 0, 0)
    put(load, "File", GH_String(REFERENCE))
    put(load, "Pose", GH_Plane(camera))
    put(load, "Camera Info", GH_String(info))

    decon = add("Deconstruct Image", "dcca3e43-3343-45fa-9eab-0d4155d19a94", 250, -200)
    wire(load, "Image", decon, "Image")

    det = add("Detect Objects (prompt)", "ab4f76a2-d950-402e-b99c-05c6fd961e1f", 250, 0)
    wire(load, "Image", det, "Image")
    put(det, "Prompt", GH_String("wooden block"))
    put(det, "Threshold", GH_Number(0.02))

    coco = add("Detect Objects (COCO)", "ab4f76a2-d950-402e-b99c-05c6fd961e1f", 250, 200)
    wire(load, "Image", coco, "Image")
    put(coco, "Threshold", GH_Number(0.3))

    seg = add("Segment Objects", "bb4d94df-12de-42d3-a972-66f20726a90e", 500, 0)
    wire(load, "Image", seg, "Image")
    wire(det, "Detections", seg, "Detections")

    dd2 = add("Deconstruct Detection2D", "aa422c02-1dba-4dce-ad76-8fbd561d2e24", 750, -200)
    wire(seg, "Detections", dd2, "Detection")

    loc = add("Locate Objects", "ee36098c-a88b-4804-aa1a-109659d7d2d3", 750, 0)
    wire(seg, "Detections", loc, "Detections")
    put(loc, "Work Plane", GH_Plane(table))

    dd3 = add("Deconstruct Detection3D", "8e51b07c-2a63-418a-a6d0-ec05085c3b60", 1000, -200)
    wire(loc, "Detections", dd3, "Detection")

    objpose = add("Estimate Object Pose", "0861e2eb-cc3d-4953-82a0-dda20bcb3df0", 1000, 0)
    wire(loc, "Detections", objpose, "Detections")
    put(objpose, "Work Plane", GH_Plane(table))

    grasp = add("Plan Grasp", "63dd7b29-6e86-4d26-a541-f7c279679e36", 1250, 0)
    wire(objpose, "Planes", grasp, "Pose")
    down = Rhino.Geometry.Plane(Rhino.Geometry.Point3d(0, 0, 0), Rhino.Geometry.Vector3d(1, 0, 0), Rhino.Geometry.Vector3d(0, -1, 0))
    put(grasp, "Grasp", GH_Plane(down))

    depth = add("Estimate Depth", "b6578b95-8bf5-41c5-9d48-bf28256a0f02", 250, 400)
    wire(load, "Image", depth, "Image")
    put(depth, "Work Plane", GH_Plane(table))

    wp = add("Measure Work Plane", "e9758f31-3f6b-4469-92f5-ea2ea4a4b416", 500, 400)
    wire(depth, "Points", wp, "Scene")

    check = add("Check Calibration", "adb17ce3-0b68-46ea-a7a5-0cd666385b2d", 500, 600)
    wire(load, "Image", check, "Image")
    put(check, "Tip", GH_Point(Rhino.Geometry.Point3d(-60.9, -763.3, -235.5)))

    poses = add("Create Calibration Poses", "c19b989b-361a-4931-b38a-be534176ed95", 0, 800)
    look_tcp = plane((-60.94624, -763.26685, 304.39112), (-0.99791950, 0.06447221, 0.00006424), (0.06447220, 0.99791950, -0.00010549))
    put(poses, "Look Pose", GH_Plane(look_tcp))

    camtool = add("Create Camera Tool", "ae2d385f-f8a9-401e-9d68-530ef5ffc017", 250, 800)
    handeye = plane((46.834, -86.980, 161.675), (0, 1, 0), (-1, 0, 0))
    put(camtool, "Hand-Eye", GH_Plane(handeye))
    put(camtool, "Camera Info", GH_String(info))

    m2 = add("Match Features", "d8aa1ad3-09c9-4824-a432-55424c6e85f4", 250, 1300)
    wire(load, "Image", m2, "Image")
    wire(load, "Image", m2, "Reference")

    if SKIER and os.path.isfile(SKIER):
        load2 = add("Load Image (person)", "58b918fe-e52f-435c-9ed8-452f3d91a897", 0, 1100)
        put(load2, "File", GH_String(SKIER))
        pdet = add("Detect Objects (person)", "ab4f76a2-d950-402e-b99c-05c6fd961e1f", 250, 1100)
        wire(load2, "Image", pdet, "Image")
        put(pdet, "Classes", GH_String("person"))
        hp = add("Estimate Human Pose", "e6d98cd3-e58d-40e0-b999-2bc4e551c41c", 500, 1100)
        wire(load2, "Image", hp, "Image")
        wire(pdet, "Detections", hp, "Detections")
        put(hp, "Hands", GH_Boolean(True))

    log(f"{len(comps)} components placed")

    def busy():
        return [n for n, c in comps.items() if getattr(c, "Message", None) == "Working"]

    def describe(goo):
        try:
            v = goo.ScriptVariable() if hasattr(goo, "ScriptVariable") else goo
            s = str(v)
        except Exception as e:
            s = f"<{e}>"
        return s.replace("\n", " ")[:160]

    def run(label, detail):
        """Solves, waits until no component says Working, then logs each component's own time (its message bar)."""
        log(f"--- {label}")
        start = time.time()
        doc.NewSolution(False)
        log(f"first pass {time.time() - start:.2f} s")
        quiet = 0
        while time.time() - start < 900:
            Rhino.RhinoApp.Wait()
            time.sleep(0.25)
            if busy():
                quiet = 0
                continue
            quiet += 1
            if quiet > 16 and time.time() - start > 6:
                break
        log(f"{label}: all done after {time.time() - start - 4:.1f} s (still working: {busy()})")
        for name, c in comps.items():
            sync = c.ProcessorTime.TotalMilliseconds if hasattr(c, "ProcessorTime") else 0
            log(f"== {name}: message '{c.Message}', solve {sync:.0f} ms")
            for level in (GH_RuntimeMessageLevel.Error, GH_RuntimeMessageLevel.Warning, GH_RuntimeMessageLevel.Remark):
                for m in c.RuntimeMessages(level):
                    log(f"   {level}: {m}")
            if detail:
                for p in c.Params.Output:
                    items = list(p.VolatileData.AllData(True))
                    first = "; ".join(describe(g) for g in items[:3])
                    log(f"   out {p.Name}: {len(items)} item(s) {first}")

    # Cold: opens every model (session load + first run). Warm: a copy of the picture under another name gives a new
    # frame, so every model runs again with its session already open.
    run("cold run", True)
    copy = os.path.join(OUT, "reference_copy.jpg")
    with open(REFERENCE, "rb") as a, open(copy, "wb") as b:
        b.write(a.read())
    p = inp(load, "File")
    p.PersistentData.Clear()
    p.PersistentData.Append(GH_String(copy))
    load.ExpireSolution(False)
    person = comps.get("Load Image (person)")
    if person is not None:
        copy2 = os.path.join(OUT, "person_copy.jpg")
        with open(SKIER, "rb") as a, open(copy2, "wb") as b:
            b.write(a.read())
        q = inp(person, "File")
        q.PersistentData.Clear()
        q.PersistentData.Append(GH_String(copy2))
        person.ExpireSolution(False)
    run("warm run", False)

    path = os.path.join(OUT, "vision_smoke.gh")
    GH_DocumentIO(doc).SaveQuiet(path)
    log(f"saved {path}")
    log("DONE")


try:
    main()
except Exception:
    log("FAILED\n" + traceback.format_exc())
