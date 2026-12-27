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

public sealed class JobTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    private JobService Jobs => server.Services.GetRequiredService<JobService>();
    private Task<JsonElement> Get(string path) => server.Admin.GetFromJsonAsync<JsonElement>(path);

    private async Task<T> Db<T>(Func<BeaconDb, Task<T>> action)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<BeaconDb>());
    }

    private async Task<TestDevice> Device(string name)
    {
        var device = await ServerFixture.Enroll(await server.CreateKey(), name);
        await device.CheckIn(name);
        return device;
    }

    private static object Target(params TestDevice[] devices) => new { deviceIds = devices.Select(d => d.Id) };

    private async Task<Guid> Start(object request, HttpClient? client = null)
    {
        var response = await (client ?? server.Admin).PostAsJsonAsync("/api/jobs", request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private Task<Guid> Action(TestDevice[] devices, int? maxConcurrent = null, int? stopAfterFailures = null) =>
        Start(new { kind = "Action", name = "Test", script = "'hello'", target = Target(devices), expectedDevices = devices.Length, maxConcurrent, stopAfterFailures });

    /// <summary>Asks for work, but gives up after a moment instead of holding the request open.</summary>
    private static async Task<List<JobOrder>> Work(TestDevice device, double seconds = 1.5)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { return (await device.Client.PostAsync<object, WorkResponse>("/agent/work", new { }, limit.Token)).Jobs; }
        catch (OperationCanceledException) { return []; }
    }

    private static Task Result(TestDevice device, Guid job, int? exitCode = 0, string output = "", string? error = null) =>
        device.Client.PostAsync($"/agent/jobs/{job}/result", new JobResult(exitCode, output, false, error, 5), default);

    private static Task Started(TestDevice device, Guid job) => device.Client.PostAsync($"/agent/jobs/{job}/started", new { }, default);

    private async Task<Dictionary<string, int>> Counts(Guid job) =>
        (await Get($"/api/jobs/{job}")).GetProperty("counts").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());

    private async Task<HttpClient> SignedIn(string role)
    {
        var name = $"{role}-{Guid.NewGuid():N}"[..30];
        (await server.Admin.PostAsJsonAsync("/api/users", new { username = name, password = ServerFixture.AdminPassword, role })).EnsureSuccessStatusCode();
        var client = server.Browser();
        (await client.PostAsJsonAsync("/api/auth/login", new { username = name, password = ServerFixture.AdminPassword })).EnsureSuccessStatusCode();
        return client;
    }

    // ---- Questions ----

    [Fact]
    public async Task A_question_reaches_waiting_devices_at_once_and_answers_are_counted()
    {
        TestDevice[] devices = [await Device("Q-1"), await Device("Q-2"), await Device("Q-3")];
        var waiting = devices.Select(d => Work(d, 20)).ToList();
        await Task.Delay(500);
        Assert.All(waiting, w => Assert.False(w.IsCompleted));
        var id = await Start(new { kind = "Question", builtIn = "pending-restart", target = Target(devices), expectedDevices = 3 });
        var orders = await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(orders, o => Assert.True(Assert.Single(o).Question));

        await Result(devices[0], id, output: "No\r\nExtra line\r\nNo\r\n");
        await Result(devices[1], id, output: "No");
        await Result(devices[2], id, exitCode: 1, output: "broken");
        await Result(devices[1], id, output: "Second answers are ignored");
        var answers = (await Get($"/api/jobs/{id}/answers")).GetProperty("items").EnumerateArray().ToDictionary(a => a.GetProperty("answer").GetString()!, a => a.GetProperty("count").GetInt32());
        Assert.Equal(new() { ["No"] = 2, ["Extra line"] = 1 }, answers);
        Assert.Equal(new() { ["Succeeded"] = 2, ["Failed"] = 1 }, await Counts(id));
        var failed = await Get($"/api/jobs/{id}/devices?status=Failed");
        Assert.Equal(devices[2].Id, Assert.Single(failed.GetProperty("deviceIds").EnumerateArray()).GetGuid());
    }

    [Fact]
    public async Task Orders_are_signed_for_one_device_and_cannot_be_changed()
    {
        var device = await Device("SIGN-1");
        await Start(new { kind = "Question", builtIn = "uptime", target = Target(device), expectedDevices = 1 });
        var order = Assert.Single(await Work(device));
        string? Check(JobOrder o, Guid? id = null, DateTimeOffset? now = null) => o.Problem(id ?? device.Id, device.Config.ServerCaPem, now ?? DateTimeOffset.UtcNow);
        Assert.Null(Check(order));
        Assert.Contains("not valid", Check(order, Guid.NewGuid()));
        Assert.Contains("not valid", Check(order with { Script = order.Script + " " }));
        Assert.Contains("not valid", Check(order with { Question = false }));
        Assert.Contains("not valid", Check(order with { JobId = Guid.NewGuid() }));
        Assert.Contains("not valid", Check(order with { ExpiresAt = order.ExpiresAt.AddDays(1) }));
        Assert.Contains("expired", Check(order, now: order.ExpiresAt.AddSeconds(1)));
        Assert.Contains("cannot be read", Check(order with { Signature = "???" }));
        // A device certificate may not sign jobs, and another signer's certificate does not fit the signature.
        Assert.Contains("not valid", Check(order with { SignerPem = device.Config.ServerCaPem }));
        Assert.Contains("not trusted", Check(order with { SignerPem = device.CertificatePem }));
    }

    // ---- Actions ----

    [Fact]
    public async Task A_device_runs_one_action_at_a_time_and_gets_each_order_once()
    {
        var device = await Device("ONE-1");
        var first = await Action([device]);
        var second = await Action([device]);
        Assert.Equal(first, Assert.Single(await Work(device)).JobId);
        Assert.Empty(await Work(device));
        var question = await Start(new { kind = "Question", builtIn = "uptime", target = Target(device), expectedDevices = 1 });
        Assert.Equal(question, Assert.Single(await Work(device)).JobId);

        await Started(device, first);
        Assert.Equal(1, (await Counts(first))["Running"]);
        var next = Work(device, 10);
        await Result(device, first, exitCode: 3, output: "text\0 \ud83d\ude00");
        Assert.Equal(second, Assert.Single(await next).JobId);
        var row = await Get($"/api/jobs/{first}/devices/{device.Id}");
        Assert.Equal(("Failed", 3, "text \ud83d\ude00"), (row.GetProperty("status").GetString(), row.GetProperty("exitCode").GetInt32(), row.GetProperty("output").GetString()));
        Assert.Equal(2, (await Get($"/api/devices/{device.Id}/jobs")).GetArrayLength());
    }

    [Fact]
    public async Task An_unconfirmed_order_is_sent_again_and_a_silent_device_is_closed()
    {
        var device = await Device("LOST-1");
        var id = await Action([device]);
        Assert.Single(await Work(device));
        await Db(db => db.JobDevices.Where(t => t.JobId == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.SentAt, DateTimeOffset.UtcNow - JobService.Lease)));
        Assert.Equal(id, Assert.Single(await Work(device)).JobId);
        await Started(device, id);
        await Db(async db => { await Jobs.SweepAsync(db, DateTimeOffset.UtcNow.AddMinutes(19), default); return 0; });
        Assert.Equal(1, (await Counts(id))["Running"]); // 10 minutes for the script plus 10 of grace.
        await Db(async db => { await Jobs.SweepAsync(db, DateTimeOffset.UtcNow.AddMinutes(21), default); return 0; });
        Assert.Equal(1, (await Counts(id))["NoResult"]);
        await Result(device, id); // Late, but true.
        Assert.Equal(1, (await Counts(id))["Succeeded"]);

        var expired = await Action([device]);
        await Db(async db => { await Jobs.SweepAsync(db, DateTimeOffset.UtcNow.AddMinutes(61), default); return 0; });
        Assert.Equal(1, (await Counts(expired))["Expired"]);
        Assert.Empty(await Work(device));
    }

    [Fact]
    public async Task The_limit_on_devices_at_once_holds_and_places_are_refilled()
    {
        var devices = await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Device($"LIMIT-{i}")));
        var id = await Action(devices, maxConcurrent: 3);
        var got = await Task.WhenAll(devices.Select(d => Work(d)));
        Assert.Equal(3, got.Sum(g => g.Count));
        var rest = devices.Where((_, i) => got[i].Count == 0).ToList();
        var waiting = rest.Select(d => Work(d, 8)).ToList();
        await Task.Delay(500);
        await Result(devices[Array.FindIndex(got, g => g.Count == 1)], id);
        await Task.WhenAny(waiting).WaitAsync(TimeSpan.FromSeconds(4));
        await Task.WhenAll(waiting);
        Assert.Equal(1, waiting.Sum(w => w.Result.Count));
    }

    [Fact]
    public async Task An_action_stops_itself_after_too_many_failures()
    {
        var devices = await Task.WhenAll(Enumerable.Range(1, 4).Select(i => Device($"STOP-{i}")));
        var id = await Action(devices, maxConcurrent: 1, stopAfterFailures: 2);
        for (var failures = 0; failures < 2; failures++)
            foreach (var device in devices)
                if ((await Work(device, 0.6)).Count == 1) { await Result(device, id, exitCode: 1); break; }
        Assert.Equal(new() { ["Failed"] = 2, ["Cancelled"] = 2 }, await Counts(id));
        Assert.Contains("2 devices failed", (await Get($"/api/jobs/{id}")).GetProperty("endReason").GetString());
        foreach (var device in devices) Assert.Empty(await Work(device, 0.6));
    }

    [Fact]
    public async Task Cancelling_stops_waiting_devices_and_ones_that_have_not_started()
    {
        TestDevice sent = await Device("CANCEL-1"), waiting = await Device("CANCEL-2");
        var id = await Action([sent, waiting]);
        Assert.Single(await Work(sent));
        Assert.True((await server.Admin.PostAsync($"/api/jobs/{id}/cancel", null)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await server.Admin.PostAsync($"/api/jobs/{id}/cancel", null)).StatusCode);
        Assert.Empty(await Work(waiting));
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => Started(sent, id));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Fact]
    public async Task Devices_only_reach_their_own_jobs()
    {
        TestDevice mine = await Device("OWN-1"), other = await Device("OWN-2");
        var id = await Action([mine]);
        Assert.Empty(await Work(other));
        Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<HttpRequestException>(() => Result(other, id))).StatusCode);
        using var anonymous = new ServerClient(mine.Config.ServerUrl, mine.Config.ServerCaPem, null);
        await Assert.ThrowsAsync<RejectedException>(() => anonymous.PostAsync("/agent/work", new { }, default));

        (await server.Admin.PostAsync($"/api/devices/{mine.Id}/revoke", null)).EnsureSuccessStatusCode();
        await Assert.ThrowsAsync<RejectedException>(() => mine.Client.PostAsync("/agent/work", new { }, default));
    }

    // ---- Who may do what ----

    [Fact]
    public async Task Roles_limit_scripts_and_output()
    {
        var device = await Device("ROLE-1");
        using var viewer = await SignedIn("Viewer");
        using var operatorUser = await SignedIn("Operator");
        var typed = new { kind = "Action", name = "x", script = "'x'", target = Target(device), expectedDevices = 1 };
        var builtIn = new { kind = "Action", builtIn = "flush-dns", target = Target(device), expectedDevices = 1 };
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/jobs", builtIn)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorUser.PostAsJsonAsync("/api/jobs", typed)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorUser.PostAsJsonAsync("/api/scripts", new { kind = "Action", name = "mine", body = "1", timeoutSeconds = 60 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/scripts?kind=Action")).StatusCode);

        (await server.Admin.PostAsJsonAsync("/api/scripts", new { kind = "Action", name = "Saved one", body = "'saved'\n'two'", timeoutSeconds = 60 })).EnsureSuccessStatusCode();
        var scripts = await operatorUser.GetFromJsonAsync<JsonElement>("/api/scripts?kind=Action");
        var saved = scripts.EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Saved one").GetProperty("id").GetString();
        var id = await Start(new { kind = "Action", scriptId = saved, target = Target(device), expectedDevices = 1 }, operatorUser);
        Assert.Equal("'saved'\r\n'two'", Assert.Single(await Work(device)).Script);
        await Result(device, id, output: "secret");

        Assert.Equal(JsonValueKind.Null, (await viewer.GetFromJsonAsync<JsonElement>($"/api/jobs/{id}")).GetProperty("script").ValueKind);
        Assert.DoesNotContain("secret", await viewer.GetStringAsync($"/api/jobs/{id}/devices"));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/api/jobs/{id}/devices/{device.Id}")).StatusCode);
        Assert.Contains("secret", await operatorUser.GetStringAsync($"/api/jobs/{id}/devices/{device.Id}"));
        Assert.Contains((await Get("/api/audit")).EnumerateArray(), a => a.GetProperty("action").GetString() == "action.started" && a.GetProperty("target").GetString() == "Saved one");
    }

    [Fact]
    public async Task Nothing_starts_without_a_clear_and_confirmed_target()
    {
        var device = await Device("CONFIRM-1");
        async Task<string> Refused(object target, int expected)
        {
            var response = await server.Admin.PostAsJsonAsync("/api/jobs", new { kind = "Action", builtIn = "flush-dns", target, expectedDevices = expected });
            Assert.False(response.IsSuccessStatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
        }
        Assert.Contains("Choose which", await Refused(new { }, 1));
        Assert.Contains("Choose which", await Refused(new { all = true, deviceIds = new[] { device.Id } }, 1));
        Assert.Contains("between 1 and 20 rules", await Refused(new { rules = Array.Empty<object>() }, 1));
        Assert.Contains("needs a value", await Refused(new { rules = new[] { new { field = "Name", @operator = "Contains", value = " " } } }, 1));
        Assert.Contains("instead of 2", await Refused(Target(device), 2));
        Assert.Contains("No active devices", await Refused(new { deviceIds = new[] { Guid.NewGuid() } }, 0));
        var pending = await ServerFixture.Enroll(await server.CreateKey(requireApproval: true), "CONFIRM-2");
        Assert.Contains("No active devices", await Refused(Target(pending), 1));
        await Assert.ThrowsAsync<RejectedException>(() => pending.Client.PostAsync("/agent/work", new { }, default));
    }

    // ---- Groups ----

    [Fact]
    public async Task Groups_follow_their_rules()
    {
        TestDevice a = await Device("GRP_A1"), b = await Device("GRPXA2"), c = await Device("GRP-B1");
        await Db(async db =>
        {
            db.DirectoryComputers.Add(new DirectoryComputer { Id = Guid.NewGuid(), Name = "grp_a1", Domain = "lab.local", Container = "lab.local/PCs/Sales", Enabled = true, Groups = ["Pilot"] });
            await db.SaveChangesAsync();
            await db.Devices.Where(d => d.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Domain, "LAB.local").SetProperty(d => d.OsName, "Windows 10 LTSC"));
            db.Software.Add(new DeviceSoftware { DeviceId = b.Id, Name = "7-Zip 25" });
            return await db.SaveChangesAsync();
        });
        async Task<string[]> Match(params (string Field, string Operator, string Value)[] rules)
        {
            var response = await server.Admin.PostAsJsonAsync("/api/targets/preview", new { target = new { rules = rules.Append(("Name", "Contains", "GRP")).Select(r => new { field = r.Item1, @operator = r.Item2, value = r.Item3 }) } });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return [.. (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sample").EnumerateArray().Select(s => s.GetString()!).Order(StringComparer.Ordinal)];
        }
        Assert.Equal(["GRP_A1"], await Match(("Name", "Contains", "grp_"))); // _ and % are not wildcards.
        Assert.Equal(["GRP-B1", "GRPXA2"], await Match(("Name", "IsNot", "grp_a1")));
        Assert.Equal(["GRP_A1"], await Match(("OperatingSystem", "Contains", "windows 10"), ("Tag", "Is", "LAB")));
        Assert.Empty(await Match(("Tag", "IsNot", "lab")));
        Assert.Equal(["GRPXA2"], await Match(("Software", "Contains", "7-zip")));
        Assert.Equal(["GRP-B1", "GRP_A1"], await Match(("Software", "NotContains", "7-zip")));
        Assert.Equal(["GRP_A1"], await Match(("Location", "Is", "lab.local/PCs"))); // Includes the OUs inside it.
        Assert.Empty(await Match(("Location", "Is", "lab.local/PC")));
        Assert.Equal(["GRP_A1"], await Match(("DirectoryGroup", "Is", "pilot")));
        Assert.Equal(["GRP-B1", "GRPXA2"], await Match(("Domain", "IsNot", "lab.local"))); // Unknown counts as different.

        Assert.False((await server.Admin.PostAsJsonAsync("/api/groups", new { name = "Empty", rules = Array.Empty<object>() })).IsSuccessStatusCode);
        var created = await server.Admin.PostAsJsonAsync("/api/groups", new { name = "Chosen", deviceIds = new[] { a.Id, c.Id } });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await server.Admin.PostAsJsonAsync("/api/groups", new { name = "chosen", deviceIds = new[] { a.Id } })).StatusCode);
        Assert.Equal(2, (await Get("/api/groups")).EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == id).GetProperty("count").GetInt32());
        var job = await Start(new { kind = "Action", builtIn = "flush-dns", target = new { groupId = id }, expectedDevices = 2 });
        Assert.Equal("Group: Chosen", (await Get($"/api/jobs/{job}")).GetProperty("targetText").GetString());
        (await server.Admin.DeleteAsync($"/api/groups/{id}")).EnsureSuccessStatusCode();
        Assert.Equal(2, (await Counts(job))["Waiting"]);
    }

    // ---- Domain sign-in ----

    [Theory]
    [InlineData("80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data 52e, v65f4", "not correct", false)]
    [InlineData("80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data 775, v65f4", "locked", false)]
    [InlineData("80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data 773, v65f4", "must be changed", true)]
    [InlineData("80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data 531, v65f4", "from this computer", false)]
    [InlineData("80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data 57, v65f4", "code 57", false)]
    [InlineData(null, "not correct", false)]
    public void The_domains_reason_for_a_refusal_is_kept(string? detail, string expected, bool passwordExpired)
    {
        var (message, expired) = DirectoryClient.RefusalReason(detail);
        Assert.Contains(expected, message);
        Assert.Equal(passwordExpired, expired);
    }
}
