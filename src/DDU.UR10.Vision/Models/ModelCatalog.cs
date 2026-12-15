using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DDU.UR10.Vision.Models;

/// <summary>One file of a model: its name on disk, size and SHA-256 (lower-case hex).</summary>
public sealed record ModelFile(string Name, long Size, string Sha256)
{
    /// <summary>Optional: the file is fetched under this asset name (release assets share one folder); default
    /// "&lt;model id&gt;-&lt;version&gt;-&lt;name&gt;".</summary>
    public string? Asset { get; init; }
}

/// <summary>A model the plugin knows, as compiled into this plugin version (COMPONENTS.md section 3.1).</summary>
public sealed record ModelInfo
{
    public required string Id { get; init; }
    public required string Version { get; init; }
    public required string Title { get; init; }
    public required string[] UsedBy { get; init; }
    public required string Licence { get; init; }
    public string LicenceUrl { get; init; } = "";
    /// <summary>Where the files were taken from (community export, or exported by the project).</summary>
    public string Origin { get; init; } = "";
    public required ModelFile[] Files { get; init; }
    public string Stage { get; init; } = "";
    /// <summary>"cpu" when the model must not run on DirectML (ALIKED hangs the GPU there, measured 2026-12-14).</summary>
    public string Device { get; init; } = "";

    [JsonIgnore]
    public long Size => Files.Sum(f => f.Size);

    [JsonIgnore]
    public string Label => $"{Title} {Version}";

    public string AssetName(ModelFile f) => f.Asset ?? $"{Id}-{Version}-{f.Name}";

    public override string ToString() => $"{Label} ({ModelCatalog.FormatSize(Size)})";
}

/// <summary>The model list compiled into the plugin (embedded catalog.json): which files and versions this plugin
/// version works with, and where they are downloaded from.</summary>
public static class ModelCatalog
{
    sealed class CatalogFile
    {
        public string BaseUrl { get; set; } = "";
        public List<ModelInfo> Models { get; set; } = new();
    }

    static readonly Lazy<CatalogFile> Data = new(Load);

    static CatalogFile Load()
    {
        var asm = typeof(ModelCatalog).Assembly;
        using var stream = asm.GetManifestResourceStream("DDU.UR10.Vision.Models.catalog.json")
            ?? throw new InvalidOperationException("The model list is missing from the plugin.");
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip };
        return JsonSerializer.Deserialize<CatalogFile>(stream, options) ?? new CatalogFile();
    }

    /// <summary>The one fixed, project-owned address the files come from (a GitHub Release of the project).</summary>
    public static string BaseUrl => BaseUrlOverride ?? Data.Value.BaseUrl;

    /// <summary>Tests only: a local server instead of the release address.</summary>
    internal static string? BaseUrlOverride { get; set; }

    public static IReadOnlyList<ModelInfo> All => Data.Value.Models;

    public static ModelInfo? Find(string id) => All.FirstOrDefault(m => m.Id == id);

    public static ModelInfo Get(string id) => Find(id) ?? throw new KeyNotFoundException($"Model '{id}' is not in this plugin's model list.");

    public static Uri UrlOf(ModelInfo model, ModelFile file) => new(BaseUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(model.AssetName(file)));

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0} KB",
        _ => $"{bytes} B",
    };
}
