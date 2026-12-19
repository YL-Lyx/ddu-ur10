using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Os;
using DDU.UR10.GH.Bridge;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Calibration;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Create Calibration Poses: the viewing poses around the calibration board, as Robots targets. Never moves the arm.</summary>
public sealed class CreateCalibrationPosesComponent : GH_Component
{
    public CreateCalibrationPosesComponent()
        : base("Create Calibration Poses", "Poses",
            "The viewing poses for Calibrate Camera around a look pose (TCP over the board, the board in the middle of the picture): " +
            "each view turns about the line of sight, tilts with the TCP in place and shifts to look back at the board from every " +
            "side; some views are higher. Never lower than the look pose. This component never moves the arm: run the Targets with " +
            "Robots, waiting 3 s at each, with Capture Views taking the pictures.",
            DDU_UR10Info.Tab, "Calibration")
    { }

    public override Guid ComponentGuid => new("c19b989b-361a-4931-b38a-be534176ed95");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.CalibrationPoses;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddPlaneParameter("Look Pose", "Look Pose", "TCP plane with the board in the middle of the picture.", GH_ParamAccess.item);
        p.AddIntegerParameter("Count", "Count", "Number of views, the look pose first (20 to 40).", GH_ParamAccess.item, 40);
        p.AddNumberParameter("Tilt", "Tilt", "Largest tilt of the line of sight, degrees; turns about it go to 1.5 times this.", GH_ParamAccess.item, 20);
        p.AddNumberParameter("Shift", "Shift", "Largest sideways shift, document units.", GH_ParamAccess.item, 60);
        p.AddNumberParameter("Rise", "Rise", "Largest height above the look pose, document units.", GH_ParamAccess.item, 80);
        p.AddGenericParameter("Tool", "Tool", "The Robots Tool whose TCP the Look Pose is (the gripper).", GH_ParamAccess.item);
        p[5].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p) =>
        p.AddGenericParameter("Targets", "Targets", "Robots Cartesian targets, linear, in order around the board.", GH_ParamAccess.list);

    protected override void SolveInstance(IGH_DataAccess da)
    {
        Plane look = Plane.Unset;
        if (!da.GetData(0, ref look) || !look.IsValid) return;
        int count = 40;
        double tilt = 20, shift = 60, rise = 80;
        da.GetData(1, ref count); da.GetData(2, ref tilt); da.GetData(3, ref shift); da.GetData(4, ref rise);
        object? tool = null;
        da.GetData(5, ref tool);
        if (rise < 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Rise must not be negative: the views never go lower than the look pose."); return; }
        if (count < 2) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Count must be 2 or more (20 to 40 for a good calibration)."); return; }
        if (RobotsBridge.Current is not { } bridge) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Robots 2.x is needed for the Targets. " + RobotsBridge.Status); return; }
        double u = PoseConvert.UnitsPerMetre;
        var poses = CalibrationPoses.Create(PoseConvert.ToPose(look, u), count, tilt * Math.PI / 180, shift / u, rise / u);
        object? t = tool is IGH_Goo g ? g : tool;
        da.SetDataList(0, poses.Select(pose => bridge.MakeCartesianTarget(PoseConvert.ToPlane(pose, u), t, null, null, true)));
        Message = $"{poses.Count} views";
    }
}

/// <summary>Calibrate Camera: intrinsics and hand-eye from pictures of the ChArUco board, taken from robot poses.</summary>
public sealed class CalibrateCameraComponent : ModelComponent
{
    int _runs;
    bool _lastRun;
    CameraCalibration? _cal;
    string _status = "";
    object? _shown;

    public CalibrateCameraComponent()
        : base("Calibrate Camera", "Calibrate",
            "Camera and hand-eye calibration with the ChArUco board (menu: Save the board as PDF) fixed on the table. Give the " +
            "Images from Capture Views, taken at Create Calibration Poses' targets; press Run. OpenCV finds the corners, the " +
            "intrinsics (calibrateCamera) and the hand-eye (calibrateHandEye, Park); then intrinsics, hand-eye and board are fitted " +
            "together through the robot's flange poses. A quarter of the views is held out and predicted from the rest to check " +
            "it. The result is kept in the file; connect it to Phone Camera's Calibration.",
            "Calibration")
    { }

