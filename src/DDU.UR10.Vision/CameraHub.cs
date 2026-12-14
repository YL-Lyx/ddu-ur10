using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DDU.UR10.Vision;

/// <summary>Settings of a <see cref="CameraHub"/>.</summary>
public sealed class CameraHubOptions
{
    /// <summary>Keys, certificate and pairings. Machine-specific: keep it out of roaming folders and OneDrive.</summary>
    public required string StateDirectory { get; init; }

    /// <summary>First HTTPS port tried for phones; the next ones up to <see cref="LastPhonePort"/> if it is taken.</summary>
    public int PhonePort { get; init; } = 8443;
    public int LastPhonePort { get; init; } = 8450;

    /// <summary>Serve the token-protected local API on 127.0.0.1 (for Python tools, the preview page).</summary>
    public bool LocalApi { get; init; }
    public int LocalApiPort { get; init; } = 8791;

    /// <summary>Only offer the phone page on these addresses (null = every Wi-Fi, Bluetooth and USB tethering address).</summary>
    public IReadOnlyCollection<IPAddress>? OnlyAddresses { get; init; }

    /// <summary>Log sink; called from background threads.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>Where a phone connection is stuck, as far as the hub can tell from the server side.</summary>
public enum HubStage
{
    /// <summary>Hub not listening (no usable network, or stopped).</summary>
    NotListening,
    /// <summary>Waiting; nothing has connected yet.</summary>
    Waiting,
    /// <summary>Waited 30 s and no phone connected at all: firewall, different network, or client isolation.</summary>
    NoConnection,
    /// <summary>Phone connected but rejected the certificate.</summary>
    CertificateNotAccepted,
    /// <summary>Page opened, phone not paired (code used or wrong PIN).</summary>
    NotPaired,
    /// <summary>Paired, but no pictures: camera not opened or not allowed.</summary>
    NoFrames,
    /// <summary>Pictures arriving.</summary>
    Live,
    /// <summary>Pictures stopped: phone locked, page in the background, or network lost.</summary>
    Stopped,
}

/// <summary>
/// The phone camera hub: phones open an HTTPS page on this PC, pair once, and send JPEG frames.
/// C# port of phone_vision/hub.py with the same protocol, so the same phone page and the same Python
/// tools work with both. Pictures stay in memory only.
/// </summary>
public sealed partial class CameraHub : IDisposable
{
    public const double StaleSeconds = 3.0;           // no new frame for this long = disconnected
    private const double RecentSeconds = 0.8;          // pick the sharpest frame from this window
    private const int MaxFrames = 40;
    private const int MaxFrameBytes = 3 * 1024 * 1024;
    private const string CookieName = "pv_device";
    private const int CookieAgeSeconds = 30 * 24 * 3600;
    private static readonly Dictionary<string, double> Sensitivity = new()
    {
        ["low"] = 0.15, ["medium"] = 0.06, ["high"] = 0.02,
    };

    private readonly CameraHubOptions _options;
    private readonly Certificates _certificates;
    private readonly string _devicesFile;
    private readonly string _localToken;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _networkChanged = new(0);
    private Task? _watcher;
    private bool _started, _disposed;

    // frames
    private readonly List<CameraFrame> _frames = new();
    private long _seq;
    private TaskCompletionSource _newFrame = NewSignal();
    private string? _owner;
    private string _pageId = "";
    private long _pageN = -1;
    private double _lagMs;
    private int _hiId;
    private long _fastUntil;

    // looks (pictures handed to tools through the local API)
    private float[]? _baseline;
    private int _lookCount;
    private readonly List<(string Time, string Kind)> _looks = new();

    // pairing
    private readonly Dictionary<string, (string Ua, string Paired)> _devices;
    private readonly Dictionary<string, Queue<long>> _fails = new();
    private string _qrKey = "", _pin = "";

    // WebRTC signalling between the phone and a preview page
    private readonly Dictionary<string, Viewer> _viewers = new();

