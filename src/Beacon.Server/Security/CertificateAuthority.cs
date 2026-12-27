using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Beacon.Contracts;

namespace Beacon.Server.Security;

/// <summary>Private CA. It issues this server's TLS certificate and one client certificate per device.</summary>
public sealed class CertificateAuthority
{
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2";
    public static readonly TimeSpan DeviceLifetime = TimeSpan.FromDays(365);

    private readonly X509Certificate2 _ca;
    private readonly string _directory;
    private readonly string[] _hostNames;
    private readonly Lock _gate = new();
    private X509Certificate2? _server;

    public string CaPem { get; }

    public CertificateAuthority(ServerOptions options)
    {
        _directory = Path.Combine(options.DataDirectory, "certs");
        ProtectedDirectory.Ensure(_directory);
        _hostNames = [.. new[] { options.EffectiveHost, Environment.MachineName.ToLowerInvariant(), "localhost", "127.0.0.1" }
            .Concat(options.ExtraHostNames).Select(h => h.ToLowerInvariant()).Distinct().Order()];

        var certPath = Path.Combine(_directory, "ca.crt");
        var keyPath = Path.Combine(_directory, "ca.key");
        if (File.Exists(certPath) != File.Exists(keyPath))
            throw new InvalidOperationException($"The certificate authority in {_directory} is incomplete. Restore both ca.crt and ca.key from backup.");
        if (!File.Exists(keyPath)) CreateCa(certPath, keyPath);
        CaPem = File.ReadAllText(certPath);
        _ca = X509Certificate2.CreateFromPem(CaPem, File.ReadAllText(keyPath));
    }

    private static void CreateCa(string certPath, string keyPath)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Beacon Private CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        WriteSecret(keyPath, key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(certPath, cert.ExportCertificatePem());
    }

    /// <summary>Current TLS certificate; reissued when the names change or expiry is near.</summary>
    public X509Certificate2 ServerCertificate
    {
        get
        {
            lock (_gate)
            {
                if (_server is not null && _server.NotAfter > DateTime.Now.AddDays(30)) return _server;
                var certPath = Path.Combine(_directory, "server.crt");
                var keyPath = Path.Combine(_directory, "server.key");
                if (File.Exists(certPath) && File.Exists(keyPath))
                {
                    using var saved = X509Certificate2.CreateFromPem(File.ReadAllText(certPath), File.ReadAllText(keyPath));
                    var names = saved.Extensions.OfType<X509SubjectAlternativeNameExtension>()
                        .SelectMany(s => s.EnumerateDnsNames().Concat(s.EnumerateIPAddresses().Select(a => a.ToString())))
                        .Order();
                    if (saved.NotAfter > DateTime.Now.AddDays(30) && names.SequenceEqual(_hostNames) && IsIssuedHere(saved, ServerAuth))
                        return _server = Usable(saved);
                }
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var san = new SubjectAlternativeNameBuilder();
                foreach (var name in _hostNames)
                    if (IPAddress.TryParse(name, out var ip)) san.AddIpAddress(ip); else san.AddDnsName(name);
                using var issued = Issue(new PublicKey(key), "CN=Beacon Server", ServerAuth, TimeSpan.FromDays(397), san.Build());
                WriteSecret(keyPath, key.ExportPkcs8PrivateKeyPem());
                File.WriteAllText(certPath, issued.ExportCertificatePem());
                using var withKey = issued.CopyWithPrivateKey(key);
                return _server = Usable(withKey);
            }
        }
    }

    /// <summary>The key that signs jobs, with its certificate. Replaced 400 days before expiry; no job may last longer than a year.</summary>
    public (ECDsa Key, string CertificatePem) JobSigner()
    {
        lock (_gate)
        {
            var certPath = Path.Combine(_directory, "jobs.crt");
            var keyPath = Path.Combine(_directory, "jobs.key");
            if (File.Exists(certPath) && File.Exists(keyPath))
            {
                var pem = File.ReadAllText(certPath);
                using var saved = X509Certificate2.CreateFromPem(pem, File.ReadAllText(keyPath));
                if (saved.NotAfter > DateTime.Now.AddDays(400) && IsIssuedHere(saved, JobOrder.SignerUsage)) return (saved.GetECDsaPrivateKey()!, pem);
            }
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var issued = Issue(new PublicKey(key), "CN=Beacon Jobs", JobOrder.SignerUsage, TimeSpan.FromDays(3 * 365), null);
            WriteSecret(keyPath, key.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(certPath, issued.ExportCertificatePem());
            return (key, issued.ExportCertificatePem());
        }
    }

    /// <summary>Windows TLS cannot use in-memory keys, so the certificate takes a round trip through PKCS#12.</summary>
    private static X509Certificate2 Usable(X509Certificate2 cert) =>
        X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);

    /// <summary>Signs a device's public key. Everything else in the request is ignored on purpose.</summary>
    /// <exception cref="CryptographicException">The request is malformed, unsigned or not a P-256 key.</exception>
    public X509Certificate2 IssueDeviceCertificate(string csrPem, Guid deviceId)
    {
        CertificateRequest csr;
        try
        {
            csr = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256);
            using var key = csr.PublicKey.GetECDsaPublicKey();
            if (key?.KeySize != 256) throw new CryptographicException("Expected a P-256 key.");
        }
        catch (ArgumentException e) { throw new CryptographicException("Invalid certificate request.", e); }
        return Issue(csr.PublicKey, $"CN={deviceId}", ClientAuth, DeviceLifetime, null);
    }

    public bool IsValidDeviceCertificate(X509Certificate2 cert) => IsIssuedHere(cert, ClientAuth);

    private bool IsIssuedHere(X509Certificate2 cert, string usage)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // Revocation is checked in the database.
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(usage));
        return chain.Build(cert);
    }

    private X509Certificate2 Issue(PublicKey publicKey, string subject, string usage, TimeSpan lifetime, X509Extension? san)
    {
        var request = new CertificateRequest(new X500DistinguishedName(subject), publicKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(_ca, true, false));
        if (san is not null) request.CertificateExtensions.Add(san);
        var notAfter = DateTimeOffset.UtcNow.Add(lifetime);
        if (notAfter > _ca.NotAfter) notAfter = _ca.NotAfter;
        using var caKey = _ca.GetECDsaPrivateKey()!;
        return request.Create(_ca.SubjectName, X509SignatureGenerator.CreateForECDsa(caKey),
            DateTimeOffset.UtcNow.AddMinutes(-10), notAfter, RandomNumberGenerator.GetBytes(16));
    }

    private static void WriteSecret(string path, string content)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var writer = new StreamWriter(path, options);
        writer.Write(content);
    }
}