    public override Guid ComponentGuid => new("899c1c37-be39-4863-b9f4-6638d900e733");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.CalibrateCamera;
    protected override bool UsesModels => false;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Images", "Images", "Pictures of the board from Capture Views (20 to 40, each with its robot pose).", GH_ParamAccess.list);
        p.AddNumberParameter("Square", "Square", "Side of one printed square, measured, document units (35 mm as printed at 100 %).", GH_ParamAccess.item, 35);
        p.AddBooleanParameter("Run", "Run", "Calibrate (a Button). The last result is kept until the next run.", GH_ParamAccess.item, false);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Calibration", "Calibration", "Intrinsics and hand-eye, for Phone Camera, Load Image and Create Camera Tool.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "Views used, intrinsics, hand-eye and the errors on the held-out views.", GH_ParamAccess.item);
    }

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        Menu_AppendItem(menu, "Save the board as PDF...", (_, _) => SavePdf("DDU UR10 calibration board.pdf", CharucoTarget.Pdf), OpenCvHost.Available);
    }

    internal static void SavePdf(string name, Func<byte[]> make)
    {
        using var dialog = new SaveFileDialog { FileName = name, Filter = "PDF (*.pdf)|*.pdf", Title = "Save " + name };
        if (dialog.ShowDialog() != DialogResult.OK) return;
        try { File.WriteAllBytes(dialog.FileName, make()); }
        catch (Exception e) { MessageBox.Show(e.Message, "Save PDF", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    public override bool Write(GH_IWriter writer)
    {
        if (_cal is not null) writer.SetString("calibration", _cal.ToText());
        writer.SetString("status", _status);
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        string text = "";
        if (reader.TryGetString("calibration", ref text)) _cal = CameraCalibration.FromText(text);
        reader.TryGetString("status", ref _status);
        return base.Read(reader);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        var raw = new List<object>();
        da.GetDataList(0, raw);
        var images = raw.Select(Geo.Image).Where(i => i is not null).Cast<CameraImage>().ToList();
        double square = 35;
        da.GetData(1, ref square);
        bool run = false;
        da.GetData(2, ref run);
        if (run && !_lastRun) _runs++;
        _lastRun = run;
        double u = PoseConvert.UnitsPerMetre;

        if (_runs > 0)
        {
            if (!OpenCvHost.Available) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, OpenCvHost.Status); _runs = 0; }
            else if (images.Count < BoardCalibrator.MinViews) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Give at least {BoardCalibrator.MinViews} Images of the board (20 to 40 for a good calibration)."); _runs = 0; }
            else if (square <= 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Square must be the measured side of one square."); _runs = 0; }
        }
        bool ready = false;
        if (_runs > 0)
        {
            ready = Compute(da, $"run {_runs}", [], cancel =>
            {
                var r = BoardCalibrator.Solve(images, square / u, cancel);
                return (r, Draw(r));
            }, out var result);
            if (ready && result.r is { } done)
            {
                foreach (var w in done.Warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, w);
                if (!ReferenceEquals(done, _shown))
                {
                    _shown = done;
                    _status = done.Status;
                    if (done.Calibration is not null) _cal = done.Calibration;
                }
                if (done.Calibration is null) AddRuntimeMessage(GH_RuntimeMessageLevel.Error, done.Status + (_cal is null ? "" : " The previous calibration is kept."));
                Face(result.Item2);
            }
        }
        if (_cal is not null) da.SetData(0, new GH_CameraCalibration(_cal));
        da.SetData(1, _status);
        if (_runs == 0 || ready) Message = _cal is not null ? Short(_cal) : _runs == 0 ? "Press Run" : "Failed";
    }

    static string Short(CameraCalibration c) => double.IsFinite(c.HeldOutM)
        ? string.Create(CultureInfo.InvariantCulture, $"{c.HeldOutM * 1000:0.0} mm, {c.HeldOutPx:0.00} px")
        : string.Create(CultureInfo.InvariantCulture, $"{c.MedianPx:0.00} px");

    /// <summary>The view that fits worst: corners found (green circles) and where the calibration puts them (red crosses).</summary>
    static Bitmap? Draw(BoardCalibrationResult r)
    {
        var used = r.Views.Where(v => v.Predicted is not null && !v.Rejected).ToList();
        var view = used.OrderByDescending(v => v.ErrorPx).FirstOrDefault() ?? r.Views.FirstOrDefault();
        if (view is null) return null;
        var bmp = RgbImage.Of(view.Image).ToBitmap();
        double sx = (r.Calibration?.Info.Width ?? bmp.Width) / (double)bmp.Width, sy = (r.Calibration?.Info.Height ?? bmp.Height) / (double)bmp.Height;
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = Math.Max(4, bmp.Width / 120f);
        using var green = new Pen(Color.Lime, Math.Max(1.5f, s / 3));
        using var red = new Pen(Color.Red, Math.Max(1.5f, s / 3));
        for (int i = 0; i < view.Ids.Length; i++)
        {
            float x = (float)((view.Pixels[2 * i] + 0.5) / sx - 0.5), y = (float)((view.Pixels[2 * i + 1] + 0.5) / sy - 0.5);
            g.DrawEllipse(green, x - s, y - s, 2 * s, 2 * s);
            if (view.Predicted is { } p)
            {
                float px = (float)((p[2 * i] + 0.5) / sx - 0.5), py = (float)((p[2 * i + 1] + 0.5) / sy - 0.5);
                g.DrawLine(red, px - s, py, px + s, py);
                g.DrawLine(red, px, py - s, px, py + s);
            }
        }
        string text = string.Create(CultureInfo.InvariantCulture, $"worst view {view.ErrorPx:0.00} px, {used.Count} views");
        using var font = new Font(OsShell.UiFont, Math.Max(10, bmp.Width / 30f), FontStyle.Bold, GraphicsUnit.Pixel);
        g.FillRectangle(Brushes.Black, 0, 0, bmp.Width, font.Height + 8);
        g.DrawString(text, font, Brushes.White, 6, 4);
        return bmp;
    }
}

/// <summary>Measure Work Surface: AprilTags on the table, located from posed pictures; the table's plane and heights.</summary>
public sealed class MeasureWorkSurfaceComponent : ModelComponent
{
    WorkSurface? _kept;

    public MeasureWorkSurfaceComponent()
        : base("Measure Work Surface", "Surface",
            "The table as the camera sees it: AprilTags (36h11; menu: Save tags as PDF) spread flat over the work area. From the " +
            "first picture (an overview) it makes Targets straight above each tag at Look Height; run them with Robots, waiting 3 s " +
            "at each, with Capture Views taking the pictures. Each tag is located from every picture that sees it. Surface connects " +
            "to Plane inputs (the best-fit plane) and gives the height anywhere (a mesh through the tags). Never moves the arm.",
            "Calibration")
    { }

    public override Guid ComponentGuid => new("3b7e2a91-5c4d-4f0e-8d16-9a2c7e5b3f08");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.MeasureWorkSurface;
    protected override bool UsesModels => false;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Images", "Images", "Posed, calibrated pictures of the tags from Capture Views: an overview first, then the views above each tag.", GH_ParamAccess.list);
        p.AddNumberParameter("Tag Size", "Tag Size", "Side of a tag's black square, measured, document units (40 mm as printed at 100 %).", GH_ParamAccess.item, 40);
        p.AddNumberParameter("Look Height", "Look Height", "Camera height above each tag for its Target, document units.", GH_ParamAccess.item, 300);
        p.AddGenericParameter("Tool", "Tool", "The Robots Tool the Targets are for (the gripper).", GH_ParamAccess.item);
        p[3].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Targets", "Targets", "Robots targets: the camera straight above each tag of the first picture, nearest first.", GH_ParamAccess.list);
        p.AddGenericParameter("Surface", "Surface", "The measured table: connects to Plane inputs (best-fit plane, Z up) and to Mesh inputs; " +
            "Locate Objects and Check Calibration use its heights.", GH_ParamAccess.item);
    }

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        Menu_AppendItem(menu, "Save tags as PDF...", (_, _) => CalibrateCameraComponent.SavePdf("DDU UR10 work surface tags.pdf", () => CharucoTarget.TagsPdf()), OpenCvHost.Available);
    }

    public override bool Write(GH_IWriter writer)
    {
        if (_kept is not null) writer.SetString("surface", _kept.ToText());
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        string text = "";
        if (reader.TryGetString("surface", ref text)) _kept = WorkSurface.FromText(text);
        return base.Read(reader);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        var raw = new List<object>();
        da.GetDataList(0, raw);
        var images = raw.Select(Geo.Image).Where(i => i is not null).Cast<CameraImage>().ToList();
        double size = 40, height = 300;
        da.GetData(1, ref size);
        da.GetData(2, ref height);
        object? tool = null;
        da.GetData(3, ref tool);
        double u = PoseConvert.UnitsPerMetre;
        if (images.Count == 0)
        {
            if (_kept is not null) { da.SetData(1, new GH_WorkSurface(_kept)); Message = Short(_kept); }
            else Message = "Give Images";
            return;
        }
        if (!OpenCvHost.Available) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, OpenCvHost.Status); return; }
        if (size <= 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Tag Size must be the measured side of a tag's black square."); return; }
        string key = string.Join(";", images.Select(Models.KeyOf)) + "|" + size.ToString("R", CultureInfo.InvariantCulture);
        if (!Compute(da, key, [], cancel =>
            {
                var r = SurfaceMapper.Measure(images, size / u, cancel);
                return (r, Draw(images, r));
            }, out var result) || result.r is not { } done)
        {
            if (_kept is not null) da.SetData(1, new GH_WorkSurface(_kept));
            return;
        }
        foreach (var w in done.Warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, w);
        Face(result.Item2);

        // Targets from the first picture that sees tags: they stay put while more pictures come in.
        int first = Enumerable.Range(0, images.Count).FirstOrDefault(k => images[k].Camera is not null && images[k].Flange is not null && done.Sightings[k].Count > 0, -1);
        if (first < 0)
        {
            if (done.Sightings.Any(t => t.Count > 0))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No picture with tags has a robot pose and a calibration: no Targets.");
        }
        else if (RobotsBridge.Current is not { } bridge) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Robots 2.x is needed for the Targets. " + RobotsBridge.Status);
        else
        {
            try { da.SetDataList(0, Targets(images[first], done.Sightings[first], size / u, height / u, tool, bridge, u)); }
            catch (ArgumentException e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, e.Message); }
        }
        if (done.Surface is { } s)
        {
            _kept = s;
            da.SetData(1, new GH_WorkSurface(s));
            Message = Short(s);
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, done.Status);
        }
        else AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, done.Status);
    }

    static string Short(WorkSurface s) => string.Create(CultureInfo.InvariantCulture, $"{s.Tags.Count} tags, {s.Rms * 1000:0.00} mm");

    static List<IGH_Goo> Targets(CameraImage image, IReadOnlyList<TagSighting> tags, double size, double height, object? tool, RobotsBridge bridge, double u)
    {
        var cam = image.Camera!.Value;
        var handEye = image.Flange!.Value.Inverse() * cam;
        object? t = tool is IGH_Goo g ? g : tool;
        var tcpInFlange = t is null ? Pose.Identity : PoseConvert.ToPose(bridge.ToolInfo(t).Tcp, u);
        var left = tags.Select(s => SurfaceMapper.FromOneView(image, s, size)).Where(p => p is not null).Select(p => p!.Value).ToList();
        // Nearest first, from where the camera looks now.
        var order = new List<Pose>();
        var at = cam.Origin();
        while (left.Count > 0)
        {
            var next = left.OrderBy(p => (p.Origin() - at).Length).First();
            left.Remove(next);
            order.Add(next);
            at = next.Origin();
        }
        var targets = new List<IGH_Goo>();
        foreach (var tag in order)
        {
            var up = tag.AxisZ();
            if (up.Z < 0) up = -up;
            var x = cam.AxisX() - up * cam.AxisX().Dot(up);
            var view = PoseMath.FromAxes(tag.Origin() + up * height, x, (-up).Cross(x));
            var tcp = view * handEye.Inverse() * tcpInFlange;
            targets.Add(bridge.MakeCartesianTarget(PoseConvert.ToPlane(tcp, u), t, null, null, true));
        }
        return targets;
    }

    /// <summary>The first picture with tags, outlined: green when seen in two or more pictures, orange in one.</summary>
    static Bitmap? Draw(IReadOnlyList<CameraImage> images, SurfaceResult r)
    {
        int k = Enumerable.Range(0, images.Count).FirstOrDefault(i => r.Sightings[i].Count > 0, 0);
        var bmp = RgbImage.Of(images[k]).ToBitmap();
        double sx = bmp.Width / (double)images[k].Width, sy = bmp.Height / (double)images[k].Height;
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = Math.Max(2, bmp.Width / 300f);
        using var font = new Font(OsShell.UiFont, Math.Max(10, bmp.Width / 40f), FontStyle.Bold, GraphicsUnit.Pixel);
        var views = r.Surface?.Tags.ToDictionary(t => t.Id, t => t.Views) ?? [];
        foreach (var t in r.Sightings[k])
        {
            var c = views.TryGetValue(t.Id, out int n) && n > 1 ? Color.Lime : Color.Orange;
            using var pen = new Pen(c, w);
            var pts = Enumerable.Range(0, 4).Select(i => new PointF((float)(t.Corners[2 * i] * sx), (float)(t.Corners[2 * i + 1] * sy))).ToArray();
            g.DrawPolygon(pen, pts);
            using var brush = new SolidBrush(c);
            g.DrawString(t.Id.ToString(CultureInfo.InvariantCulture), font, brush, pts[0].X, pts[0].Y - font.Height);
        }
        return bmp;
    }
}

