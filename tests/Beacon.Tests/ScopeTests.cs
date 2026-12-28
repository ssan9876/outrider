using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Tests;

/// <summary>People who may only see and manage the devices of some groups.</summary>
public sealed class ScopeTests(ServerFixture server) : JobTestBase(server), IClassFixture<ServerFixture>
{
    private async Task<Guid> Group(string name, object body)
    {
        var response = await Server.Admin.PostAsJsonAsync("/api/groups", body);
        Assert.True(response.IsSuccessStatusCode, name + await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<(HttpClient Client, string Name)> Limited(string role, params Guid[] groups)
    {
        var name = $"lim-{Guid.NewGuid():N}"[..20];
        (await Server.Admin.PostAsJsonAsync("/api/users", new { username = name, password = ServerFixture.AdminPassword, role, scopeGroupIds = groups })).EnsureSuccessStatusCode();
        var client = Server.Browser();
        (await client.PostAsJsonAsync("/api/auth/login", new { username = name, password = ServerFixture.AdminPassword })).EnsureSuccessStatusCode();
        return (client, name);
    }

    [Fact]
    public async Task Someone_limited_to_a_group_sees_and_changes_nothing_else()
    {
        var (mine, other) = (await Device("MINE-1"), await Device("SECRET-1"));
        var group = await Group("mine", new { name = "Mine", rules = new[] { new { field = "Name", @operator = "Contains", value = "MINE" } } });
        var (op, name) = await Limited("Operator", group);

        // Give the other device something of every kind.
        var update = Guid.NewGuid();
        foreach (var d in new[] { mine, other })
            await d.Client.PostAsync("/agent/patches", new PatchReport([new(update, "Update X", "KB1", "Security", null, 1, null, false, false)], false, null, null, null), default);
        var ring = await Server.Admin.PostAsJsonAsync("/api/patching/rings", new { name = "R", enabled = false, target = new { all = true }, days = new[] { 1 }, startMinute = 0, durationMinutes = 60, timeZone = "UTC", restart = "Never", noticeMinutes = 15, autoApprove = false });
        Assert.True(ring.IsSuccessStatusCode, await ring.Content.ReadAsStringAsync());
        var ringId = (await ring.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var both = await Start(new { kind = "Question", name = "Both", script = "'x'", timeoutSeconds = 30, target = Target(mine, other), expectedDevices = 2 });
        foreach (var d in new[] { mine, other }) { Assert.Single(await Work(d)); await Result(d, both, output: d == mine ? "answer-mine" : "SECRET-1 answer"); }
        var hidden = await Start(new { kind = "Action", name = "Only the other", script = "'x'", target = Target(other), expectedDevices = 1 });
        await Db(async db =>
        {
            db.PortalRequests.Add(new PortalRequest { DeviceId = other.Id, PackageId = Guid.NewGuid(), PackageName = "SECRET-1 app", UserSid = "S-1-5-21-1", UserName = "x", RequestedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });

        string[] pages = ["dashboard", "devices", "devices?search=SECRET", $"devices/{mine.Id}", "groups", "jobs?kind=Question", "jobs?kind=Action", $"jobs/{both}", $"jobs/{both}/answers", $"jobs/{both}/devices",
            $"devices/{mine.Id}/jobs", "patching/updates", $"patching/updates/{update}/devices", "patching/rings", $"devices/{mine.Id}/updates", "portal/requests?all=true", "software", "approvals", "scripts?kind=Action", "directory"];
        foreach (var page in pages)
        {
            var response = await op.GetAsync("/api/" + page);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{page}: {text}");
            Assert.False(text.Contains("SECRET", StringComparison.OrdinalIgnoreCase) || text.Contains(other.Id.ToString()), $"{page} shows the other device: {text}");
        }
        var counts = (await op.GetFromJsonAsync<JsonElement>($"/api/jobs/{both}")).GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("Succeeded").GetInt32());
        Assert.Equal(1, (await op.GetFromJsonAsync<JsonElement>("/api/dashboard")).GetProperty("total").GetInt32());
        foreach (var page in new[] { $"devices/{other.Id}", $"jobs/{hidden}", $"jobs/{both}/devices/{other.Id}", $"devices/{other.Id}/updates" })
            Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync("/api/" + page)).StatusCode);

        // "All" means all of theirs, and naming another device does not help.
        var all = await Start(new { kind = "Action", builtIn = "flush-dns", target = new { all = true }, expectedDevices = 1 }, op);
        Assert.Equal([mine.Id], await Db(db => db.JobDevices.Where(t => t.JobId == all).Select(t => t.DeviceId).ToListAsync()));
        Assert.Equal(HttpStatusCode.Conflict, (await op.PostAsJsonAsync("/api/jobs", new { kind = "Action", builtIn = "flush-dns", target = Target(other), expectedDevices = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await op.PutAsJsonAsync($"/api/devices/{other.Id}/tags", new { tags = new[] { "x" } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await op.PostAsync($"/api/jobs/{hidden}/cancel", null)).StatusCode);

        // Whatever reaches beyond the group is refused, above all changing the group itself.
        var shared = await Start(new { kind = "Action", name = "Shared", script = "'x'", target = Target(mine, other), expectedDevices = 2 });
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync($"/api/jobs/{shared}/cancel?running=true", null)).StatusCode);
        var anyone = new { name = "Mine", rules = new[] { new { field = "Name", @operator = "Contains", value = "-" } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PutAsJsonAsync($"/api/groups/{group}", anyone)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/groups", anyone)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/patching/approvals", new { updateIds = new[] { update }, ringId, approved = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/patching/declines", new { updateIds = new[] { update }, declined = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync($"/api/patching/rings/{ringId}/run", new { hours = 1, expectedDevices = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/devices/approve", new { ids = new[] { other.Id } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/directory/computers")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Server.Admin.DeleteAsync($"/api/groups/{group}")).StatusCode);

        // The limit follows the group's rules and the account at once, without signing in again.
        await Db(db => db.Devices.Where(d => d.Id == mine.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Hostname, "RENAMED")));
        Assert.Equal(0, (await op.GetFromJsonAsync<JsonElement>("/api/devices")).GetProperty("total").GetInt32());
        Assert.Contains("Mine", await op.GetStringAsync("/api/auth/me"));
        Assert.Contains(name, await Server.Admin.GetStringAsync("/api/users"));
    }

    [Fact]
    public async Task Limits_are_checked_and_never_apply_to_administrators()
    {
        var device = await Device("ADM-1");
        var group = await Group("one", new { name = "One", deviceIds = new[] { device.Id } });
        async Task<HttpStatusCode> Create(string role, object? groups) => (await Server.Admin.PostAsJsonAsync("/api/users",
            new { username = $"c-{Guid.NewGuid():N}"[..20], password = ServerFixture.AdminPassword, role, scopeGroupIds = groups })).StatusCode;
        Assert.Equal(HttpStatusCode.BadRequest, await Create("Viewer", Array.Empty<Guid>()));
        Assert.Equal(HttpStatusCode.BadRequest, await Create("Viewer", new[] { Guid.NewGuid() }));
        Assert.Equal(HttpStatusCode.NoContent, await Create("Administrator", new[] { group }));
        Assert.False(await Db(db => db.Users.AnyAsync(u => u.Role == UserRole.Administrator && u.ScopeGroupIds != null)));
        // If a group were to vanish, its people see nothing rather than everything.
        var (viewer, name) = await Limited("Viewer", group);
        Assert.Equal(1, (await viewer.GetFromJsonAsync<JsonElement>("/api/devices")).GetProperty("total").GetInt32());
        await Db(db => db.Groups.Where(g => g.Id == group).ExecuteDeleteAsync());
        Assert.Equal(0, (await viewer.GetFromJsonAsync<JsonElement>("/api/devices")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await viewer.GetFromJsonAsync<JsonElement>("/api/dashboard")).GetProperty("total").GetInt32());
    }
}
