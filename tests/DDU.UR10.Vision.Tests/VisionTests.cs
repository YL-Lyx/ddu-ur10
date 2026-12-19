using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DDU.UR10.TestKit;
using DDU.UR10.Vision.Imaging;

namespace DDU.UR10.Vision.Tests;

public static class QrCodeTests
{
    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    // Reference hashes from Python's qrcode library (conformance/qr_check.py compares many more cases).
    [Test]
    public static void PairingUrlMatchesPythonQrcode()
    {
        var qr = QrCode.Encode("https://172.16.16.41:8443/#k=Qx3_9aZk2LmN0pRsTuVwXy", QrCode.Ecc.M, 3);
        Assert.Equal(4, qr.Version, "version");
        Assert.Equal("33810d6cd42e93fccb1556264a43ada6d6a482f31ca5522cd6fd9fa5cd913c42", Hash(qr.ToBitString()), "matrix");
    }

    [Test]
    public static void Version9MatchesPythonQrcode()
    {
        var qr = QrCode.Encode("https://10.0.0.5:8443/" + new string('q', 150), QrCode.Ecc.M, 5);
        Assert.Equal(9, qr.Version, "version");
        Assert.Equal("64fe223ccca697901d86d1663cc1dc354f97f0d0c877e1879cc683fbe230bd0d", Hash(qr.ToBitString()), "matrix");
    }

    [Test]
    public static void TooLongTextIsRefused() =>
        Assert.Throws<ArgumentException>(() => QrCode.Encode(new string('x', 400)), "400 bytes");

    [Test]
    public static void SvgHasOnePathPerCode()
    {
        string svg = QrCode.Encode("hello").ToSvg();
        Assert.True(svg.StartsWith("<svg", StringComparison.Ordinal) && svg.Contains("<path"), "svg");
    }
}

public static class FrameAnalysisTests
{
    static byte[] Jpeg(int w, int h, bool blur)
    {
        var image = Checks(w, h);
        return ImageCodec.EncodeJpeg(blur ? image.Resize(w / 8, h / 8).Resize(w, h) : image, 90);
    }

    /// <summary>Black and white squares of 16 pixels.</summary>
    static RgbImage Checks(int w, int h)
    {
        var rgb = new byte[w * h * 3];
        for (int i = 0; i < rgb.Length; i++) rgb[i] = (i / 3 % w / 16 + i / 3 / w / 16) % 2 == 0 ? (byte)0 : (byte)255;
        return new RgbImage(w, h, rgb);
    }

    [Test]
    public static void PicturesKeepTheirColours()
    {
        // Four areas in colours that a swapped channel, a flipped picture or a colour conversion would change.
        (byte, byte, byte)[] colours = [(200, 40, 30), (30, 160, 60), (40, 60, 190), (128, 128, 128)];
        const int w = 64, h = 48;
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                (rgb[(y * w + x) * 3], rgb[(y * w + x) * 3 + 1], rgb[(y * w + x) * 3 + 2]) = colours[(y < h / 2 ? 0 : 2) + (x < w / 2 ? 0 : 1)];
        var image = new RgbImage(w, h, rgb);

        var png = ImageCodec.Decode(ImageCodec.EncodePng(image));
        Assert.Equal((w, h), (png.Width, png.Height), "PNG size");
        Assert.True(png.Rgb.AsSpan().SequenceEqual(rgb), "a PNG comes back unchanged");

        var jpeg = ImageCodec.Decode(ImageCodec.EncodeJpeg(image, 95));
        foreach (var (x, y) in new[] { (16, 12), (48, 12), (16, 36), (48, 36) })
            for (int c = 0; c < 3; c++)
                Assert.True(Math.Abs(jpeg.Rgb[(y * w + x) * 3 + c] - rgb[(y * w + x) * 3 + c]) <= 4,
                    $"JPEG at {x}, {y}, channel {c}: {jpeg.Rgb[(y * w + x) * 3 + c]} instead of {rgb[(y * w + x) * 3 + c]}");
    }

