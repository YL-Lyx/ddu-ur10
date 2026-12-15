using System.Drawing;
using System.Reflection;
using DDU.UR10.GH.Components.Agent;
using DDU.UR10.GH.Components.Teleop;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;

namespace DDU.UR10.GH.Smoke;

/// <summary>The Agent group of the Ginger definition, and adding it to a saved definition without touching the rest.</summary>
internal static partial class Smoke
{
    const string AgentNotes =
        "8. Agent (Claude, Codex): right-click Agent Connector > Connect Claude\n" +
        "   Desktop, Codex or Claude Code (once per PC). Access: Read, Edit (may\n" +
        "   change this definition; Ctrl+Z undoes), Robot (confirm: you approve\n" +
        "   each move) or Robot (direct). Off: select it, Ctrl+E.";

    internal sealed record AgentGroupObjects(GH_ValueList Access, AgentConnectorComponent Agent, GH_Group Group);

    /// <summary>The connector as a user places it: the component and its Access list (Read). It finds UR Teleop itself.</summary>
    static AgentGroupObjects AddAgentGroup(GH_Document doc, float x, float y)
    {
        var agent = new AgentConnectorComponent();
        agent.CreateAttributes();
        agent.Attributes.Pivot = new PointF(x + 220, y + 40);
        doc.AddObject(agent, false);
        var access = AgentConnectorComponent.CreateAccessList(doc, agent);
        var g = new GH_Group { NickName = "6  Agent Connector (Claude, Codex)", Colour = Color.FromArgb(150, 240, 225, 170) };
        g.CreateAttributes();
        g.AddObject(access.InstanceGuid);
        g.AddObject(agent.InstanceGuid);
        doc.AddObject(g, false);
        return new AgentGroupObjects(access, agent, g);
    }

    /// <summary>Lets GH_DocumentIO read our components headless (the plugin is not in the component server here).</summary>
    static void RegisterPluginProxies()
    {
        var proxy = typeof(GH_Document).Assembly.GetType("Grasshopper.Kernel.GH_CompiledObjectProxy")!;
        var ctor = proxy.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .First(c => c.GetParameters() is [{ ParameterType: var t }, { ParameterType: var lib }]
                        && t.IsAssignableFrom(typeof(TeleopComponent)) && lib == typeof(GH_AssemblyInfo));
        // With the plugin's own assembly info, a saved file lists DDU UR10 as its plugin, as when Rhino saves it.
        var info = new DDU_UR10Info();
        if (Grasshopper.Instances.ComponentServer.FindAssembly(DDU_UR10Info.AssemblyId) == null)
            Grasshopper.Instances.ComponentServer.AddProxyLibraryInfo(info);
        foreach (var type in typeof(TeleopComponent).Assembly.GetTypes()
                     .Where(t => !t.IsAbstract && typeof(IGH_DocumentObject).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null))
        {
            IGH_DocumentObject instance;
            try { instance = (IGH_DocumentObject)Activator.CreateInstance(type)!; }
            catch (Exception) { continue; }
            if (Grasshopper.Instances.ComponentServer.ObjectProxies.Any(x => x.Guid == instance.ComponentGuid)) continue;
            Grasshopper.Instances.ComponentServer.AddProxy((IGH_ObjectProxy)ctor.Invoke([instance, info]));
        }
    }

    /// <summary>Saves like Grasshopper; if that fails, names the objects that cannot be written.</summary>
    static bool SaveDocument(GH_Document doc, string path)
    {
        if (new GH_DocumentIO(doc).SaveQuiet(path)) return true;
        Console.WriteLine("    SaveQuiet failed; checking each object");
        foreach (var o in doc.Objects)
        {
            var a = new GH_IO.Serialization.GH_Archive();
            a.CreateNewRoot(true);
            bool ok;
            try { ok = a.AppendObject(o, "Object"); }
            catch (Exception e) { ok = false; Console.WriteLine($"    {o.Name} ({o.GetType().Name}) threw {e.Message}"); }
            if (!ok) Console.WriteLine($"    cannot write {o.Name} ({o.GetType().FullName})");
        }
        var archive = new GH_IO.Serialization.GH_Archive();
        archive.CreateNewRoot(true);
        bool appended = archive.AppendObject(doc, "Definition");
        Console.WriteLine($"    archive of the whole document: {appended}; file {path}, folder exists {Directory.Exists(Path.GetDirectoryName(path))}");
        return false;
    }

