using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DDU.UR10.Vision.Onnx;

/// <summary>
/// ONNX Runtime (Windows: with DirectML; macOS: on the processor) behind static methods that use only framework types (string, arrays), so the caller binds
/// them to delegates and shares no types with this assembly. Float16 model inputs and outputs are converted from and to
/// float arrays here, so the caller only ever sees float, long, int and bool arrays.
/// </summary>
public static class OnnxAdapter
{
    static readonly object Gate = new();
    static bool _nativeLoaded;
    static string _nativeNote = "";

    public static string Version() =>
        typeof(InferenceSession).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(InferenceSession).Assembly.GetName().Version?.ToString() ?? "?";

    /// <summary>Loads onnxruntime.dll and DirectML.dll from this assembly's folder, before anything else can pick up an
    /// older DirectML.dll from System32 (Windows ships one; ONNX Runtime needs its own version).</summary>
    static void LoadNative()
    {
        lock (Gate)
        {
            if (_nativeLoaded) return;
            if (!OperatingSystem.IsWindows())
            {
                _nativeLoaded = true;   // the caller's load context finds the library for this processor
                return;
            }
            string dir = Path.GetDirectoryName(typeof(OnnxAdapter).Assembly.Location) ?? "";
            foreach (string name in new[] { "DirectML.dll", "onnxruntime.dll" })
            {
                string path = Path.Combine(dir, name);
                if (File.Exists(path)) NativeLibrary.Load(path);
                else _nativeNote += $"{name} is not next to the adapter. ";
            }
            _nativeLoaded = true;
        }
    }

    /// <summary>Opens a model. <paramref name="provider"/> says what runs it: "DirectML (GPU name)" or "CPU (reason)"; on
    /// macOS always "CPU".
    /// <paramref name="deviceId"/> below 0 means the high-performance GPU (the discrete one on a laptop), chosen by
    /// DirectML itself; 0 or more is a DXGI adapter number.</summary>
    public static object Open(string modelPath, bool gpu, int deviceId, out string provider)
    {
        LoadNative();
        if (gpu && OperatingSystem.IsWindows())
        {
            try
            {
                var options = new SessionOptions
                {
                    // DirectML needs these two (ONNX Runtime documentation, DirectML execution provider).
                    EnableMemoryPattern = false,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                    // The GPU does the work: one CPU thread for the few CPU nodes, and no spinning. Every session has
                    // its own CPU thread pool (one thread per core by default) whose threads spin while waiting; with
                    // several models open that alone saturates the CPU and starves Rhino.
                    IntraOpNumThreads = 1,
                    InterOpNumThreads = 1,
                };
                options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
                options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
                if (deviceId < 0)
                    options.AppendExecutionProvider("DML", new Dictionary<string, string>
                    {
                        // Without these, device 0 is the GPU Windows lists first, often the integrated one.
                        ["performance_preference"] = "high_performance",
                        ["device_filter"] = "gpu",
                    });
                else options.AppendExecutionProvider_DML(deviceId);
                var session = new InferenceSession(modelPath, options);
                provider = "DirectML (" + (deviceId < 0 ? HighPerformanceGpu() : $"device {deviceId}") + ")";
                return session;
            }
            catch (Exception e)
            {
                var cpu = OpenCpu(modelPath);
                provider = "CPU (DirectML failed: " + FirstLine(e.Message) + ")";
                return cpu;
            }
        }
        provider = "CPU";
        return OpenCpu(modelPath);
    }

    static string? _gpuName;

    /// <summary>Name of the GPU DirectML picks for "high_performance", for status texts.</summary>
    static string HighPerformanceGpu()
    {
        if (_gpuName is not null) return _gpuName;
        string name = "high-performance GPU";
        try
        {
            var dml = OrtEnv.Instance().GetEpDevices().Where(d => d.EpName == "DmlExecutionProvider").ToList();
            var best = dml.FirstOrDefault(d => d.HardwareDevice.Metadata.Entries.TryGetValue("DxgiHighPerformanceIndex", out var i) && i == "0")
                ?? dml.FirstOrDefault();
            if (best is not null)
            {
                var hw = best.HardwareDevice;
                name = hw.Metadata.Entries.TryGetValue("Description", out var d) && d.Length > 0 ? d : $"{hw.Vendor} {hw.DeviceId:X4}";
            }
        }
        catch (Exception) { }
        return _gpuName = name;
    }

    static InferenceSession OpenCpu(string modelPath)
    {
        try { return OpenCpu(modelPath, null); }
        catch (OnnxRuntimeException e) when (e.Message.Contains("during initialization", StringComparison.Ordinal))
        {
            // On the CPU ONNX Runtime turns a half-precision model into full precision and then fails on its own result
            // ("GetIndexFromName ... InsertedPrecisionFreeCast", OWLv2). Without this one step it opens.
            return OpenCpu(modelPath, "SimplifiedLayerNormFusion");
        }
    }

