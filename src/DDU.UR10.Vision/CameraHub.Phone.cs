using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace DDU.UR10.Vision;

public sealed partial class CameraHub
{
    private sealed class PhoneListener
    {
        public required PhoneAddress Address { get; init; }
        public required TcpListener Listener { get; init; }
        public required CancellationTokenSource Stop { get; init; }
    }

    private readonly Dictionary<IPAddress, PhoneListener> _listeners = new();
    private int _phonePort;
    private SslStreamCertificateContext? _tls;

    // ================================================================== listening

    private async Task WatchNetworkAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SyncListeners();
            }
            catch (Exception e)
            {
                Log("Network check failed: " + e.Message);
            }
            try
            {
                await _networkChanged.WaitAsync(TimeSpan.FromSeconds(4), ct);
                await Task.Delay(500, ct);   // addresses settle after a change
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Follows network changes: new Wi-Fi, hotspot or tethering addresses are bound, gone ones closed.</summary>
    private void SyncListeners()
    {
        var found = PhoneNetworks.Find();
        if (_options.OnlyAddresses is { } only) found = found.Where(a => only.Contains(a.Address)).ToList();
        var want = found.GroupBy(a => a.Address).Select(g => g.First()).ToDictionary(a => a.Address);
        bool changed = false;

        lock (_gate)
        {
            foreach (var gone in _listeners.Keys.Where(k => !want.ContainsKey(k)).ToList())
            {
                StopListenerLocked(gone);
                Log($"Stopped listening on {gone}");
                changed = true;
            }
        }

        var added = want.Values.Where(a => !_listeners.ContainsKey(a.Address)).ToList();
        if (added.Count == 0)
        {
            if (changed) RaiseChanged();
            return;
        }

        _tls = _certificates.ContextFor(want.Keys.ToList());
        foreach (var address in added)
        {
            var listener = BindPhoneListener(address.Address);
            if (listener is null) continue;
            var entry = new PhoneListener
            {
                Address = address,
                Listener = listener,
                Stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token),
            };
            lock (_gate) _listeners[address.Address] = entry;
            _ = Task.Run(() => AcceptPhonesAsync(entry));
            Log($"Phone page: https://{address.Address}:{_phonePort}/  (adapter {address.Adapter}, {address.Kind})");
            changed = true;
        }
        if (changed) RaiseChanged();
    }

    private TcpListener? BindPhoneListener(IPAddress ip)
    {
        int first = _phonePort != 0 ? _phonePort : _options.PhonePort;
        int last = _phonePort != 0 ? _phonePort : _options.LastPhonePort;
        for (int port = first; port <= last; port++)
        {
            var listener = new TcpListener(ip, port);
            listener.Server.ExclusiveAddressUse = true;
            try
            {
                listener.Start(64);
                lock (_gate) _phonePort = port;
                return listener;
            }
            catch (SocketException e)
            {
                Log($"Cannot listen on {ip}:{port} ({e.SocketErrorCode})");
            }
        }
        return null;
    }

    private void StopListenerLocked(IPAddress ip)
    {
        if (!_listeners.Remove(ip, out var l)) return;
        try
        {
            l.Stop.Cancel();
            l.Listener.Stop();
        }
        catch (Exception)
        {
            // already closed
        }
        l.Stop.Dispose();
    }

    private void StopAllPhoneListeners()
    {
        lock (_gate)
        {
            foreach (var ip in _listeners.Keys.ToList()) StopListenerLocked(ip);
        }
    }

    private async Task AcceptPhonesAsync(PhoneListener entry)
    {
        var ct = entry.Stop.Token;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await entry.Listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }
            catch (Exception e)
            {
                Log("Accept failed: " + e.Message);
                continue;
            }
            _ = Task.Run(() => ServePhoneAsync(client, ct));
        }
    }

    private async Task ServePhoneAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                var remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                var local = ((IPEndPoint)client.Client.LocalEndPoint!).Address;
                lock (_gate) _lastTcp = Clock.Now;

                using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                try
                {
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    handshake.CancelAfter(TimeSpan.FromSeconds(10));
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = _tls,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        ClientCertificateRequired = false,
                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                    }, handshake.Token);
                }
                catch (Exception e) when (e is AuthenticationException or IOException or OperationCanceledException or SocketException)
                {
                    lock (_gate) _lastTlsFail = Clock.Now;
                    return;
                }
                lock (_gate) _lastTlsOk = Clock.Now;
                await ServeHttpAsync(new HttpConnection(ssl, remote, local), PhoneRouteAsync, MaxFrameBytes, ct);
            }
        }
        catch (Exception e)
        {
            Log("Phone connection failed: " + e.Message);   // never let a background exception reach Rhino
        }
    }

    // ================================================================== phone routes

    private Task<HttpResponse> PhoneRouteAsync(HttpRequest r) => (r.Method, r.Path) switch
    {
        ("GET" or "HEAD", "/") => Task.FromResult(PhoneIndex()),
        ("GET" or "HEAD", "/me") => Task.FromResult(PhoneMe(r)),
        ("POST", "/pair") => Task.FromResult(PhonePair(r)),
        ("POST", "/frame") => Task.FromResult(PhoneFrame(r)),
        ("POST", "/rtc") => PhoneRtcAsync(r),
        ("GET" or "HEAD", "/ca.crt") => Task.FromResult(PhoneCa()),
        (_, "/" or "/me" or "/pair" or "/frame" or "/rtc" or "/ca.crt") => Task.FromResult(HttpResponse.Empty(405)),
        _ => Task.FromResult(HttpResponse.Empty(404)),
    };

    private HttpResponse PhoneIndex()
    {
        lock (_gate) _lastPage = Clock.Now;
        var page = PhonePage.Value;
        return HttpResponse.Text(page.Html.Replace("{{V}}", page.Version), "text/html; charset=utf-8");
    }

    private HttpResponse PhoneMe(HttpRequest r) => HttpResponse.Json(new { paired = DeviceOf(r) is not null });

    private HttpResponse PhonePair(HttpRequest r)
    {
        string ip = r.RemoteAddress.ToString();
        if (TooManyFails(ip))
            return HttpResponse.Json(new { error = "Too many attempts. Try again in a minute." }, 429);
        var json = r.Json();
        if (json is not { ValueKind: JsonValueKind.Object } obj) return HttpResponse.Empty(400);
        string key = obj.TryGetProperty("key", out var k) ? (k.ValueKind == JsonValueKind.String ? k.GetString()! : k.ToString()) : "";
        string? token = Pair(ip, key, r.Header("User-Agent") is { Length: > 0 } ua ? ua : "?");
        if (token is null)
            return HttpResponse.Json(new { error = "Wrong or used code. Use the new code shown on the computer." }, 403);
        Log($"Phone paired: {ip}");
        return HttpResponse.Json(new { paired = true }).With("Set-Cookie",
            $"{CookieName}={token}; Max-Age={CookieAgeSeconds.ToString(CultureInfo.InvariantCulture)}; Path=/; Secure; HttpOnly; SameSite=Strict");
    }

    private HttpResponse PhoneFrame(HttpRequest r)
    {
        string? device = DeviceOf(r);
        if (device is null) return HttpResponse.Json(new { error = "Not paired" }, 401);
        if (r.ContentType != "image/jpeg") return HttpResponse.Empty(415);
        lock (_gate)
        {
            if (LiveLocked() && _owner != device)
                return HttpResponse.Json(new { error = "Another phone is sending pictures" }, 409);
        }

        string xFrame = r.Header("X-Frame");
        int dash = xFrame.IndexOf('-');
        string pageId = dash < 0 ? xFrame : xFrame[..dash];
        string n = dash < 0 ? "" : xFrame[(dash + 1)..];
        bool late = false;
        if (n.Length > 0 && n.All(char.IsAsciiDigit) && long.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
        {
            lock (_gate)
            {
                late = pageId == _pageId && number <= _pageN;
                if (!late)
                {
                    _pageId = pageId;
                    _pageN = number;
                }
            }
        }
        if (!late)
        {
            string hi = r.Header("X-Hi"), lag = r.Header("X-Lag");
            int hiValue = hi.Length > 0 && hi.All(char.IsAsciiDigit) && int.TryParse(hi, NumberStyles.None, CultureInfo.InvariantCulture, out int h) ? h : 0;
            double lagValue = lag.Length > 0 && lag.All(char.IsAsciiDigit) && double.TryParse(lag, NumberStyles.None, CultureInfo.InvariantCulture, out double l) ? l : 0;
            try
            {
                AddFrame(device, r.Body, hiValue, lagValue);
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
            {
                return HttpResponse.Empty(400);
            }
        }

        lock (_gate)
        {
            return HttpResponse.Json(new
            {
                looks = _lookCount,
                hi = _hiId,
                rtc = WaitingViewersLocked(),
                v = PhonePage.Value.Version,
                fast = Clock.Now < _fastUntil,
            });
        }
    }

    private async Task<HttpResponse> PhoneRtcAsync(HttpRequest r)
    {
        if (DeviceOf(r) is null) return HttpResponse.Empty(401);
        if (r.Json() is not { ValueKind: JsonValueKind.Object } j ||
            !j.TryGetProperty("viewer", out var idElement) || !j.TryGetProperty("sdp", out var sdpElement))
            return HttpResponse.Empty(400);
        string id = idElement.GetString() ?? "";
        Viewer? viewer;
        lock (_gate)
        {
            if (!_viewers.TryGetValue(id, out viewer) || viewer.Offer.Task.IsCompleted) return HttpResponse.Empty(404);
        }
        viewer.Offer.TrySetResult(RealIp(sdpElement.GetString() ?? "", r.RemoteAddress));
        var done = await Task.WhenAny(viewer.Answer.Task, Task.Delay(TimeSpan.FromSeconds(10), _stop.Token));
        if (done != viewer.Answer.Task) return HttpResponse.Empty(504);
        return HttpResponse.Json(new { sdp = RealIp(viewer.Answer.Task.Result, r.LocalAddress) });
    }

    private HttpResponse PhoneCa() => new HttpResponse
    {
        ContentType = "application/x-x509-ca-cert",
        Body = _certificates.CaPem,
    }.With("Content-Disposition", "attachment; filename=\"ddu-ur10-camera-ca.crt\"");
}
