using System.Text.RegularExpressions;
using DDU.UR10.Core.Gripper;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

/// <summary>EGH states, actions and the controller program text (no hardware, no Rhino).</summary>
public static class EghPlanTests
{
    static EghStep[] Widths(params double[] w) => w.Select(x => EghPlan.FromWidth(x)).ToArray();

    [Test]
    public static void TypedWidthsMeanOpenClosedOrPart()
    {
        Assert.Equal(EghState.Open, EghPlan.FromWidth(78).State);
        Assert.Equal(EghState.Open, EghPlan.FromWidth(77.6).State);
        Assert.Equal(EghState.ClosedEmpty, EghPlan.FromWidth(0).State);
        Assert.Equal(EghState.ClosedEmpty, EghPlan.FromWidth(0.4).State);
        var part = EghPlan.FromWidth(32);
        Assert.Equal(EghState.Holding, part.State);
        Assert.Near(32, part.WidthMm, 1e-9);
        Assert.Throws<ArgumentException>(() => EghPlan.FromWidth(-1));
        Assert.Throws<ArgumentException>(() => EghPlan.FromWidth(78.5));
        Assert.Throws<ArgumentException>(() => EghPlan.FromWidth(double.NaN));
        Assert.Throws<ArgumentException>(() => EghPlan.FromWidth(30, 25));
    }

    [Test]
    public static void ActionsRunOnlyOnChanges()
    {
        // P1 open, P2 open, P3 grip a 32 mm part, P4 still holding, P5 open.
        var actions = EghPlan.Actions(Widths(78, 78, 32, 32, 78));
        Assert.True(actions[0] == null && actions[1] == null && actions[3] == null, "no action without a change");
        Assert.Equal(EghState.Holding, actions[2]!.Value.State);
        Assert.Equal(EghState.Open, actions[4]!.Value.State);

        // Closed -> open -> closed, repeated widths, several grasps.
        Assert.Equal(2, EghPlan.Actions(Widths(0, 78, 78, 0)).Count(a => a != null));
        Assert.Equal(4, EghPlan.Actions(Widths(78, 30, 78, 45, 78)).Count(a => a != null));
        Assert.Equal(0, EghPlan.Actions(Widths(78)).Count(a => a != null));
        Assert.Equal(0, EghPlan.Actions(Array.Empty<EghStep>()).Length);
    }

