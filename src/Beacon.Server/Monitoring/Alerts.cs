using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Beacon.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Monitoring;

public enum AlertKind { Offline, LowDisk, Unpatched, FailedJobs, AgentUpdate, Waiting, Server, SignIn }

/// <param name="Value">Days or percent, for the kinds that have a limit.</param>
public sealed record AlertRule(AlertKind Kind, bool On, int Value);

/// <param name="Password">Encrypted with the server's keys.</param>
public sealed record MailSettings(string Server, int Port, bool Encrypt, string From, List<string> To, string? Username, string? Password);

/// <summary>
/// Looks for problems every few minutes. An alert opens when something is wrong and closes by itself when it no longer is. Mail is sent
/// only about what is new, at most once an hour for each kind, so that a lasting problem does not fill mailboxes.
/// </summary>
public sealed class AlertService(IServiceScopeFactory scopes, ServerOptions options, Backups backups, IDataProtectionProvider protection, ILogger<AlertService> log) : BackgroundService
{
    public static readonly AlertRule[] Defaults =
    [
        new(AlertKind.Offline, true, 14), new(AlertKind.LowDisk, true, 10), new(AlertKind.Unpatched, true, 7), new(AlertKind.FailedJobs, true, 0),
        new(AlertKind.AgentUpdate, true, 0), new(AlertKind.Waiting, true, 0), new(AlertKind.Server, true, 10), new(AlertKind.SignIn, true, 0),
    ];
    private static readonly TimeSpan BetweenMails = TimeSpan.FromHours(1);
    private readonly IDataProtector _protector = protection.CreateProtector("Beacon.Mail.Password");
    private DateTimeOffset _backupTried;

    public static AlertRule[] Rules(ServerSettings settings)
    {
        var saved = settings.AlertRulesJson is null ? [] : JsonSerializer.Deserialize<List<AlertRule>>(settings.AlertRulesJson)!;
        return [.. Defaults.Select(d => saved.Find(s => s.Kind == d.Kind) ?? d)];
    }

