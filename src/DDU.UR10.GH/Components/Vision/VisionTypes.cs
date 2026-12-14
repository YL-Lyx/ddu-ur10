using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Geometry;
using GH_IO.Serialization;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Camera Info (as ROS sensor_msgs/CameraInfo). Stored in the file as text, so internalised values persist.</summary>
public sealed class GH_CameraInfo : GH_Goo<CameraInfo>
{
    public GH_CameraInfo() { }

    public GH_CameraInfo(CameraInfo info) : base(info) { }

    public override bool IsValid => Value is not null;

    public override string TypeName => "Camera Info";

    public override string TypeDescription => "Camera intrinsics: picture size, focal length, principal point, distortion (ROS CameraInfo).";

    public override IGH_Goo Duplicate() => new GH_CameraInfo(Value);

    public override string ToString() => Value?.ToString() ?? "Null Camera Info";

    public override bool CastFrom(object source)
    {
        switch (source)
        {
            case CameraInfo c: Value = c; return true;
            case GH_String s when CameraInfo.FromText(s.Value) is { } p: Value = p; return true;
            case string s when CameraInfo.FromText(s) is { } p2: Value = p2; return true;
            case GH_CameraImage { Value.Info: { } i }: Value = i; return true;
        }
        return false;
    }

    public override bool CastTo<Q>(ref Q target)
    {
        if (typeof(Q).IsAssignableFrom(typeof(GH_String)) && Value is not null)
        {
            target = (Q)(object)new GH_String(Value.ToText());
            return true;
        }
        return false;
    }

    public override bool Write(GH_IWriter writer)
    {
        if (Value is not null) writer.SetString("info", Value.ToText());
        return true;
    }

    public override bool Read(GH_IReader reader)
    {
        Value = reader.ItemExists("info") ? CameraInfo.FromText(reader.GetString("info")) : null;
        return true;
    }
}

/// <summary>Detection2D (as ROS vision_msgs/Detection2D, plus mask and keypoints). Pixels of its Image.</summary>
public sealed class GH_Detection2D : GH_Goo<Detection2D>
{
    public GH_Detection2D() { }

    public GH_Detection2D(Detection2D d) : base(d) { }

    public override bool IsValid => Value is not null;

    public override string TypeName => "Detection2D";

    public override string TypeDescription => "One object found in one Image: class, score, rotated box, mask and keypoints in pixels, and the Image.";

    public override IGH_Goo Duplicate() => new GH_Detection2D(Value);

    public override string ToString() => Value?.ToString() ?? "Null Detection2D";

    public override bool CastFrom(object source)
    {
        if (source is Detection2D d) { Value = d; return true; }
        return false;
    }

    public override bool CastTo<Q>(ref Q target)
    {
        if (Value is null) return false;
        if (typeof(Q).IsAssignableFrom(typeof(GH_Point)))
        {
            var (x, y) = Value.Centre;
            target = (Q)(object)new GH_Point(new Point3d(x, y, 0));
            return true;
        }
        if (typeof(Q).IsAssignableFrom(typeof(GH_CameraImage)) && Value.Image is not null)
        {
            target = (Q)(object)new GH_CameraImage(Value.Image);
            return true;
        }
        return false;
    }
}

/// <summary>Detection3D (as ROS vision_msgs/Detection3D). Converts to its pose Plane, so it wires straight into Robots.</summary>
public sealed class GH_Detection3D : GH_Goo<Detection3D>
{
    public GH_Detection3D() { }

    public GH_Detection3D(Detection3D d) : base(d) { }

    public override bool IsValid => Value is not null;

    public override string TypeName => "Detection3D";

    public override string TypeDescription => "One object in 3D: class, score, pose and box size in Rhino world (= robot base), and how its depth was found.";

    public override IGH_Goo Duplicate() => new GH_Detection3D(Value);

    public override string ToString() => Value?.ToString() ?? "Null Detection3D";

    public override bool CastFrom(object source)
    {
        if (source is Detection3D d) { Value = d; return true; }
        return false;
    }

    public override bool CastTo<Q>(ref Q target)
    {
        if (Value is null) return false;
        double u = PoseConvert.UnitsPerMetre;
        if (typeof(Q).IsAssignableFrom(typeof(GH_Plane)))
        {
            target = (Q)(object)new GH_Plane(PoseConvert.ToPlane(Value.Pose, u));
            return true;
        }
        if (typeof(Q).IsAssignableFrom(typeof(GH_Point)))
        {
            target = (Q)(object)new GH_Point(Geo.ToPoint(Value.Pose.Origin(), u));
            return true;
        }
        if (typeof(Q).IsAssignableFrom(typeof(GH_Box)))
        {
            target = (Q)(object)new GH_Box(Geo.BoxOf(Value, u));
            return true;
        }
        if (typeof(Q).IsAssignableFrom(typeof(GH_Detection2D)) && Value.Source is not null)
        {
            target = (Q)(object)new GH_Detection2D(Value.Source);
            return true;
        }
        return false;
    }
}

/// <summary>Conversions between the vision library (metres) and Rhino (document units).</summary>
internal static class Geo
{
    public static Point3d ToPoint(V3 v, double units) => new(v.X * units, v.Y * units, v.Z * units);

    public static V3 ToV3(Point3d p, double units) => new(p.X / units, p.Y / units, p.Z / units);

    public static Box BoxOf(Detection3D d, double units)
    {
        var plane = PoseConvert.ToPlane(d.Pose, units);
        double hx = d.Size.X * units / 2, hy = d.Size.Y * units / 2, hz = d.Size.Z * units / 2;
        return new Box(plane, new Interval(-hx, hx), new Interval(-hy, hy), new Interval(-hz, hz));
    }

    public static Pose ToPose(Plane p, double units) => PoseConvert.ToPose(p, units);

    public static Plane ToPlane(in Pose p, double units) => PoseConvert.ToPlane(p, units);

    /// <summary>Unwraps whatever a generic input carries into <typeparamref name="T"/> (goo, or the value itself).</summary>
    public static T? Unwrap<T>(object? o) where T : class => o switch
    {
        T t => t,
        GH_Goo<T> g => g.Value,
        IGH_Goo goo when goo.ScriptVariable() is T s => s,
        _ => null,
    };

    public static CameraImage? Image(object? o) => o switch
    {
        GH_Detection2D d => d.Value?.Image,
        Detection2D d2 => d2.Image,
        _ => Unwrap<CameraImage>(o),
    };

    public static string Mm(double metres) => (metres * 1000).ToString("0.0", CultureInfo.InvariantCulture) + " mm";
}