    // diagnosis (Clock ticks; 0 = never)
    private long _since, _lastTcp, _lastTlsOk, _lastTlsFail, _lastPage, _lastPairedRequest, _lastFrame;

    private static readonly Lazy<(string Html, string Version)> PhonePage = new(() => LoadPage("phone.html"));
    private static readonly Lazy<(string Html, string Version)> PanelPage = new(() => LoadPage("panel.html"));

    private sealed class Viewer
    {
        public long Seen = Clock.Now;
        public readonly TaskCompletionSource<string> Offer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<string> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A new frame arrived (called on a network thread).</summary>
    public event Action<CameraFrame>? FrameArrived;

    /// <summary>Pairing code, listening addresses or paired phones changed.</summary>
    public event Action? Changed;

    /// <summary>The local API asked the hub to shut down (/api/shutdown).</summary>
    public event Action? ShutdownRequested;

    public CameraHub(CameraHubOptions options)
    {
        _options = options;
        Directory.CreateDirectory(options.StateDirectory);
        _certificates = new Certificates(options.StateDirectory);
        _devicesFile = Path.Combine(options.StateDirectory, "devices.json");
        _devices = LoadDevices(_devicesFile);
        _localToken = LoadOrCreateToken(Path.Combine(options.StateDirectory, "local_token"));
        RotateKeys();
    }

    // ================================================================== lifetime

    /// <summary>Starts listening for phones (and the local API if enabled). Returns immediately.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            _started = true;
            _since = Clock.Now;
        }
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        _watcher = Task.Run(() => WatchNetworkAsync(_stop.Token));
        if (_options.LocalApi) StartLocalApi();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _stop.Cancel();
        StopAllPhoneListeners();
        StopLocalApi();
        try
        {
            _watcher?.Wait(2000);
        }
        catch (AggregateException)
        {
            // already logged by the loop
        }
        _stop.Dispose();
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => _networkChanged.Release();

    private void Log(string message)
    {
        try
        {
            _options.Log?.Invoke(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + message);
        }
        catch (Exception)
        {
            // a failing log sink must not stop the hub
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception e)
        {
            Log("Changed handler failed: " + e.Message);
        }
    }

    // ================================================================== public state

    /// <summary>True while frames arrive (the last one is younger than 3 s).</summary>
    public bool IsLive
    {
        get
        {
            lock (_gate) return LiveLocked();
        }
    }

    private bool LiveLocked() => _frames.Count > 0 && Clock.SecondsSince(_frames[^1].Arrived) < StaleSeconds;

    /// <summary>The newest frame, or null if none is fresh.</summary>
    public CameraFrame? Latest
    {
        get
        {
            lock (_gate) return LiveLocked() ? _frames[^1] : null;
        }
    }

    /// <summary>Frames per second over the last 3 s.</summary>
    public double Fps
    {
        get
        {
            lock (_gate) return FpsLocked();
        }
    }

    private double FpsLocked()
    {
        var times = _frames.Where(f => Clock.SecondsSince(f.Arrived) < StaleSeconds).Select(f => f.Arrived).ToList();
        if (times.Count < 2 || times[^1] <= times[0]) return 0;
        return Math.Round((times.Count - 1) / Clock.ToSeconds(times[^1] - times[0]), 1);
    }

    /// <summary>The phone's measured transfer time, ms.</summary>
    public double LagMs
    {
        get
        {
            lock (_gate) return _lagMs;
        }
    }

    /// <summary>Current 8-digit PIN (single use).</summary>
    public string Pin
    {
        get
        {
            lock (_gate) return _pin;
        }
    }

    /// <summary>Phone page addresses with the single-use pairing key: one per listening adapter.</summary>
    public IReadOnlyList<(string Url, string Adapter)> PairingUrls
    {
        get
        {
            lock (_gate) return _listeners.Values.Select(l => (BaseUrl(l) + "#k=" + _qrKey, l.Address.Adapter)).ToList();
        }
    }

