using System.Drawing;
using System.Reflection;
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
    // Extract only passive mesh data. Never load the tutorial's Remote, scripts or commands.
    static void RobotsExample(string source, string destination)
    {
        if (Path.GetFullPath(source).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a separate example path.");
        var edge = new RunEdge();
        Check(!edge.Observe(true,true) && !edge.Observe(true,true), "saved True cannot request a start");
        Check(!edge.Observe(true,false) && edge.Observe(true,true) && !edge.Observe(true,true), "exactly one request per rising edge");
        edge.Observe(false,false);
        Check(!edge.Observe(true,true), "missing wire cannot request a start");
        var file = new GH_Archive();
        if (!file.ReadFromFile(source)) throw new IOException("Cannot read the tutorial");
        var cluster = file.GetRootNode.FindChunk("Definition").FindChunk("DefinitionObjects")
            .FindChunk("Object", 22).FindChunk("Container");
        var data = new GH_Archive();
        if (!data.Deserialize_Binary(cluster.GetByteArray("ClusterDocument"))) throw new IOException("Invalid cluster");
        var objects = data.GetRootNode.FindChunk("DefinitionObjects");
        var asm = AppDomain.CurrentDomain.GetAssemblies().Single(x => x.GetName().Name == "Robots.Grasshopper");
        using var doc = new GH_Document { Enabled = true };
        T Place<T>(T obj, float x, float y) where T : IGH_DocumentObject
        {
            Add(doc, obj);
            obj.Attributes.Pivot = new PointF(x, y);
            return obj;
        }
        GH_Component Native(string id, int x, int y)
        {
            foreach (var t in asm.GetTypes().Where(t => !t.IsAbstract && typeof(GH_Component).IsAssignableFrom(t)
                && t.GetConstructor(Type.EmptyTypes) != null))
            {
                if (Activator.CreateInstance(t) is not GH_Component c || c.ComponentGuid != new Guid(id)) continue;
                Console.WriteLine($"{c.Name}: {string.Join(", ", c.Params.Input.Select(a=>a.Name))}");
                return Place(c, x,y);
            }
            throw new Exception("Missing Robots component " + id);
        }

        var robot = Native("7722D7E3-98DE-49B5-9B1D-E0D1B938B4A7", 260, 100);
        foreach (var old in robot.Params.Input[0].Sources.ToArray())
        {
            robot.Params.Input[0].RemoveSource(old);
            doc.RemoveObject(old, false);
        }
        var name = Place(new Param_String { NickName="Ginger" }, 70, 100);
        SetText(name, "DDU-UR10-Ginger");
        robot.Params.Input[0].AddSource(name);
        GH_Component Tool(int index, string state, int y)
        {
            var meshParam = new Param_Mesh();
            meshParam.CreateAttributes();
            if (!meshParam.Read(objects.FindChunk("Object", index).FindChunk("Container"))) throw new IOException(state);
            var mesh = new Mesh();
            foreach (var m in meshParam.PersistentData.AllData(true).Cast<GH_Mesh>()) mesh.Append(m.Value);
            if (!mesh.IsValid || mesh.Vertices.Count == 0) throw new Exception("Missing mesh " + state);
            var plane = Plane.WorldXY;
            plane.OriginZ = 187.5;
            plane.Rotate(Math.PI/2, Vector3d.ZAxis);
            mesh.Rotate(Math.PI/2, Vector3d.ZAxis, plane.Origin);
            Console.WriteLine($"{state} {mesh.Vertices.Count} mesh vertices");
            var c = Native("E59E634B-7AD5-4682-B2C1-F18B73AE05C6", 260, y);
            c.NickName = "EGH " + state;
            SetText(c.Params.Input[0], "Drawing_Gripper" + state);
            Set<Param_Plane, GH_Plane>(c.Params.Input[1], new GH_Plane(plane));
            Set<Param_Number, GH_Number>(c.Params.Input[3], new GH_Number(0.95));
            Set<Param_Mesh, GH_Mesh>(c.Params.Input[5], new GH_Mesh(mesh));
            return c;
        }
        var open = Tool(43,"Open",260);
        var close = Tool(44,"Close",435);
        robot.Hidden = true;
        open.Hidden = close.Hidden = true;
        var gr = Place(new RobotsGripper(),530,315);
        gr.Params.Input[0].AddSource(robot.Params.Output[0]);
        gr.Params.Input[1].AddSource(open.Params.Output[0]);
        gr.Params.Input[2].AddSource(close.Params.Output[0]);
        var tele = Place(new RobotsTeleop(),825,155);
        tele.Params.Input[0].AddSource(robot.Params.Output[0]);
        tele.Params.Input[1].AddSource(gr.Params.Output[1]);
        tele.Params.Input[2].AddSource(gr.Params.Output[0]);
        var run = Place(new GH_BooleanToggle { NickName="Run", Value=false }, 635,205);
        tele.Params.Input[4].AddSource(run);
        var rec = Place(new RecordTargets(),1140,365);
        rec.Params.Input[0].AddSource(tele.Params.Output[3]);
        rec.Params.Input[1].AddSource(Place(new GH_ButtonObject { NickName="Record" }, 950,340));
        rec.Params.Input[2].AddSource(Place(new GH_ButtonObject { NickName="Undo" }, 950,395));
        var speed = Place(new Param_Number { NickName="Speed (mm/s)" }, 985, 455);
        Set<Param_Number, GH_Number>(speed,new GH_Number(50));
        rec.Params.Input[4].AddSource(speed);
        var kin = Native("EFDA05EB-B281-4703-9C9E-B5F98A9B2E1D",1140,85);
        kin.Params.Input[0].AddSource(robot.Params.Output[0]);
        kin.Params.Input[1].AddSource(tele.Params.Output[0]);
        SetBool(kin.Params.Input[3],true);
        kin.Hidden = true;
        Solve(doc);
        void Report()
        {
            foreach (var c in doc.Objects.OfType<IGH_Component>())
                Console.WriteLine($"{c.Name}: {Messages(c)} [{string.Join(", ",c.Params.Output.Select(o=>o.VolatileDataCount))}]");
        }
        Report();
        Check(Out(tele,0).Count==1 && Out(tele,2) is [GH_Plane], "Robots target and TCP");
        Check(Out(kin,0).Count>=8, "Robots UR10 links and SCHUNK mesh");
        if(failures!=0) return;
        var program = Native("7E7D6476-7667-493E-8BCD-88244BB16138",1410,285);
        program.Params.Input[1].AddSource(robot.Params.Output[0]);
        program.Params.Input[2].AddSource(rec.Params.Output[0]);
        var simulation = Native("6CE35140-A625-4686-B8B3-B734D9A36CFC",1670,285);
        simulation.Hidden = true;
        simulation.Params.Input[0].AddSource(program.Params.Output[0]);
        Set<Param_Number,GH_Number>(simulation.Params.Input[1],new GH_Number(0));
        foreach (var o in doc.Objects) o.Attributes.ExpireLayout();
        foreach (var o in doc.Objects) o.Attributes.PerformLayout();
        if(!new GH_DocumentIO(doc).SaveQuiet(destination)) throw new IOException(destination);
        Console.WriteLine("Saved " + destination);
        var proxy = typeof(GH_Document).Assembly.GetType("Grasshopper.Kernel.GH_CompiledObjectProxy")!;
        var ctor = proxy.GetConstructors(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)
            .First(c=>c.GetParameters() is [{ ParameterType: var t }, ..] && t.IsAssignableFrom(typeof(TeleopComponent)));
        foreach (var obj in doc.Objects.DistinctBy(o=>o.ComponentGuid))
        {
            if (Grasshopper.Instances.ComponentServer.ObjectProxies.Any(x=>x.Guid==obj.ComponentGuid)) continue;
            var instance = Activator.CreateInstance(obj.GetType());
            Grasshopper.Instances.ComponentServer.AddProxy((IGH_ObjectProxy)ctor.Invoke(ctor.GetParameters().Length == 1 ? [instance] : [instance,null]));
        }
        var io = new GH_DocumentIO();
        if (!io.Open(destination)) throw new IOException("Cannot read back the example.");
        using (var loaded = io.Document)
        {
            var copy = loaded.Objects.OfType<RobotsTeleop>().Single();
            Check(loaded.ObjectCount==doc.ObjectCount && !loaded.Objects.OfType<GH_BooleanToggle>().Single().Value,
                "saved definition has all components and Run off");
            loaded.Enabled = true;
            Solve(loaded);
            Check(copy.Session == null && Out(copy,0).Count==1 && Out(copy,2) is [GH_Plane], "saved definition solves with real meshes and no session");
        }
        run.Value=true;
        run.ExpireSolution(false);
        Solve(doc); Pump(.35); tele.ExpireSolution(false); Solve(doc);
        Check(tele.Session?.Mode == Core.Teleop.TeleopMode.Sim, "Sim session started");
        var session = tele.Session;
        rec.Params.Input[1].RemoveAllSources();
        for(int i=0;i<2;i++)
        {
            SetBool(rec.Params.Input[1],true); Solve(doc);
            SetBool(rec.Params.Input[1],false); Solve(doc);
            if (i==0 && session?.Arm is Core.Teleop.SimArm sim)
            {
                var q = (double[])session.Status!.Q.Clone(); q[0]+=0.01; sim.Teleport(q);
                session.Gripper!.TryStart(Core.Gripper.GripperAction.Close,out _);
                Pump(1.15);gr.ExpireSolution(false);Solve(doc);
            }
        }
        Report();
        foreach (var w in Out(program,3)) Console.WriteLine("Robots warning: " + w);
        var tools = Out(rec,0).Select(t => t.ScriptVariable()).Select(t => t.GetType().GetProperty("Tool")?.GetValue(t))
            .Select(t => t?.GetType().GetProperty("Name")?.GetValue(t)?.ToString()).ToArray();
        Check(tools is ["Drawing_GripperOpen","Drawing_GripperClose"], $"recorded tools {string.Join(", ",tools)}");
        Check(session!=null && tele.Session==session,"same session across tool changes");
        Check(Out(rec,0).Count==2 && Out(rec,1).Count==2,"two recorded targets and widths");
        Check(Out(program,0).Count==1 && Out(program,3).Count==0 && Out(program,4).Count==0 && Out(simulation,0).Count>=8,"Create Program and Program Simulation");
        run.Value=false;run.ExpireSolution(false);Solve(doc);
    }
}
