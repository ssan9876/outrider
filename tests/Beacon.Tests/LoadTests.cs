using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Patching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Beacon.Tests;

/// <summary>Simulates 1,000 devices, each with its own address and certificate. Every check-in opens a new TLS connection,
/// because real agents are quiet for a minute between check-ins and rarely keep one open.</summary>
[Trait("Category", "Load")]
public sealed class LoadTests(ServerFixture server, ITestOutputHelper output) : IClassFixture<ServerFixture>
{
    private const int Devices = 1000;

    [Fact]
    public async Task Thousand_devices()
    {
        var config = await server.CreateKey(Devices);
        var devices = new HttpClient[Devices];
        await Measure("Enroll, 50 at a time", Devices, 50, async i =>
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var anonymous = Client(i, null);
            using var response = await anonymous.PostAsJsonAsync("/agent/enroll", new EnrollRequest(
                config.EnrollmentKey!, TestDevice.Csr(key), $"PC-{i:0000}", Guid.NewGuid().ToString(), "Windows 11 Pro", "0.1.0"));
            response.EnsureSuccessStatusCode();
            devices[i] = Client(i, TestDevice.Bind((await response.Content.ReadFromJsonAsync<EnrollResponse>())!.CertificatePem, key));
        });
        var software = Enumerable.Range(0, 150).Select(n => new SoftwareInfo($"Program {n}", $"{n}.0", "Example Ltd", "20260101")).ToList();
        await Measure("First inventory, 150 programs each, 50 at a time", Devices, 50, async i =>
        {
            using var response = await devices[i].PostAsJsonAsync("/agent/inventory", new InventoryReport
            {
                Hash = "h", Inventory = new Inventory { OsName = "Windows 11 Pro", Disks = [new("C:", null, "NTFS", 500, 200)], Software = software },
            });
            response.EnsureSuccessStatusCode();
        });

        // The worst case: every agent arrives in the same instant.
        var burst = Measure("Check-in, all at once", Devices, Devices, i => CheckIn(devices[i]));
        var dashboard = Stopwatch.StartNew();
        (await server.Admin.GetAsync("/api/dashboard")).EnsureSuccessStatusCode();
        output.WriteLine($"Dashboard during the burst: {dashboard.ElapsedMilliseconds} ms");
        Assert.True(await burst < TimeSpan.FromSeconds(30), "The burst should clear well within one check-in interval.");

