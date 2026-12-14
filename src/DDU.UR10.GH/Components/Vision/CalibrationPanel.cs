using System.Drawing;
using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.GH.Bridge;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Calibration;
using DDU.UR10.Vision.Geometry;
using DDU.UR10.Vision.Imaging;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Create Calibration Poses: the viewing poses for Calibrate Camera, as Robots targets. Never moves the arm.</summary>
public sealed class CreateCalibrationPosesComponent : GH_Component
{
    public CreateCalibrationPosesComponent()
        : base("Create Calibration Poses", "Poses",
            "The viewing poses for a camera calibration around a look pose: sideways shifts, tilts and turns with the TCP in place, " +
            "and one view higher up (as look_around.py). Never lower than the look pose. This component never moves the arm: run the " +
            "targets through Robots or Teleop, taking a Snapshot at each.",
            DDU_UR10Info.Tab, "Calibration")
    { }

    public override Guid ComponentGuid => new("c19b989b-361a-4931-b38a-be534176ed95");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("P", VisionIcons.Calibration);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddPlaneParameter("Look Pose", "Look Pose", "TCP plane the views are taken around (camera over the scene, a textured still scene in view).", GH_ParamAccess.item);
        p.AddNumberParameter("Shift", "Shift", "Sideways shift along the base X and Y, document units (20 mm).", GH_ParamAccess.item, 20);
        p.AddNumberParameter("Tilt", "Tilt", "Tilt about the base X and Y with the TCP in place, degrees.", GH_ParamAccess.item, 8);
        p.AddNumberParameter("Turn", "Turn", "Turn about the base Z with the TCP in place, degrees.", GH_ParamAccess.item, 12);
        p.AddNumberParameter("Rise", "Rise", "Height of the view above the look pose, document units (50 mm).", GH_ParamAccess.item, 50);
        p.AddGenericParameter("Tool", "Tool", "Optional Robots Tool for the targets (the gripper whose TCP the Look Pose is).", GH_ParamAccess.item);
        p[5].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Targets", "Targets", "Robots Cartesian targets, linear, in order (needs Robots 2.x).", GH_ParamAccess.list);
        p.AddPlaneParameter("Planes", "Planes", "The TCP planes, in order.", GH_ParamAccess.list);
        p.AddTextParameter("Names", "Names", "What each view is (start, x+, tx+, up, ...).", GH_ParamAccess.list);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        Plane look = Plane.Unset;
        if (!da.GetData(0, ref look) || !look.IsValid) return;
        double shift = 20, tilt = 8, turn = 12, rise = 50;
        da.GetData(1, ref shift); da.GetData(2, ref tilt); da.GetData(3, ref turn); da.GetData(4, ref rise);
        object? tool = null;
        da.GetData(5, ref tool);
        if (rise < 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Rise must not be negative: the views never go lower than the look pose."); return; }
        double u = PoseConvert.UnitsPerMetre;
        var poses = CalibrationPoses.Create(PoseConvert.ToPose(look, u), shift / u, tilt * Math.PI / 180, turn * Math.PI / 180, rise / u);
        var planes = poses.Select(p => PoseConvert.ToPlane(p.Pose, u)).ToList();
        da.SetDataList(1, planes);
        da.SetDataList(2, poses.Select(p => p.Name));
        if (RobotsBridge.Current is { } bridge)
        {
            object? t = tool is IGH_Goo g ? g : tool;
            da.SetDataList(0, planes.Select(pl => bridge.MakeCartesianTarget(pl, t, null, null, true)));
        }
        else AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Robots 2.x is not installed: Targets stay empty; use Planes. " + RobotsBridge.Status);
        Message = $"{poses.Count} views";
    }
}

