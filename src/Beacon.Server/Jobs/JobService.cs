using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Api;
using Beacon.Server.Data;
using Beacon.Server.Patching;
using Beacon.Server.Security;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Jobs;

/// <summary>Creates questions, actions and deployments, hands them to devices, and records what happened.</summary>
public sealed class JobService(IServiceScopeFactory scopes, WorkSignal signal, CertificateAuthority ca, ILogger<JobService> log) : BackgroundService
{
    /// <summary>How long an agent's request stays open. The agent's own time limit must be longer.</summary>
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(90);
    /// <summary>An order that was sent but not confirmed in this time is sent again. Agents ignore orders they already have.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    /// <summary>Extra time beyond the script's own limit before a silent device counts as "no result".</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);
    private const int QuestionsAtOnce = 5;
    /// <summary>The first agent that can install software.</summary>
    public static readonly Version SoftwareAgent = new(0, 5);
    /// <summary>The first agent that can install updates.</summary>
    public static readonly Version PatchAgent = new(0, 6);
    /// <summary>The first agent that can do both on Linux.</summary>
    public static readonly Version LinuxAgent = new(0, 10);
    /// <summary>The first agent with the self-service portal.</summary>
    public static readonly Version PortalAgent = new(0, 7);

    /// <summary>The first agent that can end a running script.</summary>
    public static readonly Version StopAgent = new(0, 8);
    /// <summary>How long a job waits for its approval.</summary>
    private static readonly TimeSpan ApprovalTime = TimeSpan.FromDays(7);

    /// <summary>An older agent would refuse the work, so it waits until the agent is updated.</summary>
    public static bool Supports(string agent, JobKind kind, DevicePlatform platform) => kind switch { JobKind.Deployment or JobKind.Patching when platform == DevicePlatform.Linux => AgentIs(agent, LinuxAgent), JobKind.Deployment => AgentIs(agent, SoftwareAgent), JobKind.Patching => AgentIs(agent, PatchAgent), _ => true };

    public static bool AgentIs(string agent, Version minimum) => Version.TryParse(agent.Split('-', '+')[0], out var version) && version >= minimum;

    // ---- Creating ----

    /// <param name="approval">Whether a person started it, so that a large one needs a second person.</param>
    public async Task CreateAsync(BeaconDb db, Job job, List<(Guid Id, string Hostname)> devices, CancellationToken cancel, bool approval = false)
    {
        if (job.Kind is JobKind.Action or JobKind.Deployment && approval && (await db.SettingsAsync()).ApprovalDevices is { } limit && (devices.Count >= limit || job.TargetJson is not null))
        {
            var now = DateTimeOffset.UtcNow;
            job.AwaitingApproval = true;
            job.OpenMinutes = (int)Math.Ceiling((job.ExpiresAt - (job.StartsAt ?? now)).TotalMinutes);
            job.ExpiresAt = DateTimeOffset.FromUnixTimeSeconds((now + ApprovalTime).ToUnixTimeSeconds());
            db.Jobs.Add(job);
            db.JobDevices.AddRange(devices.Select(d => new JobDevice { JobId = job.Id, DeviceId = d.Id, Hostname = d.Hostname, Signature = "" }));
            db.AddAudit(job.CreatedBy, "approval.requested", job.Name, $"{devices.Count:N0} {(devices.Count == 1 ? "device" : "devices")}. {job.TargetText}");
            await db.SaveChangesAsync(cancel);
            return;
        }
        var (key, pem) = ca.JobSigner();
        using (key)
        {
            job.SignerPem = pem;
            db.Jobs.Add(job);
            if (job.TargetJson is not null) job.Seal = Sign(key, job, Guid.Empty);
            db.JobDevices.AddRange(devices.Select(d => new JobDevice { JobId = job.Id, DeviceId = d.Id, Hostname = d.Hostname, Signature = Sign(key, job, d.Id) }));
        }
        await db.SaveChangesAsync(cancel);
        if (job.MaxConcurrent is null) foreach (var (id, _) in devices) signal.Wake(id);
        else await FillAsync(db, job.Id, cancel);
    }

    public static IQueryable<Job> AwaitingApproval(BeaconDb db, DateTimeOffset now) => db.Jobs.AsNoTracking().Where(j => j.AwaitingApproval && j.EndedAt == null && j.ExpiresAt > now);

