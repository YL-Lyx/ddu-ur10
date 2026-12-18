using System.Diagnostics;
using DDU.UR10.Core.Kinematics;
using DDU.UR10.Core.Ros;

namespace DDU.UR10.Probe;

/// <summary>
/// The ROS components' MoveIt calls against a running DDU-UR10-ROS2 "sim" profile, through RosSession: planners, FK,
/// IK (with and without an obstacle), state checks, the planning scene and planning with each planner. Only asks;
/// sends no trajectory to any controller, so nothing moves (and "sim" has no real robot).
/// </summary>
static class RosMoveItProbe
{
    static readonly double[] Q2 = [0.3, -1.2, 1.4, -0.5, 1.1, 0.7];

    public static int Run() => RunAsync().GetAwaiter().GetResult();

    static async Task<int> RunAsync()
    {
        int failures = 0;
        void Check(bool ok, string what)
        {
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
            if (!ok) failures++;
        }

        using var session = new RosSession(RosProfile.Sim);
        var sw = Stopwatch.StartNew();
        session.Start();
        while (!session.IsReady && session.State != RosSessionState.Failed && sw.Elapsed < TimeSpan.FromSeconds(150)) await Task.Delay(100);
        Console.WriteLine($"session: {session.State} after {sw.Elapsed.TotalSeconds:0.0} s: {session.Status}");
        if (!session.IsReady) return 2;
        while (session.LatestJoints is null && sw.Elapsed < TimeSpan.FromSeconds(160)) await Task.Delay(50);
        if (session.LatestJoints is null || !session.LatestJoints.TryGetArm(out double[] current)) { Console.WriteLine("no joint states"); return 2; }
        Console.WriteLine($"current joints {string.Join(", ", current.Select(x => x.ToString("F3")))}");

        Console.WriteLine("planners:");
        foreach (var p in await session.PlannersAsync()) Console.WriteLine($"  {p.PipelineId,-32} {string.Join(", ", p.PlannerIds)}");

        // FK and IK round trip: the flange pose of Q2, solved back from the current joints.
        var target = (await session.FkAsync(Q2, [MoveIt.FlangeLink]))[0];
        Check(RosGeometry.Difference(target, UR10Kinematics.Forward(Q2)).Distance < 1e-6, "FK of Q2 equals the plugin's FK");
        sw.Restart();
        var ik = await session.IkAsync(target, current, avoidCollisions: true);
        double ikMs = sw.Elapsed.TotalMilliseconds;
        Check(ik.Joints is not null, $"IK finds the Q2 flange pose ({ikMs:0} ms): {ik.Result}");
        if (ik.Joints is not null)
        {
            var (d, a) = RosGeometry.Difference(UR10Kinematics.Forward(ik.Joints), target);
            Check(d < 1e-4 && a < 1e-3, $"IK solution reaches it: {d * 1000:0.000} mm, {a * 180 / Math.PI:0.0000}°; joints {string.Join(", ", ik.Joints.Select(x => x.ToString("F3")))}");
        }

        // State check before and after an obstacle at the current TCP.
        var valid = await session.CheckAsync(current);
        Check(valid.Valid, $"current pose is valid ({valid.Contacts.Length} contacts)");
        var tcp = UR10Kinematics.Forward(current) * Pose.Translation(0, 0, MoveIt.GripperTcpZ);
        var box = new RosCollisionObject("probe_box", [], [], [new RosBox(0.15, 0.15, 0.15, Pose.Translation(tcp.X, tcp.Y, tcp.Z))]);
        sw.Restart();
        bool applied = await session.ApplySceneAsync([], [box]);
        Check(applied, $"scene: box added at the TCP ({sw.Elapsed.TotalMilliseconds:0} ms)");
        var blocked = await session.CheckAsync(current);
        Check(!blocked.Valid && blocked.Contacts.Any(c => c.Body1 == "probe_box" || c.Body2 == "probe_box"),
            $"current pose now collides: {string.Join("; ", blocked.Contacts.Select(c => c.ToString()).Distinct())}");
        if (blocked.Contacts.Length > 0)
        {
            var c0 = blocked.Contacts[0];
            double dist = Math.Sqrt(Math.Pow(c0.X - tcp.X, 2) + Math.Pow(c0.Y - tcp.Y, 2) + Math.Pow(c0.Z - tcp.Z, 2));
            Check(dist < 0.2, $"contact point is near the box in base ({dist * 1000:0} mm from its centre)");
        }
        var ikBlocked = await session.IkAsync(UR10Kinematics.Forward(current), current, avoidCollisions: true);
        Check(ikBlocked.Joints is null, $"IK into the box with collisions on fails: {ikBlocked.Result}");
        var ikFree = await session.IkAsync(UR10Kinematics.Forward(current), current, avoidCollisions: false);
        Check(ikFree.Joints is not null, $"IK into the box with collisions off works: {ikFree.Result}");
        // A mesh too (a triangle-pair floor 1 m below the base) to check the mesh message.
        var floor = new RosCollisionObject("probe_floor", [-1, -1, -1, 1, -1, -1, 1, 1, -1, -1, 1, -1], [0, 1, 2, 0, 2, 3], []);
        Check(await session.ApplySceneAsync([], [floor]), "scene: mesh added");
        Check(await session.ApplySceneAsync(["probe_box", "probe_floor"], []), "scene: both removed");
        Check((await session.CheckAsync(current)).Valid, "current pose is valid again");

        // Planning with each planner, current -> Q2.
        foreach (var (pipeline, planner) in new[] { ("ompl", ""), ("pilz_industrial_motion_planner", "PTP"), ("chomp", "CHOMP"), ("stomp", "STOMP") })
        {
            sw.Restart();
            try
            {
                var plan = await session.PlanAsync(current, Q2, pipeline, planner, 5);
                string name = planner.Length > 0 ? planner : pipeline;
                if (!plan.Result.Success) { Check(false, $"plan {name}: {plan.Result} ({sw.Elapsed.TotalMilliseconds:0} ms)"); continue; }
                int kept = JointPath.Simplify(plan.Points, 0.01).Length;
                double end = JointPath.MaxJointDelta(plan.Points[^1], Q2);
                Check(end < 1e-3, $"plan {name}: {plan.Points.Length} points → {kept} kept, ends {end:0.00000} rad from the goal, planned {plan.PlanningTime:0.00} s, round trip {sw.Elapsed.TotalMilliseconds:0} ms");
            }
            catch (Exception e) { Check(false, $"plan {pipeline}/{planner}: {e.GetType().Name}: {e.Message}"); }
        }

        // Pilz LIN between two ordinary poses (from the arm-straight-up start the line meets a singularity).
        double[] q3 = [0.45, -1.1, 1.3, -0.6, 1.1, 0.7];
        var lin = await session.PlanAsync(Q2, q3, "pilz_industrial_motion_planner", "LIN", 5);
        if (lin.Result.Success)
        {
            var p0 = UR10Kinematics.Forward(lin.Points[0]); var p1 = UR10Kinematics.Forward(lin.Points[^1]);
            double worst = 0;
            foreach (var q in lin.Points)
            {
                var p = UR10Kinematics.Forward(q);
                // distance of the flange from the straight line p0-p1
                double dx = p1.X - p0.X, dy = p1.Y - p0.Y, dz = p1.Z - p0.Z, l2 = dx * dx + dy * dy + dz * dz;
                double t = Math.Clamp(((p.X - p0.X) * dx + (p.Y - p0.Y) * dy + (p.Z - p0.Z) * dz) / l2, 0, 1);
                worst = Math.Max(worst, Math.Sqrt(Math.Pow(p.X - p0.X - t * dx, 2) + Math.Pow(p.Y - p0.Y - t * dy, 2) + Math.Pow(p.Z - p0.Z - t * dz, 2)));
            }
            Check(worst < 1e-3, $"plan LIN Q2 → Q3: {lin.Points.Length} points, flange leaves the straight line by {worst * 1000:0.00} mm at most");
        }
        else Check(false, $"plan LIN Q2 → Q3: {lin.Result}");

        // A plan around an obstacle: a wall between current and Q2's TCP.
        var a1 = UR10Kinematics.Forward(current) * Pose.Translation(0, 0, MoveIt.GripperTcpZ);
        var b1 = UR10Kinematics.Forward(Q2) * Pose.Translation(0, 0, MoveIt.GripperTcpZ);
        var mid = Pose.Translation((a1.X + b1.X) / 2, (a1.Y + b1.Y) / 2, (a1.Z + b1.Z) / 2);
        var wall = new RosCollisionObject("probe_wall", [], [], [new RosBox(0.05, 0.05, 0.05, mid)]);
        await session.ApplySceneAsync([], [wall]);
        var around = await session.PlanAsync(current, Q2, "ompl", "", 5);
        Check(around.Result.Success, $"plan OMPL with a 5 cm block between: {around.Result}, {around.Points.Length} points");
        if (around.Result.Success)
        {
            int bad = 0;
            foreach (var q in around.Points) if (!(await session.CheckAsync(q)).Valid) bad++;
            Check(bad == 0, $"every point of that plan checks valid ({bad} invalid of {around.Points.Length})");
            var kept = JointPath.Simplify(around.Points, 0.01).Select(i => around.Points[i]).ToList();
            int badKept = 0;
            for (int i = 0; i + 1 < kept.Count; i++)
                for (int s = 1; s < 10; s++)
                {
                    var q = kept[i].Zip(kept[i + 1], (x, y) => x + (y - x) * s / 10.0).ToArray();
                    if (!(await session.CheckAsync(q)).Valid) badKept++;
                }
            Check(badKept == 0, $"straight joint moves between the {kept.Count} kept points are valid ({badKept} invalid samples)");
        }
        await session.ApplySceneAsync(["probe_wall"], []);

        // State check throughput with a table mesh and a block box in the scene: one at a time, and four in flight
        // (as ROS Check does).
        var table = new RosCollisionObject("probe_table", [-1, -1.5, -0.005, 1, -1.5, -0.005, 1, 0.5, -0.005, -1, 0.5, -0.005], [0, 1, 2, 0, 2, 3], []);
        var block = new RosCollisionObject("probe_block", [], [], [new RosBox(0.2, 0.2, 0.5, Pose.Translation(-0.21, -0.79, 0.25))]);
        await session.ApplySceneAsync([], [table, block]);
        var samples = Enumerable.Range(0, 200).Select(i => current.Zip(Q2, (x, y) => x + (y - x) * i / 199.0).ToArray()).ToArray();
        await session.ApplySceneAsync(["probe_table", "probe_block"], []);
        sw.Restart();
        foreach (var q in samples.Take(50)) await session.CheckAsync(q);
        Console.WriteLine($"  check_state_validity, empty scene: {sw.Elapsed.TotalMilliseconds / 50:0.0} ms per pose");
        sw.Restart();
        foreach (var q in samples.Take(50)) await session.FkAsync(q, [MoveIt.FlangeLink]);
        Console.WriteLine($"  compute_fk: {sw.Elapsed.TotalMilliseconds / 50:0.0} ms per pose");
        sw.Restart();
        foreach (var q in samples.Take(50)) await session.IkAsync(UR10Kinematics.Forward(q), q, avoidCollisions: true);
        Console.WriteLine($"  compute_ik (collisions on): {sw.Elapsed.TotalMilliseconds / 50:0.0} ms per pose");
        await session.ApplySceneAsync([], [table, block]);
        sw.Restart();
        foreach (var q in samples) await session.CheckAsync(q);
        double serialMs = sw.Elapsed.TotalMilliseconds / samples.Length;
        sw.Restart();
        using (var gate = new SemaphoreSlim(4))
            await Task.WhenAll(samples.Select(async q =>
            {
                await gate.WaitAsync();
                try { await session.CheckAsync(q); }
                finally { gate.Release(); }
            }));
        double parallelMs = sw.Elapsed.TotalMilliseconds / samples.Length;
        Console.WriteLine($"  check_state_validity: {serialMs:0.0} ms per pose one at a time, {parallelMs:0.0} ms per pose with 4 in flight ({samples.Length} poses)");
        var many = Enumerable.Range(0, 1000).Select(i => (IReadOnlyList<double>)current.Zip(Q2, (x, y) => x + (y - x) * i / 999.0).ToArray()).ToArray();
        sw.Restart();
        var batchResults = await session.CheckManyAsync(many);
        double batchMs = sw.Elapsed.TotalMilliseconds;
        var oneByOne = await Task.WhenAll(many.Where((_, i) => i % 50 == 0).Select(q => session.CheckAsync(q)));
        bool same = many.Where((_, i) => i % 50 == 0).Select((_, k) => batchResults[k * 50].Valid == oneByOne[k].Valid).All(b => b);
        Check(batchResults.Length == many.Length && same,
            $"CheckManyAsync ({(session.UsesRelay ? "relay batch" : "call_service")}): {many.Length} poses in {batchMs:0} ms " +
            $"({batchMs / many.Length:0.00} ms per pose), {batchResults.Count(r => !r.Valid)} invalid; same answers as single checks");
        await session.ApplySceneAsync(["probe_table", "probe_block"], []);

        Console.WriteLine(failures == 0 ? "all checks passed" : $"{failures} checks failed");
        return failures == 0 ? 0 : 1;
    }
}
