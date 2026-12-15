using System.Globalization;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Vision;
using DDU.UR10.Vision.Calibration;
using DDU.UR10.Vision.Geometry;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Vision;

/// <summary>Calibration: the camera's intrinsics and hand-eye from Calibrate Camera. Stored in the file as text, so an
/// internalised calibration persists. A Plane casts to a hand-eye with guessed intrinsics.</summary>
public sealed class GH_CameraCalibration : GH_Goo<CameraCalibration>
{
    public GH_CameraCalibration() { }

    public GH_CameraCalibration(CameraCalibration c) : base(c) { }

    public override bool IsValid => Value is not null;

    public override string TypeName => "Calibration";

    public override string TypeDescription => "Camera intrinsics and hand-eye (camera pose in the flange frame), from Calibrate Camera.";

    public override IGH_Goo Duplicate() => new GH_CameraCalibration(Value);

    public override string ToString() => Value?.ToString() ?? "Null Calibration";

    public override bool CastFrom(object source)
    {
        switch (source)
        {
            case CameraCalibration c: Value = c; return true;
            case GH_String s when CameraCalibration.FromText(s.Value) is { } p: Value = p; return true;
            case string s when CameraCalibration.FromText(s) is { } p2: Value = p2; return true;
            case GH_Plane { Value: var plane } when plane.IsValid:
                // A hand-eye plane typed in by hand: intrinsics guessed (70 degrees across Ginger's portrait picture).
                Value = new CameraCalibration { Info = CameraInfo.Guess(540, 960), HandEye = PoseConvert.ToPose(plane, PoseConvert.UnitsPerMetre) };
                return true;
        }
        return false;
    }

    public override bool CastTo<Q>(ref Q target)
    {
        if (Value is null) return false;
        if (typeof(Q).IsAssignableFrom(typeof(GH_String)))
        {
            target = (Q)(object)new GH_String(Value.ToText());
            return true;
        }
        if (typeof(Q).IsAssignableFrom(typeof(GH_Plane)) && Value.HandEye is Pose h)
        {
            target = (Q)(object)new GH_Plane(PoseConvert.ToPlane(h, PoseConvert.UnitsPerMetre));
            return true;
        }
        return false;
    }

    public override bool Write(GH_IWriter writer)
    {
        if (Value is not null) writer.SetString("calibration", Value.ToText());
        return true;
    }

    public override bool Read(GH_IReader reader)
    {
        Value = (reader.ItemExists("calibration") ? CameraCalibration.FromText(reader.GetString("calibration")) : null)!;
        return true;
    }
}

/// <summary>Work Surface from Measure Work Surface: casts to its best-fit Plane (for Plane inputs) and to the Mesh through
/// the tags; drawn in the viewport.</summary>
public sealed class GH_WorkSurface : GH_GeometricGoo<WorkSurface>, IGH_PreviewData
{
    public GH_WorkSurface() { }

    public GH_WorkSurface(WorkSurface s) { Value = s; }

    public override string TypeName => "Work Surface";

    public override string TypeDescription => "The measured table: best-fit plane and a mesh through the AprilTags, in Rhino world.";

    public override IGH_Goo Duplicate() => new GH_WorkSurface(Value);

    public override IGH_GeometricGoo DuplicateGeometry() => new GH_WorkSurface(Value);

    public override string ToString() => Value?.ToString() ?? "Null Work Surface";

    public override BoundingBox Boundingbox => Value is null ? BoundingBox.Empty : MeshOf(Value, PoseConvert.UnitsPerMetre).GetBoundingBox(false);

    public override BoundingBox GetBoundingBox(Transform xform) => Boundingbox;

    public override IGH_GeometricGoo Transform(Transform xform) => this;

    public override IGH_GeometricGoo Morph(SpaceMorph xmorph) => this;

    public BoundingBox ClippingBox => Boundingbox;

    public void DrawViewportWires(GH_PreviewWireArgs args)
    {
        if (Value is null) return;
        double u = PoseConvert.UnitsPerMetre;
        args.Pipeline.DrawMeshWires(MeshOf(Value, u), args.Color);
        foreach (var t in Value.Tags) args.Pipeline.DrawPoint(Geo.ToPoint(t.Pose.Origin(), u), Rhino.Display.PointStyle.RoundSimple, 4, args.Color);
    }

    public void DrawViewportMeshes(GH_PreviewMeshArgs args)
    {
        if (Value is null) return;
        args.Pipeline.DrawMeshShaded(MeshOf(Value, PoseConvert.UnitsPerMetre), args.Material);
    }

    public override bool CastFrom(object source)
    {
        switch (source)
        {
            case WorkSurface w: Value = w; return true;
            case GH_String s when WorkSurface.FromText(s.Value) is { } p: Value = p; return true;
            case string s when WorkSurface.FromText(s) is { } p2: Value = p2; return true;
        }
        return false;
    }

    public override bool CastTo<Q>(ref Q target)
    {
        if (Value is null) return false;
        double u = PoseConvert.UnitsPerMetre;
        if (typeof(Q).IsAssignableFrom(typeof(GH_Plane))) { target = (Q)(object)new GH_Plane(PoseConvert.ToPlane(Value.Plane, u)); return true; }
        if (typeof(Q).IsAssignableFrom(typeof(GH_Mesh))) { target = (Q)(object)new GH_Mesh(MeshOf(Value, u)); return true; }
        if (typeof(Q).IsAssignableFrom(typeof(GH_String))) { target = (Q)(object)new GH_String(Value.ToText()); return true; }
        return false;
    }

    public override bool Write(GH_IWriter writer)
    {
        if (Value is not null) writer.SetString("surface", Value.ToText());
        return true;
    }

    public override bool Read(GH_IReader reader)
    {
        Value = (reader.ItemExists("surface") ? WorkSurface.FromText(reader.GetString("surface")) : null)!;
        return true;
    }

    /// <summary>The mesh through the tag centres (with fewer than three tags, a square of the plane around them).</summary>
    internal static Mesh MeshOf(WorkSurface s, double u)
    {
        var mesh = new Mesh();
        if (s.Triangles.Count > 0)
        {
            foreach (var t in s.Tags) mesh.Vertices.Add(Geo.ToPoint(t.Pose.Origin(), u));
            foreach (var (a, b, c) in s.Triangles) mesh.Faces.AddFace(a, b, c);
        }
        else
        {
            var plane = PoseConvert.ToPlane(s.Plane, u);
            double r = 0.1 * u;
            mesh = Mesh.CreateFromPlane(plane, new Interval(-r, r), new Interval(-r, r), 1, 1);
        }
        mesh.Normals.ComputeNormals();
        return mesh;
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

    /// <summary>A Calibration from a generic input: the Calibration itself, or anything it casts from (a hand-eye Plane, its text).</summary>
    public static CameraCalibration? Calibration(object? o)
    {
        if (Unwrap<CameraCalibration>(o) is { } c) return c;
        var goo = new GH_CameraCalibration();
        return o is not null && goo.CastFrom(o is IGH_Goo g && g is not GH_ObjectWrapper ? g : o) ? goo.Value : null;
    }

    /// <summary>A Work Surface from a generic input.</summary>
    public static WorkSurface? Surface(object? o)
    {
        if (Unwrap<WorkSurface>(o) is { } s) return s;
        var goo = new GH_WorkSurface();
        return o is not null && goo.CastFrom(o) ? goo.Value : null;
    }

    public static string Mm(double metres) => (metres * 1000).ToString("0.0", CultureInfo.InvariantCulture) + " mm";
}
