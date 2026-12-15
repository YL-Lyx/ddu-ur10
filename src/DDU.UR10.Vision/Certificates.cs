using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace DDU.UR10.Vision;

/// <summary>
/// HTTPS certificates for the phone page. Phones only allow the camera on HTTPS pages, so the PC makes
/// a small local CA and signs a server certificate that holds its LAN addresses. The CA is
/// name-constrained to private addresses: even if its key leaked, it could not sign a public website.
/// Same scheme and file layout as phone_vision/certs.py (PEM files).
/// </summary>
public sealed class Certificates
{
    private static readonly string[] PrivateNets = { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "192.0.0.0/24" };
    private const string ConstraintDns = "ddu-ur10-camera.invalid";
    /// <summary>Common name of the local CA, followed by a random suffix since this release.</summary>
    internal const string CaNamePrefix = "DDU UR10 Camera Local CA";
    private const int MaxAddresses = 12;
    private const int ServerDays = 390;    // iOS refuses longer validity
    private const int CaDays = 3650;

    private readonly string _dir;
    private readonly object _gate = new();
    private SslStreamCertificateContext? _context;
    private X509Certificate2? _server;     // kept alive: its key container lives as long as this object

    public Certificates(string directory)
    {
        _dir = directory;
        Directory.CreateDirectory(_dir);
    }

    private string P(string name) => Path.Combine(_dir, name);

    /// <summary>The CA certificate in PEM, for /ca.crt.</summary>
    public byte[] CaPem
    {
        get
        {
            lock (_gate)
            {
                EnsureCa();
                return File.ReadAllBytes(P("ca.crt"));
            }
        }
    }

    /// <summary>
    /// TLS context whose certificate covers every address in <paramref name="addresses"/>.
    /// Re-issues the server certificate when an address is new or it expires within 30 days.
    /// </summary>
    public SslStreamCertificateContext ContextFor(IReadOnlyCollection<IPAddress> addresses)
    {
        lock (_gate)
        {
            var want = addresses.Select(a => a.ToString()).ToList();
            var meta = ReadMeta();
            bool fresh = meta is not null && meta.Expires - DateTimeOffset.UtcNow > TimeSpan.FromDays(30);
            bool covers = meta is not null && want.All(meta.Ips.Contains);
            if (_context is not null && fresh && covers) return _context;

            if (!(fresh && covers && File.Exists(P("server.crt")) && File.Exists(P("server.key"))))
                IssueServer(want, meta?.Ips ?? new List<string>());

            _server?.Dispose();
            _server = LoadServer();
            // Leaf only. The phone already holds the CA (installed from /ca.crt), so TLS does not need it on the wire.
            // Passing the CA as an "intermediate" made .NET on Windows add it to the machine or user
            // Intermediate Certification Authorities store whenever the chain did not build (it never does: the CA is
            // not a trusted root). That silently changed the Windows certificate store on every new CA, and once many
            // same-named CAs piled up there, chain building failed at random ("unknown chain building error").
            _context = SslStreamCertificateContext.Create(_server, additionalCertificates: null, offline: true);
            return _context;
        }
    }

    private sealed record Meta(List<string> Ips, DateTimeOffset Expires);

    private Meta? ReadMeta()
    {
        try
        {
            if (!File.Exists(P("server.json"))) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(P("server.json")));
            var ips = doc.RootElement.GetProperty("ips").EnumerateArray().Select(e => e.GetString()!).ToList();
            var expires = DateTimeOffset.Parse(doc.RootElement.GetProperty("expires").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            return new Meta(ips, expires);
        }
        catch (Exception)
        {
            return null;   // unreadable metadata: issue a new certificate
        }
    }

