using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace DDU.UR10.Vision.Models;

/// <summary>A download's state, for the model window and the components waiting for the model.</summary>
public sealed record DownloadState(string ModelId, long Done, long Total, string Text, bool Running, bool Failed)
{
    public double Fraction => Total > 0 ? Math.Clamp(Done / (double)Total, 0, 1) : 0;
}

/// <summary>
/// Downloads models, one background task per model, only when the user starts it. HTTPS from the one address in the
/// model list, through the Windows proxy settings; resumes a partial file; checks SHA-256 before a file is used.
/// </summary>
public static class ModelDownloads
{
    static readonly object Gate = new();
    static readonly Dictionary<string, (CancellationTokenSource Cancel, DownloadState State)> Jobs = new();
    static readonly HttpClient Http = CreateClient();

    /// <summary>Raised (on a background thread) whenever a download's state changes or a model is installed or removed.</summary>
    public static event Action<string>? Changed;

    static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            // The Windows (Internet Options) proxy, as the rest of the system uses.
            UseProxy = true,
            Proxy = HttpClient.DefaultProxy,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AllowAutoRedirect = true,       // GitHub release assets redirect to their storage host
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DDU-UR10-plugin/" + (typeof(ModelDownloads).Assembly.GetName().Version?.ToString(3) ?? "0"));
        return client;
    }

    public static DownloadState? StateOf(string modelId)
    {
        lock (Gate) return Jobs.TryGetValue(modelId, out var j) ? j.State : null;
    }

    public static bool IsRunning(string modelId) => StateOf(modelId)?.Running == true;

    /// <summary>Starts downloading a model in the background (no-op when it is already running or installed).</summary>
    public static void Start(ModelInfo model)
    {
        lock (Gate)
        {
            if (Jobs.TryGetValue(model.Id, out var j) && j.State.Running) return;
            var cts = new CancellationTokenSource();
            Jobs[model.Id] = (cts, new DownloadState(model.Id, 0, model.Size, "Starting...", true, false));
            _ = Task.Run(() => Run(model, cts.Token));
        }
        Raise(model.Id);
    }

    public static void Cancel(string modelId)
    {
        lock (Gate)
            if (Jobs.TryGetValue(modelId, out var j)) j.Cancel.Cancel();
    }

    /// <summary>Tells listeners a model was installed or removed outside a download (import, delete).</summary>
    public static void NotifyChanged(string modelId) => Raise(modelId);

    static void Set(string id, DownloadState s)
    {
        lock (Gate)
            if (Jobs.TryGetValue(id, out var j)) Jobs[id] = (j.Cancel, s);
        Raise(id);
    }

    static void Raise(string id)
    {
        try { Changed?.Invoke(id); } catch { /* a listener's problem must not stop the download */ }
    }

    static async Task Run(ModelInfo model, CancellationToken cancel)
    {
        string folder = ModelStore.FolderOf(model);
        long total = model.Size, before = 0;
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var f in model.Files)
            {
                string final = Path.Combine(folder, f.Name);
                if (File.Exists(final) && new FileInfo(final).Length == f.Size && ModelStore.HashMatches(final, f.Sha256, null, cancel))
                {
                    before += f.Size;
                    continue;
                }
                string part = final + ".part";
                await DownloadFile(model, f, part, before, total, cancel).ConfigureAwait(false);
                Set(model.Id, new DownloadState(model.Id, before + f.Size, total, $"Checking {f.Name}...", true, false));
                if (!ModelStore.HashMatches(part, f.Sha256, null, cancel))
                {
                    File.Delete(part);
                    throw new InvalidDataException($"{f.Name} does not match the SHA-256 in the model list and was deleted. Nothing unverified is loaded. Try again; if it happens again, the file on the server is wrong.");
                }
                File.Move(part, final, overwrite: true);
                before += f.Size;
            }
            var bad = ModelStore.Verify(model, null, cancel);
            if (bad.Count > 0) throw new InvalidDataException($"{string.Join(", ", bad)} failed the final check.");
            Set(model.Id, new DownloadState(model.Id, total, total, "Installed.", false, false));
        }
        catch (OperationCanceledException)
        {
            Set(model.Id, new DownloadState(model.Id, before, total, "Cancelled. Download again to continue where it stopped.", false, false));
        }
        catch (Exception e)
        {
            Set(model.Id, new DownloadState(model.Id, before, total, Explain(e), false, true));
        }
    }

    static async Task DownloadFile(ModelInfo model, ModelFile f, string part, long before, long total, CancellationToken cancel)
    {
        var url = ModelCatalog.UrlOf(model, f);
        for (int attempt = 0; ; attempt++)
        {
            long have = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (have > f.Size) { File.Delete(part); have = 0; }
            if (have == f.Size) return;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
            try
            {
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new FileNotFoundException($"{model.AssetName(f)} is not on the server ({url.Host}). This plugin version may be newer than the published models.");
                response.EnsureSuccessStatusCode();
                bool resumed = response.StatusCode == HttpStatusCode.PartialContent;
                if (!resumed) have = 0;
                await using var body = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
                await using var file = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                var buffer = new byte[1 << 20];
                long done = have;
                long lastReport = 0;
                int n;
                while ((n = await body.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, n), cancel).ConfigureAwait(false);
                    done += n;
                    if (done - lastReport > (1 << 20) || done == f.Size)
                    {
                        lastReport = done;
                        Set(model.Id, new DownloadState(model.Id, before + done, total,
                            $"Downloading {f.Name}: {ModelCatalog.FormatSize(before + done)} of {ModelCatalog.FormatSize(total)}", true, false));
                    }
                }
                if (done < f.Size) throw new IOException("The connection closed early.");
                return;
            }
            catch (Exception e) when (attempt < 3 && IsTransient(e) && !cancel.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 << attempt), cancel).ConfigureAwait(false);
            }
        }
    }

    static bool IsTransient(Exception e) => (e is IOException && e is not FileNotFoundException) || (e is HttpRequestException h && h.InnerException is IOException) ||
        (e is HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError });

    /// <summary>Plain words for a failed download; a blocked network is never reported as a broken model.</summary>
    public static string Explain(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException)
        {
            if (x is SocketException s)
            {
                if (s.SocketErrorCode == SocketError.AccessDenied)       // 10013: a firewall rule (the lab PCs)
                    return "This network blocks downloads. Import the models from the DDU shared drive (Import from folder).";
                if (s.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
                    return "No internet connection (the address cannot be resolved). Connect to the internet, or import the models from the DDU shared drive.";
                if (s.SocketErrorCode is SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.TimedOut or SocketError.ConnectionRefused)
                    return "The download server cannot be reached from this network. Import the models from the DDU shared drive, or try another network.";
            }
            if (x is TaskCanceledException && x.InnerException is TimeoutException)
                return "The connection timed out. This network may block downloads: import the models from the DDU shared drive.";
            if (x is FileNotFoundException or InvalidDataException) return x.Message;
            if (x is HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired })
                return "The proxy asks for a sign-in that the plugin cannot give. Import the models from the DDU shared drive.";
            if (x is UnauthorizedAccessException)
                return $"Cannot write to the models folder ({ModelStore.Root}): {x.Message}";
            if (x is IOException io && io.HResult == unchecked((int)0x80070070))
                return "Not enough disk space for the model.";
        }
        return "Download failed: " + e.Message;
    }
}
