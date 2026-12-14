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
/// component uses it any more (COMPONENTS.md section 3.5).
/// </summary>
public static class ModelRuntime
{
    static readonly object Gate = new();
    static readonly Dictionary<string, ModelSession> Sessions = new();
    static readonly Dictionary<string, HashSet<object>> Owners = new();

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

    /// <summary>The open session for one file of a model, opening it on first use; <paramref name="owner"/> is the
    /// component that uses it.</summary>
    public static ModelSession Get(object owner, string modelId, string fileName)
    {
        var m = Require(modelId);
        string key = modelId + "/" + fileName;
        lock (Gate)
        {
            if (!Owners.TryGetValue(key, out var set)) Owners[key] = set = new HashSet<object>(ReferenceEqualityComparer.Instance);
            set.Add(owner);
            if (Sessions.TryGetValue(key, out var s)) return s;
        }
        ModelSession opened;
        try
        {
            opened = OnnxHost.Open(ModelStore.PathOf(m, fileName), PreferGpu && m.Device != "cpu");
        }
        catch (Exception e) when (IsOutOfMemory(e))
        {
            throw new ModelUnavailableException($"Not enough GPU memory for {m.Title}. Close other models or programs, or switch this component to CPU.");
        }
        lock (Gate)
        {
            if (Sessions.TryGetValue(key, out var other)) { opened.Dispose(); return other; }
            Sessions[key] = opened;
            return opened;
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