    private (X509Certificate2 Cert, ECDsa Key) EnsureCa()
    {
        if (File.Exists(P("ca.crt")) && File.Exists(P("ca.key")))
        {
            var existing = X509Certificate2.CreateFromPem(File.ReadAllText(P("ca.crt")));
            var key = ECDsa.Create();
            key.ImportFromPem(File.ReadAllText(P("ca.key")));
            return (existing, key);
        }

        var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        // A random suffix keeps every CA's name unique. Windows picks issuers by name first, so CAs that share one name
        // (left in the certificate stores by earlier versions, see ContextFor) can make chain building fail.
        // Existing ca.crt files keep their old name, so phones that already trust them keep working.
        string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
        var name = new X500DistinguishedName("CN=" + CaNamePrefix + " " + suffix);
        var request = new CertificateRequest(name, caKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(NameConstraints());
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(CaDays));

        WriteSecret(P("ca.key"), caKey.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(P("ca.crt"), cert.ExportCertificatePem() + "\n");
        return (new X509Certificate2(cert.RawData), caKey);
    }

    /// <summary>NameConstraints (RFC 5280 4.2.1.10), critical: private IPv4 ranges and one reserved DNS name.</summary>
    private static X509Extension NameConstraints()
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))   // permittedSubtrees
        {
            foreach (string net in PrivateNets)
            {
                var parts = net.Split('/');
                byte[] address = IPAddress.Parse(parts[0]).GetAddressBytes();
                int prefix = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                uint maskValue = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
                byte[] mask = { (byte)(maskValue >> 24), (byte)(maskValue >> 16), (byte)(maskValue >> 8), (byte)maskValue };
                using (w.PushSequence())
                    w.WriteOctetString(address.Concat(mask).ToArray(), new Asn1Tag(TagClass.ContextSpecific, 7));
            }
            using (w.PushSequence())
                w.WriteCharacterString(UniversalTagNumber.IA5String, ConstraintDns, new Asn1Tag(TagClass.ContextSpecific, 2));
        }
        return new X509Extension("2.5.29.30", w.Encode(), critical: true);
    }

    private void IssueServer(List<string> want, List<string> known)
    {
        var (ca, caKey) = EnsureCa();
        using (ca)
        using (caKey)
        using (var caWithKey = ca.CopyWithPrivateKey(caKey))
        {
            var addresses = want.Concat(known.Where(k => !want.Contains(k))).Take(MaxAddresses).ToList();
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest(new X500DistinguishedName("CN=DDU UR10 Camera"), key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            var san = new SubjectAlternativeNameBuilder();
            foreach (string a in addresses) san.AddIpAddress(IPAddress.Parse(a));
            request.CertificateExtensions.Add(san.Build(false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(caWithKey, true, false));

            var now = DateTimeOffset.UtcNow;
            var expires = now.AddDays(ServerDays);
            byte[] serial = RandomNumberGenerator.GetBytes(16);
            serial[0] &= 0x7F;
            using var cert = request.Create(caWithKey, now.AddDays(-1), expires, serial);

            WriteSecret(P("server.key"), key.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(P("server.crt"), cert.ExportCertificatePem() + "\n" + caWithKey.ExportCertificatePem() + "\n");
            File.WriteAllText(P("server.json"), JsonSerializer.Serialize(new
            {
                ips = addresses,
                expires = expires.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            }));
        }
    }

    /// <summary>
    /// Loads server.crt + server.key. Schannel cannot use an ephemeral key ("No credentials are
    /// available"), so the pair is round-tripped through PKCS#12, which gives it a key container.
    /// </summary>
    private X509Certificate2 LoadServer()
    {
        string pem = File.ReadAllText(P("server.crt"));
        using var pair = X509Certificate2.CreateFromPem(pem, File.ReadAllText(P("server.key")));
        byte[] pfx = pair.Export(X509ContentType.Pkcs12);
        return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.UserKeySet);
    }

    private static void WriteSecret(string path, string text)
    {
        File.WriteAllText(path, text + "\n");
        try
        {
            File.SetAttributes(path, FileAttributes.NotContentIndexed);
        }
        catch (IOException)
        {
            // only a hint for the indexer
        }
    }
}
