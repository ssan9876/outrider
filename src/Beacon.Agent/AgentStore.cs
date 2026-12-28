using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using Beacon.Contracts;

namespace Beacon.Agent;

public sealed record AgentState(Guid DeviceId, string CertThumbprint);

/// <summary>The agent's files and its certificate. The private key is created non-exportable in Windows and never written to a file.</summary>
public sealed class AgentStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _configPath;
    private readonly string _statePath;
    private readonly string _sealPath;
    public string Directory { get; }
    private readonly bool _machine;

    public static string DefaultDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Beacon", "Agent");

    public AgentStore(string directory)
    {
        using var me = WindowsIdentity.GetCurrent();
        _machine = new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator) || me.IsSystem;
        Directory = directory;
        var dir = new DirectoryInfo(directory);
        if (directory == DefaultDirectory)
        {
            if (!_machine) throw new UnauthorizedAccessException();
            Secure(dir.Parent!, me.User!, usersCanRead: true);
        }
        Secure(dir, me.User!, usersCanRead: false);
        _configPath = Path.Combine(directory, "agent-config.json");
        _statePath = Path.Combine(directory, "state.json");
        _sealPath = Path.Combine(directory, "sealed.json");
    }

    /// <summary>
    /// Any user may create folders in ProgramData, so one that exists already could be a trap: its owner could swap the
    /// server address later. A folder that administrators do not own is therefore discarded, not reused.
    /// </summary>
    private void Secure(DirectoryInfo dir, SecurityIdentifier me, bool usersCanRead)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        void Allow(SecurityIdentifier sid, FileSystemRights rights) => security.AddAccessRule(new FileSystemAccessRule(sid, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(system, FileSystemRights.FullControl);
        Allow(administrators, FileSystemRights.FullControl);
        if (!_machine) Allow(me, FileSystemRights.FullControl);
        if (usersCanRead) Allow(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute);
        if (_machine) security.SetOwner(administrators);

        if (dir.Exists && _machine)
        {
            var owner = dir.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            var trusted = owner is SecurityIdentifier sid && (sid == system || sid == administrators || sid == me);
            if (!trusted || dir.LinkTarget is not null) dir.Delete(recursive: dir.LinkTarget is null);
            dir.Refresh();
        }
        if (dir.Exists) dir.SetAccessControl(security);
        else { dir.Parent?.Create(); dir.Create(security); }
    }

    public AgentConfig? LoadConfig() => Load<AgentConfig>(_configPath);
    public AgentState? LoadState() => Load<AgentState>(_statePath);
    public ImageSeal? LoadSeal() => Load<ImageSeal>(_sealPath);
    public void SaveSeal(ImageSeal seal) => Save(_sealPath, seal);
    public void ClearSeal() => File.Delete(_sealPath);
    public void SaveConfig(AgentConfig config) => Save(_configPath, config);
    public void SaveState(AgentState state) => Save(_statePath, state);

    public static T? Load<T>(string path) where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;

    /// <summary>Write then rename, so a power cut cannot leave a half-written file.</summary>
    public static void Save<T>(string path, T value)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private X509Store OpenStore()
    {
        var store = new X509Store(StoreName.My, _machine ? StoreLocation.LocalMachine : StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        return store;
    }

    public CngKey CreateKey() => CngKey.Create(CngAlgorithm.ECDsaP256, $"BeaconAgent-{Guid.NewGuid():N}", new CngKeyCreationParameters
    {
        ExportPolicy = CngExportPolicies.None,
        KeyCreationOptions = _machine ? CngKeyCreationOptions.MachineKey : CngKeyCreationOptions.None,
    });

    public static string CreateRequest(CngKey key)
    {
        using var ecdsa = new ECDsaCng(key);
        return new CertificateRequest("CN=beacon-agent", ecdsa, HashAlgorithmName.SHA256).CreateSigningRequestPem();
    }

    /// <summary>Links the issued certificate to its key in the Windows certificate store.</summary>
    public string Install(string certificatePem, CngKey key)
    {
        using var issued = X509Certificate2.CreateFromPem(certificatePem);
        using var ecdsa = new ECDsaCng(key);
        using var cert = issued.CopyWithPrivateKey(ecdsa);
        using var store = OpenStore();
        store.Add(cert);
        return cert.Thumbprint;
    }

    public X509Certificate2? FindCertificate(string thumbprint)
    {
        using var store = OpenStore();
        return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false).FirstOrDefault();
    }

    public void RemoveCertificate(string thumbprint)
    {
        using var cert = FindCertificate(thumbprint);
        if (cert is null) return;
        using (var key = cert.GetECDsaPrivateKey() as ECDsaCng) key?.Key.Delete();
        using var store = OpenStore();
        store.Remove(cert);
    }

    /// <summary>Forgets this device's identity.</summary>
    public void Reset()
    {
        // Without a server nobody would approve updates any more.
        if (_machine) AutomaticUpdates.Restore(Directory);
        if (LoadState() is { } state) RemoveCertificate(state.CertThumbprint);
        File.Delete(_statePath);
    }

    public void RemoveAll()
    {
        Reset();
        System.IO.Directory.Delete(Directory, recursive: true);
    }
}
