using DDU.UR10.GH.Components.Teleop;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;

namespace DDU.UR10.GH.Smoke;

internal static partial class Smoke
{
    /// <summary>
    /// --check-definition &lt;gh&gt; [&lt;code-prefix&gt;]: opens a saved definition read-only, with every Run toggle off and
    /// every Mode list on Sim, solves it and checks its EGH components; then exports the recordings in memory for both
    /// backends. The file is never saved. Point DDU_UR10_CELLS at profiles with unreachable addresses.
    /// </summary>
    static void CheckDefinition(string path, string? codePrefix)
    {
        var stored = new GH_Archive();
        if (!stored.ReadFromFile(path)) throw new IOException("Cannot read " + path);
        var before = File.GetLastWriteTimeUtc(path);
        RegisterPluginProxies();
        var io = new GH_DocumentIO();
        if (!io.Open(path)) throw new IOException("Cannot open " + path);
        using var doc = io.Document;
        int count = stored.GetRootNode.FindChunk("Definition").FindChunk("DefinitionObjects").GetInt32("ObjectCount");
        Check(count == doc.ObjectCount, $"every object read ({doc.ObjectCount} of {count})");
        foreach (var toggle in doc.Objects.OfType<GH_BooleanToggle>().Where(t => t.NickName == "Run")) toggle.Value = false;
        foreach (var list in doc.Objects.OfType<GH_ValueList>().Where(l => l.NickName == "Mode"))
        {
            int sim = list.ListItems.FindIndex(i => i.Name == "Sim");
            if (sim >= 0) list.SelectItem(sim);
        }
        doc.Enabled = true;
        Solve(doc);
        foreach (var c in doc.Objects.OfType<IGH_Component>())
            Console.WriteLine($"{c.Name} [{c.NickName}] {c.Message} {(c.Params.Output.Count > 0 ? Out(c, 0).Count : 0)}: {Messages(c)}");

        foreach (var panel in doc.Objects.OfType<GH_Panel>())
            Console.WriteLine($"--- panel [{panel.NickName}]\n{panel.UserText}\n---");
        var recorders = doc.Objects.OfType<RecordTargets>().ToList();
        var actions = doc.Objects.OfType<EghAction>().ToList();
        // Only programs whose targets come from Record Targets or from Create Target fed by EGH Action.
        bool Egh(IGH_DocumentObject o, int depth) => depth < 4 && (o is RecordTargets or EghAction ||
            o is IGH_Component c && c.Params.Input.SelectMany(i => i.Sources).Any(src => Egh(src.Attributes.GetTopLevel.DocObject, depth + 1)));
        var programs = doc.Objects.OfType<IGH_Component>().Where(c => c.ComponentGuid == new Guid("7E7D6476-7667-493E-8BCD-88244BB16138")
            && c.Params.Input[2].Sources.Any(src => Egh(src.Attributes.GetTopLevel.DocObject, 0))).ToList();
        Check(recorders.Count + actions.Count > 0, $"{recorders.Count} Record Targets, {actions.Count} EGH Action");
        foreach (var c in recorders.Cast<IGH_Component>().Concat(actions))
            Check(c.RuntimeMessageLevel != GH_RuntimeMessageLevel.Error, $"{c.Name} solves without errors: {Messages(c)}");
        foreach (var p in programs)
            foreach (var w in Out(p, 3).Concat(Out(p, 4))) Console.WriteLine($"{p.NickName} at ({p.Attributes.Pivot.X:F0}, {p.Attributes.Pivot.Y:F0}): {w}");
        foreach (var p in programs)
            Check(Out(p, 3).Count == 0 && Out(p, 4).Count == 0 && Out(p, 0).Count == 1, $"Create Program clean: {Messages(p)}");

        string Code(IGH_Component p) => string.Join("\n", Out(p, 1).Cast<GH_String>().Select(s => s.Value)).ReplaceLineEndings("\n");
        foreach (var rec in recorders)
        {
            var kept = new GH_LooseChunk("before");
            rec.Write(kept);
            int points = kept.GetInt32("Count");
            Check(points > 0 && Out(rec, 0).Count == points, $"Record Targets keeps its {points} recorded poses as targets");
            var saved = rec.Export;
            foreach (var export in new[] { EghExport.UrCap102, EghExport.DirectModbus })
            {
                rec.Export = export;
                rec.ExpireSolution(false);
                Solve(doc);
                var program = programs.FirstOrDefault(p => p.Params.Input[2].Sources.Any(s => s.Attributes.GetTopLevel.DocObject == rec));
                string code = program == null ? "" : Code(program);
                Check(rec.RuntimeMessageLevel != GH_RuntimeMessageLevel.Error && code.Contains("ddu_egh_start(") && code.Contains("ddu_egh_end()"),
                    $"recording exports for {export}: {Messages(rec)} {(program == null ? "" : Messages(program))}");
                if (codePrefix != null && code.Length > 0)
                    File.WriteAllText($"{codePrefix}.{(export == EghExport.DirectModbus ? "modbusRecorded" : "recording")}.txt", code);
            }
            rec.Export = saved;
            var after = new GH_LooseChunk("after");
            rec.Write(after);
            Check(after.GetInt32("Count") == points && Enumerable.Range(0, points).All(i => after.GetString("Point", i) == kept.GetString("Point", i)),
                "recorded poses unchanged");
        }
        Check(File.GetLastWriteTimeUtc(path) == before, "the definition file was not written");
    }
}

