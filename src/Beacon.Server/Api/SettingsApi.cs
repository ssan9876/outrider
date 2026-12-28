using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

public sealed record SettingsRequest(int? JobHistoryDays, int? AuditDays, int? ApprovalDevices);

/// <summary>Settings that administrators change in the console, and jobs that wait for a second administrator.</summary>
public static class SettingsApi
{
    public static void Map(RouteGroupBuilder api, RouteGroupBuilder admin)
    {
        admin.MapGet("/settings", async (BeaconDb db) => await db.SettingsAsync());
        admin.MapPut("/settings", Save);
        api.MapGet("/approvals", ListWaiting);
        admin.MapPost("/jobs/{id:guid}/approve", Approve);
    }

    private static async Task<IResult> Save(SettingsRequest request, BeaconDb db, HttpContext http)
    {
        if (request.JobHistoryDays is < 7 or > 3650) return AdminApi.Problem("Keep results between 7 and 3,650 days.");
        if (request.AuditDays is < 365 or > 3650) return AdminApi.Problem("Keep the audit log between 365 and 3,650 days.");
        if (request.ApprovalDevices is < 1 or > 100_000) return AdminApi.Problem("Choose between 1 and 100,000 devices.");
        if (request.ApprovalDevices is not null && await db.Users.CountAsync(u => !u.Disabled && u.Role == UserRole.Administrator) < 2)
            return AdminApi.Problem("This needs a second administrator who can approve. Add one first.", 409);
        var settings = await db.SettingsAsync();
        var changes = new List<string>();
        void Note(string name, int? before, int? after) { if (before != after) changes.Add($"{name}: {before?.ToString() ?? "off"} to {after?.ToString() ?? "off"}"); }
        Note("Days to keep results", settings.JobHistoryDays, request.JobHistoryDays);
        Note("Days to keep the audit log", settings.AuditDays, request.AuditDays);
        Note("Devices that need a second approval", settings.ApprovalDevices, request.ApprovalDevices);
        (settings.JobHistoryDays, settings.AuditDays, settings.ApprovalDevices) = (request.JobHistoryDays, request.AuditDays, request.ApprovalDevices);
        if (changes.Count > 0) db.AddAudit(http.Actor(), "settings.updated", "Settings", string.Join(". ", changes), http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> ListWaiting(BeaconDb db) => Results.Ok(await JobService.AwaitingApproval(db, DateTimeOffset.UtcNow).OrderBy(j => j.CreatedAt)
        .Select(j => new { j.Id, j.Kind, j.Name, j.TargetText, j.CreatedAt, j.CreatedBy, j.StartsAt, j.ExpiresAt, ongoing = j.TargetJson != null, devices = db.JobDevices.Count(t => t.JobId == j.Id) }).ToListAsync());

    private static async Task<IResult> Approve(Guid id, BeaconDb db, JobService jobs, HttpContext http) =>
        await jobs.ApproveAsync(db, id, http.Actor(), http.ClientIp(), http.RequestAborted) is { } problem ? AdminApi.Problem(problem, 409) : Results.NoContent();
}
