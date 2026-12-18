using System.Reflection;
using System.Reflection.Metadata;
using DDU.UR10.MacCheck;

// Checks that a plugin build can run in Rhino for Mac, without starting Rhino:
//   DDU.UR10.MacCheck <plugin folder> <library folder> [<library folder>...]
// The library folders are those of Rhino for Mac (RhinoCommon, System.Windows.Forms, ...), of its Grasshopper and of Robots.
// 1. No plugin assembly is built for Windows only.
// 2. Every type and member the plugin uses from those libraries exists there with the same signature.
// 3. Every framework assembly it uses loads on this system.
// 4. Native calls and the registry appear only where the code asks for the operating system first.
// Exit code 0: nothing missing.

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: DDU.UR10.MacCheck <plugin folder> <library folder> [<library folder>...]");
    return 2;
}

// The Windows-only parts; each is behind OperatingSystem.IsWindows() or PadSupport.Available.
string[] guarded =
[
    "DDU.UR10.Core: hid.dll", "DDU.UR10.Core: setupapi.dll", "DDU.UR10.Core: kernel32.dll",
    "DDU_UR10: Microsoft.Win32.Registry",
];

var files = Directory.GetFiles(args[0]).Where(f => Path.GetFileName(f).StartsWith("DDU", StringComparison.Ordinal)
    && Path.GetExtension(f) is ".dll" or ".gha").OrderBy(f => f, StringComparer.Ordinal).ToList();
if (files.Count == 0)
{
    Console.Error.WriteLine("No plugin assemblies in " + args[0]);
    return 2;
}

var libraries = new Libraries(args[1..]);
var plugin = files.Select(f => new ManagedFile(f)).ToList();
var problems = new SortedSet<string>(StringComparer.Ordinal);
foreach (var a in plugin)
{
    int types = 0, members = 0;
    if (a.TargetPlatform is { Length: > 0 } platform) problems.Add($"{a.Name}: built for {platform} only");
    foreach (string module in a.NativeModules())
        if (!guarded.Contains($"{a.Name}: {module}")) problems.Add($"{a.Name}: calls {module}, which is not in the list of guarded Windows calls");

    var r = a.Reader;
    foreach (var h in r.AssemblyReferences)
    {
        string name = r.GetString(r.GetAssemblyReference(h).Name);
        if (name == "Microsoft.Win32.Registry" && !guarded.Contains($"{a.Name}: {name}")) problems.Add($"{a.Name}: uses the Windows registry");
        if (plugin.Any(p => p.Name == name) || libraries.Find(name) is not null) continue;
        try { Assembly.Load(name); }
        catch (Exception) { problems.Add($"{a.Name}: assembly {name} not found"); }
    }
    foreach (var h in r.TypeReferences)
    {
        var (assembly, type) = a.Resolve(h);
        if (libraries.Find(assembly) is null) continue;
        types++;
        if (libraries.FindType(assembly, type) is null) problems.Add($"{assembly}: type {type} is missing ({a.Name})");
    }
    foreach (var h in r.MemberReferences)
    {
        var m = r.GetMemberReference(h);
        if (a.ResolveParent(m.Parent) is not var (assembly, type) || libraries.Find(assembly) is null) continue;
        members++;
        string signature = a.Signature(m);
        if (!libraries.HasMember(assembly, type, r.GetString(m.Name), signature, m.GetKind() == MemberReferenceKind.Field))
            problems.Add($"{assembly}: {type}.{r.GetString(m.Name)} {signature} is missing ({a.Name})");
    }
    Console.WriteLine($"  {Path.GetFileName(a.Path)}: {types} types and {members} members looked up");
}
foreach (var l in libraries.Used) Console.WriteLine("  library " + l);
foreach (string p in problems) Console.WriteLine("  MISSING  " + p);
Console.WriteLine(problems.Count == 0 ? "All found." : $"{problems.Count} problems.");
return problems.Count == 0 ? 0 : 1;