    public static MailSettings? Mail(ServerSettings settings) => settings.MailJson is null ? null : JsonSerializer.Deserialize<MailSettings>(settings.MailJson);
    public string Protect(string password) => _protector.Protect(password);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            foreach (var step in new Func<BeaconDb, Task>[] { db => BackUpAsync(db, stop), db => CountDayAsync(db, DateTimeOffset.UtcNow), db => CheckAsync(db, DateTimeOffset.UtcNow, stop) })
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await step(scope.ServiceProvider.GetRequiredService<BeaconDb>());
                }
                catch (Exception) when (stop.IsCancellationRequested) { return; }
                catch (Exception e) { log.LogError(e, "Monitoring failed and will be repeated."); }
        }
        while (await timer.WaitForNextTickAsync(stop));
    }

    // ---- Backup and figures ----

    private async Task BackUpAsync(BeaconDb db, CancellationToken stop)
    {
        var settings = await db.SettingsAsync();
        if (!settings.Backups || DateTime.Now.Hour < 1 || DateTimeOffset.UtcNow - _backupTried < TimeSpan.FromHours(4)) return;
        if (backups.List().FirstOrDefault() is { } last && last.LastWriteTime.Date == DateTime.Today) return;
        _backupTried = DateTimeOffset.UtcNow;
        await BackUpNowAsync(db, stop);
    }

    /// <summary>Returns the problem, which also becomes an alert.</summary>
    public async Task<string?> BackUpNowAsync(BeaconDb db, CancellationToken stop)
    {
        var settings = await db.SettingsAsync();
        try
        {
            await backups.CreateAsync(stop);
            settings.BackupError = null;
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            log.LogError("The backup failed: {Message}", e.Message);
            settings.BackupError = Api.AgentApi.Clean(e.Message, 500);
        }
        await db.SaveChangesAsync(stop);
        return settings.BackupError;
    }

    /// <summary>Keeps one line of figures for each day, for the charts. The last count of the day stays.</summary>
    public async Task CountDayAsync(BeaconDb db, DateTimeOffset now)
    {
        var active = db.Devices.AsNoTracking().Where(d => d.Status == DeviceStatus.Active);
        var total = await active.CountAsync();
        var day = DateOnly.FromDateTime(now.ToLocalTime().Date);
        if (total == 0) return;
        var seen = now.AddDays(-1);
        var (online, unpatched, lowDisk, restart) = (await active.CountAsync(d => d.LastSeenAt > seen), await Api.PatchApi.MissingSecurity(db, active).CountAsync(),
            await active.CountAsync(d => d.LowestDiskFreePercent < 10), await active.CountAsync(d => d.RestartPending));
        var scanned = await active.CountAsync(d => d.PatchScanAt != null);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "DailyStats" ("Day", "Devices", "Seen", "Scanned", "Unpatched", "LowDisk", "RestartPending") VALUES ({day}, {total}, {online}, {scanned}, {unpatched}, {lowDisk}, {restart})
            ON CONFLICT ("Day") DO UPDATE SET "Devices" = {total}, "Seen" = {online}, "Scanned" = {scanned}, "Unpatched" = {unpatched}, "LowDisk" = {lowDisk}, "RestartPending" = {restart}
            """);
    }

    // ---- Alerts ----

    public async Task CheckAsync(BeaconDb db, DateTimeOffset now, CancellationToken stop)
    {
        var settings = await db.SettingsAsync();
        var open = await db.Alerts.Where(a => a.ClosedAt == null).ToListAsync(stop);
        foreach (var rule in Rules(settings))
        {
            var found = rule.On ? await FindAsync(db, rule, settings, now) : [];
            var alert = open.Find(a => a.Kind == rule.Kind);
            if (found.Count == 0)
            {
                if (alert is not null) (alert.ClosedAt, alert.Unsent) = (now, []);
                continue;
            }
            if (alert is null)
            {
                db.Alerts.Add(alert = new Alert { Kind = rule.Kind, OpenedAt = now });
                open.Add(alert);
            }
            var known = alert.Subjects.ToHashSet();
            var current = found.Select(f => $"{f.Key}|{f.Text}").ToList();
            alert.Unsent = [.. alert.Unsent.Where(current.Contains), .. current.Where(c => !known.Contains(c))];
            alert.Subjects = current;
        }
        await db.SaveChangesAsync(stop);

        var due = open.Where(a => a.ClosedAt == null && a.Unsent.Count > 0 && !(a.MailedAt > now - BetweenMails)).ToList();
        if (due.Count == 0 || Mail(settings) is not { } mail) return;
        try
        {
            await SendAsync(mail, "Outrider: " + string.Join(", ", due.Select(a => $"{Title(a.Kind)} ({a.Unsent.Count:N0} new)")), Text(due), stop);
            settings.MailError = null;
            foreach (var alert in due) (alert.MailedAt, alert.Unsent) = (now, []);
        }
        catch (Exception e) when (e is SmtpException or FormatException or IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            settings.MailError = Api.AgentApi.Clean((e.InnerException ?? e).Message, 500);
            log.LogWarning("Alert mail could not be sent and will be tried again: {Message}", settings.MailError);
        }
        await db.SaveChangesAsync(stop);
    }

    public static string Title(AlertKind kind) => kind switch
    {
        AlertKind.Offline => "Not seen for a long time", AlertKind.LowDisk => "Low disk space", AlertKind.Unpatched => "Approved updates overdue", AlertKind.FailedJobs => "Failed on devices",
        AlertKind.AgentUpdate => "Agent update failed", AlertKind.Waiting => "Waiting for a decision", AlertKind.Server => "Server needs attention", _ => "Accounts locked",
    };

    private async Task<List<(string Key, string Text)>> FindAsync(BeaconDb db, AlertRule rule, ServerSettings settings, DateTimeOffset now)
    {
        var active = db.Devices.AsNoTracking().Where(d => d.Status == DeviceStatus.Active);
        var day = now.AddDays(-1);
        var before = now.AddDays(-rule.Value);
        async Task<List<(string, string)>> Devices(IQueryable<Device> devices) => [.. (await devices.OrderBy(d => d.Hostname).Select(d => new { d.Id, d.Hostname }).ToListAsync()).Select(d => (d.Id.ToString(), d.Hostname))];
        switch (rule.Kind)
        {
            case AlertKind.Offline: return await Devices(active.Where(d => (d.LastSeenAt ?? d.EnrolledAt) < before));
            case AlertKind.LowDisk: return await Devices(active.Where(d => d.LowestDiskFreePercent < rule.Value));
            case AlertKind.Unpatched:
                return await Devices(active.Where(d => d.PatchManager == null && db.DevicePatches.Any(p => p.DeviceId == d.Id && p.State == PatchState.Missing && p.FirstSeenAt < before
                    && db.Approvals.Any(a => a.UpdateId == p.UpdateId && a.RingId == d.RingId && a.At < before) && db.Updates.Any(u => u.Id == p.UpdateId && !u.Declined))));
            case AlertKind.AgentUpdate: return await Devices(active.Where(d => d.AgentUpdateError != null));
            case AlertKind.FailedJobs:
                return [.. (await db.JobDevices.AsNoTracking().Where(t => t.Status == JobDeviceStatus.Failed && t.FinishedAt > day).Join(db.Jobs.Where(j => j.Kind != JobKind.Question), t => t.JobId, j => j.Id, (t, j) => new { j.Id, j.Name, t.DeviceId, t.Hostname })
                    .OrderBy(x => x.Name).ThenBy(x => x.Hostname).Take(5000).ToListAsync()).Select(x => ($"{x.Id}:{x.DeviceId}", $"{x.Name} on {x.Hostname}"))];
            case AlertKind.SignIn:
                return [.. (await db.Audit.AsNoTracking().Where(a => a.Action == "user.locked" && a.At > day).OrderBy(a => a.Id).Take(500).ToListAsync()).Select(a => (a.Id.ToString(), $"{a.Target} from {a.Ip}"))];
            case AlertKind.Waiting:
            {
                var old = now.AddHours(-1); // Whoever is at the console sees it anyway.
                List<(string, string)> list = [.. (await db.Devices.AsNoTracking().Where(d => d.Status == DeviceStatus.Pending && d.EnrolledAt < old).OrderBy(d => d.Hostname).Select(d => new { d.Id, d.Hostname }).ToListAsync()).Select(d => (d.Id.ToString(), $"{d.Hostname} wants to join"))];
                list.AddRange((await db.PortalRequests.AsNoTracking().Where(r => r.State == PortalRequestState.Waiting && r.RequestedAt < old).ToListAsync()).Select(r => (r.Id.ToString(), $"{r.UserName} asks for {r.PackageName}")));
                list.AddRange((await Jobs.JobService.AwaitingApproval(db, now).Where(j => j.CreatedAt < old).ToListAsync()).Select(j => (j.Id.ToString(), $"{j.Name}, started by {j.CreatedBy}, needs a second administrator")));
                return list;
            }
            default:
            {
                List<(string, string)> list = [];
                if (settings.Backups && settings.BackupError is { } problem) list.Add(("backup", $"The backup failed. {problem}"));
                else if (settings.Backups && backups.List().FirstOrDefault() is { } last && last.LastWriteTimeUtc < now.UtcDateTime.AddDays(-2)) list.Add(("backup", "The last backup is more than two days old."));
                if ((await db.Directory.AsNoTracking().SingleOrDefaultAsync())?.LastError is { } sync) list.Add(("directory", $"Active Directory: {sync}"));
                foreach (var folder in new[] { options.DataDirectory, backups.Folder }.Where(Directory.Exists))
                {
                    var drive = new DriveInfo(folder);
                    if (drive.TotalSize > 0 && 100.0 * drive.AvailableFreeSpace / drive.TotalSize < rule.Value && !list.Exists(l => l.Item1 == "disk")) list.Add(("disk", $"The server's own disk has less than {rule.Value}% free space."));
                }
                return list;
            }
        }
    }

    private string Text(List<Alert> alerts)
    {
        var text = new StringBuilder();
        foreach (var alert in alerts)
        {
            text.Append(Title(alert.Kind)).Append('\n');
            foreach (var subject in alert.Unsent.Take(30)) text.Append("  - ").Append(subject[(subject.IndexOf('|') + 1)..]).Append('\n');
            if (alert.Unsent.Count > 30) text.Append($"  and {alert.Unsent.Count - 30:N0} more\n");
            if (alert.Subjects.Count > alert.Unsent.Count) text.Append($"  In total now: {alert.Subjects.Count:N0}\n");
            text.Append('\n');
        }
        return text.Append(ConsoleUrl).Append("/alerts\n").ToString();
    }

    private string ConsoleUrl => new UriBuilder("https", options.EffectiveHost, options.ConsolePort).Uri.GetLeftPart(UriPartial.Authority);

    public Task SendTestAsync(MailSettings mail, CancellationToken stop) => SendAsync(mail, "Outrider: test message", $"Alerts from {ConsoleUrl} will arrive here.\n", stop);

    private async Task SendAsync(MailSettings mail, string subject, string text, CancellationToken stop)
    {
        using var message = new MailMessage { From = new MailAddress(mail.From, "Outrider"), Subject = subject.Length > 200 ? subject[..199] + "…" : subject, Body = text, SubjectEncoding = Encoding.UTF8, BodyEncoding = Encoding.UTF8 };
        foreach (var to in mail.To) message.To.Add(new MailAddress(to));
        using var client = new SmtpClient(mail.Server, mail.Port) { EnableSsl = mail.Encrypt, UseDefaultCredentials = false };
        if (mail.Username is { Length: > 0 } && mail.Password is not null) client.Credentials = new NetworkCredential(mail.Username, _protector.Unprotect(mail.Password));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try { await client.SendMailAsync(message, limit.Token); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new IOException("The mail server did not answer in time."); }
    }
}