    /// <summary>Phone page addresses without the key.</summary>
    public IReadOnlyList<(string Url, string Adapter)> PhoneUrls
    {
        get
        {
            lock (_gate) return _listeners.Values.Select(l => (BaseUrl(l), l.Address.Adapter)).ToList();
        }
    }

    private string BaseUrl(PhoneListener l) => $"https://{l.Address.Address}:{_phonePort}/";

    /// <summary>Number of paired phones.</summary>
    public int PairedPhones
    {
        get
        {
            lock (_gate) return _devices.Count;
        }
    }

    /// <summary>User agent of the phone that is sending pictures, if any.</summary>
    public string? Device
    {
        get
        {
            lock (_gate) return LiveLocked() && _owner is not null && _devices.TryGetValue(_owner, out var d) ? d.Ua : null;
        }
    }

    /// <summary>Port the phone page is served on (0 before the first listener started).</summary>
    public int PhonePort
    {
        get
        {
            lock (_gate) return _phonePort;
        }
    }

    /// <summary>Token for the local API (X-Local-Token header).</summary>
    public string LocalToken => _localToken;

    /// <summary>Error text if the local API could not start (port taken), else null.</summary>
    public string? LocalApiError { get; private set; }

    /// <summary>Where a phone connection is stuck, judged from the server side.</summary>
    public HubStage Stage
    {
        get
        {
            lock (_gate)
            {
                if (!_started || _listeners.Count == 0) return HubStage.NotListening;
                if (LiveLocked()) return HubStage.Live;
                if (_lastFrame != 0) return HubStage.Stopped;
                if (_lastPairedRequest != 0) return HubStage.NoFrames;
                if (_lastPage != 0) return HubStage.NotPaired;
                if (_lastTlsFail != 0 && _lastTlsOk == 0) return HubStage.CertificateNotAccepted;
                if (_lastTcp == 0 && Clock.SecondsSince(_since) > 30) return HubStage.NoConnection;
                return HubStage.Waiting;
            }
        }
    }

    /// <summary>Keep the phone at full rate (60 ms per frame) for the next <paramref name="seconds"/>.</summary>
    public void RequestFast(double seconds = 3)
    {
        lock (_gate) _fastUntil = Math.Max(_fastUntil, Clock.Now + Clock.FromSeconds(seconds));
    }

    /// <summary>Forgets every paired phone and issues a new code.</summary>
    public void Unpair()
    {
        lock (_gate)
        {
            _devices.Clear();
            SaveDevicesLocked();
            _frames.Clear();
            _owner = null;
            RotateKeysLocked();
        }
        RaiseChanged();
    }

    // ================================================================== pairing

    private void RotateKeys()
    {
        lock (_gate) RotateKeysLocked();
    }

    private void RotateKeysLocked()
    {
        _qrKey = TokenUrlSafe(16);
        _pin = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
    }

