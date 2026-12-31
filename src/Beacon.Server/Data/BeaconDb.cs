using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Beacon.Server.Data;

public sealed class BeaconDb(DbContextOptions<BeaconDb> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<EnrollmentKey> EnrollmentKeys => Set<EnrollmentKey>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<DeviceSoftware> Software => Set<DeviceSoftware>();
    public DbSet<DirectorySettings> Directory => Set<DirectorySettings>();
    public DbSet<DirectoryComputer> DirectoryComputers => Set<DirectoryComputer>();
    public DbSet<DeviceGroup> Groups => Set<DeviceGroup>();
    public DbSet<SavedScript> Scripts => Set<SavedScript>();
    public DbSet<SoftwarePackage> Packages => Set<SoftwarePackage>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<JobDevice> JobDevices => Set<JobDevice>();
    public DbSet<PatchRing> Rings => Set<PatchRing>();
    public DbSet<SystemUpdate> Updates => Set<SystemUpdate>();
    public DbSet<PatchApproval> Approvals => Set<PatchApproval>();
    public DbSet<DevicePatch> DevicePatches => Set<DevicePatch>();
    public DbSet<PortalRequest> PortalRequests => Set<PortalRequest>();
    public DbSet<ServerSettings> Settings => Set<ServerSettings>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<DailyStat> DailyStats => Set<DailyStat>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    /// <summary>
    /// Set for people who are limited to some groups. Every query of this context then leaves out other devices and what belongs to them,
    /// so an endpoint cannot forget it. Background work and agents use contexts without a limit.
    /// </summary>
    public bool Limited { get; private set; }
    public Guid[] Scope { get; private set; } = [];
    public void LimitTo(Guid[] devices) => (Limited, Scope) = (true, devices);

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Device>().HasQueryFilter(x => !Limited || Scope.Contains(x.Id));
        b.Entity<DeviceSoftware>().HasQueryFilter(x => !Limited || Scope.Contains(x.DeviceId));
        b.Entity<DevicePatch>().HasQueryFilter(x => !Limited || Scope.Contains(x.DeviceId));
        b.Entity<PortalRequest>().HasQueryFilter(x => !Limited || Scope.Contains(x.DeviceId));
        b.Entity<JobDevice>().HasQueryFilter(x => !Limited || Scope.Contains(x.DeviceId));
        b.Entity<Job>().HasQueryFilter(x => !Limited || Set<JobDevice>().Any(t => t.JobId == x.Id && Scope.Contains(t.DeviceId)));
        // What exists already is for Windows.
        b.Entity<Device>().Property(x => x.Platform).HasConversion<string>().HasDefaultValue(DevicePlatform.Windows);
        b.Entity<SavedScript>().Property(x => x.Platform).HasConversion<string>().HasDefaultValue(DevicePlatform.Windows);
        b.Entity<Job>().Property(x => x.Platform).HasConversion<string>().HasDefaultValue(DevicePlatform.Windows);
        b.Entity<User>(e =>
        {
            e.HasIndex(x => x.NormalizedUsername).IsUnique();
            e.HasIndex(x => x.DirectoryId).IsUnique();
            e.Property(x => x.Role).HasConversion<string>();
        });
        b.Entity<UserSession>().HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<EnrollmentKey>().HasIndex(x => x.KeyHash).IsUnique();
        b.Entity<Device>(e =>
        {
            e.Property(x => x.Status).HasConversion<string>();
            e.Property(x => x.InventoryJson).HasColumnType("jsonb");
            e.HasIndex(x => x.CertThumbprint).IsUnique();
            e.HasIndex(x => x.NextCertThumbprint).IsUnique();
            e.HasIndex(x => x.HardwareId);
            e.HasIndex(x => x.Hostname);
            e.HasIndex(x => x.LastSeenAt);
            e.HasIndex(x => x.RingId);
            e.HasMany(x => x.Software).WithOne().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DeviceSoftware>().HasIndex(x => x.Name);
        b.Entity<DirectorySettings>(e =>
        {
            e.ToTable("DirectorySettings", t => t.HasCheckConstraint("CK_DirectorySettings_OneRow", "\"Id\" = 1"));
            e.Property(x => x.Id).ValueGeneratedNever();
        });
        b.Entity<ServerSettings>(e =>
        {
            e.ToTable("Settings", t => t.HasCheckConstraint("CK_Settings_OneRow", "\"Id\" = 1"));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasData(new ServerSettings());
        });
        b.Entity<DirectoryComputer>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<DeviceGroup>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.RulesJson).HasColumnType("jsonb");
        });
        b.Entity<SavedScript>(e =>
        {
            e.HasIndex(x => new { x.Kind, x.Platform, x.Name }).IsUnique();
            e.Property(x => x.Kind).HasConversion<string>();
        });
        b.Entity<SoftwarePackage>(e =>
        {
            e.HasIndex(x => new { x.Platform, x.Name, x.Version }).IsUnique();
            e.Property(x => x.Platform).HasConversion<string>().HasDefaultValue(DevicePlatform.Windows);
        });
        b.Entity<Job>(e =>
        {
            e.Property(x => x.Kind).HasConversion<string>();
            e.HasIndex(x => new { x.Kind, x.CreatedAt });
            e.HasIndex(x => x.PackageId);
            e.HasIndex(x => x.AwaitingApproval).HasFilter("\"AwaitingApproval\"");
        });
        b.Entity<JobDevice>(e =>
        {
            e.HasKey(x => new { x.JobId, x.DeviceId });
            e.Property(x => x.Status).HasConversion<string>();
            e.Property(x => x.Attempt).HasDefaultValue(1);
            e.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.DeviceId, x.Status });
            // Agents and the clean-up task look only for unfinished work, which stays small while history grows.
            e.HasIndex(x => x.Status).HasFilter("\"Status\" IN ('Waiting', 'Sent', 'Running')");
        });
        b.Entity<PatchRing>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.TargetJson).HasColumnType("jsonb");
            e.Property(x => x.Restart).HasConversion<string>();
        });
        b.Entity<SystemUpdate>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<SystemUpdate>().Property(x => x.Platform).HasConversion<string>().HasDefaultValue(DevicePlatform.Windows);
        b.Entity<PatchApproval>(e =>
        {
            e.HasKey(x => new { x.UpdateId, x.RingId });
            e.HasOne<SystemUpdate>().WithMany().HasForeignKey(x => x.UpdateId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<PatchRing>().WithMany().HasForeignKey(x => x.RingId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DevicePatch>(e =>
        {
            e.HasKey(x => new { x.DeviceId, x.UpdateId });
            e.Property(x => x.State).HasConversion<string>();
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<SystemUpdate>().WithMany().HasForeignKey(x => x.UpdateId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<PortalRequest>(e =>
        {
            e.Property(x => x.State).HasConversion<string>();
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.State, x.RequestedAt });
            e.HasIndex(x => new { x.DeviceId, x.PackageId }).IsUnique().HasFilter("\"State\" = 'Waiting'");
        });
        b.Entity<Alert>(e =>
        {
            e.Property(x => x.Kind).HasConversion<string>();
            e.HasIndex(x => x.Kind).IsUnique().HasFilter("\"ClosedAt\" IS NULL");
        });
        b.Entity<DailyStat>().HasKey(x => x.Day);
        b.Entity<AuditEntry>().HasIndex(x => x.At);
    }

    public Task<ServerSettings> SettingsAsync() => Settings.SingleAsync();

    public void AddAudit(string actor, string action, string? target = null, string? detail = null, string? ip = null) =>
        Audit.Add(new AuditEntry { At = DateTimeOffset.UtcNow, Actor = actor, Action = action, Target = target, Detail = detail, Ip = ip });
}

/// <summary>Used only by the dotnet-ef tool when creating migrations; it never connects.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<BeaconDb>
{
    public BeaconDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<BeaconDb>().UseNpgsql("Host=design-time").Options);
}
