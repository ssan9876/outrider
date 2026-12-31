using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Beacon.Agent;
using Beacon.Contracts;
using Beacon.Server.ActiveDirectory;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Beacon.Tests;

/// <summary>Approval, stopping and history.</summary>
public sealed class JobControlTests(ServerFixture server) : JobTestBase(server), IClassFixture<ServerFixture>
{
    // ---- Ending running scripts ----

    private static async Task<List<Guid>> Stops(TestDevice device)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        try { return (await device.Client.PostAsync<object, WorkResponse>("/agent/work", new { }, limit.Token)).Stop ?? []; }
        catch (OperationCanceledException) { return []; }
    }

    private Task<int> Version(TestDevice device, string version) => Db(db => db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.AgentVersion, version)));

    [Fact]
    public async Task A_running_script_can_be_ended()
    {
        var (a, old) = (await Device("STOP-A"), await Device("STOP-OLD"));
        await Version(a, "0.8.0");
        await Version(old, "0.7.0");
        var job = await Action([a, old]);
        foreach (var d in new[] { a, old }) { Assert.Single(await Work(d)); await Started(d, job); }

        // Stopping normally leaves it alone. That can be changed afterwards, and a waiting device hears of it at once.
        (await Server.Admin.PostAsync($"/api/jobs/{job}/cancel", null)).EnsureSuccessStatusCode();
        Assert.Empty(await Stops(a));
        var waiting = a.Client.PostAsync<object, WorkResponse>("/agent/work", new { }, default);
        await Task.Delay(300);
        (await Server.Admin.PostAsync($"/api/jobs/{job}/cancel?running=true", null)).EnsureSuccessStatusCode();
        Assert.Equal([job], (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Stop!);
        Assert.Empty(await Stops(a)); // Not again straight away,
        await Db(db => db.JobDevices.Where(t => t.JobId == job).ExecuteUpdateAsync(s => s.SetProperty(t => t.StopSentAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
        Assert.Equal([job], await Stops(a)); // but while there is no result.
        Assert.Empty(await Stops(old));

        await a.Client.PostAsync($"/agent/jobs/{job}/result", new JobResult(null, "half", false, "Stopped by an administrator while it was running.", 5, Cancelled: true), default);
        await Result(old, job);
        Assert.Equal(new() { ["Cancelled"] = 1, ["Succeeded"] = 1 }, await Counts(job));
        await Db(db => db.JobDevices.Where(t => t.JobId == job).ExecuteUpdateAsync(s => s.SetProperty(t => t.StopSentAt, (DateTimeOffset?)null)));
        Assert.Empty(await Stops(a));
        Assert.Equal(HttpStatusCode.Conflict, (await Server.Admin.PostAsync($"/api/jobs/{job}/cancel?running=true", null)).StatusCode);
    }

    // ---- A second administrator ----

    private async Task Settings(int? approvalDevices = null, int? jobHistoryDays = null, int? auditDays = null) =>
        (await Server.Admin.PutAsJsonAsync("/api/settings", new { approvalDevices, jobHistoryDays, auditDays })).EnsureSuccessStatusCode();

    [Fact]
    public async Task Large_actions_wait_for_a_second_administrator()
    {
        var second = await SignedIn("Administrator");
        var op = await SignedIn("Operator");
        TestDevice[] all = [await Device("AP-1"), await Device("AP-2"), await Device("AP-GONE")];
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PutAsJsonAsync("/api/settings", new { approvalDevices = 9 })).StatusCode);
        await Settings(approvalDevices: 3);
        try
        {
            var small = await Action([all[0], all[1]]);
            Assert.Single(await Work(all[0]));
            await Result(all[0], small);
            Assert.False((await Get($"/api/jobs/{small}")).GetProperty("awaitingApproval").GetBoolean());

            var job = await Action(all, maxConcurrent: 2);
            await Jobs.SweepAsync(await Fresh(), DateTimeOffset.UtcNow, default);
            Assert.Empty(await Work(all[2]));
            Assert.All(await Db(db => db.JobDevices.Where(t => t.JobId == job).ToListAsync()), t => Assert.Equal("", t.Signature));
            Assert.Contains(job.ToString(), await op.GetStringAsync("/api/approvals"));

            // Not by an operator, and not by the person who asked, however many sessions they have.
            Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync($"/api/jobs/{job}/approve", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await Server.Admin.PostAsync($"/api/jobs/{job}/approve", null)).StatusCode);

            await Db(db => db.Devices.Where(d => d.Id == all[2].Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeviceStatus.Revoked)));
            var results = await Task.WhenAll(second.PostAsync($"/api/jobs/{job}/approve", null), second.PostAsync($"/api/jobs/{job}/approve", null));
            Assert.Single(results, r => r.IsSuccessStatusCode);
            var order = Assert.Single(await Work(all[0]));
            Assert.Null(order.Problem(all[0].Id, all[0].Config.ServerCaPem, DateTimeOffset.UtcNow));
            Assert.InRange(order.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(58), DateTimeOffset.UtcNow.AddMinutes(61));
            Assert.Equal(new() { ["Sent"] = 1, ["Waiting"] = 1, ["Cancelled"] = 1 }, await Counts(job));
            Assert.DoesNotContain(job.ToString(), await op.GetStringAsync("/api/approvals"));
        }
        finally { await Settings(jobHistoryDays: 180); }
    }

    [Fact]
    public async Task What_is_declined_or_not_approved_in_time_never_runs()
    {
        var second = await SignedIn("Administrator");
        var device = await Device("AP-NO");
        await Settings(approvalDevices: 1);
        try
        {
            var declined = await Action([device]);
            (await second.PostAsync($"/api/jobs/{declined}/cancel", null)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Conflict, (await second.PostAsync($"/api/jobs/{declined}/approve", null)).StatusCode);
            var late = await Action([device]);
            await Db(db => db.Jobs.Where(j => j.Id == late).ExecuteUpdateAsync(s => s.SetProperty(j => j.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
            Assert.Equal(HttpStatusCode.Conflict, (await second.PostAsync($"/api/jobs/{late}/approve", null)).StatusCode);
            Assert.Empty(await Work(device));
            // The questions that come with the server change nothing, so they are never held up.
            var builtIn = await Start(new { kind = "Question", builtIn = "disk-space", target = Target(device), expectedDevices = 1 });
            Assert.Equal(builtIn, Assert.Single(await Work(device)).JobId);
            await Result(device, builtIn);
            // Any other script runs with full rights, whatever it is called.
            var typed = await Start(new { kind = "Question", name = "Q", script = "'x'", timeoutSeconds = 30, target = Target(device), expectedDevices = 1 });
            var response = await Server.Admin.PostAsJsonAsync("/api/scripts", new { kind = "Question", name = "Sensor", body = "'x'", timeoutSeconds = 30 });
            var scriptId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            await Start(new { kind = "Question", scriptId, target = Target(device), expectedDevices = 1 });
            // Naming a built-in question as well does not help.
            await Start(new { kind = "Question", scriptId, builtIn = "disk-space", target = Target(device), expectedDevices = 1 });
            Assert.Empty(await Work(device));
            (await second.PostAsync($"/api/jobs/{typed}/approve", null)).EnsureSuccessStatusCode();
            Assert.Equal(typed, Assert.Single(await Work(device)).JobId);
        }
        finally { await Settings(jobHistoryDays: 180); }
    }

    // ---- History ----

    private async Task<BeaconDb> Fresh() { await Task.CompletedTask; return Server.Services.CreateScope().ServiceProvider.GetRequiredService<BeaconDb>(); }

    [Fact]
    public async Task Old_results_are_deleted_but_open_work_and_recent_results_stay()
    {
        var device = await Device("PRUNE");
        var (old, recent, open) = (await Action([device]), await Action([device]), await Action([device]));
        foreach (var job in new[] { old, recent }) { Assert.Single(await Work(device)); await Result(device, job); }
        var past = DateTimeOffset.UtcNow.AddDays(-40);
        await Db(db => db.Jobs.Where(j => j.Id == old || j.Id == open).ExecuteUpdateAsync(s => s.SetProperty(j => j.ExpiresAt, past).SetProperty(j => j.CreatedAt, past)));
        await Db(async db => { db.AddAudit("x", "old.entry"); await db.SaveChangesAsync(); return await db.Audit.Where(a => a.Action == "old.entry").ExecuteUpdateAsync(s => s.SetProperty(a => a.At, DateTimeOffset.UtcNow.AddDays(-400))); });

        await Settings(); // Keep everything
        await JobService.PruneAsync(await Fresh(), DateTimeOffset.UtcNow, default);
        Assert.Equal(3, await Db(db => db.Jobs.CountAsync(j => j.Id == old || j.Id == recent || j.Id == open)));
        await Settings(jobHistoryDays: 30, auditDays: 365);
        await JobService.PruneAsync(await Fresh(), DateTimeOffset.UtcNow, default);
        await Settings(jobHistoryDays: 180);
        Assert.Equal([recent, open], await Db(db => db.Jobs.Where(j => j.Id == old || j.Id == recent || j.Id == open).OrderBy(j => j.Id).Select(j => j.Id).ToListAsync()));
        Assert.Equal(0, await Db(db => db.JobDevices.CountAsync(t => t.JobId == old)));
        Assert.False(await Db(db => db.Audit.AnyAsync(a => a.Action == "old.entry")));
        Assert.Equal(HttpStatusCode.BadRequest, (await Server.Admin.PutAsJsonAsync("/api/settings", new { auditDays = 30 })).StatusCode);
    }
}
