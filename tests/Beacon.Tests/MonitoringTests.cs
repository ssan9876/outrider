using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server;
using Beacon.Server.Api;
using Beacon.Server.Data;
using Beacon.Server.Monitoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Beacon.Tests;

/// <summary>Accepts mail and keeps it.</summary>
public sealed class MailBox : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    public List<string> Messages { get; } = [];
    public bool Refuse { get; set; }
    public int Port { get; }

    public MailBox()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () => { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); });
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
            await using var writer = new StreamWriter(client.GetStream()) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 test");
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("RCPT") && Refuse) { await writer.WriteLineAsync("550 no such user"); continue; }
                if (line == "QUIT") { await writer.WriteLineAsync("221 bye"); return; }
                if (line != "DATA") { await writer.WriteLineAsync("250 ok"); continue; }
                await writer.WriteLineAsync("354 go");
                var text = new StringBuilder();
                while (await reader.ReadLineAsync() is { } part && part != ".") text.Append(part).Append('\n');
                lock (Messages) Messages.Add(Decode(text.ToString()));
                await writer.WriteLineAsync("250 kept");
            }
        }
    }

    private static string Decode(string raw)
    {
        var split = raw.IndexOf("\n\n", StringComparison.Ordinal);
        var body = raw[(split + 2)..];
        return raw[..split] + "\n\n" + (raw.Contains("base64", StringComparison.OrdinalIgnoreCase) ? Encoding.UTF8.GetString(Convert.FromBase64String(body.Replace("\n", "")))
            : body.Replace("=\n", "").Replace("=2E", ".").Replace("=0D=0A", "\n"));
    }

    public void Dispose() => _listener.Dispose();
}

public sealed class MonitoringTests(ServerFixture server) : JobTestBase(server), IClassFixture<ServerFixture>
{
    private AlertService Alerts => Server.Services.GetRequiredService<AlertService>();
    private async Task Check(DateTimeOffset now) => await Db(async db => { await Alerts.CheckAsync(db, now, default); return 0; });
    private static object Rules(params AlertKind[] on) => AlertService.Defaults.Select(d => new { kind = d.Kind.ToString(), on = on.Contains(d.Kind), d.Value });

