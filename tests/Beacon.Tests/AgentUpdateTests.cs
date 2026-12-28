using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Beacon.Agent;
using Beacon.Contracts;
using Beacon.Server.Agents;
using Beacon.Server.Data;
using Beacon.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Beacon.Tests;

public sealed class AgentUpdateTests(ServerFixture server) : JobTestBase(server), IClassFixture<ServerFixture>
{
    private const string Newest = "9.1.0";

    private async Task<string> Release()
    {
        var options = Server.Services.GetRequiredService<ServerOptions>();
        var folder = Path.Combine(options.DataDirectory, "test-agents");
        if (options.AgentsFolder == folder) return folder;
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "version.txt"), Newest + "\n");
        await File.WriteAllBytesAsync(Path.Combine(folder, "beacon-agent-x64.msi"), RandomNumberGenerator.GetBytes(300_000));
        options.AgentsFolder = folder;
        return folder;
    }

    private async Task Settings(object settings)
    {
        var response = await Server.Admin.PutAsJsonAsync("/api/settings", settings);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<AgentUpdate?> CheckIn(TestDevice device, string name, string version, AgentUpdateFailure? failure = null, string? architecture = "x64") =>
        (await device.Client.PostAsync<CheckInRequest, CheckInResponse>("/agent/checkin", new CheckInRequest(name, version, null, null, null, null, architecture, failure), default)).Update;

    [Fact]
    public async Task A_failure_of_an_earlier_version_does_not_block_the_next_one()
    {
        await Release();
        var device = await Device("UP-9");
        await Settings(new { agentUpdates = true });
        await Db(db => db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.AgentUpdateVersion, "9.0.0").SetProperty(d => d.AgentUpdateError, "It failed.")));
        Assert.NotNull(await CheckIn(device, "UP-9", "0.8.0"));
        Assert.NotNull(await CheckIn(device, "UP-9", "0.8.0")); // The device was busy the first time, so it asks again.
        Assert.Null(await CheckIn(device, "UP-9", "0.8.0", new AgentUpdateFailure(Newest, "Also failed.")));
        Assert.Equal("Also failed.", await Db(db => db.Devices.Where(d => d.Id == device.Id).Select(d => d.AgentUpdateError).SingleAsync()));
        await Settings(new { agentUpdates = false }); // The other test starts without it.
    }

    [Fact]
    public async Task Updates_go_to_the_test_group_first_and_stop_when_one_fails()
    {
        var folder = await Release();
        var (first, second, other) = (await Device("UP-1"), await Device("UP-2"), await Device("UP-3"));
        Assert.Null(await CheckIn(first, "UP-1", "0.8.0")); // Off unless someone turns it on.
        var created = await Server.Admin.PostAsJsonAsync("/api/groups", new { name = "Pilot", deviceIds = new[] { first.Id, second.Id } });
        var group = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await Settings(new { agentUpdates = true, agentPilotGroupId = group, agentPilotDays = 2 });
        Assert.Equal(HttpStatusCode.Conflict, (await Server.Admin.DeleteAsync($"/api/groups/{group}")).StatusCode);

        // The offer is signed, and what is downloaded is what was signed.
        var offer = await CheckIn(first, "UP-1", "0.8.0");
        Assert.NotNull(offer);
        Assert.Null(offer.Problem(first.Config.ServerCaPem, "0.8.0", "x64"));
        Assert.NotNull(offer.Problem(first.Config.ServerCaPem, Newest, "x64")); // Never the same or an older one again
        Assert.NotNull(offer.Problem(first.Config.ServerCaPem, "0.8.0", "arm64"));
        Assert.NotNull((offer with { Version = "9.2.0" }).Problem(first.Config.ServerCaPem, "0.8.0", "x64"));
        Assert.NotNull((offer with { Sha256 = new string('0', 64) }).Problem(first.Config.ServerCaPem, "0.8.0", "x64"));
        using (var file = await first.Client.GetAsync("/agent/update/x64", 0, default))
        {
            var bytes = await file.Content.ReadAsByteArrayAsync();
            Assert.Equal(offer.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(folder, "beacon-agent-x64.msi")), bytes);
        }
        await Assert.ThrowsAsync<HttpRequestException>(() => first.Client.GetAsync("/agent/update/..%2Fversion", 0, default));

        Assert.Null(await CheckIn(other, "UP-3", "0.8.0")); // Not in the test group
        Assert.Null(await CheckIn(second, "UP-2", "0.7.0")); // Too old to replace itself
        Assert.Null(await CheckIn(second, "UP-2", "0.8.0", architecture: "arm64")); // No installer for it
        Assert.NotNull(await CheckIn(second, "UP-2", "0.8.0"));

        // The first success starts the waiting time.
        Assert.Null(await CheckIn(first, "UP-1", Newest));
        Assert.Null(await CheckIn(other, "UP-3", "0.8.0"));
        await Db(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.AgentPilotAt, DateTimeOffset.UtcNow.AddDays(-3))));
        // But a problem in the test group holds the others back, and that device does not try again by itself.
        Assert.Null(await CheckIn(second, "UP-2", "0.8.0", new(Newest, "It went back.")));
        Assert.Null(await CheckIn(other, "UP-3", "0.8.0"));
        Assert.Contains("It went back.", await Server.Admin.GetStringAsync("/api/agents"));
        Assert.Contains("It went back.", await Server.Admin.GetStringAsync($"/api/devices/{second.Id}"));
        (await Server.Admin.PostAsync("/api/agents/retry", null)).EnsureSuccessStatusCode();
        Assert.NotNull(await CheckIn(second, "UP-2", "0.8.0"));
        Assert.Null(await CheckIn(second, "UP-2", Newest));
        Assert.NotNull(await CheckIn(other, "UP-3", "0.8.0"));
        Assert.True(await Db(db => db.Audit.AnyAsync(a => a.Action == "device.agent-updated" && a.Target == "UP-2")));

        // Not while a script is running.
        await Settings(new { agentUpdates = true });
        var busy = await Device("UP-BUSY");
        var job = await Action([busy]);
        Assert.Single(await Work(busy));
        await Started(busy, job);
        Assert.Null(await CheckIn(busy, "UP-BUSY", "0.8.0"));
        await Result(busy, job);
        Assert.NotNull(await CheckIn(busy, "UP-BUSY", "0.8.0"));

        // Only so many at the same time.
        var now = DateTimeOffset.UtcNow;
        await Db(async db =>
        {
            for (var i = 0; i < AgentRollout.AtOnce; i++)
                db.Devices.Add(new Device { Hostname = $"FILL-{i}", CertThumbprint = Guid.NewGuid().ToString(), Status = DeviceStatus.Active, AgentVersion = "0.8.0", AgentUpdateVersion = Newest, AgentUpdateAt = now });
            return await db.SaveChangesAsync();
        });
        var late = await Device("UP-LATE");
        Assert.Null(await CheckIn(late, "UP-LATE", "0.8.0"));
        await Db(db => db.Devices.Where(d => d.Hostname.StartsWith("FILL-")).ExecuteUpdateAsync(s => s.SetProperty(d => d.AgentUpdateAt, now.AddHours(-1))));
        Assert.NotNull(await CheckIn(late, "UP-LATE", "0.8.0"));
    }

    // ---- The watch over a new agent ----

    private static async Task<(string? Error, bool Restored)> Watch(string? install, Func<double, bool> healthy, Func<double, bool> connects, double giveUp = 3)
    {
        var restored = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var error = await new UpdateWatch
        {
            Install = () => Task.FromResult(install), Healthy = () => healthy(clock.Elapsed.TotalSeconds), OldAgentConnects = () => Task.FromResult(connects(clock.Elapsed.TotalSeconds)),
            Restore = () => { restored = true; return Task.CompletedTask; },
            Patience = TimeSpan.FromSeconds(0.6), Pause = TimeSpan.FromMilliseconds(30), GiveUp = TimeSpan.FromSeconds(giveUp),
        }.RunAsync();
        return (error, restored);
    }

    [Fact]
    public async Task The_old_agent_returns_only_when_the_new_one_is_to_blame()
    {
        Assert.Equal((null, false), await Watch(null, t => t > 0.2, _ => true));
        Assert.Equal(("exit 1603", false), await Watch("exit 1603", _ => false, _ => true)); // Windows Installer has already put everything back.
        var (error, restored) = await Watch(null, _ => false, _ => true);
        Assert.True(restored && error is not null);
        // A PC that has just left the network keeps the new agent,
        Assert.Equal((null, false), await Watch(null, _ => false, _ => false, giveUp: 1.5));
        // and it gets its full time once the network is back.
        Assert.Equal((null, false), await Watch(null, t => t > 1.3, t => t > 1));
    }
}
