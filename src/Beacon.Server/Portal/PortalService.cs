using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.ActiveDirectory;
using Beacon.Server.Api;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Software;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Portal;

/// <summary>An Active Directory group whose members may see an app. The SID counts; the name is for people.</summary>
public sealed record OfferGroup(string Sid, string Name);

/// <summary>
/// Decides which apps a person sees on a PC, and starts what they ask for. The device vouches for the person, so a device that
/// was taken over could name someone else. That is why everything here only ever affects the device that asks.
/// </summary>
public sealed class PortalService(DirectoryService directory, JobService jobs, SoftwareFiles files, WorkSignal signal)
{
    private static readonly JobDeviceStatus[] Unfinished = [JobDeviceStatus.Waiting, JobDeviceStatus.Sent, JobDeviceStatus.Running];
    private const int OpenMinutes = 7 * 24 * 60;

    private sealed record Work(Guid Package, bool Uninstall, JobDeviceStatus Status, string? Note, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, bool Open);

    public async Task<PortalView> ViewAsync(BeaconDb db, Device device, string userSid, CancellationToken cancel)
    {
        var (packages, incomplete) = await OfferedAsync(db, device, userSid, cancel);
        return await DescribeAsync(db, device, packages, incomplete, cancel);
    }

    private async Task<(List<SoftwarePackage> Packages, bool Incomplete)> OfferedAsync(BeaconDb db, Device device, string userSid, CancellationToken cancel)
    {
        var packages = await db.Packages.AsNoTracking().Where(p => p.Offered).OrderBy(p => p.Name.ToLower()).ThenBy(p => p.Version).ToListAsync(cancel);
        HashSet<string>? member = null;
        var incomplete = false;
        if (packages.Any(p => p.OfferGroupsJson is not null))
        {
            member = await directory.GroupsOfAsync(db, userSid, cancel);
            incomplete = member is null;
        }
        var matches = new Dictionary<string, bool>();
        var visible = new List<SoftwarePackage>();
        foreach (var package in packages)
        {
            if (package.OfferGroupsJson is not null && !Groups(package).Any(g => member?.Contains(g.Sid) == true)) continue;
            var target = package.OfferTargetJson ?? "";
            if (!matches.TryGetValue(target, out var match))
            {
                var (found, _, _) = await Targeting.ResolveAsync(db, target.Length == 0 ? null : JsonSerializer.Deserialize<TargetSpec>(target), DevicePlatform.Windows);
                matches[target] = match = found is not null && await found.AnyAsync(d => d.Id == device.Id, cancel);
            }
            if (match) visible.Add(package);
        }
        return (visible, incomplete);
    }

    public static List<OfferGroup> Groups(SoftwarePackage package) =>
        package.OfferGroupsJson is null ? [] : JsonSerializer.Deserialize<List<OfferGroup>>(package.OfferGroupsJson)!;

    private static async Task<PortalView> DescribeAsync(BeaconDb db, Device device, List<SoftwarePackage> packages, bool incomplete, CancellationToken cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var ids = packages.Select(p => p.Id).ToList();
        // Anything from before the PC was imaged again says nothing about it now.
        var since = device.ImagedAt ?? DateTimeOffset.MinValue;
        var work = (await (from t in db.JobDevices.AsNoTracking()
                           join j in db.Jobs on t.JobId equals j.Id
                           where t.DeviceId == device.Id && j.PackageId != null && ids.Contains(j.PackageId.Value) && j.CreatedAt >= since
                           orderby j.CreatedAt descending
                           select new { Package = j.PackageId!.Value, j.Software, t.Status, t.Note, j.CreatedAt, t.FinishedAt,
                               Open = j.EndedAt == null && j.ExpiresAt > now && (j.StartsAt == null || j.StartsAt <= now) }).ToListAsync(cancel))
            .Select(w => new Work(w.Package, SoftwareOrder.Parse(w.Software!).Uninstall, w.Status, w.Note, w.CreatedAt, w.FinishedAt, w.Open)).ToLookup(w => w.Package);
        var requests = (await db.PortalRequests.AsNoTracking().Where(r => r.DeviceId == device.Id && ids.Contains(r.PackageId) && r.RequestedAt >= since)
            .OrderByDescending(r => r.RequestedAt).ToListAsync(cancel)).ToLookup(r => r.PackageId);
        var installed = await db.Software.AsNoTracking().Where(s => s.DeviceId == device.Id).Select(s => new { s.Name, s.Version }).ToListAsync(cancel);

        (string State, string? Note) State(SoftwarePackage package)
        {
            var mine = work[package.Id].ToList();
            if (mine.FirstOrDefault(w => !w.Uninstall && w.Open && Unfinished.Contains(w.Status)) is { } running) return (PortalStates.Installing, running.Note);
            var done = mine.Where(w => w.Status == JobDeviceStatus.Succeeded).MaxBy(w => w.FinishedAt);
            var rule = package.DetectionJson is null ? null : JsonSerializer.Deserialize<Detection>(package.DetectionJson, JsonSerializerOptions.Web);
            // The inventory knows best about programs, except about what changed after it was taken.
            var present = rule?.Kind == DetectionKind.Program && !(done?.FinishedAt > device.InventoryAt)
                ? installed.Any(s => Detection.NameMatches(rule.Value, s.Name) && Detection.VersionIsEnough(s.Version, rule.MinimumVersion))
                : done is { Uninstall: false };
            if (present) return (PortalStates.Installed, null);
            var request = requests[package.Id].FirstOrDefault();
            if (request?.State == PortalRequestState.Waiting) return (PortalStates.Waiting, null);
            var last = mine.FirstOrDefault(w => !w.Uninstall && !(w.Open && Unfinished.Contains(w.Status)));
            if (request?.State == PortalRequestState.Declined && !(last?.CreatedAt > request.DecidedAt)) return (PortalStates.Declined, request.Note);
            return last?.Status is JobDeviceStatus.Failed or JobDeviceStatus.NoResult ? (PortalStates.Failed, null) : (PortalStates.Available, null);
        }
        return new(device.Hostname, device.RestartPending, incomplete, [.. packages.Select(p =>
        {
            var (state, note) = State(p);
            return new PortalApp(p.Id, p.Name, p.Version, p.Description, p.FileSize, p.OfferApproval, state, note);
        })]);
    }

