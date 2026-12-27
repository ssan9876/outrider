using System.Security.Cryptography;
using Beacon.Contracts;
using Beacon.Server.Api;
using Beacon.Server.Data;
using Beacon.Server.Security;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Jobs;

/// <summary>Creates questions and actions, hands them to devices, and records what happened.</summary>
public sealed class JobService(IServiceScopeFactory scopes, WorkSignal signal, CertificateAuthority ca, ILogger<JobService> log) : BackgroundService
{
    /// <summary>How long an agent's request stays open. The agent's own time limit must be longer.</summary>
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(90);
    /// <summary>An order that was sent but not confirmed in this time is sent again. Agents ignore orders they already have.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    /// <summary>Extra time beyond the script's own limit before a silent device counts as "no result".</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);
    private const int QuestionsAtOnce = 5;

    // ---- Creating ----

    public async Task CreateAsync(BeaconDb db, Job job, List<(Guid Id, string Hostname)> devices, CancellationToken cancel)
    {
        var (key, pem) = ca.JobSigner();
        using (key)
        {
            job.SignerPem = pem;
            db.Jobs.Add(job);
            db.JobDevices.AddRange(devices.Select(d => new JobDevice
            {
                JobId = job.Id, DeviceId = d.Id, Hostname = d.Hostname,
                Signature = Convert.ToBase64String(key.SignData(
                    JobOrder.SignedBytes(job.Id, d.Id, job.Kind == JobKind.Question, job.Script, job.TimeoutSeconds, job.ExpiresAt), HashAlgorithmName.SHA256)),
            }));
        }
        await db.SaveChangesAsync(cancel);
        if (job.MaxConcurrent is null) foreach (var (id, _) in devices) signal.Wake(id);
        else await FillAsync(db, job.Id, cancel);
    }

    // ---- Delivering ----

