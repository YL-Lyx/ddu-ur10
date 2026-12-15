using System.Drawing;
using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Calibration;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;
using DDU.UR10.Vision.Perception;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Match Features: matched points between an Image and a reference Image (ALIKED + LightGlue).</summary>
public sealed class MatchFeaturesComponent : ModelComponent
{
    public MatchFeaturesComponent()
        : base("Match Features", "Match",
            "Feature matching (ALIKED + LightGlue) between two Images, e.g. today's picture and the taught reference: matched " +
            "pixel pairs and the shift and turn from the reference to the Image.",
            "Vision 2D")
    { }

    public override Guid ComponentGuid => new("d8aa1ad3-09c9-4824-a432-55424c6e85f4");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("M", VisionIcons.Vision2D);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "The Image now.", GH_ParamAccess.item);
        p.AddGenericParameter("Reference", "Reference", "The reference Image (Load Image, or an Image kept from before).", GH_ParamAccess.item);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddPointParameter("Points", "Points", "Matched pixels in the Image (x right, y down, on World XY).", GH_ParamAccess.list);
        p.AddPointParameter("Reference Points", "Reference Points", "The same points in the Reference, same order.", GH_ParamAccess.list);
        p.AddTransformParameter("Transform", "Transform", "Shift and turn (and scale) from the Reference's pixels to the Image's, fitted to the matches that agree.", GH_ParamAccess.item);
        p.AddGenericParameter("Preview", "Preview", "Both pictures side by side with the matches.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "Matches, shift, turn.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? a = null, b = null;
        if (!da.GetData(0, ref a) || !da.GetData(1, ref b)) return;
        var image = Geo.Image(a);
        var reference = Geo.Image(b);
        if (image is null || reference is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Image and Reference expect Images."); return; }
        string key = Models.KeyOf(image) + "|" + Models.KeyOf(reference);
        if (!Compute(da, key, [Models.Aliked, Models.LightGlue], cancel =>
        {
            var ex = ModelRuntime.Get(this, Models.Aliked, FeatureMatcher.ExtractorFile);
            var lg = ModelRuntime.Get(this, Models.LightGlue, FeatureMatcher.MatcherFile);
            var ri = RgbImage.Of(image);
            var rr = RgbImage.Of(reference);
            var fi = FeatureMatcher.Extract(ex, image.Frame, ri);
            var fr = FeatureMatcher.Extract(ex, reference.Frame, rr);
            var m = FeatureMatcher.Match(lg, fr, fi);
            var pr = m.Select(x => fr.Points[x.A]).ToList();
            var pi = m.Select(x => fi.Points[x.B]).ToList();
            double diag = Math.Sqrt(ri.Width * ri.Width + ri.Height * ri.Height);
            var sim = FeatureMatcher.Similarity(pr, pi, 0.01 * diag);
            var keep = Enumerable.Range(0, m.Count).Where(k => sim.Inliers[k]).ToList();
            var preview = Preview.DrawMatches(rr, ri, keep.Select(k => pr[k]).ToList(), keep.Select(k => pi[k]).ToList(), "reference | image");
            return (pi, pr, sim, keep.Count, preview, Where(ex));
        }, out var r) && r.pi is null) return;
        if (r.pi is null) return;
        da.SetDataList(0, r.pi.Select(q => new Point3d(q.X, q.Y, 0)));
        da.SetDataList(1, r.pr.Select(q => new Point3d(q.X, q.Y, 0)));
        var t = Transform.Identity;
        double c = Math.Cos(r.sim.Angle) * r.sim.Scale, s = Math.Sin(r.sim.Angle) * r.sim.Scale;
        t.M00 = c; t.M01 = -s; t.M03 = r.sim.Tx;
        t.M10 = s; t.M11 = c; t.M13 = r.sim.Ty;
        da.SetData(2, t);
        da.SetData(3, r.preview);
        Face(r.preview);
        da.SetData(4, string.Create(CultureInfo.InvariantCulture,
            $"{r.pi.Count} matches, {r.Item4} agree; shift {r.sim.Tx:0.0}, {r.sim.Ty:0.0} px, turn {r.sim.Angle * 180 / Math.PI:0.0} deg, scale {r.sim.Scale:0.000} ({r.Item6})"));
    }
}

