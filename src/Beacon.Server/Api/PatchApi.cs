using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Patching;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

public sealed record RingRequest(string Name, bool Enabled, TargetSpec Target, List<int> Days, int StartMinute, int DurationMinutes, string TimeZone, RestartMode Restart, int NoticeMinutes,
    bool TurnOffAutomatic, bool AutoApprove, int? PromoteAfterDays, int? CatchUpDays, int? MaxConcurrent, int? StopAfterFailures, bool AutoApproveLinux = false);
public sealed record MoveRequest(bool Up);
public sealed record ApprovalRequest(List<Guid> UpdateIds, Guid RingId, bool Approved);
public sealed record DeclineRequest(List<Guid> UpdateIds, bool Declined);
/// <param name="ExpectedDevices">The number the person saw and confirmed.</param>
public sealed record RunRingRequest(int Hours, int ExpectedDevices);
public sealed record ScanRequest(TargetSpec Target, int ExpectedDevices);

/// <summary>Updates of Windows and Linux. Everyone can read, operators approve updates and start a ring, and only administrators change rings.</summary>
public static class PatchApi
{
    public static void Map(RouteGroupBuilder api, RouteGroupBuilder operators, RouteGroupBuilder admin)
    {
        api.MapGet("/patching/updates", ListUpdates);
        api.MapGet("/patching/updates/{id:guid}/devices", UpdateDevices);
        operators.MapPost("/patching/approvals", Approve).ForAllDevices();
        operators.MapPost("/patching/declines", Decline).ForAllDevices();
        operators.MapPost("/patching/scan", Scan);
        api.MapGet("/patching/rings", ListRings);
        admin.MapPost("/patching/rings", (RingRequest r, BeaconDb db, HttpContext http) => SaveRing(null, r, db, http));
        admin.MapPut("/patching/rings/{id:guid}", (Guid id, RingRequest r, BeaconDb db, HttpContext http) => SaveRing(id, r, db, http));
        admin.MapPost("/patching/rings/{id:guid}/move", MoveRing);
        admin.MapDelete("/patching/rings/{id:guid}", DeleteRing);
        operators.MapPost("/patching/rings/{id:guid}/run", RunRing).ForAllDevices();
        api.MapGet("/devices/{id:guid}/updates", DeviceUpdates);
    }

    /// <summary>Devices without a security or critical update that nobody has declined, approved or not.</summary>
    public static IQueryable<Device> MissingSecurity(BeaconDb db, IQueryable<Device> devices) => devices.Where(d => db.DevicePatches.Any(p => p.DeviceId == d.Id && p.State == PatchState.Missing
        && db.Updates.Any(u => u.Id == p.UpdateId && !u.Declined && !u.Optional && (u.Category == UpdateCategories.Security || u.Category == UpdateCategories.Critical))));

