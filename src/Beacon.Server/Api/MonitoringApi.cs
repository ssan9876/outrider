using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Beacon.Server.Data;
using Beacon.Server.Monitoring;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

/// <param name="Password">Null keeps the saved one. An empty text removes it.</param>
public sealed record MailRequest(string Server, int Port, bool Encrypt, string From, List<string> To, string? Username, string? Password);
public sealed record AlertSettingsRequest(List<AlertRule> Rules, MailRequest? Mail);
public sealed record BackupSettingsRequest(bool Backups);

/// <summary>Alerts, reports, charts and backups.</summary>
public static class MonitoringApi
{
    public static void Map(RouteGroupBuilder api, RouteGroupBuilder admin)
    {
        api.MapGet("/alerts", ListAlerts).ForAllDevices();
        admin.MapGet("/alerts/settings", async (BeaconDb db) =>
        {
            var settings = await db.SettingsAsync();
            var mail = AlertService.Mail(settings);
            return new { rules = AlertService.Rules(settings), settings.MailError, mail = mail is null ? null : new { mail.Server, mail.Port, mail.Encrypt, mail.From, mail.To, mail.Username, hasPassword = mail.Password is not null } };
        });
        admin.MapPut("/alerts/settings", SaveAlerts);
        admin.MapPost("/alerts/test", async (BeaconDb db, AlertService alerts, HttpContext http) =>
        {
            if (AlertService.Mail(await db.SettingsAsync()) is not { } mail) return AdminApi.Problem("Save a mail server first.", 409);
            try { await alerts.SendTestAsync(mail, http.RequestAborted); return Results.NoContent(); }
            catch (Exception e) when (e is SmtpException or IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException) { return AdminApi.Problem($"The mail could not be sent. {(e.InnerException ?? e).Message}", 409); }
        });
        api.MapGet("/dashboard/trend", async (BeaconDb db) => await db.DailyStats.AsNoTracking().OrderByDescending(d => d.Day).Take(90).OrderBy(d => d.Day).ToListAsync()).ForAllDevices();
        api.MapGet("/reports/{name}", Report);
        admin.MapGet("/backups", async (BeaconDb db, Backups backups) =>
        {
            var settings = await db.SettingsAsync();
            return new { settings.Backups, settings.BackupError, backups.Folder, files = backups.List().Select(f => new { f.Name, size = f.Length, at = f.LastWriteTimeUtc }) };
        });
        admin.MapPut("/backups", async (BackupSettingsRequest request, BeaconDb db, HttpContext http) =>
        {
            var settings = await db.SettingsAsync();
            if (settings.Backups != request.Backups) db.AddAudit(http.Actor(), "settings.updated", "Settings", $"Nightly backup: {(request.Backups ? "on" : "off")}", http.ClientIp());
            settings.Backups = request.Backups;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
        admin.MapPost("/backups", async (BeaconDb db, AlertService monitor, HttpContext http) =>
        {
            db.AddAudit(http.Actor(), "backup.started", "Backup", ip: http.ClientIp());
            // Not tied to the request: closing the page must not leave half a backup.
            return await monitor.BackUpNowAsync(db, default) is { } problem ? AdminApi.Problem(problem, 409) : Results.NoContent();
        });
    }

    // ---- Alerts ----

    private static async Task<IResult> ListAlerts(BeaconDb db, HttpContext http) => Results.Ok((await db.Alerts.AsNoTracking()
        // Who was locked out and from where is part of the audit log, which only administrators may read.
        .Where(a => a.Kind != AlertKind.SignIn || http.User.IsInRole(nameof(UserRole.Administrator))).OrderBy(a => a.ClosedAt != null).ThenByDescending(a => a.OpenedAt).Take(100).ToListAsync()).Select(a => new
    {
        a.Id, a.Kind, title = AlertService.Title(a.Kind), a.OpenedAt, a.ClosedAt, a.MailedAt, count = a.Subjects.Count,
        subjects = a.Subjects.Take(200).Select(s => s.Split('|', 2) is var part ? new { deviceId = a.Kind is AlertKind.Offline or AlertKind.LowDisk or AlertKind.Unpatched or AlertKind.AgentUpdate ? part[0] : null, text = part[1] } : null),
    }));

    private static async Task<IResult> SaveAlerts(AlertSettingsRequest request, BeaconDb db, AlertService alerts, HttpContext http)
    {
        if (request.Rules is null || request.Rules.Any(r => !Enum.IsDefined(r.Kind)) || request.Rules.DistinctBy(r => r.Kind).Count() != request.Rules.Count) return AdminApi.Problem("Unknown alert.");
        if (request.Rules.Any(r => r.Kind is AlertKind.LowDisk or AlertKind.Server ? r.Value is < 1 or > 50 : r.Kind is AlertKind.Offline or AlertKind.Unpatched && r.Value is < 1 or > 365)) return AdminApi.Problem("Choose between 1 and 365 days, and between 1 and 50 percent.");
        var settings = await db.SettingsAsync();
        MailSettings? mail = null;
        if (request.Mail is { } m)
        {
            var old = AlertService.Mail(settings);
            var user = AgentApi.Clean(m.Username, 200);
            var to = (m.To ?? []).Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
            if (Uri.CheckHostName(m.Server?.Trim()) == UriHostNameType.Unknown || m.Port is < 1 or > 65535) return AdminApi.Problem("Enter the mail server's name or IP address and its port.");
            if (!MailAddress.TryCreate(m.From, out _) || to.Count is 0 or > 20 || to.Any(t => !MailAddress.TryCreate(t, out _))) return AdminApi.Problem("Enter valid mail addresses, and between 1 and 20 recipients.");
            // A saved password must not go to a server that someone enters later.
            var same = old is not null && old.Server.Equals(m.Server!.Trim(), StringComparison.OrdinalIgnoreCase) && old.Port == m.Port && old.Username == user;
            var password = user is null || m.Password == "" ? null : m.Password is not null ? alerts.Protect(m.Password) : same ? old!.Password : null;
            if (user is not null && password is null) return AdminApi.Problem("Enter the password of the mail account again.");
            if (password is not null && !m.Encrypt) return AdminApi.Problem("Without encryption the password could be read on the network. Turn encryption on, or use a mail server that needs no sign-in.");
            mail = new MailSettings(m.Server!.Trim(), m.Port, m.Encrypt, m.From.Trim(), to, user, password);
        }
        settings.AlertRulesJson = JsonSerializer.Serialize(request.Rules);
        settings.MailJson = mail is null ? null : JsonSerializer.Serialize(mail);
        settings.MailError = null;
        db.AddAudit(http.Actor(), "alerts.settings", "Alerts", mail is null ? "No mail" : $"Mail to {string.Join(", ", mail.To)} through {mail.Server}", http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    // ---- Reports ----

    private sealed record Table(string[] Columns, List<object?[]> Rows);

    private static async Task<IResult> Report(string name, BeaconDb db, HttpContext http, Guid? groupId, string? format)
    {
        var devices = db.Devices.AsNoTracking().Where(d => d.Status == DeviceStatus.Active);
        if (groupId is not null)
        {
            if (await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == groupId) is not { } group) return AdminApi.Problem("That group no longer exists.", 404);
            devices = Jobs.Targeting.InGroup(db, devices, group);
        }
        var table = name switch { "devices" => await DeviceTable(db, devices), "software" => await SoftwareTable(db, devices), "installations" => await InstallationTable(db, devices), "patching" => await PatchTable(db, devices), "updates" => await UpdateTable(db, devices), _ => null };
        if (table is null) return Results.NotFound();
        if (format != "csv") return Results.Ok(new { table.Columns, total = table.Rows.Count, rows = table.Rows.Take(100) });
        db.AddAudit(http.Actor(), "report.downloaded", name, $"{table.Rows.Count:N0} rows", http.ClientIp());
        await db.SaveChangesAsync();
        var text = new StringBuilder("\uFEFF"); // Excel needs this mark to recognize UTF-8.
        foreach (var row in table.Rows.Prepend(table.Columns)) text.AppendJoin(',', row.Select(Cell)).Append("\r\n");
        return Results.Text(text.ToString(), "text/csv", Encoding.UTF8) is var result ? new Named(result, $"outrider-{name}-{DateTime.Now:yyyy-MM-dd}.csv") : result;
    }

    private sealed class Named(IResult inner, string file) : IResult
    {
        public Task ExecuteAsync(HttpContext http)
        {
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"{file}\"";
            return inner.ExecuteAsync(http);
        }
    }

    /// <summary>Device and program names come from devices, so a cell must never start a formula in a spreadsheet.</summary>
    public static string Cell(object? value)
    {
        if (value is int or long or double) return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
        var text = value switch { null => "", DateTimeOffset at => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm"), bool b => b ? "Yes" : "No", _ => value.ToString()! };
        if (text.Length > 0 && "=+-@\t\r".Contains(text[0])) text = "'" + text;
        return text.IndexOfAny([',', '"', '\r', '\n']) < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";
    }

    private static async Task<Table> DeviceTable(BeaconDb db, IQueryable<Device> devices) => new(
        ["Device", "Last seen (UTC)", "Signed-in user", "Operating system", "Version", "Domain", "Manufacturer", "Model", "Serial number", "IP address", "Lowest free disk %", "Tags", "Agent", "Enrolled (UTC)"],
        [.. (await devices.OrderBy(d => d.Hostname).Select(d => new { d.Hostname, d.LastSeenAt, d.LoggedOnUser, d.OsName, d.OsVersion, d.Domain, d.Manufacturer, d.Model, d.SerialNumber, d.LastIp, d.LowestDiskFreePercent, d.Tags, d.AgentVersion, d.EnrolledAt }).ToListAsync())
            .Select(d => new object?[] { d.Hostname, d.LastSeenAt, d.LoggedOnUser, d.OsName, d.OsVersion, d.Domain, d.Manufacturer, d.Model, d.SerialNumber, d.LastIp, d.LowestDiskFreePercent is { } p ? Math.Round(p, 1) : null, string.Join("; ", d.Tags), d.AgentVersion, d.EnrolledAt })]);

    private static async Task<Table> SoftwareTable(BeaconDb db, IQueryable<Device> devices) => new(["Program", "Version", "Publisher", "Devices"],
        [.. (await db.Software.AsNoTracking().Where(s => devices.Any(d => d.Id == s.DeviceId)).GroupBy(s => new { s.Name, s.Version, s.Publisher })
            .Select(g => new { g.Key.Name, g.Key.Version, g.Key.Publisher, Count = g.Select(s => s.DeviceId).Distinct().Count() }).OrderBy(g => g.Name).ThenBy(g => g.Version).ToListAsync())
            .Select(g => new object?[] { g.Name, g.Version, g.Publisher, g.Count })]);

    private static async Task<Table> InstallationTable(BeaconDb db, IQueryable<Device> devices) => new(["Device", "Program", "Version", "Publisher", "Installed"],
        [.. (await db.Software.AsNoTracking().Join(devices, s => s.DeviceId, d => d.Id, (s, d) => new { d.Hostname, s.Name, s.Version, s.Publisher, s.InstallDate }).OrderBy(s => s.Hostname).ThenBy(s => s.Name).ToListAsync())
            .Select(s => new object?[] { s.Hostname, s.Name, s.Version, s.Publisher, s.InstallDate })]);

    private static async Task<Table> PatchTable(BeaconDb db, IQueryable<Device> devices)
    {
        // Counted in one pass over all updates. Asking for each device separately took seconds with 1,000 devices.
        var updates = db.Updates.Where(u => !u.Declined && !u.Optional);
        var missing = await (from p in db.DevicePatches where p.State == PatchState.Missing join u in updates on p.UpdateId equals u.Id join d in db.Devices on p.DeviceId equals d.Id
                             select new { p.DeviceId, Security = u.Category == Beacon.Contracts.UpdateCategories.Security || u.Category == Beacon.Contracts.UpdateCategories.Critical, Approved = db.Approvals.Any(a => a.UpdateId == p.UpdateId && a.RingId == d.RingId) })
            .GroupBy(x => x.DeviceId).Select(g => new { g.Key, All = g.Count(), Security = g.Count(x => x.Security), Approved = g.Count(x => x.Approved) }).ToDictionaryAsync(g => g.Key);
        var failed = await db.DevicePatches.Where(p => p.Error != null).GroupBy(p => p.DeviceId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);
        var rings = await db.Rings.ToDictionaryAsync(r => r.Id, r => r.Name);
        var rows = (await devices.OrderBy(d => d.Hostname).Select(d => new { d.Id, d.Hostname, d.Platform, d.RingId, d.PatchScanAt, d.RestartPending, d.PatchManager }).ToListAsync()).Select(d =>
        {
            var m = missing.GetValueOrDefault(d.Id);
            return new { d.Hostname, d.Platform, d.PatchScanAt, d.RestartPending, d.PatchManager, ring = d.RingId is { } id ? rings.GetValueOrDefault(id) : null, missing = m?.All ?? 0, security = m?.Security ?? 0, approved = m?.Approved ?? 0, failed = failed.GetValueOrDefault(d.Id) };
        });
        return new(["Device", "State", "Ring", "Missing security updates", "Missing updates", "Approved and still missing", "Failed", "Restart needed", "Last check (UTC)", "Managed by"],
            [.. rows.Select(d => new object?[] { d.Hostname, d.Platform == DevicePlatform.Linux ? "Linux, not covered" : d.PatchScanAt is null ? "Not checked yet" : d.security > 0 ? "Missing security updates" : d.RestartPending ? "Restart needed" : d.missing > 0 ? "Missing other updates" : "Up to date",
                d.ring, d.security, d.missing, d.approved, d.failed, d.RestartPending, d.PatchScanAt, d.PatchManager })]);
    }

    private static async Task<Table> UpdateTable(BeaconDb db, IQueryable<Device> devices)
    {
        var states = db.DevicePatches.Where(p => devices.Any(d => d.Id == p.DeviceId));
        var rows = await db.Updates.AsNoTracking().Where(u => states.Any(p => p.UpdateId == u.Id)).OrderByDescending(u => u.ReleasedAt).ThenBy(u => u.Title).Select(u => new
        {
            u.Title, u.Kb, u.Category, u.ReleasedAt, u.Declined, missing = states.Count(p => p.UpdateId == u.Id && p.State == PatchState.Missing), restart = states.Count(p => p.UpdateId == u.Id && p.State == PatchState.RestartNeeded),
            installed = states.Count(p => p.UpdateId == u.Id && p.State == PatchState.Installed), failed = states.Count(p => p.UpdateId == u.Id && p.Error != null),
        }).ToListAsync();
        return new(["Update", "KB", "Category", "Released (UTC)", "Declined", "Missing on", "Restart needed on", "Installed on", "Failed on"],
            [.. rows.Select(u => new object?[] { u.Title, u.Kb, u.Category, u.ReleasedAt, u.Declined, u.missing, u.restart, u.installed, u.failed })]);
    }
}
