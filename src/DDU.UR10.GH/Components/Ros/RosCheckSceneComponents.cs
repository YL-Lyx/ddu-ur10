using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Ros;
using DDU.UR10.GH.Bridge;
using DDU.UR10.GH.Components.Vision;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Ros;

/// <summary>
/// ROS Check: MoveIt's full check of robot poses: the robot against itself (links, gripper), against the planning
/// scene (ROS Scene) and its joint limits. Takes joint sets, Robots JointTargets, or a whole Robots program, which it
/// samples along Robots' own simulation (zones included).
/// </summary>
public sealed class RosCheckComponent : RosJobComponent
{
    static readonly Guid Id = new("90983341-1171-433a-a240-8a65e5488126");

    sealed record Result(StateValidity[] States, int Samples, bool FromProgram);

    public RosCheckComponent()
        : base("ROS Check", "Check",
            "MoveIt checks robot poses for collisions (robot itself, gripper, ROS Scene objects) and joint limits. Joints, " +
            "Robots JointTargets, or a Robots program sampled every Step seconds of its simulation.")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.tertiary;
    protected override Bitmap Icon => RosIcons.Check;
    protected override string Working => "checking";

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        ConnectionInput(p);
        p.AddGenericParameter("Poses", "Poses", "Six joint angles (radians) per pose, Robots JointTargets, or a Robots program.", GH_ParamAccess.list);
        p.AddNumberParameter("Step", "Step", "For a program: check every this many seconds of its simulation.", GH_ParamAccess.item, 0.1);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddBooleanParameter("Valid", "Valid", "Per pose: true when free of collisions and within the joint limits.", GH_ParamAccess.list);
        p.AddIntegerParameter("First Invalid", "First", "Index of the first invalid pose, -1 when all are valid.", GH_ParamAccess.item);
        p.AddTextParameter("Contacts", "Contacts", "Per pose: the bodies that touch (empty when valid).", GH_ParamAccess.list);
        p.AddPointParameter("Points", "Points", "Where they touch (robot base frame = Rhino world).", GH_ParamAccess.list);
        p.AddNumberParameter("Joints", "Joints", "The checked poses (radians), one branch each; for a program, the samples.", GH_ParamAccess.tree);
    }

    List<double[]> checkedPoses = [];
    sealed record Samples(double Step, List<double[]> Poses);
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Samples> sampled = [];

    protected override RosJob? Prepare(IGH_DataAccess da, RosSession session)
    {
        var items = new List<IGH_Goo>();
        double step = 0.1;
        da.GetDataList(1, items);
        da.GetData(2, ref step);

        var programs = items.Where(i => i?.GetType().Name == "GH_Program").ToList();
        List<double[]> poses;
        bool fromProgram = programs.Count > 0;
        if (fromProgram)
        {
            if (programs.Count != 1 || items.Count != 1) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Poses: one Robots program, or joints, not both."); return null; }
            var robots = RobotsBridge.Current;
            if (robots is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "A program needs Robots 2.x: " + RobotsBridge.Status); return null; }
            // Sampling runs Robots' simulation (milliseconds per sample): once per program and step. A Robots program
            // never changes; Create Program makes a new one.
            object program = programs[0].ScriptVariable();
            if (!sampled.TryGetValue(program, out var cached) || cached.Step != step)
            {
                cached = new Samples(step, [.. robots.SampleProgram(programs[0], step)]);
                sampled.AddOrUpdate(program, cached);
            }
            poses = cached.Poses;
        }
        else
        {
            poses = RosInputs.JointSets(items, out string? error);
            if (error is not null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error); return null; }
        }
        if (poses.Count == 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Nothing to check."); return null; }
        checkedPoses = poses;

        string key = Hash(string.Join("/", poses.Select(RosInputs.Joints)));
        return new RosJob(key, async ct => new Result(await session.CheckManyAsync(poses, ct).ConfigureAwait(false), poses.Count, fromProgram));
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    protected override void Output(IGH_DataAccess da, object result)
    {
        var r = (Result)result;
        double u = RosInputs.Units;
        da.SetDataList(0, r.States.Select(s => new GH_Boolean(s.Valid)));
        int first = Array.FindIndex(r.States, s => !s.Valid);
        da.SetData(1, first);
        da.SetDataList(2, r.States.Select(s => new GH_String(s.Valid ? "" :
            string.Join("; ", s.Contacts.Select(c => c.ToString()).Distinct().Concat(s.Problems)))));
        da.SetDataList(3, r.States.SelectMany(s => s.Contacts).Select(c => new GH_Point(new Point3d(c.X * u, c.Y * u, c.Z * u))));
        var tree = new Grasshopper.Kernel.Data.GH_Structure<GH_Number>();
        var basePath = da.ParameterTargetPath(4);
        if (checkedPoses.Count == r.States.Length)
            for (int i = 0; i < checkedPoses.Count; i++) tree.AppendRange(checkedPoses[i].Select(x => new GH_Number(x)), basePath.AppendElement(i));
        da.SetDataTree(4, tree);
        int invalid = r.States.Count(s => !s.Valid);
        Message = invalid == 0 ? $"{r.States.Length} valid" : $"{invalid} of {r.States.Length} invalid";
        if (invalid > 0)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"Pose {first}{(r.FromProgram ? " (program sample)" : "")}: " +
                string.Join("; ", r.States[first].Contacts.Select(c => c.ToString()).Distinct().Concat(r.States[first].Problems)));
    }
}

