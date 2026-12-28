namespace Beacon.Contracts;

/// <summary>Contents of agent-config.json, produced by the server and placed beside the agent.</summary>
public sealed record AgentConfig
{
    /// <summary>Base address of the server's agent port, for example https://server.lan:8444.</summary>
    public required string ServerUrl { get; init; }
    /// <summary>PEM of the server's private CA. The agent trusts only certificates issued by it.</summary>
    public required string ServerCaPem { get; init; }
    /// <summary>Removed from disk once the device has enrolled.</summary>
    public string? EnrollmentKey { get; init; }
}

public sealed record EnrollRequest(
    string EnrollmentKey, string CsrPem, string Hostname, string? HardwareId, string? OsName, string AgentVersion,
    // "Linux", or missing for Windows.
    string? Platform = null);

public sealed record EnrollResponse(Guid DeviceId, string CertificatePem);

public sealed record RenewRequest(string CsrPem);
public sealed record RenewResponse(string CertificatePem);

public static class AgentStates
{
    public const string Pending = "pending";
    public const string Active = "active";
}

public sealed record CheckInRequest(
    string Hostname, string AgentVersion, DateTimeOffset? BootTime, string? LoggedOnUser, string? InventoryHash,
    // Sent here as well as in the inventory, because a device waiting for approval may not send inventory yet.
    string? Domain = null,
    // From agents that can replace themselves.
    string? Architecture = null, AgentUpdateFailure? UpdateFailure = null, string? Platform = null);

/// <param name="ManageUpdates">Windows should not install updates by itself on this PC, because an administrator decides about them here.</param>
/// <param name="DeviceId">The record this device belongs to. It changes when an administrator merges two records.</param>
public sealed record CheckInResponse(string State, int IntervalSeconds, bool SendInventory, Guid? DeviceId = null, bool ManageUpdates = false, AgentUpdate? Update = null);

public sealed record InventoryReport
{
    public required string Hash { get; init; }
    public required Inventory Inventory { get; init; }
}

public sealed record Inventory
{
    public string? OsName { get; init; }
    public string? OsVersion { get; init; }
    public string? OsBuild { get; init; }
    public string? Architecture { get; init; }
    public string? Domain { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? SerialNumber { get; init; }
    public string? BiosVersion { get; init; }
    public string? Cpu { get; init; }
    public int? CpuCores { get; init; }
    public long? MemoryBytes { get; init; }
    public List<DiskInfo> Disks { get; init; } = [];
    public List<NetworkInfo> Networks { get; init; } = [];
    public List<SoftwareInfo> Software { get; init; } = [];
    public List<PatchInfo> Patches { get; init; } = [];
}

public sealed record DiskInfo(string Name, string? Label, string? FileSystem, long SizeBytes, long FreeBytes);
public sealed record NetworkInfo(string Name, string? MacAddress, List<string> Addresses);
public sealed record SoftwareInfo(string Name, string? Version, string? Publisher, string? InstallDate);
public sealed record PatchInfo(string Id, string? Description, string? InstalledOn);
