using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Beacon.Agent;

/// <summary>A new private key. It reaches the disk only together with the certificate that belongs to it.</summary>
public sealed class DeviceKey : IDisposable
{
    public ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public void Delete() { }
    public void Dispose() => Key.Dispose();
}

/// <summary>The private key is in a file that only root can read, as with other services on Linux.</summary>
public sealed partial class AgentStore
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public static string DefaultDirectory { get; } = "/var/lib/outrider-agent";
    /// <summary>False in tests, which must not change the system.</summary>
    public bool IsMachine => Directory == DefaultDirectory;

    private static void Protect(string directory)
    {
        if (directory == DefaultDirectory && Environment.UserName != "root") throw new UnauthorizedAccessException();
        System.IO.Directory.CreateDirectory(directory, Private | UnixFileMode.UserExecute);
        File.SetUnixFileMode(directory, Private | UnixFileMode.UserExecute);
    }

    private string PathOf(string thumbprint) => Path.Combine(Directory, $"device-{thumbprint}.pem");
    public DeviceKey CreateKey() => new();
    public static string CreateRequest(DeviceKey key) => new CertificateRequest("CN=beacon-agent", key.Key, HashAlgorithmName.SHA256).CreateSigningRequestPem();

    public string Install(string certificatePem, DeviceKey key)
    {
        using var certificate = X509Certificate2.CreateFromPem(certificatePem);
        var path = PathOf(certificate.Thumbprint);
        using (var file = new FileStream(path + ".tmp", new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = Private }))
        using (var writer = new StreamWriter(file))
        {
            writer.WriteLine(certificatePem.Trim());
            writer.WriteLine(key.Key.ExportPkcs8PrivateKeyPem());
            writer.Flush();
            file.Flush(flushToDisk: true); // The server forgets the old certificate as soon as it sees this one.
        }
        File.Move(path + ".tmp", path, overwrite: true);
        return certificate.Thumbprint;
    }

    public X509Certificate2? FindCertificate(string thumbprint)
    {
        var path = PathOf(thumbprint);
        return File.Exists(path) ? X509Certificate2.CreateFromPemFile(path) : null;
    }

    public void RemoveCertificate(string thumbprint) => File.Delete(PathOf(thumbprint));
}
