using System.Drawing;
using DDU.UR10.GH.Components.Teleop;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DDU.UR10.GH.Smoke;

internal static partial class Smoke
{
    // Use only the saved recorder chunk. Do not solve the user's live definition.
    static void EghExample(GH_Document doc, string recording, string destination, GH_Component robot, GH_Component open,
        Func<string, float, float, GH_Component> native)
    {
        if (File.Exists(destination)) throw new IOException("Choose a new example path.");
        var file = new GH_Archive();
        if (!file.ReadFromFile(recording)) throw new IOException(recording);
        var objects = file.GetRootNode.FindChunk("Definition").FindChunk("DefinitionObjects");
        var chunk = Enumerable.Range(0, objects.GetInt32("ObjectCount"))
            .Select(i => objects.FindChunk("Object", i).FindChunk("Container")).First(c => c.ItemExists("RecorderFormat"));
        int count = chunk.GetInt32("Count");
        if (count < 3) throw new ArgumentException("Expected at least three recorded targets.");
        var joints = Add(doc, new Param_String { NickName = "Joints (rad)" });
        joints.Attributes.Pivot = new PointF(875, 385);
        var widths = Add(doc, new Param_Number { NickName = "Gap (mm)" });
        widths.Attributes.Pivot = new PointF(630, 290);
        for (int i = 0; i < count; i++)
        {
            joints.PersistentData.Append(new GH_String(chunk.GetString("Point", i).Split(';')[0]));
            widths.PersistentData.Append(new GH_Number(i == 0 || i == count - 1 ? 0 : 78));
        }
        var action = Add(doc, new EghAction());
        action.Attributes.Pivot = new PointF(820, 255);
        action.Params.Input[0].AddSource(open.Params.Output[0]);
        action.Params.Input[1].AddSource(widths);
        var speed = Add(doc, new Param_Number { NickName = "Speed (mm/s)" });
        speed.Attributes.Pivot = new PointF(875, 335);
        Set<Param_Number, GH_Number>(speed, new GH_Number(50));
        var ct = native("7DBB445D-C659-4A1E-A69B-185B2C7B9D18", 1060, 245);
        var type = ct.GetType();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        type.GetMethod("ClearInputsForUpgrade", flags)!.Invoke(ct, null);
        type.GetMethod("SetCartesianForUpgrade", flags)!.Invoke(ct, [false]);
        foreach (var (index, source) in new (int, IGH_Param)[] { (1, joints), (5, action.Params.Output[0]), (6, speed), (8, action.Params.Output[1]) })
        {
            var input = (IGH_Param)type.GetMethod("AddInputForUpgrade", flags)!.Invoke(ct, [index])!;
            input.AddSource(source);
        }
        ct.Params.OnParametersChanged();
        var cp = native("7E7D6476-7667-493E-8BCD-88244BB16138", 1230, 215);
        cp.Params.Input[1].AddSource(robot.Params.Output[0]);
        cp.Params.Input[2].AddSource(ct.Params.Output[0]);
        var sim = native("6CE35140-A625-4686-B8B3-B734D9A36CFC", 1440, 220);
        sim.Params.Input[0].AddSource(cp.Params.Output[0]);
        var slider = Add(doc, new GH_NumberSlider { NickName = "Time" });
        slider.Attributes.Pivot = new PointF(1130, 410);
        slider.Slider.Minimum = 0;
        slider.Slider.Maximum = 1;
        slider.Slider.DecimalPlaces = 4;
        sim.Params.Input[1].AddSource(slider);
        var note = Add(doc, new GH_Panel { UserText = "EGH 80   |   Program Simulation\n\nDrag Time to preview the motion.\nGap: one value per target, in mm.\n78 opens, 0 closes on nothing,\na value between grips a part that wide.\nThe first gap is the start state.\nThe gripper acts after the arm stops.\n\nPreview only. Right-click EGH Action\nto add the gripper code (Modbus or URCap)." });
        note.Attributes.Pivot = new PointF(80, 95);
        note.Attributes.Bounds = new RectangleF(80, 95, 305, 230);
        Solve(doc);
        void Report()
        {
            foreach (var obj in doc.Objects.OfType<IGH_Component>())
                Console.WriteLine($"{obj.Name} {Out(obj,0).Count}: {Messages(obj)}");
        }
        Report();
        Check(Out(ct, 0).Count == count && Out(sim, 0).Count == 8, "manual native program");
        if (failures != 0) return;
        foreach (var obj in doc.Objects) { obj.Attributes.ExpireLayout(); obj.Attributes.PerformLayout(); }
        if (!SaveDocument(doc, destination)) throw new IOException(destination);
        RegisterPluginProxies();
        var io = new GH_DocumentIO();
        if (!io.Open(destination)) throw new IOException("Cannot open saved manual example.");
        using (var loaded = io.Document)
        {
            loaded.Enabled = true;
            Solve(loaded);
            Check(Out(loaded.Objects.OfType<IGH_Component>().Single(c=>c.ComponentGuid==sim.ComponentGuid),0).Count == 8, "saved manual example reopened");
        }

        sim.Params.Input[1].RemoveAllSources();
        SetBool(sim.Params.Input[2], false);
        double Gap(double time)
        {
            Set<Param_Number, GH_Number>(sim.Params.Input[1], new GH_Number(time));
            Solve(doc);
            var mesh = ((GH_Mesh)Out(sim,0).Last()).Value.DuplicateMesh();
            var plane = ((GH_Plane)Out(sim,2).Last()).Value;
            mesh.Transform(Transform.PlaneToPlane(plane, Plane.WorldXY));
            // The six moving parts follow the stationary body. Each jaw starts with its pad.
            int first = mesh.Vertices.Count - 2 * (654 + 963 + 554);
            double left = Enumerable.Range(first, 654).Max(i => mesh.Vertices[i].X);
            double right = Enumerable.Range(first + 654 + 963 + 554, 654).Min(i => mesh.Vertices[i].X);
            return right - left;
        }
        void Verify(string name, double time, double expected)
        {
            double gap = Gap(time);
            Check(Math.Abs(gap - expected) < .01, $"{name} at {time:F4}s: gap {gap:F3} mm, expected {expected:F2}");
        }
        double Duration() => ((GH_Number)Out(cp, 2).Single()).Value;
        void CheckCode(int expected)
        {
            var code = Out(cp,1).Cast<GH_String>().Select(s => s.Value).ToArray();
            int waits = code.Count(line => line.Contains("sleep(EghWait"));
            Check(waits == expected && Out(cp,3).Count == 0 && Out(cp,4).Count == 0, $"Program clean, {waits} post-motion waits, expected {expected}");
        }
        string Code() => string.Join("\n", Out(cp, 1).Cast<GH_String>().Select(item => item.Value)).ReplaceLineEndings("\n");
        // The gripper code: start check before the first move; per action: arrival, begin, native wait, finish; end last.
        void Hardware(string path, bool modbus, string start, params string[] actions)
        {
            Report();
            string code = Code();
            File.WriteAllText(Path.ChangeExtension(destination, path + ".txt"), code);
            var station = modbus ? EghConnection.Load("DDU-UR10-Ginger") : default;
            Check(modbus
                    ? !code.Contains("rpc_factory") && code.Split("modbus_add_signal(").Length == 9 && code.Contains("\"" + station.TurckIp + "\"") &&
                      code.Contains($"basic[{7 + station.IoLinkPort}]") && !code.Contains("MOD_CMD_")
                    : code.Split("rpc_factory(").Length == 2 && !code.Contains("modbus_add_signal("),
                path + (modbus ? " direct Modbus with the profile's TURCK address and port" : " one URCap 1.0.2 library"));
            Check(!code.Contains("set_tool_voltage") && !code.Contains("set_input_actions_to_default") && !code.Contains("set_digital_out"),
                path + " no unrelated I/O setup");
            int pos = code.IndexOf("movej(", StringComparison.Ordinal);
            Check(pos > 0 && code.IndexOf(start, StringComparison.Ordinal) is > 0 and var s0 && s0 < pos, path + " start check before the first move");
            foreach (var action in actions)
            {
                int begin = code.IndexOf(action, pos, StringComparison.Ordinal);
                int move = code.LastIndexOf("movej(", begin < 0 ? 0 : begin, StringComparison.Ordinal);
                int wait = code.IndexOf("sleep(EghWait", begin < 0 ? 0 : begin, StringComparison.Ordinal);
                int finish = code.IndexOf("ddu_egh_finish(", wait < 0 ? 0 : wait, StringComparison.Ordinal);
                Check(begin > 0 && move >= pos && wait > begin && finish > wait, $"{path} {action}: arrival, begin, wait, finish");
                pos = Math.Max(pos, finish);
            }
            Check(code.LastIndexOf("ddu_egh_end()", StringComparison.Ordinal) > code.LastIndexOf("movej(", StringComparison.Ordinal),
                path + " lets go of the gripper after the last move");
            Check(code.Split("ddu_egh_begin(").Length - 2 == actions.Length, path + $" {actions.Length} gripper commands, none repeated");
        }
        Check(!Code().Contains("ddu_egh") && !Code().Contains("rpc_factory"), "manual preview has no EGH hardware calls");
        CheckCode(2);
        double preview = Duration();
        action.Export = EghExport.UrCap102;
        action.ExpireSolution(false);
        Solve(doc);
        Hardware("manual", false, "ddu_egh_start(2, 0)", "ddu_egh_begin(3, 0)", "ddu_egh_begin(4, 2)");
        CheckCode(2);
        double urcap = Duration();
        action.Export = EghExport.DirectModbus;
        action.ExpireSolution(false);
        Solve(doc);
        Hardware("modbusManual", true, "ddu_egh_start(2, 0)", "ddu_egh_begin(3, 0)", "ddu_egh_begin(4, 2)");
        double end = Duration();
        Check(Math.Abs(end - preview) < .001 && Math.Abs(end - urcap) < .001, "preview, URCap and Modbus share one simulation timeline");
        Verify("manual closed", 0, 0);
        Verify("manual moving", end - .81, 78);
        Verify("manual halfway", end - .4, 39);
        Verify("manual end", end, 0);
        Verify("manual rewind", end - .6, 58.5);
        Verify("manual seek back to the start", 0, 0);
        action.ForcePercent = 100;
        action.ExpireSolution(false);
        Solve(doc);
        Check(Code().Contains("ddu_egh_begin(4, 0)"), "100 % grip force is force code 0");
        action.ForcePercent = 50;

        // A part: open start, grip a 32 mm part at the last target.
        widths.PersistentData.Clear();
        for (int i = 0; i < count; i++) widths.PersistentData.Append(new GH_Number(i == count - 1 ? 32 : 78));
        widths.ExpireSolution(false);
        Solve(doc);
        Check(Code().Contains("ddu_egh_start(1, 0)") && Code().Contains("ddu_egh_finish(3, 32)"), "a gap between 0 and 78 grips a part of that width");
        action.Export = EghExport.Preview;
        action.ExpireSolution(false);
        Solve(doc);
        CheckCode(1);
        double partSeconds = .8 * (78 - 32) / 78;
        Verify("part before the grip", Duration() - partSeconds - .01, 78);
        Verify("part halfway", Duration() - partSeconds / 2, 55);
        Verify("part held", Duration(), 32);
        // Closed on nothing, then a part without opening: rejected in preview and export alike.
        widths.PersistentData.Clear();
        for (int i = 0; i < count; i++) widths.PersistentData.Append(new GH_Number(i == count - 1 ? 32 : 0));
        widths.ExpireSolution(false);
        Solve(doc);
        Check(Out(action,1).Count == 0 && action.RuntimeMessageLevel == GH_RuntimeMessageLevel.Error, "closed to a part without opening is rejected");
        widths.PersistentData.Clear();
        for (int i = 0; i < count; i++) widths.PersistentData.Append(new GH_Number(i == 0 || i == count - 1 ? 0 : 78));
        widths.ExpireSolution(false);
        Solve(doc);

        // Workflow B: the saved recording (made before intent was stored: widths 0,0,0,0,78).
        var rec = Add(doc, new RecordTargets());
        rec.Read(chunk);
        foreach (var input in rec.Params.Input) input.RemoveAllSources();
        rec.Params.Input[4].AddSource(speed);
        rec.Params.Input[6].AddSource(open.Params.Output[0]);
        cp.Params.Input[2].RemoveAllSources();
        cp.Params.Input[2].AddSource(rec.Params.Output[0]);
        cp.ExpireSolution(false);
        Solve(doc);
        Report();
        Check(Out(rec, 0).Count == count, "recorder keeps original target count");
        var values = Out(rec, 1).Cast<GH_Number>().Select(g => g.Value).ToArray();
        CheckCode(values.Zip(values.Skip(1)).Count(pair => Math.Abs(pair.First - pair.Second) > .001));
        Check(!Code().Contains("ddu_egh"), "old recording defaults to preview");
        rec.Export = EghExport.UrCap102;
        rec.ExpireSolution(false);
        Solve(doc);
        Hardware("recording", false, "ddu_egh_start(2, 0)", "ddu_egh_begin(3, 0)");
        CheckCode(1);
        double recordedUrcap = Duration();
        rec.Export = EghExport.DirectModbus;
        rec.ExpireSolution(false);
        Solve(doc);
        Hardware("modbusRecorded", true, "ddu_egh_start(2, 0)", "ddu_egh_begin(3, 0)");
        end = Duration();
        Check(Math.Abs(end - recordedUrcap) < .001, "same recorded simulation timeline");
        double seconds = .8 * Math.Abs(values[^1] - values[^2]) / 78;
        Verify("recorded before arrival", end - seconds - .01, values[^2]);
        Verify("recorded halfway", end - seconds / 2, (values[^1] + values[^2]) / 2);
        Verify("recorded end", end, values[^1]);
        Verify("recorded rewind", 0, values[0]);
        var zone = Add(doc, new Param_Number());
        Set<Param_Number, GH_Number>(zone, new GH_Number(5));
        rec.Params.Input[5].AddSource(zone);
        rec.ExpireSolution(false);
        Solve(doc);
        Check(Out(cp,0).Count == 0 && Out(cp,1).Count == 0 && Messages(cp).Contains("zone must be 0 mm"), "hardware export rejects blended action targets: " + Messages(cp));
        rec.Params.Input[5].RemoveAllSources();
        rec.ExpireSolution(false);
        Solve(doc);
        Check(Code().Contains("ddu_egh_begin(3, 0)"), "export restored after clearing the zone");

        // Persistence: export settings and the new recording fields; old keys still read.
        var saved = new GH_LooseChunk("saved");
        rec.Write(saved);
        var copy = new RecordTargets();
        copy.CreateAttributes();
        copy.Read(saved);
        Check(copy.Export == EghExport.DirectModbus, "recorder export setting persists");
        var old = new GH_LooseChunk("action");
        action.Export = EghExport.UrCap102;
        action.ForcePercent = 75;
        action.Write(old);
        var manualCopy = new EghAction();
        manualCopy.CreateAttributes();
        manualCopy.Read(old);
        Check(manualCopy.Export == EghExport.UrCap102 && manualCopy.ForcePercent == 75, "manual export and force persist");
        var legacy = new GH_LooseChunk("legacy");
        legacy.SetBoolean("ExportEgh", true);
        legacy.SetBoolean("DirectEgh", true);
        var legacyCopy = new EghAction();
        legacyCopy.CreateAttributes();
        legacyCopy.Read(legacy);
        Check(legacyCopy.Export == EghExport.DirectModbus && legacyCopy.ForcePercent == 50, "older saved settings read as before");
        var intent = new GH_LooseChunk("intent");
        intent.SetInt32("RecorderFormat", 1);
        intent.SetInt32("Count", 1);
        intent.SetString("Point", 0, chunk.GetString("Point", 0));
        intent.SetBoolean("Held", 0, true);
        intent.SetString("LastAction", 0, "Close");
        intent.SetInt32("Force", 0, 75);
        intent.SetString("GripperName", 0, "SCHUNK EGH via TURCK");
        intent.SetString("Outcome", 0, "holding something 32.0 mm wide");
        var intentRec = new RecordTargets();
        intentRec.CreateAttributes();
        intentRec.Read(intent);
        var again = new GH_LooseChunk("again");
        intentRec.Write(again);
        Check(again.GetString("LastAction", 0) == "Close" && again.GetInt32("Force", 0) == 75 && again.GetBoolean("Held", 0) &&
              again.GetString("GripperName", 0) == "SCHUNK EGH via TURCK" && again.GetString("Outcome", 0).StartsWith("holding"),
            "recorded intent, force, gripper and outcome round-trip");

        // Settings: the TURCK address and port persist in the profile and remap the program.
        var api = RobotBinding.RequireApi();
        string temp = Path.Combine(Path.GetTempPath(), "ddu-example-" + Guid.NewGuid().ToString("N") + ".json");
        var profile = Core.Teleop.CellConfig.Ginger();
        profile.Save(temp);
        EghConnection.Save(temp, "192.0.2.22", 3);
        EghConnection.Save(temp, "192.0.2.22", 3);
        var changed = Core.Teleop.CellConfig.Load(temp);
        Check(changed.Gripper.TurckIp == "192.0.2.22" && changed.Gripper.IoLinkPort == 3 && changed.RobotIp == profile.RobotIp,
            "TURCK profile change persists and keeps the robot address");
        Check(Directory.GetFiles(Path.GetDirectoryName(temp)!, Path.GetFileName(temp) + "*.bak").Length == 1, "one backup, not one per save");
        foreach (var bad in new[] { "192.0.2.22\"bad", "127.0.0.1", changed.RobotIp })
        {
            try { EghConnection.Save(temp, bad, 1); Check(false, "bad address accepted: " + bad); }
            catch (ArgumentException) { Check(true, "invalid address rejected: " + bad); }
        }
        string library = Core.Gripper.EghScript.Library(Core.Gripper.EghBackend.DirectModbus,
            new Core.Gripper.EghStation("DDU-UR10-Ginger", changed.Gripper.TurckIp, changed.Gripper.IoLinkPort));
        Check(library.Contains("\"192.0.2.22\", 255, 2081, 3") && library.Contains("\"192.0.2.22\", 255, 33, 2") &&
              library.Contains("DDU_EGH_CONTROL_3") && library.Contains("basic[10]"), "changed gateway and port remap registers and validity bit");
        var part = new[] { Core.Gripper.EghPlan.FromWidth(78), Core.Gripper.EghPlan.FromWidth(32), Core.Gripper.EghPlan.FromWidth(32), Core.Gripper.EghPlan.FromWidth(78) };
        var held = EghPathBuilder.Build(api, Out(open,0).Single(), part, .8, EghExport.UrCap102, "DDU-UR10-Ginger", single: false);
        Check(held.Commands[1].ToString()!.Contains("Group") && held.Commands[3].ToString()!.Contains("Group") &&
              !held.Commands[2].ToString()!.Contains("Group"), "grip, hold without a command, release");
    }
}
