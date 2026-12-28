using System.Text.Json;
using Beacon.Contracts;

namespace Beacon.Agent;

public sealed record AgentState(Guid DeviceId, string CertThumbprint);

/// <summary>The agent's files and its certificate. How the folder and the private key are protected depends on the system.</summary>
public sealed partial class AgentStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _configPath;
    private readonly string _statePath;
    private readonly string _sealPath;
    public string Directory { get; }

    public AgentStore(string directory)
    {
        Directory = directory;
        Protect(directory);
        _configPath = Path.Combine(directory, "agent-config.json");
        _statePath = Path.Combine(directory, "state.json");
        _sealPath = Path.Combine(directory, "sealed.json");
    }

    /// <summary>Forgets this device's identity.</summary>
    public void Reset()
    {
        Platform.Leaving(this); // Without a server nobody would approve updates any more.
        if (LoadState() is { } state) RemoveCertificate(state.CertThumbprint);
        File.Delete(_statePath);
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

    public void RemoveAll()
    {
        Reset();
        System.IO.Directory.Delete(Directory, recursive: true);
    }
}
