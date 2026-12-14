using System.Drawing;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Teleop;
using Rhino.Display;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Teleop;

/// <summary>
/// The built-in display: a simplified UR10 (cylinders along the links and joint housings, from the nominal DH frames),
/// the gripper (user meshes, or a simple housing with two jaws), and the cell (objects shaded, limits being hit red).
/// Everything is computed in metres in the robot base frame (= Rhino world) and scaled to document units.
/// </summary>
internal static class TeleopDisplay
{
    static readonly DisplayMaterial ArmMaterial = new(Color.FromArgb(205, 208, 212));
    static readonly DisplayMaterial JointMaterial = new(Color.FromArgb(70, 120, 175));
    static readonly DisplayMaterial GripperMaterial = new(Color.FromArgb(60, 60, 64));
    static readonly DisplayMaterial JawMaterial = new(Color.FromArgb(180, 150, 70));
    static readonly DisplayMaterial CellMaterial = new(Color.FromArgb(150, 150, 155), 0.75);
    static readonly DisplayMaterial HitMaterial = new(Color.FromArgb(210, 40, 40), 0.35);
    static readonly Color KeepOutColor = Color.FromArgb(230, 120, 20);
    static readonly Color TcpColor = Color.FromArgb(200, 30, 30);

    /// <summary>Meshes of the arm at joints q, in document units.</summary>
    public static List<(Mesh Mesh, DisplayMaterial Material)> Arm(double[] q, double units)
    {
        var f = UR10Kinematics.ForwardAll(q);
        var list = new List<(Mesh, DisplayMaterial)>();
        V3 O(int i) => new(f[i].X, f[i].Y, f[i].Z);
        V3 Z(int i) => new(f[i].R02, f[i].R12, f[i].R22);

        // base: from the floor of the base to the shoulder
        list.Add((Cylinder(new V3(0, 0, 0), new V3(0, 0, UR10Kinematics.D1 - 0.03), 0.075, units), ArmMaterial));
        // shoulder housing along joint 2's axis (frame 1 z)
        list.Add((Centered(O(1), Z(1), 0.19, 0.078, units), JointMaterial));
        // upper arm, elbow housing, forearm
        list.Add((Cylinder(O(1), O(2), 0.056, units), ArmMaterial));
        list.Add((Centered(O(2), Z(2), 0.15, 0.062, units), JointMaterial));
        list.Add((Cylinder(O(2), O(3), 0.045, units), ArmMaterial));
        // wrist 1 housing along its axis (frame 3 z) up to wrist 2, wrist 2 housing, wrist 3 to the flange
        list.Add((Cylinder(O(3), O(4), 0.046, units), JointMaterial));
        list.Add((Cylinder(O(4) - 0.06 * Z(4), O(5), 0.046, units), JointMaterial));
        list.Add((Cylinder(O(5) - 0.06 * Z(5), O(6), 0.046, units), ArmMaterial));
        return list;
    }

    /// <summary>Gripper meshes at joints q (flange pose from FK) with the given opening.</summary>
    public static List<(Mesh Mesh, DisplayMaterial Material)> Gripper(double[] q, double tcpZ, double widthMm, double openMm,
        GripperHandle? handle, double units)
    {
        var list = new List<(Mesh, DisplayMaterial)>();
        var flange = UR10Kinematics.Forward(q);
        var toWorld = ToTransform(flange, units);
        double w = double.IsFinite(widthMm) ? Math.Clamp(widthMm, 0, openMm) : openMm;
        if (handle?.Housing is not null || handle?.LeftJaw is not null || handle?.RightJaw is not null)
        {
            // user meshes: flange frame at the zero pose, jaws modelled open; each jaw moves half the closing along x
            double shift = (openMm - w) / 2 / 1000 * units;
            if (handle!.Housing is { } h) list.Add((Moved(h, toWorld), GripperMaterial));
            if (handle.LeftJaw is { } l) list.Add((Moved(l, toWorld * Transform.Translation(shift, 0, 0)), JawMaterial));
            if (handle.RightJaw is { } r) list.Add((Moved(r, toWorld * Transform.Translation(-shift, 0, 0)), JawMaterial));
            return list;
        }
        // simplified EGH: housing 114 x 87 x 110 mm below the flange, two jaws 15 x 30 mm to the TCP + 10 mm
        double z0 = tcpZ - 0.1875;   // the housing starts at the flange
        list.Add((BoxMesh(new V3(-0.057, -0.0435, z0), new V3(0.057, 0.0435, z0 + 0.110), toWorld, units), GripperMaterial));
        double half = w / 2000;
        double zTop = z0 + 0.110, zTip = tcpZ + 0.010;
        list.Add((BoxMesh(new V3(-half - 0.015, -0.015, zTop), new V3(-half, 0.015, zTip), toWorld, units), JawMaterial));
        list.Add((BoxMesh(new V3(half, -0.015, zTop), new V3(half + 0.015, 0.015, zTip), toWorld, units), JawMaterial));
        return list;
    }

    /// <summary>The cell drawn once per run: shaded objects (meshes) and keep-out zones (wire boxes), document units.</summary>
    public sealed class CellScene
    {
        public List<(string Name, Mesh Mesh, BoundingBox Box)> Objects { get; } = [];
        public List<(string Name, BoundingBox Box)> KeepOut { get; } = [];
    }