    [Fact]
    public async Task Alerts_mail_only_what_is_new_and_close_by_themselves()
    {
        using var box = new MailBox();
        var (a, b) = (await Device("AL-A"), await Device("AL-B"));
        await Db(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.LowestDiskFreePercent, 50))); // Other tests share this server.
        object Mail(object? extra = null) => new { server = "127.0.0.1", port = box.Port, encrypt = false, from = "outrider@lab.test", to = new[] { "it@lab.test" } };
        (await Server.Admin.PutAsJsonAsync("/api/alerts/settings", new { rules = Rules(AlertKind.LowDisk), mail = Mail() })).EnsureSuccessStatusCode();
        (await Server.Admin.PostAsync("/api/alerts/test", null)).EnsureSuccessStatusCode();
        Assert.Contains("test message", Assert.Single(box.Messages));
        box.Messages.Clear();

        Task Disk(TestDevice d, double free) => Db(db => db.Devices.Where(x => x.Id == d.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LowestDiskFreePercent, free)));
        var now = DateTimeOffset.UtcNow;
        await Disk(a, 50); await Disk(b, 50);
        await Check(now);
        Assert.Empty(box.Messages);
        await Disk(a, 3);
        await Check(now); await Check(now.AddMinutes(5));
        Assert.Contains("AL-A", Assert.Single(box.Messages));
        await Disk(b, 4); // Within the hour, so it waits.
        await Check(now.AddMinutes(10));
        Assert.Single(box.Messages);
        box.Refuse = true;
        await Check(now.AddMinutes(61)); // The mail server refuses. Nothing is lost.
        Assert.Contains("mailError\":\"", await Server.Admin.GetStringAsync("/api/alerts/settings"));
        box.Refuse = false;
        await Check(now.AddMinutes(66));
        Assert.Equal(2, box.Messages.Count);
        Assert.Contains("AL-B", box.Messages[1]);
        Assert.DoesNotContain("AL-A", box.Messages[1]);
        await Disk(a, 50); await Disk(b, 50);
        await Check(now.AddMinutes(70));
        var list = await Get("/api/alerts");
        Assert.True(list[0].TryGetProperty("closedAt", out var closed) && closed.ValueKind == JsonValueKind.String);
        await Disk(a, 1); // Back again is news again.
        await Check(now.AddMinutes(200));
        Assert.Equal(3, box.Messages.Count);
    }

    [Fact]
    public async Task Every_kind_of_alert_can_be_found()
    {
        var device = await Device("KIND");
        var update = Guid.NewGuid();
        var old = DateTimeOffset.UtcNow.AddDays(-30);
        await Db(async db =>
        {
            var ring = new PatchRing { Name = "K", TargetJson = "{}", TimeZone = "UTC", Enabled = false };
            db.Rings.Add(ring);
            db.Updates.Add(new WindowsUpdate { Id = update, Title = "U", Category = "Security", FirstSeenAt = old });
            await db.SaveChangesAsync();
            db.Approvals.Add(new PatchApproval { UpdateId = update, RingId = ring.Id, At = old, By = "x" });
            db.DevicePatches.Add(new DevicePatch { DeviceId = device.Id, UpdateId = update, FirstSeenAt = old, State = PatchState.Missing });
            await db.SaveChangesAsync();
            await db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.RingId, ring.Id).SetProperty(d => d.LastSeenAt, old).SetProperty(d => d.LowestDiskFreePercent, 2).SetProperty(d => d.AgentUpdateError, "bad"));
            db.AddAudit("kim", "user.locked", "kim", ip: "10.0.0.9");
            await db.SaveChangesAsync();
            await db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.BackupError, "disk full"));
            return 0;
        });
        await Db(db => db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, DateTimeOffset.UtcNow)));
        var job = await Action([device]);
        Assert.Single(await Work(device));
        await Result(device, job, exitCode: 1);
        await Db(db => db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, old)));
        await Db(async db => { db.PortalRequests.Add(new PortalRequest { DeviceId = device.Id, PackageId = Guid.NewGuid(), PackageName = "App", UserSid = "S-1", UserName = "kim", RequestedAt = old }); return await db.SaveChangesAsync(); });
        (await Server.Admin.PutAsJsonAsync("/api/alerts/settings", new { rules = Rules(Enum.GetValues<AlertKind>()) })).EnsureSuccessStatusCode();
        await Check(DateTimeOffset.UtcNow);
        var open = await Db(db => db.Alerts.Where(a => a.ClosedAt == null).ToDictionaryAsync(a => a.Kind, a => string.Join(";", a.Subjects)));
        Assert.Equal(Enum.GetValues<AlertKind>().Order(), open.Keys.Order());
        foreach (var kind in new[] { AlertKind.Offline, AlertKind.LowDisk, AlertKind.Unpatched, AlertKind.AgentUpdate, AlertKind.FailedJobs }) Assert.Contains("KIND", open[kind]);
        Assert.Contains("disk full", open[AlertKind.Server]);
        Assert.Contains("10.0.0.9", open[AlertKind.SignIn]);
        Assert.Contains("10.0.0.9", await Server.Admin.GetStringAsync("/api/alerts"));
        Assert.DoesNotContain("10.0.0.9", await (await SignedIn("Viewer")).GetStringAsync("/api/alerts"));
        (await Server.Admin.PutAsJsonAsync("/api/alerts/settings", new { rules = Rules() })).EnsureSuccessStatusCode();
        await Check(DateTimeOffset.UtcNow);
        Assert.False(await Db(db => db.Alerts.AnyAsync(a => a.ClosedAt == null)));
    }

    [Fact]
    public async Task Mail_passwords_are_kept_safe()
    {
        async Task<HttpStatusCode> Save(object mail) => (await Server.Admin.PutAsJsonAsync("/api/alerts/settings", new { rules = Rules(), mail })).StatusCode;
        string[] to = ["it@lab.test"];
        Assert.Equal(HttpStatusCode.BadRequest, await Save(new { server = "mail.lab", port = 587, encrypt = false, from = "o@lab.test", to, username = "o", password = "s3cret-mail" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Save(new { server = "mail.lab", port = 587, encrypt = true, from = "o@lab.test\r\nBcc: x@y", to, username = "o", password = "s3cret-mail" }));
        Assert.Equal(HttpStatusCode.NoContent, await Save(new { server = "mail.lab", port = 587, encrypt = true, from = "o@lab.test", to, username = "o", password = "s3cret-mail" }));
        foreach (var page in new[] { "alerts/settings", "settings", "audit" })
        {
            var text = await Server.Admin.GetStringAsync("/api/" + page);
            Assert.DoesNotContain("s3cret-mail", text);
            Assert.DoesNotContain("CfDJ8", text); // Not in its encrypted form either
        }
        Assert.DoesNotContain("s3cret-mail", (await Db(db => db.SettingsAsync())).MailJson!);
        Assert.Equal(HttpStatusCode.NoContent, await Save(new { server = "mail.lab", port = 587, encrypt = true, from = "new@lab.test", to, username = "o" })); // Kept
        Assert.Equal(HttpStatusCode.BadRequest, await Save(new { server = "evil.lab", port = 587, encrypt = true, from = "o@lab.test", to, username = "o" })); // but never for another server
        Assert.Equal(HttpStatusCode.NoContent, (await Server.Admin.PutAsJsonAsync("/api/alerts/settings", new { rules = Rules() })).StatusCode);
    }

    // ---- Reports and charts ----

    [Fact]
    public async Task Reports_are_correct_and_safe_to_open()
    {
        var device = await Device("=cmd|' /C calc'!A0");
        await device.Client.PostAsync("/agent/inventory", new InventoryReport { Hash = "h", Inventory = new Inventory { OsName = "Windows 11, \"Pro\"", Disks = [new("C:", null, "NTFS", 1000, 125)], Software = [new("Tool", "1.0", "Lab", "20260101"), new("Tool", "1.0", "Lab", null)] } }, default);
        foreach (var name in new[] { "devices", "software", "installations", "patching", "updates" }) Assert.True((await Get($"/api/reports/{name}")).GetProperty("columns").GetArrayLength() > 3, name);
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        await device.Client.PostAsync("/agent/patches", new PatchReport([new(ids[0], "S", null, "Security", null, 1, null, false, false), new(ids[1], "R", null, "Rollup", null, 1, null, false, false), new(ids[2], "O", null, "Security", null, 1, null, true, false)], false, null, null, null), default);
        Assert.Contains("'=cmd|' /C calc'!A0,Missing security updates,,1,2,0,0,No,", await Server.Admin.GetStringAsync("/api/reports/patching?format=csv")); // Optional ones do not count.
        Assert.Equal(HttpStatusCode.NotFound, (await Server.Admin.GetAsync("/api/reports/nothing")).StatusCode);
        var response = await Server.Admin.GetAsync("/api/reports/devices?format=csv");
        Assert.Contains("outrider-devices-", response.Content.Headers.ContentDisposition!.FileName);
        var row = (await response.Content.ReadAsStringAsync()).Split("\r\n").Single(l => l.Contains("calc"));
        Assert.StartsWith("'=cmd", row);
        Assert.Contains("\"Windows 11, \"\"Pro\"\"\"", row);
        Assert.Contains(",12.5,", row);
        Assert.Contains("Tool,1.0,Lab,1", await Server.Admin.GetStringAsync("/api/reports/software?format=csv")); // One device, listed twice
        Assert.Equal("'-1", MonitoringApi.Cell("-1"));
        Assert.Equal("-1", MonitoringApi.Cell(-1));

        await Db(async db => { await Alerts.CountDayAsync(db, DateTimeOffset.UtcNow); await Alerts.CountDayAsync(db, DateTimeOffset.UtcNow); await Alerts.CountDayAsync(db, DateTimeOffset.UtcNow.AddDays(-1)); return 0; });
        Assert.Equal(2, (await Get("/api/dashboard/trend")).GetArrayLength());
    }

    // ---- Backups ----

    [Fact]
    public async Task A_backup_brings_everything_back_on_a_new_server()
    {
        var options = Server.Services.GetRequiredService<ServerOptions>();
        var device = await Device("BACKED-UP");
        var library = Directory.CreateDirectory(Path.Combine(options.DataDirectory, "packages")).FullName;
        var package = new string('a', 64);
        await File.WriteAllTextAsync(Path.Combine(library, package), "installer");
        (await Server.Admin.PostAsync("/api/backups", null)).EnsureSuccessStatusCode();
        var listed = await Get("/api/backups");
        var file = Path.Combine(listed.GetProperty("folder").GetString()!, listed.GetProperty("files")[0].GetProperty("name").GetString()!);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        await using (var zip = new GZipStream(File.OpenRead(file), CompressionMode.Decompress))
        await using (var tar = new TarReader(zip))
        {
            var names = new List<string>();
            while (await tar.GetNextEntryAsync() is { } entry) names.Add(entry.Name);
            Assert.Contains("database.dump", names);
            Assert.Contains("data/certs/ca.key", names);
            Assert.DoesNotContain(names, n => n.Contains("backups") || n.Contains("packages") || n.Contains("setup-token"));
        }

        // Another machine with an empty database and its own settings.
        var admin = Environment.GetEnvironmentVariable("BEACON_TEST_DB")!;
        var name = $"beacon_restore_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", connection)) await create.ExecuteNonQueryAsync();
        var folder = Directory.CreateTempSubdirectory("beacon-restore").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "settings.json"), "mine");
            var next = new ServerOptions { DataDirectory = folder, Database = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString, ConsolePort = 1 };
            var backups = new Backups(next);
            await Assert.ThrowsAsync<InvalidOperationException>(() => new Backups(new ServerOptions { DataDirectory = folder, Database = next.Database, ConsolePort = Server.ConsolePort }).RestoreAsync(file, _ => { }, default)); // Still running
            await backups.RestoreAsync(file, _ => { }, default);
            await backups.RestoreAsync(file, _ => { }, default); // And over an existing one, which is saved first.
            Assert.Single(backups.List());
            Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(folder, "settings.json")));
            Assert.Equal(await File.ReadAllTextAsync(Path.Combine(options.DataDirectory, "certs", "ca.key")), await File.ReadAllTextAsync(Path.Combine(folder, "certs", "ca.key")));
            Assert.Equal("installer", await File.ReadAllTextAsync(Path.Combine(folder, "packages", package)));
            Assert.Empty(Directory.EnumerateDirectories(folder, "restore-*"));
            await using var db = new BeaconDb(new DbContextOptionsBuilder<BeaconDb>().UseNpgsql(next.Database).Options);
            Assert.Equal(device.Id, (await db.Devices.SingleAsync(d => d.Hostname == "BACKED-UP")).Id);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());

            var broken = Path.Combine(folder, "broken.tar.gz");
            await File.WriteAllBytesAsync(broken, (await File.ReadAllBytesAsync(file))[..2000]);
            await Assert.ThrowsAnyAsync<Exception>(() => backups.RestoreAsync(broken, _ => { }, default));
            Assert.Equal(1, await db.Devices.CountAsync(d => d.Hostname == "BACKED-UP")); // A damaged file changes nothing.
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
            Directory.Delete(folder, true);
        }
    }
}
