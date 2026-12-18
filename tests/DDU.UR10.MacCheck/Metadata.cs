using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace DDU.UR10.MacCheck;

/// <summary>An assembly read as data; nothing of it is run.</summary>
sealed class ManagedFile
{
    readonly PEReader pe;
    readonly Dictionary<string, TypeDefinitionHandle> types = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> forwarded = new(StringComparer.Ordinal);

    public ManagedFile(string path)
    {
        Path = path;
        pe = new PEReader(ImmutableArray.Create(File.ReadAllBytes(path)));
        Reader = pe.GetMetadataReader();
        Name = Reader.GetString(Reader.GetAssemblyDefinition().Name);
        Version = Reader.GetAssemblyDefinition().Version;
        foreach (var h in Reader.TypeDefinitions) types.TryAdd(Names.Of(Reader, h), h);
        foreach (var h in Reader.ExportedTypes)
        {
            var t = Reader.GetExportedType(h);
            if (t.Implementation.Kind != HandleKind.AssemblyReference) continue;
            forwarded[Names.Join(Reader.GetString(t.Namespace), Reader.GetString(t.Name))] =
                Reader.GetString(Reader.GetAssemblyReference((AssemblyReferenceHandle)t.Implementation).Name);
        }
    }

    public string Path { get; }
    public string Name { get; }
    public Version Version { get; }
    public MetadataReader Reader { get; }

    public TypeDefinitionHandle? Type(string name) => types.TryGetValue(name, out var h) ? h : null;

    /// <summary>The assembly a type was moved to, or null. Nested types move with the outer type.</summary>
    public string? ForwardedTo(string type) => forwarded.GetValueOrDefault(type.Split('+')[0]);

    /// <summary>The platform in TargetPlatformAttribute, e.g. "Windows7.0"; null for a plain net8.0 build.</summary>
    public string? TargetPlatform
    {
        get
        {
            foreach (var h in Reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                var a = Reader.GetCustomAttribute(h);
                if (a.Constructor.Kind != HandleKind.MemberReference) continue;
                if (ResolveParent(Reader.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent) is not var (_, type)) continue;
                if (type != "System.Runtime.Versioning.TargetPlatformAttribute") continue;
                var value = Reader.GetBlobReader(a.Value);
                value.ReadUInt16();
                return value.ReadSerializedString();
            }
            return null;
        }
    }

    public IEnumerable<string> NativeModules() =>
        Reader.TypeDefinitions.SelectMany(t => Reader.GetTypeDefinition(t).GetMethods())
            .Select(m => Reader.GetMethodDefinition(m).GetImport()).Where(i => !i.Module.IsNil)
            .Select(i => Reader.GetString(Reader.GetModuleReference(i.Module).Name)).Distinct();

    public (string Assembly, string Type) Resolve(TypeReferenceHandle h)
    {
        var t = Reader.GetTypeReference(h);
        string name = Names.Join(Reader.GetString(t.Namespace), Reader.GetString(t.Name));
        if (t.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            var (assembly, outer) = Resolve((TypeReferenceHandle)t.ResolutionScope);
            return (assembly, outer + "+" + name);
        }
        return t.ResolutionScope.Kind == HandleKind.AssemblyReference
            ? (Reader.GetString(Reader.GetAssemblyReference((AssemblyReferenceHandle)t.ResolutionScope).Name), name)
            : (Name, name);
    }

    /// <summary>The type a member belongs to; for a generic instance its definition. Null for arrays and own generics.</summary>
    public (string Assembly, string Type)? ResolveParent(EntityHandle parent)
    {
        if (parent.Kind == HandleKind.TypeReference) return Resolve((TypeReferenceHandle)parent);
        if (parent.Kind != HandleKind.TypeSpecification) return null;
        var blob = Reader.GetBlobReader(Reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return null;
        blob.ReadCompressedInteger();   // class or value type
        var type = blob.ReadTypeHandle();
        return type.Kind == HandleKind.TypeReference ? Resolve((TypeReferenceHandle)type) : null;
    }

    public string Signature(MemberReference m) => m.GetKind() == MemberReferenceKind.Field
        ? m.DecodeFieldSignature(Names.Instance, null)
        : Names.Method(m.DecodeMethodSignature(Names.Instance, null));

    /// <summary>Signatures of the members with this name that the type itself declares.</summary>
    public IEnumerable<string> Declared(TypeDefinitionHandle type, string name, bool field)
    {
        var t = Reader.GetTypeDefinition(type);
        return field
            ? t.GetFields().Select(Reader.GetFieldDefinition).Where(f => Reader.GetString(f.Name) == name)
                .Select(f => f.DecodeSignature(Names.Instance, null))
            : t.GetMethods().Select(Reader.GetMethodDefinition).Where(m => Reader.GetString(m.Name) == name)
                .Select(m => Names.Method(m.DecodeSignature(Names.Instance, null)));
    }

    /// <summary>The base type and, for an interface, the interfaces it extends.</summary>
    public IEnumerable<(string Assembly, string Type, bool Generic)> Bases(TypeDefinitionHandle type)
    {
        var t = Reader.GetTypeDefinition(type);
        var parents = t.GetInterfaceImplementations().Select(i => Reader.GetInterfaceImplementation(i).Interface);
        if (!t.BaseType.IsNil) parents = parents.Prepend(t.BaseType);
        foreach (var p in parents)
            if (p.Kind == HandleKind.TypeDefinition) yield return (Name, Names.Of(Reader, (TypeDefinitionHandle)p), false);
            else if (ResolveParent(p) is var (assembly, name)) yield return (assembly, name, p.Kind == HandleKind.TypeSpecification);
    }
}

/// <summary>The libraries the host supplies: Rhino, Grasshopper, its Windows Forms, Robots.</summary>
sealed class Libraries(string[] folders)
{
    static readonly string DotNet = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
    readonly Dictionary<string, ManagedFile?> loaded = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> Used => loaded.Values.OfType<ManagedFile>().OrderBy(a => a.Name, StringComparer.Ordinal)
        .Select(a => $"{a.Name} {a.Version} ({a.Path})");