    [Test]
    public static void QualityMakesSmallerFiles()
    {
        var image = Checks(640, 480);
        int low = ImageCodec.EncodeJpeg(image, 30).Length, high = ImageCodec.EncodeJpeg(image, 95).Length;
        Assert.True(low < high, $"quality 30: {low} bytes, quality 95: {high} bytes");
    }

    [Test]
    public static void ShrinksToTheLongSide()
    {
        var (jpeg, w, h) = FrameAnalysis.Shrink(Jpeg(1280, 720, false), 1280, 720, 640);
        Assert.Equal((640, 360), (w, h), "size");
        Assert.Equal((640, 360), FrameAnalysis.ReadJpegSize(jpeg), "size in the file");
        var image = ImageCodec.Decode(jpeg);
        Assert.True(image.Rgb[(4 * 640 + 4) * 3] < 40 && image.Rgb[(4 * 640 + 12) * 3] > 215, "the squares are in the same place");
    }

    [Test]
    public static void ReadsJpegSizeFromHeader()
    {
        Assert.Equal((320, 200), FrameAnalysis.ReadJpegSize(Jpeg(320, 200, false)), "size");
        Assert.Equal(null, FrameAnalysis.ReadJpegSize(Encoding.ASCII.GetBytes("not a jpeg")), "garbage");
    }

    [Test]
    public static void SharpPictureScoresHigherThanBlurred()
    {
        var sharp = FrameAnalysis.Analyze(Jpeg(960, 540, false));
        var blurred = FrameAnalysis.Analyze(Jpeg(960, 540, true));
        Assert.Equal(960, sharp.Width, "width");
        Assert.True(sharp.Sharpness > 3 * blurred.Sharpness, $"sharp {sharp.Sharpness:F0} vs blurred {blurred.Sharpness:F0}");
    }

    [Test]
    public static void ChangeScoreIsZeroForTheSamePicture()
    {
        var a = FrameAnalysis.Analyze(Jpeg(640, 480, false));
        var b = FrameAnalysis.Analyze(Jpeg(640, 480, true));
        Assert.Equal(0.0, FrameAnalysis.ChangeScore(a.Small, a.Small), "same");
        Assert.True(FrameAnalysis.ChangeScore(a.Small, b.Small) > 0.05, "different");
    }

    [Test]
    public static void RejectsNonJpeg()
    {
        Assert.Throws<InvalidDataException>(() => FrameAnalysis.Analyze(Encoding.ASCII.GetBytes("GIF89a....")), "gif");
        Assert.Throws<InvalidDataException>(() => FrameAnalysis.Analyze(ImageCodec.EncodePng(Checks(64, 64))), "png");
    }
}

public static class NetworkTests
{
    [Test]
    public static void PrivateRanges()
    {
        foreach (string a in new[] { "10.1.2.3", "172.16.16.41", "172.31.0.1", "192.168.137.1", "172.20.10.2" })
            Assert.True(PhoneNetworks.IsPrivate(IPAddress.Parse(a)), a);
        foreach (string a in new[] { "8.8.8.8", "172.32.0.1", "169.254.1.1", "127.0.0.1" })
            Assert.False(PhoneNetworks.IsPrivate(IPAddress.Parse(a)), a);
    }

    [Test]
    public static void MacAdapters()
    {
        Assert.Equal("Wi-Fi", PhoneNetworks.KindOnMac("en0", ("IEEE80211", "Wi-Fi")));
        Assert.Equal("USB tethering", PhoneNetworks.KindOnMac("en7", ("Ethernet", "iPhone USB")));
        Assert.Equal("Bluetooth", PhoneNetworks.KindOnMac("en8", ("Ethernet", "Bluetooth PAN")));
        Assert.Equal("Internet Sharing", PhoneNetworks.KindOnMac("bridge100", default));
        Assert.Equal(null, PhoneNetworks.KindOnMac("bridge0", ("Bridge", "Thunderbolt Bridge")), "Thunderbolt");
        Assert.Equal(null, PhoneNetworks.KindOnMac("en1", ("Ethernet", "USB 10/100/1000 LAN")), "wired: the robot's network");
        Assert.Equal(null, PhoneNetworks.KindOnMac("utun3", default), "VPN");
        foreach (var a in PhoneNetworks.Find()) Console.WriteLine($"    phones can use {a.Adapter} ({a.Kind})");
        if (!OperatingSystem.IsMacOS()) return;
        var adapters = MacNetworks.Adapters();
        foreach (var (name, a) in adapters) Console.WriteLine($"    {name}: {a.Type}, \"{a.Title}\"");
        Assert.True(adapters.ContainsKey("en0"), "the Mac lists its adapters");
        Assert.True(adapters.Values.All(a => a.Type.Length > 0 && a.Title.Length > 0), "each with type and title");
    }

