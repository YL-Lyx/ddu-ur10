#! python3
"""Live test of the DDU UR10 vision components with the Phone Camera (read-only: no robot session, nothing moves).

Start a Rhino 8 with this script, e.g. Rhino.exe /nosplash /runscript="_-RunPythonScript <this file>".
Grasshopper loads the plugin from DDU_GHA_FOLDER (default: the vision worktree's build), set in this Rhino's memory
only: the shared settings file keeps its value, and the old value is put back in memory right after loading.
Opens a GH document with a Phone Camera (Rate DDU_LIVE_RATE, default 8) feeding the model components, and waits for
the phone. From the first picture on it logs every change of each component's message bar and of the camera status
for DDU_LIVE_SECONDS (default 120), then a summary per component, to artifacts/smoke/rhino_live.log. The document stays
open afterwards, live. Create artifacts/smoke/stop to end the measurement early.
"""
import os
import re
import time
import traceback

OUT = os.environ.get("DDU_SMOKE_OUT", r"C:\dev\ddu-ur10-vision\artifacts\smoke")
os.makedirs(OUT, exist_ok=True)
LOG = os.path.join(OUT, "rhino_live.log")
STOP = os.path.join(OUT, "stop")
SECONDS = float(os.environ.get("DDU_LIVE_SECONDS", "120"))
RATE = float(os.environ.get("DDU_LIVE_RATE", "8"))
GHA = os.environ.get("DDU_GHA_FOLDER", r"C:\dev\ddu-ur10-vision\artifacts\plugin\Debug")
REFERENCE = os.path.join(os.path.expanduser("~"), ".phone_vision", "grasp", "reference.jpg")
T0 = time.time()


def log(s):
    with open(LOG, "a", encoding="utf-8") as f:
        f.write(f"{time.strftime('%H:%M:%S')} {time.time() - T0:7.1f} {s}\n")


open(LOG, "w").close()
if os.path.exists(STOP):
    os.remove(STOP)
log("start")

import System
import Rhino
import Grasshopper
from Grasshopper.Kernel import GH_Document, GH_RuntimeMessageLevel
from Grasshopper.Kernel.Types import GH_String, GH_Number, GH_Boolean


def load_grasshopper():
    settings = Grasshopper.Instances.Settings
    key = "Assemblies:Folders"
    before = settings.GetValue(key, "")
    settings.SetValue(key, GHA)
    log(f"plugin folder in memory: {GHA} (file value {before})")
    try:
        gh = Grasshopper.Plugin.GH_RhinoScriptInterface()
        gh.LoadEditor()
        gh.ShowEditor()
    finally:
        settings.SetValue(key, before)
        log(f"plugin folder in memory restored to {before}")
    asm = Grasshopper.Instances.ComponentServer.FindAssemblyByObject(System.Guid("ab4f76a2-d950-402e-b99c-05c6fd961e1f"))
    where = asm.Location if asm is not None else "not loaded"
    log(f"DDU UR10 vision components from: {where}")
    if not str(where).lower().startswith(GHA.lower()):
        raise RuntimeError("wrong plugin build loaded: " + str(where))


