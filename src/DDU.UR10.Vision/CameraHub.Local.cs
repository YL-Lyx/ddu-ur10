using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace DDU.UR10.Vision;

public sealed partial class CameraHub
{
    private TcpListener? _local;
    private CancellationTokenSource? _localStop;

    /// <summary>True while the local API is listening on 127.0.0.1.</summary>
    public bool LocalApiRunning => _local is not null;

    /// <summary>Starts the token-protected local API on 127.0.0.1 (same routes as phone_vision).</summary>
    public void StartLocalApi()
    {
        lock (_gate)
        {
            if (_local is not null || _disposed) return;
            var listener = new TcpListener(IPAddress.Loopback, _options.LocalApiPort);
            listener.Server.ExclusiveAddressUse = true;
            try
            {
                listener.Start(32);
            }
            catch (SocketException e)
            {
                LocalApiError = $"Port {_options.LocalApiPort} is in use ({e.SocketErrorCode}); is phone_vision running?";
                Log("Local API: " + LocalApiError);
                return;
            }
            LocalApiError = null;
            _local = listener;
            _localStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var ct = _localStop.Token;
            _ = Task.Run(() => AcceptLocalAsync(listener, ct));
        }
        Log($"Local API: http://127.0.0.1:{_options.LocalApiPort}/");
    }

    /// <summary>Stops the local API.</summary>
    public void StopLocalApi()
    {
        lock (_gate)
        {
            if (_local is null) return;
            try
            {
                _localStop?.Cancel();
                _local.Stop();
            }
            catch (Exception)
            {
                // already closed
            }
            _localStop?.Dispose();
            _local = null;
            _localStop = null;
        }
    }