/// <summary>Check Calibration: the measured surface against gaps measured with gauge blocks under the TCP.</summary>
public sealed class CheckCalibrationComponent : GH_Component
{
    public CheckCalibrationComponent()
        : base("Check Calibration", "Check",
            "Checks the whole chain (intrinsics, hand-eye, surface) against measurements: move the TCP over the table at a few " +
            "places, measure the gap between the TCP tip and the table with gauge blocks or feeler gauges, and give the TCP Points " +
            "and the Measured gaps. Errors = the gap the Surface predicts minus the measured gap. Keep these points out of the " +
            "calibration: they are the held-out check.",
            DDU_UR10Info.Tab, "Calibration")
    { }

    public override Guid ComponentGuid => new("adb17ce3-0b68-46ea-a7a5-0cd666385b2d");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.CheckCalibration;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Surface", "Surface", "The Surface from Measure Work Surface.", GH_ParamAccess.item);
        p.AddPointParameter("Points", "Points", "TCP tip positions where the gaps were measured (from the robot).", GH_ParamAccess.list);
        p.AddNumberParameter("Measured", "Measured", "The measured gap under each point, document units, same order.", GH_ParamAccess.list);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p) =>
        p.AddNumberParameter("Errors", "Errors", "Predicted minus measured gap per point, document units (positive: the camera puts the table too low).", GH_ParamAccess.list);

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var surface = Geo.Surface(o);
        if (surface is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Surface expects the Surface from Measure Work Surface."); return; }
        var points = new List<Point3d>();
        var measured = new List<double>();
        da.GetDataList(1, points);
        da.GetDataList(2, measured);
        if (points.Count == 0) return;
        if (points.Count != measured.Count) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"{points.Count} Points but {measured.Count} Measured gaps: give one gap per point."); return; }
        double u = PoseConvert.UnitsPerMetre;
        var errors = points.Select((pt, i) => pt.Z - surface.HeightAt(pt.X / u, pt.Y / u) * u - measured[i]).ToList();
        da.SetDataList(0, errors);
        double rmse = Math.Sqrt(errors.Average(e => e * e)), max = errors.Max(Math.Abs);
        Message = string.Create(CultureInfo.InvariantCulture, $"RMSE {rmse:0.00}, max {max:0.00}");
    }
}