/// <summary>Calibrate Camera: intrinsics and hand-eye from Images taken at Create Calibration Poses.</summary>
public sealed class CalibrateCameraComponent : ModelComponent
{
    int _runs;
    bool _lastRun;
    CameraInfo? _info;
    Pose? _handEye;
    string _summary = "";
    double[] _errors = [];

    public CalibrateCameraComponent()
        : base("Calibrate Camera", "Calibrate",
            "Camera calibration and hand-eye calibration from Images taken at the poses of Create Calibration Poses (each Image " +
            "needs its flange pose: Phone Camera with a Session). The same scene points are matched across the pictures " +
            "(ALIKED + LightGlue) and the focal length, distortion, principal point and camera pose on the flange are solved " +
            "together (bundle adjustment), as solve_views.py. Press Run; the result is kept in the file.",
            "Calibration")
    { }

    public override Guid ComponentGuid => new("899c1c37-be39-4863-b9f4-6638d900e733");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("Cal", VisionIcons.Calibration);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Images", "Images", "Images from different arm poses (Create Calibration Poses gives 15), all the same size, with flange poses.", GH_ParamAccess.list);
        p.AddGenericParameter("Camera Info", "Camera Info", "Optional: known intrinsics; then only Hand-Eye is solved.", GH_ParamAccess.item);
        p.AddBooleanParameter("Run", "Run", "Solve (a Button). The last result is kept until the next run.", GH_ParamAccess.item, false);
        p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Camera Info", "Camera Info", "The solved intrinsics (for Phone Camera's Camera Info).", GH_ParamAccess.item);
        p.AddPlaneParameter("Hand-Eye", "Hand-Eye", "The camera pose in the flange frame (for Phone Camera's Hand-Eye): origin = optical centre, Z = line of sight, X = image right.", GH_ParamAccess.item);
        p.AddNumberParameter("Error", "Error", "Median and 95 % reprojection error (px), and the uncertainty of the camera position on the flange (mm, largest axis).", GH_ParamAccess.list);
        p.AddTextParameter("Status", "Status", "Matches per picture, points, errors.", GH_ParamAccess.item);
    }

    public override bool Write(GH_IWriter writer)
    {
        if (_info is not null) writer.SetString("info", _info.ToText());
        if (_handEye is Pose h) writer.SetString("handEye", string.Join(" ", h.ToUrPose().Select(v => v.ToString("R", CultureInfo.InvariantCulture))));
        if (_errors.Length == 3) writer.SetString("errors", string.Join(" ", _errors.Select(v => v.ToString("R", CultureInfo.InvariantCulture))));
        writer.SetString("summary", _summary);
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        string text = "";
        if (reader.TryGetString("info", ref text)) _info = CameraInfo.FromText(text);
        if (reader.TryGetString("handEye", ref text))
        {
            var v = text.Split(' ').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            if (v.Length == 6) _handEye = Pose.FromUrPose(v);
        }
        if (reader.TryGetString("errors", ref text))
            _errors = text.Split(' ').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        reader.TryGetString("summary", ref _summary);
        return base.Read(reader);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        var raw = new List<object>();
        da.GetDataList(0, raw);
        var images = raw.Select(Geo.Image).Where(i => i is not null).Cast<CameraImage>().ToList();
        object? infoObj = null;
        da.GetData(1, ref infoObj);
        var known = Geo.Unwrap<CameraInfo>(infoObj);
        bool run = false;
        da.GetData(2, ref run);
        if (run && !_lastRun) _runs++;
        _lastRun = run;

        if (_runs > 0)
        {
            if (images.Count < 3) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Calibration needs at least three Images from different arm poses."); _runs = 0; }
            else if (images.Any(i => i.Flange is null)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Every Image needs its flange pose: take them with Phone Camera connected to a robot Session."); _runs = 0; }
            else if (images.Any(i => i.Width != images[0].Width || i.Height != images[0].Height)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "All Images must have the same size."); _runs = 0; }
        }
        if (_runs > 0)
        {
            string key = $"run {_runs}";
            if (Compute(da, key, [Models.Aliked, Models.LightGlue], cancel => Solve(images, known, cancel), out var result) && result is not null)
            {
                if (!ReferenceEquals(result.Info, _info))
                {
                    _info = result.Info;
                    _handEye = result.HandEye;
                    _summary = Summary(result);
                    _errors = [result.MedianPx, result.P95Px, Math.Max(result.PositionSdMm.X, Math.Max(result.PositionSdMm.Y, result.PositionSdMm.Z))];
                }
            }
        }
        if (_info is null || _handEye is not Pose he)
        {
            if (_runs == 0) Message = "Press Run";
            return;
        }
        double u = PoseConvert.UnitsPerMetre;
        da.SetData(0, new GH_CameraInfo(_info));
        da.SetData(1, PoseConvert.ToPlane(he, u));
        da.SetDataList(2, _errors);
        da.SetData(3, _summary);
    }