        // Normal running: 1,000 devices spread over a minute is about 17 per second.
        var steady = new List<Task<double>>();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 340; i++)
        {
            var due = TimeSpan.FromSeconds(i / 17.0) - clock.Elapsed;
            if (due > TimeSpan.Zero) await Task.Delay(due);
            steady.Add(Timed(() => CheckIn(devices[i])));
        }
        Report("Check-in at 17 per second", await Task.WhenAll(steady), clock.Elapsed);

        var list = Stopwatch.StartNew();
        (await server.Admin.GetAsync("/api/devices?search=PC-05")).EnsureSuccessStatusCode();
        output.WriteLine($"Device search: {list.ElapsedMilliseconds} ms");

        // Every device holds a live connection and answers one question for the whole fleet.
        var waiting = devices.Select(d => d.PostAsJsonAsync("/agent/work", new { })).ToList();
        var signal = server.Services.GetRequiredService<WorkSignal>();
        var ids = await Db(db => db.Devices.Select(d => d.Id).ToListAsync());
        clock.Restart();
        while (!ids.All(signal.IsConnected))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "Not every live connection opened.");
            await Task.Delay(50);
        }
        output.WriteLine($"{Devices} live connections opened in {clock.Elapsed.TotalSeconds:0.0} s");
        clock.Restart();
        using var asked = await server.Admin.PostAsJsonAsync("/api/jobs", new { kind = "Question", builtIn = "uptime", target = new { all = true }, expectedDevices = Devices });
        Assert.True(asked.IsSuccessStatusCode, await asked.Content.ReadAsStringAsync());
        var job = (await asked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        output.WriteLine($"Question signed and saved for every device: {clock.Elapsed.TotalSeconds:0.0} s");
        await Measure("Answer", Devices, Devices, async i =>
        {
            using var work = await waiting[i];
            Assert.Equal(job, Assert.Single((await work.Content.ReadFromJsonAsync<WorkResponse>())!.Jobs).JobId);
            using var response = await devices[i].PostAsJsonAsync($"/agent/jobs/{job}/result", new JobResult(0, $"{i % 7}", false, null, 100));
            response.EnsureSuccessStatusCode();
        });
        output.WriteLine($"From asking to the last answer: {clock.Elapsed.TotalSeconds:0.0} s");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "Answers should arrive within seconds.");
        var answers = await server.Admin.GetFromJsonAsync<JsonElement>($"/api/jobs/{job}/answers");
        Assert.Equal(7, answers.GetProperty("total").GetInt32());
        Assert.Equal(Devices, answers.GetProperty("items").EnumerateArray().Sum(a => a.GetProperty("count").GetInt32()));

        // Every device installs the same software: it asks for work until its turn comes, downloads, and reports.
        await Db(db => db.Devices.ExecuteUpdateAsync(u => u.SetProperty(d => d.AgentVersion, "0.5.0")));
        using var uploaded = await server.Admin.PostAsync("/api/software/files", new ByteArrayContent(RandomNumberGenerator.GetBytes(2_000_000)));
        var sha256 = (await uploaded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sha256").GetString();
        using var package = await server.Admin.PostAsJsonAsync("/api/software", new { name = "Load", fileName = "a.msi", sha256, installCommand = "a", timeoutMinutes = 10 });
        var packageId = (await package.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        clock.Restart();
        using var deployed = await server.Admin.PostAsJsonAsync("/api/deployments", new { packageId, target = new { all = true }, expectedDevices = Devices, expiresMinutes = 60, maxConcurrent = 50, retries = 0 });
        Assert.True(deployed.IsSuccessStatusCode, await deployed.Content.ReadAsStringAsync());
        var deployment = (await deployed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        int installing = 0, most = 0, busy = 0;
        await Measure("Install, 2 MB, 50 at a time", Devices, Devices, async i =>
        {
            List<JobOrder> orders;
            do
            {
                using var work = await devices[i].PostAsJsonAsync("/agent/work", new { });
                work.EnsureSuccessStatusCode();
                orders = (await work.Content.ReadFromJsonAsync<WorkResponse>())!.Jobs;
            } while (orders.Count == 0);
            var now = Interlocked.Increment(ref installing);
            lock (devices) most = Math.Max(most, now);
            (await devices[i].PostAsJsonAsync($"/agent/jobs/{deployment}/started", new { })).EnsureSuccessStatusCode();
            while (true)
            {
                using var file = await devices[i].GetAsync($"/agent/jobs/{deployment}/file");
                if (file.StatusCode == HttpStatusCode.ServiceUnavailable) { Interlocked.Increment(ref busy); await Task.Delay(200); continue; }
                Assert.Equal(2_000_000, (await file.Content.ReadAsByteArrayAsync()).Length);
                break;
            }
            Interlocked.Decrement(ref installing);
            (await devices[i].PostAsJsonAsync($"/agent/jobs/{deployment}/result", new JobResult(0, "", false, null, 100, Succeeded: true))).EnsureSuccessStatusCode();
        });
        output.WriteLine($"Most devices installing at once: {most}. Told to wait for a download: {busy} times");
        Assert.True(most <= 50);
        Assert.Equal(Devices, await Db(db => db.JobDevices.CountAsync(t => t.JobId == deployment && t.Status == JobDeviceStatus.Succeeded)));

        // Every device reports the same new updates at once, as after a Patch Tuesday, and then one ring installs them.
        await Db(db => db.Devices.ExecuteUpdateAsync(u => u.SetProperty(d => d.AgentVersion, "0.6.0")));
        var missing = Enumerable.Range(0, 20).Select(n => new UpdateInfo(Guid.NewGuid(), $"Update {n}", $"KB{n}", UpdateCategories.Security, null, 1000, DateTimeOffset.UtcNow, false, false)).ToList();
        await Measure("Update report, all at once", Devices, Devices, async i =>
            (await devices[i].PostAsJsonAsync("/agent/patches", new PatchReport([.. missing.OrderBy(_ => Random.Shared.Next())], false, null, null, null))).EnsureSuccessStatusCode());
        Assert.Equal(20 * Devices, await Db(db => db.DevicePatches.CountAsync()));
        using var saved = await server.Admin.PostAsJsonAsync("/api/patching/rings", new { name = "Load", enabled = true, target = new { all = true }, days = new[] { 0, 1, 2, 3, 4, 5, 6 }, startMinute = 0, durationMinutes = 60, timeZone = "UTC", restart = "Never", noticeMinutes = 15, autoApprove = true });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        clock.Restart();
        await Db(async db => { await server.Services.GetRequiredService<PatchService>().SweepAsync(db, new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(1).AddMinutes(5), default); return 0; });
        output.WriteLine($"Opening a window for every device: {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        (await server.Admin.GetAsync("/api/patching/updates")).EnsureSuccessStatusCode();
        output.WriteLine($"Update list: {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        (await server.Admin.GetAsync("/api/patching/rings")).EnsureSuccessStatusCode();
        output.WriteLine($"Ring list: {clock.ElapsedMilliseconds} ms");
        // Someone who is limited to 500 of the devices, the reports, and the regular checks.
        var half = await (await server.Admin.PostAsJsonAsync("/api/groups", new { name = "Half", deviceIds = ids.Take(500) })).Content.ReadFromJsonAsync<JsonElement>();
        (await server.Admin.PostAsJsonAsync("/api/users", new { username = "half", password = ServerFixture.AdminPassword, role = "Operator", scopeGroupIds = new[] { half.GetProperty("id").GetGuid() } })).EnsureSuccessStatusCode();
        var limited = server.Browser();
        (await limited.PostAsJsonAsync("/api/auth/login", new { username = "half", password = ServerFixture.AdminPassword })).EnsureSuccessStatusCode();
        foreach (var (who, client) in new[] { ("everyone", server.Admin), ("limited", limited) })
            foreach (var page in new[] { "dashboard", "devices", "patching/updates", "reports/patching", "reports/installations?format=csv" })
                output.WriteLine($"{page} for {who}: {await Timed(async () => (await client.GetAsync("/api/" + page)).EnsureSuccessStatusCode()):0} ms");
        output.WriteLine($"Alert check: {await Timed(async () => { await using var scope = server.Services.CreateAsyncScope(); await server.Services.GetRequiredService<Beacon.Server.Monitoring.AlertService>().CheckAsync(scope.ServiceProvider.GetRequiredService<BeaconDb>(), DateTimeOffset.UtcNow, default); }):0} ms");

        await Measure("Updates delivered and reported", Devices, Devices, async i =>
        {
            using var work = await devices[i].PostAsJsonAsync("/agent/work", new { });
            var order = Assert.Single((await work.Content.ReadFromJsonAsync<WorkResponse>())!.Jobs);
            Assert.Equal(20, PatchOrder.Parse(order.Patches!).Updates.Count);
            (await devices[i].PostAsJsonAsync($"/agent/jobs/{order.JobId}/result", new JobResult(null, "", false, null, 100, Succeeded: true, Patches: [.. missing.Select(m => new PatchOutcome(m.Id, true, null, false))]))).EnsureSuccessStatusCode();
        });
        Assert.Equal(20 * Devices, await Db(db => db.DevicePatches.CountAsync(p => p.State == PatchState.Installed)));
        foreach (var device in devices) device.Dispose();
    }

    private async Task<T> Db<T>(Func<BeaconDb, Task<T>> action)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<BeaconDb>());
    }

    private static async Task CheckIn(HttpClient device)
    {
        using var response = await device.PostAsJsonAsync("/agent/checkin", new CheckInRequest("PC", "0.1.0", DateTimeOffset.UtcNow, "LAB\\sam", "h"));
        response.EnsureSuccessStatusCode();
        Assert.False((await response.Content.ReadFromJsonAsync<CheckInResponse>())!.SendInventory);
    }

    private HttpClient Client(int index, X509Certificate2? certificate)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            // Linux accepts any 127.x address, which gives each device its own, as on a real network.
            ConnectCallback = async (_, cancel) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                socket.Bind(new IPEndPoint(new IPAddress([127, 1, (byte)(index / 250), (byte)(index % 250 + 1)]), 0));
                await socket.ConnectAsync(IPAddress.Loopback, server.AgentPort, cancel);
                return new NetworkStream(socket, true);
            },
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        if (certificate is not null) handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate;
        return new HttpClient(handler) { BaseAddress = new Uri($"https://localhost:{server.AgentPort}"), Timeout = TimeSpan.FromSeconds(100) };
    }

    private async Task<TimeSpan> Measure(string name, int count, int parallel, Func<int, Task> action)
    {
        var clock = Stopwatch.StartNew();
        using var gate = new SemaphoreSlim(parallel);
        var times = await Task.WhenAll(Enumerable.Range(0, count).Select(async i =>
        {
            await gate.WaitAsync();
            try { return await Timed(() => action(i)); }
            finally { gate.Release(); }
        }));
        Report(name, times, clock.Elapsed);
        return clock.Elapsed;
    }

    private static async Task<double> Timed(Func<Task> action)
    {
        var clock = Stopwatch.StartNew();
        await action();
        return clock.Elapsed.TotalMilliseconds;
    }

    private void Report(string name, double[] times, TimeSpan total)
    {
        Array.Sort(times);
        output.WriteLine($"{name}: {times.Length} in {total.TotalSeconds:0.0} s, median {times[times.Length / 2]:0} ms, 95% under {times[times.Length * 95 / 100]:0} ms, slowest {times[^1]:0} ms");
    }
}