    internal static string TokenUrlSafe(int bytes) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static bool SameText(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private string? DeviceOf(HttpRequest request)
    {
        string h = Sha(request.Cookie(CookieName) ?? "");
        lock (_gate)
        {
            if (!_devices.ContainsKey(h)) return null;
            _lastPairedRequest = Clock.Now;
            return h;
        }
    }

    private bool TooManyFails(string ip)
    {
        lock (_gate)
        {
            int Recent(string k) => _fails.TryGetValue(k, out var q) ? q.Count(t => Clock.SecondsSince(t) < 60) : 0;
            return Recent(ip) >= 5 || Recent("*") >= 15;
        }
    }

    private string? Pair(string ip, string key, string userAgent)
    {
        string? token = null;
        lock (_gate)
        {
            bool ok = SameText(key, _qrKey) || SameText(key, _pin);
            if (!ok)
            {
                foreach (string k in new[] { ip, "*" })
                {
                    if (!_fails.TryGetValue(k, out var q)) _fails[k] = q = new Queue<long>();
                    q.Enqueue(Clock.Now);
                    while (q.Count > 30) q.Dequeue();
                }
            }
            else
            {
                token = TokenUrlSafe(32);
                _devices[Sha(token)] = (userAgent.Length > 160 ? userAgent[..160] : userAgent,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                SaveDevicesLocked();
                RotateKeysLocked();   // QR key and PIN are single use
            }
        }
        if (token is not null) RaiseChanged();
        return token;
    }

    private static Dictionary<string, (string, string)> LoadDevices(string file)
    {
        var result = new Dictionary<string, (string, string)>();
        try
        {
            if (!File.Exists(file)) return result;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                string ua = p.Value.TryGetProperty("ua", out var u) ? u.GetString() ?? "" : "";
                string paired = p.Value.TryGetProperty("paired", out var t) ? t.GetString() ?? "" : "";
                result[p.Name] = (ua, paired);
            }
        }
        catch (Exception)
        {
            // unreadable file: start with no paired phones
        }
        return result;
    }

    private void SaveDevicesLocked()
    {
        var obj = _devices.ToDictionary(d => d.Key, d => new { ua = d.Value.Ua, paired = d.Value.Paired });
        File.WriteAllText(_devicesFile, JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string LoadOrCreateToken(string file)
    {
        if (!File.Exists(file)) File.WriteAllText(file, TokenUrlSafe(32));
        return File.ReadAllText(file).Trim();
    }

    // ================================================================== frames

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CameraFrame AddFrame(string device, byte[] jpeg, int hi, double lagMs)
    {
        var a = FrameAnalysis.Analyze(jpeg);   // outside the lock: decoding takes a few ms
        CameraFrame frame;
        TaskCompletionSource signal;
        lock (_gate)
        {
            if (device != _owner)
            {
                _frames.Clear();
                _owner = device;
            }
            _lagMs = lagMs;
            frame = new CameraFrame
            {
                Seq = ++_seq,
                Jpeg = jpeg,
                Width = a.Width,
                Height = a.Height,
                Arrived = Clock.Now,
                LagMs = lagMs,
                Sharpness = a.Sharpness,
                HiRequest = hi,
                Device = _devices.TryGetValue(device, out var d) ? d.Ua : "",
                Small = a.Small,
            };
            if (_frames.Count > 0)
            {
                CameraFrame reference = _frames[0];
                for (int i = _frames.Count - 1; i >= 0; i--)
                {
                    if (Clock.ToSeconds(frame.Arrived - _frames[i].Arrived) >= 0.18)
                    {
                        reference = _frames[i];
                        break;
                    }
                }
                frame.Step = FrameAnalysis.ChangeScore(reference.Small, frame.Small);
            }
            _frames.Add(frame);
            if (_frames.Count > MaxFrames) _frames.RemoveAt(0);
            _lastFrame = frame.Arrived;
            signal = _newFrame;
            _newFrame = NewSignal();
        }
        signal.TrySetResult();
        try
        {
            FrameArrived?.Invoke(frame);
        }
        catch (Exception e)
        {
            Log("FrameArrived handler failed: " + e.Message);
        }
        return frame;
    }

    /// <summary>Sharpest frame of the last 0.8 s (or since <paramref name="since"/>), or null if not live.</summary>
    public CameraFrame? Best(long? since = null)
    {
        lock (_gate)
        {
            if (!LiveLocked()) return null;
            long t = since ?? _frames[^1].Arrived - Clock.FromSeconds(RecentSeconds);
            return _frames.Where(f => f.Arrived >= t).MaxBy(f => f.Sharpness);
        }
    }

    /// <summary>Waits for a frame newer than <paramref name="afterSeq"/>; null on timeout.</summary>
    public async Task<CameraFrame?> NextFrameAsync(long afterSeq, TimeSpan timeout, CancellationToken ct = default)
    {
        long end = Clock.Now + Clock.FromSeconds(timeout.TotalSeconds);
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                if (_frames.Count > 0 && _frames[^1].Seq > afterSeq) return _frames[^1];
                signal = _newFrame.Task;
            }
            double left = Clock.ToSeconds(end - Clock.Now);
            if (left <= 0) return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            var delay = Task.Delay(TimeSpan.FromSeconds(left), cts.Token);
            if (await Task.WhenAny(signal, delay) != signal)
            {
                ct.ThrowIfCancellationRequested();
                return null;
            }
            cts.Cancel();
        }
    }

    /// <summary>
    /// Asks the phone for a fresh high-resolution frame (1600 px, usually within 0.3 s) and returns the
    /// sharper of two; falls back to the sharpest recent live frame. Null when no phone is live.
    /// </summary>
    public async Task<CameraFrame?> SnapshotAsync(CancellationToken ct = default)
    {
        int want;
        long seen;
        lock (_gate)
        {
            if (!LiveLocked()) return null;
            want = ++_hiId;
            seen = _frames[^1].Seq;
        }
        long end = Clock.Now + Clock.FromSeconds(1.5);
        var got = new List<CameraFrame>();
        while (got.Count < 2)
        {
            double left = Clock.ToSeconds(end - Clock.Now);
            if (left <= 0) break;
            var f = await NextFrameAsync(seen, TimeSpan.FromSeconds(left), ct);
            if (f is null) break;
            seen = f.Seq;
            if (f.HiRequest >= want)
            {
                got.Add(f);
                end = Math.Min(end, Clock.Now + Clock.FromSeconds(0.3));   // wait only 0.3 s for the second one
            }
        }
        return got.Count > 0 ? got.MaxBy(f => f.Sharpness) : Best();
    }

    /// <summary>
    /// Waits until the picture differs clearly from what the local API last handed out, then waits for
    /// it to settle (port of hub.py wait_change). Returns the frame and "changed", "brief_change",
    /// "no_change" or "offline".
    /// </summary>
    private async Task<(CameraFrame? Frame, string Why)> WaitChangeAsync(double timeout, double threshold, CancellationToken ct)
    {
        float[] baseline;
        long seen;
        lock (_gate)
        {
            if (!LiveLocked()) return (null, "offline");
            baseline = _baseline ?? _frames[^1].Small;
            seen = _frames[^1].Seq - 1;
        }
        long end = Clock.Now + Clock.FromSeconds(timeout);
        CameraFrame f;
        while (true)
        {
            double left = Clock.ToSeconds(end - Clock.Now);
            if (left <= 0) return (null, "no_change");
            var next = await NextFrameAsync(seen, TimeSpan.FromSeconds(Math.Min(left, StaleSeconds)), ct);
            if (next is null)
            {
                if (!IsLive) return (null, "offline");
                continue;
            }
            seen = next.Seq;
            if (FrameAnalysis.ChangeScore(baseline, next.Small) > threshold)
            {
                f = next;
                break;
            }
        }

        // changed: wait up to 2.5 s for the picture to settle
        CameraFrame peak = f;
        long? calmSince = null;
        long seenAt = f.Arrived;
        long settleEnd = Clock.Now + Clock.FromSeconds(2.5);
        while (Clock.Now < settleEnd && (calmSince is null || Clock.ToSeconds(seenAt - calmSince.Value) < 0.4))
        {
            var g = await NextFrameAsync(seen, TimeSpan.FromSeconds(0.8), ct);
            if (g is null) break;
            seen = g.Seq;
            seenAt = g.Arrived;
            if (FrameAnalysis.ChangeScore(baseline, g.Small) > FrameAnalysis.ChangeScore(baseline, peak.Small)) peak = g;
            if (g.Step < Math.Max(threshold / 2, 0.015)) calmSince ??= g.Arrived;
            else calmSince = null;
        }
        var final = await SnapshotAsync(ct);
        if (final is null || FrameAnalysis.ChangeScore(baseline, final.Small) <= threshold) return (peak, "brief_change");
        return (final, "changed");
    }

    private Dictionary<string, object> Deliver(CameraFrame f, string kind, int maxSide)
    {
        lock (_gate)
        {
            _baseline = f.Small;
            _lookCount++;
            _looks.Insert(0, (DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), kind));
            if (_looks.Count > 20) _looks.RemoveAt(_looks.Count - 1);
        }
        var (jpeg, w, h) = FrameAnalysis.Shrink(f.Jpeg, f.Width, f.Height, maxSide);
        return new Dictionary<string, object>
        {
            ["ok"] = true,
            ["result"] = kind,
            ["age_s"] = Math.Round(Clock.SecondsSince(f.Arrived), 2),
            ["width"] = w,
            ["height"] = h,
            ["seq"] = f.Seq,
            ["jpeg_b64"] = Convert.ToBase64String(jpeg),
        };
    }

