using System.Drawing;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Ros;
using DDU.UR10.GH.Bridge;
using DDU.UR10.GH.Components.Vision;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;

namespace DDU.UR10.GH.Components.Ros;

/// <summary>
/// ROS FK: where MoveIt puts the flange and the TCP for given joints, and how far that is from the plugin's own UR10
/// kinematics (Robots and UR Teleop use the same nominal model). A check that frames, TCP and units agree.
/// </summary>
public sealed class RosFkComponent : RosJobComponent
{
    protected override bool DependsOnScene => false;

    static readonly Guid Id = new("aba8fc68-8612-47ec-b108-733d4d099a79");

    sealed record Result(Pose[] Flanges, Pose Tcp, double[] DeltaMm, double[] DeltaDeg, Pose[] EghTcp);

    public RosFkComponent()
        : base("ROS FK", "FK",
            "Forward kinematics in MoveIt: flange and TCP planes for joint angles, and the difference to the plugin's own UR10 " +
            "kinematics (should be 0 mm).")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => RosIcons.Fk;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        ConnectionInput(p);
        p.AddGenericParameter("Joints", "Joints", "Six joint angles (radians) per pose, or Robots JointTargets.", GH_ParamAccess.list);
        p.AddGenericParameter("Tool", "Tool", "Robots tool for the TCP. Empty: the EGH (187.5 mm along the flange z).", GH_ParamAccess.item);
        p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddPlaneParameter("TCP", "TCP", "TCP planes (robot base frame = Rhino world).", GH_ParamAccess.list);
        p.AddPlaneParameter("Flange", "Flange", "Flange (tool0) planes.", GH_ParamAccess.list);
        p.AddNumberParameter("Delta", "Delta", "Distance between MoveIt's flange and the plugin's own FK, mm.", GH_ParamAccess.list);
        p.AddTextParameter("Info", "Info", "Largest differences, and egh_tcp against flange + TCP.", GH_ParamAccess.item);
    }

    protected override RosJob? Prepare(IGH_DataAccess da, RosSession session)
    {
        var items = new List<IGH_Goo>();
        IGH_Goo? tool = null;
        da.GetDataList(1, items);
        da.GetData(2, ref tool);
        var sets = RosInputs.JointSets(items, out string? error);
        if (error is not null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error); return null; }
        if (sets.Count == 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No joints."); return null; }
        var tcp = RosInputs.Tcp(tool, out _, out string? toolError);
        if (toolError is not null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, toolError); return null; }

        string key = string.Join("/", sets.Select(RosInputs.Joints)) + "|" + string.Join(",", tcp.ToUrPose().Select(v => v.ToString("R")));
        return new RosJob(key, async ct =>
        {
            var flanges = new Pose[sets.Count];
            var egh = new Pose[sets.Count];
            var dmm = new double[sets.Count];
            var ddeg = new double[sets.Count];
            for (int i = 0; i < sets.Count; i++)
            {
                var poses = await session.FkAsync(sets[i], [MoveIt.FlangeLink, MoveIt.GripperTcpLink], ct).ConfigureAwait(false);
                flanges[i] = poses[0];
                egh[i] = poses[1];
                var (d, a) = RosGeometry.Difference(poses[0], UR10Kinematics.Forward(sets[i]));
                dmm[i] = d * 1000;
                ddeg[i] = a * 180 / Math.PI;
            }
            return new Result(flanges, tcp, dmm, ddeg, egh);
        });
    }

    protected override void Output(IGH_DataAccess da, object result)
    {
        var r = (Result)result;
        double u = RosInputs.Units;
        da.SetDataList(0, r.Flanges.Select(f => new GH_Plane(PoseConvert.ToPlane(f * r.Tcp, u))));
        da.SetDataList(1, r.Flanges.Select(f => new GH_Plane(PoseConvert.ToPlane(f, u))));
        da.SetDataList(2, r.DeltaMm.Select(d => new GH_Number(d)));
        double egh = r.Flanges.Zip(r.EghTcp, (f, e) => RosGeometry.Difference(f * RosInputs.DefaultTcp, e).Distance * 1000).Max();
        da.SetData(3, $"{r.Flanges.Length} poses. MoveIt vs plugin FK: up to {r.DeltaMm.Max():0.000} mm, {r.DeltaDeg.Max():0.0000}°. " +
                      $"egh_tcp vs flange + 187.5 mm: up to {egh:0.000} mm.");
        if (r.DeltaMm.Max() > 1)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"MoveIt and the plugin disagree by {r.DeltaMm.Max():0.0} mm: check the robot model in DDU-UR10-ROS2.");
    }
}

