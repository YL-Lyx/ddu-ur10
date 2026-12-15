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
        var note = Add(doc, new GH_Panel { UserText = "EGH 80   |   Program Simulation\n\nDrag Time to preview the motion.\nEdit Gap and Joints as parallel lists.\nThe first gap sets the starting pose.\nEach change runs after arrival.\n\nPreview only. The code includes waits\nand no hardware gripper commands." });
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
        void Hardware(string path, params string[] order)
        {
            Report();
            string code = Code();
            File.WriteAllText(Path.ChangeExtension(destination, path + ".txt"), code);
            Check(code.Split("rpc_factory(").Length == 2 && !code.Contains("set_tool_voltage") &&
                !code.Contains("set_input_actions_to_default"), path + " one SCHUNK declaration, no unrelated setup");
            int pos = code.IndexOf("movej(", StringComparison.Ordinal);
            Check(pos > 0 && code.Contains("Initial EGH state") && code.IndexOf("Initial EGH state", StringComparison.Ordinal) < pos, path + " preflight before motion");
            foreach (var op in order)
            {
                pos = code.IndexOf(op, pos + 1, StringComparison.Ordinal);
                if (pos < 0) break;
            }
            Check(pos > 0, path + " move / command / wait / feedback order");
        }
        void Direct(string path, int gripCount, int openCount)
        {
            string code = Code();
            File.WriteAllText(Path.ChangeExtension(destination, path + ".txt"), code);
            var station = EghConnection.Load("DDU-UR10-Ginger");
            Check(!code.Contains("rpc_factory") && code.Split("modbus_add_signal(").Length == 9 &&
                code.Split(station.Ip).Length == 9 && code.Contains("ddu_initial("), path + " direct 1.2.1 using profile");
            Check(code.Split("ddu_begin(-31744, 1024)").Length == gripCount + 1 &&
                  code.Split("ddu_begin(-32000, 768)").Length == openCount + 1,
                  path + " SCHUNK words match 1.2.1 export");
            int move = code.LastIndexOf("movej(", StringComparison.Ordinal);
            int start = code.LastIndexOf("ddu_begin(", StringComparison.Ordinal);
            int wait = code.LastIndexOf("sleep(EghWait", StringComparison.Ordinal);
            int join = code.LastIndexOf("join ddu_worker", StringComparison.Ordinal);
            Check(move > 0 && start > move && wait > start && join > wait && code.LastIndexOf("ddu_finish(", StringComparison.Ordinal) > join,
                path + " arrival, action, animation interval, handshake and result");
            CheckCode(gripCount + openCount);
        }
        Check(!Code().Contains("rpc_factory"), "manual preview has no EGH hardware calls");
        CheckCode(2);
        action.DirectEgh = false;
        action.ExportEgh = true;
        action.ExpireSolution(false);
        Solve(doc);
        Hardware("manual", "movej(", ".cmdRelease(0)", "sleep(", "ddu_egh_done()", "movej(", "movej(", "movej(", ".cmdGrip(", "sleep(", "ddu_egh_done()");
        CheckCode(2);
        Check(Code().Split(".cmdGrip(").Length == 2 && Code().Split(".cmdRelease(").Length == 2,
            "repeated widths do not repeat hardware actions");
        double legacyDuration = Duration();
        action.DirectEgh = true;
        action.ExpireSolution(false);
        Solve(doc);
        Direct("modbusManual", 1, 1);
        double end = Duration();
        Check(Math.Abs(end - legacyDuration) < .001, "same manual simulation timeline");
        Verify("manual closed", 0, 0);
        Verify("manual moving", end - .81, 78);
        Verify("manual halfway", end - .4, 39);
        Verify("manual end", end, 0);
        Verify("manual rewind", end - .6, 58.5);
        widths.PersistentData.Clear();
        for (int i = 0; i < count; i++) widths.PersistentData.Append(new GH_Number(i == count - 1 ? 32 : 0));
        widths.ExpireSolution(false);
        Solve(doc);
        Check(Out(action,1).Count == 0 && action.RuntimeMessageLevel == GH_RuntimeMessageLevel.Error, "ambiguous hardware gap rejected");
        action.ExportEgh = false;
        action.ExpireSolution(false);
        Solve(doc);
        CheckCode(1);
        Verify("partial travel", Duration(), 32);
        Verify("partial halfway", Duration() - .4 * 32 / 78, 16);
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
        Check(!Code().Contains("rpc_factory"), "old recording defaults to preview");
        rec.DirectEgh = false;
        rec.ExportEgh = true;
        rec.ExpireSolution(false);
        Solve(doc);
        Hardware("recording", "movej(", "movej(", "movej(", "movej(", ".cmdRelease(0)", "sleep(", "ddu_egh_done()");
        CheckCode(1);
        legacyDuration = Duration();
        rec.DirectEgh = true;
        rec.ExpireSolution(false);
        Solve(doc);
        Direct("modbusRecorded", 0, 1);
        end = Duration();
        Check(Math.Abs(end - legacyDuration) < .001, "same recorded simulation timeline");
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
        Check(Out(cp,0).Count == 0 && Out(cp,1).Count == 0 && Messages(cp).Contains("Zone 0"), "hardware export rejects blended action targets: " + Messages(cp));
        rec.Params.Input[5].RemoveAllSources();
        rec.ExpireSolution(false);
        Solve(doc);
        Check(Code().Contains("ddu_begin(-32000, 768)"), "export restored after clearing fly-by zone");
        var saved = new GH_LooseChunk("saved");
        rec.Write(saved);
        var copy = new RecordTargets();
        copy.CreateAttributes();
        copy.Read(saved);
        Check(copy.ExportEgh, "explicit recorder export preference persists");
        var old = new GH_LooseChunk("action");
        action.DirectEgh = false;
        action.ExportEgh = true;
        action.Write(old);
        var manualCopy = new EghAction();
        manualCopy.CreateAttributes();
        manualCopy.Read(old);
        Check(manualCopy.ExportEgh, "explicit manual export preference persists");
        var api = RobotBinding.RequireApi();
        string temp = Path.Combine(Path.GetTempPath(), "ddu-example-" + Guid.NewGuid().ToString("N") + ".json");
        var profile = Core.Teleop.CellConfig.Ginger();
        profile.Save(temp);
        EghConnection.Save(temp, "192.0.2.22", 3);
        var changed = Core.Teleop.CellConfig.Load(temp);
        Check(changed.Gripper.TurckIp == "192.0.2.22" && changed.Gripper.IoLinkPort == 3 && changed.RobotIp == profile.RobotIp,
            "TURCK profile change persists and keeps robot address");
        try { EghConnection.Save(temp, "192.0.2.22\"bad", 1); Check(false, "bad address accepted"); }
        catch (ArgumentException) { Check(true, "invalid address rejected"); }
        var alternate = api.EghSequence(Out(open,0).Single(), [78,0], .8, false, [false,false],
            ("DDU-UR10-Ginger", changed.Gripper.TurckIp, changed.Gripper.IoLinkPort));
        var setup = ((System.Collections.IEnumerable)alternate.Commands[1].ScriptVariable()).Cast<object>().First();
        var get = setup.GetType().GetMethod("TryGetDeclaration")!;
        object?[] parameters = [Enum.Parse(get.GetParameters()[0].ParameterType, "UR"), null];
        get.Invoke(setup, parameters);
        string declaration = (string)parameters[1]!;
        Check(declaration.Contains("192.0.2.22") && declaration.Contains("255, 2081, 3") &&
              declaration.Contains("255, 33, 2") && declaration.Contains("MOD_CMD_3") &&
              declaration.Contains("valid[11]"), "changed gateway and port remap Modbus registers and validity bit");
        var held = api.EghSequence(Out(open,0).Single(), [78, 32, 32, 78], .8, false, [false,true,true,false], null);
        Check(held.Commands[1].ToString()!.Contains("Group") && held.Commands[3].ToString()!.Contains("Group"),
            "confirmed intermediate grasp and release are hardware groups");
    }
}
