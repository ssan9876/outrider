using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Beacon.Contracts;

namespace Beacon.Agent;

/// <summary>Commands used by the installer, imaging tools and administrators. Each returns a process exit code.</summary>
public static class Commands
{
    public const string ServiceName = "BeaconAgent";

    /// <summary>
    /// Applies a configuration file. An enrolled device keeps its identity when the server is the same one; the new key is
    /// then used only if the server no longer accepts that identity.
    /// </summary>
    public static int Configure(AgentStore store, string file, bool image)
    {
        var next = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(file), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("The configuration file is empty.");
        if (!Uri.TryCreate(next.ServerUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("serverUrl must start with https://");
        var authority = Thumbprint(next.ServerCaPem);
        if (image && string.IsNullOrEmpty(next.EnrollmentKey))
            throw new InvalidDataException("Image mode needs a configuration file that still has its enrollment key.");

        var start = Platform.StopService();
        var current = store.LoadConfig();
        if (image || store.LoadState() is null || current is null || Thumbprint(current.ServerCaPem) != authority) store.Reset();
        if (image)
        {
            var seal = new ImageSeal(InventoryCollector.HardwareId(), Platform.MachineId());
            store.SaveSeal(seal);
            Console.WriteLine("Sealed for imaging. The agent will enroll on PCs deployed from this image, not on this one.");
            if (seal.HardwareId is null)
                Console.WriteLine(Platform.SealWarning);
        }
        else store.ClearSeal();
        store.SaveConfig(next);
        start?.Invoke();
        return 0;
    }

    public static int Unseal(AgentStore store)
    {
        var start = Platform.StopService();
        store.ClearSeal();
        start?.Invoke();
        Console.WriteLine("Unsealed. The agent will enroll now.");
        return 0;
    }

    /// <summary>Exit code 0 enrolled, 1 waiting to enroll, 2 sealed, 3 not configured, so scripts can check it.</summary>
    public static int Status(AgentStore store)
    {
        var config = store.LoadConfig();
        var (text, code) = config is null ? ("Not configured", 3)
            : store.LoadSeal() is not null ? ("Sealed for imaging", 2)
            : store.LoadState() is { } state ? ($"Enrolled as device {state.DeviceId}", 0)
            : ("Waiting to enroll", 1);
        Console.WriteLine($"Outrider agent {AgentWorker.Version}: {text}{(config is null ? "" : $" ({config.ServerUrl})")}");
        return code;
    }

    private static string Thumbprint(string pem)
    {
        using var cert = X509Certificate2.CreateFromPem(pem);
        return cert.GetCertHashString(HashAlgorithmName.SHA256);
    }
}