    static string Summary(CalibrationResult r) => string.Create(CultureInfo.InvariantCulture,
        $"f {r.Info.Fx:0.0} px, k1 {r.Info.K1:0.0000}, centre {r.Info.Cx:0.0}, {r.Info.Cy:0.0}; camera {r.HandEye.X * 1000:0.0}, {r.HandEye.Y * 1000:0.0}, {r.HandEye.Z * 1000:0.0} mm in the flange; " +
        $"± ({r.PositionSdMm.X:0.0}, {r.PositionSdMm.Y:0.0}, {r.PositionSdMm.Z:0.0}) mm; error median {r.MedianPx:0.00} px, 95 % {r.P95Px:0.00} px; {r.Points} points, {r.Observations} observations");

    CalibrationResult Solve(List<CameraImage> images, CameraInfo? known, CancellationToken cancel)
    {
        var ex = ModelRuntime.Get(this, Models.Aliked, FeatureMatcher.ExtractorFile);
        var lg = ModelRuntime.Get(this, Models.LightGlue, FeatureMatcher.MatcherFile);
        var log = new List<string>();
        var feats = images.Select(i => { cancel.ThrowIfCancellationRequested(); return FeatureMatcher.Extract(ex, i.Frame, RgbImage.Of(i)); }).ToList();
        var matches = new List<IReadOnlyList<(int I0, double X, double Y)>>();
        for (int j = 1; j < images.Count; j++)
        {
            cancel.ThrowIfCancellationRequested();
            var m = FeatureMatcher.Match(lg, feats[0], feats[j]);
            matches.Add(m.Select(x => (x.A, feats[j].Points[x.B].X, feats[j].Points[x.B].Y)).ToList());
        }
        double diag = Math.Sqrt(images[0].Width * (double)images[0].Width + images[0].Height * (double)images[0].Height);
        int minViews = Math.Max(3, (int)Math.Ceiling(0.6 * images.Count));
        var tracks = TrackBuilder.Build(feats[0].Points, matches, 0.023 * diag, minViews, log.Add);
        if (tracks.Count < 20) throw new InvalidOperationException($"Only {tracks.Count} scene points were seen in {minViews} or more pictures: the views overlap too little or the scene has too little texture.");
        var r = ViewSolver.Solve(tracks, images.Select(i => i.Flange!.Value).ToList(), images[0].Width, images[0].Height, known, null, log.Add);
        VisionLog.Write("Calibrate Camera: " + string.Join(" | ", log));
        return r;
    }

    public override void AddedToDocument(GH_Document document)
    {
        base.AddedToDocument(document);
        _runs = 0;
    }
}

/// <summary>Reconstruct Scene: a point cloud from several posed Images.</summary>
public sealed class ReconstructSceneComponent : ModelComponent
{
    public ReconstructSceneComponent()
        : base("Reconstruct Scene", "Scene",
            "3D reconstruction from several Images taken from different arm poses. With measured depth the depth is fused. " +
            "Without, matched features are triangulated with the arm's poses (exact), each Image's model depth (Depth Anything 3 " +
            "Base) is scaled to them, and the depths are fused. Needs texture and views that overlap.",
            "Vision 3D")
    { }