    // ================================================================== WebRTC signalling

    private List<string> WaitingViewersLocked()
    {
        foreach (var stale in _viewers.Where(v => Clock.SecondsSince(v.Value.Seen) >= 25).Select(v => v.Key).ToList())
            _viewers.Remove(stale);
        return _viewers.Where(v => !v.Value.Offer.Task.IsCompleted).Select(v => v.Key).ToList();
    }

    /// <summary>Browsers hide LAN addresses as xxxx.local; the hub knows the real ones, so no mDNS is needed.</summary>
    internal static string RealIp(string sdp, IPAddress ip) =>
        Regex.Replace(sdp, "[0-9a-fA-F-]+\\.local", ip.ToString());

    // ================================================================== pages

    private static (string Html, string Version) LoadPage(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var s = asm.GetManifestResourceStream("DDU.UR10.Vision.Web." + name)
                      ?? throw new InvalidOperationException("missing resource " + name);
        using var reader = new StreamReader(s, Encoding.UTF8);
        string html = reader.ReadToEnd();
        string version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html)))[..12].ToLowerInvariant();
        return (html, version);
    }

    private static readonly (string, string)[] SecurityHeaders =
    {
        ("Cache-Control", "no-store"),
        ("X-Content-Type-Options", "nosniff"),
        ("X-Frame-Options", "DENY"),
        ("Referrer-Policy", "no-referrer"),
        ("Cross-Origin-Resource-Policy", "same-origin"),
        ("Content-Security-Policy", "default-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; frame-ancestors 'none'"),
    };

    private static HttpResponse Secure(HttpResponse r)
    {
        foreach (var (k, v) in SecurityHeaders) r.With(k, v);
        return r;
    }

    // ================================================================== connection loop

    private async Task ServeHttpAsync(HttpConnection connection, Func<HttpRequest, Task<HttpResponse>> handler,
        int maxBody, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpRequest? request;
            try
            {
                request = await connection.ReadAsync(maxBody, TimeSpan.FromSeconds(75), ct);
            }
            catch (HttpConnection.BadRequest bad)
            {
                try
                {
                    await connection.WriteAsync(Secure(HttpResponse.Empty(bad.Status)), false, false, ct);
                }
                catch (Exception)
                {
                    // the client is gone
                }
                return;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
            {
                return;
            }
            if (request is null) return;

            HttpResponse response;
            try
            {
                response = await handler(request);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                Log($"{request.Method} {request.Path} failed: {e.GetType().Name}: {e.Message}");
                response = HttpResponse.Empty(500);
            }

            try
            {
                await connection.WriteAsync(Secure(response), request.KeepAlive, request.Method == "HEAD", ct);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
            {
                return;
            }
            if (!request.KeepAlive) return;
        }
    }

    private static int QueryInt(HttpRequest r, string name, int fallback) =>
        r.Query.TryGetValue(name, out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private static double QueryDouble(HttpRequest r, string name, double fallback) =>
        r.Query.TryGetValue(name, out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
}