    private async Task AcceptLocalAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (Exception)
            {
                continue;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    using (client)
                    {
                        client.NoDelay = true;
                        var stream = client.GetStream();
                        await ServeHttpAsync(new HttpConnection(stream, IPAddress.Loopback, IPAddress.Loopback),
                            LocalRouteAsync, 1024 * 1024, ct);
                    }
                }
                catch (Exception e)
                {
                    Log("Local connection failed: " + e.Message);
                }
            }, ct);
        }
    }

    // ================================================================== guard and routes

    private async Task<HttpResponse> LocalRouteAsync(HttpRequest r)
    {
        string port = _options.LocalApiPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string host = r.Header("Host");
        if (host != "127.0.0.1:" + port && host != "localhost:" + port) return HttpResponse.Empty(403);   // DNS rebinding
        string site = r.Headers.TryGetValue("Sec-Fetch-Site", out var s) ? s : "none";
        if (site != "none" && site != "same-origin") return HttpResponse.Empty(403);                    // other web pages
        if (r.Path.StartsWith("/api/", StringComparison.Ordinal) && !SameText(r.Header("X-Local-Token"), _localToken))
            return HttpResponse.Empty(401);

        return (r.Method, r.Path) switch
        {
            ("GET" or "HEAD", "/") => Panel(),
            ("GET" or "HEAD", "/api/status") => HttpResponse.Json(Status()),
            ("GET" or "HEAD", "/api/pairing") => HttpResponse.Json(PairingJson()),
            ("GET" or "HEAD", "/api/preview.jpg") => await PreviewAsync(r),
            ("GET" or "HEAD", "/api/look") => await LookAsync(r),
            ("GET" or "HEAD", "/api/wait") => await WaitAsync(r),
            ("GET" or "HEAD", "/api/rtc/offer") => await RtcOfferAsync(r),
            ("POST", "/api/rtc/answer") => RtcAnswer(r),
            ("POST", "/api/unpair") => UnpairRoute(),
            ("POST", "/api/shutdown") => Shutdown(),
            (_, "/" or "/api/status" or "/api/pairing" or "/api/preview.jpg" or "/api/look" or "/api/wait"
                or "/api/rtc/offer" or "/api/rtc/answer" or "/api/unpair" or "/api/shutdown") => HttpResponse.Empty(405),
            _ => HttpResponse.Empty(404),
        };
    }

    private HttpResponse Panel()
    {
        var page = PanelPage.Value;
        return HttpResponse.Text(page.Html.Replace("{{V}}", page.Version).Replace("{{TOKEN}}", _localToken),
            "text/html; charset=utf-8");
    }

    /// <summary>Same fields as phone_vision /api/status.</summary>
    public Dictionary<string, object?> Status()
    {
        lock (_gate)
        {
            bool live = LiveLocked();
            CameraFrame? last = _frames.Count > 0 ? _frames[^1] : null;
            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["live"] = live,
                ["fps"] = live ? FpsLocked() : 0,
                ["lag_ms"] = (long)Math.Round(_lagMs),
                ["last_frame_age_s"] = last is null ? null : Math.Round(Clock.SecondsSince(last.Arrived), 1),
                ["size"] = last is null ? null : new[] { last.Width, last.Height },
                ["device"] = live && _owner is not null && _devices.TryGetValue(_owner, out var d) ? d.Ua : null,
                ["paired_phones"] = _devices.Count,
                ["phone_urls"] = _listeners.Values.Select(l => new { url = BaseUrl(l), iface = l.Address.Adapter }).ToList(),
                ["look_count"] = _lookCount,
                ["looks"] = _looks.Select(l => new { time = l.Time, kind = l.Kind }).ToList(),
                ["v"] = PanelPage.Value.Version,
            };
        }
    }

    private object PairingJson()
    {
        lock (_gate)
        {
            var items = _listeners.Values.Select(l =>
            {
                string url = BaseUrl(l);
                return new { url, iface = l.Address.Adapter, qr = QrCode.Encode(url + "#k=" + _qrKey).ToSvg(2) };
            }).ToList();
            return new { pin = _pin, items };
        }
    }

    private async Task<HttpResponse> PreviewAsync(HttpRequest r)
    {
        RequestFast(3);
        long after = QueryInt(r, "after", 0);
        var f = await NextFrameAsync(after, TimeSpan.FromSeconds(2));
        if (f is null || !IsLive) return new HttpResponse { Status = 204 };
        double lag;
        lock (_gate) lag = _lagMs;
        return new HttpResponse { ContentType = "image/jpeg", Body = f.Jpeg }
            .With("X-Seq", f.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .With("X-Lag", Math.Round(lag + Clock.SecondsSince(f.Arrived) * 1000).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static int MaxSide(HttpRequest r) => Math.Min(Math.Max(QueryInt(r, "max", 1024), 256), 1568);

    private static readonly object Offline = new Dictionary<string, object> { ["ok"] = false, ["result"] = "offline" };

    private async Task<HttpResponse> LookAsync(HttpRequest r)
    {
        var f = await SnapshotAsync();
        return HttpResponse.Json(f is null ? Offline : Deliver(f, "look", MaxSide(r)));
    }

    private async Task<HttpResponse> WaitAsync(HttpRequest r)
    {
        double timeout = Math.Min(Math.Max(QueryDouble(r, "timeout", 40), 1), 300);
        double threshold = Sensitivity.TryGetValue(r.Query.GetValueOrDefault("sensitivity", "medium"), out double t)
            ? t : Sensitivity["medium"];
        var (f, why) = await WaitChangeAsync(timeout, threshold, _stop.Token);
        return HttpResponse.Json(f is null
            ? new Dictionary<string, object> { ["ok"] = false, ["result"] = why }
            : Deliver(f, why, MaxSide(r)));
    }

    private async Task<HttpResponse> RtcOfferAsync(HttpRequest r)
    {
        if (!r.Query.TryGetValue("viewer", out var id) || id.Length == 0) return HttpResponse.Empty(400);
        Viewer viewer;
        lock (_gate)
        {
            if (!_viewers.TryGetValue(id, out viewer!)) _viewers[id] = viewer = new Viewer();
            viewer.Seen = Clock.Now;
        }
        var done = await Task.WhenAny(viewer.Offer.Task, Task.Delay(TimeSpan.FromSeconds(8), _stop.Token));
        if (done != viewer.Offer.Task) return new HttpResponse { Status = 204 };
        return HttpResponse.Json(new { sdp = viewer.Offer.Task.Result });
    }

    private HttpResponse RtcAnswer(HttpRequest r)
    {
        if (r.Json() is not { ValueKind: JsonValueKind.Object } j ||
            !j.TryGetProperty("viewer", out var idElement) || !j.TryGetProperty("sdp", out var sdpElement))
            return HttpResponse.Empty(400);
        Viewer? viewer;
        lock (_gate)
        {
            if (!_viewers.TryGetValue(idElement.GetString() ?? "", out viewer) || viewer.Answer.Task.IsCompleted)
                return HttpResponse.Empty(404);
        }
        viewer.Answer.TrySetResult(sdpElement.GetString() ?? "");
        return HttpResponse.Json(new { ok = true });
    }

    private HttpResponse UnpairRoute()
    {
        Unpair();
        return HttpResponse.Json(new { ok = true });
    }

    private HttpResponse Shutdown()
    {
        _ = Task.Run(() =>
        {
            try
            {
                ShutdownRequested?.Invoke();
            }
            catch (Exception e)
            {
                Log("Shutdown handler failed: " + e.Message);
            }
        });
        return HttpResponse.Json(new { ok = true });
    }
}