    public async Task<List<JobOrder>> WaitForWorkAsync(BeaconDb db, Guid device, CancellationToken cancel)
    {
        var until = DateTimeOffset.UtcNow + Hold;
        while (true)
        {
            // Listening starts before the database is checked, so work created in between is not missed.
            var wake = signal.Listen(device);
            try
            {
                var orders = await ClaimAsync(db, device, cancel);
                if (orders.Count > 0) return orders;
                var left = until - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero) return [];
                try { if (!await wake.Task.WaitAsync(left, cancel)) return []; }
                catch (TimeoutException) { return []; }
            }
            finally { signal.Leave(device, wake); }
        }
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
                          where t.DeviceId == device && (t.Status == JobDeviceStatus.Waiting || (t.Status == JobDeviceStatus.Sent && t.SentAt <= lease))
                          join j in db.Jobs on t.JobId equals j.Id
                          where j.EndedAt == null && j.ExpiresAt > now
                          orderby j.CreatedAt
                          select new { Job = j, t.Signature }).Take(50).ToListAsync(cancel);
        if (open.Count == 0) return [];
        // One action at a time on each device, so scripts and installers do not collide. Questions may run beside it.
        var busy = await InFlight(db, now).AnyAsync(t => t.DeviceId == device && db.Jobs.Any(j => j.Id == t.JobId && j.Kind == JobKind.Action), cancel);
        var orders = new List<JobOrder>();
        var questions = 0;
        foreach (var item in open)
        {
            var job = item.Job;
            var question = job.Kind == JobKind.Question;
            if (question ? questions == QuestionsAtOnce : busy) continue;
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
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Sent).SetProperty(t => t.SentAt, now), cancel);
            await tx.CommitAsync(cancel);
            if (claimed == 0) continue;
            if (question) questions++; else busy = true;
            orders.Add(new JobOrder(job.Id, question, job.Script, job.TimeoutSeconds, job.ExpiresAt, item.Signature, job.SignerPem));
        }
        return orders;
    }

    /// <summary>Wakes just enough connected devices to use the free places of a job with a limit.</summary>
    private async Task FillAsync(BeaconDb db, Guid jobId, CancellationToken cancel)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancel);
        if (job is not { MaxConcurrent: { } max, EndedAt: null }) return;
        var free = max - await InFlight(db, DateTimeOffset.UtcNow).CountAsync(t => t.JobId == jobId, cancel);
        if (free <= 0) return;
        var waiting = await db.JobDevices.Where(t => t.JobId == jobId && t.Status == JobDeviceStatus.Waiting).OrderBy(t => t.Hostname).Select(t => t.DeviceId).ToListAsync(cancel);
        foreach (var device in waiting.Where(signal.IsConnected).Take(free)) signal.Wake(device);
    }

    // ---- Results ----

    public async Task<bool> StartedAsync(BeaconDb db, Guid jobId, Guid device) =>
        await db.JobDevices.Where(t => t.JobId == jobId && t.DeviceId == device && (t.Status == JobDeviceStatus.Sent || t.Status == JobDeviceStatus.Running)
                && db.Jobs.Any(j => j.Id == jobId && j.EndedAt == null))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Running)) > 0;

    /// <summary>Accepts a result even after the job ended or expired, because it tells what really happened on the device.</summary>
    public async Task<bool> FinishedAsync(BeaconDb db, Guid jobId, Guid device, JobResult result)
    {
        var row = await db.JobDevices.SingleOrDefaultAsync(t => t.JobId == jobId && t.DeviceId == device);
        if (row is null) return false;
        if (row.Status is JobDeviceStatus.Succeeded or JobDeviceStatus.Failed) return true; // Sent again after a lost reply.
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId);
        row.Status = result is { ExitCode: 0, Error: null } ? JobDeviceStatus.Succeeded : JobDeviceStatus.Failed;
        row.FinishedAt = DateTimeOffset.UtcNow;
        row.ExitCode = result.ExitCode;
        row.Error = AgentApi.Clean(result.Error, 500);
        var max = job.Kind == JobKind.Question ? JobResult.MaxQuestionOutput : JobResult.MaxActionOutput;
        row.Output = AgentApi.Clean(result.Output, max);
        row.Truncated = result.Truncated || result.Output?.Length > max;
        row.DurationMs = Math.Max(0, result.DurationMs);
        await db.SaveChangesAsync();

        if (row.Status == JobDeviceStatus.Failed && job.StopAfterFailures is { } limit
            && await db.JobDevices.CountAsync(t => t.JobId == jobId && t.Status == JobDeviceStatus.Failed) >= limit)
            await EndAsync(db, job, "Outrider", $"Stopped because {limit} {(limit == 1 ? "device" : "devices")} failed", "action.stopped", null);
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
        // Orders already sent stay open: that device may be running it, and its answer still counts.
        var cancelled = await db.JobDevices.Where(t => t.JobId == job.Id && t.Status == JobDeviceStatus.Waiting)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Cancelled));
        db.AddAudit(actor, action, job.Name, $"{reason}. It no longer reaches {cancelled} {(cancelled == 1 ? "device" : "devices")}", ip);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return true;
    }

    // ---- Clean-up ----

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await SweepAsync(scope.ServiceProvider.GetRequiredService<BeaconDb>(), DateTimeOffset.UtcNow, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning("Job clean-up failed and will be repeated: {Message}", e.Message); }
        } while (await timer.WaitForNextTickAsync(stop).AsTask().ContinueWith(t => t.IsCompletedSuccessfully && t.Result, TaskScheduler.Default));
    }

    /// <summary>Closes work that can no longer finish, and starts devices for jobs with a limit.</summary>
    public async Task SweepAsync(BeaconDb db, DateTimeOffset now, CancellationToken cancel)
    {
        await db.JobDevices.Where(t => t.Status == JobDeviceStatus.Waiting && db.Jobs.Any(j => j.Id == t.JobId && j.ExpiresAt <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.Expired), cancel);
        // While the job is still open, an unconfirmed order is simply sent again.
        await db.JobDevices.Where(t => (t.Status == JobDeviceStatus.Running || t.Status == JobDeviceStatus.Sent)
                && db.Jobs.Any(j => j.Id == t.JobId && t.SentAt!.Value.AddSeconds(j.TimeoutSeconds) < now - Grace
                    && (t.Status == JobDeviceStatus.Running || j.EndedAt != null || j.ExpiresAt <= now)))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, JobDeviceStatus.NoResult)
                .SetProperty(t => t.Error, "The device received this but never reported back."), cancel);
        var limited = await db.Jobs.Where(j => j.MaxConcurrent != null && j.EndedAt == null && j.ExpiresAt > now
            && db.JobDevices.Any(t => t.JobId == j.Id && t.Status == JobDeviceStatus.Waiting)).Select(j => j.Id).ToListAsync(cancel);
        foreach (var id in limited) await FillAsync(db, id, cancel);
    }
}
