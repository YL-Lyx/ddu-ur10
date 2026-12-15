using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>
/// Phone Camera: a phone as a camera. Drop it, scan the QR code on the component with the phone, tap Open camera.
/// Pictures stay on this PC. With a robot Session and a Hand-Eye, every Image also carries the camera pose and joint
/// angles at the moment it was taken (read-only; this component never moves the robot).
/// </summary>
public sealed partial class PhoneCameraComponent : GH_Component
{
    static readonly Guid Id = new("da8e308d-efe8-40f9-a3db-5df9f1141b2d");

    const int TimerMs = 125;   // face redraw at most 8 times a second

    CameraHub? _hub;
    System.Threading.Timer? _timer;
    readonly object _gate = new();
    volatile bool _newFrame;
    long _lastSolve;
    double _rate = 2;
    bool _snapshotHeld;          // Snapshot input was true at the last solution (rising edge detection)
    bool _snapshotRunning;
    CameraFrame? _snapshotResult; // finished snapshot, output at the next solution
    CameraFrame? _held;           // last snapshot, kept as output while Rate is 0
    long _imageSeq = -1;
    Bitmap? _image;
    HubStage _stage = HubStage.NotListening;
    string _pairingKey = "";
    bool _localApi;
    int _adapter;

    public PhoneCameraComponent()
        : base("Phone Camera", "Camera",
            "A phone as a camera. Scan the QR code on this component with the phone (same Wi-Fi or the phone's hotspot), " +
            "accept the certificate warning once, then tap Open camera. Pictures stay on this PC.",
            DDU_UR10Info.Tab, "Camera")
    {
    }

    public override Guid ComponentGuid => Id;

    public override GH_Exposure Exposure => GH_Exposure.primary;

