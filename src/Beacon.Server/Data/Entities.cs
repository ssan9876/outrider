namespace Beacon.Server.Data;

public enum UserRole { Viewer, Operator, Administrator }
public enum DeviceStatus { Pending, Active, Revoked }

public sealed class User
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Username { get; set; }
    /// <summary>Lower-case form, used for uniqueness and lookup.</summary>
    public required string NormalizedUsername { get; set; }
    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; }
    public bool Disabled { get; set; }
    /// <summary>Changes when credentials or access change, which ends existing sessions.</summary>
    public Guid SecurityStamp { get; set; } = Guid.NewGuid();
    public int FailedLogins { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    /// <summary>The Active Directory object ID, for people who sign in with a domain account. They have no password here.</summary>
    public Guid? DirectoryId { get; set; }
    /// <summary>When the domain last confirmed this person's role.</summary>
    public DateTimeOffset? DirectoryCheckedAt { get; set; }
}

public sealed class EnrollmentKey
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    /// <summary>SHA-256 of the key. The key itself is shown once and never stored.</summary>
    public required string KeyHash { get; set; }
    public int MaxUses { get; set; }
    public int UseCount { get; set; }
    public bool RequireApproval { get; set; }
    /// <summary>Devices still wait, but a matching computer in Active Directory approves them.</summary>
    public bool ApproveFromDirectory { get; set; }
    public List<string> Tags { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

public sealed class Device
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Hostname { get; set; }
    public DeviceStatus Status { get; set; }
    public string? HardwareId { get; set; }
    public required string CertThumbprint { get; set; }
    /// <summary>Issued by a renewal but not used yet. The old certificate works until this one is seen.</summary>
    public string? NextCertThumbprint { get; set; }
    public string AgentVersion { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public string? EnrolledWith { get; set; }
    /// <summary>Copied from the enrollment key.</summary>
    public bool ApproveFromDirectory { get; set; }
    public DateTimeOffset EnrolledAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? BootTime { get; set; }
    public string? LastIp { get; set; }
    public string? LoggedOnUser { get; set; }

    public string? OsName { get; set; }
    public string? OsVersion { get; set; }
    public string? OsBuild { get; set; }
    public string? Architecture { get; set; }
    public string? Domain { get; set; }
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    /// <summary>Lowest free-space percentage across fixed disks.</summary>
    public double? LowestDiskFreePercent { get; set; }

    public string? InventoryHash { get; set; }
    public DateTimeOffset? InventoryAt { get; set; }
    /// <summary>Full inventory except software, which has its own table.</summary>
    public string? InventoryJson { get; set; }
    public List<DeviceSoftware> Software { get; set; } = [];
}

public sealed class DeviceSoftware
{
    public long Id { get; set; }
    public Guid DeviceId { get; set; }
    public required string Name { get; set; }
    public string? Version { get; set; }
    public string? Publisher { get; set; }
    public string? InstallDate { get; set; }
}

/// <summary>The connection to Active Directory. There is at most one row.</summary>
public sealed class DirectorySettings
{
    public int Id { get; set; } = 1;
    public required string Server { get; set; }
    /// <summary>SHA-256 of the certificate an administrator approved.</summary>
    public required string CertificateThumbprint { get; set; }
    public required string CertificateName { get; set; }
    public DateTimeOffset CertificateExpiresAt { get; set; }
    /// <summary>The domain's own CA, if it issued that certificate. Lets renewed certificates be accepted.</summary>
    public string? TrustedCaPem { get; set; }
    public required string Account { get; set; }
    /// <summary>Encrypted with the keys in the data directory, so a copy of the database alone does not reveal it.</summary>
    public required string ProtectedPassword { get; set; }
    /// <summary>DNS name in lower case.</summary>
    public string Domain { get; set; } = "";
    public string NetbiosName { get; set; } = "";
    public string? AdminGroup { get; set; }
    public string? AdminGroupSid { get; set; }
    public string? OperatorGroup { get; set; }
    public string? OperatorGroupSid { get; set; }
    public string? ViewerGroup { get; set; }
    public string? ViewerGroupSid { get; set; }
    public int SyncMinutes { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public string? LastError { get; set; }
}

/// <summary>A copy of one computer account.</summary>
public sealed class DirectoryComputer
{
    /// <summary>The account's object ID, which survives renames and moves.</summary>
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string Domain { get; set; }
    public string? DnsName { get; set; }
    /// <summary>For example "lab.local/Workstations/Accounting".</summary>
    public required string Container { get; set; }
    public string? OsName { get; set; }
    public string? OsVersion { get; set; }
    public bool Enabled { get; set; }
    public bool DomainController { get; set; }
    public DateTimeOffset? LastLogonAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    /// <summary>All groups, including those inherited through other groups.</summary>
    public List<string> Groups { get; set; } = [];
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public required string Actor { get; set; }
    public required string Action { get; set; }
    public string? Target { get; set; }
    public string? Detail { get; set; }
    public string? Ip { get; set; }
}
