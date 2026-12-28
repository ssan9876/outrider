using System.Security.Cryptography;
using Beacon.Contracts;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Security;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Agents;

/// <summary>
/// Brings agents to the version that belongs to this server. A test group can go first. The others follow after some days, and only
/// if no device of the test group had a problem.
/// </summary>
public sealed class AgentRollout(ServerOptions options, CertificateAuthority ca)
{
    /// <summary>The first agent that can replace itself.</summary>
    public static readonly Version FirstAgent = new(0, 8);
    /// <summary>This many devices update at the same time, which protects the network and limits the damage of a bad version.</summary>
    public const int AtOnce = 25;
    private static readonly TimeSpan OfferTime = TimeSpan.FromMinutes(30);
    private static readonly SemaphoreSlim Turn = new(1, 1);

    public static readonly string[] Architectures = ["x64", "arm64", "linux-x64", "linux-arm64"];
    public static bool IsLinux(string architecture) => architecture.StartsWith("linux-", StringComparison.Ordinal);
    /// <summary>An MSI for Windows. For Linux it is the program itself.</summary>
    public string Path(string architecture) => System.IO.Path.Combine(options.AgentsFolder, IsLinux(architecture) ? $"outrider-agent-{architecture}" : $"beacon-agent-{architecture}.msi");

    public string? Version => _version ??= System.IO.Path.Combine(options.AgentsFolder, "version.txt") is var file && File.Exists(file) ? File.ReadAllText(file).Trim() : null;
    private string? _version;

    private readonly Dictionary<string, (string Sha256, long Size)> _files = [];
    private (string Sha256, long Size)? Installer(string architecture)
    {
        if (!Architectures.Contains(architecture)) return null;
        lock (_files)
        {
            if (_files.TryGetValue(architecture, out var known)) return known;
            if (!File.Exists(Path(architecture))) return null;
            using var file = File.OpenRead(Path(architecture));
            return _files[architecture] = (Convert.ToHexStringLower(SHA256.HashData(file)), file.Length);
        }
    }

    /// <summary>Handles what a check-in says about the agent's version, and returns the update to install now, if any. The caller saves.</summary>
    public async Task<AgentUpdate?> CheckInAsync(BeaconDb db, Device device, CheckInRequest request, string? ip, DateTimeOffset now)
    {
        if (device.AgentUpdateVersion is { } wanted && wanted == device.AgentVersion)
        {
            db.AddAudit("agent", "device.agent-updated", device.Hostname, $"Version {wanted}", ip);
            (device.AgentUpdateVersion, device.AgentUpdateError, device.AgentUpdateAt) = (null, null, null);
        }
        if (request.UpdateFailure is { } failure && failure.Version == device.AgentUpdateVersion && device.AgentUpdateError is null)
        {
            device.AgentUpdateError = Api.AgentApi.Clean(failure.Error, 500) ?? "It failed.";
            db.AddAudit("agent", "device.agent-update-failed", device.Hostname, $"Version {failure.Version}. {device.AgentUpdateError}", ip);
        }
        if (Version is not { } version || device.Status != DeviceStatus.Active || !System.Version.TryParse(version, out var newest)) return null;
        var settings = await db.Settings.AsNoTracking().SingleAsync();
        if (!settings.AgentUpdates) return null;
        var pilot = settings.AgentPilotGroupId is { } id && await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id) is { } group ? Targeting.InGroup(db, db.Devices.AsNoTracking(), group) : null;
        var first = settings.AgentPilotGroupId is null || (pilot is not null && await pilot.AnyAsync(d => d.Id == device.Id));
        if (JobService.AgentIs(device.AgentVersion, newest))
        {
            // The first one of the test group starts the waiting time.
            if (first && settings.AgentPilotGroupId is not null && settings.AgentPilotVersion != version)
                await db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.AgentPilotVersion, version).SetProperty(x => x.AgentPilotAt, now));
            return null;
        }
        if (!JobService.AgentIs(device.AgentVersion, FirstAgent) || request.Architecture is not { } architecture || Installer(architecture) is not { } file) return null;
        if (device.AgentUpdateVersion == version && device.AgentUpdateError is not null) return null; // Not again until someone asks for it.
        if (!first && !(settings.AgentPilotVersion == version && settings.AgentPilotAt?.AddDays(settings.AgentPilotDays) <= now
            && pilot is not null && !await pilot.AnyAsync(d => d.AgentUpdateVersion == version && d.AgentUpdateError != null))) return null;
        if (await db.JobDevices.AnyAsync(t => t.DeviceId == device.Id && t.Status == JobDeviceStatus.Running)) return null;
        if (device.AgentUpdateVersion != version || !(device.AgentUpdateAt > now - OfferTime))
        {
            await Turn.WaitAsync();
            try
            {
                var since = now - OfferTime;
                if (await db.Devices.CountAsync(d => d.AgentUpdateVersion == version && d.AgentUpdateError == null && d.AgentUpdateAt > since) >= AtOnce) return null;
                (device.AgentUpdateVersion, device.AgentUpdateError, device.AgentUpdateAt) = (version, null, now); // An error of an earlier version no longer counts.
                await db.SaveChangesAsync();
            }
            finally { Turn.Release(); }
        }
        var (key, pem) = ca.JobSigner();
        using (key)
            return new AgentUpdate(version, architecture, file.Sha256, file.Size,
                Convert.ToBase64String(key.SignData(AgentUpdate.SignedBytes(version, architecture, file.Sha256, file.Size), HashAlgorithmName.SHA256)), pem);
    }

    public async Task<object> StatusAsync(BeaconDb db)
    {
        var active = db.Devices.AsNoTracking().Where(d => d.Status == DeviceStatus.Active);
        var agents = await active.Select(d => new { d.AgentVersion, d.AgentUpdateVersion, d.AgentUpdateError, d.AgentUpdateAt }).ToListAsync();
        System.Version.TryParse(Version, out var newest);
        var behind = agents.Where(a => newest is not null && !JobService.AgentIs(a.AgentVersion, newest)).ToList();
        var since = DateTimeOffset.UtcNow - OfferTime;
        return new
        {
            version = Version, total = agents.Count, current = agents.Count - behind.Count,
            manual = behind.Count(a => !JobService.AgentIs(a.AgentVersion, FirstAgent)),
            updating = behind.Count(a => a.AgentUpdateVersion == Version && a.AgentUpdateError is null && a.AgentUpdateAt > since),
            failed = await active.Where(d => d.AgentUpdateError != null).OrderBy(d => d.Hostname).Take(100).Select(d => new { d.Id, d.Hostname, error = d.AgentUpdateError, version = d.AgentUpdateVersion }).ToListAsync(),
        };
    }
}