/// <summary>Measure Work Plane: the table or work surface, from points touched with the TCP or from a point cloud.</summary>
public sealed class MeasureWorkPlaneComponent : GH_Component
{
    public MeasureWorkPlaneComponent()
        : base("Measure Work Plane", "WorkPlane",
            "The table or work surface (a work object / user frame): from three or more points touched with the TCP tip, or fitted to a " +
            "point cloud (Reconstruct Scene, a depth camera). Z points up.",
            DDU_UR10Info.Tab, "Calibration")
    { }

    public override Guid ComponentGuid => new("e9758f31-3f6b-4469-92f5-ea2ea4a4b416");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => VisionIcons.Get("W", VisionIcons.Calibration);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddPointParameter("Points", "Points", "Optional: three or more points on the surface, touched with the TCP tip (the first two give the X direction).", GH_ParamAccess.list);
        p.AddGenericParameter("Scene", "Scene", "Optional: a PointCloud of the scene; the largest plane in it is used.", GH_ParamAccess.item);
        p.AddNumberParameter("Tolerance", "Tolerance", "For the point cloud: how far points may lie from the plane, document units.", GH_ParamAccess.item, 3);
        p[0].Optional = p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddPlaneParameter("Work Plane", "Work Plane", "The surface; origin at the first point (or the centroid of the cloud), Z up.", GH_ParamAccess.item);
        p.AddGenericParameter("Frame", "Frame", "The same plane as a Robots Frame (needs Robots 2.x).", GH_ParamAccess.item);
        p.AddNumberParameter("Error", "Error", "Root-mean-square distance of the points from the plane, document units.", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "What was used and how well it fits.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        var pts = new List<Point3d>();
        da.GetDataList(0, pts);
        object? sceneObj = null;
        da.GetData(1, ref sceneObj);
        double tol = 3;
        da.GetData(2, ref tol);
        double u = PoseConvert.UnitsPerMetre;
        Pose plane;
        double rms;
        string status;
        if (pts.Count >= 3)
        {
            var v = pts.Select(pt => Geo.ToV3(pt, u)).ToList();
            if (v.Count == 3)
            {
                plane = Planes.FromThreePoints(v[0], v[1], v[2]);
                rms = 0;
            }
            else
            {
                var fit = Planes.Fit(v, out rms);
                var normal = fit.AxisZ();
                var origin = v[0] - normal * Planes.Height(fit, v[0]);
                plane = PoseMath.FromAxes(origin, v[1] - v[0], normal.Cross(v[1] - v[0]));
            }
            status = string.Create(CultureInfo.InvariantCulture, $"{pts.Count} touched points, RMS {Geo.Mm(rms)}");
        }
        else if (sceneObj is GH_PointCloud { Value: { } cloud } || (sceneObj as IGH_Goo)?.ScriptVariable() is PointCloud)
        {
            var pc = (sceneObj as GH_PointCloud)?.Value ?? (PointCloud)((IGH_Goo)sceneObj!).ScriptVariable();
            var v = pc.GetPoints().Select(pt => Geo.ToV3(pt, u)).ToList();
            if (v.Count < 50) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The point cloud has too few points."); return; }
            if (v.Count > 20000) v = v.Where((_, i) => i % (v.Count / 20000 + 1) == 0).ToList();
            plane = Planes.FitRobust(v, tol / u, out rms, out int inliers);
            status = string.Create(CultureInfo.InvariantCulture, $"plane through {inliers} of {v.Count} points, RMS {Geo.Mm(rms)}");
        }
        else
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Give three or more Points touched with the TCP, or a Scene point cloud.");
            return;
        }
        var result = PoseConvert.ToPlane(plane, u);
        da.SetData(0, result);
        if (RobotsFrame.TryMake(result, "WorkPlane") is { } frame) da.SetData(1, frame);
        da.SetData(2, rms * u);
        da.SetData(3, status);
        Message = Geo.Mm(rms);
    }
}