    private static async Task<IResult> ListUpdates(BeaconDb db, string? show, string? search, DevicePlatform? platform = null, int page = 1)
    {
        // One Linux device alone can lack more than a hundred, and people approve them together.
        var size = platform == DevicePlatform.Linux ? 200 : 50;
        var active = db.DevicePatches.Where(p => db.Devices.Any(d => d.Id == p.DeviceId && d.Status == DeviceStatus.Active));
        var query = db.Updates.AsNoTracking().Where(u => platform == null || u.Platform == platform);
        query = show switch
        {
            "declined" => query.Where(u => u.Declined),
            "all" => query.Where(u => !u.Declined),
            _ => query.Where(u => !u.Declined && active.Any(p => p.UpdateId == u.Id && p.State != PatchState.Installed)),
        };
        if (AdminApi.Like(search) is { } like) query = query.Where(u => EF.Functions.ILike(u.Title, like, "\\") || EF.Functions.ILike(u.Kb ?? "", like, "\\"));
        var total = await query.CountAsync();
        var items = await query.OrderByDescending(u => u.ReleasedAt ?? u.FirstSeenAt).ThenBy(u => u.Title).ThenBy(u => u.Id).Skip((Math.Clamp(page, 1, 100_000) - 1) * size).Take(size).ToListAsync();
        var ids = items.Select(u => u.Id).ToList();
        var counts = (await active.Where(p => ids.Contains(p.UpdateId)).GroupBy(p => new { p.UpdateId, p.State, Failed = p.Error != null })
            .Select(g => new { g.Key.UpdateId, g.Key.State, g.Key.Failed, Count = g.Count() }).ToListAsync()).ToLookup(c => c.UpdateId);
        var approvals = (await db.Approvals.AsNoTracking().Where(a => ids.Contains(a.UpdateId)).ToListAsync()).ToLookup(a => a.UpdateId);
        return Results.Ok(new
        {
            total, page, pageSize = size,
            items = items.Select(u => new
            {
                u.Id, u.Platform, u.Title, u.Kb, u.Category, u.Severity, u.SizeBytes, u.ReleasedAt, u.FirstSeenAt, u.Optional, u.Declined,
                missing = counts[u.Id].Where(c => c.State == PatchState.Missing).Sum(c => c.Count), restart = counts[u.Id].Where(c => c.State == PatchState.RestartNeeded).Sum(c => c.Count),
                installed = counts[u.Id].Where(c => c.State == PatchState.Installed).Sum(c => c.Count), failed = counts[u.Id].Where(c => c.Failed).Sum(c => c.Count),
                approvals = approvals[u.Id].Select(a => new { a.RingId, a.At, a.By }),
            }),
        });
    }

    private static async Task<IResult> UpdateDevices(Guid id, BeaconDb db) => Results.Ok(await
        (from p in db.DevicePatches.AsNoTracking()
         where p.UpdateId == id
         join d in db.Devices on p.DeviceId equals d.Id
         where d.Status == DeviceStatus.Active
         orderby p.Error == null, p.State, d.Hostname
         select new { deviceId = d.Id, d.Hostname, p.State, p.Error, p.InstalledAt, d.RingId }).Take(2000).ToListAsync());

    private static async Task<IResult> DeviceUpdates(Guid id, BeaconDb db)
    {
        if (await db.Devices.AsNoTracking().Where(d => d.Id == id).Select(d => new { d.PatchScanAt, d.PatchError, d.RestartPending, d.PatchManager, d.UpdateServer, d.ManageUpdates, d.RingId }).SingleOrDefaultAsync() is not { } device) return Results.NotFound();
        var updates = await (from p in db.DevicePatches.AsNoTracking()
                             where p.DeviceId == id
                             join u in db.Updates on p.UpdateId equals u.Id
                             orderby p.State, u.ReleasedAt descending
                             select new { u.Id, u.Title, u.Category, u.Optional, u.Declined, p.State, p.Error, p.InstalledAt, approved = db.Approvals.Any(a => a.UpdateId == u.Id && a.RingId == device.RingId) }).ToListAsync();
        return Results.Ok(new { device.PatchScanAt, device.PatchError, device.RestartPending, device.PatchManager, device.UpdateServer, device.ManageUpdates,
            ring = await db.Rings.Where(r => r.Id == device.RingId).Select(r => r.Name).SingleOrDefaultAsync(), updates });
    }

