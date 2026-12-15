using System.Runtime.CompilerServices;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using Robots;
using Robots.Commands;
using Robots.Grasshopper;

namespace DDU.UR10.RobotsAdapter;

// DDU EGH 80 with AUB inserts. Calibrate from the contact faces, not the file names or jaw travel.
internal sealed class EghGeometry
{
    internal const double MaxGap = 78;
    static readonly ConditionalWeakTable<Mesh, EghGeometry> Cache = new();
    readonly Mesh body, negative, positive;
    readonly Vector3d axis;
    readonly double referenceGap;
    internal double Gap { get; }
    // Closed inserts touch, so splitting the combined mesh again can join the two pads.
    EghGeometry(EghGeometry original, double gap)
    {
        body = original.body;
        negative = original.negative;
        positive = original.positive;
        axis = original.axis;
        referenceGap = original.referenceGap;
        Gap = gap;
        Supported = true;
    }
    internal bool Supported { get; }
    /// <summary>Read from a source mesh (a CAD drawing), not posed by <see cref="At"/>.</summary>
    internal bool Drawing { get; }

    internal static EghGeometry? Read(Tool tool)
    {
        if (tool.Mesh is not { IsValid: true } mesh) return null;
        var model = Cache.GetValue(mesh, m => new EghGeometry(m));
        return model.Supported ? model : null;
    }

    EghGeometry(Mesh source)
    {
        body = new();
        negative = new();
        positive = new();
        // The two tutorial exports have different piece orders. Match dimensions in the flange frame.
        var parts = source.SplitDisjointPieces();
        if (parts.Length != 9) return;
        static bool Near(double a, double b) => Math.Abs(a - b) < 0.15;
        foreach (var direction in new[] { Vector3d.XAxis, Vector3d.YAxis })
        {
            double Along(Point3d p) => (Vector3d)p * direction;
            bool Is(Mesh m, double span, double z, double height)
            {
                var b = m.GetBoundingBox(true);
                return Near(Along(b.Max) - Along(b.Min), span) && Near(b.Min.Z, z) && Near(b.Diagonal.Z, height);
            }
            var pads = parts.Where(m => Is(m, 5, 177.5, 20)).OrderBy(m => Along(m.GetBoundingBox(true).Center)).ToArray();
            if (pads.Length != 2) continue;
            var arms = parts.Where(m => Is(m, 26.8412, 117.5, 79.8953)).ToArray();
            var slides = parts.Where(m => Is(m, 41.5, 108.2, 24.6)).ToArray();
            if (arms.Length != 2 || slides.Length != 2) return;
            double left = Along(pads[0].GetBoundingBox(true).Max), right = Along(pads[1].GetBoundingBox(true).Min);
            if (!Near(left, -right) || right < -0.01 || right > MaxGap / 2 + 0.01) return;
            // Each carriage crosses the centre line. Its vertex distribution identifies the mounted side.
            double Centre(Mesh m) => m.Vertices.Average(v => Along((Point3d)v));
            foreach (var pair in new[] { pads, arms, slides })
            {
                var ordered = pair.OrderBy(Centre).ToArray();
                if (Centre(ordered[0]) >= 0 || Centre(ordered[1]) <= 0) return;
                negative.Append(ordered[0]);
                positive.Append(ordered[1]);
            }
            foreach (var part in parts.Except(pads).Except(arms).Except(slides)) body.Append(part);
            axis = direction;
            referenceGap = Gap = Math.Clamp(right - left, 0, MaxGap);
            Supported = true;
            Drawing = true;
            return;
        }
    }

    internal Tool At(Tool source, double width)
    {
        var offset = axis * ((width - referenceGap) / 2);
        var mesh = body.DuplicateMesh();
        using var a = negative.DuplicateMesh();
        using var b = positive.DuplicateMesh();
        a.Translate(-offset);
        b.Translate(offset);
        mesh.Append(a);
        mesh.Append(b);
        var result = new Tool(source.Tcp, source.Name, source.Weight, source.Centroid, mesh,
            useController: source.UseController, number: source.Number, collisionMesh: source.CollisionMesh);
        Cache.Add(result.Mesh, new EghGeometry(this, width));
        return result;
    }
}

// A native post-motion Wait reserves time in both Simulation and generated code.
// Hardware groups start the action before this wait and verify completion after it.
internal sealed class EghWait(double width, double seconds, bool hardware) : Wait(seconds, false)
{
    internal bool Hardware => hardware;
    internal double Width => width;
    protected override bool Validate(Program program)
    {
        program.MeshPoser ??= new EghPoser(program);
        return base.Validate(program);
    }
}

// Simulation accepts RhinoMeshPoser subclasses. Program.Animate dispatches through IMeshPoser.
internal sealed class EghPoser(Program program) : RhinoMeshPoser(program.RobotSystem), IMeshPoser
{
    readonly record struct Change(double Start, double End, double From, double To);
    List<Change>? changes;
    Tool? lastSource, lastPose;
    double lastWidth;

    List<Change> Timeline(double initial)
    {
        var result = new List<Change>();
        double previous = initial;
        foreach (var target in program.Targets)
        {
            var waits = target.ProgramTargets[0].Commands.OfType<Wait>().Where(w => !w.RunBefore).ToArray();
            double cursor = target.TotalTime - waits.Sum(w => w.Seconds);
            foreach (var wait in waits)
            {
                if (wait is EghWait action)
                {
                    result.Add(new(cursor, cursor + wait.Seconds, previous, action.Width));
                    previous = action.Width;
                }
                cursor += wait.Seconds;
            }
        }
        return result;
    }

