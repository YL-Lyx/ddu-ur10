using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Calibration;
using DDU.UR10.Vision.Geometry;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Locate Objects: Detection2D (pixels) to Detection3D (Rhino world), with the depth method it says it used.</summary>
public sealed class LocateObjectsComponent : GH_Component
{
    DepthMethod? _force;

    public LocateObjectsComponent()
        : base("Locate Objects", "Locate",
            "Object localization: where the detected objects are in Rhino world (= robot base). Uses measured depth when the Image has it, " +
            "otherwise the Work Plane (one Image), otherwise two or more Images from different arm poses (triangulation), otherwise estimated " +
            "depth from Estimate Depth. The message bar and Method say which.",
            DDU_UR10Info.Tab, "Vision 3D")
    { }

    public override Guid ComponentGuid => new("ee36098c-a88b-4804-aa1a-109659d7d2d3");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("L", VisionIcons.Vision3D);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Detections", "Detections", "Detection2D from one or more Images (each Image needs a camera pose).", GH_ParamAccess.list);
        p.AddPlaneParameter("Work Plane", "Work Plane", "Optional: the surface the objects lie on (Z up), from Measure Work Plane.", GH_ParamAccess.item);
        p.AddNumberParameter("Height", "Height", "Object height above the Work Plane, document units: its top face is located, the pose sits at half height. 0 for flat objects.", GH_ParamAccess.item, 0);
        p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Detections", "Detections", "Detection3D: class, score, pose (connects to Plane inputs), size.", GH_ParamAccess.list);
        p.AddPointParameter("Points", "Points", "Object centres.", GH_ParamAccess.list);
        p.AddTextParameter("Method", "Method", "measured, plane, multi-view or estimated.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "How many were located, and why others were not.", GH_ParamAccess.item);
    }

    protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
    {
        base.AppendAdditionalComponentMenuItems(menu);
        Menu_AppendSeparator(menu);
        Menu_AppendItem(menu, "Method: automatic", (_, _) => Set(null), true, _force is null);
        foreach (var m in Enum.GetValues<DepthMethod>())
            Menu_AppendItem(menu, "Method: " + Name(m), (_, _) => Set(m), true, _force == m);
    }

    void Set(DepthMethod? m)
    {
        RecordUndoEvent("Locate method");
        _force = m;
        ExpireSolution(true);
    }

    internal static string Name(DepthMethod m) => m switch
    {
        DepthMethod.MultiView => "multi-view",
        _ => m.ToString().ToLowerInvariant(),
    };

    public override bool Write(GH_IWriter writer)
    {
        writer.SetInt32("force", _force is null ? -1 : (int)_force);
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        int f = -1;
        if (reader.TryGetInt32("force", ref f)) _force = f < 0 ? null : (DepthMethod)f;
        return base.Read(reader);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        var raw = new List<object>();
        if (!da.GetDataList(0, raw)) return;
        var detections = raw.Select(Geo.Unwrap<Detection2D>).Where(d => d is not null).Cast<Detection2D>().ToList();
        if (detections.Count == 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No Detection2D in Detections."); return; }
        Plane wp = Plane.Unset;
        bool hasPlane = da.GetData(1, ref wp) && wp.IsValid;
        double height = 0;
        da.GetData(2, ref height);
        double u = PoseConvert.UnitsPerMetre;
        var r = Locator.Locate(detections, hasPlane ? PoseConvert.ToPose(wp, u) : null, height / u, _force);
        foreach (var w in r.Warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, w);
        if (r.Method is null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, r.Status);
        if (r.Method == DepthMethod.Estimated) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Estimated depth has a scale error of several percent: not for grasping.");
        da.SetDataList(0, r.Detections.Select(d => new GH_Detection3D(d)));
        da.SetDataList(1, r.Detections.Select(d => Geo.ToPoint(d.Pose.Origin(), u)));
        if (r.Method is DepthMethod m) da.SetData(2, Name(m));
        da.SetData(3, r.Status);
        Message = r.Method is DepthMethod mm ? Name(mm) + (_force is null ? "" : " (forced)") : "no depth";
    }
}

/// <summary>Estimate Object Pose: the full pose of located objects; on the Work Plane, or by fitting a mesh to points.</summary>
public sealed class EstimateObjectPoseComponent : GH_Component
{
    public EstimateObjectPoseComponent()
        : base("Estimate Object Pose", "ObjPose",
            "6D object pose estimation. Objects lying on the Work Plane: the pose from Locate Objects, with Z normal to the plane and the box " +
            "corrected to the Model's size. With a Model mesh and Points (a point cloud), the mesh is fitted to the points (ICP) from that start.",
            DDU_UR10Info.Tab, "Vision 3D")
    { }

