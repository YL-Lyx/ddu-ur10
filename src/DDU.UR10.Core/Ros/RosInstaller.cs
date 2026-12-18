using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace DDU.UR10.Core.Ros;

/// <summary>The .json file next to a DDU-UR10-ROS2 archive (written by ros/distro/build.ps1).</summary>
public sealed record RosArchiveManifest(string Name, string Version, string File, long Size, string Sha256)
{
    public static RosArchiveManifest Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string S(string key) => r.TryGetProperty(key, out var v) ? v.GetString() ?? "" : throw new FormatException($"manifest has no {key}");
        var m = new RosArchiveManifest(S("name"), S("version"), S("file"),
            r.TryGetProperty("size", out var size) ? size.GetInt64() : throw new FormatException("manifest has no size"), S("sha256").ToLowerInvariant());
        if (m.Name != RosEnvironment.DistroName) throw new FormatException($"manifest is for {m.Name}, not {RosEnvironment.DistroName}");
        if (m.Sha256.Length != 64 || !m.Sha256.All(Uri.IsHexDigit)) throw new FormatException("manifest sha256 is not a SHA-256");
        if (m.File.Contains('/') || m.File.Contains('\\') || m.File.Contains("..")) throw new FormatException("manifest file name is not a plain name");
        return m;
    }
}

/// <summary>
/// Downloads the DDU-UR10-ROS2 archive from the plugin's GitHub release, checks its SHA-256 against the manifest and
/// imports it with <c>wsl --import</c> (no administrator rights). A cut download goes on where it stopped.
/// </summary>
public static class RosInstaller
{
    /// <summary>The DDU-UR10-ROS2 version this plugin build is made for.</summary>
    public const string ExpectedVersion = "0.1.0";

    /// <summary>Release folder of <see cref="ExpectedVersion"/>.</summary>
    public static readonly Uri ReleaseBase = new($"https://github.com/YL-Lyx/ddu-ur10/releases/download/ddu-ur10-ros2-v{ExpectedVersion}/");

    public static string ManifestName => $"{RosEnvironment.DistroName}-{ExpectedVersion}.json";

    /// <summary>%LOCALAPPDATA%\DDU_UR10\ros2\download.</summary>
    public static string DownloadFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DDU_UR10", "ros2", "download");

    /// <summary>Downloads the manifest and the archive into <see cref="DownloadFolder"/>; returns the checked archive.</summary>
    /// <param name="progress">Bytes done and total, from a background thread.</param>
    public static async Task<string> DownloadAsync(IProgress<(long Done, long Total)>? progress, CancellationToken ct,
        Uri? releaseBase = null, HttpMessageHandler? handler = null)
    {
        releaseBase ??= ReleaseBase;
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = Timeout.InfiniteTimeSpan;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DDU-UR10-plugin");

        using var manifestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        manifestTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        var manifestUri = new Uri(releaseBase, ManifestName);
        using var manifestResponse = await http.GetAsync(manifestUri, manifestTimeout.Token).ConfigureAwait(false);
        if (!manifestResponse.IsSuccessStatusCode)
            throw new InvalidOperationException($"{manifestUri} answered {(int)manifestResponse.StatusCode} {manifestResponse.ReasonPhrase}: " +
                "the DDU-UR10-ROS2 download is not published there (yet). Use “Install from a file…” with an archive you have.");
        var manifest = RosArchiveManifest.Parse(await manifestResponse.Content.ReadAsStringAsync(manifestTimeout.Token).ConfigureAwait(false));

        Directory.CreateDirectory(DownloadFolder);
        string target = Path.Combine(DownloadFolder, manifest.File);
        string part = target + ".part";
        if (File.Exists(target) && new FileInfo(target).Length == manifest.Size && await Sha256Async(target, ct).ConfigureAwait(false) == manifest.Sha256)
            return target;

        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > manifest.Size) { File.Delete(part); have = 0; }
        for (int attempt = 1; have < manifest.Size; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(releaseBase, manifest.File));
                if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (have > 0 && response.StatusCode != System.Net.HttpStatusCode.PartialContent) have = 0;   // no resume: start over
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var file = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                var buffer = new byte[1 << 20];
                int n;
                while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    have += n;
                    progress?.Report((have, manifest.Size));
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException && !ct.IsCancellationRequested && attempt < 20)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt, 5)), ct).ConfigureAwait(false);   // dropped connection: go on from here
                have = File.Exists(part) ? new FileInfo(part).Length : 0;
            }
        }

        string hash = await Sha256Async(part, ct).ConfigureAwait(false);
        if (hash != manifest.Sha256)
        {
            File.Delete(part);
            throw new InvalidOperationException($"the download is damaged (SHA-256 {hash[..12]}…, expected {manifest.Sha256[..12]}…); it was deleted, try again");
        }
        File.Move(part, target, overwrite: true);
        return target;
    }

    /// <summary>Imports <paramref name="archive"/> as DDU-UR10-ROS2 (replaces nothing: fails if it is installed).</summary>
    public static void Install(string archive)
    {
        if (!File.Exists(archive)) throw new FileNotFoundException("archive not found", archive);
        RosEnvironment.Import(archive);
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false)).ToLowerInvariant();
    }
}
