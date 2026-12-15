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
    protected override Bitmap Icon => VisionIcons.Get("Z", VisionIcons.Vision3D);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "An Image with a camera pose (from a camera component with a Session, or Load Image with a Pose).", GH_ParamAccess.item);
        p.AddPlaneParameter("Work Plane", "Work Plane", "Optional: a surface in view (the table, Z up), from Measure Work Plane: corrects the scale.", GH_ParamAccess.item);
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
