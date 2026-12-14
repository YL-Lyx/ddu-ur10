using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DDU.UR10.Vision.Onnx;

/// <summary>
/// ONNX Runtime with DirectML behind static methods that use only framework types (string, arrays), so the caller binds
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

    /// <summary>Opens a model. <paramref name="provider"/> says what runs it: "DirectML (GPU name)" or "CPU (reason)".</summary>
    public static object Open(string modelPath, bool gpu, int deviceId, out string provider)
    {
        LoadNative();
        if (gpu)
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
                };
                options.AppendExecutionProvider_DML(deviceId);
                var session = new InferenceSession(modelPath, options);
                provider = "DirectML" + (deviceId == 0 ? "" : $" device {deviceId}");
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

    static InferenceSession OpenCpu(string modelPath)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
        };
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
    /// needed. Outputs come back as float[] (also for float16), long[], int[], bool[] or byte[].</summary>
    public static (string[] Names, Array[] Values, long[][] Shapes) Run(object session, string[] names, Array[] values, long[][] shapes,
        string[]? outputNames)
    {
        var s = (InferenceSession)session;
        var inputs = new List<NamedOnnxValue>(names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            var dims = shapes[i].Select(d => (int)d).ToArray();
            bool half = s.InputMetadata.TryGetValue(names[i], out var m) && m.ElementDataType == TensorElementType.Float16;
            NamedOnnxValue v = values[i] switch
            {
                float[] f when half => NamedOnnxValue.CreateFromTensor(names[i], new DenseTensor<Float16>(f.Select(x => (Float16)x).ToArray(), dims)),
                float[] f => NamedOnnxValue.CreateFromTensor(names[i], new DenseTensor<float>(f, dims)),
                long[] l => NamedOnnxValue.CreateFromTensor(names[i], new DenseTensor<long>(l, dims)),
                int[] n => NamedOnnxValue.CreateFromTensor(names[i], new DenseTensor<int>(n, dims)),
                bool[] b => NamedOnnxValue.CreateFromTensor(names[i], new DenseTensor<bool>(b, dims)),
                byte[] u => NamedOnnxValue.CreateFromTensor(names[i], new DenseTensor<byte>(u, dims)),
                _ => throw new ArgumentException($"Input {names[i]}: unsupported array type {values[i].GetType().Name}."),
            };
            inputs.Add(v);
        }
        using var results = outputNames is null ? s.Run(inputs) : s.Run(inputs, outputNames);
        var outNames = new List<string>();
        var outValues = new List<Array>();
        var outShapes = new List<long[]>();
        foreach (var r in results)
        {
            outNames.Add(r.Name);
            switch (r.ElementType)
            {
                case TensorElementType.Float:
                    { var t = r.AsTensor<float>(); outValues.Add(t.ToArray()); outShapes.Add(t.Dimensions.ToArray().Select(d => (long)d).ToArray()); break; }
                case TensorElementType.Float16:
                    { var t = r.AsTensor<Float16>(); outValues.Add(t.ToArray().Select(h => (float)h).ToArray()); outShapes.Add(t.Dimensions.ToArray().Select(d => (long)d).ToArray()); break; }
                case TensorElementType.Int64:
                    { var t = r.AsTensor<long>(); outValues.Add(t.ToArray()); outShapes.Add(t.Dimensions.ToArray().Select(d => (long)d).ToArray()); break; }
                case TensorElementType.Int32:
                    { var t = r.AsTensor<int>(); outValues.Add(t.ToArray()); outShapes.Add(t.Dimensions.ToArray().Select(d => (long)d).ToArray()); break; }
                case TensorElementType.Bool:
                    { var t = r.AsTensor<bool>(); outValues.Add(t.ToArray()); outShapes.Add(t.Dimensions.ToArray().Select(d => (long)d).ToArray()); break; }
                case TensorElementType.UInt8:
                    { var t = r.AsTensor<byte>(); outValues.Add(t.ToArray()); outShapes.Add(t.Dimensions.ToArray().Select(d => (long)d).ToArray()); break; }
                default:
                    throw new NotSupportedException($"Output {r.Name}: element type {r.ElementType} is not supported.");
            }
        }
        return (outNames.ToArray(), outValues.ToArray(), outShapes.ToArray());
    }

    public static void Close(object session) => ((InferenceSession)session).Dispose();

    /// <summary>Notes about the native libraries (missing files), empty when all is well.</summary>
    public static string NativeNote() { LoadNative(); return _nativeNote; }
}
