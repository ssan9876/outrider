using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Beacon.Server.Data;

public sealed class BeaconDb(DbContextOptions<BeaconDb> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<EnrollmentKey> EnrollmentKeys => Set<EnrollmentKey>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<DeviceSoftware> Software => Set<DeviceSoftware>();
    public DbSet<DirectorySettings> Directory => Set<DirectorySettings>();
    public DbSet<DirectoryComputer> DirectoryComputers => Set<DirectoryComputer>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.HasIndex(x => x.NormalizedUsername).IsUnique();
            e.HasIndex(x => x.DirectoryId).IsUnique();
            e.Property(x => x.Role).HasConversion<string>();
        });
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
            e.HasMany(x => x.Software).WithOne().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DeviceSoftware>().HasIndex(x => x.Name);
        b.Entity<DirectorySettings>(e =>
        {
            e.ToTable("DirectorySettings", t => t.HasCheckConstraint("CK_DirectorySettings_OneRow", "\"Id\" = 1"));
            e.Property(x => x.Id).ValueGeneratedNever();
        });
        b.Entity<DirectoryComputer>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<AuditEntry>().HasIndex(x => x.At);
    }

    public void AddAudit(string actor, string action, string? target = null, string? detail = null, string? ip = null) =>
        Audit.Add(new AuditEntry { At = DateTimeOffset.UtcNow, Actor = actor, Action = action, Target = target, Detail = detail, Ip = ip });
}

/// <summary>Used only by the dotnet-ef tool when creating migrations; it never connects.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<BeaconDb>
{
    public BeaconDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<BeaconDb>().UseNpgsql("Host=design-time").Options);
}
