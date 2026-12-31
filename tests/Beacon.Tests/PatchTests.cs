using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Beacon.Agent;
using Beacon.Contracts;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Patching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Beacon.Tests;

public sealed class PatchTests(ServerFixture server) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => Db(async db => { await db.Rings.ExecuteDeleteAsync(); return 0; });
    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<T> Db<T>(Func<BeaconDb, Task<T>> action)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<BeaconDb>());
    }

    private Task Sweep(DateTimeOffset? now = null) => Db(async db =>
    {
        await server.Services.GetRequiredService<PatchService>().SweepAsync(db, now ?? DateTimeOffset.UtcNow, default);
        return 0;
    });

    private static Task<CheckInResponse> CheckIn(TestDevice device, string name, string agent = "0.6.0") =>
        device.Client.PostAsync<CheckInRequest, CheckInResponse>("/agent/checkin", new CheckInRequest(name, agent, null, null, null), default);

    private async Task<TestDevice> Device(string name, string agent = "0.6.0")
    {
        var device = await ServerFixture.Enroll(await server.CreateKey(), name);
        await CheckIn(device, name, agent);
        return device;
    }

    private static UpdateInfo Update(string category = "Security", bool optional = false, bool restart = false, string? title = null) =>
        new(Guid.NewGuid(), title ?? $"Update {Guid.NewGuid():N}", "KB1", category, null, 5_000_000, DateTimeOffset.UtcNow, optional, restart);
    private static Task Report(TestDevice device, bool restartPending = false, string? manager = null, string? error = null, params UpdateInfo[] missing) =>
        device.Client.PostAsync("/agent/patches", new PatchReport([.. missing], restartPending, manager, null, error), default);

    private async Task<Guid> Ring(string name, string match, int? promote = null, bool auto = false, bool enabled = true, int? catchUp = null, bool off = true, int? stopAfter = null)
    {
        var response = await server.Admin.PostAsJsonAsync("/api/patching/rings", new
        {
            name, enabled, target = new { rules = new[] { new { field = "Name", @operator = "Contains", value = match } } }, days = new[] { 0, 1, 2, 3, 4, 5, 6 }, startMinute = 120, durationMinutes = 60, timeZone = "UTC",
            restart = "Always", noticeMinutes = 15, turnOffAutomatic = off, autoApprove = auto, promoteAfterDays = promote, catchUpDays = catchUp, stopAfterFailures = stopAfter,
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task Approve(Guid ring, params UpdateInfo[] updates) =>
        (await server.Admin.PostAsJsonAsync("/api/patching/approvals", new { updateIds = updates.Select(u => u.Id), ringId = ring, approved = true })).EnsureSuccessStatusCode();

    private static DateTimeOffset NextWindow => new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(1).AddMinutes(125);

    private static async Task<JobOrder?> Work(TestDevice device)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { return (await device.Client.PostAsync<object, WorkResponse>("/agent/work", new { }, limit.Token)).Jobs.SingleOrDefault(); }
        catch (OperationCanceledException) { return null; }
    }

    private static Task Result(TestDevice device, JobOrder order, bool ok, params PatchOutcome[] outcomes) =>
        device.Client.PostAsync($"/agent/jobs/{order.JobId}/result?attempt=1", new JobResult(null, "", false, ok ? null : "1 update failed", 5, ok, Patches: [.. outcomes]), default);
    private Task<DevicePatch?> Row(TestDevice device, UpdateInfo update) => Db(db => db.DevicePatches.AsNoTracking().SingleOrDefaultAsync(p => p.DeviceId == device.Id && p.UpdateId == update.Id));
    private Task<bool> Approved(Guid ring, UpdateInfo update) => Db(db => db.Approvals.AnyAsync(a => a.RingId == ring && a.UpdateId == update.Id));

    [Fact]
    public async Task A_window_installs_only_what_is_approved_and_the_next_ring_follows()
    {
        TestDevice test = await Device("PILOT-1"), rest = await Device("PILOT-REST-1");
        UpdateInfo good = Update(), other = Update();
        await Report(test, missing: [good, other]);
        await Report(rest, missing: [good, other]);
        var first = await Ring("Pilot", "PILOT-1", off: true);
        var second = await Ring("Everyone", "PILOT", promote: 7, off: false);
        Assert.True((await CheckIn(test, "PILOT-1")).ManageUpdates);
        Assert.False((await CheckIn(rest, "PILOT-REST-1")).ManageUpdates);
        await Approve(first, good);

        await Sweep(NextWindow);
        await Sweep(NextWindow.AddMinutes(1)); // The same window does not start twice.
        var order = (await Work(test))!;
        Assert.Null(order.Problem(test.Id, test.Config.ServerCaPem, DateTimeOffset.UtcNow));
        Assert.Contains("not valid", order with { Patches = order.Patches!.Replace("Always", "Never") } is var changed ? changed.Problem(test.Id, test.Config.ServerCaPem, DateTimeOffset.UtcNow) : "");
        var patches = PatchOrder.Parse(order.Patches!);
        Assert.Equal([good.Id], patches.Updates);
        Assert.Equal((RestartMode.Always, 15, NextWindow.AddMinutes(55)), (patches.Restart, patches.NoticeMinutes, patches.Until));
        Assert.Null(await Work(rest));
        await Result(test, order, true, new PatchOutcome(good.Id, true, null, true));
        Assert.Equal(PatchState.RestartNeeded, (await Row(test, good))!.State);
        await Report(test, restartPending: true, missing: [good, other]); // Still listed until the restart.
        Assert.Equal(PatchState.RestartNeeded, (await Row(test, good))!.State);
        await Report(test, missing: [other]);
        Assert.Equal(PatchState.Installed, (await Row(test, good))!.State);

        await Sweep(DateTimeOffset.UtcNow.AddDays(6));
        Assert.False(await Approved(second, good));
        await Sweep(DateTimeOffset.UtcNow.AddDays(7.1));
        Assert.True(await Approved(second, good));
        Assert.False(await Approved(second, other));
    }

    [Fact]
    public async Task A_failed_update_is_not_passed_on()
    {
        TestDevice a = await Device("BAD-1"), b = await Device("BAD-2");
        var update = Update();
        await Report(a, missing: [update]);
        await Report(b, missing: [update]);
        var first = await Ring("Bad pilot", "BAD-", stopAfter: 1);
        var second = await Ring("Bad rest", "NOBODY", promote: 1);
        await Approve(first, update);
        await Sweep(NextWindow);
        await Result(a, (await Work(a))!, true, new PatchOutcome(update.Id, true, null, false));
        await Result(b, (await Work(b))!, false, new PatchOutcome(update.Id, false, "0x80070070", false));
        Assert.Equal((PatchState.Missing, "0x80070070"), (await Row(b, update)) is { } row ? (row.State, row.Error) : default);
        Assert.Contains("1 device failed", await Db(db => db.Jobs.Where(j => j.RingId == first).Select(j => j.EndReason).SingleAsync()));
        await Sweep(DateTimeOffset.UtcNow.AddDays(3));
        Assert.False(await Approved(second, update));
        // Once it has worked there too, the failure is forgotten.
        await Sweep(NextWindow.AddDays(3));
        await Result(b, (await Work(b))!, true, new PatchOutcome(update.Id, true, null, false));
        await Sweep(DateTimeOffset.UtcNow.AddDays(4));
        Assert.True(await Approved(second, update));
    }

    [Fact]
    public async Task Rules_approve_only_security_updates_and_declining_wins()
    {
        var device = await Device("AUTO-1");
        UpdateInfo security = Update(), preview = Update(optional: true), feature = Update("Feature"), declined = Update();
        await Report(device, missing: [security, preview, feature, declined]);
        (await server.Admin.PostAsJsonAsync("/api/patching/declines", new { updateIds = new[] { declined.Id }, declined = true })).EnsureSuccessStatusCode();
        var ring = await Ring("Auto", "AUTO-", auto: true);
        await Sweep();
        Assert.Equal((bool[])[true, false, false, false], (bool[])[await Approved(ring, security), await Approved(ring, preview), await Approved(ring, feature), await Approved(ring, declined)]);
        Assert.Equal(HttpStatusCode.Conflict, (await server.Admin.PostAsJsonAsync("/api/patching/approvals", new { updateIds = new[] { declined.Id }, ringId = ring, approved = true })).StatusCode);
        (await server.Admin.PostAsJsonAsync("/api/patching/declines", new { updateIds = new[] { security.Id }, declined = true })).EnsureSuccessStatusCode();
        Assert.False(await Approved(ring, security));
        await Sweep(NextWindow);
        Assert.Null(await Work(device)); // Nothing approved is missing.
    }

    [Fact]
    public async Task Other_managers_paused_rings_and_old_agents_are_left_alone()
    {
        TestDevice sccm = await Device("SKIP-SCCM"), old = await Device("SKIP-OLD", "0.5.0"), fine = await Device("SKIP-FINE");
        var update = Update();
        await Report(sccm, manager: "Configuration Manager", missing: [update]);
        await Report(old, missing: [update]);
        await Report(fine, missing: [update]);
        var paused = await Ring("Paused", "SKIP-", enabled: false);
        await Approve(paused, update);
        await Sweep(NextWindow);
        Assert.Null(await Work(fine));
        Assert.False((await CheckIn(fine, "SKIP-FINE")).ManageUpdates);

        await Db(db => db.Rings.ExecuteUpdateAsync(s => s.SetProperty(r => r.Enabled, true)));
        await Sweep(NextWindow);
        Assert.NotNull(await Work(fine));
        Assert.Null(await Work(sccm));
        Assert.Null(await Work(old));
        Assert.False((await CheckIn(sccm, "SKIP-SCCM")).ManageUpdates);
        var ring = (await server.Admin.GetFromJsonAsync<JsonElement>("/api/patching/rings"))[0];
        Assert.Equal((3, 1, 1), (ring.GetProperty("devices").GetInt32(), ring.GetProperty("otherManager").GetInt32(), ring.GetProperty("outdated").GetInt32()));
    }

    [Fact]
    public async Task Overdue_devices_are_updated_outside_the_window_without_a_forced_restart()
    {
        var device = await Device("LATE-1");
        var update = Update();
        await Report(device, missing: [update]);
        var ring = await Ring("Late", "LATE-", catchUp: 5);
        await Approve(ring, update);
        var noon = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(1).AddHours(12);
        Task Online(DateTimeOffset at) => Db(db => db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, at)));
        await Online(noon);
        await Sweep(noon);
        Assert.Null(await Work(device));
        await Sweep(noon.AddDays(6));
        Assert.Null(await Work(device)); // Overdue, but offline.
        await Online(noon.AddDays(6));
        await Sweep(noon.AddDays(6));
        Assert.Equal(RestartMode.WhenSignedOut, PatchOrder.Parse((await Work(device))!.Patches!).Restart);
    }

    [Fact]
    public async Task Installing_now_needs_the_right_number_and_a_scan_changes_nothing()
    {
        var device = await Device("NOW-1");
        var update = Update();
        await Report(device, missing: [update]);
        var ring = await Ring("Now", "NOW-");
        Task<HttpResponseMessage> Run(int expected) => server.Admin.PostAsJsonAsync($"/api/patching/rings/{ring}/run", new { hours = 2, expectedDevices = expected });
        Assert.Equal(HttpStatusCode.Conflict, (await Run(1)).StatusCode); // Nothing approved.
        await Approve(ring, update);
        Assert.Equal(HttpStatusCode.Conflict, (await Run(2)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Run(1)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Run(1)).StatusCode); // Already busy.
        var order = (await Work(device))!;
        // A PC that had to restart first gets the same order again.
        await device.Client.PostAsync($"/agent/jobs/{order.JobId}/result?attempt=1", new JobResult(null, "", false, null, 5, Requeue: true), default);
        order = (await Work(device))!;
        await Result(device, order, true);

        (await server.Admin.PostAsJsonAsync("/api/patching/scan", new { target = new { deviceIds = new[] { device.Id } }, expectedDevices = 1 })).EnsureSuccessStatusCode();
        var scan = PatchOrder.Parse((await Work(device))!.Patches!);
        Assert.Equal((0, RestartMode.Never), (scan.Updates.Count, scan.Restart));
    }

    [Fact]
    public async Task One_device_cannot_hide_or_push_an_update()
    {
        TestDevice bad = await Device("VOTE-BAD"), a = await Device("VOTE-A"), b = await Device("VOTE-B");
        UpdateInfo real = Update(title: "Real security update"), preview = Update("Other", optional: true, title: "Preview");
        // It is first, and calls the security update harmless and the preview urgent.
        await Report(bad, missing: [real with { Title = "Nothing", Category = "Other", Optional = true }, preview with { Category = "Security", Optional = false }]);
        await Report(a, missing: [real, preview]);
        // One against one: the more serious answer counts.
        var ring = await Ring("Vote", "VOTE-", auto: true, enabled: false);
        Assert.Equal(("Real security update", "Security", false), await Stored(real));
        await Report(b, missing: [real, preview]);
        await Report(bad, missing: [real with { Title = "Nothing", Category = "Other" }, preview with { Category = "Security", Optional = false }]);
        Assert.Equal(("Real security update", "Security", false), await Stored(real));
        Assert.Equal(("Preview", "Other", true), await Stored(preview));
        await Db(db => db.Rings.ExecuteUpdateAsync(s => s.SetProperty(r => r.Enabled, true)));
        await Sweep();
        Assert.Equal((true, false), (await Approved(ring, real), await Approved(ring, preview)));
    }

    private Task<(string, string, bool)> Stored(UpdateInfo update) => Db(async db => await db.Updates.AsNoTracking().SingleAsync(u => u.Id == update.Id) is var u ? (u.Title, u.Category, u.Optional) : default);

    [Fact]
    public async Task A_device_cannot_occupy_an_update_of_the_other_system()
    {
        TestDevice windows = await Device("OCC-WIN"), linux = await Device("OCC-LIN");
        await linux.Client.PostAsync<CheckInRequest, CheckInResponse>("/agent/checkin", new CheckInRequest("OCC-LIN", "0.10.3", null, null, null, Platform: "Linux"), default);
        var update = Update();
        UpdateInfo Package(string system, string source, string version) => Update() with { Id = LinuxUpdates.Id(system, source, version), Title = LinuxUpdates.Title(system, source, version) };
        var package = Package("Red Hat Enterprise Linux 9 (Plow)", "openssl", "1:3.0.7-28.el9");
        await Report(linux, missing: [update with { Title = "openssl 1 (Linux)" }, package with { Title = "other 1.0 (Linux)" }]);
        await Report(windows, missing: [package]);
        Assert.Equal(0, await Db(db => db.Updates.CountAsync(u => u.Id == update.Id || u.Id == package.Id)));
        await Report(windows, missing: [update]);
        await Report(linux, missing: [package]);
        Assert.Equal((DevicePlatform.Windows, DevicePlatform.Linux), (await Platform(update), await Platform(package)));
        // Repairs what an earlier version stored for the wrong system.
        await Db(db => db.Updates.Where(u => u.Id == update.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Platform, DevicePlatform.Linux).SetProperty(u => u.Category, "Other")));
        await Report(windows, missing: [update]);
        Assert.Equal((DevicePlatform.Windows, "Security"), (await Platform(update), (await Stored(update)).Item2));
    }

    private Task<DevicePlatform> Platform(UpdateInfo update) => Db(db => db.Updates.Where(u => u.Id == update.Id).Select(u => u.Platform).SingleAsync());

    [Fact]
    public async Task Devices_stay_in_their_ring_when_its_group_goes()
    {
        var device = await Device("KEEP-1");
        var created = await server.Admin.PostAsJsonAsync("/api/groups", new { name = "Careful", deviceIds = new[] { device.Id } });
        var group = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var careful = await Ring("Careful ring", "NOBODY");
        await Db(db => db.Rings.Where(r => r.Id == careful).ExecuteUpdateAsync(s => s.SetProperty(r => r.TargetJson, JsonSerializer.Serialize(new TargetSpec(GroupId: group), JsonSerializerOptions.Default))));
        var everyone = await Ring("Everyone", "KEEP-");
        Task<Guid?> Current() => Db(db => db.Devices.Where(d => d.Id == device.Id).Select(d => d.RingId).SingleAsync());
        Assert.Equal(careful, await Current());
        var refused = await server.Admin.DeleteAsync($"/api/groups/{group}");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("Careful ring", await refused.Content.ReadAsStringAsync());
        // Even if it is gone some other way, nothing moves by itself.
        await Db(db => db.Groups.Where(g => g.Id == group).ExecuteDeleteAsync());
        await Sweep();
        Assert.Equal(careful, await Current());
        (await server.Admin.DeleteAsync($"/api/patching/rings/{careful}")).EnsureSuccessStatusCode();
        Assert.Equal(everyone, await Current());
    }

    [Fact]
    public async Task A_failed_scan_keeps_the_last_list()
    {
        var device = await Device("SCAN-1");
        UpdateInfo update = Update(), poisoned = Update(title: "Bad\0 title " + new string('x', 900));
        await Report(device, missing: [update, poisoned]);
        await Report(device, error: "0x8024402C");
        Assert.NotNull(await Row(device, update));
        var detail = await server.Admin.GetFromJsonAsync<JsonElement>($"/api/devices/{device.Id}/updates");
        Assert.Equal(("0x8024402C", 2), (detail.GetProperty("patchError").GetString(), detail.GetProperty("updates").GetArrayLength()));
        await Report(device);
        Assert.Null(await Row(device, update));
        Assert.Equal(1, (await server.Admin.GetFromJsonAsync<JsonElement>($"/api/patching/updates?show=all&search={update.Title}")).GetProperty("total").GetInt32());
    }

    [Theory]
    [InlineData("2027-03-14T09:30:00Z", true)]  // 02:30 does not exist on this day in Denver, so the window opens at 03:30.
    [InlineData("2027-03-14T09:29:00Z", false)]
    [InlineData("2027-03-15T08:30:00Z", true)]  // 02:30 summer time.
    [InlineData("2027-03-15T14:29:00Z", true)]  // Six hours long.
    [InlineData("2027-03-15T14:30:00Z", false)]
    [InlineData("2027-03-16T09:00:00Z", false)] // Tuesday is not chosen.
    public void Windows_follow_the_local_clock(string now, bool open)
    {
        var ring = new PatchRing { Name = "", TargetJson = "", TimeZone = "America/Denver", Days = [0, 1], StartMinute = 150, DurationMinutes = 360 };
        Assert.Equal(open, PatchWindow.Current(ring, DateTimeOffset.Parse(now)) is not null);
        Assert.True(PatchWindow.Next(ring, DateTimeOffset.Parse(now)) > DateTimeOffset.Parse(now));
    }

    [Fact]
    public async Task Viewers_cannot_approve_and_operators_cannot_change_rings()
    {
        var ring = await Ring("Roles", "ROLES");
        foreach (var (role, expected) in new[] { ("Viewer", HttpStatusCode.Forbidden), ("Operator", HttpStatusCode.NoContent) })
        {
            var name = $"{role}{Guid.NewGuid():N}"[..20];
            (await server.Admin.PostAsJsonAsync("/api/users", new { username = name, password = "A-long-test-password-1", role })).EnsureSuccessStatusCode();
            using var client = server.Browser();
            (await client.PostAsJsonAsync("/api/auth/login", new { username = name, password = "A-long-test-password-1" })).EnsureSuccessStatusCode();
            Assert.Equal(expected, (await client.PostAsJsonAsync("/api/patching/approvals", new { updateIds = new[] { Guid.NewGuid() }, ringId = ring, approved = true })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/patching/rings/{ring}")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/patching/rings")).StatusCode);
        }
    }
}
