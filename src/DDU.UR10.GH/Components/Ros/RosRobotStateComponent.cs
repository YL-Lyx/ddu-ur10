using System.Diagnostics;
using System.Drawing;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Ros;
using DDU.UR10.GH.Bridge;
using DDU.UR10.GH.Components.Vision;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;

namespace DDU.UR10.GH.Components.Ros;

/// <summary>
/// ROS Robot State: the robot as ROS sees it (/joint_states), live. Joints, a Robots JointTarget, the TCP plane and the
/// EGH opening. Solves again when the robot moves, at most Rate times a second.
/// </summary>
public sealed class RosRobotStateComponent : GH_Component
{
    static readonly Guid Id = new("4ec5ab73-ad18-4f1d-ba33-029998ce7945");

    RosSession? subscribed;
    double rate = 10;
    long lastSolveTicks;
    double[]? lastJoints;
    double lastGripper = double.NaN;
    bool pending;

    public RosRobotStateComponent()
        : base("ROS Robot State", "State",
            "The robot as ROS sees it (/joint_states), live: joint angles, a Robots JointTarget, the TCP plane and the EGH opening.",
            DDU_UR10Info.Tab, RosInputs.Subcategory)
    {
    }

    public override Guid ComponentGuid => Id;
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override Bitmap Icon => RosIcons.State;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Connection", "Connection", "From ROS Connect.", GH_ParamAccess.item);
        p.AddGenericParameter("Tool", "Tool", "Robots tool for TCP and Target. Empty: the EGH (TCP 187.5 mm along the flange z).", GH_ParamAccess.item);
        p.AddNumberParameter("Rate", "Rate", "Solve again at most this many times a second while the robot moves (0: only when something else changes).",
            GH_ParamAccess.item, 10);
        p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddNumberParameter("Joints", "Joints", "Six joint angles, radians (base, shoulder, elbow, wrist 1, 2, 3).", GH_ParamAccess.list);
        p.AddGenericParameter("Target", "Target", "Robots JointTarget at these joints, with the tool.", GH_ParamAccess.item);
        p.AddPlaneParameter("TCP", "TCP", "TCP plane in the robot base frame (Rhino world), from the joints.", GH_ParamAccess.item);
        p.AddNumberParameter("Gripper", "Gripper", "EGH opening between the jaws, mm (from egh_finger_left_joint).", GH_ParamAccess.item);
        p.AddTextParameter("Info", "Info", "Rate and age of the joint states.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        lastSolveTicks = Stopwatch.GetTimestamp();
        IGH_Goo? connection = null, tool = null;
        da.GetData(0, ref connection);
        da.GetData(1, ref tool);
        da.GetData(2, ref rate);

        var session = connection is GH_RosConnection c ? c.Value : null;
        Subscribe(session);
        if (session is null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Connect ROS Connect's Connection output."); Message = "no ROS"; return; }

        var tcp = RosInputs.Tcp(tool, out object? robotsTool, out string? toolError);
        if (toolError is not null) { AddRuntimeMessage(GH_RuntimeMessageLevel.Error, toolError); return; }

        var js = session.LatestJoints;
        if (js is null || !js.TryGetArm(out double[] q))
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, session.IsReady ? "No /joint_states with the six UR joints yet." : $"ROS is not ready: {session.Status}");
            Message = session.IsReady ? "waiting" : "no ROS";
            return;
        }
        lastJoints = q;
        double finger = js.Get("egh_finger_left_joint") ?? double.NaN;
        lastGripper = double.IsNaN(finger) ? double.NaN : 2 * finger * 1000;

        da.SetDataList(0, q.Select(x => new GH_Number(x)));
        if (RobotsBridge.Current is { } robots) da.SetData(1, robots.MakeJointTarget((double[])q.Clone(), robotsTool, null, null));
        else AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Target needs Robots 2.x: " + RobotsBridge.Status);
        da.SetData(2, PoseConvert.ToPlane(UR10Kinematics.Forward(q) * tcp, RosInputs.Units));
        if (!double.IsNaN(lastGripper)) da.SetData(3, lastGripper);
        double age = session.JointsAge;
        da.SetData(4, $"{session.JointMessages} joint states received, newest {age:0.00} s ago; ROS {session.Profile.Name}, {session.Status}");
        Message = age < 1 ? "live" : $"{age:0} s old";
        if (!session.IsReady) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"ROS is not ready: {session.Status} (showing the last joint states)");
    }

    void Subscribe(RosSession? session)
    {
        if (session == subscribed) return;
        if (subscribed is not null) subscribed.JointsReceived -= OnJoints;
        subscribed = session;
        if (session is not null) session.JointsReceived += OnJoints;
    }

    void OnJoints()
    {
        var s = subscribed;
        if (s is null || pending || rate <= 0) return;
        if ((Stopwatch.GetTimestamp() - lastSolveTicks) / (double)Stopwatch.Frequency < 1 / rate) return;
        var js = s.LatestJoints;
        if (js is null || !js.TryGetArm(out double[] q)) return;
        double finger = js.Get("egh_finger_left_joint") ?? double.NaN;
        double gripper = double.IsNaN(finger) ? double.NaN : 2 * finger * 1000;
        bool moved = lastJoints is null || JointPath.MaxJointDelta(q, lastJoints) > 1e-5
                     || (double.IsNaN(gripper) != double.IsNaN(lastGripper)) || Math.Abs(gripper - lastGripper) > 0.01;
        if (!moved) return;
        pending = true;
        RhinoApp.InvokeOnUiThread((Action)(() =>
        {
            var doc = OnPingDocument();
            if (doc is null || !doc.Enabled || Locked) { pending = false; return; }
            doc.ScheduleSolution(1, _ =>
            {
                pending = false;
                ExpireSolution(false);
            });
        }));
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        Subscribe(null);
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) Subscribe(null);
        base.DocumentContextChanged(document, context);
    }
}
