using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using AppKit;
using Foundation;
using Color = System.Drawing.Color;

// DDU.UR10.MacUi <plugin folder> <Rhino libraries> <Grasshopper libraries> <Robots folder> <folder for the pictures>
//
// What a user of Rhino for Mac sees of the plugin, without starting Rhino: every component is made and drawn, its icon and
// menu are read, its windows are opened, and the preview pictures are drawn, all with the Grasshopper, Eto, Windows Forms
// and System.Drawing libraries inside Rhino for Mac. Nothing is solved: geometry needs Rhino itself.
// Everything is saved as PNG, to look at. Exit code 1 when anything fails.
const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
string plugin = args[0], output = args[4];
string[] folders = [plugin, args[2], args[1], args[3]];
Directory.CreateDirectory(output);
NSApplication.Init();
_ = NSApplication.SharedApplication;
AssemblyLoadContext.Default.Resolving += (context, name) =>
    (from f in folders from e in new[] { ".dll", ".gha" } select Path.Combine(f, name.Name + e))
    .Where(File.Exists).Select(context.LoadFromAssemblyPath).FirstOrDefault();

int failures = 0;
var gha = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(plugin, "DDU_UR10.gha"));
Assembly grasshopper = Load("Grasshopper"), drawing = Load("System.Drawing.Common"), forms = Load("System.Windows.Forms"), vision = Load("DDU.UR10.Vision"), eto = Load("Eto");
Type bitmapType = Class(drawing, "System.Drawing.Bitmap"), graphicsType = Class(drawing, "System.Drawing.Graphics"),
    channelType = Class(grasshopper, "Grasshopper.GUI.Canvas.GH_CanvasChannel");

