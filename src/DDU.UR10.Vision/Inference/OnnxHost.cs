using System.Reflection;

namespace DDU.UR10.Vision.Inference;

/// <summary>A named tensor: data (float[], long[], int[], bool[] or byte[]) and shape.</summary>
public sealed record Tensor(string Name, Array Data, long[] Shape)
{
    public float[] Floats => Data as float[] ?? throw new InvalidOperationException($"{Name} is {Data.GetType().Name}, not float[].");

    public long[] Longs => Data switch
    {
        long[] l => l,
        int[] i => i.Select(x => (long)x).ToArray(),
        _ => throw new InvalidOperationException($"{Name} is {Data.GetType().Name}, not an integer array."),
    };

    public long Count => Shape.Aggregate(1L, (a, b) => a * b);

    public override string ToString() => $"{Name} {Data.GetType().Name} [{string.Join(", ", Shape)}]";
}

/// <summary>
/// Finds the ONNX Runtime adapter of the optional DDU-UR10-Vision package and binds it. Nothing here references ONNX
/// Runtime: without the package the plugin still loads, and model components say which package is missing.
/// </summary>
public static class OnnxHost
{
    const string AdapterFile = "DDU.UR10.Vision.Onnx.dll";
    const string AdapterType = "DDU.UR10.Vision.Onnx.OnnxAdapter";
    public const string PackageName = "DDU-UR10-Vision";

    internal static string NotInstalled(string library) =>
        $"The optional package {PackageName} ({library}) is not installed. Install it with the Package Manager (search DDU-UR10-Vision).";

    static readonly object Gate = new();
    static bool _resolved;
    static Binding? _binding;
    static string _status = "";

    sealed class Binding
    {
        public required Func<string> Version;
        public required OpenFn Open;
        public required Func<object, bool, (string[], string[], long[][])> Describe;
        public required Func<object, string[], Array[], long[][], string[]?, (string[], Array[], long[][])> Run;
        public required Action<object> Close;
        public required string Folder;
    }

    delegate object OpenFn(string path, bool gpu, int device, out string provider);

    /// <summary>True when the adapter was found and loaded.</summary>
    public static bool Available { get { Resolve(); return _binding is not null; } }

    /// <summary>Where the runtime was found and its version, or why it is missing.</summary>
    public static string Status { get { Resolve(); return _status; } }

    /// <summary>Folders searched, in order (for the status text and the tests).</summary>
    public static IEnumerable<string> SearchFolders()
    {
        string? env = Environment.GetEnvironmentVariable("DDU_UR10_VISION_RUNTIME");
        if (!string.IsNullOrWhiteSpace(env)) yield return env;
        string here = Path.GetDirectoryName(typeof(OnnxHost).Assembly.Location) ?? "";
        yield return here;
        // Development build: artifacts\plugin\<Configuration>\ next to artifacts\vision\<Configuration>\.
        string config = Path.GetFileName(here);
        string? artifacts = Path.GetDirectoryName(Path.GetDirectoryName(here));
        if (artifacts is not null) yield return Path.Combine(artifacts, "vision", config);
        // macOS: the same with vision-mac.
        if (artifacts is not null && OperatingSystem.IsMacOS()) yield return Path.Combine(artifacts, "vision-mac", config);
        // Installed Yak package: %APPDATA%\McNeel\Rhinoceros\packages\<Rhino version>\DDU-UR10-Vision\<version>\
        // (macOS: in ~/Library/Application Support).
        string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "McNeel", "Rhinoceros", "packages");
        if (Directory.Exists(packages))
            foreach (var rhino in Directory.GetDirectories(packages).OrderByDescending(d => d, StringComparer.Ordinal))
            {
                string pkg = Path.Combine(rhino, PackageName);
                if (!Directory.Exists(pkg)) continue;
                foreach (var v in Directory.GetDirectories(pkg).OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var x) ? x : new Version(0, 0)))
                    yield return v;
            }
    }

    static void Resolve()
    {
        lock (Gate)
        {
            if (_resolved) return;
            _resolved = true;
            foreach (var folder in SearchFolders())
            {
                string path = Path.Combine(folder, AdapterFile);
                if (!File.Exists(path)) continue;
                try
                {
                    // In its own load context: other Grasshopper plugins (LunchBox ships ONNX Runtime 1.19, CPU only)
                    // may have loaded another Microsoft.ML.OnnxRuntime and onnxruntime.dll into the process first, and
                    // in the shared context the adapter would bind to theirs and lose DirectML.
                    var asm = new AdapterContext(folder).LoadFromAssemblyPath(Path.GetFullPath(path));
                    var t = asm.GetType(AdapterType, throwOnError: true)!;
                    MethodInfo M(string name) => t.GetMethod(name, BindingFlags.Public | BindingFlags.Static)
                        ?? throw new MissingMethodException(AdapterType, name);
                    _binding = new Binding
                    {
                        Version = M("Version").CreateDelegate<Func<string>>(),
                        Open = M("Open").CreateDelegate<OpenFn>(),
                        Describe = M("Describe").CreateDelegate<Func<object, bool, (string[], string[], long[][])>>(),
                        Run = M("Run").CreateDelegate<Func<object, string[], Array[], long[][], string[]?, (string[], Array[], long[][])>>(),
                        Close = M("Close").CreateDelegate<Action<object>>(),
                        Folder = folder,
                    };
                    _status = $"ONNX Runtime {_binding.Version()}{(OperatingSystem.IsWindows() ? " with DirectML" : "")}, from {folder}";
                    return;
                }
                catch (Exception e)
                {
                    _status = $"The {PackageName} package in {folder} could not be loaded: {e.GetBaseException().Message}";
                }
            }
            if (_status.Length == 0)
                _status = NotInstalled("ONNX Runtime");
        }
    }

    /// <summary>Opens a model file directly (the components go through <see cref="ModelRuntime"/>).</summary>
    public static ModelSession Open(string path, bool gpu)
    {
        Resolve();
        var b = _binding ?? throw new InvalidOperationException(_status);
        object handle = b.Open(path, gpu, -1, out string provider);   // -1: the high-performance GPU
        var (inNames, inTypes, inShapes) = b.Describe(handle, false);
        var (outNames, outTypes, outShapes) = b.Describe(handle, true);
        return new ModelSession(handle, provider, b.Run, b.Close,
            inNames.Select((n, i) => new TensorSpec(n, inTypes[i], inShapes[i])).ToArray(),
            outNames.Select((n, i) => new TensorSpec(n, outTypes[i], outShapes[i])).ToArray());
    }
}