def main():
    load_grasshopper()
    srv = Grasshopper.Instances.ComponentServer
    doc = GH_Document()
    Grasshopper.Instances.DocumentServer.AddDocument(doc)
    canvas = Grasshopper.Instances.ActiveCanvas
    canvas.Document = doc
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

    info = ("540 960 685.4307778746479 685.4307778746479 266.8507789394363 483.13515373793155 "
            "-0.009297989259648014 0 0 0 0 solve_views")
    cam = add("Phone Camera", "da8e308d-efe8-40f9-a3db-5df9f1141b2d", 60, 60)
    put(cam, "Rate", GH_Number(RATE))
    put(cam, "Camera Info", GH_String(info))

    coco = add("Detect Objects (COCO)", "ab4f76a2-d950-402e-b99c-05c6fd961e1f", 420, 40)
    wire(cam, "Image", coco, "Image")
    put(coco, "Threshold", GH_Number(0.4))
    seg = add("Segment Objects", "bb4d94df-12de-42d3-a972-66f20726a90e", 700, 40)
    wire(cam, "Image", seg, "Image")
    wire(coco, "Detections", seg, "Detections")

    prompt = add("Detect Objects (prompt)", "ab4f76a2-d950-402e-b99c-05c6fd961e1f", 980, 40)
    wire(cam, "Image", prompt, "Image")
    put(prompt, "Prompt", GH_String(os.environ.get("DDU_LIVE_PROMPT", "wooden block")))
    put(prompt, "Threshold", GH_Number(0.02))

    person = add("Detect Objects (person)", "ab4f76a2-d950-402e-b99c-05c6fd961e1f", 420, 380)
    wire(cam, "Image", person, "Image")
    put(person, "Classes", GH_String("person"))
    pose = add("Estimate Human Pose", "e6d98cd3-e58d-40e0-b999-2bc4e551c41c", 700, 380)
    wire(cam, "Image", pose, "Image")
    wire(person, "Detections", pose, "Detections")
    put(pose, "Hands", GH_Boolean(True))

    depth = add("Estimate Depth", "b6578b95-8bf5-41c5-9d48-bf28256a0f02", 980, 380)
    wire(cam, "Image", depth, "Image")

    if os.environ.get("DDU_LIVE_MATCH", "1") == "1" and os.path.isfile(REFERENCE):
        ref = add("Load Image (reference)", "58b918fe-e52f-435c-9ed8-452f3d91a897", 60, 420)
        put(ref, "File", GH_String(REFERENCE))
        match = add("Match Features", "d8aa1ad3-09c9-4824-a432-55424c6e85f4", 1260, 40)
        wire(cam, "Image", match, "Image")
        wire(ref, "Image", match, "Reference")

    log(f"{len(comps)} components placed")
    try:
        canvas.Viewport.Zoom = 0.85
        canvas.Viewport.MidPoint = System.Drawing.PointF(760, 420)
        canvas.Refresh()
    except Exception as e:
        log(f"zoom failed: {e}")
    doc.NewSolution(False)
    log("first solution; waiting for the phone (open the phone page, tap Open camera)")

    def status():
        try:
            items = list(out(cam, "Status").VolatileData.AllData(True))
            return str(items[0]).split("\n")[0] if items else ""
        except Exception as e:
            return f"<{e}>"

    models = [n for n in comps if n not in ("Phone Camera", "Load Image (reference)")]
    clock = time.perf_counter
    sol = {"start": None, "times": [], "proc": {n: 0.0 for n in comps}}

    def on_start(sender, e):
        sol["start"] = clock()

    # A component's ProcessorTime is its time in the last solution it took part in, so it counts only when the component
    # was expired (and so recomputed) since the previous solution.
    dirty = {n: False for n in comps}
    sol["runs"] = {n: 0 for n in comps}

    def expired_handler(name):
        def handler(sender, e):
            dirty[name] = True
        return handler

    for n, c in comps.items():
        c.SolutionExpired += expired_handler(n)

    def on_end(sender, e):
        if sol["start"] is not None:
            sol["times"].append(clock() - sol["start"])
        for n, c in comps.items():
            if not dirty[n]:
                continue
            dirty[n] = False
            try:
                sol["proc"][n] += c.ProcessorTime.TotalMilliseconds / 1000.0
                sol["runs"][n] += 1
            except Exception:
                pass

    doc.SolutionStart += on_start
    doc.SolutionEnd += on_end
    # Rhino viewport frames: from the first to the last conduit step of a frame, all viewports together.
    view = {"start": None, "times": []}

    def on_view_start(sender, e):
        if view["start"] is None:
            view["start"] = clock()

    def on_view_end(sender, e):
        if view["start"] is not None:
            view["times"].append(clock() - view["start"])
            view["start"] = None

    try:
        Rhino.Display.DisplayPipeline.CalculateBoundingBox += on_view_start
        Rhino.Display.DisplayPipeline.DrawForeground += on_view_end
    except Exception as e:
        log(f"viewport events not hooked: {e}")
    paint = {"start": None, "times": []}

    def on_paint_start(sender):
        paint["start"] = clock()

    def on_paint_end(sender):
        if paint["start"] is not None:
            paint["times"].append(clock() - paint["start"])
            paint["start"] = None

    try:
        canvas.CanvasPrePaintGroups += on_paint_start
        canvas.CanvasPostPaintOverlay += on_paint_end
    except Exception as e:
        log(f"canvas paint events not hooked: {e}")

    # UI latency: a background thread asks the UI thread to run a callback every 100 ms; the delay until it runs is
    # how long a click or a redraw would wait (this script's own loop adds at most about 30 ms).
    import threading
    probe = {"lat": [], "run": True}

    def ping():
        t = clock()

        def back():
            probe["lat"].append(clock() - t)
        Rhino.RhinoApp.InvokeOnUiThread(System.Action(back))

    def pinger():
        while probe["run"]:
            try:
                ping()
            except Exception:
                pass
            time.sleep(0.1)

    threading.Thread(target=pinger, daemon=True).start()

    def finished(c):
        try:
            return int(c.Finished), float(c.LastMilliseconds)
        except Exception:
            return 0, 0.0

    def stats(v, unit=1000.0):
        if not v:
            return "none"
        v = sorted(v)
        return (f"n {len(v)}, median {v[len(v) // 2] * unit:.0f} ms, p90 {v[int(len(v) * 0.9)] * unit:.0f} ms, "
                f"max {v[-1] * unit:.0f} ms")

    last = {n: None for n in comps}
    count0 = {n: finished(c)[0] for n, c in comps.items() if n in models}
    seen = dict(count0)
    took = {n: [] for n in models}
    last_status = None
    last_status_time = 0
    first = None
    window = time.time()
    end_by = time.time() + 900
    while time.time() < end_by:
        Rhino.RhinoApp.Wait()
        time.sleep(0.02)
        if os.path.exists(STOP):
            log("stop file")
            break
        st = status()
        if st != last_status and time.time() - last_status_time > 5:
            log(f"[camera] {st}")
            last_status, last_status_time = st, time.time()
        for n, c in comps.items():
            m = str(c.Message)
            if n in took:
                k, ms = finished(c)
                if k != seen[n]:
                    if first is not None:
                        took[n].append(ms)
                    seen[n] = k
            if m == last[n]:
                continue
            if first is None or not re.match(r"[0-9.]+ (ms|s)", m):
                log(f"{n}: {m}")
            last[n] = m
            if first is None and n in models and m in ("Working", "Loading model"):
                first = time.time()
                end_by = first + SECONDS
                count0 = {x: finished(comps[x])[0] for x in models}
                sol["times"].clear()
                paint["times"].clear()
                sol["proc"] = {x: 0.0 for x in comps}
                sol["runs"] = {x: 0 for x in comps}
                view["times"].clear()
                probe["lat"].clear()
                log(f"first picture: measuring {SECONDS:.0f} s")
        if first is not None and time.time() - window >= 10:
            window = time.time()
            log(f"[ui] latency {stats(probe['lat'][-100:])}; solutions {len(sol['times'])}; "
                + ", ".join(f"{n.split(' (')[0][:14]} {finished(comps[n])[0] - count0[n]}" for n in models))

    span = time.time() - (first or time.time())
    log(f"--- summary over {span:.0f} s after the first picture")
    probe["run"] = False
    log(f"UI latency (a posted callback waits): {stats(probe['lat'])}")
    log(f"GH solutions: {stats(sol['times'])}, {len(sol['times']) / max(span, 1):.1f}/s")
    log(f"canvas paints: {stats(paint['times'])}, {len(paint['times']) / max(span, 1):.1f}/s")
    log(f"viewport frames: {stats(view['times'])}, {len(view['times']) / max(span, 1):.1f}/s")
    log("UI-thread solve time per component (total; runs; per run): "
        + ", ".join(f"{n} {t:.1f} s; {sol['runs'][n]}; {t * 1000 / max(sol['runs'][n], 1):.0f} ms"
                    for n, t in sorted(sol["proc"].items(), key=lambda kv: -kv[1])))
    for n in models:
        k = finished(comps[n])[0] - count0[n]
        d = sorted(took[n])
        if d:
            log(f"{n}: {k} results ({k / max(span, 1):.2f}/s), job median {d[len(d) // 2]:.0f} ms, p90 "
                f"{d[int(len(d) * 0.9)]:.0f} ms; now '{comps[n].Message}'")
        else:
            log(f"{n}: {k} results; now '{comps[n].Message}'")
        for level in (GH_RuntimeMessageLevel.Error, GH_RuntimeMessageLevel.Warning):
            for m in comps[n].RuntimeMessages(level):
                log(f"   {level}: {m}")
    log("DONE (document stays open and live)")


try:
    main()
except Exception:
    log("FAILED\n" + traceback.format_exc())