    protected override Bitmap Icon => CameraIcons.Camera;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddBooleanParameter("Run", "Run", "Starts the phone camera. True by default: dropping the component is enough to scan.",
            GH_ParamAccess.item, true);
        p.AddGenericParameter("Session", "Session",
            "Optional robot session (UR Teleop, or anything that provides a joint history). Connected means the camera sits on " +
            "the arm: each Image gets the joint angles and camera pose at the moment it was taken. Read-only.",
            GH_ParamAccess.item);
        p.AddPlaneParameter("Hand-Eye", "Hand-Eye",
            "Optional hand-eye calibration (eye-in-hand): the camera pose in the flange frame (UR tool0), optical axes: " +
            "Z = line of sight, X = image right, Y = image down.",
            GH_ParamAccess.item);
        p.AddNumberParameter("Rate", "Rate", "Output refreshes per second while pictures arrive (at most 8). 5 or more also asks the phone for its full rate " +
            "(a picture every 60 ms instead of 200 ms). 0 = only when Snapshot is pressed.",
            GH_ParamAccess.item, 2.0);
        p.AddBooleanParameter("Snapshot", "Snapshot", "Connect a Button: asks the phone for a fresh high-resolution picture (1600 px).",
            GH_ParamAccess.item, false);
        p.AddGenericParameter("Camera Info", "Camera Info",
            "Optional camera intrinsics from Calibrate Camera (any picture size with the same aspect; scaled to each picture). " +
            "Every Image then carries them, for the 3D components.", GH_ParamAccess.item);
        p[1].Optional = true;
        p[2].Optional = true;
        p[5].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Image", "Image",
            "Image: the phone's JPEG, size, capture time and sharpness; with Session also the joint angles, " +
            "the camera pose and whether the arm stood still. Connect it to the vision components.", GH_ParamAccess.item);
        p.AddGenericParameter("Bitmap", "Bitmap", "The picture as a System.Drawing.Bitmap, for other plugins.", GH_ParamAccess.item);
        p.AddPlaneParameter("Pose", "Pose",
            "Camera pose when the picture was taken, in Rhino world (= robot base): origin at the camera, Z = line of sight, " +
            "X = image right. Empty without Session and Hand-Eye.", GH_ParamAccess.item);
        p.AddGenericParameter("Camera", "Camera", "Live camera, for components that take pictures on their own.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "What the camera is doing, or where the connection is stuck and what to do.",
            GH_ParamAccess.item);
    }

    public override void CreateAttributes() => m_attributes = new CameraAttributes(this);

    protected override void SolveInstance(IGH_DataAccess da)
    {
        bool run = true;
        da.GetData(0, ref run);
        object? session = null;
        da.GetData(1, ref session);
        Plane handEye = Plane.Unset;
        bool hasHandEye = da.GetData(2, ref handEye) && handEye.IsValid;
        double rate = 2;
        da.GetData(3, ref rate);
        bool snapshot = false;
        da.GetData(4, ref snapshot);
        object? infoObj = null;
        if (Params.Input.Count > 5) da.GetData(5, ref infoObj);
        var info = Geo.Unwrap<DDU.UR10.Vision.Geometry.CameraInfo>(infoObj);

        _lastSolve = Stopwatch.GetTimestamp();
        if (!run)
        {
            StopHub();
            Message = "Off";
            da.SetData(4, "Off. Set Run to true to start the camera.");
            return;
        }

        var hub = StartHub();
        _rate = double.IsFinite(rate) ? Math.Clamp(rate, 0, 30) : 2;
        if (snapshot && !_snapshotHeld) BeginSnapshot(hub);
        _snapshotHeld = snapshot;

        CameraFrame? frame;
        CameraFrame? fresh;
        lock (_gate)
        {
            fresh = _snapshotResult;
            _snapshotResult = null;
            if (fresh is not null) _held = fresh;
        }
        if (fresh is not null) frame = fresh;
        else if (_rate > 0) frame = hub.IsLive ? hub.Latest : null;
        else frame = _held;
        _newFrame = false;

        var history = JointHistorySource.From(session);
        if (session is not null && history is null)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Session does not provide a joint history; Pose stays empty.");
        double units = PoseConvert.UnitsPerMetre;
        Pose? handEyePose = hasHandEye ? PoseConvert.ToPose(handEye, units) : null;
        CameraImage? posed = frame is null ? null : CameraImage.Locate(frame, history, handEyePose, info);
        if (posed is not null && history is not null && posed.Joints is null)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "No joint angles at the capture time: the robot data does not cover it.");
        if (history is not null && !hasHandEye)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Connect Hand-Eye (camera pose in the flange frame) to get Pose.");

        if (posed is not null)
        {
            da.SetData(0, new GH_CameraImage(posed));
            da.SetData(1, new GH_ObjectWrapper(ImageOf(posed.Frame)));
            if (posed.Camera is Pose cam) da.SetData(2, PoseConvert.ToPlane(cam, units));
        }
        da.SetData(3, new GH_CameraHub(hub));
        string status = StatusText(hub, posed);
        da.SetData(4, status);
        Message = ShortStatus(hub);
        if (_snapshotRunning) Message = "Snapshot…";
    }

    // ------------------------------------------------------------------ hub lifetime

    CameraHub StartHub()
    {
        if (_hub is not null) return _hub;
        var hub = CameraService.Acquire(this);
        if (_localApi && !CameraService.LocalApiWanted) CameraService.SetLocalApi(true);
        hub.FrameArrived += OnFrame;
        hub.Changed += OnHubChanged;
        CameraService.FirewallChecked += OnHubChanged;
        _hub = hub;
        _stage = hub.Stage;
        _timer = new System.Threading.Timer(_ => Tick(), null, TimerMs, TimerMs);
        return hub;
    }

    void StopHub()
    {
        var hub = _hub;
        if (hub is null) return;
        _hub = null;
        _timer?.Dispose();
        _timer = null;
        hub.FrameArrived -= OnFrame;
        hub.Changed -= OnHubChanged;
        CameraService.FirewallChecked -= OnHubChanged;
        CameraService.Release(this);
        ClearFace();
        lock (_gate)
        {
            _image?.Dispose();
            _image = null;
            _imageSeq = -1;
        }
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        StopHub();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context == GH_DocumentContext.Close) StopHub();
        base.DocumentContextChanged(document, context);
    }

    // ------------------------------------------------------------------ background: frames and refresh

    void OnFrame(CameraFrame frame)
    {
        _newFrame = true;
        UpdateThumbnail(frame);
    }

    void OnHubChanged() => _faceDirty = true;

    /// <summary>Timer thread: decides whether to redraw the face and whether to recompute the outputs.</summary>
    void Tick()
    {
        try
        {
            var hub = _hub;
            if (hub is null) return;
            bool expire = false;
            var stage = hub.Stage;
            if (stage != _stage)
            {
                _stage = stage;
                _faceDirty = true;
                expire = true;
            }
            string key = hub.Pin + "|" + string.Join("|", hub.PairingUrls.Select(u => u.Url));
            if (key != _pairingKey)
            {
                _pairingKey = key;
                _faceDirty = true;
            }
            double since = (Stopwatch.GetTimestamp() - _lastSolve) / (double)Stopwatch.Frequency;
            if (_newFrame && _rate > 0 && since >= 1.0 / _rate)
            {
                expire = true;
                // decode the picture here, so the solution on the UI thread finds it ready
                if (hub.IsLive && hub.Latest is { } latest) ImageOf(latest);
            }
            if (_rate >= 5) hub.RequestFast(1);   // phone sends a picture every 60 ms instead of 200 ms
            bool snapshotDone;
            lock (_gate) snapshotDone = _snapshotResult is not null;
            if (snapshotDone) expire = true;

            bool redraw = _faceDirty;
            _faceDirty = false;
            if (!expire && !redraw) return;
            RhinoApp.InvokeOnUiThread((Action)(() => OnUi(expire, redraw)));
        }
        catch (Exception e)
        {
            VisionLog.Write("Camera component timer: " + e.Message);
        }
    }

    void OnUi(bool expire, bool redraw)
    {
        try
        {
            if (_hub is null) return;
            var doc = OnPingDocument();
            if (doc is null) return;
            if (expire && doc.Enabled && !Locked)
            {
                _newFrame = false;
                _lastSolve = Stopwatch.GetTimestamp();
                doc.ScheduleSolution(1, _ => ExpireSolution(false));
            }
            if (redraw) Grasshopper.Instances.ActiveCanvas?.Invalidate();
        }
        catch (Exception e)
        {
            VisionLog.Write("Camera component refresh: " + e.Message);
        }
    }

    void BeginSnapshot(CameraHub hub)
    {
        if (_snapshotRunning || !hub.IsLive) return;
        _snapshotRunning = true;
        Task.Run(async () =>
        {
            try
            {
                var frame = await hub.SnapshotAsync().ConfigureAwait(false);
                if (frame is not null)
                    lock (_gate) _snapshotResult = frame;
            }
            catch (Exception e)
            {
                VisionLog.Write("Snapshot failed: " + e.Message);
            }
            finally
            {
                _snapshotRunning = false;
                _faceDirty = true;
            }
        });
    }

    Bitmap ImageOf(CameraFrame frame)
    {
        lock (_gate)
        {
            if (_image is not null && _imageSeq == frame.Seq) return _image;
            using var stream = new MemoryStream(frame.Jpeg, writable: false);
            using var decoded = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
            // A copy that no longer needs the stream; downstream components may keep it.
            _image = new Bitmap(decoded);
            _imageSeq = frame.Seq;
            return _image;
        }
    }

    // ------------------------------------------------------------------ status text

    internal static string ShortStatus(CameraHub hub) => hub.Stage switch
    {
        HubStage.Live => string.Create(CultureInfo.InvariantCulture, $"Live {hub.Fps:0} fps"),
        HubStage.NotListening => "No network",
        HubStage.Waiting => "Scan the QR code",
        HubStage.NoConnection => "No phone reached this PC",
        HubStage.CertificateNotAccepted => "Accept the certificate",
        HubStage.NotPaired => "Not paired",
        HubStage.NoFrames => "Tap Open camera",
        HubStage.Stopped => "Phone stopped",
        _ => hub.Stage.ToString(),
    };

    internal static string Hint(CameraHub hub)
    {
        var firewall = CameraService.Firewall;
        var urls = hub.PhoneUrls;
        string url = urls.Count > 0 ? urls[0].Url : "";
        string pin = FormatPin(hub.Pin);
        switch (hub.Stage)
        {
            case HubStage.NotListening:
                return "No usable network. Connect this PC to Wi-Fi or to the phone's hotspot (wired Ethernet is not used for phones).";
            case HubStage.Waiting:
                return $"Scan the QR code with the phone's camera app (phone on the same Wi-Fi as this PC), or open {url} and enter {pin}.";
            case HubStage.NoConnection:
                return firewall?.Problem is { } p
                    ? "No phone has reached this PC. " + p
                    : "No phone has reached this PC. Check that the phone is on the same network. " +
                      "Campus networks may block traffic between devices: then use the phone's hotspot.";
            case HubStage.CertificateNotAccepted:
                return "The phone refused this PC's certificate. On the phone tap Advanced (or Show details), then Proceed / visit the website.";
            case HubStage.NotPaired:
                return $"The page opened but pairing failed: each QR code works once. Scan the new code, or enter {pin}.";
            case HubStage.NoFrames:
                return "Paired. On the phone, tap Open camera and allow the camera.";
            case HubStage.Live:
                return string.Create(CultureInfo.InvariantCulture,
                    $"{hub.Device} · {hub.Fps:0} fps · {hub.Latest?.Width}x{hub.Latest?.Height} · {hub.LagMs:0} ms");
            case HubStage.Stopped:
                return "The phone stopped sending. Keep the camera page in front and the screen on.";
            default:
                return hub.Stage.ToString();
        }
    }

    static string StatusText(CameraHub hub, CameraImage? posed)
    {
        var lines = new List<string> { Hint(hub) };
        if (hub.Stage != HubStage.Live && CameraService.Firewall?.Problem is { } fw && hub.Stage != HubStage.NoConnection)
            lines.Add(fw);
        var urls = hub.PhoneUrls;
        if (urls.Count > 0)
            lines.Add("Phone page: " + string.Join(", ", urls.Select(u => $"{u.Url} ({u.Adapter})")));
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"Paired phones: {hub.PairedPhones}"));
        if (hub.LocalApiRunning) lines.Add("Local API: http://127.0.0.1:8791/ (for Python tools)");
        else if (hub.LocalApiError is { } err) lines.Add("Local API: " + err);
        if (posed is not null)
        {
            var f = posed.Frame;
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"Image #{f.Seq}: {f.Width}x{f.Height}{(f.IsHi ? " snapshot" : "")}, sharpness {f.Sharpness:0}, lag {f.LagMs:0} ms"));
            if (posed.Joints is not null)
            {
                string still = posed.Still switch { true => "arm still", false => "arm moving", null => "stillness unknown" };
                lines.Add($"Robot at capture time: {still}, flange pose {(posed.CalibratedFlange ? "calibrated (controller)" : "nominal kinematics")}");
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    internal static string FormatPin(string pin) => pin.Length == 8 ? pin[..4] + " " + pin[4..] : pin;

    // ------------------------------------------------------------------ menu

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        var hub = _hub;
        Menu_AppendItem(menu, "Show pairing…", (_, _) => PairingWindow.ShowFor(this), hub is not null);
        var urls = hub?.PairingUrls ?? [];
        if (urls.Count > 1)
        {
            for (int i = 0; i < urls.Count; i++)
            {
                int index = i;
                Menu_AppendItem(menu, $"QR code for {urls[i].Adapter}", (_, _) => { _adapter = index; _faceDirty = true; Grasshopper.Instances.ActiveCanvas?.Invalidate(); },
                    true, _adapter == i);
            }
        }
        Menu_AppendSeparator(menu);
        var firewall = CameraService.Firewall;
        Menu_AppendItem(menu, "Allow phone connections (administrator)…", (_, _) => AllowPhoneConnections(),
            firewall is null || !firewall.Open);
        Menu_AppendItem(menu, "Forget paired phones", (_, _) =>
        {
            if (MessageBox.Show("Forget all paired phones? Each phone has to scan a new QR code afterwards.", "Phone Camera",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            _hub?.Unpair();
            ExpireSolution(true);
        }, hub is not null && hub.PairedPhones > 0);
        Menu_AppendSeparator(menu);
        Menu_AppendItem(menu, "Local API for Python tools (127.0.0.1:8791)", (_, _) =>
        {
            _localApi = !_localApi;
            CameraService.SetLocalApi(_localApi);
            ExpireSolution(true);
        }, true, _localApi);
        Menu_AppendItem(menu, "Open live preview in the browser", (_, _) => OpenPreview(), hub?.LocalApiRunning == true);
        Menu_AppendItem(menu, "Open the log folder", (_, _) => OpenFolder(Path.GetDirectoryName(VisionLog.FilePath)!));
    }

    void AllowPhoneConnections()
    {
        string program = Environment.ProcessPath ?? "";
        string text =
            "Windows asks for an administrator to add one inbound firewall rule:\n\n" +
            $"Program: {program}\nTCP ports {CameraHubOptionsDefaults.FirstPort}-{CameraHubOptionsDefaults.LastPort}, " +
            "from private addresses only (10.x, 172.16-31.x, 192.168.x).\n\n" +
            "Without it, phones cannot reach Rhino on Public networks such as eduroam.";
        if (MessageBox.Show(text, "Allow phone connections", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
            return;
        Task.Run(() =>
        {
            bool ok = FirewallCheck.RunElevated(
                FirewallCheck.AllowCommand(program, CameraHubOptionsDefaults.FirstPort, CameraHubOptionsDefaults.LastPort), out string message);
            VisionLog.Write("Allow phone connections: " + message);
            CameraService.CheckFirewall();
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                if (!ok) MessageBox.Show(message, "Allow phone connections", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                ExpireSolution(true);
            }));
        });
    }

    static void OpenPreview()
    {
        try { Process.Start(new ProcessStartInfo("http://127.0.0.1:8791/") { UseShellExecute = true }); }
        catch (Exception e) { VisionLog.Write("Open preview: " + e.Message); }
    }

    static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception e) { VisionLog.Write("Open folder: " + e.Message); }
    }

    public override bool Write(GH_IWriter writer)
    {
        writer.SetBoolean("LocalApi", _localApi);
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        if (reader.ItemExists("LocalApi")) _localApi = reader.GetBoolean("LocalApi");
        return base.Read(reader);
    }
}