    public override Guid ComponentGuid => new("0861e2eb-cc3d-4953-82a0-dda20bcb3df0");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("6D", VisionIcons.Vision3D);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Detections", "Detections", "Detection3D from Locate Objects.", GH_ParamAccess.list);
        p.AddMeshParameter("Model", "Model", "Optional: the object's mesh, modelled with its own frame at World XY (its base on Z = 0).", GH_ParamAccess.item);
        p.AddGenericParameter("Points", "Points", "Optional: a PointCloud of the scene (Reconstruct Scene, a depth camera) to fit the Model to.", GH_ParamAccess.item);
        p.AddPlaneParameter("Work Plane", "Work Plane", "Optional: the surface the objects lie on.", GH_ParamAccess.item);
        p[1].Optional = p[2].Optional = p[3].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Detections", "Detections", "Detection3D with the full pose.", GH_ParamAccess.list);
        p.AddPlaneParameter("Planes", "Planes", "The object poses.", GH_ParamAccess.list);
        p.AddMeshParameter("Models", "Models", "The Model placed at each pose (preview).", GH_ParamAccess.list);
        p.AddNumberParameter("Fit Error", "Fit Error", "RMS distance of the points from the placed Model, document units (NaN without a fit).", GH_ParamAccess.list);
        p.AddTextParameter("Status", "Status", "What was done.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        var raw = new List<object>();
        if (!da.GetDataList(0, raw)) return;
        var dets = raw.Select(Geo.Unwrap<Detection3D>).Where(d => d is not null).Cast<Detection3D>().ToList();
        Mesh? model = null;
        da.GetData(1, ref model);
        object? cloudObj = null;
        da.GetData(2, ref cloudObj);
        Plane wp = Plane.Unset;
        bool hasPlane = da.GetData(3, ref wp) && wp.IsValid;
        double u = PoseConvert.UnitsPerMetre;
        var cloud = (cloudObj as GH_PointCloud)?.Value ?? (cloudObj as IGH_Goo)?.ScriptVariable() as PointCloud;

        var outDets = new List<GH_Detection3D>();
        var planes = new List<Plane>();
        var meshes = new List<Mesh>();
        var errors = new List<double>();
        int fitted = 0;
        foreach (var d in dets)
        {
            var pose = d.Pose;
            if (hasPlane)
            {
                // On the plane: Z = plane normal, X = the object's long axis projected into the plane.
                var n = PoseConvert.ToPose(wp, u).AxisZ();
                var x = pose.AxisX() - n * pose.AxisX().Dot(n);
                if (x.Length > 1e-6) pose = PoseMath.FromAxes(pose.Origin(), x, n.Cross(x));
            }
            var size = d.Size;
            double err = double.NaN;
            Mesh? placed = null;
            if (model is not null)
            {
                var bb = model.GetBoundingBox(true);
                // The model's base sits on the plane: the pose (box centre) moves down by half the model's height.
                var basePose = pose.WithOrigin(pose.Origin() - pose.AxisZ() * (size.Z / 2));
                size = new V3(bb.Diagonal.X / u, bb.Diagonal.Y / u, bb.Diagonal.Z / u);
                if (cloud is not null && cloud.Count > 20)
                {
                    var fit = Icp.Fit(model, cloud, PoseConvert.ToPlane(basePose, u), out err);
                    basePose = PoseConvert.ToPose(fit, u);
                    fitted++;
                }
                pose = basePose.WithOrigin(basePose.Origin() + basePose.AxisZ() * (size.Z / 2));
                placed = model.DuplicateMesh();
                placed.Transform(Transform.PlaneToPlane(Plane.WorldXY, PoseConvert.ToPlane(basePose, u)));
            }
            var nd = d with { Pose = pose, Size = size };
            outDets.Add(new GH_Detection3D(nd));
            planes.Add(PoseConvert.ToPlane(pose, u));
            if (placed is not null) meshes.Add(placed);
            errors.Add(err);
        }
        da.SetDataList(0, outDets);
        da.SetDataList(1, planes);
        da.SetDataList(2, meshes);
        da.SetDataList(3, errors);
        string status = $"{dets.Count} poses" + (hasPlane ? " on the plane" : "") + (fitted > 0 ? $", {fitted} fitted to the points" : "");
        if (model is not null && cloud is null) status += "; without Points the Model is placed, not fitted";
        da.SetData(4, status);
        Message = fitted > 0 ? "fitted" : hasPlane ? "on plane" : "";
    }
}

/// <summary>Point-to-point ICP of a mesh's vertices onto a point cloud (small corrections from a good start).</summary>
internal static class Icp
{
    public static Plane Fit(Mesh model, PointCloud cloud, Plane start, out double rms)
    {
        var src = model.Vertices.ToPoint3dArray();
        if (src.Length > 3000) src = src.Where((_, i) => i % (src.Length / 3000 + 1) == 0).ToArray();
        var target = cloud.GetPoints();
        var xform = Transform.PlaneToPlane(Plane.WorldXY, start);
        rms = double.NaN;
        var bb = model.GetBoundingBox(true);
        double reach = bb.Diagonal.Length * 0.5;
        for (int it = 0; it < 30; it++)
        {
            var a = new List<Point3d>();
            var b = new List<Point3d>();
            double sum = 0;
            foreach (var s in src)
            {
                var p = s; p.Transform(xform);
                int k = cloud.ClosestPoint(p);
                if (k < 0) continue;
                var q = target[k];
                double d = p.DistanceTo(q);
                if (d > reach) continue;
                a.Add(p); b.Add(q); sum += d * d;
            }
            if (a.Count < 10) break;
            rms = Math.Sqrt(sum / a.Count);
            var step = BestRigid(a, b);
            xform = step * xform;
            reach = Math.Max(rms * 3, bb.Diagonal.Length * 0.02);
            if (IsSmall(step)) break;
        }
        var result = Plane.WorldXY;
        result.Transform(xform);
        return result;
    }

