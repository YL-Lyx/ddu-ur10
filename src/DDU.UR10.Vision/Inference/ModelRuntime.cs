using DDU.UR10.Vision.Models;

namespace DDU.UR10.Vision.Inference;

/// <summary>Why a model component cannot run yet, in words for its message bar.</summary>
public sealed class ModelUnavailableException(string message, ModelInfo? model = null) : Exception(message)
{
    /// <summary>The model to download, or null when the runtime package is what is missing.</summary>
    public ModelInfo? Model { get; } = model;
}

/// <summary>
/// Open models, shared by all components: a model is loaded when a component first needs it and closed when no
/// component uses it any more (COMPONENTS.md section 3.5). Each file is opened exactly once: components that need it
/// while it opens wait for that one open. Opens run one at a time, because opening a model on the GPU compiles it, and
/// several compiles at once each take many times longer. <see cref="Prepare"/> starts opening a model before the first
/// picture arrives.
/// </summary>
public static class ModelRuntime
{
    static readonly object Gate = new();
    static readonly Dictionary<string, ModelSession> Sessions = new();
    static readonly Dictionary<string, Task<ModelSession>> Opening = new();
    static readonly Dictionary<string, HashSet<object>> Owners = new();
    static readonly Dictionary<string, TimeSpan> OpenTimes = new();
    static readonly SemaphoreSlim OpenQueue = new(1, 1);

    /// <summary>Use the GPU (DirectML) when possible. Off = CPU only (slower, no GPU memory).</summary>
    public static bool PreferGpu { get; set; } = true;

    /// <summary>Throws <see cref="ModelUnavailableException"/> when the runtime package or the model is missing.</summary>
    public static ModelInfo Require(string modelId)
    {
        if (!OnnxHost.Available) throw new ModelUnavailableException(OnnxHost.Status);
        var m = ModelCatalog.Find(modelId) ?? throw new ModelUnavailableException($"This plugin version has no model '{modelId}' in its model list.");
        var state = ModelStore.StateOf(m);
        if (state == ModelState.Installed) return m;
        string verb = state == ModelState.Damaged ? "needs to be downloaded again" : "is not downloaded";
        throw new ModelUnavailableException($"Needs {m.Title} ({ModelCatalog.FormatSize(m.Size)}): it {verb}. Click Get model.", m);
    }

    /// <summary>The open session for one file of a model, opening it on first use (or waiting for the open already
    /// under way); <paramref name="owner"/> is the component that uses it.</summary>
    public static ModelSession Get(object owner, string modelId, string fileName)
    {
        var task = Start(owner, modelId, fileName);
        try { return task.GetAwaiter().GetResult(); }
        catch (Exception e) when (IsOutOfMemory(e) && e is not ModelUnavailableException)
        {
            var m = ModelCatalog.Find(modelId);
            throw new ModelUnavailableException(OperatingSystem.IsWindows()
                ? $"Not enough GPU memory for {m?.Title ?? modelId}. Close other models or programs, or switch this component to CPU."
                : $"Not enough memory for {m?.Title ?? modelId}. Close other models or programs.");
        }
    }

    /// <summary>Starts opening every ONNX file of the models in the background (no wait), so the first picture does not
    /// pay for the open. Missing models are skipped; <see cref="Require"/> reports them.</summary>
    public static void Prepare(object owner, IEnumerable<string> modelIds)
    {
        foreach (var id in modelIds)
        {
            var m = ModelCatalog.Find(id);
            if (m is null || !OnnxHost.Available || ModelStore.StateOf(m) != ModelState.Installed) continue;
            foreach (var f in m.Files.Where(f => f.Name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)))
                Start(owner, id, f.Name);
        }
    }

    /// <summary>True while any file of the model is still being opened.</summary>
    public static bool IsOpening(string modelId)
    {
        lock (Gate) return Opening.Keys.Any(k => k.StartsWith(modelId + "/", StringComparison.Ordinal));
    }

    /// <summary>How long opening each file took (key "model/file"), for status texts and tests.</summary>
    public static IReadOnlyDictionary<string, TimeSpan> OpenTime()
    {
        lock (Gate) return new Dictionary<string, TimeSpan>(OpenTimes);
    }

    static Task<ModelSession> Start(object owner, string modelId, string fileName)
    {
        var m = Require(modelId);
        string key = modelId + "/" + fileName;
        lock (Gate)
        {
            if (!Owners.TryGetValue(key, out var set)) Owners[key] = set = new HashSet<object>(ReferenceEqualityComparer.Instance);
            set.Add(owner);
            if (Sessions.TryGetValue(key, out var s)) return Task.FromResult(s);
            if (Opening.TryGetValue(key, out var running)) return running;
            var task = Task.Run(async () =>
            {
                await OpenQueue.WaitAsync().ConfigureAwait(false);
                var started = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var opened = OnnxHost.Open(ModelStore.PathOf(m, fileName), PreferGpu && m.Device != "cpu");
                    lock (Gate)
                    {
                        OpenTimes[key] = started.Elapsed;
                        Opening.Remove(key);
                        if (!Owners.TryGetValue(key, out var users) || users.Count == 0)
                        {
                            opened.Dispose();   // every component that wanted it was removed while it opened
                            throw new OperationCanceledException();
                        }
                        Sessions[key] = opened;
                    }
                    VisionLog.Write($"Opened {key} in {started.Elapsed.TotalSeconds:0.0} s on {opened.Provider}");
                    return opened;
                }
                catch
                {
                    lock (Gate) Opening.Remove(key);
                    throw;
                }
                finally { OpenQueue.Release(); }
            });
            Opening[key] = task;
            return task;
        }
    }

    public static bool IsOutOfMemory(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException)
        {
            string t = x.Message;
            if (x is OutOfMemoryException || t.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("E_OUTOFMEMORY", StringComparison.Ordinal) || t.Contains("887A0005", StringComparison.Ordinal) ||
                t.Contains("DXGI_ERROR_DEVICE_REMOVED", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>The component no longer uses any model: models nobody uses are closed and their memory freed.</summary>
    public static void Release(object owner)
    {
        var close = new List<ModelSession>();
        lock (Gate)
        {
            foreach (var (key, set) in Owners)
            {
                if (!set.Remove(owner) || set.Count > 0) continue;
                if (Sessions.Remove(key, out var s)) close.Add(s);
            }
        }
        foreach (var s in close) s.Dispose();
    }

    /// <summary>Closes every model of one id (before it is deleted or updated).</summary>
    public static void Unload(string modelId)
    {
        var close = new List<ModelSession>();
        lock (Gate)
            foreach (var key in Sessions.Keys.Where(k => k.StartsWith(modelId + "/", StringComparison.Ordinal)).ToList())
                if (Sessions.Remove(key, out var s)) close.Add(s);
        foreach (var s in close) s.Dispose();
    }

    /// <summary>Open models and where they run, for status texts.</summary>
    public static IReadOnlyList<(string Key, string Provider)> Open()
    {
        lock (Gate) return Sessions.Select(kv => (kv.Key, kv.Value.Provider)).ToList();
    }
}
