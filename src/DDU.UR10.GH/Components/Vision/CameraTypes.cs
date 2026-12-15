using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.State;
using DDU.UR10.Core.Time;
using DDU.UR10.Vision;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Grasshopper wrapper for <see cref="CameraImage"/>: the "Image" data type (as ROS sensor_msgs/Image, plus
/// the capture time and the camera pose).</summary>
public sealed class GH_CameraImage : GH_Goo<CameraImage>
{
    public GH_CameraImage() { }

    public GH_CameraImage(CameraImage image) : base(image) { }

    public override bool IsValid => Value is not null;

    public override string TypeName => "Image";

    public override string TypeDescription =>
        "One camera picture with its capture time; with a robot session also the joint angles, the camera pose " +
        "and whether the arm stood still.";

    public override IGH_Goo Duplicate() => new GH_CameraImage(Value);

    public override string ToString()
    {
        if (Value is null) return "Null Image";
        var f = Value.Frame;
        string time = MonoClock.ToUtc(f.Captured).ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        string text = string.Create(CultureInfo.InvariantCulture, $"Image #{f.Seq} {f.Width}x{f.Height}{(f.IsHi ? " snapshot" : "")} at {time}");
        if (Value.Joints is not null) text += Value.Still switch { true => ", arm still", false => ", arm moving", null => "" };
        return text;
    }
}

/// <summary>Grasshopper wrapper for the live camera (hub, robot session and calibration), for components that take
/// pictures on their own.</summary>
public sealed class GH_LiveCamera : GH_Goo<LiveCamera>
{
    public GH_LiveCamera() { }

    public GH_LiveCamera(LiveCamera camera) : base(camera) { }

    public override bool IsValid => Value is not null;

    public override string TypeName => "Camera";

    public override string TypeDescription => "Live camera: next picture and snapshots, posed with the robot session and calibration.";

    public override IGH_Goo Duplicate() => new GH_LiveCamera(Value);

    public override string ToString()
    {
        if (Value is null) return "Null Camera";
        var hub = Value.Hub;
        string s = hub.IsLive ? string.Create(CultureInfo.InvariantCulture, $"Phone Camera (live, {hub.Fps:0} fps)") : $"Phone Camera ({hub.Stage})";
        if (Value.History is not null) s += ", on the arm";
        if (Value.Calibration is not null) s += ", calibrated";
        return s;
    }
}

/// <summary>Conversions between Core poses (metres) and Rhino planes (document units).</summary>
internal static class PoseConvert
{
    /// <summary>Document units per metre (1000 for a millimetre document).</summary>
    public static double UnitsPerMetre =>
        RhinoMath.UnitScale(UnitSystem.Meters, RhinoDoc.ActiveDoc?.ModelUnitSystem ?? UnitSystem.Millimeters);

    public static Plane ToPlane(in Pose p, double unitsPerMetre) => new(
        new Point3d(p.X * unitsPerMetre, p.Y * unitsPerMetre, p.Z * unitsPerMetre),
        new Vector3d(p.R00, p.R10, p.R20),
        new Vector3d(p.R01, p.R11, p.R21));

    public static Pose ToPose(Plane plane, double unitsPerMetre)
    {
        var x = plane.XAxis; var y = plane.YAxis; var z = plane.ZAxis;
        x.Unitize(); y.Unitize(); z.Unitize();
        var o = plane.Origin;
        return new Pose(x.X, y.X, z.X, x.Y, y.Y, z.Y, x.Z, y.Z, z.Z,
            o.X / unitsPerMetre, o.Y / unitsPerMetre, o.Z / unitsPerMetre);
    }
}

/// <summary>Finds a joint history in whatever the Session input carries.</summary>
internal static class JointHistorySource
{
    /// <summary>Accepts an <see cref="IJointHistory"/> itself, a Grasshopper wrapper of one, or an object with a public
    /// property of that type (such as the teleop session).</summary>
    public static IJointHistory? From(object? value)
    {
        for (int depth = 0; depth < 4 && value is not null; depth++)
        {
            if (value is IJointHistory history) return history;
            if (value is IGH_Goo goo)
            {
                object? inner = goo.ScriptVariable();
                if (ReferenceEquals(inner, goo)) return null;
                value = inner;
                continue;
            }
            var property = value.GetType().GetProperties()
                .FirstOrDefault(p => typeof(IJointHistory).IsAssignableFrom(p.PropertyType) && p.GetIndexParameters().Length == 0);
            if (property is null) return null;
            value = property.GetValue(value);
        }
        return null;
    }
}
