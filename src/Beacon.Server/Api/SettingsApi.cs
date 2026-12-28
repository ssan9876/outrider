using Beacon.Server.Agents;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

public sealed record SettingsRequest(int? JobHistoryDays, int? AuditDays, int? ApprovalDevices, bool AgentUpdates = false, Guid? AgentPilotGroupId = null, int AgentPilotDays = 2);

/// <summary>Settings that administrators change in the console, and jobs that wait for a second administrator.</summary>
public static class SettingsApi
{
    public static void Map(RouteGroupBuilder api, RouteGroupBuilder admin)
    {
        admin.MapGet("/settings", async (BeaconDb db) => await db.Settings.AsNoTracking().Select(s => new { s.JobHistoryDays, s.AuditDays, s.ApprovalDevices, s.AgentUpdates, s.AgentPilotGroupId, s.AgentPilotDays }).SingleAsync());
        admin.MapPut("/settings", Save);
        admin.MapGet("/agents", async (BeaconDb db, AgentRollout agents) => await agents.StatusAsync(db));
        admin.MapPost("/agents/retry", Retry);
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
        if (request.AgentPilotDays is < 0 or > 60) return AdminApi.Problem("Choose between 0 and 60 days.");
        var pilot = request.AgentPilotGroupId is { } id ? await db.Groups.FindAsync(id) : null;
        if (request.AgentPilotGroupId is not null && pilot is null) return AdminApi.Problem("That group no longer exists.");
        var settings = await db.SettingsAsync();
        var changes = new List<string>();
        void Note(string name, int? before, int? after) { if (before != after) changes.Add($"{name}: {before?.ToString() ?? "off"} to {after?.ToString() ?? "off"}"); }
        Note("Days to keep results", settings.JobHistoryDays, request.JobHistoryDays);
        Note("Days to keep the audit log", settings.AuditDays, request.AuditDays);
        Note("Devices that need a second approval", settings.ApprovalDevices, request.ApprovalDevices);
        if ((settings.AgentUpdates, settings.AgentPilotGroupId, settings.AgentPilotDays) != (request.AgentUpdates, request.AgentPilotGroupId, request.AgentPilotDays))
            changes.Add(!request.AgentUpdates ? "Agent updates: off" : pilot is null ? "Agent updates: all devices at once" : $"Agent updates: {pilot.Name} first, others after {request.AgentPilotDays} days");
        if (settings.AgentPilotGroupId != request.AgentPilotGroupId) (settings.AgentPilotVersion, settings.AgentPilotAt) = (null, null);
        (settings.AgentUpdates, settings.AgentPilotGroupId, settings.AgentPilotDays) = (request.AgentUpdates, request.AgentPilotGroupId, request.AgentPilotDays);
        (settings.JobHistoryDays, settings.AuditDays, settings.ApprovalDevices) = (request.JobHistoryDays, request.AuditDays, request.ApprovalDevices);
        if (changes.Count > 0) db.AddAudit(http.Actor(), "settings.updated", "Settings", string.Join(". ", changes), http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    /// <summary>Lets devices try again on which the agent could not be updated.</summary>
    private static async Task<IResult> Retry(BeaconDb db, HttpContext http)
    {
        var count = await db.Devices.Where(d => d.AgentUpdateError != null).ExecuteUpdateAsync(s => s.SetProperty(d => d.AgentUpdateError, (string?)null).SetProperty(d => d.AgentUpdateAt, (DateTimeOffset?)null));
        db.AddAudit(http.Actor(), "agents.retry", "Agent updates", $"{count:N0} {(count == 1 ? "device" : "devices")}", http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> ListWaiting(BeaconDb db) => Results.Ok(await JobService.AwaitingApproval(db, DateTimeOffset.UtcNow).OrderBy(j => j.CreatedAt)
        .Select(j => new { j.Id, j.Kind, j.Name, j.TargetText, j.CreatedAt, j.CreatedBy, j.StartsAt, j.ExpiresAt, ongoing = j.TargetJson != null, devices = db.JobDevices.Count(t => t.JobId == j.Id) }).ToListAsync());

    private static async Task<IResult> Approve(Guid id, BeaconDb db, JobService jobs, HttpContext http) =>
        await jobs.ApproveAsync(db, id, http.Actor(), http.ClientIp(), http.RequestAborted) is { } problem ? AdminApi.Problem(problem, 409) : Results.NoContent();
}