    public override Guid ComponentGuid => new("4b96a98f-f3ed-42bf-8e0a-eac682de16f3");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("3D", VisionIcons.Vision3D);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Images", "Images", "Two or more Images from different arm poses, each with its camera pose.", GH_ParamAccess.list);
        p.AddNumberParameter("Spacing", "Spacing", "Point spacing, mm.", GH_ParamAccess.item, 4);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Points", "Points", "PointCloud in Rhino world, coloured.", GH_ParamAccess.item);
        p.AddPointParameter("Anchors", "Anchors", "The triangulated feature points (exact, sparse) the model depth was scaled to.", GH_ParamAccess.list);
        p.AddTextParameter("Method", "Method", "measured, or multi-view + estimated.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "Points, scales, time.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        var raw = new List<object>();
        da.GetDataList(0, raw);
        var images = raw.Select(Geo.Image).Where(i => i is not null).Cast<CameraImage>().ToList();
        double spacingMm = 4;
        da.GetData(1, ref spacingMm);
        if (images.Count == 0) return;
        if (images.Any(i => i.Camera is null)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Every Image needs its camera pose (Phone Camera with Session and Hand-Eye, or Load Image with Pose)."); return; }
        double spacing = Math.Max(0.5, spacingMm) / 1000;
        double u = PoseConvert.UnitsPerMetre;
        bool measured = images.All(i => i.Depth is { Measured: true });
        if (measured)
        {
            var fused = SceneBuilder.Fuse(images.Select(i => (i, i.Depth!)).ToList(), spacing, 1);
            da.SetData(0, Cloud(fused, u));
            da.SetData(2, "measured");
            da.SetData(3, $"{fused.Count} points from {images.Count} depth Images");
            Message = "measured";
            return;
        }
        if (images.Count < 2) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Without measured depth Reconstruct Scene needs two or more Images from different arm poses."); return; }
        string key = string.Join(";", images.Select(Models.KeyOf)) + "|" + spacingMm.ToString(CultureInfo.InvariantCulture);
        if (!Compute(da, key, [Models.Aliked, Models.LightGlue, Models.DepthBase], cancel =>
        {
            var ex = ModelRuntime.Get(this, Models.Aliked, FeatureMatcher.ExtractorFile);
            var lg = ModelRuntime.Get(this, Models.LightGlue, FeatureMatcher.MatcherFile);
            var depthModel = ModelRuntime.Get(this, Models.DepthBase, "model_fp16.onnx");
            var rgbs = images.Select(RgbImage.Of).ToList();
            var feats = images.Select((im, k) => FeatureMatcher.Extract(ex, im.Frame, rgbs[k])).ToList();
            var anchors = new List<SceneBuilder.Triangulated>();
            for (int a = 0; a < images.Count; a++)
                for (int b = a + 1; b < images.Count; b++)
                {
                    if (images.Count > 8 && b - a > 2) continue;
                    cancel.ThrowIfCancellationRequested();
                    var m = FeatureMatcher.Match(lg, feats[a], feats[b]);
                    anchors.AddRange(SceneBuilder.Triangulate(images[a], a, images[b], b, m.Select(x => (feats[a].Points[x.A], feats[b].Points[x.B]))));
                }
            var views = new List<(CameraImage, DepthImage)>();
            var notes = new List<string>();
            for (int k = 0; k < images.Count; k++)
            {
                cancel.ThrowIfCancellationRequested();
                var rel = DepthEstimator.Estimate(depthModel, rgbs[k], images[k].InfoOrGuess, metric: false, cancel);
                var (scale, n, spread) = SceneBuilder.ScaleOf(images[k], k, rel, anchors);
                if (double.IsNaN(scale)) { notes.Add($"Image {k + 1}: only {n} anchors, left out"); continue; }
                notes.Add(string.Create(CultureInfo.InvariantCulture, $"Image {k + 1}: {n} anchors, spread {spread * 100:0}%"));
                views.Add((images[k], rel.Scaled(scale, "Depth Anything 3 Base, scaled to triangulated features")));
            }
            var fused = SceneBuilder.Fuse(views, spacing, Math.Min(2, views.Count), cancel: cancel);
            return (fused, anchors, notes);
        }, out var r) && r.fused is null) return;
        if (r.fused is null) return;
        da.SetData(0, Cloud(r.fused, u));
        da.SetDataList(1, r.anchors.Select(t => Geo.ToPoint(t.P, u)));
        da.SetData(2, "multi-view + estimated");
        da.SetData(3, $"{r.fused.Count} points, {r.anchors.Count} anchors; " + string.Join("; ", r.notes));
        if (r.fused.Count == 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No points: the Images may not overlap or the scene has too little texture.");
    }

    static PointCloud Cloud(List<ScenePoint> points, double u)
    {
        var pc = new PointCloud();
        foreach (var p in points) pc.Add(Geo.ToPoint(p.P, u), Color.FromArgb(p.R, p.G, p.B));
        return pc;
    }
}
