using System.Drawing;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Time;
using DDU.UR10.Vision;
using Grasshopper.Kernel;
using Rhino;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>
/// Capture Views: one sharp picture each time the arm stops at a new place, for Calibrate Camera and Measure Work
/// Surface. It watches the arm through the camera's robot session; it never moves the arm.
/// </summary>
public sealed class CaptureViewsComponent : GH_Component
{
    const double SettleSeconds = 1.0;          // the arm stands still this long before the picture is asked for
    const double NewPlaceM = 0.005, NewPlaceRad = 2 * Math.PI / 180;

    readonly object _gate = new();
    readonly List<CameraImage> _images = [];
    LiveCamera? _camera;
    System.Threading.Timer? _timer;
    long _stillSince;
    Pose? _last;
    bool _busy, _resetHeld;
    string _state = "";

    public CaptureViewsComponent()
        : base("Capture Views", "Capture",
            "Takes one fresh high-resolution picture each time the arm stops at a new place (still for 1 s, 5 mm or 2 degrees from " +
            "the last picture), and keeps it only if the arm stood still while it was taken. Run Create Calibration Poses' or " +
            "Measure Work Surface's Targets with a wait of 3 s at each. Needs Phone Camera with a robot Session. Never moves the arm.",
            DDU_UR10Info.Tab, "Camera")
    { }

    public override Guid ComponentGuid => new("5d0f6c1e-7a52-4c8e-9a0b-2f6e3c1d8b47");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.CaptureViews;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Camera", "Camera", "Phone Camera's Camera output (with a Session).", GH_ParamAccess.item);
        p.AddBooleanParameter("Reset", "Reset", "Connect a Button: forgets the pictures taken so far.", GH_ParamAccess.item, false);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p) =>
        p.AddGenericParameter("Images", "Images", "The pictures, oldest first, each with its robot pose (for Calibrate Camera and Measure Work Surface).", GH_ParamAccess.list);

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        da.GetData(0, ref o);
        bool reset = false;
        da.GetData(1, ref reset);
        var camera = Geo.Unwrap<LiveCamera>(o);
        List<CameraImage> images;
        lock (_gate)
        {
            if (reset && !_resetHeld) { _images.Clear(); _last = null; }
            _resetHeld = reset;
            _camera = camera;
            images = [.. _images];
        }
        _timer ??= new System.Threading.Timer(_ => Tick(), null, 200, 200);
        da.SetDataList(0, images.Select(i => new GH_CameraImage(i)));
        if (camera is null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Connect Phone Camera's Camera output.");
        else if (camera.History is null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Phone Camera has no robot Session: Capture Views cannot tell when the arm stops.");
        string state;
        lock (_gate) state = _state;
        Message = $"{images.Count} views" + (state.Length > 0 ? " · " + state : "");
    }

    void Tick()
    {
        LiveCamera? cam;
        lock (_gate)
        {
            cam = _camera;
            if (_busy) return;
        }
        var history = cam?.History;
        if (cam is null || history is null) { SetState(""); return; }
        if (!cam.Hub.IsLive) { SetState("no phone"); return; }
        var (_, lastSample) = history.Range;
        long now = MonoClock.Now;
        if (lastSample == 0 || now - lastSample > MonoClock.FromSeconds(0.5)) { SetState("no robot data"); return; }
        long t = lastSample - MonoClock.FromSeconds(0.2);
        if (!history.IsStill(t, 0.2) || !history.TryGetFlangePose(t, out var flange, out _))
        {
            lock (_gate) _stillSince = 0;
            SetState("arm moving");
            return;
        }
        lock (_gate)
        {
            if (_stillSince == 0) _stillSince = t;
            if (t - _stillSince < MonoClock.FromSeconds(SettleSeconds)) return;
            if (_last is Pose l && l.DistanceTo(flange) < NewPlaceM && l.AngleTo(flange) < NewPlaceRad) { _state = "waiting for the next pose"; return; }
            _busy = true;
            _state = "taking a picture";
        }
        Task.Run(async () =>
        {
            bool added = false;
            try
            {
                var frame = await cam.Hub.SnapshotAsync().ConfigureAwait(false);
                if (frame is null) return;
                var image = cam.Locate(frame);
                // Keep it only if the arm stood still while it was taken, where it stood when it was asked for.
                if (image.Still == true && image.Flange is Pose f && f.DistanceTo(flange) < 0.001 && f.AngleTo(flange) < 0.002)
                {
                    lock (_gate) { _images.Add(image); _last = flange; _state = "waiting for the next pose"; }
                    added = true;
                }
            }
            catch (Exception e) { VisionLog.Write($"Capture Views: {e.Message}"); }
            finally
            {
                lock (_gate) _busy = false;
                if (added) Refresh();
            }
        });
    }

    void SetState(string s)
    {
        bool changed;
        lock (_gate) { changed = _state != s; _state = s; }
        if (changed) Refresh();
    }

    void Refresh() => RhinoApp.InvokeOnUiThread((Action)(() =>
    {
        if (OnPingDocument() is { } doc) doc.ScheduleSolution(5, _ => ExpireSolution(false));
    }));

    void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        Stop();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) Stop();
        base.DocumentContextChanged(document, context);
    }
}