    void IMeshPoser.Pose(IReadOnlyList<KinematicSolution> solutions, Tool[] tools)
    {
        if (tools.Length != 1 || EghGeometry.Read(tools[0]) is not { } model)
        {
            base.Pose(solutions, tools);
            return;
        }
        double time = program.CurrentSimulationPose.CurrentTime;
        // The path starts at the first target's width, whichever target Robots poses first.
        changes ??= Timeline(EghGeometry.Read(program.Targets[0].ProgramTargets[0].Target.Tool)?.Gap ?? model.Gap);
        double width = changes.Count == 0 ? model.Gap : changes[0].From;
        foreach (var c in changes)
        {
            if (time < c.Start) break;
            if (time >= c.End) { width = c.To; continue; }
            width = c.From + (c.To - c.From) * (time - c.Start) / (c.End - c.Start);
            break;
        }
        if (lastSource != tools[0] || lastPose == null || lastWidth != width)
        {
            lastPose = model.At(tools[0], width);
            lastSource = tools[0];
            lastWidth = width;
        }
        base.Pose(solutions, [lastPose]);
    }
}

public static partial class RobotsAdapter
{
    public static bool IsEgh(object? value) => ToolOf(value) is { } tool && EghGeometry.Read(tool) != null;

    public static IGH_Goo? EghTool(object? value, double width)
    {
        if (!double.IsFinite(width) || ToolOf(value) is not { } tool || EghGeometry.Read(tool) is not { } model) return null;
        return new GH_Tool { Value = model.At(tool, Math.Clamp(width, 0, EghGeometry.MaxGap)) };
    }

    /// <summary>
    /// The gap the EGH mesh of a Tool shows, with the two tutorial drawings read as the states they are named after
    /// (gripper_close 20.2 mm = closed, gripper_open 60.2 mm = open). NaN when the Tool has no EGH mesh.
    /// </summary>
    public static double EghGap(object? value)
    {
        if (ToolOf(value) is not { } tool || EghGeometry.Read(tool) is not { } model) return double.NaN;
        return model.Drawing ? Math.Abs(model.Gap - 20.2) < .01 ? 0 : Math.Abs(model.Gap - 60.2) < .01 ? EghGeometry.MaxGap : model.Gap
            : model.Gap;
    }

    /// <summary>
    /// One gripper path. <paramref name="widths"/>[i] is the gap after target i (78 open, 0 closed on nothing, else the
    /// part), <paramref name="actions"/>[i] whether the gripper acts on arrival at target i, <paramref name="seconds"/>[i]
    /// the native wait reserved for it. With <paramref name="library"/> the commands also carry the hardware code that
    /// DDU_UR10.gha generated: <paramref name="start"/> runs before the first move, <paramref name="begin"/>[i] and
    /// <paramref name="finish"/>[i] around the wait, <paramref name="end"/> after the last target.
    /// Returns one Tool for every target (the gripper animates from the program timeline, not from target tools).
    /// </summary>
    public static (IGH_Goo Tool, IGH_Goo[] Commands) EghPath(object value, double[] widths, bool[] actions, double[] seconds,
        string? robot, string? library, string? start, string?[]? begin, string?[]? finish, string? end)
    {
        var tool = ToolOf(value) ?? throw new ArgumentException("Connect a Robots Tool.");
        var model = EghGeometry.Read(tool) ?? throw new ArgumentException("Expected the DDU SCHUNK EGH 80 AUB mesh in the flange frame (mm).");
        int n = widths.Length;
        if (n == 0 || actions.Length != n || seconds.Length != n)
            throw new ArgumentException("One gap, action and duration per target.");
        if (widths.Any(w => !double.IsFinite(w) || w < 0 || w > EghGeometry.MaxGap))
            throw new ArgumentException("EGH insert gap must be between 0 and 78 mm.");
        bool hardware = library != null;
        if (hardware && (begin?.Length != n || finish?.Length != n))
            throw new ArgumentException("Missing EGH hardware code.");
        var commands = new IGH_Goo[n];
        for (int i = 0; i < n; i++)
        {
            var list = new List<Command>();
            if (hardware && i == 0 && start != null)
                list.AddRange([EghCommands.Library(library!, robot), EghCommands.Line(start, runBefore: true)]);
            if (actions[i])
            {
                if (!double.IsFinite(seconds[i]) || seconds[i] <= 0) throw new ArgumentException("Seconds must be positive.");
                var wait = new EghWait(widths[i], seconds[i], hardware);
                if (hardware)
                    list.AddRange([EghCommands.Library(library!, robot), EghCommands.Line(begin![i]!), wait, EghCommands.Line(finish![i]!)]);
                else list.Add(wait);
            }
            if (hardware && i == n - 1 && end != null)
                list.AddRange([EghCommands.Library(library!, robot), EghCommands.Line(end)]);
            commands[i] = new GH_Command { Value = EghCommands.Group(list) };
        }
        return (new GH_Tool { Value = model.At(tool, widths[0]) }, commands);
    }

    public static IGH_Goo EghTarget(IGH_Goo input, IGH_Goo tool, IGH_Goo command)
    {
        var t = ((GH_Target)input).Value;
        var cmd = ((GH_Command)command).Value;
        var grip = ((GH_Tool)tool).Value;
        Target result = t switch
        {
            JointTarget j => new JointTarget(j.Joints, grip, t.Speed, t.Zone, cmd, t.Frame, t.External, t.ExternalCustom),
            CartesianTarget c => new CartesianTarget(c.Plane, c.Configuration, c.Motion, grip, t.Speed, t.Zone, cmd, t.Frame, t.External, t.ExternalCustom),
            _ => throw new ArgumentException("Unsupported recorded target type.")
        };
        return new GH_Target { Value = result };
    }
}