    static bool IsSmall(Transform t) => Math.Abs(t.M03) + Math.Abs(t.M13) + Math.Abs(t.M23) < 1e-4 && Math.Abs(t.M00 - 1) + Math.Abs(t.M11 - 1) + Math.Abs(t.M22 - 1) < 1e-8;

    // Kabsch via the 4x4 quaternion matrix (Horn): the largest eigenvector gives the rotation.
    static Transform BestRigid(List<Point3d> a, List<Point3d> b)
    {
        var ca = new Point3d(a.Average(p => p.X), a.Average(p => p.Y), a.Average(p => p.Z));
        var cb = new Point3d(b.Average(p => p.X), b.Average(p => p.Y), b.Average(p => p.Z));
        double sxx = 0, sxy = 0, sxz = 0, syx = 0, syy = 0, syz = 0, szx = 0, szy = 0, szz = 0;
        for (int i = 0; i < a.Count; i++)
        {
            var p = a[i] - ca; var q = b[i] - cb;
            sxx += p.X * q.X; sxy += p.X * q.Y; sxz += p.X * q.Z;
            syx += p.Y * q.X; syy += p.Y * q.Y; syz += p.Y * q.Z;
            szx += p.Z * q.X; szy += p.Z * q.Y; szz += p.Z * q.Z;
        }
        double[,] n =
        {
            { sxx + syy + szz, syz - szy, szx - sxz, sxy - syx },
            { syz - szy, sxx - syy - szz, sxy + syx, szx + sxz },
            { szx - sxz, sxy + syx, -sxx + syy - szz, syz + szy },
            { sxy - syx, szx + sxz, syz + szy, -sxx - syy + szz },
        };
        // power iteration on N + cI (shift to make it positive definite)
        double shift = 0;
        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) shift = Math.Max(shift, Math.Abs(n[i, j]));
        shift *= 4;
        var v = new double[] { 1, 0, 0, 0 };
        for (int it = 0; it < 200; it++)
        {
            var w = new double[4];
            for (int i = 0; i < 4; i++) { w[i] = shift * v[i]; for (int j = 0; j < 4; j++) w[i] += n[i, j] * v[j]; }
            double len = Math.Sqrt(w.Sum(x => x * x));
            if (len == 0) break;
            for (int i = 0; i < 4; i++) v[i] = w[i] / len;
        }
        double q0 = v[0], qx = v[1], qy = v[2], qz = v[3];
        var r = Transform.Identity;
        r.M00 = q0 * q0 + qx * qx - qy * qy - qz * qz; r.M01 = 2 * (qx * qy - q0 * qz); r.M02 = 2 * (qx * qz + q0 * qy);
        r.M10 = 2 * (qy * qx + q0 * qz); r.M11 = q0 * q0 - qx * qx + qy * qy - qz * qz; r.M12 = 2 * (qy * qz - q0 * qx);
        r.M20 = 2 * (qz * qx - q0 * qy); r.M21 = 2 * (qz * qy + q0 * qx); r.M22 = q0 * q0 - qx * qx - qy * qy + qz * qz;
        var rc = ca; rc.Transform(r);
        r.M03 = cb.X - rc.X; r.M13 = cb.Y - rc.Y; r.M23 = cb.Z - rc.Z;
        return r;
    }
}

