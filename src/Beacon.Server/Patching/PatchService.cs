using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Api;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Patching;

/// <summary>
/// Puts devices into rings, passes updates on from ring to ring, and starts the installation when a maintenance window opens.
/// The installation is a job, so signing, limits, stopping and history work as for actions and deployments.
/// </summary>
public sealed class PatchService(IServiceScopeFactory scopes, JobService jobs, ServerOptions options, ILogger<PatchService> log) : BackgroundService
{
    public const string Actor = "Outrider";
    /// <summary>With less time than this left, a window is not worth starting.</summary>
    private static readonly TimeSpan Shortest = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CatchUpTime = TimeSpan.FromHours(4);
    private const int MaxUpdates = 500, MaxLinuxUpdates = 2000;
    private readonly SemaphoreSlim _turn = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await SweepAsync(scope.ServiceProvider.GetRequiredService<BeaconDb>(), DateTimeOffset.UtcNow, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning("Patching could not be updated and will be repeated: {Message}", e.Message); }
        } while (await timer.WaitForNextTickAsync(stop).AsTask().ContinueWith(t => t.IsCompletedSuccessfully && t.Result, TaskScheduler.Default));
    }

    public async Task SweepAsync(BeaconDb db, DateTimeOffset now, CancellationToken cancel)
    {
        await _turn.WaitAsync(cancel);
        try
        {
            var rings = await db.Rings.OrderBy(r => r.Position).ThenBy(r => r.Id).ToListAsync(cancel);
            await AssignAsync(db, rings, cancel);
            await ApproveAsync(db, rings, now, cancel);
            foreach (var ring in rings.Where(r => r.Enabled))
            {
                if (PatchWindow.Current(ring, now) is { } window)
                {
                    if (ring.LastWindowAt >= window.Start) continue;
                    ring.LastWindowAt = window.Start;
                    await db.SaveChangesAsync(cancel); // First, so that a fault cannot start the same window over and over.
                    if (window.End - now >= Shortest) await StartAsync(db, ring, window.End, ring.Restart, $"Updates for {ring.Name}", Actor, null, now, null, cancel);
                }
                else if (ring.CatchUpDays is { } days && !(ring.LastCatchUpAt > now.AddDays(-1)))
                {
                    // Never forces a restart, because these devices are likely in use.
                    var restart = ring.Restart == RestartMode.Never ? RestartMode.Never : RestartMode.WhenSignedOut;
                    if (await StartAsync(db, ring, now + CatchUpTime, restart, $"Overdue updates for {ring.Name}", Actor, null, now, days, cancel) is []) continue;
                    ring.LastCatchUpAt = now;
                    await db.SaveChangesAsync(cancel);
                }
            }
        }
        finally { _turn.Release(); }
    }

    /// <summary>A device belongs to the first ring it matches.</summary>
    public static async Task AssignAsync(BeaconDb db, List<PatchRing> rings, CancellationToken cancel)
    {
        var wanted = new Dictionary<Guid, PatchRing>();
        foreach (var ring in rings)
        {
            var (found, _, problem) = await Targeting.ResolveAsync(db, JsonSerializer.Deserialize<TargetSpec>(ring.TargetJson), null);
            // If its devices cannot be determined, they stay. Moving on, they could land in a ring that restarts them.
            var members = problem is null ? found! : db.Devices.Where(d => d.RingId == ring.Id);
            foreach (var id in await members.Select(d => d.Id).ToListAsync(cancel)) wanted.TryAdd(id, ring);
        }
        var current = await db.Devices.Select(d => new { d.Id, d.RingId, d.ManageUpdates, d.PatchManager }).ToListAsync(cancel);
        var changes = current.Select(d => (d.Id, Old: (d.RingId, d.ManageUpdates), New: wanted.TryGetValue(d.Id, out var r)
            ? (RingId: (Guid?)r.Id, ManageUpdates: r.Enabled && r.TurnOffAutomatic && d.PatchManager is null) : (null, false))).Where(c => c.Old != c.New);
        foreach (var group in changes.GroupBy(c => c.New, c => c.Id))
            await db.Devices.Where(d => group.Contains(d.Id)).ExecuteUpdateAsync(s => s.SetProperty(d => d.RingId, group.Key.RingId).SetProperty(d => d.ManageUpdates, group.Key.ManageUpdates), cancel);
    }

    private static async Task ApproveAsync(BeaconDb db, List<PatchRing> rings, DateTimeOffset now, CancellationToken cancel)
    {
        PatchRing? before = null;
        foreach (var ring in rings.Where(r => r.Enabled))
        {
            var open = db.Updates.Where(u => !u.Declined && !db.Approvals.Any(a => a.UpdateId == u.Id && a.RingId == ring.Id));
            var found = new List<SystemUpdate>();
            if (ring.AutoApprove)
                found.AddRange(await open.Where(u => !u.Optional && (u.Category == UpdateCategories.Security || u.Category == UpdateCategories.Critical)).ToListAsync(cancel));
            if (ring.AutoApproveLinux) found.AddRange(await open.Where(u => u.Platform == DevicePlatform.Linux && !u.Optional).ToListAsync(cancel));
            if (ring.PromoteAfterDays is { } days && before is { } previous)
            {
                var since = now.AddDays(-days);
                var there = db.DevicePatches.Where(p => db.Devices.Any(d => d.Id == p.DeviceId && d.RingId == previous.Id));
                // It has to have worked on at least one device and failed on none.
                found.AddRange(await open.Where(u => db.Approvals.Any(a => a.UpdateId == u.Id && a.RingId == previous.Id && a.At <= since)
                    && there.Any(p => p.UpdateId == u.Id && p.State == PatchState.Installed) && !there.Any(p => p.UpdateId == u.Id && p.Error != null)).ToListAsync(cancel));
            }
            foreach (var update in found.DistinctBy(u => u.Id))
            {
                db.Approvals.Add(new PatchApproval { UpdateId = update.Id, RingId = ring.Id, At = now, By = Actor });
                db.AddAudit(Actor, "update.approved", update.Title, $"For {ring.Name}, by its rule");
            }
            await db.SaveChangesAsync(cancel);
            before = ring;
        }
    }

    /// <summary>Devices of a ring that Outrider may update.</summary>
    public static IQueryable<Device> Usable(BeaconDb db, Guid ring) => db.Devices.Where(d => d.RingId == ring && d.Status == DeviceStatus.Active && d.PatchManager == null);

    /// <summary>Devices that have something to do: an approved update, a restart, or a scan that is too old to tell.</summary>
    private static async Task<IQueryable<Device>> DueAsync(BeaconDb db, PatchRing ring, RestartMode restart, DateTimeOffset now, int? overdueDays, CancellationToken cancel = default)
    {
        var busy = db.JobDevices.Where(t => (t.Status == JobDeviceStatus.Waiting || t.Status == JobDeviceStatus.Sent || t.Status == JobDeviceStatus.Running)
            && db.Jobs.Any(j => j.Id == t.JobId && j.Kind == JobKind.Patching && j.RingId != null && j.EndedAt == null));
        var approvedBefore = overdueDays is { } days ? now.AddDays(-days) : now;
        // Looked up first: as one query, PostgreSQL would check the approvals again for every device.
        var approved = await db.Approvals.Where(a => a.RingId == ring.Id && a.At <= approvedBefore && db.Updates.Any(u => u.Id == a.UpdateId && !u.Declined)).Select(a => a.UpdateId).ToListAsync(cancel);
        var missing = db.DevicePatches.Where(p => p.State == PatchState.Missing && approved.Contains(p.UpdateId)).Select(p => p.DeviceId);
        var old = now.AddDays(-2);
        var all = overdueDays is null;
        return Usable(db, ring.Id).Where(d => !busy.Any(t => t.DeviceId == d.Id)
            && (missing.Contains(d.Id) || (all && ((restart != RestartMode.Never && d.RestartPending) || d.PatchScanAt == null || d.PatchScanAt < old))));
    }

    public static async Task<int> CountDueAsync(BeaconDb db, PatchRing ring, DateTimeOffset now) => await (await DueAsync(db, ring, ring.Restart, now, null)).CountAsync();

    /// <summary>Starts the ring's approved updates. One job for each system. Returns none when no device has anything to do or the number is not the expected one.</summary>
    /// <param name="overdueDays">Only online devices that are still missing an update this long after its approval.</param>
    public async Task<List<Guid>> StartAsync(BeaconDb db, PatchRing ring, DateTimeOffset until, RestartMode restart, string name, string actor, int? expected, DateTimeOffset now, int? overdueDays, CancellationToken cancel, string? ip = null)
    {
        var due = await DueAsync(db, ring, restart, now, overdueDays, cancel);
        if (overdueDays is not null)
        {
            var cutoff = now - options.OnlineWindow;
            due = due.Where(d => d.LastSeenAt > cutoff);
        }
        var devices = (await due.OrderBy(d => d.Hostname).Select(d => new { d.Id, d.Hostname, d.Platform }).ToListAsync(cancel)).ToList();
        if (devices.Count == 0 || (expected is not null && expected != devices.Count)) return [];
        // Every device gets the whole list and installs what it is missing, so a scan that is a little old does no harm.
        var recent = now.AddDays(-60);
        until = DateTimeOffset.FromUnixTimeSeconds(until.ToUnixTimeSeconds());
        var systems = devices.GroupBy(d => d.Platform).OrderBy(g => g.Key).ToList();
        var started = new List<Guid>();
        foreach (var system in systems)
        {
            // Linux packages are replaced so often that approvals of old versions would fill the list. Only what some device lacks counts there.
            var linux = system.Key == DevicePlatform.Linux;
            var updates = await db.Approvals.Where(a => a.RingId == ring.Id && db.Updates.Any(u => u.Id == a.UpdateId && !u.Declined && u.Platform == system.Key)
                    && ((!linux && a.At > recent) || db.DevicePatches.Any(p => p.UpdateId == a.UpdateId && p.State == PatchState.Missing)))
                .OrderByDescending(a => a.At).Select(a => a.UpdateId).Take(linux ? MaxLinuxUpdates : MaxUpdates).ToListAsync(cancel);
            var title = systems.Count > 1 ? $"{name}, {system.Key}" : name;
            var job = Create(title, $"Ring: {ring.Name}", actor, now, until, new PatchOrder(updates, restart, ring.NoticeMinutes, until), system.Key);
            (job.RingId, job.MaxConcurrent, job.StopAfterFailures) = (ring.Id, ring.MaxConcurrent, ring.StopAfterFailures);
            var count = system.Count();
            db.AddAudit(actor, "patching.started", title, $"{count:N0} {(count == 1 ? "device" : "devices")}, {updates.Count:N0} approved {(updates.Count == 1 ? "update" : "updates")}", ip);
            await jobs.CreateAsync(db, job, [.. system.Select(d => (d.Id, d.Hostname))], cancel);
            started.Add(job.Id);
        }
        return started;
    }

    public static Job Create(string name, string target, string actor, DateTimeOffset now, DateTimeOffset until, PatchOrder order, DevicePlatform platform) => new()
    {
        // Agents report at least every few minutes while they work, so this only measures silence.
        Kind = JobKind.Patching, Platform = platform, Name = name, Script = "", TimeoutSeconds = 3600, TargetText = target, CreatedAt = now, CreatedBy = actor, ExpiresAt = until, SignerPem = "", Patches = order.ToJson(),
    };

    // ---- What devices report ----

    /// <summary>What a device says about an update.</summary>
    private sealed record Claim(string Title, string? Kb, string Category, string? Severity, long SizeBytes, DateTimeOffset? ReleasedAt, bool Optional)
    {
        public static Claim Of(UpdateInfo u) => new(AgentApi.Clean(u.Title, 300)!, AgentApi.Clean(u.Kb, 50), UpdateCategories.All.Contains(u.Category) ? u.Category : UpdateCategories.Other,
            AgentApi.Clean(u.Severity, 50), Math.Max(0, u.SizeBytes), u.ReleasedAt?.ToUniversalTime(), u.Optional);
        public static Claim Of(SystemUpdate u) => new(u.Title, u.Kb, u.Category, u.Severity, u.SizeBytes, u.ReleasedAt, u.Optional);
        public bool Serious => !Optional && Category is UpdateCategories.Security or UpdateCategories.Critical;
        public bool SameAs(Claim other) => (Title, Category, Optional) == (other.Title, other.Category, other.Optional);
    }

    /// <summary>
    /// The ID shows which system an update is for, so a device cannot occupy an update of the other system. Only Linux IDs can be checked further.
    /// </summary>
    private static bool Believable(UpdateInfo u, DevicePlatform platform) => platform == DevicePlatform.Linux ? LinuxUpdates.Matches(u.Id, u.Title.Trim()) : !LinuxUpdates.IsLinuxId(u.Id);

    /// <summary>
    /// Decides how a Windows update is described when devices disagree. One device must not be able to hide a security update from the rules, or to make
    /// them approve something else, so the majority counts. If it is even, the more serious answer wins.
    /// </summary>
    private static async Task SettleAsync(BeaconDb db, Guid id)
    {
        if (await db.Updates.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id) is not { } update) return;
        var stored = Claim.Of(update);
        var votes = (await db.DevicePatches.Where(p => p.UpdateId == id && db.Devices.Any(d => d.Id == p.DeviceId && d.Status == DeviceStatus.Active && d.Platform == DevicePlatform.Windows))
            .GroupBy(p => p.Claim).Select(g => new { g.Key, Count = g.Count() }).ToListAsync())
            // Records from before 0.11 agree with what is stored, unless that was taken from the wrong system.
            .Where(v => v.Key is not null || update.Platform == DevicePlatform.Windows)
            .Select(v => (Claim: v.Key is null ? stored : JsonSerializer.Deserialize<Claim>(v.Key)!, v.Count)).ToList();
        if (votes.Count == 0) return;
        var kind = votes.GroupBy(v => (v.Claim.Category, v.Claim.Optional)).OrderByDescending(g => g.Sum(v => v.Count)).ThenByDescending(g => g.First().Claim.Serious).ThenBy(g => g.Key.Category, StringComparer.Ordinal).First();
        // Titles differ between the languages of Windows, so they are counted apart.
        var best = kind.GroupBy(v => v.Claim.Title).OrderByDescending(g => g.Sum(v => v.Count)).ThenByDescending(g => g.Key == stored.Title).ThenBy(g => g.Key, StringComparer.Ordinal).First()
            .OrderByDescending(v => v.Count).First().Claim;
        await db.Updates.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Platform, DevicePlatform.Windows).SetProperty(u => u.Title, best.Title).SetProperty(u => u.Kb, best.Kb)
            .SetProperty(u => u.Category, best.Category).SetProperty(u => u.Severity, best.Severity).SetProperty(u => u.SizeBytes, best.SizeBytes).SetProperty(u => u.ReleasedAt, best.ReleasedAt).SetProperty(u => u.Optional, best.Optional));
    }

    public static async Task ReportAsync(BeaconDb db, Device device, PatchReport report)
    {
        var now = DateTimeOffset.UtcNow;
        device.PatchManager = AgentApi.Clean(report.Manager, 100);
        device.UpdateServer = AgentApi.Clean(report.UpdateServer, 300);
        device.RestartPending = report.RestartPending;
        device.PatchError = AgentApi.Clean(report.Error ?? report.Warning, 500);
        if (report.Error is not null)
        {
            await db.SaveChangesAsync(); // The earlier list stays, because an unsuccessful scan says nothing about updates.
            return;
        }
        device.PatchScanAt = now;
        var missing = (report.Missing ?? []).Where(u => u.Id != Guid.Empty && !string.IsNullOrWhiteSpace(u.Title?.Replace("\0", "")) && Believable(u, device.Platform)).DistinctBy(u => u.Id).Take(1000).OrderBy(u => u.Id).ToList();
        await using var tx = await db.Database.BeginTransactionAsync();
        // Many devices report the same new update at the same time. The order above keeps them from blocking each other.
        var known = await db.Updates.AsNoTracking().Where(u => missing.Select(m => m.Id).Contains(u.Id)).ToDictionaryAsync(u => u.Id);
        foreach (var u in missing.Where(m => !known.ContainsKey(m.Id)))
        {
            var c = Claim.Of(u);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Updates" ("Id", "Title", "Kb", "Category", "Severity", "SizeBytes", "ReleasedAt", "FirstSeenAt", "Optional", "Declined", "Platform")
                VALUES ({u.Id}, {c.Title}, {c.Kb}, {c.Category}, {c.Severity}, {c.SizeBytes}, {c.ReleasedAt}, {now}, {c.Optional}, false, {device.Platform.ToString()}) ON CONFLICT DO NOTHING
                """);
        }
        if (device.Platform == DevicePlatform.Linux)
        {
            // Another device may have fewer packages of the same source, or the notice came later. The most serious answer counts.
            foreach (var u in missing.Where(m => known.ContainsKey(m.Id) && m.Category == UpdateCategories.Security))
                await db.Updates.Where(x => x.Id == u.Id && x.Platform == DevicePlatform.Linux && x.Category != UpdateCategories.Security)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Category, UpdateCategories.Security).SetProperty(x => x.Severity, AgentApi.Clean(u.Severity, 50)).SetProperty(x => x.Kb, AgentApi.Clean(u.Kb, 50)));
            var old = now.AddDays(-180);
            await db.DevicePatches.Where(p => p.DeviceId == device.Id && p.State == PatchState.Installed && p.InstalledAt < old).ExecuteDeleteAsync();
        }
        // Two reports of one device must not mix.
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Devices" WHERE "Id" = {device.Id} FOR UPDATE""");
        var rows = await db.DevicePatches.Where(p => p.DeviceId == device.Id).ToDictionaryAsync(p => p.UpdateId);
        foreach (var u in missing)
        {
            if (!rows.Remove(u.Id, out var row)) db.DevicePatches.Add(row = new DevicePatch { DeviceId = device.Id, UpdateId = u.Id, FirstSeenAt = now });
            if (device.Platform == DevicePlatform.Windows) row.Claim = JsonSerializer.Serialize(Claim.Of(u));
            // Until the restart, Windows may still list an update that is already installed.
            row.State = u.RestartNeeded || (row.State == PatchState.RestartNeeded && report.RestartPending) ? PatchState.RestartNeeded : PatchState.Missing;
        }
        foreach (var row in rows.Values)
            if (row.State == PatchState.Missing) db.DevicePatches.Remove(row); // Installed in another way, or replaced by a newer update.
            else if (row.State == PatchState.RestartNeeded && !report.RestartPending) (row.State, row.InstalledAt) = (PatchState.Installed, now);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        // Afterwards and one by one, so that devices reporting at the same time cannot block each other. An update that was new a moment ago may
        // have been entered by another device, with other words.
        if (device.Platform != DevicePlatform.Windows) return;
        var ids = missing.Select(m => m.Id).ToList();
        var current = await db.Updates.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id);
        foreach (var u in missing)
            if (current.TryGetValue(u.Id, out var entry) && (entry.Platform != DevicePlatform.Windows || !Claim.Of(entry).SameAs(Claim.Of(u)))) await SettleAsync(db, u.Id);
    }

    /// <summary>Notes the outcome of each update. The caller saves.</summary>
    public static async Task RecordAsync(BeaconDb db, Guid device, List<PatchOutcome> outcomes, DateTimeOffset now)
    {
        var ids = outcomes.Select(o => o.Id).ToList();
        var rows = await db.DevicePatches.Where(p => p.DeviceId == device && ids.Contains(p.UpdateId)).ToDictionaryAsync(p => p.UpdateId);
        foreach (var o in outcomes)
        {
            if (!rows.TryGetValue(o.Id, out var row)) continue;
            row.Error = o.Succeeded ? null : AgentApi.Clean(o.Error, 500) ?? "It failed.";
            if (!o.Succeeded) continue;
            row.State = o.RestartNeeded ? PatchState.RestartNeeded : PatchState.Installed;
            row.InstalledAt = o.RestartNeeded ? null : now;
        }
    }
}