Console.WriteLine("Pictures");
byte[] rgb = new byte[320 * 200 * 3];
for (int i = 0; i < 320 * 200; i++) (rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2]) = i / 320 < 100 ? ((byte)200, (byte)60, (byte)20) : ((byte)20, (byte)60, (byte)200);
dynamic picture = New(vision, "DDU.UR10.Vision.Imaging.RgbImage", 320, 200, rgb);
Check("colours and rows of a bitmap", () =>
{
    dynamic b = picture.ToBitmap();
    Save(b, "picture bitmap");
    Same(Color.FromArgb(200, 60, 20), b.GetPixel(5, 5), 1);
    Same(Color.FromArgb(20, 60, 200), b.GetPixel(310, 190), 1);
    return "red above, blue below";
});
Check("a JPEG opened for drawing", () =>
{
    var codec = Class(vision, "DDU.UR10.Vision.Imaging.ImageCodec");
    byte[] jpeg = (byte[])codec.GetMethod("EncodeJpeg")!.Invoke(null, [picture, 95])!;
    using var stream = new MemoryStream(jpeg);
    dynamic opened = codec.GetMethod("Open")!.Invoke(null, [stream])!;
    dynamic copy = Activator.CreateInstance(bitmapType, (object)opened)!;
    Same(Color.FromArgb(200, 60, 20), copy.GetPixel(5, 5), 12);
    Same(Color.FromArgb(20, 60, 200), copy.GetPixel(310, 190), 12);
    return $"{copy.Width} x {copy.Height}";
});
object? result = null;
Check("result picture with box, label and mask", () =>
{
    var detection = Class(vision, "DDU.UR10.Vision.Detection2D");
    object d = RuntimeHelpers.GetUninitializedObject(detection);
    void Set(string name, object? value) => detection.GetProperty(name)!.SetValue(d, value);
    Set("Class", "wooden block"); Set("ClassId", 1); Set("Score", 0.87); Set("Model", "");
    Set("Box", New(vision, "DDU.UR10.Vision.Box2D", 160.0, 100.0, 160.0, 100.0, 0.0));
    Set("Mask", New(vision, "DDU.UR10.Vision.Mask2D", 100, 60, 60, 80, Enumerable.Repeat((byte)1, 60 * 80).ToArray()));
    Set("Keypoints", Array.CreateInstance(Class(vision, "DDU.UR10.Vision.Keypoint2D"), 0));
    var list = Array.CreateInstance(detection, 1);
    list.SetValue(d, 0);
    dynamic b = Class(vision, "DDU.UR10.Vision.Imaging.Preview").GetMethod("Draw")!.Invoke(null, [picture, list, "1 object"])!;
    Save(b, "picture result");
    Same(Color.FromArgb(130, 120, 48), b.GetPixel(130, 85), 2);    // half red, half the colour of class 1
    Same(Color.FromArgb(40, 120, 138), b.GetPixel(130, 120), 2);
    result = b;
    return "mask in the right place and colour";
});
Check("QR code", () =>
{
    var encode = Class(vision, "DDU.UR10.Vision.QrCode").GetMethods().First(m => m.Name == "Encode" && m.GetParameters()[0].ParameterType == typeof(string));
    dynamic code = encode.Invoke(null, encode.GetParameters().Select((p, i) => i == 0 ? "https://example.test:8443/#123456" : p.DefaultValue).ToArray())!;
    string[] rows = ((string)code.ToBitString()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    dynamic b = code.ToBitmap(4, 2);
    Save(b, "picture qr");
    for (int r = 0; r < rows.Length; r++)
        for (int c = 0; c < rows.Length; c++)
            Same(rows[r][c] == '1' ? Color.Black : Color.White, b.GetPixel((c + 2) * 4 + 2, (r + 2) * 4 + 2), 1);
    return $"{rows.Length} x {rows.Length} modules";
});

Console.WriteLine("Components");
Check("Robots", () =>
{
    Load("Robots");   // Grasshopper does this when it loads the Robots plugin
    // Grasshopper's list of plugins reads Rhino's folders when it is made; here it is an empty one.
    var serverType = Class(grasshopper, "Grasshopper.Kernel.GH_ComponentServer");
    object server = RuntimeHelpers.GetUninitializedObject(serverType);
    GC.SuppressFinalize(server);
    var plugins = serverType.GetField("_assemblies", Any)!;
    plugins.SetValue(server, Activator.CreateInstance(plugins.FieldType));
    Field(Class(grasshopper, "Grasshopper.Instances"), serverType).SetValue(null, server);
    string status = (string)Class(gha, "DDU.UR10.GH.Bridge.RobotsBridge").GetProperty("Status")!.GetValue(null)!;
    return System.Text.RegularExpressions.Regex.IsMatch(status, @"^Robots 2\.[\d.]+$") ? status : throw new InvalidOperationException(status);
});
Class(grasshopper, "Grasshopper.GUI.Canvas.GH_Skin").GetMethod("LoadSkin", Type.EmptyTypes)!.Invoke(null, null);   // Grasshopper's colours
dynamic canvas = New(grasshopper, "Grasshopper.GUI.Canvas.GH_Canvas");
// Grasshopper draws with the zoom of the canvas in its window. Opening that window needs Rhino, so an empty one holds the canvas.
Type editorType = Class(grasshopper, "Grasshopper.GUI.GH_DocumentEditor");
object editor = RuntimeHelpers.GetUninitializedObject(editorType);
GC.SuppressFinalize(editor);
Field(editorType, (Type)canvas.GetType()).SetValue(editor, canvas);
Field(Class(grasshopper, "Grasshopper.Instances"), editorType).SetValue(null, editor);
var canvasGraphics = Field((Type)canvas.GetType(), graphicsType);

var components = gha.GetTypes().Where(t => t is { IsPublic: true, IsAbstract: false } && t.GetConstructor(Type.EmptyTypes) is not null
    && t.GetInterfaces().Any(i => i.Name == "IGH_Component")).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
foreach (var type in components)
{
    Check(type.Name, () =>
    {
        dynamic component = Activator.CreateInstance(type)!;
        dynamic icon = component.Icon_24x24;
        Save(icon, "icon " + type.Name);
        Draw(component, "component " + type.Name);
        dynamic menu = New(forms, "System.Windows.Forms.ToolStripDropDownMenu");
        type.GetMethod("AppendAdditionalComponentMenuItems", Any)!.Invoke((object)component, [(object)menu]);
        var entries = new List<string>();
        foreach (dynamic item in menu.Items) if (item.Text is string { Length: > 0 } text) entries.Add(text);
        return $"{component.Name}, {component.Params.Input.Count} in, {component.Params.Output.Count} out; menu: {(entries.Count == 0 ? "-" : string.Join(" | ", entries))}";
    });
}
Check("model component with its button and result picture", () =>
{
    var type = components.First(t => t.Name == "DetectObjectsComponent");
    object component = Activator.CreateInstance(type)!, model = ((IEnumerable)Class(vision, "DDU.UR10.Vision.Models.ModelCatalog").GetProperty("All")!.GetValue(null)!).Cast<object>().First();
    var common = type.BaseType!;
    while (common.Name != "ModelComponent") common = common.BaseType!;
    common.GetProperty("Needed", Any)!.SetValue(component, model);
    common.GetMethod("Face", Any)!.Invoke(component, [result]);
    Draw(component, "component with picture");
    return "";
});

Console.WriteLine("Windows");
Check("Eto", () =>
{
    object platform = New(Load("Eto.macOS"), "Eto.Mac.Platform");
    Class(eto, "Eto.Platform").GetMethod("Initialize", [Class(eto, "Eto.Platform")])!.Invoke(null, [platform]);
    New(eto, "Eto.Forms.Application");
    return platform.ToString()!;
});
foreach (var type in gha.GetTypes().Where(t => t.IsSubclassOf(Class(eto, "Eto.Forms.Form"))).OrderBy(t => t.Name, StringComparer.Ordinal))
{
    Check(type.Name, () =>
    {
        var make = type.GetConstructors(Any).First(c => !c.IsStatic);
        object window = make.Invoke(make.GetParameters().Select(p => Activator.CreateInstance(components.First(p.ParameterType.IsAssignableFrom))).ToArray());
        type.GetMethod("Show", Type.EmptyTypes)!.Invoke(window, null);
        NSRunLoop.Main.RunUntil(NSDate.FromTimeIntervalSinceNow(1));   // timers of the window run once or more
        var content = ((NSWindow)type.GetProperty("ControlObject")!.GetValue(window)!).ContentView!;
        var view = content.Superview ?? content;
        var image = view.BitmapImageRepForCachingDisplayInRect(view.Bounds)!;
        view.CacheDisplay(view.Bounds, image);
        image.RepresentationUsingTypeProperties(NSBitmapImageFileType.Png, new NSDictionary())!.Save(Path.Combine(output, $"window {type.Name}.png"), true);
        type.GetMethod("Close", Type.EmptyTypes)!.Invoke(window, null);
        return $"{view.Bounds.Width} x {view.Bounds.Height}";
    });
}

Console.WriteLine(failures == 0 ? $"Everything opened and drawn ({components.Count} components)." : $"{failures} failed.");
return failures == 0 && components.Count > 0 ? 0 : 1;

void Check(string what, Func<string> test)
{
    try { Console.WriteLine($"  pass  {what}: {test()}"); }
    catch (Exception e)
    {
        while (e is TargetInvocationException or TypeInitializationException && e.InnerException is { } inner) e = inner;
        failures++;
        Console.WriteLine($"  FAIL  {what}: {e.GetType().Name}: {e.Message}\n{string.Join('\n', (e.StackTrace ?? "").Split('\n').Take(12))}");
    }
}

void Draw(dynamic component, string name)
{
    component.CreateAttributes();
    dynamic attributes = component.Attributes;
    attributes.Pivot = new System.Drawing.PointF(160, 110);
    attributes.ExpireLayout();
    attributes.PerformLayout();
    dynamic b = Activator.CreateInstance(bitmapType, 440, 440)!;
    dynamic g = graphicsType.GetMethod("FromImage")!.Invoke(null, [b])!;
    g.Clear(Color.FromArgb(212, 208, 200));
    canvasGraphics.SetValue(canvas, g);
    foreach (string channel in new[] { "Wires", "Objects" })
        attributes.RenderToCanvas(canvas, (dynamic)Enum.Parse(channelType, channel));
    canvasGraphics.SetValue(canvas, null);
    g.Dispose();
    Save(b, name);
    System.Drawing.RectangleF bounds = attributes.Bounds;
    if (bounds.Width < 40 || bounds.Height < 20) throw new InvalidOperationException("The component has no size: " + bounds);
    var colours = new HashSet<int>();
    for (int y = (int)bounds.Top; y < Math.Min(440, bounds.Bottom); y += 2)
        for (int x = (int)bounds.Left; x < Math.Min(440, bounds.Right); x += 2) colours.Add(((Color)b.GetPixel(x, y)).ToArgb());
    if (colours.Count < 8) throw new InvalidOperationException("The component was drawn empty.");
}

void Save(dynamic image, string name) => image.Save(Path.Combine(output, name + ".png"));

static void Same(Color wanted, Color found, int tolerance)
{
    if (Math.Abs(wanted.R - found.R) > tolerance || Math.Abs(wanted.G - found.G) > tolerance || Math.Abs(wanted.B - found.B) > tolerance)
        throw new InvalidOperationException($"{found} instead of {wanted}");
}

static Assembly Load(string name) => AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(name));
static Type Class(Assembly assembly, string name) => assembly.GetType(name) ?? throw new InvalidOperationException($"{name} is not in {assembly.GetName().Name}");
static object New(Assembly assembly, string type, params object[] arguments) => Activator.CreateInstance(Class(assembly, type), Any & ~BindingFlags.Static, null, arguments, null)!;
static FieldInfo Field(Type owner, Type type) => owner.GetFields(Any).First(f => f.FieldType == type);