    static InferenceSession OpenCpu(string modelPath, string? withoutOptimization)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            // Half the logical processors (the physical cores here), leaving the rest to Rhino and the GPU models.
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
            InterOpNumThreads = 1,
        };
        if (withoutOptimization is not null) options.AddSessionConfigEntry("optimization.disable_specified_optimizers", withoutOptimization);
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        return new InferenceSession(modelPath, options);
    }

    static string FirstLine(string s)
    {
        int i = s.IndexOfAny(['\r', '\n']);
        return (i < 0 ? s : s[..i]).Trim();
    }

    /// <summary>Inputs or outputs: name, element type ("float", "float16", "int64", "int32", "bool", ...), shape (-1 = any).</summary>
    public static (string[] Names, string[] Types, long[][] Shapes) Describe(object session, bool outputs)
    {
        var s = (InferenceSession)session;
        var meta = outputs ? s.OutputMetadata : s.InputMetadata;
        var names = meta.Keys.ToArray();
        var types = names.Select(n => TypeName(meta[n].ElementDataType)).ToArray();
        var shapes = names.Select(n => meta[n].Dimensions.Select(d => (long)d).ToArray()).ToArray();
        return (names, types, shapes);
    }

    static string TypeName(TensorElementType t) => t switch
    {
        TensorElementType.Float => "float",
        TensorElementType.Float16 => "float16",
        TensorElementType.Int64 => "int64",
        TensorElementType.Int32 => "int32",
        TensorElementType.Bool => "bool",
        TensorElementType.UInt8 => "uint8",
        TensorElementType.Double => "double",
        _ => t.ToString().ToLowerInvariant(),
    };

    /// <summary>Runs the model. Arrays are float[], long[], int[], bool[] or byte[]; float[] goes to float16 inputs as
    /// needed. Outputs come back as float[] (also for float16), long[], int[], bool[] or byte[]. Inputs are passed by
    /// pinning the arrays (no copy); float16 is converted with SIMD; outputs are copied as whole memory blocks.</summary>
    public static (string[] Names, Array[] Values, long[][] Shapes) Run(object session, string[] names, Array[] values, long[][] shapes,
        string[]? outputNames)
    {
        var s = (InferenceSession)session;
        var inputs = new List<OrtValue>(names.Length);
        try
        {
            for (int i = 0; i < names.Length; i++)
            {
                bool half = s.InputMetadata.TryGetValue(names[i], out var m) && m.ElementDataType == TensorElementType.Float16;
                inputs.Add(values[i] switch
                {
                    float[] f when half => HalfValue(f, shapes[i]),
                    float[] f => OrtValue.CreateTensorValueFromMemory(f, shapes[i]),
                    long[] l => OrtValue.CreateTensorValueFromMemory(l, shapes[i]),
                    int[] n => OrtValue.CreateTensorValueFromMemory(n, shapes[i]),
                    bool[] bo => OrtValue.CreateTensorValueFromMemory(bo, shapes[i]),
                    byte[] u => OrtValue.CreateTensorValueFromMemory(u, shapes[i]),
                    _ => throw new ArgumentException($"Input {names[i]}: unsupported array type {values[i].GetType().Name}."),
                });
            }
            var wanted = outputNames ?? s.OutputNames.ToArray();
            using var results = s.Run(Options, names, inputs, wanted);
            var outValues = new Array[wanted.Length];
            var outShapes = new long[wanted.Length][];
            int k = 0;
            foreach (var r in results)
            {
                var info = r.GetTensorTypeAndShape();
                outShapes[k] = info.Shape;
                outValues[k] = info.ElementDataType switch
                {
                    TensorElementType.Float => r.GetTensorDataAsSpan<float>().ToArray(),
                    TensorElementType.Float16 => HalfToFloat(r.GetTensorDataAsSpan<Float16>()),
                    TensorElementType.Int64 => r.GetTensorDataAsSpan<long>().ToArray(),
                    TensorElementType.Int32 => r.GetTensorDataAsSpan<int>().ToArray(),
                    TensorElementType.Bool => r.GetTensorDataAsSpan<bool>().ToArray(),
                    TensorElementType.UInt8 => r.GetTensorDataAsSpan<byte>().ToArray(),
                    _ => throw new NotSupportedException($"Output {wanted[k]}: element type {info.ElementDataType} is not supported."),
                };
                k++;
            }
            return (wanted, outValues, outShapes);
        }
        finally
        {
            foreach (var v in inputs) v.Dispose();
        }
    }

    static readonly RunOptions Options = new();

    static OrtValue HalfValue(float[] f, long[] shape)
    {
        var v = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, TensorElementType.Float16, shape);
        var dst = MemoryMarshal.Cast<Float16, Half>(v.GetTensorMutableDataAsSpan<Float16>());
        System.Numerics.Tensors.TensorPrimitives.ConvertToHalf(f, dst);
        return v;
    }

    static float[] HalfToFloat(ReadOnlySpan<Float16> h)
    {
        var f = new float[h.Length];
        System.Numerics.Tensors.TensorPrimitives.ConvertToSingle(MemoryMarshal.Cast<Float16, Half>(h), f);
        return f;
    }

    public static void Close(object session) => ((InferenceSession)session).Dispose();

    /// <summary>Notes about the native libraries (missing files), empty when all is well.</summary>
    public static string NativeNote() { LoadNative(); return _nativeNote; }
}
