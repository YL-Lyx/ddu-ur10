using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using DDU.UR10.MacCheck;

// Checks that a plugin build can run in Rhino for Mac, without starting Rhino:
//   DDU.UR10.MacCheck <plugin folder> <library folder> [<library folder>...]
// The library folders are those of Rhino for Mac (RhinoCommon, System.Windows.Forms, ...), of its Grasshopper and of Robots.
// 1. No plugin assembly is built for Windows only.
// 2. Every type and member the plugin uses from those libraries exists there with the same signature, and does more than
//    throw "not implemented".
// 3. Every framework assembly it uses loads on this system.
// 4. Native calls are either in code marked [SupportedOSPlatform("windows")] or to a macOS framework that has the function.
// Members that only Windows code uses (marked the same way) may be missing.
// Exit code 0: nothing missing.

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: DDU.UR10.MacCheck <plugin folder> <library folder> [<library folder>...]");
    return 2;
}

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
    int native = 0;
    foreach (var (module, function, windowsOnly) in a.NativeCalls())
    {
        if (windowsOnly) continue;
        native++;
        if (!module.StartsWith("/System/Library/Frameworks/", StringComparison.Ordinal))
            problems.Add($"{a.Name}: calls {function} of {module} in code that is not marked as Windows-only");
        else if (OperatingSystem.IsMacOS() && !(NativeLibrary.TryLoad(module, out nint library) && NativeLibrary.TryGetExport(library, function, out _)))
            problems.Add($"{a.Name}: {module} has no {function}");
    }

    var r = a.Reader;
    var (_, onlyWindows) = a.UsedByCode();
    var skipped = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var h in r.AssemblyReferences)
    {
        string name = r.GetString(r.GetAssemblyReference(h).Name);
        if (name == "Microsoft.Win32.Registry" && r.TypeReferences.Any(t => a.Resolve(t).Assembly == name && !onlyWindows.Contains(t)))
            problems.Add($"{a.Name}: uses the Windows registry in code that is not marked as Windows-only");
        if (plugin.Any(p => p.Name == name) || libraries.Find(name) is not null) continue;
        try { Assembly.Load(name); }
        catch (Exception) { problems.Add($"{a.Name}: assembly {name} not found"); }
    }
    foreach (var h in r.TypeReferences)
    {
        var (assembly, type) = a.Resolve(h);
        if (libraries.Find(assembly) is null) continue;
        types++;
        if (libraries.FindType(assembly, type) is not null) continue;
        if (onlyWindows.Contains(h)) skipped.Add(type);
        else problems.Add($"{assembly}: type {type} is missing ({a.Name})");
    }
    foreach (var h in r.MemberReferences)
    {
        var m = r.GetMemberReference(h);
        if (a.ResolveParent(m.Parent) is not var (assembly, type) || libraries.Find(assembly) is null) continue;
        members++;
        string signature = a.Signature(m);
        if (libraries.HasMember(assembly, type, r.GetString(m.Name), signature, m.GetKind() == MemberReferenceKind.Field, out bool onlyThrows))
        {
            if (onlyThrows && !onlyWindows.Contains(h)) problems.Add($"{assembly}: {type}.{r.GetString(m.Name)} {signature} only throws an exception ({a.Name})");
            continue;
        }
        if (onlyWindows.Contains(h)) skipped.Add($"{type}.{r.GetString(m.Name)}");
        else problems.Add($"{assembly}: {type}.{r.GetString(m.Name)} {signature} is missing ({a.Name})");
    }
    Console.WriteLine($"  {Path.GetFileName(a.Path)}: {types} types, {members} members and {native} macOS functions looked up");
    foreach (string s in skipped) Console.WriteLine($"    not on macOS, used by Windows code only: {s}");
}
foreach (var l in libraries.Used) Console.WriteLine("  library " + l);
foreach (string p in problems) Console.WriteLine("  MISSING  " + p);
Console.WriteLine(problems.Count == 0 ? "All found." : $"{problems.Count} problems.");
return problems.Count == 0 ? 0 : 1;
