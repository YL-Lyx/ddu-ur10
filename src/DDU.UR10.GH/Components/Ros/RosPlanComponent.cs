using System.Drawing;
using System.Text;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Ros;
using DDU.UR10.GH.Bridge;
using DDU.UR10.GH.Components.Vision;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Components.Ros;

/// <summary>
/// ROS Plan: a collision-free path from the start through every goal, found by MoveIt (OMPL by default; Pilz PTP/LIN,
/// CHOMP or STOMP on request), returned as Robots JointTargets for Create Program. A goal plane is first solved with
/// IK (closest to the previous pose, collision-free). The dense path is reduced to the fewest joint targets whose
/// straight joint moves (a UR movej) stay within Tolerance of it; check the final program with ROS Check.
/// </summary>
public sealed class RosPlanComponent : RosJobComponent
{
    static readonly Guid Id = new("bcea5496-58e2-4a19-8e5b-8cb68db16506");

    sealed record Segment(double[][] Points, int[] Kept, int Added, double Duration, double PlanningTime, bool Linear, int Tries);
    sealed record Result(Segment[] Segments, Pose Tcp, object? Tool, string Planner);

    public RosPlanComponent()
        : base("ROS Plan", "Plan",
            "Collision-free path from the start through the goals, planned by MoveIt, as Robots JointTargets for Create Program. " +
            "Goals: planes, Robots targets or joints. Planner: OMPL (default), PTP, LIN, CHOMP or STOMP.")
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.tertiary;
    protected override Bitmap Icon => RosIcons.Plan;
    protected override string Working => "planning";

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        ConnectionInput(p);
        p.AddGenericParameter("Start", "Start", "Joints to start from (six radians or a JointTarget). Empty: the robot's current joints.", GH_ParamAccess.list);
        p.AddGenericParameter("Goals", "Goals", "Goals in order: TCP planes, Robots Cartesian or Joint targets, or six joint angles each.", GH_ParamAccess.list);
        p.AddTextParameter("Planner", "Planner", "OMPL (default, finds a way around obstacles), PTP or LIN (Pilz, straight in joints / in space), CHOMP, STOMP.",
            GH_ParamAccess.item, "OMPL");
        p.AddNumberParameter("Time", "Time", "Planning time per segment, seconds.", GH_ParamAccess.item, 5);
        p.AddGenericParameter("Tool", "Tool", "Robots tool whose TCP the goal planes are for. Empty: the EGH (187.5 mm).", GH_ParamAccess.item);
        p.AddNumberParameter("Tolerance", "Tolerance", "How far (radians, in joint space) the joint targets may leave MoveIt's path.", GH_ParamAccess.item, 0.01);
        p[1].Optional = true;
        p[5].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Targets", "Targets", "Robots targets along the path (start included), for Create Program: JointTargets, " +
            "and a linear Cartesian target at the end of each LIN segment.", GH_ParamAccess.list);
        p.AddNumberParameter("Joints", "Joints", "Every point of MoveIt's path (radians), one branch each.", GH_ParamAccess.tree);
        p.AddCurveParameter("Path", "Path", "The TCP along MoveIt's path.", GH_ParamAccess.item);
        p.AddTextParameter("Info", "Info", "Planner, points, times.", GH_ParamAccess.item);
    }

    /// <summary>(pipeline_id, planner_id) for the Planner input.</summary>
    internal static (string Pipeline, string Planner)? Planner(string text) => text.Trim().ToUpperInvariant() switch
    {
        "" or "OMPL" or "RRTCONNECT" => ("ompl", ""),
        "PTP" or "PILZ" => ("pilz_industrial_motion_planner", "PTP"),
        "LIN" => ("pilz_industrial_motion_planner", "LIN"),
        "CHOMP" => ("chomp", "CHOMP"),
        "STOMP" => ("stomp", "STOMP"),
        _ when text.Contains('/') => (text.Split('/', 2)[0].Trim(), text.Split('/', 2)[1].Trim()),
        _ => null,
    };

    protected override RosJob? Prepare(IGH_DataAccess da, RosSession session)
    {
        var startItems = new List<IGH_Goo>();
        var goalItems = new List<IGH_Goo>();
        string plannerText = "OMPL";
        double time = 5, tolerance = 0.01;
        IGH_Goo? tool = null;
        da.GetDataList(1, startItems);
        da.GetDataList(2, goalItems);
        da.GetData(3, ref plannerText);
        da.GetData(4, ref time);
        da.GetData(5, ref tool);
        da.GetData(6, ref tolerance);

        if (Planner(plannerText) is not { } planner)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Planner '{plannerText}': use OMPL, PTP, LIN, CHOMP, STOMP or pipeline/planner.");
            return null;
        }
        if (time <= 0 || time > 120) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Time: 0–120 s."); return null; }
        tolerance = Math.Clamp(tolerance, 1e-4, 0.5);
        var tcp = RosInputs.Tcp(tool, out object? robotsTool, out string? toolError);
        if (toolError is not null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, toolError); return null; }

        double[]? start;
        if (startItems.Count == 0)
        {
            start = RosInputs.CurrentJoints(session);
            if (start is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No /joint_states yet to start from; connect a Start."); return null; }
        }
        else
        {
            var s = RosInputs.JointSets(startItems, out string? error);
            if (error is not null || s.Count != 1) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Start: " + (error ?? "one set of six joints.")); return null; }
            start = s[0];
        }

        // Goals: joints stay joints; planes and Cartesian targets are solved with IK when the plan runs.
        var goals = new List<(double[]? Joints, Pose? Flange)>();
        var robots = RobotsBridge.Current;
        double u = RosInputs.Units;
        var numbers = new List<IGH_Goo>();
        foreach (var item in goalItems)
        {
            if (item is null) continue;
            if (item is GH_Number or GH_Integer or GH_String) { numbers.Add(item); continue; }
            FlushNumbers();
            if (robots?.JointsOf(item) is { Length: 6 } q) { goals.Add((q, null)); continue; }
            var t = RosInputs.Targets([item], out string? error);
            if (error is not null || t.Count != 1) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Goals: " + (error ?? "?")); return null; }
            var goalTcp = t[0].Tool is null ? tcp : PoseConvert.ToPose(robots!.ToolInfo(t[0].Tool).Tcp, u);
            goals.Add((null, t[0].Tcp * goalTcp.Inverse()));
        }
        FlushNumbers();
        if (goals.Count == 0) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No goals."); return null; }

        string key = $"{RosInputs.Joints(start)}|" + string.Join("/", goals.Select(g => g.Joints is { } j ? RosInputs.Joints(j) : RosIkComponent.Key(g.Flange!.Value))) +
                     $"|{planner}|{time:R}|{tolerance:R}|{RosIkComponent.Key(tcp)}";
        string plannerName = planner.Planner.Length > 0 ? planner.Planner : planner.Pipeline.ToUpperInvariant();
        return new RosJob(key, async ct =>
        {
            var segments = new List<Segment>();
            double[] from = start;
            for (int i = 0; i < goals.Count; i++)
            {
                double[] goal;
                if (goals[i].Joints is { } j) goal = j;
                else
                {
                    var ik = await session.IkAsync(goals[i].Flange!.Value, from, true, 0.2, ct).ConfigureAwait(false);
                    goal = ik.Joints ?? throw new RosException($"goal {i}: {ik.Result.Message}");
                }
                // OMPL and STOMP are random: now and then MoveIt's final check of the path finds a contact the planner's
                // coarser checks missed, and the next try is fine. Pilz and CHOMP give the same answer every time.
                int tries = planner.Pipeline is "ompl" or "stomp" ? 3 : 1, attempt = 0;
                PlannedPath path;
                do path = await session.PlanAsync(from, goal, planner.Pipeline, planner.Planner, time, ct: ct).ConfigureAwait(false);
                while (!path.Result.Success && ++attempt < tries);
                if (!path.Result.Success)
                    throw new RosException($"goal {i} ({plannerName}): {path.Result.Message}" + (tries > 1 ? $" ({tries} tries)" : "") + Hint(planner.Planner));
                bool linear = planner.Planner == "LIN";
                // A straight line is the controller's own MoveL: only its end is a target. Other paths: joint targets,
                // fewer than MoveIt's points, but never a straight joint move that MoveIt finds in collision.
                var (kept, added) = linear
                    ? ([0, path.Points.Length - 1], 0)
                    : await JointPath.SimplifyCheckedAsync(path.Points, tolerance,
                        async (q, c) => [.. (await session.CheckManyAsync(q, c).ConfigureAwait(false)).Select(v => v.Valid)], ct).ConfigureAwait(false);
                segments.Add(new Segment(path.Points, kept, added, path.Duration, path.PlanningTime, linear, attempt + 1));
                from = path.Points[^1];
            }
            return new Result([.. segments], tcp, robotsTool, plannerName);
        });

        void FlushNumbers()
        {
            if (numbers.Count == 0) return;
            var sets = RosInputs.JointSets(numbers, out string? error);
            if (error is not null) throw new ArgumentException("Goals: " + error);
            goals.AddRange(sets.Select(s => ((double[]?)s, (Pose?)null)));
            numbers.Clear();
        }
    }

    protected override void Output(IGH_DataAccess da, object result)
    {
        var r = (Result)result;
        var robots = RobotsBridge.Current;
        double u = RosInputs.Units;

        // Kept points of every segment; a segment's first point is the previous one's last. The end of a LIN segment
        // becomes a linear Cartesian target (the controller's MoveL draws the line MoveIt checked).
        var kept = new List<(double[] Q, bool Linear)>();
        for (int s = 0; s < r.Segments.Length; s++)
            foreach (int k in r.Segments[s].Kept)
                if (s == 0 || k > 0) kept.Add((r.Segments[s].Points[k], r.Segments[s].Linear && k > 0));
        if (robots is not null)
            da.SetDataList(0, kept.Select(t => t.Linear
                ? robots.MakeCartesianTarget(PoseConvert.ToPlane(UR10Kinematics.Forward(t.Q) * r.Tcp, u), r.Tool, null, null, linear: true)
                : robots.MakeJointTarget((double[])t.Q.Clone(), r.Tool, null, null)));
        else AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Targets need Robots 2.x: " + RobotsBridge.Status);

        var all = r.Segments.SelectMany((seg, s) => seg.Points.Where((_, k) => s == 0 || k > 0)).ToList();
        var tree = new GH_Structure<GH_Number>();
        var basePath = da.ParameterTargetPath(1);
        for (int i = 0; i < all.Count; i++) tree.AppendRange(all[i].Select(x => new GH_Number(x)), basePath.AppendElement(i));
        da.SetDataTree(1, tree);
        var points = all.Select(q => (UR10Kinematics.Forward(q) * r.Tcp) is var p ? new Point3d(p.X * u, p.Y * u, p.Z * u) : default).ToList();
        if (points.Count >= 2) da.SetData(2, new Polyline(points).ToNurbsCurve());

        var info = new StringBuilder();
        info.AppendLine($"{r.Planner}: {r.Segments.Length} segment(s), {all.Count} path points, {kept.Count} joint targets.");
        for (int s = 0; s < r.Segments.Length; s++)
            info.AppendLine($"Segment {s}: {r.Segments[s].Points.Length} points → {r.Segments[s].Kept.Length} kept" +
                            (r.Segments[s].Added > 0 ? $" ({r.Segments[s].Added} of them so that no straight joint move collides)" : "") +
                            $"; planned in {r.Segments[s].PlanningTime:0.00} s" + (r.Segments[s].Tries > 1 ? $" (try {r.Segments[s].Tries})" : "") + "; " +
                            $"MoveIt's timing at 10 % speed {r.Segments[s].Duration:0.0} s (Robots uses its own speeds).");
        da.SetData(3, info.ToString().TrimEnd());
        Message = $"{kept.Count} targets";
    }

    /// <summary>What to do when a planner that does not search finds no path.</summary>
    static string Hint(string planner) => planner.ToUpperInvariant() switch
    {
        "PTP" => ". PTP turns every joint straight to the goal and does not go round obstacles; OMPL does.",
        "LIN" => ". LIN moves the TCP on a straight line: it does not go round obstacles, and it fails near singular poses " +
                 "such as the straight-up start pose. Reach the line's start with OMPL or PTP.",
        "CIRC" => ". CIRC needs a constraint point, which ROS Plan does not send.",
        "CHOMP" => ". CHOMP only bends the straight joint move and often finds no way round larger obstacles; OMPL does.",
        _ => "",
    };
}