/// <summary>
/// ROS Scene: puts Rhino geometry into MoveIt's planning scene as collision objects (meshes, Breps, boxes), so ROS IK,
/// ROS Check and ROS Plan keep the robot away from it. Sends again only when the geometry changes; removes its objects
/// when emptied or deleted, or when the document closes. The geometry is in the robot base frame (Rhino world),
/// document units.
/// </summary>
public sealed class RosSceneComponent : RosJobComponent
{
    static readonly Guid Id = new("03c118c2-c4e5-404a-aad4-74a279679ad4");

    sealed record Result(string[] Ids, int Triangles, int Boxes);

    // What this component has put into which MoveIt (session + generation), so it can take it out again.
    RosSession? sentTo;
    int sentGeneration;
    string[] sent = [];

    public RosSceneComponent()
        : base("ROS Scene", "Scene",
            "Puts Rhino geometry (meshes, Breps, boxes) into MoveIt's planning scene as obstacles for ROS IK, ROS Check and " +
            "ROS Plan. Robot base frame = Rhino world. Removes them again when emptied or deleted.")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.tertiary;
    protected override Bitmap Icon => RosIcons.Scene;
    protected override string Working => "sending";

    protected override bool DependsOnScene => false;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        ConnectionInput(p);
        p.AddGenericParameter("Geometry", "Geometry", "Obstacles: meshes, Breps, surfaces, extrusions, boxes (e.g. UR Cell's Objects).", GH_ParamAccess.list);
        p.AddTextParameter("Names", "Names", "One name per object (optional).", GH_ParamAccess.list);
        p[1].Optional = true;
        p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddTextParameter("Objects", "Objects", "Names of the objects in MoveIt's scene.", GH_ParamAccess.list);
        p.AddTextParameter("Info", "Info", "How much was sent.", GH_ParamAccess.item);
    }

    string Prefix => "gh_" + InstanceGuid.ToString("N")[..8] + "_";

    protected override RosJob? Prepare(IGH_DataAccess da, RosSession session)
    {
        var items = new List<IGH_Goo>();
        var names = new List<string>();
        da.GetDataList(1, items);
        da.GetDataList(2, names);
        if (da.Iteration > 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "ROS Scene takes one list of geometry, not a tree: flatten it."); return null; }

        double u = RosInputs.Units;
        var objects = new List<RosCollisionObject>();
        var used = new HashSet<string>();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is null) continue;
            string name = Sanitize(i < names.Count && !string.IsNullOrWhiteSpace(names[i]) ? names[i] : $"object_{i}");
            string id = Prefix + name;
            for (int n = 2; !used.Add(id); n++) id = Prefix + name + "_" + n;
            var obj = Convert(id, items[i], u, out string? error);
            if (obj is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Geometry {i}: {error}"); return null; }
            objects.Add(obj);
        }
        int triangles = objects.Sum(o => o.TriangleCount);
        if (triangles > 200_000) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"{triangles} triangles: too many for the planning scene; use simpler meshes or boxes."); return null; }

        var remove = session == sentTo && session.Generation == sentGeneration ? sent : [];
        string key = Hash(objects);
        return new RosJob(key, async ct =>
        {
            var ids = objects.Select(o => o.Id).ToHashSet();
            bool ok = await session.ApplySceneAsync(remove.Where(id => !ids.Contains(id)), objects, ct).ConfigureAwait(false);
            if (!ok) throw new RosException("MoveIt did not apply the scene (see the DDU-UR10-ROS2 log)");
            return new Result([.. ids], triangles, objects.Sum(o => o.Boxes.Length));
        });
    }

    protected override void Output(IGH_DataAccess da, object result)
    {
        var r = (Result)result;
        IGH_Goo? connection = null;
        da.GetData(0, ref connection);
        if (connection is GH_RosConnection c && c.Value is { } s)
        {
            sentTo = s;
            sentGeneration = s.Generation;
            sent = r.Ids;
        }
        da.SetDataList(0, r.Ids.Select(id => id[Prefix.Length..]));
        da.SetData(1, $"{r.Ids.Length} objects in MoveIt's scene: {r.Triangles} triangles, {r.Boxes} boxes.");
        Message = $"{r.Ids.Length} objects";
    }

    static string Sanitize(string name)
    {
        var b = new StringBuilder();
        foreach (char ch in name.Trim()) b.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        return b.Length == 0 ? "object" : b.ToString();
    }

    static string Hash(List<RosCollisionObject> objects)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var o in objects)
        {
            sha.AppendData(Encoding.UTF8.GetBytes(o.Id));
            sha.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(o.Vertices.AsSpan()));
            sha.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(o.Triangles.AsSpan()));
            foreach (var b in o.Boxes)
                sha.AppendData(Encoding.UTF8.GetBytes($"{b.SizeX:R},{b.SizeY:R},{b.SizeZ:R},{string.Join(",", b.Centre.ToUrPose())}"));
        }
        return System.Convert.ToHexString(sha.GetHashAndReset())[..16];
    }

    /// <summary>A collision object in metres; null with <paramref name="error"/> for geometry that cannot be one.</summary>
    internal static RosCollisionObject? Convert(string id, IGH_Goo item, double unitsPerMetre, out string? error)
    {
        error = null;
        double m = 1 / unitsPerMetre;
        if (item is GH_Box box)
        {
            var b = box.Value;
            if (!b.IsValid) { error = "invalid box"; return null; }
            var centre = new Plane(b.Center, b.Plane.XAxis, b.Plane.YAxis);
            return new RosCollisionObject(id, [], [], [new RosBox(b.X.Length * m, b.Y.Length * m, b.Z.Length * m, PoseConvert.ToPose(centre, unitsPerMetre))]);
        }
        Mesh? mesh = null;
        switch (item)
        {
            case GH_Mesh gm:
                mesh = gm.Value?.DuplicateMesh();
                break;
            default:
                Brep? brep = null;
                if (item is GH_Brep gb) brep = gb.Value;
                else if (item is GH_Surface gs) brep = gs.Value;
                else if (item.CastTo(out Brep cast)) brep = cast;
                if (brep is null) { error = $"{item.TypeName} cannot be an obstacle (use meshes, Breps or boxes)."; return null; }
                var parts = Mesh.CreateFromBrep(brep, MeshingParameters.FastRenderMesh);
                if (parts is null || parts.Length == 0) { error = "the Brep did not mesh"; return null; }
                mesh = new Mesh();
                mesh.Append(parts);
                break;
        }
        if (mesh is null || !mesh.IsValid || mesh.Faces.Count == 0) { error = "empty or invalid mesh"; return null; }
        mesh.Faces.ConvertQuadsToTriangles();
        var vertices = new double[mesh.Vertices.Count * 3];
        for (int i = 0; i < mesh.Vertices.Count; i++)
        {
            var v = mesh.Vertices.Point3dAt(i);
            vertices[3 * i] = v.X * m;
            vertices[3 * i + 1] = v.Y * m;
            vertices[3 * i + 2] = v.Z * m;
        }
        var triangles = new int[mesh.Faces.Count * 3];
        for (int i = 0; i < mesh.Faces.Count; i++)
        {
            var f = mesh.Faces[i];
            triangles[3 * i] = f.A;
            triangles[3 * i + 1] = f.B;
            triangles[3 * i + 2] = f.C;
        }
        return new RosCollisionObject(id, vertices, triangles, []);
    }

    void RemoveAll()
    {
        var s = sentTo;
        var ids = sent;
        sentTo = null;
        sent = [];
        if (s is null || ids.Length == 0 || !s.IsReady || s.Generation != sentGeneration) return;
        _ = Task.Run(async () =>
        {
            try { await s.ApplySceneAsync(ids, []).ConfigureAwait(false); }
            catch (Exception) { /* MoveIt gone: its scene went with it */ }
        });
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        RemoveAll();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) RemoveAll();
        base.DocumentContextChanged(document, context);
    }
}
