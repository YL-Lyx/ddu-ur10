using System.Security.Cryptography;
using System.Text;

namespace DDU.UR10.Vision.Models;

/// <summary>State of one model on this PC.</summary>
public enum ModelState
{
    NotInstalled,
    Installed,
    /// <summary>Files are there but do not match the model list (damaged or changed): download again.</summary>
    Damaged,
}

/// <summary>
/// The models folder: %LOCALAPPDATA%\DDU_UR10\vision\models\&lt;model&gt;\&lt;version&gt;\. A model counts as installed when
/// every file has the listed size and the folder holds a "verified" note written after the SHA-256 check; hashes are
/// not computed again at every start (a 700 MB file takes seconds).
/// </summary>
public static class ModelStore
{
    const string VerifiedNote = ".verified";

    static string? _root;

    /// <summary>The models folder. Tests may point it elsewhere.</summary>
    public static string Root
    {
        get => _root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "vision", "models");
        set => _root = value;
    }

    /// <summary>The folder for the user's own trained models; never touched by Update or Delete.</summary>
    public static string UserFolder => Path.Combine(Root, "user");

    public static string FolderOf(ModelInfo m) => Path.Combine(Root, m.Id, m.Version);

    public static string PathOf(ModelInfo m, string fileName) => Path.Combine(FolderOf(m), fileName);

    public static ModelState StateOf(ModelInfo m)
    {
        string folder = FolderOf(m);
        if (!Directory.Exists(folder)) return ModelState.NotInstalled;
        bool any = false, all = true;
        foreach (var f in m.Files)
        {
            var info = new FileInfo(Path.Combine(folder, f.Name));
            if (info.Exists) any = true;
            if (!info.Exists || info.Length != f.Size) all = false;
        }
        if (!any) return ModelState.NotInstalled;
        if (!all) return ModelState.Damaged;
        string note = Path.Combine(folder, VerifiedNote);
        if (!File.Exists(note) || File.ReadAllText(note).Trim() != Fingerprint(m)) return ModelState.Damaged;
        return ModelState.Installed;
    }

    public static bool IsInstalled(ModelInfo m) => StateOf(m) == ModelState.Installed;

    /// <summary>Hashes every file and writes the verified note when all match; returns the names that do not match.</summary>
    public static List<string> Verify(ModelInfo m, IProgress<long>? progress = null, CancellationToken cancel = default)
    {
        var bad = new List<string>();
        foreach (var f in m.Files)
        {
            string path = PathOf(m, f.Name);
            if (!File.Exists(path) || new FileInfo(path).Length != f.Size || !HashMatches(path, f.Sha256, progress, cancel)) bad.Add(f.Name);
        }
        if (bad.Count == 0) File.WriteAllText(Path.Combine(FolderOf(m), VerifiedNote), Fingerprint(m));
        return bad;
    }

    static string Fingerprint(ModelInfo m) => string.Join(";", m.Files.Select(f => f.Name + ":" + f.Sha256));

    public static string Sha256Of(string path, IProgress<long>? progress = null, CancellationToken cancel = default)
    {
        using var sha = SHA256.Create();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var buffer = new byte[1 << 20];
        int n;
        long done = 0;
        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            sha.TransformBlock(buffer, 0, n, null, 0);
            done += n;
            progress?.Report(done);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    public static bool HashMatches(string path, string sha256, IProgress<long>? progress = null, CancellationToken cancel = default) =>
        string.Equals(Sha256Of(path, progress, cancel), sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>Deletes the model's folder (this version only).</summary>
    public static void Delete(ModelInfo m)
    {
        string folder = FolderOf(m);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        string parent = Path.Combine(Root, m.Id);
        if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
    }

    /// <summary>Versions of known models that this plugin version no longer uses (offered for deletion).</summary>
    public static IEnumerable<(string Id, string Version, string Folder)> OldVersions()
    {
        if (!Directory.Exists(Root)) yield break;
        foreach (var model in ModelCatalog.All)
        {
            string parent = Path.Combine(Root, model.Id);
            if (!Directory.Exists(parent)) continue;
            foreach (var dir in Directory.GetDirectories(parent))
            {
                string version = Path.GetFileName(dir);
                if (version != model.Version) yield return (model.Id, version, dir);
            }
        }
    }

    /// <summary>Disk space the models folder uses.</summary>
    public static long DiskUse()
    {
        if (!Directory.Exists(Root)) return 0;
        return new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
    }

    /// <summary>
    /// Import from a folder (the DDU shared drive, or a models folder copied from another PC). Accepts the installed
    /// layout (&lt;folder&gt;\&lt;id&gt;\&lt;version&gt;\&lt;file&gt;), or the release assets side by side (&lt;folder&gt;\&lt;id&gt;-&lt;version&gt;-&lt;file&gt;).
    /// Every file is checked against the SHA-256 in the model list before it is copied; nothing else is copied.
    /// </summary>
    public static string Import(string folder, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        var report = new StringBuilder();
        int installed = 0, already = 0, missing = 0, bad = 0;
        foreach (var m in ModelCatalog.All)
        {
            cancel.ThrowIfCancellationRequested();
            if (IsInstalled(m)) { already++; continue; }
            var sources = new List<(ModelFile File, string Path)>();
            foreach (var f in m.Files)
            {
                string a = Path.Combine(folder, m.Id, m.Version, f.Name);
                string b = Path.Combine(folder, m.AssetName(f));
                string c = Path.Combine(folder, "models", m.Id, m.Version, f.Name);
                string? found = new[] { a, b, c }.FirstOrDefault(File.Exists);
                if (found is not null) sources.Add((f, found));
            }
            if (sources.Count == 0) { missing++; continue; }
            if (sources.Count < m.Files.Length)
            {
                report.AppendLine($"{m.Label}: only {sources.Count} of {m.Files.Length} files in the folder; not imported.");
                missing++;
                continue;
            }
            progress?.Report($"Checking {m.Label}...");
            var wrong = sources.Where(s => new FileInfo(s.Path).Length != s.File.Size || !HashMatches(s.Path, s.File.Sha256, null, cancel))
                .Select(s => s.File.Name).ToList();
            if (wrong.Count > 0)
            {
                report.AppendLine($"{m.Label}: {string.Join(", ", wrong)} do not match the model list (damaged or a different version); not imported.");
                bad++;
                continue;
            }
            progress?.Report($"Copying {m.Label}...");
            string target = FolderOf(m);
            Directory.CreateDirectory(target);
            foreach (var (f, path) in sources) File.Copy(path, Path.Combine(target, f.Name), overwrite: true);
            File.WriteAllText(Path.Combine(target, VerifiedNote), Fingerprint(m));
            installed++;
            report.AppendLine($"{m.Label}: imported.");
        }
        report.Insert(0, $"Imported {installed}, already installed {already}, not in the folder {missing}, rejected {bad}.{Environment.NewLine}");
        return report.ToString().TrimEnd();
    }
}
