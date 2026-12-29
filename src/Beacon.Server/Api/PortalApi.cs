using System.Text.Json;
using System.Text.RegularExpressions;
using Beacon.Contracts;
using Beacon.Server.ActiveDirectory;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Portal;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

/// <param name="Groups">Active Directory groups whose members see the app. Empty: everyone who uses a matching PC.</param>
public sealed record OfferRequest(bool Offered, TargetSpec? Target, List<string>? Groups, bool Approval);
public sealed record DecisionRequest(string? Note);

/// <summary>Self-service: what is offered to whom, and people's requests. People reach it through the agent on their PC, never directly.</summary>
public static partial class PortalApi
{
    public static void Map(WebApplication app, RouteGroupBuilder api, RouteGroupBuilder operators, RouteGroupBuilder admin)
    {
        app.MapPost("/agent/portal", Portal);
        api.MapGet("/portal/requests", List);
        admin.MapPut("/software/{id:guid}/offer", Offer);
        foreach (var approve in new[] { true, false })
            operators.MapPost($"/portal/requests/{{id:guid}}/{(approve ? "approve" : "decline")}", async (Guid id, DecisionRequest request, BeaconDb db, PortalService portal, HttpContext http) =>
                await portal.DecideAsync(db, id, approve, request.Note, http.Actor(), http.ClientIp(), http.RequestAborted) is { } problem ? AdminApi.Problem(problem, 409) : Results.NoContent());
    }

    [GeneratedRegex(@"^S-1(-\d{1,15}){1,15}$")]
    private static partial Regex Sid();

    private static async Task<IResult> Portal(PortalQuery query, BeaconDb db, PortalService portal, HttpContext http)
    {
        if (await AgentApi.Authenticate(http, db) is not { Status: DeviceStatus.Active } device) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (query.UserSid is null || !Sid().IsMatch(query.UserSid)) return Results.BadRequest();
        return Results.Ok(query.PackageId is null ? await portal.ViewAsync(db, device, query.UserSid, http.RequestAborted)
            : await portal.RequestAsync(db, device, query, http.ClientIp(), http.RequestAborted));
    }

    private static async Task<IResult> List(BeaconDb db, bool all = false, int page = 1)
    {
        const int size = 50;
        var requests = db.PortalRequests.AsNoTracking().Where(r => all || r.State == PortalRequestState.Waiting);
        var ordered = all ? requests.OrderByDescending(r => r.RequestedAt) : requests.OrderBy(r => r.RequestedAt);
        return Results.Ok(new
        {
            total = await requests.CountAsync(), waiting = await db.PortalRequests.CountAsync(r => r.State == PortalRequestState.Waiting), page, pageSize = size,
            items = await ordered.Skip((Math.Clamp(page, 1, 10_000) - 1) * size).Take(size).Select(r => new
            {
                r.Id, r.DeviceId, hostname = db.Devices.Where(d => d.Id == r.DeviceId).Select(d => d.Hostname).First(), r.PackageName, r.UserName, r.Reason, state = r.State.ToString(),
                r.RequestedAt, r.DecidedAt, r.DecidedBy, r.Note, r.JobId,
                result = db.JobDevices.Where(t => t.JobId == r.JobId && t.DeviceId == r.DeviceId).Select(t => t.Status.ToString()).FirstOrDefault(),
            }).ToListAsync(),
        });
    }

    private static async Task<IResult> Offer(Guid id, OfferRequest request, BeaconDb db, DirectoryService directory, HttpContext http)
    {
        if (await db.Packages.FindAsync(id) is not { } package) return Results.NotFound();
        if (package.Platform != DevicePlatform.Windows) return AdminApi.Problem("Company Apps exists only on Windows.", 409);
        var text = "";
        if (request.Offered)
        {
            (_, text, var problem) = await Targeting.ResolveAsync(db, request.Target, DevicePlatform.Windows);
            if (problem is not null) return AdminApi.Problem(problem);
            var names = (request.Groups ?? []).Select(g => g.Trim()).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count > 20) return AdminApi.Problem("Choose at most 20 groups.");
            var known = PortalService.Groups(package).Where(g => names.Contains(g.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            var added = names.Where(n => !known.Any(g => g.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList();
            try { known.AddRange(await directory.FindGroupsAsync(db, added, http.RequestAborted)); }
            catch (DirectoryException e) { return AdminApi.Problem(e.Message); }
            package.OfferTargetJson = JsonSerializer.Serialize(request.Target);
            package.OfferGroupsJson = known.Count == 0 ? null : JsonSerializer.Serialize(known.DistinctBy(g => g.Sid));
            package.OfferApproval = request.Approval;
            if (known.Count > 0) text += $". Members of {string.Join(", ", known.Select(g => g.Name))}";
            if (request.Approval) text += ". Needs approval";
        }
        package.Offered = request.Offered; // The choices stay, for when it is offered again.
        db.AddAudit(http.Actor(), request.Offered ? "software.offered" : "software.offer-ended", SoftwareApi.Title(package), text, http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }
}