/// <summary>
/// Load context of the adapter: its managed assemblies (ONNX Runtime and helpers) and native libraries (onnxruntime.dll,
/// DirectML.dll; on macOS osx-arm64/libonnxruntime.dylib or osx-x64/...) come from its own folder, whatever other plugins loaded; everything else (the framework) is shared. The
/// adapter's methods use only framework types, so they bind across the contexts.
/// </summary>
sealed class AdapterContext(string folder, string name = "DDU.UR10.Vision.Onnx") : System.Runtime.Loader.AssemblyLoadContext(name, isCollectible: false)
{
    protected override Assembly? Load(AssemblyName name)
    {
        string path = Path.Combine(folder, name.Name + ".dll");
        return File.Exists(path) ? LoadFromAssemblyPath(Path.GetFullPath(path)) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        string name = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? unmanagedDllName[..^4] : unmanagedDllName;
        string path = Path.Combine(folder, NativeFile(name));
        return File.Exists(path) ? LoadUnmanagedDllFromPath(Path.GetFullPath(path)) : IntPtr.Zero;
    }

    static string NativeFile(string name)
    {
        if (!OperatingSystem.IsMacOS()) return name + ".dll";
        bool arm = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        return Path.Combine(arm ? "osx-arm64" : "osx-x64", (name.StartsWith("lib", StringComparison.Ordinal) ? "" : "lib") + name + ".dylib");
    }
}

/// <summary>Name, element type and shape (-1 = any) of a model input or output.</summary>
public sealed record TensorSpec(string Name, string Type, long[] Shape)
{
    public override string ToString() => $"{Name} {Type} [{string.Join(", ", Shape)}]";
}

/// <summary>An open model. Thread-safe for one Run at a time (runs are serialised).</summary>
public sealed class ModelSession : IDisposable
{
    readonly object _handle;
    readonly Func<object, string[], Array[], long[][], string[]?, (string[], Array[], long[][])> _run;
    readonly Action<object> _close;
    readonly object _gate = new();
    bool _closed;

    internal ModelSession(object handle, string provider, Func<object, string[], Array[], long[][], string[]?, (string[], Array[], long[][])> run,
        Action<object> close, TensorSpec[] inputs, TensorSpec[] outputs)
    {
        _handle = handle;
        Provider = provider;
        _run = run;
        _close = close;
        Inputs = inputs;
        Outputs = outputs;
    }

    /// <summary>"DirectML", or "CPU (reason)".</summary>
    public string Provider { get; }

    public bool OnGpu => Provider.StartsWith("DirectML", StringComparison.Ordinal);

    public IReadOnlyList<TensorSpec> Inputs { get; }

    public IReadOnlyList<TensorSpec> Outputs { get; }

    /// <summary>Runs the model; returns the outputs by name.</summary>
    public Dictionary<string, Tensor> Run(params Tensor[] inputs) => Run(inputs, null);

    public Dictionary<string, Tensor> Run(IReadOnlyList<Tensor> inputs, string[]? outputNames)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                return RunLocked(inputs, outputNames);
            }
            finally
            {
                RunSeconds += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) / (double)System.Diagnostics.Stopwatch.Frequency;
                Runs++;
            }
        }
    }

    /// <summary>Total time spent in Run (the model itself plus copying in and out) and the number of runs.</summary>
    public double RunSeconds { get; private set; }
    public long Runs { get; private set; }

    Dictionary<string, Tensor> RunLocked(IReadOnlyList<Tensor> inputs, string[]? outputNames)
    {
        {
            var (names, values, shapes) = _run(_handle, inputs.Select(t => t.Name).ToArray(), inputs.Select(t => t.Data).ToArray(),
                inputs.Select(t => t.Shape).ToArray(), outputNames);
            var d = new Dictionary<string, Tensor>(names.Length);
            for (int i = 0; i < names.Length; i++) d[names[i]] = new Tensor(names[i], values[i], shapes[i]);
            return d;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _close(_handle);
        }
    }
}