    public static CellScene BuildCell(CellConfig? cell, IReadOnlyList<(string Name, BoundingBox Box)> extra, double units)
    {
        var scene = new CellScene();
        void Add(string name, BoundingBox box)
        {
            var m = Mesh.CreateFromBox(box, 1, 1, 1);
            m.Normals.ComputeNormals();
            scene.Objects.Add((name, m, box));
        }
        if (cell is not null)
        {
            foreach (var o in cell.Objects)
            {
                var (lo, hi) = o.ToMetres();
                Add(o.Name, new BoundingBox(lo.X * units, lo.Y * units, lo.Z * units, hi.X * units, hi.Y * units, hi.Z * units));
            }
            foreach (var k in cell.Limits?.KeepOut ?? [])
                scene.KeepOut.Add((k.Name, new BoundingBox(k.XMm[0] / 1000 * units, k.YMm[0] / 1000 * units, k.ZMm[0] / 1000 * units,
                    k.XMm[1] / 1000 * units, k.YMm[1] / 1000 * units, k.ZMm[1] / 1000 * units)));
        }
        foreach (var (name, box) in extra) Add(name, box);
        return scene;
    }

    public static void DrawCell(DisplayPipeline d, CellScene scene, IReadOnlyCollection<string>? hits)
    {
        foreach (var (name, mesh, box) in scene.Objects)
        {
            bool hit = hits is not null && hits.Contains(name);
            if (name == "floor" && !hit)
            {
                d.DrawBox(box, Color.FromArgb(170, 170, 175), 1);   // the ground: wires, so the stand stays visible
                continue;
            }
            d.DrawMeshShaded(mesh, hit ? HitMaterial : CellMaterial);
        }
        foreach (var (name, box) in scene.KeepOut)
        {
            bool hit = hits is not null && hits.Contains(name);
            d.DrawBox(box, hit ? Color.Red : KeepOutColor, hit ? 3 : 1);
        }
    }

    public static void DrawTcp(DisplayPipeline d, double[] q, double tcpZ, double units)
    {
        var tcp = UR10Kinematics.Forward(q) * Pose.Translation(0, 0, tcpZ);
        var o = new Point3d(tcp.X * units, tcp.Y * units, tcp.Z * units);
        double len = 0.06 * units;
        d.DrawPoint(o, PointStyle.RoundSimple, 5, TcpColor);
        d.DrawArrow(new Line(o, o + new Vector3d(tcp.R00, tcp.R10, tcp.R20) * len), Color.Red);
        d.DrawArrow(new Line(o, o + new Vector3d(tcp.R01, tcp.R11, tcp.R21) * len), Color.LimeGreen);
        d.DrawArrow(new Line(o, o + new Vector3d(tcp.R02, tcp.R12, tcp.R22) * len), Color.RoyalBlue);
    }

    /// <summary>Region that holds the arm (reach 1.6 m) and the cell, for the component's clipping box.</summary>
    public static BoundingBox Bounds(CellConfig? cell, IReadOnlyList<(string Name, BoundingBox Box)> extra, double units)
    {
        var b = new BoundingBox(-1.6 * units, -1.6 * units, -1.6 * units, 1.6 * units, 1.6 * units, 1.8 * units);
        if (cell is not null)
            foreach (var o in cell.Objects)
            {
                var (lo, hi) = o.ToMetres();
                b.Union(new BoundingBox(lo.X * units, lo.Y * units, lo.Z * units, hi.X * units, hi.Y * units, hi.Z * units));
            }
        foreach (var (_, box) in extra) b.Union(box);
        return b;
    }

    public static Plane ToPlane(in Pose p, double units) => new(
        new Point3d(p.X * units, p.Y * units, p.Z * units),
        new Vector3d(p.R00, p.R10, p.R20),
        new Vector3d(p.R01, p.R11, p.R21));

    static Transform ToTransform(in Pose p, double units)
    {
        var t = Transform.Identity;
        t.M00 = p.R00; t.M01 = p.R01; t.M02 = p.R02; t.M03 = p.X * units;
        t.M10 = p.R10; t.M11 = p.R11; t.M12 = p.R12; t.M13 = p.Y * units;
        t.M20 = p.R20; t.M21 = p.R21; t.M22 = p.R22; t.M23 = p.Z * units;
        return t;
    }

    static Mesh Moved(Mesh m, Transform t)
    {
        var copy = m.DuplicateMesh();
        copy.Transform(t);
        return copy;
    }

    static Mesh BoxMesh(V3 lo, V3 hi, Transform toWorld, double units)
    {
        var box = new BoundingBox(lo.X * units, lo.Y * units, lo.Z * units, hi.X * units, hi.Y * units, hi.Z * units);
        var m = Mesh.CreateFromBox(box, 1, 1, 1);
        m.Transform(toWorld);
        m.Normals.ComputeNormals();
        return m;
    }

    static Mesh Centered(V3 center, V3 axis, double length, double radius, double units) =>
        Cylinder(center - (length / 2) * axis, center + (length / 2) * axis, radius, units);

    static Mesh Cylinder(V3 a, V3 b, double radius, double units)
    {
        var pa = new Point3d(a.X * units, a.Y * units, a.Z * units);
        var pb = new Point3d(b.X * units, b.Y * units, b.Z * units);
        var axis = pb - pa;
        if (axis.Length < 1e-9) axis = Vector3d.ZAxis * 1e-3 * units;
        var plane = new Plane(pa, axis);
        var cyl = new Cylinder(new Circle(plane, radius * units), axis.Length);
        var m = Mesh.CreateFromCylinder(cyl, 1, 28, true, true);
        m.Normals.ComputeNormals();
        return m;
    }
}
