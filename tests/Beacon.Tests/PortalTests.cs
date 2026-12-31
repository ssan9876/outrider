using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Beacon.Agent.Portal;
using Beacon.Contracts;
using Beacon.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Beacon.Tests;

public sealed class PortalTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    private const string Sam = "S-1-5-21-1-2-3-1001", Kim = "S-1-5-21-1-2-3-1002";

    private async Task<T> Db<T>(Func<BeaconDb, Task<T>> action)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<BeaconDb>());
    }

    private async Task<TestDevice> Device(string name, bool requireApproval = false)
    {
        var device = await ServerFixture.Enroll(await server.CreateKey(requireApproval: requireApproval), name);
        await device.Client.PostAsync("/agent/checkin", new CheckInRequest(name, "0.7.0", null, null, null), default);
        return device;
    }

    private static async Task<string> Error(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;

    private async Task<Guid> App(string name, object? target = null, bool approval = false, object? detection = null, bool offer = true)
    {
        var response = await server.Admin.PostAsJsonAsync("/api/software", new { name, version = "1.0", description = "Useful", installCommand = "setup /S", uninstallCommand = "setup /U", detection, timeoutMinutes = 5 });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        if (offer) await Offer(id, target, approval);
        return id;
    }

    private async Task Offer(Guid id, object? target = null, bool approval = false, bool offered = true)
    {
        var response = await server.Admin.PutAsJsonAsync($"/api/software/{id}/offer", new { offered, target = target ?? new { all = true }, approval });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static object Only(TestDevice device) => new { deviceIds = new[] { device.Id } };
    private static Task<PortalView> View(TestDevice device, string user = Sam) => device.Client.PostAsync<PortalQuery, PortalView>("/agent/portal", new(user, "LAB\\sam"), default);
    private static Task<PortalView> Ask(TestDevice device, Guid app, string? reason = null, string user = Sam) => device.Client.PostAsync<PortalQuery, PortalView>("/agent/portal", new(user, "LAB\\sam", app, reason), default);
    private static PortalApp Single(PortalView view, Guid app) => Assert.Single(view.Apps, a => a.Id == app);

    private static async Task<JobOrder?> Work(TestDevice device)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { return (await device.Client.PostAsync<object, WorkResponse>("/agent/work", new { }, limit.Token)).Jobs.SingleOrDefault(); }
        catch (OperationCanceledException) { return null; }
    }
    private static Task Result(TestDevice device, JobOrder order, bool good) => device.Client.PostAsync($"/agent/jobs/{order.JobId}/result?attempt=1",
        new JobResult(good ? 0 : 1603, "", false, good ? null : "exit code 1603", 5, Succeeded: good, Note: good ? "Installed" : null), default);
    private async Task<JsonElement> Request(Guid app) => (await server.Admin.GetFromJsonAsync<JsonElement>("/api/portal/requests?all=true")).GetProperty("items").EnumerateArray()
        .First(r => r.GetProperty("packageName").GetString() == $"{Name(app)} 1.0");
    private string Name(Guid app) => Db(db => db.Packages.Where(p => p.Id == app).Select(p => p.Name).SingleAsync()).Result;

    [Fact]
    public async Task Only_apps_offered_on_this_device_are_shown_and_can_be_asked_for()
    {
        var mine = await Device("OFFER-1");
        var other = await Device("OFFER-2");
        var here = await App("Offered here", Only(mine));
        var hidden = await App("Not offered", offer: false);
        Assert.Equal("Available", Single(await View(mine), here).State);
        Assert.DoesNotContain((await View(mine)).Apps, a => a.Id == hidden);
        Assert.DoesNotContain((await View(other)).Apps, a => a.Id == here);
        foreach (var (device, app) in new[] { (other, here), (mine, hidden), (mine, Guid.NewGuid()) })
            Assert.Contains("not offered", (await Ask(device, app)).Error);
        await Offer(here, offered: false);
        Assert.Contains("not offered", (await Ask(mine, here)).Error);
        Assert.Null(await Work(mine));
        Assert.Null(await Work(other));
    }

    [Fact]
    public async Task An_app_without_approval_installs_at_once_and_its_state_is_followed()
    {
        var device = await Device("SELF-1");
        var app = await App("Direct app", Only(device));
        Assert.Equal("Installing", Single(await Ask(device, app), app).State);
        var order = Assert.IsType<JobOrder>(await Work(device));
        Assert.Equal("setup /S", SoftwareOrder.Parse(order.Software!).Command);
        await device.Client.PostAsync($"/agent/jobs/{order.JobId}/progress", new ProgressReport(1, "Downloading, 40%"), default);
        Assert.Equal("Downloading, 40%", Single(await View(device), app).Note);
        await Result(device, order, good: false);
        Assert.Equal("Failed", Single(await View(device), app).State);
        await Ask(device, app);
        await Result(device, (await Work(device))!, good: true);
        Assert.Equal("Installed", Single(await View(device), app).State);
        await Ask(device, app); // Nothing to do any more.
        Assert.Null(await Work(device));
        Assert.Equal(2, await Db(db => db.Audit.CountAsync(a => a.Action == "portal.installed" && a.Actor == "LAB\\sam" && a.Target == "Direct app 1.0 on SELF-1")));
    }

    [Fact]
    public async Task A_double_click_starts_one_installation()
    {
        var device = await Device("CLICK-1");
        var app = await App("Clicked app", Only(device));
        var views = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Ask(device, app)));
        Assert.All(views, v => Assert.Equal("Installing", Single(v, app).State));
        Assert.Equal(1, await Db(db => db.Jobs.CountAsync(j => j.PackageId == app)));
    }

    [Fact]
    public async Task Approval_decides_and_only_operators_can_give_it()
    {
        var device = await Device("ASK-1");
        var app = await App("Costly app", Only(device), approval: true);
        Assert.Equal("Waiting", Single(await Ask(device, app, "For the audit"), app).State);
        await Ask(device, app, user: Kim); // The same PC does not need two requests.
        Assert.Null(await Work(device));
        Assert.Equal(1, await Db(db => db.PortalRequests.CountAsync(r => r.PackageId == app)));
        var request = await Request(app);
        Assert.Equal(("Waiting", "For the audit", "LAB\\sam"), (request.GetProperty("state").GetString(), request.GetProperty("reason").GetString(), request.GetProperty("userName").GetString()));
        var id = request.GetProperty("id").GetGuid();

        (await server.Admin.PostAsJsonAsync("/api/users", new { username = "portal-viewer", password = "a long enough password", role = "Viewer" })).EnsureSuccessStatusCode();
        using var viewer = server.Browser();
        (await viewer.PostAsJsonAsync("/api/auth/login", new { username = "portal-viewer", password = "a long enough password" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/portal/requests/{id}/approve", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/software/{app}/offer", new { offered = true, target = new { all = true } })).StatusCode);

        (await server.Admin.PostAsJsonAsync($"/api/portal/requests/{id}/decline", new { note = "Use the web version" })).EnsureSuccessStatusCode();
        var declined = Single(await View(device), app);
        Assert.Equal(("Declined", "Use the web version"), (declined.State, declined.Note));
        Assert.Contains("already decided", await Error(await server.Admin.PostAsJsonAsync($"/api/portal/requests/{id}/approve", new { })));

        Assert.Equal("Waiting", Single(await Ask(device, app), app).State);
        id = await Db(db => db.PortalRequests.Where(r => r.PackageId == app && r.State == PortalRequestState.Waiting).Select(r => r.Id).SingleAsync());
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => server.Admin.PostAsJsonAsync($"/api/portal/requests/{id}/approve", new { })));
        Assert.Single(both, r => r.IsSuccessStatusCode);
        Assert.Equal("Installing", Single(await View(device), app).State);
        await Result(device, (await Work(device))!, good: true);
        Assert.Equal("Installed", Single(await View(device), app).State);
        Assert.Equal(1, await Db(db => db.Jobs.CountAsync(j => j.PackageId == app)));
    }

    [Fact]
    public async Task The_inventory_shows_what_is_installed_and_what_was_removed()
    {
        var device = await Device("INV-1");
        var app = await App("Known app", Only(device), detection: new { kind = "Program", value = "Known app*", minimumVersion = "1.0" });
        Task Inventory(params SoftwareInfo[] software) => device.Client.PostAsync("/agent/inventory", new InventoryReport { Hash = Guid.NewGuid().ToString(), Inventory = new Inventory { Software = [.. software] } }, default);
        await Inventory(new SoftwareInfo("Known app (x64)", "0.9", null, null));
        Assert.Equal("Available", Single(await View(device), app).State);
        await Ask(device, app);
        await Result(device, (await Work(device))!, good: true);
        Assert.Equal("Installed", Single(await View(device), app).State); // Newer than the inventory.
        await Inventory(new SoftwareInfo("Known app (x64)", "1.0", null, null));
        Assert.Equal("Installed", Single(await View(device), app).State);
        await Inventory(); // The person removed it in Windows.
        Assert.Equal("Available", Single(await View(device), app).State);
    }

    [Fact]
    public async Task Devices_without_approval_and_strange_users_get_nothing()
    {
        var pending = await Device("PENDING-1", requireApproval: true);
        await Assert.ThrowsAnyAsync<Exception>(() => View(pending));
        var device = await Device("STRANGE-1");
        foreach (var sid in new[] { "", "sam", "S-1-5-21-1)(objectSid=*", null! }) await Assert.ThrowsAnyAsync<HttpRequestException>(() => View(device, sid));
        using var browser = server.Browser();
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsJsonAsync("/agent/portal", new PortalQuery(Sam, "sam"))).StatusCode);
    }

    [Fact]
    public async Task Offers_are_checked()
    {
        var app = await App("Checked app", offer: false);
        Task<HttpResponseMessage> Put(object body) => server.Admin.PutAsJsonAsync($"/api/software/{app}/offer", body);
        Assert.Contains("which devices", await Error(await Put(new { offered = true })));
        Assert.Contains("Connect Active Directory", await Error(await Put(new { offered = true, target = new { all = true }, groups = new[] { "Accounting" } })));
        await Offer(app, approval: true);
        var device = await Device("CHECKED-1");
        await Ask(device, app);
        (await server.Admin.DeleteAsync($"/api/software/{app}")).EnsureSuccessStatusCode();
        Assert.Equal(PortalRequestState.Declined, await Db(db => db.PortalRequests.Where(r => r.PackageId == app).Select(r => r.State).SingleAsync()));
    }

    // ---- The page on the PC ----

    [Fact]
    public async Task The_local_page_answers_only_with_its_secret_and_its_own_name()
    {
        var asked = new List<(Guid?, string?)>();
        using var host = new PortalHost((app, reason, _) => { asked.Add((app, reason)); return Task.FromResult(new PortalView("PC-1", false, false, [])); });
        using var stop = new CancellationTokenSource();
        var running = host.RunAsync(stop.Token);
        var url = new Uri(host.Url);
        using var browser = new HttpClient { BaseAddress = new Uri($"http://{url.Authority}") };
        async Task<HttpResponseMessage> Post(string? secret, string? name = null, string body = "{}")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/apps") { Content = new StringContent(body) };
            if (secret is not null) request.Headers.Add("X-Portal", secret);
            if (name is null) return await browser.SendAsync(request);
            // On its own connection: after refusing a name, .NET's listener on Linux can wrongly close the next answer on the same one.
            using var other = new HttpClient { BaseAddress = browser.BaseAddress };
            request.Headers.Host = name;
            return await other.SendAsync(request);
        }
        var page = await browser.GetAsync("/");
        Assert.Contains("Company apps", await page.Content.ReadAsStringAsync());
        Assert.Contains("default-src 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotContain(url.Fragment[1..], await page.Content.ReadAsStringAsync());
        foreach (var file in new[] { "/portal.js", "/portal.css" }) Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(file)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/other")).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await Post(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post("wrong")).StatusCode);
        Assert.False((await Post(url.Fragment[1..], "evil.example")).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(url.Fragment[1..], body: "nonsense")).StatusCode);
        Assert.Empty(asked);
        var app = Guid.NewGuid();
        var answer = await Post(url.Fragment[1..], body: JsonSerializer.Serialize(new { app, reason = "Because" }));
        Assert.Equal("PC-1", (await answer.Content.ReadFromJsonAsync<PortalView>())!.Device);
        Assert.Equal((app, "Because"), Assert.Single(asked));
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
