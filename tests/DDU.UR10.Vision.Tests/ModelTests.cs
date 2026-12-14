using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DDU.UR10.TestKit;
using DDU.UR10.Vision.Models;

namespace DDU.UR10.Vision.Tests;

public static class ModelTests
{
    /// <summary>A tiny HTTP server for the download tests: serves byte arrays by name, honours Range, counts requests.</summary>
    sealed class FileServer : IDisposable
    {
        readonly HttpListener _listener = new();
        readonly Dictionary<string, byte[]> _files;
        public int Requests;
        public long LastRangeStart = -1;

        public FileServer(Dictionary<string, byte[]> files)
        {
            _files = files;
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            Port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = Task.Run(Loop);
        }

        public int Port { get; }

        public string Url => $"http://127.0.0.1:{Port}/";

        async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { return; }
                Interlocked.Increment(ref Requests);
                string name = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath.TrimStart('/'));
                if (!_files.TryGetValue(name, out var data))
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }
                long start = 0;
                string? range = ctx.Request.Headers["Range"];
                if (range is not null && range.StartsWith("bytes=", StringComparison.Ordinal))
                {
                    start = long.Parse(range[6..].TrimEnd('-'), System.Globalization.CultureInfo.InvariantCulture);
                    LastRangeStart = start;
                    ctx.Response.StatusCode = 206;
                    ctx.Response.AddHeader("Content-Range", $"bytes {start}-{data.Length - 1}/{data.Length}");
                }
                ctx.Response.ContentLength64 = data.Length - start;
                await ctx.Response.OutputStream.WriteAsync(data.AsMemory((int)start));
                ctx.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }

    static string Hex(byte[] d) => Convert.ToHexString(SHA256.HashData(d)).ToLowerInvariant();

    static (ModelInfo Model, Dictionary<string, byte[]> Files) TestModel(bool wrongHash = false)
    {
        var rng = new Random(5);
        var a = new byte[3_000_000];
        var b = new byte[1234];
        rng.NextBytes(a);
        rng.NextBytes(b);
        var model = new ModelInfo
        {
            Id = "test-model",
            Version = "1",
            Title = "Test Model",
            UsedBy = ["Nothing"],
            Licence = "MIT",
            Files =
            [
                new ModelFile("model.onnx", a.Length, wrongHash ? new string('0', 64) : Hex(a)),
                new ModelFile("LICENSE", b.Length, Hex(b)),
            ],
        };
        return (model, new Dictionary<string, byte[]> { ["test-model-1-model.onnx"] = a, ["test-model-1-LICENSE"] = b });
    }

    static string TempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "ddu-models-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return root;
    }

    static DownloadState WaitFor(string id)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < end)
        {
            var s = ModelDownloads.StateOf(id);
            if (s is { Running: false }) return s;
            Thread.Sleep(20);
        }
        throw new AssertionException("download did not finish");
    }

    [Test]
    public static void DownloadsChecksAndResumes()
    {
        var (model, files) = TestModel();
        using var server = new FileServer(files);
        string root = TempRoot();
        ModelStore.Root = root;
        ModelCatalog.BaseUrlOverride = server.Url;
        try
        {
            Assert.Equal(ModelState.NotInstalled, ModelStore.StateOf(model), "before");
            // half a file left over from an interrupted download
            Directory.CreateDirectory(ModelStore.FolderOf(model));
            File.WriteAllBytes(ModelStore.PathOf(model, "model.onnx") + ".part", files["test-model-1-model.onnx"].AsSpan(0, 1_000_000).ToArray());
            ModelDownloads.Start(model);
            var s = WaitFor(model.Id);
            Assert.False(s.Failed, s.Text);
            Assert.Equal(1_000_000L, server.LastRangeStart, "resumed where it stopped");
            Assert.Equal(ModelState.Installed, ModelStore.StateOf(model), "installed");
            // a changed file on disk is noticed (size check) without hashing
            File.WriteAllBytes(ModelStore.PathOf(model, "LICENSE"), new byte[10]);
            Assert.Equal(ModelState.Damaged, ModelStore.StateOf(model), "damaged");
            ModelStore.Delete(model);
            Assert.Equal(ModelState.NotInstalled, ModelStore.StateOf(model), "deleted");
        }
        finally
        {
            ModelCatalog.BaseUrlOverride = null;
            Directory.Delete(root, true);
        }
    }

    [Test]
    public static void WrongHashIsDeletedAndNeverLoaded()
    {
        var (model, files) = TestModel(wrongHash: true);
        using var server = new FileServer(files);
        string root = TempRoot();
        ModelStore.Root = root;
        ModelCatalog.BaseUrlOverride = server.Url;
        try
        {
            ModelDownloads.Start(model);
            var s = WaitFor(model.Id);
            Assert.True(s.Failed && s.Text.Contains("SHA-256"), s.Text);
            Assert.False(File.Exists(ModelStore.PathOf(model, "model.onnx")), "not kept");
            Assert.False(File.Exists(ModelStore.PathOf(model, "model.onnx") + ".part"), "part deleted");
            Assert.Equal(ModelState.NotInstalled, ModelStore.StateOf(model), "state");
        }
        finally
        {
            ModelCatalog.BaseUrlOverride = null;
            Directory.Delete(root, true);
        }
    }

    [Test]
    public static void BlockedNetworkSaysImport()
    {
        string text = ModelDownloads.Explain(new HttpRequestException("x", new SocketException(10013)));
        Assert.True(text.StartsWith("This network blocks downloads", StringComparison.Ordinal), text);
        string none = ModelDownloads.Explain(new HttpRequestException("x", new SocketException((int)SocketError.HostNotFound)));
        Assert.True(none.Contains("No internet"), none);
    }

    [Test]
    public static void MissingFileOnServerIsExplained()
    {
        var (model, _) = TestModel();
        using var server = new FileServer(new Dictionary<string, byte[]>());
        string root = TempRoot();
        ModelStore.Root = root;
        ModelCatalog.BaseUrlOverride = server.Url;
        try
        {
            ModelDownloads.Start(model);
            var s = WaitFor(model.Id);
            Assert.True(s.Failed && s.Text.Contains("not on the server"), s.Text);
        }
        finally
        {
            ModelCatalog.BaseUrlOverride = null;
            Directory.Delete(root, true);
        }
    }

    [Test]
    public static void CatalogIsReadable()
    {
        Assert.True(ModelCatalog.BaseUrl.StartsWith("https://github.com/YL-Lyx/ddu-ur10/releases/download/", StringComparison.Ordinal), ModelCatalog.BaseUrl);
        foreach (var m in ModelCatalog.All)
        {
            Assert.True(m.Files.Length > 0, m.Id);
            Assert.True(m.Files.All(f => f.Sha256.Length == 64 && f.Size > 0), m.Id + " hashes");
            Assert.True(m.Files.Any(f => f.Name.StartsWith("LICENSE", StringComparison.Ordinal)), m.Id + " licence file");
        }
    }
}
