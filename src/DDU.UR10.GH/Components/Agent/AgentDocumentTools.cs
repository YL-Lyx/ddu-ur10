using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using DDU.UR10.Core.Agent;
using DDU.UR10.Core.Os;
using DDU.UR10.GH.Components.Teleop;
using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using static DDU.UR10.GH.Components.Agent.Args;

namespace DDU.UR10.GH.Components.Agent;

/// <summary>Tools that read Rhino and Grasshopper (group "read") and change the GH document (group "edit").</summary>
internal static class AgentDocumentTools
{
    public static void Register(McpServer s, AgentContext ctx)
    {
        // ---------------------------------------------------------------- Rhino (read)
        s.Add(new McpTool
        {
            Name = "rhino_document",
            Group = "read",
            ReadOnly = true,
            Description = "The open Rhino document: file, units, tolerance, layers and the ids of the selected objects.",
            Handler = (_, _) => Ui.Run(() =>
            {
                var doc = RhinoDoc.ActiveDoc ?? throw new InvalidOperationException("No Rhino document is open.");
                var layers = doc.Layers.Where(l => !l.IsDeleted).Take(300)
                    .Select(l => new { name = l.FullPath, visible = l.IsVisible, locked = l.IsLocked, objects = doc.Objects.FindByLayer(l)?.Length ?? 0 });
                var selected = doc.Objects.GetSelectedObjects(false, false).Take(200).Select(o => o.Id).ToArray();
                return McpToolResult.Json(new
                {
                    file = doc.Path ?? "(not saved)",
                    units = doc.ModelUnitSystem.ToString(),
                    tolerance = doc.ModelAbsoluteTolerance,
                    objects = doc.Objects.Count,
                    layers,
                    selected,
                });
            }),
        });

        s.Add(new McpTool
        {
            Name = "rhino_objects",
            Group = "read",
            ReadOnly = true,
            Description = "Rhino objects by id, by layer, or the selection: type, layer, name, bounding box and key geometry " +
                          "(points, curves). Coordinates in document units (see rhino_document).",
            InputSchema = """
                {"type":"object","properties":{
                  "ids":{"type":"array","items":{"type":"string"},"description":"object ids"},
                  "layer":{"type":"string","description":"full layer path"},
                  "selected":{"type":"boolean","description":"the selected objects"},
                  "limit":{"type":"integer","default":50}}}
                """,
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = RhinoDoc.ActiveDoc ?? throw new InvalidOperationException("No Rhino document is open.");
                int limit = (int)Math.Clamp(Num(a, "limit") ?? 50, 1, 500);
                IEnumerable<RhinoObject> found;
                if (Get(a, "ids") is { ValueKind: JsonValueKind.Array } ids)
                    found = ids.EnumerateArray().Select(i => Guid.TryParse(i.GetString(), out var g) ? doc.Objects.FindId(g) : null)
                        .Where(o => o is not null)!;
                else if (Str(a, "layer") is { } layer)
                {
                    var l = doc.Layers.FindByFullPath(layer, -1);
                    if (l < 0) throw new ArgumentException($"No layer '{layer}'.");
                    found = doc.Objects.FindByLayer(doc.Layers[l]) ?? [];
                }
                else if (Bool(a, "selected") == true) found = doc.Objects.GetSelectedObjects(false, false);
                else throw new ArgumentException("Give ids, layer or selected: true.");
                var list = found.Take(limit).Select(o => Describe(doc, o)).ToArray();
                return McpToolResult.Json(new { count = list.Length, objects = list });
            }),
        });

        s.Add(new McpTool
        {
            Name = "rhino_view",
            Group = "read",
            ReadOnly = true,
            Description = "A picture (PNG) of the active Rhino viewport, as the user sees it.",
            InputSchema = """{"type":"object","properties":{"width":{"type":"integer","default":1024,"description":"pixels, 256-1600"}}}""",
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = RhinoDoc.ActiveDoc ?? throw new InvalidOperationException("No Rhino document is open.");
                var view = doc.Views.ActiveView ?? throw new InvalidOperationException("Rhino has no viewport open.");
                int w = (int)Math.Clamp(Num(a, "width") ?? 1024, 256, 1600);
                var size = view.ActiveViewport.Size;
                int h = Math.Max(1, (int)Math.Round(w * (double)size.Height / Math.Max(1, size.Width)));
                using var bmp = view.CaptureToBitmap(new Size(w, h)) ?? throw new InvalidOperationException("The viewport could not be captured.");
                using var ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Png);
                return new McpToolResult([McpContent.FromImage(ms.ToArray()),
                    McpContent.FromText($"Viewport '{view.ActiveViewport.Name}', {w} x {h} px.")]);
            }),
        });

        // ---------------------------------------------------------------- Grasshopper (read)
        s.Add(new McpTool
        {
            Name = "gh_document",
            Group = "read",
            ReadOnly = true,
            Description = "The Grasshopper document the Agent Connector is in: every component and parameter with its id, name, " +
                          "position, inputs and outputs (with the wires: source id and output), data counts, values of sliders, " +
                          "toggles, panels and value lists, and errors and warnings. Objects marked protected cannot be edited.",
            InputSchema = """{"type":"object","properties":{"limit":{"type":"integer","default":200}}}""",
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = Doc(ctx);
                int limit = (int)Math.Clamp(Num(a, "limit") ?? 200, 1, 1000);
                var guard = Protected(doc);
                var objects = doc.Objects.Where(o => o is not GH_Group).Take(limit).Select(o => Describe(o, guard)).ToArray();
                var groups = doc.Objects.OfType<GH_Group>().Select(g => new { id = g.InstanceGuid, name = g.NickName, members = g.ObjectIDs }).ToArray();
                return McpToolResult.Json(new
                {
                    file = doc.FilePath ?? "(not saved)",
                    count = doc.ObjectCount,
                    objects,
                    groups,
                });
            }),
        });

        s.Add(new McpTool
        {
            Name = "gh_values",
            Group = "read",
            ReadOnly = true,
            Description = "The data in one Grasshopper parameter: a component output (default), a component input, or a " +
                          "floating parameter. Numbers, text, points, planes and lines as values; other geometry as type and " +
                          "bounding box. Use it to read the outputs of any component, the vision components included.",
            InputSchema = """
                {"type":"object","properties":{
                  "id":{"type":"string"},
                  "param":{"type":["string","integer"],"description":"name, nickname or index; default 0"},
                  "side":{"type":"string","enum":["output","input"],"default":"output"},
                  "limit":{"type":"integer","default":50}},
                 "required":["id"]}
                """,
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = Doc(ctx);
                var obj = Find(doc, Id(a));
                bool input = Str(a, "side") == "input";
                var p = Param(obj, Get(a, "param"), input);
                int limit = (int)Math.Clamp(Num(a, "limit") ?? 50, 1, 1000);
                var items = new List<object>();
                foreach (var path in p.VolatileData.Paths)
                {
                    var branch = p.VolatileData.get_Branch(path);
                    for (int i = 0; i < branch.Count && items.Count < limit; i++)
                        items.Add(new { path = path.ToString(), index = i, value = Value(branch[i] as IGH_Goo) });
                    if (items.Count >= limit) break;
                }
                return McpToolResult.Json(new
                {
                    param = p.Name,
                    type = p.TypeName,
                    count = p.VolatileDataCount,
                    paths = p.VolatileData.PathCount,
                    shown = items.Count,
                    items,
                });
            }),
        });

        // ---------------------------------------------------------------- Grasshopper (edit)
        s.Add(new McpTool
        {
            Name = "gh_add",
            Group = "edit",
            Description = "Adds a component or parameter by its name as shown in Grasshopper (e.g. 'Number Slider', 'Panel', " +
                          "'Construct Point', 'Move'). Give category when the name is ambiguous. One undo step.",
            InputSchema = """
                {"type":"object","properties":{
                  "name":{"type":"string"},
                  "category":{"type":"string","description":"tab, e.g. Params, Maths, Vector, Robots, DDU UR10"},
                  "x":{"type":"number"},"y":{"type":"number"},
                  "nickname":{"type":"string"}},
                 "required":["name"]}
                """,
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = Doc(ctx);
                string name = Str(a, "name") ?? throw new ArgumentException("Give name.");
                string? category = Str(a, "category");
                var proxies = Instances.ComponentServer.ObjectProxies
                    .Where(p => !p.Obsolete && p.Exposure != GH_Exposure.hidden)
                    .Where(p => string.Equals(p.Desc.Name, name, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(p.Desc.NickName, name, StringComparison.OrdinalIgnoreCase))
                    .Where(p => category is null || string.Equals(p.Desc.Category, category, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var exact = proxies.Where(p => string.Equals(p.Desc.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (exact.Count > 0) proxies = exact;
                if (proxies.Count == 0) return McpToolResult.Error($"No component or parameter called '{name}'" + (category is null ? "." : $" in {category}."));
                if (proxies.Count > 1)
                    return McpToolResult.Error("Several match; give category: " +
                        string.Join("; ", proxies.Select(p => $"{p.Desc.Name} ({p.Desc.Category} > {p.Desc.SubCategory})")));
                var obj = proxies[0].CreateInstance() ?? throw new InvalidOperationException("Could not create " + name);
                if (obj is AgentConnectorComponent or TeleopComponent or GripperComponent)
                    return McpToolResult.Error($"Only the user adds {obj.Name}: it connects to the robot or to agents.");
                obj.CreateAttributes();
                var (x, y) = FreeSpot(doc);
                obj.Attributes.Pivot = new PointF((float)(Num(a, "x") ?? x), (float)(Num(a, "y") ?? y));
                if (Str(a, "nickname") is { } nick) obj.NickName = nick;
                doc.AddObject(obj, false);
                doc.UndoUtil.RecordAddObjectEvent("Agent: add " + obj.Name, obj);
                obj.Attributes.ExpireLayout();
                obj.Attributes.PerformLayout();
                if (obj is IGH_ActiveObject active) active.ExpireSolution(true);
                Instances.RedrawCanvas();
                return McpToolResult.Json(Describe(obj, Protected(doc)));
            }),
        });

        s.Add(new McpTool
        {
            Name = "gh_connect",
            Group = "edit",
            Description = "Wires an output to an input: from_id (+ from_output, a component's output name, nickname or index) " +
                          "to to_id (+ to_input). Floating parameters, sliders and panels need no output or input. One undo step.",
            InputSchema = """
                {"type":"object","properties":{
                  "from_id":{"type":"string"},"from_output":{"type":["string","integer"]},
                  "to_id":{"type":"string"},"to_input":{"type":["string","integer"]}},
                 "required":["from_id","to_id"]}
                """,
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = Doc(ctx);
                var source = Param(Find(doc, Id(a, "from_id")), Get(a, "from_output"), input: false);
                var targetObj = Find(doc, Id(a, "to_id"));
                Guard(doc, targetObj);
                var target = Param(targetObj, Get(a, "to_input"), input: true);
                if (target.Sources.Contains(source)) return McpToolResult.Text("Already connected.");
                doc.UndoUtil.RecordWireEvent("Agent: connect", target);
                target.AddSource(source);
                target.ExpireSolution(true);
                Instances.RedrawCanvas();
                return McpToolResult.Json(new { connected = $"{Label(source)} -> {Label(target)}" });
            }),
        });

        s.Add(new McpTool
        {
            Name = "gh_disconnect",
            Group = "edit",
            Description = "Removes wires into an input: to_id (+ to_input); with from_id (+ from_output) only that wire, " +
                          "otherwise all wires into the input. One undo step.",
            InputSchema = """
                {"type":"object","properties":{
                  "to_id":{"type":"string"},"to_input":{"type":["string","integer"]},
                  "from_id":{"type":"string"},"from_output":{"type":["string","integer"]}},
                 "required":["to_id"]}
                """,
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = Doc(ctx);
                var targetObj = Find(doc, Id(a, "to_id"));
                Guard(doc, targetObj);
                var target = Param(targetObj, Get(a, "to_input"), input: true);
                doc.UndoUtil.RecordWireEvent("Agent: disconnect", target);
                int n;
                if (Str(a, "from_id") is not null)
                {
                    var source = Param(Find(doc, Id(a, "from_id")), Get(a, "from_output"), input: false);
                    n = target.Sources.Contains(source) ? 1 : 0;
                    target.RemoveSource(source);
                }
                else
                {
                    n = target.SourceCount;
                    target.RemoveAllSources();
                }
                target.ExpireSolution(true);
                Instances.RedrawCanvas();
                return McpToolResult.Json(new { removed = n, input = Label(target) });
            }),
        });

        s.Add(new McpTool
        {
            Name = "gh_set",
            Group = "edit",
            Description = "Sets a value: a Number Slider (value, optional min and max), a Boolean Toggle (true/false), a Panel " +
                          "(text), a Value List (item name or index), or the stored value of an unwired input or parameter " +
                          "(number, integer, boolean, text, point [x,y,z], vector, plane {origin,x_axis,y_axis}, or a list). One undo step.",
            InputSchema = """
                {"type":"object","properties":{
                  "id":{"type":"string"},
                  "input":{"type":["string","integer"],"description":"for a component: the input"},
                  "value":{},
                  "min":{"type":"number"},"max":{"type":"number"}},
                 "required":["id","value"]}
                """,
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = Doc(ctx);
                var obj = Find(doc, Id(a));
                Guard(doc, obj);
                var value = Get(a, "value") ?? throw new ArgumentException("Give value.");
                int before = doc.UndoServer.UndoCount;
                doc.UndoUtil.RecordGenericObjectEvent("Agent: set " + obj.NickName, obj);
                string done;
                try
                {
                    done = Set(obj, Get(a, "input"), value, Num(a, "min"), Num(a, "max"));
                }
                finally
                {
                    // Grasshopper records stored values itself: keep one undo step per call.
                    int added = doc.UndoServer.UndoCount - before;
                    if (added > 1) doc.UndoUtil.MergeRecords(added);
                }
                Instances.RedrawCanvas();
                return McpToolResult.Text(done);
            }),
        });

        s.Add(new McpTool
        {
            Name = "gh_delete",
            Group = "edit",
            Destructive = true,
            Description = "Deletes objects from the Grasshopper document by id. One undo step (" + OsShell.Shortcut("Z") + " restores them).",
            InputSchema = """{"type":"object","properties":{"ids":{"type":"array","items":{"type":"string"}}},"required":["ids"]}""",
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = Doc(ctx);
                var ids = Get(a, "ids") is { ValueKind: JsonValueKind.Array } arr
                    ? arr.EnumerateArray().Select(x => Guid.TryParse(x.GetString(), out var g) ? g : Guid.Empty).ToList()
                    : throw new ArgumentException("Give ids.");
                var objs = ids.Select(i => Find(doc, i)).Distinct().ToList();
                foreach (var o in objs) Guard(doc, o);
                doc.UndoUtil.RecordRemoveObjectEvent("Agent: delete", objs);
                doc.RemoveObjects(objs, false);
                doc.ScheduleSolution(1);
                Instances.RedrawCanvas();
                return McpToolResult.Json(new { deleted = objs.Select(o => o.NickName).ToArray() });
            }),
        });

        s.Add(new McpTool
        {
            Name = "gh_solve",
            Group = "edit",
            Description = "Recomputes the Grasshopper document (or one object with id) and returns the errors and warnings.",
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"}}}""",
            Handler = (a, _) => Ui.Run(() =>
            {
                var doc = Doc(ctx);
                if (Str(a, "id") is not null && Find(doc, Id(a)) is IGH_ActiveObject one) one.ExpireSolution(false);
                doc.NewSolution(false);
                var problems = doc.Objects.OfType<IGH_ActiveObject>()
                    .SelectMany(o => o.RuntimeMessages(GH_RuntimeMessageLevel.Error).Select(m => new { id = o.InstanceGuid, name = o.NickName, level = "error", text = m })
                        .Concat(o.RuntimeMessages(GH_RuntimeMessageLevel.Warning).Select(m => new { id = o.InstanceGuid, name = o.NickName, level = "warning", text = m })))
                    .Take(100).ToArray();
                return McpToolResult.Json(new { solved = true, problems });
            }, 120),
        });
    }

    // ==================================================================== helpers

    static GH_Document Doc(AgentContext ctx) =>
        ctx.Document() ?? throw new InvalidOperationException("The Agent Connector is not in an open Grasshopper document.");

    static IGH_DocumentObject Find(GH_Document doc, Guid id) =>
        doc.FindObject(id, true) ?? throw new ArgumentException($"No object {id} in the Grasshopper document (see gh_document).");

    /// <summary>A component's input or output by name, nickname or index, or a floating parameter itself.</summary>
    static IGH_Param Param(IGH_DocumentObject obj, JsonElement? which, bool input)
    {
        if (obj is IGH_Param p) return p;
        if (obj is not IGH_Component c) throw new ArgumentException($"{obj.NickName} has no inputs or outputs.");
        var list = input ? c.Params.Input : c.Params.Output;
        string side = input ? "input" : "output";
        if (list.Count == 0) throw new ArgumentException($"{c.NickName} has no {side}s.");
        if (which is null) return list[0];
        var w = which.Value;
        if (w.ValueKind == JsonValueKind.Number)
        {
            int i = w.GetInt32();
            return i >= 0 && i < list.Count ? list[i] : throw new ArgumentException($"{c.NickName} has {list.Count} {side}s.");
        }
        string name = w.GetString() ?? "";
        return list.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault(x => string.Equals(x.NickName, name, StringComparison.OrdinalIgnoreCase))
               ?? throw new ArgumentException($"{c.NickName} has no {side} '{name}'; it has: {string.Join(", ", list.Select(x => x.Name))}.");
    }

    static string Label(IGH_Param p)
    {
        var top = p.Attributes?.GetTopLevel?.DocObject;
        return top is null || ReferenceEquals(top, p) ? p.NickName : $"{top.NickName}.{p.NickName}";
    }

    /// <summary>
    /// Objects the agent may read but never edit: the Agent Connector, UR Teleop, EGH Gripper, and everything wired into
    /// them (so it cannot raise its own permission, switch to Real, start a run or change the tool).
    /// </summary>
    internal static HashSet<Guid> Protected(GH_Document doc)
    {
        var seen = new HashSet<Guid>();
        var todo = new Stack<IGH_DocumentObject>(doc.Objects.Where(o => o is AgentConnectorComponent or TeleopComponent or GripperComponent));
        while (todo.Count > 0)
        {
            var o = todo.Pop();
            if (!seen.Add(o.InstanceGuid)) continue;
            IEnumerable<IGH_Param> inputs = o switch
            {
                IGH_Component c => c.Params.Input,
                IGH_Param p => [p],
                _ => [],
            };
            foreach (var input in inputs)
                foreach (var src in input.Sources)
                    if (src.Attributes?.GetTopLevel?.DocObject is { } up) todo.Push(up);
        }
        return seen;
    }

    static void Guard(GH_Document doc, IGH_DocumentObject obj)
    {
        if (Protected(doc).Contains(obj.InstanceGuid))
            throw new InvalidOperationException($"'{obj.NickName}' is protected: the Agent Connector, UR Teleop, EGH Gripper and " +
                                                "what is wired into them belong to the user. Ask the user to change it.");
    }

    static (float X, float Y) FreeSpot(GH_Document doc)
    {
        var boxes = doc.Objects.Where(o => o.Attributes is not null).Select(o => o.Attributes.Bounds).ToList();
        if (boxes.Count == 0) return (100, 100);
        return (boxes.Min(b => b.Left), boxes.Max(b => b.Bottom) + 40);
    }

    static object Describe(IGH_DocumentObject o, HashSet<Guid> guard)
    {
        object? Wire(IGH_Param src)
        {
            var top = src.Attributes?.GetTopLevel?.DocObject;
            if (top is null) return null;
            string? output = top is IGH_Component c ? src.Name : null;
            return new { id = top.InstanceGuid, output };
        }
        object Port(IGH_Param p, int i, bool input) => input
            ? new { index = i, name = p.Name, nickname = p.NickName, type = p.TypeName, optional = p.Optional, count = p.VolatileDataCount,
                    sources = p.Sources.Select(Wire).Where(x => x is not null).ToArray() }
            : new { index = i, name = p.Name, nickname = p.NickName, type = p.TypeName, optional = false, count = p.VolatileDataCount,
                    sources = Array.Empty<object?>() };

        string kind = o switch
        {
            GH_NumberSlider => "slider",
            GH_BooleanToggle => "toggle",
            GH_Panel => "panel",
            GH_ValueList => "value_list",
            GH_ButtonObject => "button",
            IGH_Component => "component",
            IGH_Param => "param",
            _ => "other",
        };
        object? value = o switch
        {
            GH_NumberSlider sl => new { value = (double)sl.CurrentValue, min = (double)sl.Slider.Minimum, max = (double)sl.Slider.Maximum },
            GH_BooleanToggle t => t.Value,
            GH_Panel pn => pn.UserText.Length > 500 ? pn.UserText[..500] + "…" : pn.UserText,
            GH_ValueList vl => new { selected = vl.FirstSelectedItem?.Name, items = vl.ListItems.Select(x => x.Name).ToArray() },
            GH_ButtonObject b => b.ButtonDown,
            _ => null,
        };
        var messages = o is IGH_ActiveObject act
            ? act.RuntimeMessages(GH_RuntimeMessageLevel.Error).Select(m => "error: " + m)
                .Concat(act.RuntimeMessages(GH_RuntimeMessageLevel.Warning).Select(m => "warning: " + m)).ToArray()
            : [];
        var pivot = o.Attributes?.Pivot ?? PointF.Empty;
        return new
        {
            id = o.InstanceGuid,
            kind,
            name = o.Name,
            nickname = o.NickName,
            category = o.Category,
            subcategory = o.SubCategory,
            x = Math.Round(pivot.X),
            y = Math.Round(pivot.Y),
            @protected = guard.Contains(o.InstanceGuid),
            value,
            inputs = o switch
            {
                IGH_Component c => c.Params.Input.Select((p, i) => Port(p, i, true)).ToArray(),
                IGH_Param p => [Port(p, 0, true)],
                _ => [],
            },
            outputs = o switch
            {
                IGH_Component c => c.Params.Output.Select((p, i) => Port(p, i, false)).ToArray(),
                IGH_Param p => [Port(p, 0, false)],
                _ => [],
            },
            messages,
        };
    }

    static object Describe(RhinoDoc doc, RhinoObject o)
    {
        var g = o.Geometry;
        var box = g.GetBoundingBox(true);
        object? detail = g switch
        {
            Rhino.Geometry.Point pt => new { point = P(pt.Location) },
            LineCurve lc => new { start = P(lc.PointAtStart), end = P(lc.PointAtEnd), length = R(lc.GetLength()) },
            Curve c => new { start = P(c.PointAtStart), end = P(c.PointAtEnd), length = R(c.GetLength()), closed = c.IsClosed, planar = c.IsPlanar() },
            Mesh m => new { vertices = m.Vertices.Count, faces = m.Faces.Count, closed = m.IsClosed },
            Brep b => new { faces = b.Faces.Count, solid = b.IsSolid },
            Extrusion e => new { solid = e.IsSolid },
            TextEntity t => new { text = t.PlainText },
            _ => null,
        };
        return new
        {
            id = o.Id,
            type = o.ObjectType.ToString(),
            layer = doc.Layers[o.Attributes.LayerIndex].FullPath,
            name = o.Attributes.Name,
            box = box.IsValid ? new { min = P(box.Min), max = P(box.Max) } : null,
            detail,
        };
    }

    internal static double[] P(Point3d p) => [R(p.X), R(p.Y), R(p.Z)];
    internal static double[] P(Vector3d v) => [R(v.X), R(v.Y), R(v.Z)];

    /// <summary>A goo as JSON-friendly data.</summary>
    static object? Value(IGH_Goo? goo)
    {
        if (goo is null) return null;
        object? v = goo.ScriptVariable();
        return v switch
        {
            null => null,
            double d => R(d, 6),
            int i => i,
            bool b => b,
            string s => s.Length > 2000 ? s[..2000] + "…" : s,
            Point3d p => P(p),
            Vector3d vec => P(vec),
            Plane pl => new { origin = P(pl.Origin), x_axis = P(pl.XAxis), y_axis = P(pl.YAxis), z_axis = P(pl.ZAxis) },
            Line ln => new { start = P(ln.From), end = P(ln.To) },
            Interval iv => new[] { R(iv.T0), R(iv.T1) },
            Curve c => new { type = "Curve", length = R(c.GetLength()), closed = c.IsClosed, start = P(c.PointAtStart), end = P(c.PointAtEnd), box = Box(c) },
            GeometryBase gb => new { type = gb.ObjectType.ToString(), box = Box(gb) },
            _ => new { type = goo.TypeName, text = Short(goo.ToString()) },
        };
    }

    static object? Box(GeometryBase g)
    {
        var b = g.GetBoundingBox(true);
        return b.IsValid ? new { min = P(b.Min), max = P(b.Max) } : null;
    }

    static string Short(string? s) => s is null ? "" : s.Length > 500 ? s[..500] + "…" : s;

    // ---------------------------------------------------------------- setting values

    static string Set(IGH_DocumentObject obj, JsonElement? input, JsonElement value, double? min, double? max)
    {
        switch (obj)
        {
            case GH_NumberSlider sl:
            {
                if (value.ValueKind != JsonValueKind.Number) throw new ArgumentException("A slider takes a number.");
                double v = value.GetDouble();
                if (min is { } lo) sl.Slider.Minimum = (decimal)lo;
                if (max is { } hi) sl.Slider.Maximum = (decimal)hi;
                if (v < (double)sl.Slider.Minimum || v > (double)sl.Slider.Maximum)
                    throw new ArgumentException($"{v} is outside the slider's range {sl.Slider.Minimum}..{sl.Slider.Maximum}; give min and max.");
                if (v != Math.Round(v) && sl.Slider.DecimalPlaces == 0)
                {
                    sl.Slider.Type = Grasshopper.GUI.Base.GH_SliderAccuracy.Float;
                    sl.Slider.DecimalPlaces = 3;
                }
                sl.SetSliderValue((decimal)v);
                sl.ExpireSolution(true);
                return $"{sl.NickName} = {sl.CurrentValue}";
            }
            case GH_BooleanToggle t:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("A toggle takes true or false.");
                t.Value = value.GetBoolean();
                t.ExpireSolution(true);
                return $"{t.NickName} = {t.Value}";
            case GH_Panel pn:
                pn.UserText = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
                pn.ExpireSolution(true);
                return $"{pn.NickName}: text set";
            case GH_ValueList vl:
            {
                int index = value.ValueKind == JsonValueKind.Number ? value.GetInt32()
                    : vl.ListItems.FindIndex(x => string.Equals(x.Name, value.GetString(), StringComparison.OrdinalIgnoreCase));
                if (index < 0 || index >= vl.ListItems.Count)
                    throw new ArgumentException($"{vl.NickName} has: {string.Join(", ", vl.ListItems.Select(x => x.Name))}.");
                vl.SelectItem(index);
                vl.ExpireSolution(true);
                return $"{vl.NickName} = {vl.ListItems[index].Name}";
            }
            case GH_ButtonObject:
                throw new ArgumentException("A button is pressed by the user, not set.");
        }
        var p = Param(obj, input, input: true);
        if (p.SourceCount > 0) throw new ArgumentException($"{Label(p)} is wired; disconnect it first (gh_disconnect).");
        SetPersistent(p, value);
        (p.Attributes?.GetTopLevel?.DocObject as IGH_ActiveObject ?? p).ExpireSolution(true);
        return $"{Label(p)} set ({p.VolatileDataCount} item(s))";
    }

    static void SetPersistent(IGH_Param p, JsonElement value)
    {
        Type? b = p.GetType();
        while (b is not null && !(b.IsGenericType && b.GetGenericTypeDefinition() == typeof(GH_PersistentParam<>))) b = b.BaseType;
        if (b is null) throw new ArgumentException($"{Label(p)} keeps no values of its own.");
        var gooType = b.GetGenericArguments()[0];
        bool vectorLike = gooType == typeof(GH_Point) || gooType == typeof(GH_Vector);
        List<JsonElement> values = value.ValueKind == JsonValueKind.Array && !(vectorLike && IsTriple(value))
            ? value.EnumerateArray().ToList()
            : [value];
        var setter = b.GetMethod("SetPersistentData", [typeof(object[])])
                     ?? throw new InvalidOperationException("Cannot store values in " + p.TypeName);
        var goos = values.Select(v =>
        {
            // Generic inputs (IGH_Goo, e.g. Addition) take the natural type of the value.
            var type = gooType.IsInterface || gooType.IsAbstract ? Natural(v) : gooType;
            var goo = (IGH_Goo)Activator.CreateInstance(type)!;
            object o = ToDotNet(v, type);
            if (!goo.CastFrom(o)) throw new ArgumentException($"{Label(p)} ({p.TypeName}) cannot take {v.GetRawText()}.");
            return (object)goo;
        }).ToArray();
        setter.Invoke(p, [goos]);
    }

    static Type Natural(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => typeof(GH_Number),
        JsonValueKind.True or JsonValueKind.False => typeof(GH_Boolean),
        JsonValueKind.String => typeof(GH_String),
        JsonValueKind.Array when IsTriple(v) => typeof(GH_Point),
        JsonValueKind.Object when v.TryGetProperty("origin", out _) => typeof(GH_Plane),
        _ => throw new ArgumentException("Unsupported value: " + v.GetRawText()),
    };

    static bool IsTriple(JsonElement v) =>
        v.GetArrayLength() == 3 && v.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Number);

    static object ToDotNet(JsonElement v, Type gooType)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Number:
                return gooType == typeof(GH_Integer) ? v.GetInt32() : v.GetDouble();
            case JsonValueKind.True:
            case JsonValueKind.False:
                return v.GetBoolean();
            case JsonValueKind.String:
                return v.GetString()!;
            case JsonValueKind.Array when IsTriple(v):
            {
                var a = v.EnumerateArray().Select(x => x.GetDouble()).ToArray();
                return gooType == typeof(GH_Vector) ? new Vector3d(a[0], a[1], a[2]) : new Point3d(a[0], a[1], a[2]);
            }
            case JsonValueKind.Object when v.TryGetProperty("origin", out var o):
            {
                static Vector3d V(JsonElement e) { var a = e.EnumerateArray().Select(x => x.GetDouble()).ToArray(); return new Vector3d(a[0], a[1], a[2]); }
                var origin = (Point3d)V(o);
                var x = v.TryGetProperty("x_axis", out var xa) ? V(xa) : Vector3d.XAxis;
                var y = v.TryGetProperty("y_axis", out var ya) ? V(ya) : Vector3d.YAxis;
                return new Plane(origin, x, y);
            }
            default:
                throw new ArgumentException("Unsupported value: " + v.GetRawText());
        }
    }
}