/// <summary>Plan Grasp: pre-grasp, grasp and retreat TCP planes from an object pose and a taught grasp.</summary>
public sealed class PlanGraspComponent : GH_Component
{
    public PlanGraspComponent()
        : base("Plan Grasp", "Grasp",
            "Grasp planning: the object's pose times the grasp taught on that object gives Pre-Grasp, Grasp and Retreat TCP planes (as " +
            "block_arm.py). They connect straight to Robots' Create Target. This component never moves the arm.",
            DDU_UR10Info.Tab, "Vision 3D")
    { }

    public override Guid ComponentGuid => new("63dd7b29-6e86-4d26-a541-f7c279679e36");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("G", VisionIcons.Vision3D);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddPlaneParameter("Pose", "Pose", "The object's pose now (a Plane, or a Detection3D).", GH_ParamAccess.item);
        p.AddPlaneParameter("Grasp", "Grasp", "The taught grasp: the TCP plane in the object's own frame; or, with Taught Pose, the TCP plane in Rhino world when it was shown.", GH_ParamAccess.item);
        p.AddPlaneParameter("Taught Pose", "Taught Pose", "Optional: the object's pose when the grasp was shown (then Grasp is read in Rhino world).", GH_ParamAccess.item);
        p.AddNumberParameter("Approach", "Approach", "How far before the grasp the approach starts, along the TCP's -Z, document units.", GH_ParamAccess.item, 60);
        p.AddNumberParameter("Retreat", "Retreat", "How far to retreat after gripping, along the TCP's -Z, document units.", GH_ParamAccess.item, 60);
        p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddPlaneParameter("Pre-Grasp", "Pre-Grasp", "TCP plane before the grasp.", GH_ParamAccess.item);
        p.AddPlaneParameter("Grasp", "Grasp", "TCP plane at the grasp.", GH_ParamAccess.item);
        p.AddPlaneParameter("Retreat", "Retreat", "TCP plane after gripping.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "Where the grasp is.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        Plane pose = Plane.Unset, grasp = Plane.Unset, taught = Plane.Unset;
        if (!da.GetData(0, ref pose) || !da.GetData(1, ref grasp)) return;
        bool hasTaught = da.GetData(2, ref taught) && taught.IsValid;
        double approach = 60, retreat = 60;
        da.GetData(3, ref approach); da.GetData(4, ref retreat);
        double u = PoseConvert.UnitsPerMetre;
        var obj = PoseConvert.ToPose(pose, u);
        var inObject = hasTaught
            ? GraspPlanner.Teach(PoseConvert.ToPose(taught, u), PoseConvert.ToPose(grasp, u))
            : PoseConvert.ToPose(grasp, u);
        var (pre, g, back) = GraspPlanner.Plan(obj, inObject, approach / u, retreat / u);
        da.SetData(0, PoseConvert.ToPlane(pre, u));
        da.SetData(1, PoseConvert.ToPlane(g, u));
        da.SetData(2, PoseConvert.ToPlane(back, u));
        da.SetData(3, string.Create(CultureInfo.InvariantCulture, $"grasp at ({g.X * 1000:0.0}, {g.Y * 1000:0.0}, {g.Z * 1000:0.0}) mm"));
        if (g.AxisZ().Z > -0.2)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "The TCP's Z does not point down at the grasp: check the taught grasp's orientation.");
    }
}

/// <summary>Deconstruct Detection3D.</summary>
public sealed class DeconstructDetection3DComponent : GH_Component
{
    public DeconstructDetection3DComponent()
        : base("Deconstruct Detection3D", "DeDet3D", "The parts of a Detection3D as Rhino and GH types.", DDU_UR10Info.Tab, "Vision 3D")
    { }

    public override Guid ComponentGuid => new("8e51b07c-2a63-418a-a6d0-ec05085c3b60");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => VisionIcons.Get("De", VisionIcons.Vision3D);