internal static partial class Smoke
{
    internal const string EghNotes =
        "9. Gripper code: right-click Record Targets > Gripper code.\n" +
        "   Preview (default) only animates. Direct Modbus (TURCK) or\n" +
        "   SCHUNK URCap 1.0.2 adds the EGH commands to the program.\n" +
        "   Record a pose after the jaws stop; every gripper pose needs\n" +
        "   Zone 0. Read docs/egh_hardware.md before running it on Ginger.";

    /// <summary>
    /// --teleop-notes &lt;gh&gt; &lt;new gh&gt;: copies the definition with the gripper-code paragraph added to its Notes panel.
    /// The document is not solved before saving; every object and every recorded pose is kept.
    /// </summary>
    static void TeleopNotes(string source, string destination)
    {
        if (File.Exists(destination)) throw new IOException("Choose a new path: " + destination);
        RegisterPluginProxies();
        var io = new GH_DocumentIO();
        if (!io.Open(source)) throw new IOException("Cannot read " + source);
        using var doc = io.Document;
        var ids = doc.Objects.Select(o => o.InstanceGuid).ToHashSet();
        string Points(GH_Document d)
        {
            var chunk = new GH_LooseChunk("points");
            d.Objects.OfType<RecordTargets>().Single().Write(chunk);
            return string.Join("|", Enumerable.Range(0, chunk.GetInt32("Count")).Select(i => chunk.GetString("Point", i)));
        }
        string points = Points(doc);
        var notes = doc.Objects.OfType<GH_Panel>().Single(p => p.NickName == "Notes");
        if (notes.UserText.Contains("9. Gripper code", StringComparison.Ordinal))
        {
            Check(false, "Notes already have the gripper-code paragraph: nothing to do");
            return;
        }
        notes.UserText = notes.UserText.TrimEnd() + "\n\n" + EghNotes;
        var b = notes.Attributes.Bounds;
        notes.Attributes.Bounds = new System.Drawing.RectangleF(b.X, b.Y, b.Width, b.Height + 85);
        notes.Attributes.ExpireLayout();
        notes.Attributes.PerformLayout();
        if (!SaveDocument(doc, destination)) throw new IOException(destination);
        Console.WriteLine("Saved " + destination);
        var back = new GH_DocumentIO();
        if (!back.Open(destination)) throw new IOException("Cannot read back " + destination);
        using var loaded = back.Document;
        Check(loaded.ObjectCount == ids.Count && loaded.Objects.All(o => ids.Contains(o.InstanceGuid)), $"all {ids.Count} objects kept");
        Check(Points(loaded) == points, "recorded poses kept");
        Check(loaded.Objects.OfType<GH_BooleanToggle>().Where(t => t.NickName == "Run").All(t => !t.Value), "Run is off");
        Check(loaded.Objects.OfType<GH_Panel>().Single(p => p.NickName == "Notes").UserText.ReplaceLineEndings("\n").EndsWith(EghNotes, StringComparison.Ordinal), "Notes updated");
    }
}