    [Test]
    public static void ImpossibleTransitionsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => EghPlan.Actions(Widths(78, 30, 45)), "part to another part");
        Assert.Throws<ArgumentException>(() => EghPlan.Actions(Widths(78, 30, 0)), "part to closed on nothing");
        Assert.Throws<ArgumentException>(() => EghPlan.Actions(Widths(0, 30)), "closed to part without opening");
    }

    [Test]
    public static void RecordingsNeedAConfirmedGripForMidRangeWidths()
    {
        // Ambiguous: 32 mm measured, no confirmed grip.
        var s = EghPlan.FromRecording(32, held: false, GripperAction.Close, unsettled: false, 50, out var problem);
        Assert.True(problem != null, "an unconfirmed mid-range width is a problem");
        // Confirmed grasp keeps its measured width as the part width.
        s = EghPlan.FromRecording(31.7, held: true, GripperAction.Close, unsettled: false, 75, out problem);
        Assert.True(problem == null && s.State == EghState.Holding && Math.Abs(s.WidthMm - 31.7) < 1e-9 && s.ForcePercent == 75);
        // Real measurements are never exactly 78 or 0.
        s = EghPlan.FromRecording(77.93, false, GripperAction.Open, false, null, out problem);
        Assert.True(problem == null && s.State == EghState.Open && s.WidthMm == 78);
        s = EghPlan.FromRecording(-2.0, false, GripperAction.Close, false, null, out problem);
        Assert.True(problem == null && s.State == EghState.ClosedEmpty && s.WidthMm == 0);
        // Older recordings without the last action still map the end states.
        s = EghPlan.FromRecording(78, false, null, false, null, out problem);
        Assert.True(problem == null && s.State == EghState.Open);
        // Moving or unknown.
        EghPlan.FromRecording(40, false, GripperAction.Close, unsettled: true, null, out problem);
        Assert.True(problem != null, "a moving gripper is a problem");
        EghPlan.FromRecording(double.NaN, false, null, false, null, out problem);
        Assert.True(problem != null, "an unknown width is a problem");
        // Held jitter does not create a second grip.
        var held = new[] { EghPlan.FromWidth(78), new EghStep(EghState.Holding, 32.0, 50), new EghStep(EghState.Holding, 32.6, 50) };
        Assert.Equal(1, EghPlan.Actions(held).Count(a => a != null));
    }

    static readonly EghStation Ginger = new("DDU-UR10-Ginger", "192.168.1.252", 1);

    [Test]
    public static void ModbusLibraryMapsPortAndValidityBit()
    {
        foreach (int port in new[] { 1, 2, 3, 4 })
        {
            string lib = EghScript.Library(EghBackend.DirectModbus, Ginger with { IoLinkPort = port });
            int pdin = 1 + 16 * (port - 1), pdout = 2049 + 16 * (port - 1);
            Assert.True(lib.Contains($"255, {pdin}, 2, \"DDU_EGH_STATUS_{port}\""), $"PDin of port {port}");
            Assert.True(lib.Contains($"255, {pdout}, 3, \"DDU_EGH_CONTROL_{port}\""), $"PDout of port {port}");
            // TURCK basic register: data valid of port n is bit 8 + n - 1 (EghStatus.Decode, protocol.py).
            Assert.True(lib.Contains($"if not basic[{7 + port}]:"), $"DVS bit of port {port}");
            foreach (Match m in Regex.Matches(lib, "\"(DDU_EGH_[A-Z_]+_[1-4])\""))
                Assert.True(m.Groups[1].Value.Length <= 20, "CB3 signal names are at most 20 characters: " + m.Groups[1].Value);
            Assert.False(lib.Contains("MOD_CMD_") || lib.Contains("MOD_STATE_"), "never the SCHUNK URCap's signal names");
        }
    }

    [Test]
    public static void ModbusLibraryNeverWritesFastStop()
    {
        string lib = EghScript.Library(EghBackend.DirectModbus, Ginger);
        // Every control write is code * 256 (+ 32768). Code 0 would be FastStop.
        foreach (Match m in Regex.Matches(lib, @"(?<!def )ddu_egh_write\(([^)]*)\)"))
            Assert.True(m.Groups[1].Value.Contains("code * 256") || m.Groups[1].Value == "2048", "control write " + m.Value);
        Assert.Equal(2048, EghScript.IdleWord);
        Assert.Equal("ddu_egh_begin(4, 2)", EghScript.Begin(EghPlan.FromWidth(30)));
        Assert.Equal("ddu_egh_begin(4, 0)", EghScript.Begin(EghPlan.FromWidth(0, 100)));
        Assert.Equal("ddu_egh_begin(3, 0)", EghScript.Begin(EghPlan.FromWidth(78)));
        Assert.Equal("ddu_egh_finish(3, 32.5)", EghScript.Finish(EghPlan.FromWidth(32.5)));
        Assert.Equal("ddu_egh_start(2, 0)", EghScript.Start(EghPlan.FromWidth(0)));
    }

    [Test]
    public static void StationsAreValidated()
    {
        Ginger.Validate();
        foreach (var bad in new[] { "192.168.1", "127.0.0.1", "0.1.2.3", "224.0.0.1", "255.255.255.255", "192.168.1.252\"", "::1", "fe80::1" })
            Assert.Throws<ArgumentException>(() => (Ginger with { TurckIp = bad }).Validate(), bad);
        Assert.Throws<ArgumentException>(() => (Ginger with { IoLinkPort = 5 }).Validate());
        Assert.Throws<ArgumentException>(() => (Ginger with { IoLinkPort = 0 }).Validate());
    }

    /// <summary>
    /// Writes complete URSim test programs when DDU_EGH_URSIM_DIR and DDU_EGH_URSIM_IP are set
    /// (tools/egh_sim/run_ursim.py sets them). Otherwise does nothing.
    /// </summary>
    [Test]
    public static void WriteUrsimPrograms()
    {
        string? dir = Environment.GetEnvironmentVariable("DDU_EGH_URSIM_DIR");
        string? ip = Environment.GetEnvironmentVariable("DDU_EGH_URSIM_IP");
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(ip)) return;
        Directory.CreateDirectory(dir);
        var station = new EghStation("DDU-UR10-Ginger", ip, 1);
        const string home = "[0.0, -1.5708, 1.5708, -1.5708, -1.5708, 0.0]";
        const string away = "[0.2, -1.5708, 1.5708, -1.5708, -1.5708, 0.0]";
        void Write(string name, double[] widths, EghBackend backend = EghBackend.DirectModbus, bool start = true)
        {
            var states = widths.Select(w => EghPlan.FromWidth(w)).ToArray();
            var actions = EghPlan.Actions(states);
            var body = new List<string>();
            if (start) body.Add(EghScript.Start(states[0]));
            for (int i = 0; i < states.Length; i++)
            {
                body.Add($"movej({(i % 2 == 0 ? home : away)}, a=1.4, v=1.05, r=0)");
                if (actions[i] is not { } step) continue;
                body.Add(EghScript.Begin(step));
                body.Add("sleep(0.5)");
                body.Add(EghScript.Finish(step));
            }
            body.Add(EghScript.End);
            string program = "def Program():\n  " + EghScript.Library(backend, station).ReplaceLineEndings("\n  ") +
                "\n  " + string.Join("\n  ", body) + "\n  textmsg(\"DDU EGH TEST DONE\")\nend\n";
            File.WriteAllText(Path.Combine(dir, name + ".script"), program);
        }
        Write("open_grip32_open", [78, 78, 32, 32, 78]);
        Write("open_close_open", [78, 0, 78]);
        Write("closed_open_closed", [0, 78, 0]);
        Write("start_open", [78]);
        Write("no_start_open_close", [78, 0], start: false);
        Write("urcap_open_grip32_open", [78, 78, 32, 32, 78], EghBackend.UrCap102);
        Write("urcap_open_close_open", [78, 0, 78], EghBackend.UrCap102);
    }
}
