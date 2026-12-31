using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Agents;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Patching;
using Beacon.Server.Security;
using Beacon.Server.Software;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

public static class AgentApi
{
    public static string HashKey(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static void Map(WebApplication app)
    {
        app.MapPost("/agent/enroll", Enroll).RequireRateLimiting("enroll");
        app.MapPost("/agent/checkin", CheckIn);
        app.MapGet("/agent/ping", async (BeaconDb db, HttpContext http) => await Authenticate(http, db) is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.NoContent());
        app.MapGet("/agent/update/{architecture}", UpdateFile);
        app.MapPost("/agent/inventory", ReceiveInventory);
        app.MapPost("/agent/patches", ReceivePatches);
        app.MapPost("/agent/renew", Renew);
        app.MapPost("/agent/work", Work);
        app.MapPost("/agent/jobs/{id:guid}/started", JobStarted);
        app.MapPost("/agent/jobs/{id:guid}/progress", JobProgress);
        app.MapPost("/agent/jobs/{id:guid}/result", JobFinished);
        app.MapGet("/agent/jobs/{id:guid}/file", JobFile);
    }

    private static async Task<IResult> Enroll(EnrollRequest request, BeaconDb db, CertificateAuthority ca, HttpContext http)
    {
        var ip = http.ClientIp();
        var hostname = Clean(request.Hostname, 255);
        if (string.IsNullOrWhiteSpace(hostname) || string.IsNullOrEmpty(request.EnrollmentKey) || string.IsNullOrEmpty(request.CsrPem))
            return Results.BadRequest();

        var now = DateTimeOffset.UtcNow;
        var hash = HashKey(request.EnrollmentKey);
        await using var tx = await db.Database.BeginTransactionAsync();
        // One conditional update, so simultaneous enrollments cannot exceed the limit.
        var claimed = await db.EnrollmentKeys
            .Where(k => k.KeyHash == hash && k.RevokedAt == null && (k.ExpiresAt == null || k.ExpiresAt > now) && (k.MaxUses == null || k.UseCount < k.MaxUses))
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.UseCount, k => k.UseCount + 1));
        if (claimed == 0)
        {
            db.AddAudit("agent", "device.enroll-rejected", hostname, "Enrollment key is invalid, expired, revoked or used up", ip);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var key = await db.EnrollmentKeys.AsNoTracking().SingleAsync(k => k.KeyHash == hash);
        var id = Guid.CreateVersion7();
        string pem, thumbprint;
        try
        {
            using var cert = ca.IssueDeviceCertificate(request.CsrPem, id);
            pem = cert.ExportCertificatePem();
            thumbprint = Thumbprint(cert);
        }
        catch (CryptographicException) { return Results.BadRequest(); }

        db.Devices.Add(new Device
        {
            Id = id,
            Hostname = hostname,
            Platform = PlatformOf(request.Platform),
            HardwareId = Clean(request.HardwareId, 200),
            OsName = Clean(request.OsName, 200),
            AgentVersion = Clean(request.AgentVersion, 50) ?? "",
            Status = key.RequireApproval ? DeviceStatus.Pending : DeviceStatus.Active,
            CertThumbprint = thumbprint,
            Tags = key.Tags,
            EnrolledWith = key.Name,
            ApproveFromDirectory = key.ApproveFromDirectory,
            EnrolledAt = now,
            LastIp = ip,
        });
        db.AddAudit("agent", "device.enrolled", hostname,
            $"Key \"{key.Name}\"{(key.RequireApproval ? ", waiting for approval" : "")}", ip);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Results.Ok(new EnrollResponse(id, pem));
    }

    /// <summary>Windows agents do not send it.</summary>
    private static DevicePlatform PlatformOf(string? name) => name == nameof(DevicePlatform.Linux) ? DevicePlatform.Linux : DevicePlatform.Windows;