    private static async Task<IResult> Approve(ApprovalRequest request, BeaconDb db, HttpContext http)
    {
        if (request.UpdateIds is not { Count: > 0 and <= 500 }) return AdminApi.Problem("Choose between 1 and 500 updates.");
        if (await db.Rings.FindAsync(request.RingId) is not { } ring) return AdminApi.Problem("That ring no longer exists.", 404);
        var updates = await db.Updates.Where(u => request.UpdateIds.Contains(u.Id)).ToListAsync();
        if (request.Approved && updates.Any(u => u.Declined)) return AdminApi.Problem("A declined update cannot be approved. Restore it first.", 409);
        var existing = await db.Approvals.Where(a => a.RingId == ring.Id && request.UpdateIds.Contains(a.UpdateId)).ToListAsync();
        foreach (var update in updates)
        {
            var approval = existing.SingleOrDefault(a => a.UpdateId == update.Id);
            if (request.Approved == approval is not null) continue;
            if (approval is null) db.Approvals.Add(new PatchApproval { UpdateId = update.Id, RingId = ring.Id, At = DateTimeOffset.UtcNow, By = http.Actor() });
            else db.Approvals.Remove(approval);
            db.AddAudit(http.Actor(), request.Approved ? "update.approved" : "update.approval-removed", update.Title, $"For {ring.Name}", http.ClientIp());
        }
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Decline(DeclineRequest request, BeaconDb db, HttpContext http)
    {
        if (request.UpdateIds is not { Count: > 0 and <= 500 }) return AdminApi.Problem("Choose between 1 and 500 updates.");
        foreach (var update in await db.Updates.Where(u => request.UpdateIds.Contains(u.Id) && u.Declined != request.Declined).ToListAsync())
        {
            update.Declined = request.Declined;
            // Restoring it must not bring old approvals back unnoticed.
            if (request.Declined) db.Approvals.RemoveRange(db.Approvals.Where(a => a.UpdateId == update.Id));
            db.AddAudit(http.Actor(), request.Declined ? "update.declined" : "update.restored", update.Title, ip: http.ClientIp());
        }
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    // ---- Rings ----

    private static async Task<IResult> ListRings(BeaconDb db)
    {
        var now = DateTimeOffset.UtcNow;
        var result = new List<object>();
        foreach (var r in await db.Rings.AsNoTracking().OrderBy(r => r.Position).ThenBy(r => r.Id).ToListAsync())
        {
            var target = JsonSerializer.Deserialize<TargetSpec>(r.TargetJson);
            var (_, text, problem) = await Targeting.ResolveAsync(db, target, null);
            var usable = PatchService.Usable(db, r.Id);
            var approvedIds = await db.Approvals.Where(a => a.RingId == r.Id && db.Updates.Any(u => u.Id == a.UpdateId && !u.Declined)).Select(a => a.UpdateId).ToListAsync();
            var approved = db.DevicePatches.Where(p => approvedIds.Contains(p.UpdateId) && usable.Any(d => d.Id == p.DeviceId));
            var agents = await usable.Select(d => new { d.AgentVersion, d.Platform }).ToListAsync();
            result.Add(new
            {
                r.Id, r.Name, r.Enabled, target, targetText = problem ?? text, r.Days, r.StartMinute, r.DurationMinutes, r.TimeZone, r.Restart, r.NoticeMinutes, r.TurnOffAutomatic, r.AutoApprove, r.AutoApproveLinux,
                r.PromoteAfterDays, r.CatchUpDays, r.MaxConcurrent, r.StopAfterFailures, r.UpdatedAt, r.UpdatedBy,
                devices = await db.Devices.CountAsync(d => d.RingId == r.Id && d.Status == DeviceStatus.Active),
                linux = await db.Devices.CountAsync(d => d.RingId == r.Id && d.Status == DeviceStatus.Active && d.Platform == DevicePlatform.Linux),
                otherManager = await db.Devices.CountAsync(d => d.RingId == r.Id && d.Status == DeviceStatus.Active && d.PatchManager != null),
                outdated = agents.Count(a => !JobService.Supports(a.AgentVersion, JobKind.Patching, a.Platform)),
                missing = await approved.Where(p => p.State == PatchState.Missing).Select(p => p.DeviceId).Distinct().CountAsync(),
                failed = await approved.Where(p => p.Error != null).Select(p => p.DeviceId).Distinct().CountAsync(),
                restartPending = await usable.CountAsync(d => d.RestartPending),
                due = await PatchService.CountDueAsync(db, r, now),
                windowEnds = r.Enabled ? PatchWindow.Current(r, now)?.End : null, nextWindow = r.Enabled ? PatchWindow.Next(r, now) : null,
            });
        }
        return Results.Ok(result);
    }

    private static async Task<IResult> SaveRing(Guid? id, RingRequest r, BeaconDb db, HttpContext http)
    {
        if (AgentApi.Clean(r.Name, 100) is not { } name) return AdminApi.Problem("Enter a name.");
        var (_, text, problem) = await Targeting.ResolveAsync(db, r.Target, null);
        if (problem is not null) return AdminApi.Problem(problem);
        if (r.Days is not { Count: > 0 } || r.Days.Any(d => d is < 0 or > 6)) return AdminApi.Problem("Choose at least one day for the maintenance window.");
        if (r.StartMinute is < 0 or > 1439 || r.DurationMinutes is < 60 or > 1440) return AdminApi.Problem("The maintenance window must last between 1 and 24 hours.");
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(r.TimeZone ?? "", out _)) return AdminApi.Problem("The server does not know this time zone.");
        if (!Enum.IsDefined(r.Restart) || r.NoticeMinutes is < 1 or > 240) return AdminApi.Problem("The warning before a restart must be between 1 minute and 4 hours.");
        if (r.PromoteAfterDays is < 1 or > 90 || r.CatchUpDays is < 1 or > 90) return AdminApi.Problem("Choose between 1 and 90 days.");
        if (r.MaxConcurrent is < 1 or > 10_000 || r.StopAfterFailures is < 1 or > 10_000) return AdminApi.Problem("Limits must be between 1 and 10,000.");
        if (await db.Rings.AnyAsync(x => x.Id != id && x.Name.ToLower() == name.ToLower())) return AdminApi.Problem("Another ring has this name.", 409);
        var ring = id is null ? null : await db.Rings.FindAsync(id);
        if (id is not null && ring is null) return Results.NotFound();
        var now = DateTimeOffset.UtcNow;
        if (ring is null) db.Rings.Add(ring = new PatchRing { Name = name, TargetJson = "", TimeZone = "", Position = (await db.Rings.MaxAsync(x => (int?)x.Position) ?? 0) + 1 });
        (ring.Name, ring.Enabled, ring.TargetJson, ring.TimeZone) = (name, r.Enabled, JsonSerializer.Serialize(r.Target), r.TimeZone!);
        (ring.Days, ring.StartMinute, ring.DurationMinutes) = ([.. r.Days.Distinct().Order()], r.StartMinute, r.DurationMinutes);
        (ring.Restart, ring.NoticeMinutes, ring.TurnOffAutomatic, ring.AutoApprove, ring.AutoApproveLinux) = (r.Restart, r.NoticeMinutes, r.TurnOffAutomatic, r.AutoApprove, r.AutoApproveLinux);
        (ring.PromoteAfterDays, ring.CatchUpDays, ring.MaxConcurrent, ring.StopAfterFailures) = (r.PromoteAfterDays, r.CatchUpDays, r.MaxConcurrent, r.StopAfterFailures);
        (ring.UpdatedAt, ring.UpdatedBy) = (now, http.Actor());
        // Saving inside a window must not start installations at once. "Install now" is there for that.
        ring.LastWindowAt = PatchWindow.Current(ring, now)?.Start;
        db.AddAudit(http.Actor(), id is null ? "ring.created" : "ring.updated", name, $"{text}{(r.Enabled ? "" : ". Paused")}", http.ClientIp());
        await db.SaveChangesAsync();
        await AssignAsync(db);
        return Results.Ok(new { ring.Id });
    }

    private static async Task AssignAsync(BeaconDb db) =>
        await PatchService.AssignAsync(db, await db.Rings.AsNoTracking().OrderBy(r => r.Position).ThenBy(r => r.Id).ToListAsync(), default);

    private static async Task<IResult> MoveRing(Guid id, MoveRequest request, BeaconDb db, HttpContext http)
    {
        var rings = await db.Rings.OrderBy(r => r.Position).ThenBy(r => r.Id).ToListAsync();
        var index = rings.FindIndex(r => r.Id == id);
        if (index < 0) return Results.NotFound();
        var other = index + (request.Up ? -1 : 1);
        if (other < 0 || other >= rings.Count) return Results.NoContent();
        (rings[index], rings[other]) = (rings[other], rings[index]);
        for (var i = 0; i < rings.Count; i++) rings[i].Position = i + 1;
        db.AddAudit(http.Actor(), "ring.updated", rings[other].Name, $"Moved to place {other + 1}", http.ClientIp());
        await db.SaveChangesAsync();
        await AssignAsync(db);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteRing(Guid id, BeaconDb db, HttpContext http)
    {
        if (await db.Rings.FindAsync(id) is not { } ring) return Results.NotFound();
        db.Rings.Remove(ring);
        db.AddAudit(http.Actor(), "ring.deleted", ring.Name, ip: http.ClientIp());
        await db.SaveChangesAsync();
        await AssignAsync(db);
        return Results.NoContent();
    }

    private static async Task<IResult> RunRing(Guid id, RunRingRequest request, BeaconDb db, PatchService patching, HttpContext http)
    {
        if (await db.Rings.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id) is not { } ring) return Results.NotFound();
        if (request.Hours is < 1 or > 24) return AdminApi.Problem("Choose between 1 and 24 hours.");
        var now = DateTimeOffset.UtcNow;
        await AssignAsync(db);
        var due = await PatchService.CountDueAsync(db, ring, now);
        if (due == 0) return AdminApi.Problem("No device in this ring has anything to install, or it is already doing so.", 409);
        if (due != request.ExpectedDevices) return AdminApi.Problem($"This now affects {due:N0} devices instead of {request.ExpectedDevices:N0}. Check it and confirm again.", 409);
        return await patching.StartAsync(db, ring, now.AddHours(request.Hours), ring.Restart, $"Updates for {ring.Name}", http.Actor(), due, now, null, http.RequestAborted, http.ClientIp()) is { Count: > 0 } started
            ? Results.Ok(new { id = started[0], jobs = started.Count }) : AdminApi.Problem("The devices have changed. Check them and confirm again.", 409);
    }

    /// <summary>Asks devices to look for updates now instead of within six hours.</summary>
    private static async Task<IResult> Scan(ScanRequest request, BeaconDb db, JobService jobs, HttpContext http)
    {
        var (found, text, problem) = await Targeting.ResolveAsync(db, request.Target, null);
        if (problem is not null) return AdminApi.Problem(problem);
        var devices = await found!.Select(d => new { d.Id, d.Hostname, d.Platform }).ToListAsync();
        if (devices.Count == 0) return AdminApi.Problem("No active devices match.", 409);
        if (devices.Count != request.ExpectedDevices) return AdminApi.Problem($"The selection now matches {devices.Count:N0} devices instead of {request.ExpectedDevices:N0}. Check it and confirm again.", 409);
        var now = DateTimeOffset.UtcNow;
        var until = DateTimeOffset.FromUnixTimeSeconds(now.AddHours(8).ToUnixTimeSeconds());
        db.AddAudit(http.Actor(), "patching.scan", "Check for updates", $"{devices.Count:N0} {(devices.Count == 1 ? "device" : "devices")}. {text}", http.ClientIp());
        var systems = devices.GroupBy(d => d.Platform).OrderBy(g => g.Key).ToList();
        var started = new List<Guid>();
        foreach (var system in systems)
        {
            var job = PatchService.Create(systems.Count > 1 ? $"Check for updates, {system.Key}" : "Check for updates", text, http.Actor(), now, until, new PatchOrder([], RestartMode.Never, 1, until), system.Key);
            await jobs.CreateAsync(db, job, [.. system.Select(d => (d.Id, d.Hostname))], http.RequestAborted);
            started.Add(job.Id);
        }
        return Results.Ok(new { id = started[0], jobs = started.Count });
    }
}
