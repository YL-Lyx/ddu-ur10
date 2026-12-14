using System.Drawing;
using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.GH.Bridge;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Create Camera Tool: the calibrated camera as a Robots Tool, TCP at the optical centre, Z = line of sight.</summary>
public sealed class CreateCameraToolComponent : GH_Component
{
    public CreateCameraToolComponent()
        : base("Create Camera Tool", "CamTool",
            "The calibrated camera as a Robots Tool: TCP at the optical centre, Z = line of sight, X = image right. " +
            "Program viewing poses as Robots targets with it. Frustum shows the field of view.",
            DDU_UR10Info.Tab, "Camera")
    { }

    public override Guid ComponentGuid => new("ae2d385f-f8a9-401e-9d68-530ef5ffc017");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => VisionIcons.Get("T", VisionIcons.Camera);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddPlaneParameter("Hand-Eye", "Hand-Eye", "Camera pose in the flange frame (from Calibrate Camera).", GH_ParamAccess.item);
        p.AddGenericParameter("Camera Info", "Camera Info", "Optional: intrinsics, to draw the field of view.", GH_ParamAccess.item);
        p.AddGenericParameter("Tool", "Tool", "Optional: the gripper's Robots Tool; its mesh and weight are kept.", GH_ParamAccess.item);
        p.AddNumberParameter("Range", "Range", "Length of the drawn field of view, document units.", GH_ParamAccess.item, 300);
        p[1].Optional = p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Tool", "Tool", "A Robots Tool with its TCP at the camera's optical centre (needs Robots 2.x).", GH_ParamAccess.item);
        p.AddLineParameter("Frustum", "Frustum", "The camera's field of view, in the flange frame (preview).", GH_ParamAccess.list);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        Plane handEye = Plane.Unset;
        if (!da.GetData(0, ref handEye) || !handEye.IsValid) return;
        object? infoObj = null;
        da.GetData(1, ref infoObj);
        object? tool = null;
        da.GetData(2, ref tool);
        double range = 300;
        da.GetData(3, ref range);
        var info = Geo.Unwrap<CameraInfo>(infoObj);

        if (RobotsBridge.Current is { } bridge)
        {
            Mesh? mesh = null;
            double mass = 0;
            Point3d? centroid = null;
            if (tool is IGH_Goo goo && goo.ScriptVariable() is { } robotsTool)
            {
                var t = robotsTool.GetType();
                mesh = t.GetProperty("Mesh")?.GetValue(robotsTool) as Mesh;
                if (t.GetProperty("Weight")?.GetValue(robotsTool) is double w) mass = w;
                if (t.GetProperty("Centroid")?.GetValue(robotsTool) is Point3d c) centroid = c;
            }
            da.SetData(0, bridge.MakeTool("Camera", handEye, mesh, mass, centroid));
        }
        else AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Robots 2.x is not installed: no Tool output. " + RobotsBridge.Status);

        if (info is not null)
        {
            var corners = new[] { (0.0, 0.0), (info.Width - 1.0, 0.0), (info.Width - 1.0, info.Height - 1.0), (0.0, info.Height - 1.0) }
                .Select(c => info.Ray(c.Item1, c.Item2)).Select(r => r * (range / r.Z))
                .Select(r => handEye.PointAt(r.X, r.Y, r.Z)).ToArray();
            var lines = new List<Line>();
            for (int i = 0; i < 4; i++)
            {
                lines.Add(new Line(handEye.Origin, corners[i]));
                lines.Add(new Line(corners[i], corners[(i + 1) % 4]));
            }
            da.SetDataList(1, lines);
        }
    }
}

/// <summary>Deconstruct Image: everything an Image carries, as Rhino and GH types.</summary>
public sealed class DeconstructImageComponent : GH_Component
{
    public DeconstructImageComponent()
        : base("Deconstruct Image", "DeImage",
            "The parts of an Image: colour Bitmap, depth (when the Image has some), Camera Info, time, joints, camera pose and stillness.",
            DDU_UR10Info.Tab, "Camera")
    { }

    public override Guid ComponentGuid => new("dcca3e43-3343-45fa-9eab-0d4155d19a94");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => VisionIcons.Get("De", VisionIcons.Camera);