/// <summary>Check Calibration: where the camera sees the TCP tip against where the robot says it is.</summary>
public sealed class CheckCalibrationComponent : GH_Component
{
    public CheckCalibrationComponent()
        : base("Check Calibration", "Check",
            "Checks the camera calibration: the TCP tip (from the robot) is drawn into the picture; give the Pixel where you see the tip " +
            "to get the distance in mm and px. Point the camera at the tip of another tool or a mark touched with the TCP.",
            DDU_UR10Info.Tab, "Calibration")
    { }

    public override Guid ComponentGuid => new("adb17ce3-0b68-46ea-a7a5-0cd666385b2d");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => VisionIcons.Get("✓", VisionIcons.Calibration);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Image", "Image", "An Image with a camera pose (Session and Hand-Eye on the camera).", GH_ParamAccess.item);
        p.AddPointParameter("Tip", "Tip", "The point in Rhino world, e.g. a mark touched with the TCP tip.", GH_ParamAccess.item);
        p.AddPointParameter("Pixel", "Pixel", "Optional: where the point is seen in the picture, pixels (x right, y down).", GH_ParamAccess.item);
        p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddNumberParameter("Distance", "Distance", "Distance between the ray through Pixel and the Tip, document units.", GH_ParamAccess.item);
        p.AddNumberParameter("Reprojection", "Reprojection", "Pixels between where the Tip projects and Pixel.", GH_ParamAccess.item);
        p.AddGenericParameter("Preview", "Preview", "The picture with the projected Tip (red cross) and Pixel (green circle).", GH_ParamAccess.item);
        p.AddTextParameter("Status", "Status", "The result in words.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        object? o = null;
        if (!da.GetData(0, ref o)) return;
        var image = Geo.Image(o);
        Point3d tip = Point3d.Unset;
        if (image is null || !da.GetData(1, ref tip)) return;
        if (image.Camera is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "The Image has no camera pose: connect a Session and a Hand-Eye to the camera."); return; }
        if (image.Info is null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "The Image has no Camera Info: a guessed focal length is used.");
        Point3d pixel = Point3d.Unset;
        bool hasPixel = da.GetData(2, ref pixel) && pixel.IsValid;
        double u = PoseConvert.UnitsPerMetre;
        var t = Geo.ToV3(tip, u);
        var proj = image.Project(t);
        var bmp = RgbImage.Of(image).ToBitmap();
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float s = Math.Max(8, bmp.Width / 60f);
            if (proj is { } q)
            {
                using var red = new Pen(Color.Red, Math.Max(2, s / 5));
                g.DrawLine(red, (float)q.U - s, (float)q.V, (float)q.U + s, (float)q.V);
                g.DrawLine(red, (float)q.U, (float)q.V - s, (float)q.U, (float)q.V + s);
            }
            if (hasPixel)
            {
                using var green = new Pen(Color.Lime, Math.Max(2, s / 5));
                g.DrawEllipse(green, (float)pixel.X - s, (float)pixel.Y - s, 2 * s, 2 * s);
            }
        }
        da.SetData(2, bmp);
        if (proj is null) { da.SetData(3, "The Tip is behind the camera."); return; }
        if (!hasPixel)
        {
            da.SetData(3, string.Create(CultureInfo.InvariantCulture, $"Tip projects to ({proj.Value.U:0.0}, {proj.Value.V:0.0}) px. Give Pixel to measure."));
            return;
        }
        var ray = image.RayAt(pixel.X, pixel.Y)!.Value;
        var w = t - ray.Origin;
        double dist = (w - ray.Direction * w.Dot(ray.Direction)).Length;
        double px = Math.Sqrt((proj.Value.U - pixel.X) * (proj.Value.U - pixel.X) + (proj.Value.V - pixel.Y) * (proj.Value.V - pixel.Y));
        da.SetData(0, dist * u);
        da.SetData(1, px);
        da.SetData(3, string.Create(CultureInfo.InvariantCulture, $"{Geo.Mm(dist)} from the ray, {px:0.0} px in the picture"));
        Message = Geo.Mm(dist);
    }
}