    /// <summary>Signs and releases a job exactly as it was requested. Returns the reason if that is not possible.</summary>
    public async Task<string?> ApproveAsync(BeaconDb db, Guid id, string actor, string? ip, CancellationToken cancel)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        var job = await db.Jobs.FromSql($"""SELECT * FROM "Jobs" WHERE "Id" = {id} FOR UPDATE""").SingleOrDefaultAsync(cancel);
        var now = DateTimeOffset.UtcNow;
        if (job is not { AwaitingApproval: true, EndedAt: null } || job.ExpiresAt <= now) return "This is no longer waiting for approval.";
        if (job.CreatedBy.Equals(actor, StringComparison.OrdinalIgnoreCase)) return "Someone else has to approve what you started.";
        var from = job.StartsAt > now ? job.StartsAt.Value : now;
        (job.AwaitingApproval, job.ApprovedBy, job.ApprovedAt) = (false, actor, now);
        job.ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(from.AddMinutes(job.OpenMinutes).ToUnixTimeSeconds());
        // A device that was deleted or revoked in the meantime is left out.
        var rows = await db.JobDevices.Where(t => t.JobId == id && t.Status == JobDeviceStatus.Waiting).ToListAsync(cancel);
        var active = (await db.Devices.Where(d => d.Status == DeviceStatus.Active).Select(d => d.Id).ToListAsync(cancel)).ToHashSet();
        var (key, pem) = ca.JobSigner();
        using (key)
        {
            job.SignerPem = pem;
            if (job.TargetJson is not null) job.Seal = Sign(key, job, Guid.Empty);
            foreach (var row in rows)
                if (active.Contains(row.DeviceId)) row.Signature = Sign(key, job, row.DeviceId);
                else row.Status = JobDeviceStatus.Cancelled;
        }
        db.AddAudit(actor, "approval.given", job.Name, $"Requested by {job.CreatedBy}. {rows.Count:N0} {(rows.Count == 1 ? "device" : "devices")}", ip);
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        if (job.MaxConcurrent is null) foreach (var row in rows) signal.Wake(row.DeviceId);
        else await FillAsync(db, id, cancel);
        return null;
    }

    private static string Sign(ECDsa key, Job job, Guid device) => Convert.ToBase64String(key.SignData(
        JobOrder.SignedBytes(job.Id, device, job.Kind == JobKind.Question, job.Script, job.TimeoutSeconds, job.ExpiresAt, job.Software, job.Patches), HashAlgorithmName.SHA256));

    /// <summary>Adds devices that have come to match a deployment for present and future devices, such as a newly imaged PC.</summary>
    private async Task ExtendAsync(BeaconDb db, Job job, CancellationToken cancel)
    {
        var (found, _, problem) = await Targeting.ResolveAsync(db, JsonSerializer.Deserialize<TargetSpec>(job.TargetJson!), job.Platform);
        if (problem is not null) return; // The group was deleted. Devices that are already included stay.
        var added = await found!.Where(d => !db.JobDevices.Any(t => t.JobId == job.Id && t.DeviceId == d.Id)).OrderBy(d => d.Hostname)
            .Select(d => new { d.Id, d.Hostname }).Take(2000).ToListAsync(cancel);
        if (added.Count == 0) return;
        if (new JobOrder(job.Id, false, job.Script, job.TimeoutSeconds, job.ExpiresAt, job.Seal ?? "", job.SignerPem, job.Software).Problem(Guid.Empty, ca.CaPem, DateTimeOffset.UtcNow) is { } altered)
        {
            log.LogError("Deployment {JobId} was not extended to further devices: {Reason}", job.Id, altered);
            return;
        }
        var (key, pem) = ca.JobSigner();
        using (key)
            db.JobDevices.AddRange(added.Select(d => new JobDevice
                { JobId = job.Id, DeviceId = d.Id, Hostname = d.Hostname, Signature = Sign(key, job, d.Id), SignerPem = pem == job.SignerPem ? null : pem }));
        await db.SaveChangesAsync(cancel);
        db.ChangeTracker.Clear();
        if (job.MaxConcurrent is null) foreach (var d in added) signal.Wake(d.Id);
    }

    // ---- Delivering ----

    public async Task<WorkResponse> WaitForWorkAsync(BeaconDb db, Guid device, CancellationToken cancel)
    {
        var until = DateTimeOffset.UtcNow + Hold;
        while (true)
        {
            // Listening starts before the database is checked, so work created in between is not missed.
            var wake = signal.Listen(device);
            try
            {
                var orders = await ClaimAsync(db, device, cancel);
                var stops = await StopsAsync(db, device, cancel);
                if (orders.Count > 0 || stops.Count > 0) return new(orders, stops);
                var left = until - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero) return new([]);
                try { if (!await wake.Task.WaitAsync(left, cancel)) return new([]); }
                catch (TimeoutException) { return new([]); }
            }
            finally { signal.Leave(device, wake); }
        }
    }

    /// <summary>Scripts this device should end. Repeated every half minute until it reports a result, in case the message was lost.</summary>
    private static async Task<List<Guid>> StopsAsync(BeaconDb db, Guid device, CancellationToken cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var again = now.AddSeconds(-30);
        var open = db.JobDevices.Where(t => t.DeviceId == device && (t.Status == JobDeviceStatus.Running || t.Status == JobDeviceStatus.Sent)
            && (t.StopSentAt == null || t.StopSentAt < again) && db.Jobs.Any(j => j.Id == t.JobId && j.StopRequestedAt != null));
        var ids = await open.Select(t => t.JobId).ToListAsync(cancel);
        if (ids.Count == 0 || !AgentIs(await db.Devices.Where(d => d.Id == device).Select(d => d.AgentVersion).SingleAsync(cancel), StopAgent)) return [];
        await open.Where(t => ids.Contains(t.JobId)).ExecuteUpdateAsync(s => s.SetProperty(t => t.StopSentAt, now), cancel);
        return ids;
    }

    private static IQueryable<JobDevice> InFlight(BeaconDb db, DateTimeOffset now)
    {
        var lease = now - Lease;
        return db.JobDevices.Where(t => t.Status == JobDeviceStatus.Running || (t.Status == JobDeviceStatus.Sent && t.SentAt > lease));
    }

    private static async Task<List<JobOrder>> ClaimAsync(BeaconDb db, Guid device, CancellationToken cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var lease = now - Lease;
        var open = await (from t in db.JobDevices.AsNoTracking()
                          where t.DeviceId == device && (t.Status == JobDeviceStatus.Waiting || (t.Status == JobDeviceStatus.Sent && t.SentAt <= lease)) && (t.NotBefore == null || t.NotBefore <= now)
                          join j in db.Jobs on t.JobId equals j.Id
                          join d in db.Devices on t.DeviceId equals d.Id
                          // A record that was merged can change its system after work was planned for it.
                          where j.Platform == d.Platform && j.EndedAt == null && !j.AwaitingApproval && j.ExpiresAt > now && (j.StartsAt == null || j.StartsAt <= now)
                          orderby j.CreatedAt
                          select new { Job = j, t.Signature, t.SignerPem, t.Attempt }).Take(50).ToListAsync(cancel);
        if (open.Count == 0) return [];
        var agent = open.All(o => o.Job.Kind is JobKind.Question or JobKind.Action) ? "" : await db.Devices.Where(d => d.Id == device).Select(d => d.AgentVersion).SingleAsync(cancel);
        // One action or installation at a time on each device, so scripts and installers do not collide. Questions may run beside it.
        var busy = await InFlight(db, now).AnyAsync(t => t.DeviceId == device && db.Jobs.Any(j => j.Id == t.JobId && j.Kind != JobKind.Question), cancel);
        var orders = new List<JobOrder>();
        var questions = 0;
        foreach (var item in open)
        {
            var job = item.Job;
            var question = job.Kind == JobKind.Question;
            if (question ? questions == QuestionsAtOnce : busy || !Supports(agent, job.Kind, job.Platform)) continue;
            await using var tx = await db.Database.BeginTransactionAsync(cancel);
            if (job.MaxConcurrent is { } max)
            {
                // The lock makes devices count one after another, so two cannot take the last place.
                await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Jobs" WHERE "Id" = {job.Id} FOR UPDATE""", cancel);
                if (await InFlight(db, now).CountAsync(t => t.JobId == job.Id, cancel) >= max) continue;
            }
            var claimed = await db.JobDevices.Where(t => t.JobId == job.Id && t.DeviceId == device
                    && (t.Status == JobDeviceStatus.Waiting || (t.Status == JobDeviceStatus.Sent && t.SentAt <= lease))
                    && db.Jobs.Any(j => j.Id == t.JobId && j.EndedAt == null))
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Sent).SetProperty(t => t.SentAt, now).SetProperty(t => t.Note, (string?)null), cancel);
            await tx.CommitAsync(cancel);
            if (claimed == 0) continue;
            if (question) questions++; else busy = true;
            orders.Add(new JobOrder(job.Id, question, job.Script, job.TimeoutSeconds, job.ExpiresAt, item.Signature, item.SignerPem ?? job.SignerPem, job.Software, item.Attempt, job.Patches));
        }
        return orders;
    }

    /// <summary>Wakes just enough connected devices to use the free places of a job with a limit.</summary>
    private async Task FillAsync(BeaconDb db, Guid jobId, CancellationToken cancel)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancel);
        var now = DateTimeOffset.UtcNow;
        if (job is not { MaxConcurrent: { } max, EndedAt: null, AwaitingApproval: false } || job.StartsAt > now) return;
        var free = max - await InFlight(db, now).CountAsync(t => t.JobId == jobId, cancel);
        if (free <= 0) return;
        var waiting = await db.JobDevices.Where(t => t.JobId == jobId && t.Status == JobDeviceStatus.Waiting && (t.NotBefore == null || t.NotBefore <= now)).OrderBy(t => t.Hostname)
            .Join(db.Devices, t => t.DeviceId, d => d.Id, (t, d) => new { d.Id, d.AgentVersion }).ToListAsync(cancel);
        foreach (var device in waiting.Where(d => signal.IsConnected(d.Id) && Supports(d.AgentVersion, job.Kind, job.Platform)).Take(free)) signal.Wake(device.Id);
    }

    // ---- Results ----

    public async Task<bool> StartedAsync(BeaconDb db, Guid jobId, Guid device) =>
        await db.JobDevices.Where(t => t.JobId == jobId && t.DeviceId == device && (t.Status == JobDeviceStatus.Sent || t.Status == JobDeviceStatus.Running)
                && db.Jobs.Any(j => j.Id == jobId && j.EndedAt == null))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Running)) > 0;

    /// <summary>Notes what a device is doing. False tells it to stop, because the deployment ended before the installation began.</summary>
    public static async Task<bool> ProgressAsync(BeaconDb db, Guid jobId, Guid device, ProgressReport progress)
    {
        var text = AgentApi.Clean(progress.Text, 200);
        var now = DateTimeOffset.UtcNow;
        return await db.JobDevices.Where(t => t.JobId == jobId && t.DeviceId == device && t.Attempt == progress.Attempt
                && (t.Status == JobDeviceStatus.Sent || t.Status == JobDeviceStatus.Running || t.Status == JobDeviceStatus.NoResult)
                && db.Jobs.Any(j => j.Id == jobId && j.EndedAt == null))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Running).SetProperty(t => t.ActiveAt, now)
                .SetProperty(t => t.Note, text).SetProperty(t => t.Error, (string?)null)) > 0;
    }

    /// <summary>Accepts a result even after the job ended or expired, because it tells what really happened on the device.</summary>
    public async Task<bool> FinishedAsync(BeaconDb db, Guid jobId, Guid device, JobResult result, int attempt = 1)
    {
        var row = await db.JobDevices.SingleOrDefaultAsync(t => t.JobId == jobId && t.DeviceId == device);
        if (row is null) return false;
        if (row.Attempt != attempt) return true; // An older attempt, which has been replaced.
        if (row.Status is JobDeviceStatus.Succeeded or JobDeviceStatus.Failed) return true; // Sent again after a lost reply.
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId);
        var now = DateTimeOffset.UtcNow;
        var open = job.EndedAt is null && job.ExpiresAt > now;
        var deployment = job.Kind == JobKind.Deployment;
        if (result.Requeue && job.Kind is (JobKind.Deployment or JobKind.Patching))
        {
            row.Status = open ? JobDeviceStatus.Waiting : job.EndedAt is null ? JobDeviceStatus.Expired : JobDeviceStatus.Cancelled;
            row.Note = open ? "Interrupted while preparing. It will continue." : null;
            await db.SaveChangesAsync();
            signal.Wake(device);
            return true;
        }
        row.Status = result.Cancelled && !open ? JobDeviceStatus.Cancelled
            : result.Succeeded ?? result is { ExitCode: 0, Error: null } ? JobDeviceStatus.Succeeded : JobDeviceStatus.Failed;
        row.Note = AgentApi.Clean(result.Note, 200);
        row.RestartNeeded = result.RestartNeeded;
        if (row.Status == JobDeviceStatus.Failed && deployment && open && row.Attempt <= job.Retries)
        {
            row.Note = $"Attempt {row.Attempt} of {job.Retries + 1} failed. It will be tried again.";
            row.Status = JobDeviceStatus.Waiting;
            row.Attempt++;
            row.NotBefore = now.AddMinutes(job.RetryMinutes);
        }
        row.FinishedAt = now;
        row.ExitCode = result.ExitCode;
        row.Error = AgentApi.Clean(result.Error, 500);
        var max = job.Kind == JobKind.Question ? JobResult.MaxQuestionOutput : JobResult.MaxActionOutput;
        row.Output = AgentApi.Clean(result.Output, max);
        row.Truncated = result.Truncated || result.Output?.Length > max;
        row.DurationMs = Math.Max(0, result.DurationMs);
        if (job.Kind == JobKind.Patching && result.Patches is { } patches) await PatchService.RecordAsync(db, device, patches, now);
        await db.SaveChangesAsync();

        if (row.Status == JobDeviceStatus.Failed && job.StopAfterFailures is { } limit
            && await db.JobDevices.CountAsync(t => t.JobId == jobId && t.Status == JobDeviceStatus.Failed) >= limit)
            await EndAsync(db, job, "Outrider", $"Stopped because {limit} {(limit == 1 ? "device" : "devices")} failed", job.Kind switch { JobKind.Deployment => "deployment.stopped", JobKind.Patching => "patching.stopped", _ => "action.stopped" }, null);
        if (job.MaxConcurrent is not null) await FillAsync(db, jobId, default);
        signal.Wake(device); // Its next action may have been waiting for this one.
        return true;
    }

    /// <summary>Stops a job from reaching further devices. Returns false if it had already ended.</summary>
    public async Task<bool> EndAsync(BeaconDb db, Job job, string actor, string reason, string action, string? ip)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var now = DateTimeOffset.UtcNow;
        if (await db.Jobs.Where(j => j.Id == job.Id && j.EndedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.EndedAt, now).SetProperty(j => j.EndReason, reason)) == 0) return false;
        await CloseRetriesAsync(db, t => t.JobId == job.Id);
        // Orders already sent stay open: that device may be running it, and its answer still counts.
        var cancelled = await db.JobDevices.Where(t => t.JobId == job.Id && t.Status == JobDeviceStatus.Waiting)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Cancelled));
        db.AddAudit(actor, action, job.Name, $"{reason}. It no longer reaches {cancelled} {(cancelled == 1 ? "device" : "devices")}", ip);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return true;
    }

    /// <summary>Ends scripts that are running now. Only for actions: an installer that is cut off can leave a PC broken. Returns how many it concerns.</summary>
    public async Task<int> StopRunningAsync(BeaconDb db, Job job, string actor, string? ip)
    {
        if (job.Kind != JobKind.Action) return 0;
        var devices = await db.JobDevices.Where(t => t.JobId == job.Id && (t.Status == JobDeviceStatus.Running || t.Status == JobDeviceStatus.Sent)).Select(t => t.DeviceId).ToListAsync();
        if (devices.Count == 0) return 0;
        await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.StopRequestedAt, DateTimeOffset.UtcNow));
        db.AddAudit(actor, "action.ended", job.Name, $"Running scripts told to end on {devices.Count:N0} {(devices.Count == 1 ? "device" : "devices")}", ip);
        await db.SaveChangesAsync();
        foreach (var id in devices) signal.Wake(id);
        return devices.Count;
    }

    /// <summary>A device that failed and was only waiting for another attempt has failed, whatever ended the job.</summary>
    private static Task<int> CloseRetriesAsync(BeaconDb db, Expression<Func<JobDevice, bool>> which, CancellationToken cancel = default) =>
        db.JobDevices.Where(which).Where(t => t.Status == JobDeviceStatus.Waiting && t.Attempt > 1)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Failed).SetProperty(t => t.Note, (string?)null), cancel);

    // ---- Clean-up ----

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        var pruned = DateTimeOffset.MinValue;
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<BeaconDb>();
                await SweepAsync(db, DateTimeOffset.UtcNow, stop);
                if (DateTimeOffset.UtcNow - pruned < TimeSpan.FromHours(6)) continue;
                await PruneAsync(db, DateTimeOffset.UtcNow, stop);
                pruned = DateTimeOffset.UtcNow;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning("Job clean-up failed and will be repeated: {Message}", e.Message); }
        } while (await timer.WaitForNextTickAsync(stop).AsTask().ContinueWith(t => t.IsCompletedSuccessfully && t.Result, TaskScheduler.Default));
    }

    /// <summary>Deletes history that is older than the settings allow. Work that is still open always stays.</summary>
    public static async Task PruneAsync(BeaconDb db, DateTimeOffset now, CancellationToken cancel)
    {
        var settings = await db.SettingsAsync();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        if (settings.JobHistoryDays is { } days)
        {
            var before = now.AddDays(-days);
            var old = db.Jobs.Where(j => (j.EndedAt ?? j.ExpiresAt) < before && !db.JobDevices.Any(t => t.JobId == j.Id
                && (t.Status == JobDeviceStatus.Waiting || t.Status == JobDeviceStatus.Sent || t.Status == JobDeviceStatus.Running)));
            // In small steps, so that devices never wait long for a lock.
            while (await db.Jobs.Where(j => old.OrderBy(o => o.CreatedAt).Take(50).Select(o => o.Id).Contains(j.Id)).ExecuteDeleteAsync(cancel) > 0) { }
            await db.PortalRequests.Where(r => r.State != PortalRequestState.Waiting && r.DecidedAt < before).ExecuteDeleteAsync(cancel);
        }
        await db.Alerts.Where(a => a.ClosedAt < now.AddDays(-180)).ExecuteDeleteAsync(cancel);
        await db.DailyStats.Where(s => s.Day < DateOnly.FromDateTime(now.AddYears(-3).Date)).ExecuteDeleteAsync(cancel);
        if (settings.AuditDays is { } keep) await db.Audit.Where(a => a.At < now.AddDays(-keep)).ExecuteDeleteAsync(cancel);
    }

    /// <summary>Closes work that can no longer finish, and starts devices for jobs with a limit.</summary>
    public async Task SweepAsync(BeaconDb db, DateTimeOffset now, CancellationToken cancel)
    {
        await CloseRetriesAsync(db, t => db.Jobs.Any(j => j.Id == t.JobId && (j.ExpiresAt <= now || j.EndedAt != null)), cancel);
        await db.JobDevices.Where(t => t.Status == JobDeviceStatus.Waiting && db.Jobs.Any(j => j.Id == t.JobId && j.EndedAt != null))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Cancelled), cancel);
        await db.JobDevices.Where(t => t.Status == JobDeviceStatus.Waiting && db.Jobs.Any(j => j.Id == t.JobId && j.ExpiresAt <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Expired), cancel);
        // While the job is still open, an unconfirmed order is simply sent again.
        await db.JobDevices.Where(t => (t.Status == JobDeviceStatus.Running || t.Status == JobDeviceStatus.Sent)
                && db.Jobs.Any(j => j.Id == t.JobId && (t.ActiveAt ?? t.SentAt)!.Value.AddSeconds(j.TimeoutSeconds) < now - Grace
                    && (t.Status == JobDeviceStatus.Running || j.EndedAt != null || j.ExpiresAt <= now)))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.NoResult)
                .SetProperty(t => t.Error, "The device received this but never reported back."), cancel);
        foreach (var job in await db.Jobs.AsNoTracking().Where(j => j.TargetJson != null && j.EndedAt == null && !j.AwaitingApproval && j.ExpiresAt > now).ToListAsync(cancel))
            await ExtendAsync(db, job, cancel);
        var limited = await db.Jobs.Where(j => j.MaxConcurrent != null && j.EndedAt == null && !j.AwaitingApproval && j.ExpiresAt > now
            && db.JobDevices.Any(t => t.JobId == j.Id && t.Status == JobDeviceStatus.Waiting)).Select(j => j.Id).ToListAsync(cancel);
        foreach (var id in limited) await FillAsync(db, id, cancel);
    }
}
