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

/// <summary>What the tests of jobs have in common.</summary>
public abstract class JobTestBase(ServerFixture server)
{
    protected ServerFixture Server => server;
    protected JobService Jobs => server.Services.GetRequiredService<JobService>();
    protected Task<JsonElement> Get(string path) => server.Admin.GetFromJsonAsync<JsonElement>(path);

    protected async Task<T> Db<T>(Func<BeaconDb, Task<T>> action)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<BeaconDb>());
    }

    protected async Task<TestDevice> Device(string name)
    {
        var device = await ServerFixture.Enroll(await server.CreateKey(), name);
        await device.CheckIn(name);
        return device;
    }

    protected static object Target(params TestDevice[] devices) => new { deviceIds = devices.Select(d => d.Id) };

    protected async Task<Guid> Start(object request, HttpClient? client = null)
    {
        var response = await (client ?? server.Admin).PostAsJsonAsync("/api/jobs", request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    protected Task<Guid> Action(TestDevice[] devices, int? maxConcurrent = null, int? stopAfterFailures = null) =>
        Start(new { kind = "Action", name = "Test", script = "'hello'", target = Target(devices), expectedDevices = devices.Length, maxConcurrent, stopAfterFailures });

    /// <summary>Asks for work, but gives up after a moment instead of holding the request open.</summary>
    protected static async Task<List<JobOrder>> Work(TestDevice device, double seconds = 1.5)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { return (await device.Client.PostAsync<object, WorkResponse>("/agent/work", new { }, limit.Token)).Jobs; }
        catch (OperationCanceledException) { return []; }
    }

    protected static Task Result(TestDevice device, Guid job, int? exitCode = 0, string output = "", string? error = null) =>
        device.Client.PostAsync($"/agent/jobs/{job}/result", new JobResult(exitCode, output, false, error, 5), default);

    protected static Task Started(TestDevice device, Guid job) => device.Client.PostAsync($"/agent/jobs/{job}/started", new { }, default);

    protected async Task<Dictionary<string, int>> Counts(Guid job) =>
        (await Get($"/api/jobs/{job}")).GetProperty("counts").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());

    protected async Task<HttpClient> SignedIn(string role)
    {
        var name = $"{role}-{Guid.NewGuid():N}"[..30];
        (await server.Admin.PostAsJsonAsync("/api/users", new { username = name, password = ServerFixture.AdminPassword, role })).EnsureSuccessStatusCode();
        var client = server.Browser();
        (await client.PostAsJsonAsync("/api/auth/login", new { username = name, password = ServerFixture.AdminPassword })).EnsureSuccessStatusCode();
        return client;
    }
}