    public async Task<PortalView> RequestAsync(BeaconDb db, Device device, PortalQuery query, string? ip, CancellationToken cancel)
    {
        var user = AgentApi.Clean(query.UserName, 200) ?? query.UserSid;
        await OfferedAsync(db, device, query.UserSid, cancel); // Looks up the person's groups now, so the domain is not waited for while the device is locked.
        await using (var tx = await db.Database.BeginTransactionAsync(cancel))
        {
            // Requests of one device wait for each other, so a double click or two people cannot start the same thing twice.
            await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Devices" WHERE "Id" = {device.Id} FOR UPDATE""", cancel);
            var (packages, incomplete) = await OfferedAsync(db, device, query.UserSid, cancel);
            var view = await DescribeAsync(db, device, packages, incomplete, cancel);
            if (view.Apps.SingleOrDefault(a => a.Id == query.PackageId) is not { } app)
                return view with { Error = "This app is not offered to you any more." };
            if (app.State is PortalStates.Installing or PortalStates.Waiting or PortalStates.Installed) return view;
            var package = packages.Single(p => p.Id == app.Id);
            var request = new PortalRequest
            {
                DeviceId = device.Id, PackageId = package.Id, PackageName = SoftwareApi.Title(package), UserSid = query.UserSid, UserName = user,
                Reason = AgentApi.Clean(query.Reason, 300), RequestedAt = DateTimeOffset.UtcNow,
            };
            db.PortalRequests.Add(request);
            if (package.OfferApproval) db.AddAudit(user, "portal.requested", $"{request.PackageName} on {device.Hostname}", request.Reason, ip);
            else if (await StartAsync(db, request, package, device, user, cancel) is { } problem)
            {
                db.ChangeTracker.Clear();
                return view with { Error = problem };
            }
            else db.AddAudit(user, "portal.installed", $"{request.PackageName} on {device.Hostname}", ip: ip);
            await db.SaveChangesAsync(cancel);
            await tx.CommitAsync(cancel);
        }
        signal.Wake(device.Id); // The job's own signal came before the commit, when the device could not see it yet.
        return await ViewAsync(db, device, query.UserSid, cancel);
    }

    /// <summary>Starts the installation. Returns a message for the person when that is not possible.</summary>
    private async Task<string?> StartAsync(BeaconDb db, PortalRequest request, SoftwarePackage package, Device device, string actor, CancellationToken cancel)
    {
        var (job, problem) = SoftwareApi.Build(package, uninstall: false, files, actor, $"{device.Hostname}, asked for by {request.UserName}", OpenMinutes);
        if (job is null) return $"This app cannot be installed right now. {problem}";
        (request.State, request.DecidedAt, request.JobId) = (PortalRequestState.Approved, DateTimeOffset.UtcNow, job.Id);
        await jobs.CreateAsync(db, job, [(device.Id, device.Hostname)], cancel);
        return null;
    }

    /// <summary>Returns a message when the decision was not possible.</summary>
    public async Task<string?> DecideAsync(BeaconDb db, Guid id, bool approve, string? note, string actor, string? ip, CancellationToken cancel)
    {
        Device? device;
        await using (var tx = await db.Database.BeginTransactionAsync(cancel))
        {
            await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "PortalRequests" WHERE "Id" = {id} FOR UPDATE""", cancel);
            if (await db.PortalRequests.SingleOrDefaultAsync(r => r.Id == id, cancel) is not { } request) return "This request no longer exists.";
            if (request.State != PortalRequestState.Waiting) return "Someone has already decided about this request.";
            device = await db.Devices.SingleAsync(d => d.Id == request.DeviceId, cancel);
            if (approve)
            {
                if (device.Status != DeviceStatus.Active) return "This device is not managed any more.";
                if (await db.Packages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == request.PackageId, cancel) is not { } package) return "This software is no longer in the library.";
                if (await StartAsync(db, request, package, device, actor, cancel) is { } problem) return problem;
            }
            else (request.State, request.DecidedAt) = (PortalRequestState.Declined, DateTimeOffset.UtcNow);
            (request.DecidedBy, request.Note) = (actor, AgentApi.Clean(note, 300));
            db.AddAudit(actor, approve ? "portal.approved" : "portal.declined", $"{request.PackageName} on {device.Hostname}", $"Asked for by {request.UserName}", ip);
            await db.SaveChangesAsync(cancel);
            await tx.CommitAsync(cancel);
        }
        signal.Wake(device.Id);
        return null;
    }
}
