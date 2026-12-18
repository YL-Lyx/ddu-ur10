using Rhino.Geometry;
using Robots;

namespace DDU.UR10.RobotsAdapter;

/// <summary>What the ROS 2 components read from Robots objects. Bound by RobotsBridge; signatures must match.</summary>
public static partial class RobotsAdapter
{
    /// <summary>The joints of a Robots JointTarget (radians, the controller's values), or null for anything else.</summary>
    public static double[]? JointsOf(object? value) =>
        Unwrap(value) is JointTarget target ? (double[])target.Joints.Clone() : null;

    /// <summary>
    /// The TCP plane of a Robots CartesianTarget in the robot base frame (its Frame applied) and its tool (null when the
    /// target has none of its own); null for anything else.
    /// </summary>
    public static (Plane Plane, object? Tool)? CartesianOf(object? value)
    {
        if (Unwrap(value) is not CartesianTarget target) return null;
        var plane = target.Plane;
        var frame = target.Frame?.Plane ?? Plane.WorldXY;
        if (!frame.Equals(Plane.WorldXY)) plane.Transform(Transform.PlaneToPlane(Plane.WorldXY, frame));
        object? tool = target.Tool is { } t && !ReferenceEquals(t, Tool.Default) ? t : null;
        return (plane, tool);
    }

    /// <summary>
    /// The joints of a Robots program sampled every <paramref name="step"/> seconds of its simulation (first and last
    /// pose included), as Robots' own Program Simulation moves them (zones included). The simulation is put back
    /// where it was.
    /// </summary>
    public static double[][] SampleProgram(object value, double step)
    {
        if (Unwrap(value) is not Program program) throw new ArgumentException("Connect a Robots program (Create Program).");
        if (program.Errors.Count > 0) throw new ArgumentException("The program has errors: " + string.Join(", ", program.Errors));
        if (!program.HasSimulation) throw new ArgumentException("The program has no simulation.");
        if (program.RobotSystem is not SystemUR) throw new ArgumentException("Connect a program for a UR robot system.");
        step = Math.Max(step, 0.005);
        double duration = program.Duration;
        double before = program.CurrentSimulationPose.CurrentTime;
        var samples = new List<double[]>();
        // A program shown by Program Simulation poses every robot mesh on each Animate (about 20 ms); only the
        // joints are needed here, so the meshes are left alone until the time is put back.
        var poser = program.MeshPoser;
        program.MeshPoser = null;
        try
        {
            int n = Math.Max(1, (int)Math.Ceiling(duration / step));
            if (n > 20000) throw new ArgumentException($"{n} samples: use a larger Step.");
            for (int i = 0; i <= n; i++)
            {
                program.Animate(Math.Min(i * step, duration), false);
                samples.Add((double[])program.CurrentSimulationPose.Kinematics[0].Joints.Clone());
            }
        }
        finally
        {
            program.MeshPoser = poser;
            program.Animate(before, false);
        }
        return [.. samples];
    }
}