/// <summary>
/// ROS IK: joint angles for TCP targets, from MoveIt, optionally without collisions with the planning scene (ROS Scene).
/// Each target starts from the solution of the one before, so a list of targets stays on one arm configuration. For a
/// parallel gripper, Flip also tries the target turned by 180° about the TCP z and keeps the closer solution.
/// </summary>
public sealed class RosIkComponent : RosJobComponent
{
    static readonly Guid Id = new("c88275fd-5f31-4957-9384-408455f19291");

    sealed record Result(double[]?[] Joints, string[] Errors, bool[] Flipped, object?[] Tools);

    public RosIkComponent()
        : base("ROS IK", "IK",
            "Inverse kinematics in MoveIt: joint angles for TCP planes or Robots Cartesian targets, avoiding the planning scene " +
            "(ROS Scene) and the robot itself. Each target starts from the previous solution.")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override Bitmap Icon => RosIcons.Ik;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        ConnectionInput(p);
        p.AddGenericParameter("Target", "Target", "TCP planes (robot base frame = Rhino world) or Robots Cartesian targets.", GH_ParamAccess.list);
        p.AddGenericParameter("Seed", "Seed", "Joints to start from (six radians or a JointTarget). Empty: the robot's current joints.", GH_ParamAccess.list);
        p.AddGenericParameter("Tool", "Tool", "Robots tool whose TCP the targets are for. Empty: the EGH (187.5 mm along the flange z).", GH_ParamAccess.item);
        p.AddBooleanParameter("Collisions", "Collisions", "True: only solutions free of collisions with the scene and the robot itself.", GH_ParamAccess.item, true);
        p.AddBooleanParameter("Flip", "Flip", "Also try each target turned 180° about the TCP z (a parallel gripper grips the same either way); keep the closer solution.",
            GH_ParamAccess.item, false);
        p[2].Optional = true;
        p[3].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Target", "Target", "Robots JointTargets (null where there is no solution).", GH_ParamAccess.list);
        p.AddNumberParameter("Joints", "Joints", "Six joint angles per target, one branch each (empty branch: no solution).", GH_ParamAccess.tree);
        p.AddBooleanParameter("Valid", "Valid", "True where a solution was found.", GH_ParamAccess.list);
        p.AddTextParameter("Error", "Error", "Why there is no solution (empty where there is one).", GH_ParamAccess.list);
    }

    protected override string Working => "solving";

    protected override RosJob? Prepare(IGH_DataAccess da, RosSession session)
    {
        var targetItems = new List<IGH_Goo>();
        var seedItems = new List<IGH_Goo>();
        IGH_Goo? tool = null;
        bool collisions = true, flip = false;
        da.GetDataList(1, targetItems);
        da.GetDataList(2, seedItems);
        da.GetData(3, ref tool);
        da.GetData(4, ref collisions);
        da.GetData(5, ref flip);

        var targets = RosInputs.Targets(targetItems, out string? error);
        if (error is not null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error); return null; }
        if (targets.Count == 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No targets."); return null; }
        var tcp = RosInputs.Tcp(tool, out object? robotsTool, out string? toolError);
        if (toolError is not null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, toolError); return null; }
        var seed = Seed(seedItems, session);
        if (seed is null) return null;

        // A Cartesian target's own tool wins for that target.
        var robots = RobotsBridge.Current;
        var perTarget = targets.Select(t => t.Tool is null ? (Tcp: tcp, Tool: robotsTool)
            : (Tcp: PoseConvert.ToPose(robots!.ToolInfo(t.Tool).Tcp, RosInputs.Units), Tool: t.Tool)).ToArray();

        string key = string.Join("/", targets.Select((t, i) => Key(t.Tcp) + "@" + Key(perTarget[i].Tcp))) +
                     $"|{RosInputs.Joints(seed)}|{collisions}|{flip}";
        return new RosJob(key, async ct =>
        {
            var joints = new double[]?[targets.Count];
            var errors = new string[targets.Count];
            var flipped = new bool[targets.Count];
            double[] from = seed;
            for (int i = 0; i < targets.Count; i++)
            {
                var flange = targets[i].Tcp * perTarget[i].Tcp.Inverse();
                var a = await session.IkAsync(flange, from, collisions, 0.2, ct).ConfigureAwait(false);
                IkSolution? b = null;
                if (flip)
                {
                    var turned = targets[i].Tcp * new Pose(-1, 0, 0, 0, -1, 0, 0, 0, 1, 0, 0, 0) * perTarget[i].Tcp.Inverse();
                    b = await session.IkAsync(turned, from, collisions, 0.2, ct).ConfigureAwait(false);
                }
                bool useB = b?.Joints is not null && (a.Joints is null || JointPath.MaxJointDelta(b.Joints, from) < JointPath.MaxJointDelta(a.Joints, from));
                var best = useB ? b! : a;
                joints[i] = best.Joints;
                flipped[i] = useB;
                errors[i] = best.Joints is null ? best.Result.Message : "";
                if (best.Joints is not null) from = best.Joints;
            }
            return new Result(joints, errors, flipped, perTarget.Select(t => t.Tool).ToArray());
        });
    }

    internal static string Key(in Pose p) => string.Join(",", p.ToUrPose().Select(v => Math.Round(v, 9).ToString("R")));

    /// <summary>Seed joints from the input or the robot's current joints; null after a runtime message.</summary>
    internal double[]? Seed(List<IGH_Goo> items, RosSession session)
    {
        if (items.Count == 0)
        {
            var current = RosInputs.CurrentJoints(session);
            if (current is null) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No /joint_states yet to start from; connect a Seed.");
            return current;
        }
        var sets = RosInputs.JointSets(items, out string? error);
        if (error is not null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Seed: " + error); return null; }
        if (sets.Count != 1) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Seed: one set of six joints."); return null; }
        return sets[0];
    }

    protected override void Output(IGH_DataAccess da, object result)
    {
        var r = (Result)result;
        var robots = RobotsBridge.Current;
        da.SetDataList(0, r.Joints.Select((q, i) => q is null || robots is null ? null : robots.MakeJointTarget((double[])q.Clone(), r.Tools[i], null, null)));
        var tree = new GH_Structure<GH_Number>();
        var basePath = da.ParameterTargetPath(1);
        for (int i = 0; i < r.Joints.Length; i++)
        {
            var path = basePath.AppendElement(i);
            tree.EnsurePath(path);
            if (r.Joints[i] is { } q) tree.AppendRange(q.Select(x => new GH_Number(x)), path);
        }
        da.SetDataTree(1, tree);
        da.SetDataList(2, r.Joints.Select(q => new GH_Boolean(q is not null)));
        da.SetDataList(3, r.Errors.Select(e => new GH_String(e)));
        int failed = r.Joints.Count(q => q is null);
        if (failed > 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"{failed} of {r.Joints.Length} targets have no solution: {r.Errors.First(e => e.Length > 0)}");
        if (robots is null) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Target needs Robots 2.x: " + RobotsBridge.Status);
        int flips = r.Flipped.Count(f => f);
        if (flips > 0) Message += $", {flips} flipped";
    }
}