    public ManagedFile? Find(string name)
    {
        if (loaded.TryGetValue(name, out var known)) return known;
        // Rhino's folders also hold copies of .NET's own assemblies for older runtimes; .NET's are the ones that load.
        if (File.Exists(Path.Combine(DotNet, name + ".dll"))) return loaded[name] = null;
        // Robots.Grasshopper is the assembly name of Robots.gha.
        string[] candidates = name == "Robots.Grasshopper" ? ["Robots.gha"] : [name + ".dll", name + ".gha"];
        string? path = folders.SelectMany(f => candidates.Select(c => Path.Combine(f, c))).FirstOrDefault(File.Exists);
        return loaded[name] = path is null ? null : new ManagedFile(path);
    }

    public (ManagedFile File, TypeDefinitionHandle Type)? FindType(string assembly, string type)
    {
        for (int hop = 0; hop < 5 && Find(assembly) is { } a; hop++)
        {
            if (a.Type(type) is { } t) return (a, t);
            if (a.ForwardedTo(type) is not { } next) return null;
            assembly = next;
        }
        return null;
    }

    /// <summary>True when the type or one of its bases declares the member. Bases in .NET itself are looked up by name.</summary>
    public bool HasMember(string assembly, string type, string name, string signature, bool field)
    {
        var open = new Queue<(string Assembly, string Type, bool Generic)>([(assembly, type, false)]);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (open.TryDequeue(out var at))
        {
            if (!seen.Add(at.Type)) continue;
            if (FindType(at.Assembly, at.Type) is var (file, handle))
            {
                var declared = file.Declared(handle, name, field);
                // In a generic base the parameters are written !0, so only the number of parameters can be compared.
                if (at.Generic ? declared.Any(d => Names.Count(d) == Names.Count(signature)) : declared.Contains(signature)) return true;
                if (name is ".ctor" or ".cctor") return false;
                foreach (var b in file.Bases(handle)) open.Enqueue(b);
            }
            else if (Type.GetType(at.Type + ", " + at.Assembly, throwOnError: false) is { } framework)
            {
                const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                if (framework.GetMember(name, any).Length > 0) return true;
            }
        }
        return false;
    }
}

/// <summary>Writes signatures as text, without assembly names: the same type may live in another assembly on macOS.</summary>
sealed class Names : ISignatureTypeProvider<string, object?>
{
    public static readonly Names Instance = new();

    public static string Join(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;

    public static string Of(MetadataReader r, TypeDefinitionHandle h)
    {
        var t = r.GetTypeDefinition(h);
        string name = Join(r.GetString(t.Namespace), r.GetString(t.Name));
        return t.GetDeclaringType() is { IsNil: false } outer ? Of(r, outer) + "+" + name : name;
    }

    static string Of(MetadataReader r, TypeReferenceHandle h)
    {
        var t = r.GetTypeReference(h);
        string name = Join(r.GetString(t.Namespace), r.GetString(t.Name));
        return t.ResolutionScope.Kind == HandleKind.TypeReference ? Of(r, (TypeReferenceHandle)t.ResolutionScope) + "+" + name : name;
    }

    public static string Method(MethodSignature<string> s) =>
        (s.Header.IsInstance ? "" : "static ") + s.ReturnType + (s.GenericParameterCount > 0 ? $"<{s.GenericParameterCount}>" : "") +
        "(" + string.Join(" , ", s.ParameterTypes) + ")";

    public static int Count(string signature) => signature.EndsWith("()", StringComparison.Ordinal) ? 0 : signature.Split(" , ").Length;

    public string GetPrimitiveType(PrimitiveTypeCode c) => c.ToString();
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte kind) => Of(r, h);
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte kind) => Of(r, h);
    public string GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte kind) =>
        r.GetTypeSpecification(h).DecodeSignature(this, c);
    public string GetGenericInstantiation(string type, ImmutableArray<string> args) => type + "<" + string.Join(",", args) + ">";
    public string GetGenericTypeParameter(object? c, int i) => "!" + i;
    public string GetGenericMethodParameter(object? c, int i) => "!!" + i;
    public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]*";
    public string GetSZArrayType(string e) => e + "[]";
    public string GetByReferenceType(string e) => e + "&";
    public string GetPointerType(string e) => e + "*";
    public string GetPinnedType(string e) => e;
    public string GetModifiedType(string modifier, string unmodified, bool required) => unmodified;
    public string GetFunctionPointerType(MethodSignature<string> s) => "fn " + Method(s);
}