    [Test]
    public static void MdnsNamesBecomeRealAddresses()
    {
        string sdp = "a=candidate:1 1 udp 2122260223 4f1c2a3b-9d8e-4f00-a1b2-c3d4e5f60708.local 54321 typ host";
        string fixedSdp = CameraHub.RealIp(sdp, IPAddress.Parse("172.16.16.50"));
        Assert.True(fixedSdp.Contains("172.16.16.50 54321") && !fixedSdp.Contains(".local"), fixedSdp);
    }
}

public static class HttpTests
{
    static HttpConnection Connection(string raw) =>
        new(new MemoryStream(Encoding.ASCII.GetBytes(raw)), IPAddress.Loopback, IPAddress.Loopback);

    [Test]
    public static async Task ParsesRequestWithBodyAndCookie()
    {
        var c = Connection("POST /frame?after=3&x=a%20b HTTP/1.1\r\nHost: h\r\nCookie: a=1; pv_device=tok\r\nContent-Type: image/jpeg\r\nContent-Length: 3\r\n\r\nxyz");
        var r = await c.ReadAsync(100, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(r is not null, "request");
        Assert.Equal("POST", r!.Method, "method");
        Assert.Equal("/frame", r.Path, "path");
        Assert.Equal("a b", r.Query["x"], "query");
        Assert.Equal("tok", r.Cookie("pv_device"), "cookie");
        Assert.Equal("image/jpeg", r.ContentType, "type");
        Assert.Equal("xyz", Encoding.ASCII.GetString(r.Body), "body");
        Assert.True(r.KeepAlive, "keep-alive");
    }

    [Test]
    public static async Task RefusesLargeAndChunkedBodies()
    {
        int status = 0;
        try { await Connection("POST / HTTP/1.1\r\nContent-Length: 999\r\n\r\n").ReadAsync(100, TimeSpan.FromSeconds(5), CancellationToken.None); }
        catch (HttpConnection.BadRequest e) { status = e.Status; }
        Assert.Equal(413, status, "too large");
        status = 0;
        try { await Connection("POST / HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n").ReadAsync(100, TimeSpan.FromSeconds(5), CancellationToken.None); }
        catch (HttpConnection.BadRequest e) { status = e.Status; }
        Assert.Equal(411, status, "chunked");
    }

    [Test]
    public static async Task ClosedConnectionGivesNull()
    {
        var r = await Connection("").ReadAsync(100, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(r is null, "null");
    }
}

public static class CertificateTests
{
    static string TempDir() => Directory.CreateTempSubdirectory("ddu-cert-test-").FullName;

    [Test]
    public static void ServerCertificateChainsToTheLocalCa()
    {
        string dir = TempDir();
        try
        {
            var certs = new Certificates(dir);
            var context = certs.ContextFor(new[] { IPAddress.Parse("192.168.1.50") });
            Assert.True(context.TargetCertificate.HasPrivateKey, "server key");
            using var ca = X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(dir, "ca.crt")));
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            bool ok = chain.Build(context.TargetCertificate);
            Assert.True(ok, "chain: " + string.Join(", ", chain.ChainStatus.Select(s => s.StatusInformation.Trim())));
            var nc = ca.Extensions["2.5.29.30"];
            Assert.True(nc is { Critical: true }, "name constraints critical");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>A phone's connection: TLS with the certificate the phone page uses, and data both ways.</summary>
    [Test]
    public static async Task PhonePageCertificateServesTls()
    {
        string dir = TempDir();
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        try
        {
            var context = new Certificates(dir).ContextFor(new[] { IPAddress.Parse("192.168.1.50") });
            listener.Start();
            using var client = new System.Net.Sockets.TcpClient();
            var accepting = listener.AcceptTcpClientAsync();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var server = await accepting;
            X509Certificate? seen = null;
            using var ssl = new System.Net.Security.SslStream(client.GetStream(), false, (_, c, _, _) => { seen = c; return true; });
            using var serverSsl = new System.Net.Security.SslStream(server.GetStream(), false);
            var both = Task.WhenAll(
                serverSsl.AuthenticateAsServerAsync(new System.Net.Security.SslServerAuthenticationOptions { ServerCertificateContext = context }),
                ssl.AuthenticateAsClientAsync("192.168.1.50"));
            Assert.True(await Task.WhenAny(both, Task.Delay(10_000)) == both, "handshake within 10 s");
            await both;
            Assert.Equal("CN=DDU UR10 Camera", seen?.Subject);
            await ssl.WriteAsync("ping"u8.ToArray());
            var got = new byte[4];
            await serverSsl.ReadExactlyAsync(got);
            await serverSsl.WriteAsync(got);
            await ssl.ReadExactlyAsync(got);
            Assert.Equal("ping", Encoding.ASCII.GetString(got), "data both ways");
            Console.WriteLine($"    {ssl.SslProtocol}, {ssl.NegotiatedCipherSuite}");
        }
        finally
        {
            listener.Stop();
            Directory.Delete(dir, true);
        }
    }

    static int StoredCameraCas()
    {
        int n = 0;
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var store = new X509Store(StoreName.CertificateAuthority, location);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            n += store.Certificates.Count(c => c.Subject.StartsWith("CN=" + Certificates.CaNamePrefix, StringComparison.Ordinal));
        }
        return n;
    }

    /// <summary>Regression: the TLS context must never add the local CA to a Windows certificate store.</summary>
    [Test]
    public static void ContextLeavesTheWindowsCertificateStoresAlone()
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("    (Windows only)"); return; }
        int before = StoredCameraCas();
        string dir = TempDir();
        try
        {
            var certs = new Certificates(dir);
            certs.ContextFor(new[] { IPAddress.Parse("192.168.1.50") });
            certs.ContextFor(new[] { IPAddress.Parse("172.16.0.5"), IPAddress.Parse("10.0.0.7") });
        }
        finally { Directory.Delete(dir, true); }
        Assert.Equal(before, StoredCameraCas(), "camera CAs in the Windows CA stores");
    }

    [Test]
    public static void NewAddressReissuesAndKeepsTheOldOne()
    {
        string dir = TempDir();
        try
        {
            var certs = new Certificates(dir);
            certs.ContextFor(new[] { IPAddress.Parse("192.168.1.50") });
            string first = File.ReadAllText(Path.Combine(dir, "server.crt"));
            certs.ContextFor(new[] { IPAddress.Parse("192.168.1.50") });
            Assert.Equal(first, File.ReadAllText(Path.Combine(dir, "server.crt")), "same address keeps the certificate");
            var context = certs.ContextFor(new[] { IPAddress.Parse("10.0.0.7") });
            string san = context.TargetCertificate.Extensions["2.5.29.17"]!.Format(false);
            Assert.True(san.Contains("10.0.0.7") && san.Contains("192.168.1.50"), san);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public static class FirewallTests
{
    [Test]
    public static void PortLists()
    {
        Assert.True(FirewallCheck.PortMatches("*", 8443), "*");
        Assert.True(FirewallCheck.PortMatches(null, 8443), "null");
        Assert.True(FirewallCheck.PortMatches("80, 8443-8450", 8445), "range");
        Assert.False(FirewallCheck.PortMatches("80,443", 8443), "other ports");
    }

    [Test]
    public static void AllowCommandIsPrivateOnly()
    {
        string cmd = FirewallCheck.AllowCommand(@"C:\Program Files\Rhino 8\System\Rhino.exe", 8443, 8450);
        Assert.True(cmd.Contains("dir=in action=allow") && cmd.Contains("localport=8443-8450") && cmd.Contains("remoteip=10.0.0.0/8,172.16.0.0/12,192.168.0.0/16"), cmd);
        Assert.True(cmd.Contains("program=\"C:\\Program Files\\Rhino 8\\System\\Rhino.exe\""), "quoted program path");
    }
}

public static class CameraImageTests
{
    static CameraFrame FrameAt(long captured) => new()
    {
        Seq = 1, Jpeg = [0xFF, 0xD8], Width = 960, Height = 540, Arrived = captured, LagMs = 0,
        Sharpness = 100, HiRequest = 0, Device = "test",
    };

    // 125 Hz samples from t0 for the given seconds; joint 0 moves at `speed` rad/s after `moveAfter` seconds.
    static DDU.UR10.Core.State.JointHistory History(long t0, double seconds, double moveAfter, double speed)
    {
        var h = new DDU.UR10.Core.State.JointHistory();
        int n = (int)(seconds * 125);
        double q0 = 0;
        for (int i = 0; i <= n; i++)
        {
            double t = i / 125.0;
            double v = t >= moveAfter ? speed : 0;
            if (i > 0 && t >= moveAfter) q0 += speed / 125.0;
            h.Add(new DDU.UR10.Core.State.JointSample(t0 + DDU.UR10.Core.Time.MonoClock.FromSeconds(t),
                [q0, -1.57, 1.57, -1.57, -1.57, 0], [v, 0, 0, 0, 0, 0]));
        }
        return h;
    }

    [Test]
    public static void StillArmGivesJointsPoseAndStill()
    {
        long t0 = DDU.UR10.Core.Time.MonoClock.Now;
        var h = History(t0, 2.0, moveAfter: 99, speed: 0);
        var handEye = DDU.UR10.Core.Kinematics.Pose.Translation(0, 0, 0.1);
        var p = CameraImage.Locate(FrameAt(t0 + DDU.UR10.Core.Time.MonoClock.FromSeconds(1.0)), h, handEye);
        Assert.True(p.Joints is not null, "joints");
        Assert.Equal(true, p.Still, "still");
        Assert.False(p.CalibratedFlange, "nominal kinematics without a calibrated flange pose");
        var flange = DDU.UR10.Core.Kinematics.UR10Kinematics.Forward(p.Joints!);
        var cam = p.Camera!.Value;
        var expected = flange * handEye;
        Assert.Near(expected.X, cam.X, 1e-9, "camera x");
        Assert.Near(expected.Z, cam.Z, 1e-9, "camera z");
    }

    [Test]
    public static void MovingArmIsNotStill()
    {
        long t0 = DDU.UR10.Core.Time.MonoClock.Now;
        var h = History(t0, 2.0, moveAfter: 0.8, speed: 0.05);
        var p = CameraImage.Locate(FrameAt(t0 + DDU.UR10.Core.Time.MonoClock.FromSeconds(1.0)), h, null);
        Assert.Equal(false, p.Still, "moving 0.2 s before capture");
        Assert.True(p.Camera is null, "no hand-eye, no camera pose");
        // The arm stops moving only after the capture: the window lies in the past, so it is still at 0.7 s.
        var early = CameraImage.Locate(FrameAt(t0 + DDU.UR10.Core.Time.MonoClock.FromSeconds(0.75)), h, null);
        Assert.Equal(true, early.Still, "still before the move");
    }

    [Test]
    public static void HistoryNotCoveringTheFrameGivesUnknown()
    {
        long t0 = DDU.UR10.Core.Time.MonoClock.Now;
        var h = History(t0, 1.0, moveAfter: 99, speed: 0);
        var p = CameraImage.Locate(FrameAt(t0 + DDU.UR10.Core.Time.MonoClock.FromSeconds(1.5)), h, null);
        Assert.True(p.Joints is null, "no joints after the history ends");
        Assert.Equal(null, p.Still, "still unknown");
        var none = CameraImage.Locate(FrameAt(t0), null, null);
        Assert.True(none.Joints is null && none.Still is null && none.Camera is null, "no history");
    }
}
