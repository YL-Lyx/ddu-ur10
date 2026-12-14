using System.Drawing;
using DDU.UR10.GH.Components.Teleop;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;

namespace DDU.UR10.GH.Smoke;

/// <summary>
/// Writes a ready-wired teleop definition: UR Cell, EGH Gripper, UR Teleop and Teleop Recorder with their value lists,
/// toggle, buttons and panels, in labelled groups. Saved with Run off and the gripper simulated, so opening it
/// connects to nothing.
/// </summary>
internal static class Example
{
    const string Notes =
        "DDU UR10 teleop test\n\n" +
        "1. Mode: Sim, Rehearse or Real. Run: true starts.\n" +
        "2. Real, first time: answer the question about the cell limits.\n" +
        "3. Run requests the robot program once (it starts halted).\n" +
        "4. Release the sticks, press L1: armed.\n" +
        "5. Hold L1 and push a stick gently (50 mm/s).\n" +
        "   Let go of L1: the arm stops.\n" +
        "   Hold L1 + Triangle: drive to the home pose.\n" +
        "   L1 + Cross / Circle: close / open the gripper.\n" +
        "   R1 / Square: record / delete a pose.\n" +
        "   Options / Create: faster / slower. Touchpad: status panel.\n" +
        "6. A stop (e-stop, protective stop): resolve the fault, then cycle Run.\n" +
        "7. Run false: the program stops, the arm stays.\n\n" +
        "Real gripper: Gripper mode Real, then Enable (jaws empty).";

    public static int Write(string path)
    {
        var doc = new GH_Document();

        T Add<T>(T obj, float x, float y) where T : IGH_DocumentObject
        {
            obj.CreateAttributes();
            obj.Attributes.Pivot = new PointF(x, y);
            doc.AddObject(obj, false);
            return obj;
        }

        GH_ValueList List(string nick, float x, float y, int selected, params string[] items)
        {
            var v = new GH_ValueList { NickName = nick, ListMode = GH_ValueListMode.DropDown };
            v.ListItems.Clear();
            foreach (string s in items)
                v.ListItems.Add(new GH_ValueListItem(s, int.TryParse(s, out _) ? s : $"\"{s}\""));
            v.SelectItem(selected);
            return Add(v, x, y);
        }

        GH_ButtonObject Button(string nick, float x, float y) => Add(new GH_ButtonObject { NickName = nick }, x, y);

        GH_Panel Panel(string nick, float x, float y, float w, float h, string text = "")
        {
            var p = new GH_Panel { NickName = nick, UserText = text };
            p.CreateAttributes();
            p.Attributes.Bounds = new RectangleF(x, y, w, h);
            p.Attributes.Pivot = new PointF(x, y);
            doc.AddObject(p, false);
            return p;
        }

        void Group(string name, Color colour, params IGH_DocumentObject[] objects)
        {
            var g = new GH_Group { NickName = name, Colour = colour };
            g.CreateAttributes();
            foreach (var o in objects) g.AddObject(o.InstanceGuid);
            doc.AddObject(g, false);
        }

        var notes = Panel("Notes", 40, 40, 330, 300, Notes);

        // 1 Cell
        var cell = Add(new CellComponent(), 520, 80);
        var cellInfo = Panel("Cell info", 640, 40, 420, 140);
        cellInfo.AddSource(cell.Params.Output[1]);
        Group("1  Cell (file in %APPDATA%\\DDU_UR10\\cells)", Color.FromArgb(150, 170, 200, 230), cell, cellInfo);

        // 2 Gripper
        var gMode = List("Gripper mode", 420, 250, 0, "Sim", "Real");
        var enable = Button("Enable", 420, 285);
        var force = List("Force %", 420, 320, 0, "50", "75", "100");
        var gripper = Add(new GripperComponent(), 600, 300);
        var gStatus = Panel("Gripper status", 760, 240, 300, 120);
        gripper.Params.Input[0].AddSource(gMode);
        gripper.Params.Input[1].AddSource(cell.Params.Output[0]);
        gripper.Params.Input[3].AddSource(enable);
        gripper.Params.Input[4].AddSource(force);
        gStatus.AddSource(gripper.Params.Output[2]);
        Group("2  Gripper", Color.FromArgb(150, 200, 230, 200), gMode, enable, force, gripper, gStatus);

        // 3 Teleop
        var mode = List("Mode", 420, 460, 2, "Sim", "Rehearse", "Real");
        var run = Add(new GH_BooleanToggle { NickName = "Run" }, 420, 500);
        run.Value = false;
        var teleop = Add(new TeleopComponent(), 600, 480);
        var status = Panel("Status", 760, 400, 420, 330);
        teleop.Params.Input[1].AddSource(cell.Params.Output[0]);
        teleop.Params.Input[3].AddSource(gripper.Params.Output[0]);
        teleop.Params.Input[4].AddSource(mode);
        teleop.Params.Input[5].AddSource(run);
        status.AddSource(teleop.Params.Output[3]);
        Group("3  UR Teleop (right-click: status panel, controller test)", Color.FromArgb(150, 240, 210, 170), mode, run, teleop, status);

        // 4 Recorder
        var record = Button("Record", 420, 800);
        var undo = Button("Undo", 420, 835);
        var clear = Button("Clear", 420, 870);
        var type = List("Type", 420, 905, 0, "Joint", "Cartesian");
        var recorder = Add(new RecorderComponent(), 600, 850);
        var recInfo = Panel("Recorder info", 760, 800, 420, 80);
        recorder.Params.Input[0].AddSource(teleop.Params.Output[4]);
        recorder.Params.Input[1].AddSource(record);
        recorder.Params.Input[2].AddSource(undo);
        recorder.Params.Input[3].AddSource(clear);
        recorder.Params.Input[4].AddSource(type);
        recInfo.AddSource(recorder.Params.Output[4]);
        Group("4  Teleop Recorder (R1 / Square on the pad)", Color.FromArgb(150, 225, 200, 235), record, undo, clear, type, recorder, recInfo);

        foreach (var o in doc.Objects) o.Attributes.ExpireLayout();
        foreach (var o in doc.Objects) o.Attributes.PerformLayout();
        var io = new GH_DocumentIO(doc);
        if (!io.SaveQuiet(path))
        {
            Console.WriteLine("could not save " + path);
            return 1;
        }
        Console.WriteLine($"wrote {path}: {doc.ObjectCount} objects");
        doc.Dispose();
        return Check(path);
    }

