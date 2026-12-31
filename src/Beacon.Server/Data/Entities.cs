using Beacon.Contracts;

namespace Beacon.Server.Data;

public enum UserRole { Viewer, Operator, Administrator }
public enum DeviceStatus { Pending, Active, Revoked }
/// <summary>Scripts, software and updates are made for one of these and never reach the other.</summary>
public enum DevicePlatform { Windows, Linux }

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
    /// <summary>Viewers and operators can be limited to the devices of these groups. Null means every device. Administrators are never limited.</summary>
    public List<Guid>? ScopeGroupIds { get; set; }
    /// <summary>When the domain last confirmed this person's role.</summary>
    public DateTimeOffset? DirectoryCheckedAt { get; set; }
    /// <summary>The authenticator app's secret, encrypted with the server's keys.</summary>
    public string? MfaSecret { get; set; }
    public DateTimeOffset? MfaEnabledAt { get; set; }
    /// <summary>The time step of the last accepted code, so that no code works twice.</summary>
    public long MfaLastStep { get; set; }
    /// <summary>SHA-256 of each unused recovery code.</summary>
    public List<string> RecoveryCodeHashes { get; set; } = [];
}

/// <summary>A signed-in browser. Without its row a session cookie is worthless, so signing out also ends copies of the cookie.</summary>
public sealed class UserSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    /// <summary>The end, however busy the session is.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class EnrollmentKey
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    /// <summary>SHA-256 of the key. The key itself is shown once and never stored.</summary>
    public required string KeyHash { get; set; }
    /// <summary>Null for a continuous key, which has neither a limit nor an end.</summary>
    public int? MaxUses { get; set; }
    public int UseCount { get; set; }
    public bool RequireApproval { get; set; }
    /// <summary>Devices still wait, but a matching computer in Active Directory approves them.</summary>
    public bool ApproveFromDirectory { get; set; }
    public List<string> Tags { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

public sealed class Device
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Hostname { get; set; }
    public DeviceStatus Status { get; set; }
    public DevicePlatform Platform { get; set; }
    public string? HardwareId { get; set; }
    public required string CertThumbprint { get; set; }
    /// <summary>Issued by a renewal but not used yet. The old certificate works until this one is seen.</summary>
    public string? NextCertThumbprint { get; set; }
    public string AgentVersion { get; set; } = "";
    /// <summary>The agent version this device was last told to install, until it runs it.</summary>
    public string? AgentUpdateVersion { get; set; }
    public DateTimeOffset? AgentUpdateAt { get; set; }
    public string? AgentUpdateError { get; set; }
    public List<string> Tags { get; set; } = [];
    public string? EnrolledWith { get; set; }
    /// <summary>Copied from the enrollment key.</summary>
    public bool ApproveFromDirectory { get; set; }
    public DateTimeOffset EnrolledAt { get; set; }
    /// <summary>Set when the record was merged with the one of the re-imaged PC.</summary>
    public DateTimeOffset? ImagedAt { get; set; }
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

    /// <summary>The ring that decides about this device's updates: the first one it matches.</summary>
    public Guid? RingId { get; set; }
    /// <summary>Windows' own automatic updates should be off.</summary>
    public bool ManageUpdates { get; set; }
    public DateTimeOffset? PatchScanAt { get; set; }
    public string? PatchError { get; set; }
    public bool RestartPending { get; set; }
    /// <summary>Another product that controls updates there. Such devices are left alone.</summary>
    public string? PatchManager { get; set; }
    public string? UpdateServer { get; set; }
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

/// <summary>A saved selection of devices: either chosen one by one, or everything that matches all rules.</summary>
public sealed class DeviceGroup
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public string? Description { get; set; }
    public List<Guid> DeviceIds { get; set; } = [];
    /// <summary>JSON list of rules, or null for a group of chosen devices.</summary>
    public string? RulesJson { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

public enum JobKind { Question, Action, Deployment, Patching }

/// <summary>Devices that receive updates together. Rings are ordered, so updates prove themselves on a few devices before the rest get them.</summary>
public sealed class PatchRing
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public int Position { get; set; }
    public bool Enabled { get; set; }
    public required string TargetJson { get; set; }
    /// <summary>Days on which the window opens, 0 for Sunday.</summary>
    public List<int> Days { get; set; } = [];
    public int StartMinute { get; set; }
    public int DurationMinutes { get; set; }
    /// <summary>IANA name, for example "America/Phoenix".</summary>
    public required string TimeZone { get; set; }
    public RestartMode Restart { get; set; }
    public int NoticeMinutes { get; set; }
    public bool TurnOffAutomatic { get; set; }
    /// <summary>Approve new security and critical updates here without asking.</summary>
    public bool AutoApprove { get; set; }
    /// <summary>Approve every other update for Linux here too. A distribution publishes far more of them than Microsoft does.</summary>
    public bool AutoApproveLinux { get; set; }
    /// <summary>Take over updates that were approved for the ring before this many days ago and worked there. Null: by hand.</summary>
    public int? PromoteAfterDays { get; set; }
    /// <summary>Install outside the window on devices that are still missing an update this many days after its approval. Null: never.</summary>
    public int? CatchUpDays { get; set; }
    public int? MaxConcurrent { get; set; }
    public int? StopAfterFailures { get; set; }
    /// <summary>Start of the last window that was handled.</summary>
    public DateTimeOffset? LastWindowAt { get; set; }
    public DateTimeOffset? LastCatchUpAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>An update that some device has reported as missing.</summary>
public sealed class SystemUpdate
{
    public DevicePlatform Platform { get; set; }
    /// <summary>Windows Update's own ID.</summary>
    public Guid Id { get; set; }
    public required string Title { get; set; }
    public string? Kb { get; set; }
    public required string Category { get; set; }
    public string? Severity { get; set; }
    public long SizeBytes { get; set; }
    public DateTimeOffset? ReleasedAt { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public bool Optional { get; set; }
    public bool Declined { get; set; }
}

public sealed class PatchApproval
{
    public Guid UpdateId { get; set; }
    public Guid RingId { get; set; }
    public DateTimeOffset At { get; set; }
    public string By { get; set; } = "";
}

public enum PatchState { Missing, RestartNeeded, Installed }

/// <summary>Installed is only recorded for updates that Outrider installed.</summary>
public sealed class DevicePatch
{
    public Guid DeviceId { get; set; }
    public Guid UpdateId { get; set; }
    public PatchState State { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset? InstalledAt { get; set; }
    /// <summary>Why the last attempt failed.</summary>
    public string? Error { get; set; }
    /// <summary>How this device described the update, as JSON. Devices can disagree, and then most of them decide. Null in records from before 0.11.</summary>
    public string? Claim { get; set; }
}

/// <summary>Something that can be installed or removed. Deployments copy what they need, so later changes do not affect them.</summary>
public sealed class SoftwarePackage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public DevicePlatform Platform { get; set; }
    public required string Name { get; set; }
    public string Version { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Null when only a command runs.</summary>
    public string? FileName { get; set; }
    public long FileSize { get; set; }
    /// <summary>Also the name of the stored file.</summary>
    public string? Sha256 { get; set; }
    public required string InstallCommand { get; set; }
    public string? UninstallCommand { get; set; }
    /// <summary>JSON, or null to trust the exit code alone.</summary>
    public string? DetectionJson { get; set; }
    public List<int> SuccessCodes { get; set; } = [];
    public int TimeoutSeconds { get; set; }
    /// <summary>Shown in the self-service portal.</summary>
    public bool Offered { get; set; }
    /// <summary>The devices on which it is offered.</summary>
    public string? OfferTargetJson { get; set; }
    /// <summary>Active Directory groups whose members see it, or null for everyone.</summary>
    public string? OfferGroupsJson { get; set; }
    public bool OfferApproval { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

public enum PortalRequestState { Waiting, Approved, Declined }

/// <summary>Someone asked for an app in the self-service portal. Apps that need no approval are approved at once.</summary>
public sealed class PortalRequest
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public Guid PackageId { get; set; }
    /// <summary>Kept so that history stays readable after the software is deleted.</summary>
    public required string PackageName { get; set; }
    public required string UserSid { get; set; }
    public required string UserName { get; set; }
    public string? Reason { get; set; }
    public PortalRequestState State { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    /// <summary>Null when no approval was needed.</summary>
    public string? DecidedBy { get; set; }
    public string? Note { get; set; }
    public Guid? JobId { get; set; }
}

/// <summary>A PowerShell script an administrator saved: a sensor for questions, or a script for actions.</summary>
public sealed class SavedScript
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public JobKind Kind { get; set; }
    public DevicePlatform Platform { get; set; }
    public required string Name { get; set; }
    public string Description { get; set; } = "";
    public required string Body { get; set; }
    public int TimeoutSeconds { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>
/// A question, an action or a software deployment. Its devices are fixed when it starts, so later changes to a group do not
/// widen it. The exception is a deployment that was started for present and future devices (TargetJson).
/// </summary>
public sealed class Job
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public JobKind Kind { get; set; }
    public DevicePlatform Platform { get; set; }
    public required string Name { get; set; }
    public required string Script { get; set; }
    public int TimeoutSeconds { get; set; }
    public required string TargetText { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    /// <summary>At most this many devices run it at the same time.</summary>
    public int? MaxConcurrent { get; set; }
    /// <summary>The job stops itself once this many devices have failed.</summary>
    public int? StopAfterFailures { get; set; }
    /// <summary>Set when the job was cancelled or stopped itself.</summary>
    public DateTimeOffset? EndedAt { get; set; }
    public string? EndReason { get; set; }
    /// <summary>The certificate that signed the orders. Kept here because it may be replaced while the job waits.</summary>
    public required string SignerPem { get; set; }

    /// <summary>Set when scripts that are already running should end as well.</summary>
    public DateTimeOffset? StopRequestedAt { get; set; }

    /// <summary>It affects so many devices that a second administrator has to approve it. Until then nothing is signed or sent.</summary>
    public bool AwaitingApproval { get; set; }
    /// <summary>How long it stays open once approved.</summary>
    public int OpenMinutes { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }

    // Deployments only.
    public Guid? PackageId { get; set; }
    /// <summary>The signed text sent to devices.</summary>
    public string? Software { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public int Retries { get; set; }
    public int RetryMinutes { get; set; }
    /// <summary>Set when devices that match later are added.</summary>
    public string? TargetJson { get; set; }
    /// <summary>A signature for no device. It proves that the content is unchanged before orders for further devices are signed.</summary>
    public string? Seal { get; set; }

    // Updates only.
    /// <summary>The signed text sent to devices.</summary>
    public string? Patches { get; set; }
    /// <summary>Null when it only looks for updates.</summary>
    public Guid? RingId { get; set; }
}

/// <summary>
/// Waiting: not delivered. Sent: delivered, not confirmed. Running: confirmed by the device. NoResult: the device went silent.
/// </summary>
/// <remarks>A deployment that will be tried again goes back to Waiting with a higher attempt.</remarks>
public enum JobDeviceStatus { Waiting, Sent, Running, Succeeded, Failed, NoResult, Expired, Cancelled }

public sealed class JobDevice
{
    public Guid JobId { get; set; }
    public Guid DeviceId { get; set; }
    /// <summary>Kept so that history stays readable after a device is deleted.</summary>
    public required string Hostname { get; set; }
    public JobDeviceStatus Status { get; set; }
    /// <summary>Made when the job was created, so someone who can only change the database cannot forge an order.</summary>
    public required string Signature { get; set; }
    /// <summary>Set when it differs from the job's.</summary>
    public string? SignerPem { get; set; }
    public int Attempt { get; set; } = 1;
    /// <summary>When the next attempt may start.</summary>
    public DateTimeOffset? NotBefore { get; set; }
    /// <summary>The last sign of life while downloading or installing.</summary>
    public DateTimeOffset? ActiveAt { get; set; }
    /// <summary>What the device is doing, or how it ended.</summary>
    public string? Note { get; set; }
    public bool RestartNeeded { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    /// <summary>When the device was last told to end the running script.</summary>
    public DateTimeOffset? StopSentAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int? ExitCode { get; set; }
    public string? Output { get; set; }
    public bool Truncated { get; set; }
    public string? Error { get; set; }
    public long? DurationMs { get; set; }
}

/// <summary>What administrators can change in the console. One row.</summary>
public sealed class ServerSettings
{
    public int Id { get; set; } = 1;
    /// <summary>Finished questions, actions and deployments are deleted after this many days. Null keeps them.</summary>
    public int? JobHistoryDays { get; set; } = 180;
    public int? AuditDays { get; set; }
    /// <summary>Scripts and deployments for at least this many devices need a second administrator. Null means never.</summary>
    public int? ApprovalDevices { get; set; }

    /// <summary>Agents replace themselves with the version that belongs to this server.</summary>
    public bool AgentUpdates { get; set; }
    /// <summary>These devices go first. The others follow after some days without problems. Null means everyone at once.</summary>
    public Guid? AgentPilotGroupId { get; set; }
    public int AgentPilotDays { get; set; } = 2;
    /// <summary>When the first device of that group ran this version.</summary>
    public string? AgentPilotVersion { get; set; }
    public DateTimeOffset? AgentPilotAt { get; set; }

    public bool Backups { get; set; } = true;
    public string? BackupError { get; set; }
    public string? AlertRulesJson { get; set; }
    /// <summary>The password inside is encrypted.</summary>
    public string? MailJson { get; set; }
    public string? MailError { get; set; }
}

/// <summary>One kind of problem, from when it appeared until it was gone.</summary>
public sealed class Alert
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Monitoring.AlertKind Kind { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    /// <summary>What it is about now, each as "key|text".</summary>
    public List<string> Subjects { get; set; } = [];
    /// <summary>Those that no mail has mentioned yet.</summary>
    public List<string> Unsent { get; set; } = [];
    public DateTimeOffset? MailedAt { get; set; }
}

/// <summary>Figures of one day, for charts.</summary>
public sealed class DailyStat
{
    public DateOnly Day { get; set; }
    public int Devices { get; set; }
    /// <summary>In contact within a day.</summary>
    public int Seen { get; set; }
    /// <summary>Have reported their updates at least once.</summary>
    public int Scanned { get; set; }
    public int Unpatched { get; set; }
    public int LowDisk { get; set; }
    public int RestartPending { get; set; }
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