    protected override void RegisterInputParams(GH_InputParamManager p) =>
        p.AddGenericParameter("Detection", "Detection", "A Detection3D.", GH_ParamAccess.item);

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddTextParameter("Class", "Class", "Class name or prompt.", GH_ParamAccess.item);
        p.AddNumberParameter("Score", "Score", "Confidence 0 to 1.", GH_ParamAccess.item);
        p.AddPlaneParameter("Pose", "Pose", "Object pose.", GH_ParamAccess.item);
        p.AddBoxParameter("Box", "Box", "Object box (height 0 when not known).", GH_ParamAccess.item);
        p.AddTextParameter("Method", "Method", "measured, plane, multi-view or estimated.", GH_ParamAccess.item);
        p.AddGenericParameter("Detection2D", "Detection2D", "The 2D result it came from.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var d = Geo.Unwrap<Detection3D>(o);
        if (d is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Detection expects a Detection3D."); return; }
        double u = PoseConvert.UnitsPerMetre;
        da.SetData(0, d.Class);
        da.SetData(1, d.Score);
        da.SetData(2, PoseConvert.ToPlane(d.Pose, u));
        da.SetData(3, Geo.BoxOf(d, u));
        da.SetData(4, LocateObjectsComponent.Name(d.Method));
        if (d.Source is not null) da.SetData(5, new GH_Detection2D(d.Source));
    }
}

/// <summary>Deconstruct Detection2D.</summary>
public sealed class DeconstructDetection2DComponent : GH_Component
{
    public DeconstructDetection2DComponent()
        : base("Deconstruct Detection2D", "DeDet2D",
            "The parts of a Detection2D. Pixel geometry lies on World XY in pixel units: x right, y down (as in the picture).",
            DDU_UR10Info.Tab, "Vision 2D")
    { }

    public override Guid ComponentGuid => new("aa422c02-1dba-4dce-ad76-8fbd561d2e24");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => VisionIcons.Get("De", VisionIcons.Vision2D);

    protected override void RegisterInputParams(GH_InputParamManager p) =>
        p.AddGenericParameter("Detection", "Detection", "A Detection2D.", GH_ParamAccess.item);

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddTextParameter("Class", "Class", "Class name or prompt.", GH_ParamAccess.item);
        p.AddNumberParameter("Score", "Score", "Confidence 0 to 1.", GH_ParamAccess.item);
        p.AddCurveParameter("Box", "Box", "The rotated box, pixels.", GH_ParamAccess.item);
        p.AddGenericParameter("Mask", "Mask", "The mask as a Bitmap the size of the picture (white = object). Empty without a mask.", GH_ParamAccess.item);
        p.AddCurveParameter("Outline", "Outline", "The mask's outline, pixels. Empty without a mask.", GH_ParamAccess.item);
        p.AddPointParameter("Keypoints", "Keypoints", "Keypoints, pixels.", GH_ParamAccess.list);
        p.AddTextParameter("Names", "Names", "Keypoint names, same order.", GH_ParamAccess.list);
        p.AddGenericParameter("Image", "Image", "The Image it was found in.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var d = Geo.Unwrap<Detection2D>(o);
        if (d is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Detection expects a Detection2D."); return; }
        da.SetData(0, d.Class);
        da.SetData(1, d.Score);
        var corners = d.Box.Corners().Select(c => new Point3d(c.X, c.Y, 0)).ToList();
        corners.Add(corners[0]);
        da.SetData(2, new PolylineCurve(corners));
        if (d.Mask is { } m && d.Image is { } img)
        {
            var bmp = new Bitmap(img.Width, img.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp)) g.Clear(Color.Black);
            foreach (var (x, y) in m.Pixels())
                if (x >= 0 && y >= 0 && x < bmp.Width && y < bmp.Height) bmp.SetPixel(x, y, Color.White);
            da.SetData(3, bmp);
        }
        if (d.Mask is { } mask)
        {
            var outline = mask.Outline(400).Select(p => new Point3d(p.X, p.Y, 0)).ToList();
            if (outline.Count > 2) { outline.Add(outline[0]); da.SetData(4, new PolylineCurve(outline)); }
        }
        da.SetDataList(5, d.Keypoints.Select(k => new Point3d(k.X, k.Y, 0)));
        da.SetDataList(6, d.Keypoints.Select(k => k.Name));
        if (d.Image is not null) da.SetData(7, new GH_CameraImage(d.Image));
    }
}