    /// <summary>
    /// Opens a saved Ginger definition, adds the Agent group under everything else, wired to its UR Teleop, adds step 8
    /// to the Notes panel, and saves it as <paramref name="destination"/>. Nothing else in the file changes.
    /// </summary>
    static void AddAgentTo(string source, string destination)
    {
        RegisterPluginProxies();
        var io = new GH_DocumentIO();
        if (!io.Open(source)) throw new IOException("Cannot read " + source);
        using var doc = io.Document;
        var before = doc.Objects.Select(o => o.InstanceGuid).ToHashSet();
        var archive = new GH_IO.Serialization.GH_Archive();
        archive.ReadFromFile(source);
        int stored = archive.GetRootNode.FindChunk("Definition").FindChunk("DefinitionObjects").GetInt32("ObjectCount");
        Check(stored == doc.ObjectCount, $"every object of the file was read ({doc.ObjectCount} of {stored})");
        if (stored != doc.ObjectCount) return;
        if (doc.Objects.OfType<AgentConnectorComponent>().Any())
        {
            Check(false, "the file already has an Agent Connector: nothing to add");
            return;
        }
        var teleops = doc.Objects.OfType<TeleopComponent>().ToList();
        Check(teleops.Count == 1, $"one UR Teleop ({teleops.Count})");
        if (teleops.Count != 1) return;
        var tele = teleops[0];

        var boxes = doc.Objects.Where(o => o.Attributes is not null).Select(o => o.Attributes.Bounds).ToList();
        float bottom = boxes.Max(b => b.Bottom);
        float x = Math.Max(boxes.Min(b => b.Left), tele.Attributes.Pivot.X - 200);
        var added = AddAgentGroup(doc, x, bottom + 80);

        var notes = doc.Objects.OfType<GH_Panel>().FirstOrDefault(p => p.NickName == "Notes");
        bool notesChanged = false;
        if (notes is not null && !notes.UserText.Contains("8. Agent", StringComparison.Ordinal))
        {
            notes.UserText = notes.UserText.TrimEnd() + "\n\n" + AgentNotes;
            var b = notes.Attributes.Bounds;
            notes.Attributes.Bounds = new RectangleF(b.X, b.Y, b.Width, b.Height + 110);
            notesChanged = true;
        }

        doc.Enabled = true;
        Solve(doc);
        string status = Out(added.Agent, 0) is [GH_String st] ? st.Value : "";
        Check(added.Agent.Message == "Read" && added.Agent.RuntimeMessageLevel == GH_RuntimeMessageLevel.Blank
              && status.Contains("found in this document"),
            $"Agent Connector added: Read, finds the file's UR Teleop, no warning or error ({added.Agent.Message})");

        foreach (var o in added.Group.ObjectIDs.Select(id => doc.FindObject(id, true)).Append(added.Group))
        {
            o.Attributes.ExpireLayout();
            o.Attributes.PerformLayout();
        }
        if (notesChanged)
        {
            notes!.Attributes.ExpireLayout();
            notes.Attributes.PerformLayout();
        }
        if (!SaveDocument(doc, destination)) throw new IOException(destination);
        Console.WriteLine("Saved " + destination);
        added.Agent.Locked = true;     // after saving (Locked is saved): frees the server for the read-back copy

        var back = new GH_DocumentIO();
        if (!back.Open(destination)) throw new IOException("Cannot read back " + destination);
        using var loaded = back.Document;
        var ids = loaded.Objects.Select(o => o.InstanceGuid).ToHashSet();
        Check(before.IsSubsetOf(ids) && loaded.ObjectCount == before.Count + 3,
            $"read back: all {before.Count} objects of the file kept, 3 added ({loaded.ObjectCount})");
        var agent = loaded.Objects.OfType<AgentConnectorComponent>().Single();
        var accessBack = loaded.Objects.OfType<GH_ValueList>().Single(l => l.NickName == "Access");
        Check(accessBack.FirstSelectedItem.Name == "Read" && agent.Params.Input[0].Sources.Single() == accessBack
              && agent.Params.Input[1].SourceCount == 0 && !agent.Locked,
            "saved: Access Read wired, no Session wire, enabled");
        loaded.Enabled = true;
        Solve(loaded);
        Pump(0.3);
        var teleBack = loaded.Objects.OfType<TeleopComponent>().Single();
        Check(teleBack.Session is null && agent.Message == "Read"
              && loaded.Objects.OfType<GH_ValueList>().Count(l => l.NickName == "Access") == 1,
            "opened file: no teleop session, Agent Read, no second Access list");
        agent.Locked = true;
        Console.WriteLine("Notes: " + (notesChanged ? "step 8 added" : notes is null ? "no Notes panel" : "already had step 8"));
    }
}
