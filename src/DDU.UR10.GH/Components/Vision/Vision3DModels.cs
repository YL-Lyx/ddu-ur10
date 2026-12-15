using System.Drawing;
using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;
using DDU.UR10.Vision.Inference;
using DDU.UR10.Vision.Perception;
using Grasshopper.Kernel;
using Rhino.Geometry;
using DDU.UR10.Vision.Calibration;
using GH_IO.Serialization;
using Grasshopper.Kernel.Types;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Estimate Depth: model depth for one Image (Depth Anything 3 Metric-Large), scale corrected with the Work Plane.</summary>
public sealed class EstimateDepthComponent : ModelComponent
{
    public EstimateDepthComponent()
        : base("Estimate Depth", "Depth",
            "Depth estimation for one Image (Depth Anything 3 Metric-Large). Its scale is off by tens of percent at the arm's " +
            "close range: connect the Work Plane, which must be in view, to correct it. An Image that already has measured " +
            "depth passes through unchanged. One pass over the whole picture by default (fast enough for a live camera); " +
            "\"Sharper depth (tiles)\" in the menu runs three overlapping passes for more detail, about three times slower.",
            "Vision 3D")
    { }

    public override Guid ComponentGuid => new("b6578b95-8bf5-41c5-9d48-bf28256a0f02");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.EstimateDepth;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "An Image with a camera pose (from a camera component with a Session, or Load Image with a Pose).", GH_ParamAccess.item);
        p.AddPlaneParameter("Work Plane", "Work Plane", "Optional: a surface in view (the table, Z up), the Surface from Measure Work Surface: corrects the scale.", GH_ParamAccess.item);
        p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "The Image with depth added (marked estimated).", GH_ParamAccess.item);
        p.AddGenericParameter("Points", "Points", "PointCloud in Rhino world, coloured from the picture.", GH_ParamAccess.item);
        p.AddGenericParameter("Preview", "Preview", "The depth as colours (near blue, far red).", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "Method, scale correction, time.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var image = Geo.Image(o);
        if (image is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Image expects an Image."); return; }
        Plane wp = Plane.Unset;
        bool hasPlane = da.GetData(1, ref wp) && wp.IsValid;
        double u = PoseConvert.UnitsPerMetre;
        if (image.Depth is { Measured: true } measured)
        {
            da.SetData(0, new GH_CameraImage(image));
            da.SetData(1, DeconstructImageComponent.DepthCloud(image, measured, u, 200_000));
            var shown = Preview.DrawDepth(measured);
            da.SetData(2, shown);
            Face(shown);
            da.SetData(3, "measured depth passed through: " + measured.Source);
            Message = "measured";
            return;
        }
        Pose? plane = hasPlane ? PoseConvert.ToPose(wp, u) : null;
        bool tiled = Tiled;
        string key = $"{Models.KeyOf(image)}|{(plane is Pose pp ? pp.ToString() : "")}|{tiled}";
        if (!Compute(da, key, [Models.DepthMetric], cancel =>
        {
            var s = ModelRuntime.Get(this, Models.DepthMetric, "model_fp16.onnx");
            var rgb = RgbImage.Of(image);
            var info = image.InfoOrGuess;
            var depth = DepthEstimator.Estimate(s, rgb, info, metric: true, cancel, tiled);
            string note;
            if (plane is Pose pl && image.Camera is not null)
            {
                var (fixedDepth, scale, n) = DepthEstimator.CorrectScale(depth, image, pl);
                if (double.IsNaN(scale)) note = "the Work Plane is not in view: scale not corrected";
                else { depth = fixedDepth; note = string.Create(CultureInfo.InvariantCulture, $"scale x{scale:0.000} from the Work Plane"); }
            }
            else note = plane is null ? "no Work Plane: scale not corrected (often 10 to 100 % off up close)" : "the Image has no camera pose";
            var withDepth = image with { Depth = depth };
            var cloud = DeconstructImageComponent.DepthCloud(withDepth, depth, u, 200_000);
            return (withDepth, note, Preview.DrawDepth(depth), Where(s), cloud);
        }, out var r) && r.withDepth is null) return;
        if (r.withDepth is null) return;
        if (r.note.StartsWith("no ", StringComparison.Ordinal) || r.note.Contains("not", StringComparison.Ordinal))
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, r.note);
        if (r.withDepth.Camera is null)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The Image has no camera pose: Points cannot be placed in Rhino world.");
        da.SetData(0, new GH_CameraImage(r.withDepth));
        da.SetData(1, r.cloud);
        da.SetData(2, r.Item3);
        Face(r.Item3);
        da.SetData(3, $"estimated ({r.Item4}); {r.note}");
    }

    /// <summary>Three overlapping passes instead of one: more detail, about three times the time.</summary>
    internal bool Tiled { get; set; }

    protected override void AppendAdditionalComponentMenuItems(System.Windows.Forms.ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        Menu_AppendItem(menu, "Sharper depth (tiles, about 3x slower)", (_, _) => { Tiled = !Tiled; ExpireSolution(true); }, true, Tiled);
    }

    public override bool Write(GH_IO.Serialization.GH_IWriter writer)
    {
        writer.SetBoolean("Tiled", Tiled);
        return base.Write(writer);
    }

    public override bool Read(GH_IO.Serialization.GH_IReader reader)
    {
        if (reader.ItemExists("Tiled")) Tiled = reader.GetBoolean("Tiled");
        return base.Read(reader);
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
    protected override Bitmap Icon => VisionIcons.ReconstructScene;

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