    protected override void RegisterInputParams(GH_InputParamManager p) =>
        p.AddGenericParameter("Image", "Image", "An Image from a camera component.", GH_ParamAccess.item);

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Bitmap", "Bitmap", "The colour picture as a System.Drawing.Bitmap.", GH_ParamAccess.item);
        p.AddGenericParameter("Depth", "Depth", "The depth as a colour-coded Bitmap (near = warm). Empty without depth.", GH_ParamAccess.item);
        p.AddGenericParameter("Points", "Points", "The depth as a PointCloud in Rhino world, with the picture's colours. Empty without depth.", GH_ParamAccess.item);
        p.AddGenericParameter("Camera Info", "Camera Info", "Intrinsics carried by the Image (empty when not known).", GH_ParamAccess.item);
        p.AddTextParameter("Time", "Time", "Capture time (local).", GH_ParamAccess.item);
        p.AddNumberParameter("Joints", "Joints", "Joint angles at the capture time, radians.", GH_ParamAccess.list);
        p.AddPlaneParameter("Pose", "Pose", "Camera pose at the capture time (Z = line of sight, X = image right).", GH_ParamAccess.item);
        p.AddBooleanParameter("Still", "Still", "True when the arm stood still when the picture was taken.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var image = Geo.Image(o);
        if (image is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Image expects an Image from a camera component."); return; }
        double units = PoseConvert.UnitsPerMetre;
        da.SetData(0, RgbImage.Of(image).ToBitmap());
        if (image.Depth is { } depth)
        {
            da.SetData(1, Preview.DrawDepth(depth));
            da.SetData(2, DepthCloud(image, depth, units, 160_000));
            Message = depth.Measured ? "measured" : "estimated";
        }
        if (image.Info is { } info) da.SetData(3, new GH_CameraInfo(info));
        da.SetData(4, Core.Time.MonoClock.ToUtc(image.Frame.Captured).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        if (image.Joints is { } q) da.SetDataList(5, q);
        if (image.Camera is Pose cam) da.SetData(6, PoseConvert.ToPlane(cam, units));
        if (image.Still is bool still) da.SetData(7, still);
    }

    /// <summary>The depth as a coloured point cloud in Rhino world (at most about <paramref name="maxPoints"/> points).</summary>
    internal static PointCloud? DepthCloud(CameraImage image, DepthImage depth, double units, int maxPoints)
    {
        if (image.Camera is not Pose) return null;
        var rgb = RgbImage.Of(image);
        int step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(depth.Width * depth.Height / (double)maxPoints)));
        var cloud = new PointCloud();
        for (int y = 0; y < depth.Height; y += step)
            for (int x = 0; x < depth.Width; x += step)
            {
                double u = (x + 0.5) * image.Width / depth.Width - 0.5, v = (y + 0.5) * image.Height / depth.Height - 0.5;
                if (depth.PointAt(image, u, v) is not V3 p) continue;
                int iu = Math.Clamp((int)Math.Round(u), 0, rgb.Width - 1), iv = Math.Clamp((int)Math.Round(v), 0, rgb.Height - 1);
                int k = (iv * rgb.Width + iu) * 3;
                cloud.Add(Geo.ToPoint(p, units), Color.FromArgb(rgb.Rgb[k], rgb.Rgb[k + 1], rgb.Rgb[k + 2]));
            }
        return cloud;
    }
}

/// <summary>Load Image: a picture file as an Image, with an optional camera pose and intrinsics, for work without a
/// live camera (saved pictures, tests).</summary>
public sealed class LoadImageComponent : GH_Component
{
    readonly Dictionary<string, (DateTime Time, CameraFrame Frame)> _cache = new();

    public LoadImageComponent()
        : base("Load Image", "LoadImg",
            "A JPEG or PNG file as an Image, for working without a live camera. Give the camera Pose (and Camera Info) to use it " +
            "with the 3D components.",
            DDU_UR10Info.Tab, "Camera")
    { }

    public override Guid ComponentGuid => new("58b918fe-e52f-435c-9ed8-452f3d91a897");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => VisionIcons.Get("F", VisionIcons.Camera);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddTextParameter("File", "File", "Path of a JPEG or PNG file.", GH_ParamAccess.item);
        p.AddPlaneParameter("Pose", "Pose", "Optional camera pose when the picture was taken (Z = line of sight, X = image right), Rhino world.", GH_ParamAccess.item);
        p.AddGenericParameter("Camera Info", "Camera Info", "Optional intrinsics (from Calibrate Camera).", GH_ParamAccess.item);
        p[1].Optional = p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p) =>
        p.AddGenericParameter("Image", "Image", "The picture as an Image.", GH_ParamAccess.item);

    protected override void SolveInstance(IGH_DataAccess da)
    {
        string path = "";
        if (!da.GetData(0, ref path)) return;
        if (!File.Exists(path)) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "File not found: " + path); return; }
        Plane pose = Plane.Unset;
        bool hasPose = da.GetData(1, ref pose) && pose.IsValid;
        object? infoObj = null;
        da.GetData(2, ref infoObj);
        var info = Geo.Unwrap<CameraInfo>(infoObj);
        var time = File.GetLastWriteTimeUtc(path);
        if (!_cache.TryGetValue(path, out var c) || c.Time != time)
        {
            byte[] bytes = File.ReadAllBytes(path);
            var rgb = RgbImage.FromJpeg(bytes);
            byte[] jpeg = bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? bytes : Jpeg(rgb);
            c = (time, new CameraFrame
            {
                Seq = Math.Abs(path.GetHashCode(StringComparison.Ordinal)) % 100000, Jpeg = jpeg, Width = rgb.Width, Height = rgb.Height,
                Arrived = Core.Time.MonoClock.Now, LagMs = 0, Sharpness = 0, HiRequest = 0, Device = Path.GetFileName(path),
            });
            _cache[path] = c;
        }
        CameraInfo? scaled = null;
        if (info is not null)
        {
            try { scaled = info.ScaledTo(c.Frame.Width, c.Frame.Height); }
            catch (ArgumentException e) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, e.Message); }
        }
        var image = new CameraImage
        {
            Frame = c.Frame,
            Camera = hasPose ? PoseConvert.ToPose(pose, PoseConvert.UnitsPerMetre) : null,
            Info = scaled,
            Still = true,
        };
        da.SetData(0, new GH_CameraImage(image));
        Message = $"{c.Frame.Width}x{c.Frame.Height}";
    }

    static byte[] Jpeg(RgbImage rgb)
    {
        using var bmp = rgb.ToBitmap();
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
        return ms.ToArray();
    }
}