    /// <summary>Reads the file back and checks the wiring and the safe defaults, without solving it.</summary>
    static int Check(string path)
    {
        // Headless, the plugin is not loaded through Grasshopper: register its components so the file can be read back.
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                                                   System.Reflection.BindingFlags.Instance;
        var proxyType = typeof(GH_Document).Assembly.GetType("Grasshopper.Kernel.GH_CompiledObjectProxy");
        var ctors = proxyType?.GetConstructors(all) ?? [];
        var ctor = ctors.FirstOrDefault(c => c.GetParameters() is [{ ParameterType: var t }, ..] && t.IsAssignableFrom(typeof(TeleopComponent)));
        if (ctor is null)
        {
            Console.WriteLine("cannot register the components to read the file back; constructors: " +
                              string.Join("; ", ctors.Select(c => c.ToString())));
            return 1;
        }
        foreach (IGH_DocumentObject o in new IGH_DocumentObject[] { new CellComponent(), new GripperComponent(), new TeleopComponent(), new RecorderComponent() })
            Grasshopper.Instances.ComponentServer.AddProxy((IGH_ObjectProxy)ctor.Invoke(ctor.GetParameters().Length == 1 ? [o] : [o, null]));

        var io = new GH_DocumentIO();
        if (!io.Open(path))
        {
            Console.WriteLine("could not open " + path);
            return 1;
        }
        var doc = io.Document;
        var teleop = doc.Objects.OfType<TeleopComponent>().Single();
        var gripper = doc.Objects.OfType<GripperComponent>().Single();
        var recorder = doc.Objects.OfType<RecorderComponent>().Single();
        doc.Objects.OfType<CellComponent>().Single();
        var run = (GH_BooleanToggle)teleop.Params.Input[5].Sources.Single();
        var mode = (GH_ValueList)teleop.Params.Input[4].Sources.Single();
        var gMode = (GH_ValueList)gripper.Params.Input[0].Sources.Single();
        bool ok = !run.Value && mode.SelectedItems[0].Name == "Real" && gMode.SelectedItems[0].Name == "Sim"
                  && teleop.Params.Input[1].SourceCount == 1 && teleop.Params.Input[3].SourceCount == 1
                  && recorder.Params.Input[0].SourceCount == 1 && doc.Objects.OfType<GH_Group>().Count() == 4;
        Console.WriteLine($"read back: Run {run.Value}, Mode {mode.SelectedItems[0].Name}, Gripper mode {gMode.SelectedItems[0].Name}, " +
                          $"{doc.Objects.OfType<GH_Group>().Count()} groups: {(ok ? "ok" : "WRONG")}");
        doc.Dispose();
        return ok ? 0 : 1;
    }
}