    private static async Task<IResult> CheckIn(CheckInRequest request, BeaconDb db, ServerOptions options, AgentRollout agents, HttpContext http)
    {
        var device = await Authenticate(http, db);
        if (device is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        device.LastSeenAt = DateTimeOffset.UtcNow;
        device.LastIp = http.ClientIp();
        device.Platform = PlatformOf(request.Platform);
        device.Hostname = Clean(request.Hostname, 255) ?? device.Hostname;
        device.AgentVersion = Clean(request.AgentVersion, 50) ?? "";
        device.BootTime = request.BootTime?.ToUniversalTime();
        device.LoggedOnUser = Clean(request.LoggedOnUser, 255);
        device.Domain = Clean(request.Domain, 255) ?? device.Domain;
        var update = await agents.CheckInAsync(db, device, request, http.ClientIp(), DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        var active = device.Status == DeviceStatus.Active;
        return Results.Ok(new CheckInResponse(active ? AgentStates.Active : AgentStates.Pending, options.CheckInSeconds,
            active && (device.InventoryHash is null || device.InventoryHash != request.InventoryHash), device.Id, active && device.ManageUpdates, update));
    }

    /// <summary>The installer of the current agent. It shares the limits of other downloads.</summary>
    private static async Task<IResult> UpdateFile(string architecture, BeaconDb db, AgentRollout agents, SoftwareFiles files, HttpContext http)
    {
        if (await Authenticate(http, db) is not { Status: DeviceStatus.Active }) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!AgentRollout.Architectures.Contains(architecture) || !File.Exists(agents.Path(architecture))) return Results.NotFound();
        if (files.OpenPathForDevice(agents.Path(architecture)) is { } stream) return Results.Stream(stream, "application/octet-stream", enableRangeProcessing: true);
        http.Response.Headers.RetryAfter = "20";
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> ReceiveInventory(InventoryReport report, BeaconDb db, HttpContext http)
    {
        var device = await Authenticate(http, db);
        if (device is not { Status: DeviceStatus.Active }) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var i = report.Inventory;
        device.OsName = Clean(i.OsName, 200);
        device.OsVersion = Clean(i.OsVersion, 100);
        device.OsBuild = Clean(i.OsBuild, 100);
        device.Architecture = Clean(i.Architecture, 50);
        device.Domain = Clean(i.Domain, 255);
        device.Manufacturer = Clean(i.Manufacturer, 200);
        device.Model = Clean(i.Model, 200);
        device.SerialNumber = Clean(i.SerialNumber, 200);
        var disks = i.Disks.Where(d => d.SizeBytes > 0).Take(100)
            .Select(d => new DiskInfo(Clean(d.Name, 100) ?? "", Clean(d.Label, 100), Clean(d.FileSystem, 50), d.SizeBytes, d.FreeBytes)).ToList();
        device.LowestDiskFreePercent = disks.Count == 0 ? null : disks.Min(d => 100.0 * d.FreeBytes / d.SizeBytes);
        device.InventoryJson = JsonSerializer.Serialize(new Inventory
        {
            BiosVersion = Clean(i.BiosVersion, 200),
            Cpu = Clean(i.Cpu, 200),
            CpuCores = i.CpuCores,
            MemoryBytes = i.MemoryBytes,
            Disks = disks,
            Networks = [.. i.Networks.Take(100).Select(n => new NetworkInfo(Clean(n.Name, 200) ?? "", Clean(n.MacAddress, 50),
                [.. n.Addresses.Take(50).Select(a => Clean(a, 100) ?? "")]))],
            Patches = [.. i.Patches.Take(5000).Select(p => new PatchInfo(Clean(p.Id, 50) ?? "", Clean(p.Description, 200), Clean(p.InstalledOn, 50)))],
        }, JsonSerializerOptions.Web);
        device.InventoryHash = Clean(report.Hash, 128);
        device.InventoryAt = DateTimeOffset.UtcNow;

        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Software.Where(s => s.DeviceId == device.Id).ExecuteDeleteAsync();
        db.Software.AddRange(i.Software.Where(s => !string.IsNullOrWhiteSpace(s.Name)).Take(5000).Select(s => new DeviceSoftware
        {
            DeviceId = device.Id,
            Name = Clean(s.Name, 500)!,
            Version = Clean(s.Version, 200),
            Publisher = Clean(s.Publisher, 300),
            InstallDate = Clean(s.InstallDate, 50),
        }));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> ReceivePatches(PatchReport report, BeaconDb db, HttpContext http)
    {
        if (await Authenticate(http, db) is not { Status: DeviceStatus.Active } device) return Results.StatusCode(StatusCodes.Status403Forbidden);
        await PatchService.ReportAsync(db, device, report);
        return Results.NoContent();
    }

    private static async Task<IResult> Renew(RenewRequest request, BeaconDb db, CertificateAuthority ca, HttpContext http)
    {
        var device = await Authenticate(http, db);
        if (device is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        try
        {
            using var cert = ca.IssueDeviceCertificate(request.CsrPem, device.Id);
            device.NextCertThumbprint = Thumbprint(cert);
            db.AddAudit("agent", "device.certificate-renewed", device.Hostname, ip: http.ClientIp());
            await db.SaveChangesAsync();
            return Results.Ok(new RenewResponse(cert.ExportCertificatePem()));
        }
        catch (CryptographicException) { return Results.BadRequest(); }
    }

    /// <summary>
    /// The agent's live connection: the request stays open until there is work or the time is up, then the agent asks again.
    /// A server restart or network fault only means that the agent has to ask once more.
    /// </summary>
    private static async Task<IResult> Work(BeaconDb db, JobService jobs, IHostApplicationLifetime app, HttpContext http)
    {
        if (await Authenticate(http, db) is not { Status: DeviceStatus.Active } device) return Results.StatusCode(StatusCodes.Status403Forbidden);
        await db.SaveChangesAsync(); // Authenticate may have switched to a renewed certificate.
        var id = device.Id;
        db.ChangeTracker.Clear();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, app.ApplicationStopping);
        try { return Results.Ok(await jobs.WaitForWorkAsync(db, id, stop.Token)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Results.Ok(new WorkResponse([])); }
    }

    /// <summary>409 tells the agent not to run it, because the job was cancelled in the meantime.</summary>
    private static async Task<IResult> JobStarted(Guid id, BeaconDb db, JobService jobs, HttpContext http)
    {
        if (await Authenticate(http, db) is not { Status: DeviceStatus.Active } device) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return await jobs.StartedAsync(db, id, device.Id) ? Results.NoContent() : Results.StatusCode(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> JobFinished(Guid id, JobResult result, BeaconDb db, JobService jobs, HttpContext http, int attempt = 1)
    {
        if (await Authenticate(http, db) is not { Status: DeviceStatus.Active } device) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return await jobs.FinishedAsync(db, id, device.Id, result, attempt) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> JobProgress(Guid id, ProgressReport progress, BeaconDb db, HttpContext http)
    {
        if (await Authenticate(http, db) is not { Status: DeviceStatus.Active } device) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return await JobService.ProgressAsync(db, id, device.Id, progress) ? Results.NoContent() : Results.StatusCode(StatusCodes.Status409Conflict);
    }

    /// <summary>
    /// The installer of a deployment, only for devices that are carrying it out. 503 means that other devices are downloading.
    /// The agent can ask for the rest of a file, so an interrupted download continues where it stopped.
    /// </summary>
    private static async Task<IResult> JobFile(Guid id, BeaconDb db, SoftwareFiles files, HttpContext http)
    {
        if (await Authenticate(http, db) is not { Status: DeviceStatus.Active } device) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var deviceId = device.Id;
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id && j.Software != null && db.JobDevices.Any(t => t.JobId == id && t.DeviceId == deviceId
            && (t.Status == JobDeviceStatus.Sent || t.Status == JobDeviceStatus.Running || t.Status == JobDeviceStatus.NoResult)));
        if (job is null || SoftwareOrder.Parse(job.Software!).Sha256 is not { } hash || !files.Exists(hash)) return Results.NotFound();
        if (job.EndedAt is not null) return Results.StatusCode(StatusCodes.Status409Conflict);
        if (files.OpenForDevice(hash) is not { } stream)
        {
            http.Response.Headers.RetryAfter = "20";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        return Results.Stream(stream, "application/octet-stream", enableRangeProcessing: true);
    }

    /// <summary>
    /// Runs before anything of the request is read, so that only known devices can make the server work through a large message.
    /// Enrolling is open to everyone, but limited in number and size.
    /// </summary>
    public static async Task Guard(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Path.StartsWithSegments("/agent"))
        {
            if (http.Request.Path.Equals("/agent/enroll", StringComparison.OrdinalIgnoreCase))
                http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 64 * 1024;
            else if (await Authenticate(http, http.RequestServices.GetRequiredService<BeaconDb>()) is not { } device)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            else http.Items[typeof(Device)] = device;
        }
        await next(http);
    }

    /// <summary>
    /// The TLS layer has already checked that our CA issued the certificate. This maps it to a device and
    /// enforces revocation on every request.
    /// </summary>
    internal static async Task<Device?> Authenticate(HttpContext http, BeaconDb db)
    {
        if (http.Items[typeof(Device)] is Device known) return known; // By Guard, for this request.
        if (http.Connection.ClientCertificate is not { } cert) return null;
        var thumbprint = Thumbprint(cert);
        var device = await db.Devices.SingleOrDefaultAsync(d => d.CertThumbprint == thumbprint || d.NextCertThumbprint == thumbprint);
        if (device is null || device.Status == DeviceStatus.Revoked) return null;
        if (device.NextCertThumbprint == thumbprint)
        {
            device.CertThumbprint = thumbprint;
            device.NextCertThumbprint = null;
        }
        return device;
    }

    private static string Thumbprint(System.Security.Cryptography.X509Certificates.X509Certificate2 cert) =>
        cert.GetCertHashString(HashAlgorithmName.SHA256);

    /// <summary>Device-supplied text is untrusted: PostgreSQL rejects NUL characters, and lengths need a limit.</summary>
    public static string? Clean(string? value, int max)
    {
        value = value?.Replace("\0", "").Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length <= max) return value;
        // Half of a two-part character, such as an emoji, cannot be stored.
        return value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];
    }
}
