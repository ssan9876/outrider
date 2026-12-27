using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Beacon.Agent;
using Beacon.Contracts;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Software;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Beacon.Tests;

public sealed class SoftwareTests(ServerFixture server) : IClassFixture<ServerFixture>, IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("beacon-download").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private async Task<T> Db<T>(Func<BeaconDb, Task<T>> action)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<BeaconDb>());
    }

    private Task Sweep(double minutes = 0) => Db(async db =>
    {
        await server.Services.GetRequiredService<JobService>().SweepAsync(db, DateTimeOffset.UtcNow.AddMinutes(minutes), default);
        return 0;
    });

    private static Task CheckIn(TestDevice device, string name, string agent = "0.5.0") =>
        device.Client.PostAsync("/agent/checkin", new CheckInRequest(name, agent, null, null, null), default);

    private async Task<TestDevice> Device(string name, string agent = "0.5.0")
    {
        var device = await ServerFixture.Enroll(await server.CreateKey(), name);
        await CheckIn(device, name, agent);
        return device;
    }

    private async Task<string> Upload(byte[] content)
    {
        var response = await server.Admin.PostAsync("/api/software/files", new ByteArrayContent(content));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sha256").GetString()!;
    }

    private static object Request(string name, string? sha256 = null, string? fileName = null, string install = "setup.exe /S", string? uninstall = null, object? detection = null, int timeoutMinutes = 10) =>
        new { name, version = "1.0", fileName, sha256, installCommand = install, uninstallCommand = uninstall, detection, successCodes = new[] { 7 }, timeoutMinutes };

    private async Task<Guid> Id(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<Guid> Package(byte[]? content = null, string? uninstall = null) => await Id(await server.Admin.PostAsJsonAsync("/api/software",
        Request($"App {Guid.NewGuid():N}", content is null ? null : await Upload(content), content is null ? null : "setup.exe", uninstall: uninstall)));

    private async Task<Guid> Deploy(Guid package, object target, int expected, int retries = 0, bool uninstall = false, bool ongoing = false, DateTimeOffset? startsAt = null) =>
        await Id(await server.Admin.PostAsJsonAsync("/api/deployments", new { packageId = package, uninstall, target, expectedDevices = expected, startsAt, expiresMinutes = 60, retries, retryMinutes = 30, ongoing }));

    private static object Target(params TestDevice[] devices) => new { deviceIds = devices.Select(d => d.Id) };
    private static object Named(string text) => new { rules = new[] { new { field = "Name", @operator = "Contains", value = text } } };

    private static async Task<JobOrder?> Work(TestDevice device)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { return (await device.Client.PostAsync<object, WorkResponse>("/agent/work", new { }, limit.Token)).Jobs.SingleOrDefault(); }
        catch (OperationCanceledException) { return null; }
    }

    private static Task Result(TestDevice device, JobOrder order, JobResult result) => device.Client.PostAsync($"/agent/jobs/{order.JobId}/result?attempt={order.Attempt}", result, default);
    private static readonly JobResult Good = new(3010, "", false, null, 5, Succeeded: true, Note: "Installed", RestartNeeded: true);
    private static readonly JobResult Bad = new(1603, "", false, "The installer ended with exit code 1603.", 5, Succeeded: false);

    private Task<JobDevice> Row(Guid job, TestDevice device) => Db(db => db.JobDevices.AsNoTracking().SingleAsync(t => t.JobId == job && t.DeviceId == device.Id));
    private Downloader Downloader(TestDevice device, List<string>? log = null) =>
        new(device.Client, _folder, text => { log?.Add(text); return Task.CompletedTask; }) { Pause = TimeSpan.FromMilliseconds(100), Patience = TimeSpan.FromSeconds(1) };

    [Fact]
    public async Task A_deployment_is_signed_downloaded_and_recorded()
    {
        TestDevice device = await Device("SW-1"), other = await Device("SW-2");
        var content = RandomNumberGenerator.GetBytes(3_000_000);
        var id = await Deploy(await Package(content), Target(device), 1);
        var order = (await Work(device))!;
        string? Check(JobOrder o) => o.Problem(device.Id, device.Config.ServerCaPem, DateTimeOffset.UtcNow);
        Assert.Null(Check(order));
        Assert.Contains("not valid", Check(order with { Software = order.Software!.Replace("/S", "/X") }));
        Assert.Contains("not valid", Check(order with { Software = null }));
        var software = SoftwareOrder.Parse(order.Software!);
        Assert.Equal((Convert.ToHexStringLower(SHA256.HashData(content)), 3_000_000, "setup.exe", 1), (software.Sha256, software.FileSize, software.FileName, software.MaxAttempts));
        Assert.Equal([7], software.SuccessCodes);

        // The download continues after the part that is already there.
        var url = $"/agent/jobs/{id}/file";
        await File.WriteAllBytesAsync(Path.Combine(_folder, software.Sha256 + ".part"), content[..2_000_000]);
        var log = new List<string>();
        Assert.Equal(content, await File.ReadAllBytesAsync(await Downloader(device, log).FetchAsync(url, software.Sha256!, software.FileSize, default)));
        Assert.Equal("Downloading, 66%", log[0]);
        // A damaged part is noticed and replaced; a file that never matches is refused.
        File.Delete(Path.Combine(_folder, software.Sha256!));
        await File.WriteAllBytesAsync(Path.Combine(_folder, software.Sha256 + ".part"), new byte[1_000_000]);
        Assert.Equal(content, await File.ReadAllBytesAsync(await Downloader(device).FetchAsync(url, software.Sha256!, software.FileSize, default)));
        Assert.Contains("does not match", (await Assert.ThrowsAsync<InvalidDataException>(() => Downloader(device).FetchAsync(url, new string('a', 64), software.FileSize, default))).Message);
        Assert.Contains("no longer has", (await Assert.ThrowsAsync<InvalidDataException>(() => Downloader(other).FetchAsync(url, new string('b', 64), 5, default))).Message);

        await device.Client.PostAsync($"/agent/jobs/{id}/progress", new ProgressReport(1, "Installing"), default);
        Assert.Equal((JobDeviceStatus.Running, "Installing"), (await Row(id, device)) is var running ? (running.Status, running.Note) : default);
        await Result(device, order, Good);
        var row = await Row(id, device);
        Assert.Equal((JobDeviceStatus.Succeeded, 3010, "Installed", true), (row.Status, row.ExitCode, row.Note, row.RestartNeeded));
        await Assert.ThrowsAsync<InvalidDataException>(() => Downloader(device).FetchAsync(url, new string('c', 64), 5, default)); // Finished devices have no more access.
    }

    [Fact]
    public async Task Failures_are_retried_later_and_old_attempts_do_not_count()
    {
        var device = await Device("RETRY-1");
        var id = await Deploy(await Package(), Target(device), 1, retries: 1);
        var first = (await Work(device))!;
        await Result(device, first, Bad);
        var row = await Row(id, device);
        Assert.Equal((JobDeviceStatus.Waiting, 2), (row.Status, row.Attempt));
        Assert.Contains("Attempt 1 of 2 failed", row.Note);
        Assert.Null(await Work(device)); // Not yet.
        await Db(db => db.JobDevices.Where(t => t.JobId == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.NotBefore, DateTimeOffset.UtcNow)));
        var second = (await Work(device))!;
        Assert.Equal(2, second.Attempt);
        Assert.Null(second.Problem(device.Id, device.Config.ServerCaPem, DateTimeOffset.UtcNow));
        await Result(device, first, Good); // Late news about the first attempt.
        Assert.Equal(JobDeviceStatus.Sent, (await Row(id, device)).Status);
        await Result(device, second, Bad);
        Assert.Equal(JobDeviceStatus.Failed, (await Row(id, device)).Status);

        // Stopping while a retry waits keeps the failure visible.
        var stopped = await Deploy(await Package(), Target(device), 1, retries: 3);
        await Result(device, (await Work(device))!, Bad);
        (await server.Admin.PostAsync($"/api/jobs/{stopped}/cancel", null)).EnsureSuccessStatusCode();
        Assert.Equal(JobDeviceStatus.Failed, (await Row(stopped, device)).Status);
    }

    [Fact]
    public async Task An_interrupted_download_is_not_a_failure()
    {
        var device = await Device("PAUSE-1");
        var id = await Deploy(await Package(), Target(device), 1);
        await Result(device, (await Work(device))!, new JobResult(null, "", false, null, 0, Requeue: true));
        var again = (await Work(device))!;
        Assert.Equal((id, 1), (again.JobId, again.Attempt));
        // A long download shows signs of life, so it is not given up.
        await device.Client.PostAsync($"/agent/jobs/{id}/started", new { }, default);
        await Db(db => db.JobDevices.Where(t => t.JobId == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.SentAt, DateTimeOffset.UtcNow.AddHours(-3)).SetProperty(t => t.ActiveAt, DateTimeOffset.UtcNow)));
        await Sweep();
        Assert.Equal(JobDeviceStatus.Running, (await Row(id, device)).Status);
        await Sweep(21);
        Assert.Equal(JobDeviceStatus.NoResult, (await Row(id, device)).Status);
        await device.Client.PostAsync($"/agent/jobs/{id}/progress", new ProgressReport(1, "Downloading, 50%"), default); // The laptop woke up.
        Assert.Equal(JobDeviceStatus.Running, (await Row(id, device)).Status);

        (await server.Admin.PostAsync($"/api/jobs/{id}/cancel", null)).EnsureSuccessStatusCode();
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => device.Client.PostAsync($"/agent/jobs/{id}/progress", new ProgressReport(1, "Installing"), default));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        await Result(device, again, new JobResult(null, "", false, null, 0, Succeeded: false, Cancelled: true));
        Assert.Equal(JobDeviceStatus.Cancelled, (await Row(id, device)).Status);
    }

    [Fact]
    public async Task Old_agents_and_early_devices_wait()
    {
        TestDevice old = await Device("OLD-1", "0.4.0"), early = await Device("EARLY-1");
        await Deploy(await Package(), Target(old), 1);
        Assert.Null(await Work(old));
        await CheckIn(old, "OLD-1");
        Assert.NotNull(await Work(old));
        var preview = await server.Admin.PostAsJsonAsync("/api/targets/preview", new { target = Target(old, early), software = true });
        Assert.Equal(0, (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outdated").GetInt32());

        var later = await Deploy(await Package(), Target(early), 1, startsAt: DateTimeOffset.UtcNow.AddHours(1));
        Assert.Null(await Work(early));
        await Sweep(61);
        Assert.Equal(JobDeviceStatus.Waiting, (await Row(later, early)).Status); // The open time counts from the start.
        await Db(db => db.Jobs.Where(j => j.Id == later).ExecuteUpdateAsync(s => s.SetProperty(j => j.StartsAt, DateTimeOffset.UtcNow)));
        Assert.Equal(later, (await Work(early))?.JobId);
    }

    [Fact]
    public async Task An_ongoing_deployment_covers_devices_that_come_later()
    {
        await Device("ONGOING-1");
        var package = await Package();
        var id = await Deploy(package, Named("ONGOING-"), 1, ongoing: true);
        var once = await Deploy(package, Named("ONGOING-"), 1);
        var later = await Device("ONGOING-2");
        await Sweep();
        var order = (await Work(later))!;
        Assert.Equal(id, order.JobId);
        Assert.Null(order.Problem(later.Id, later.Config.ServerCaPem, DateTimeOffset.UtcNow));
        Assert.False(await Db(db => db.JobDevices.AnyAsync(t => t.JobId == once && t.DeviceId == later.Id)));
        Assert.Equal(1, (await server.Admin.GetFromJsonAsync<JsonElement>("/api/software")).EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == package).GetProperty("openDeployments").GetInt32() - 1);

        // Someone who can only change the database cannot have altered software signed for new devices.
        await Db(db => db.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Software, j => j.Software!.Replace("setup.exe", "other.exe"))));
        var last = await Device("ONGOING-3");
        await Sweep();
        Assert.False(await Db(db => db.JobDevices.AnyAsync(t => t.JobId == id && t.DeviceId == last.Id)));
        var chosen = await server.Admin.PostAsJsonAsync("/api/deployments", new { packageId = package, target = Target(last), expectedDevices = 1, expiresMinutes = 60, ongoing = true });
        Assert.Equal(HttpStatusCode.BadRequest, chosen.StatusCode);
    }

    [Fact]
    public async Task The_library_checks_what_it_is_given()
    {
        async Task Refused(string expected, object request)
        {
            var response = await server.Admin.PostAsJsonAsync("/api/software", request);
            Assert.False(response.IsSuccessStatusCode);
            Assert.Contains(expected, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }
        var hash = await Upload([1, 2, 3]);
        await Refused("no longer on the server", Request("X1", new string('0', 64), "a.exe"));
        await Refused("no longer on the server", Request("X1", "../../settings.json", "a.exe"));
        await Refused("Rename the file", Request("X1", hash, "..\\a.exe"));
        await Refused("Rename the file", Request("X1", hash, "a&b.exe"));
        await Refused("one line", Request("X1", install: "a\r\nb"));
        await Refused("time limit", Request("X1", timeoutMinutes: 500));
        await Refused("match everything", Request("X1", detection: new { kind = "Program", value = "*" }));
        await Refused("start with a number", Request("X1", detection: new { kind = "Program", value = "7-Zip*", minimumVersion = "new" }));
        var id = await Id(await server.Admin.PostAsJsonAsync("/api/software", Request("Library", hash, "a.msi", detection: new { kind = "Program", value = "7-Zip*", minimumVersion = "25" })));
        await Refused("already exist", Request("LIBRARY"));

        var name = $"op-{Guid.NewGuid():N}"[..20];
        var viewerName = "v" + name;
        foreach (var (user, role) in new[] { (name, "Operator"), (viewerName, "Viewer") })
            (await server.Admin.PostAsJsonAsync("/api/users", new { username = user, password = ServerFixture.AdminPassword, role })).EnsureSuccessStatusCode();
        using HttpClient op = server.Browser(), viewer = server.Browser();
        (await op.PostAsJsonAsync("/api/auth/login", new { username = name, password = ServerFixture.AdminPassword })).EnsureSuccessStatusCode();
        (await viewer.PostAsJsonAsync("/api/auth/login", new { username = viewerName, password = ServerFixture.AdminPassword })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/software", Request("Mine"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync("/api/software/files", new ByteArrayContent([1]))).StatusCode);
        var device = await Device("LIB-1");
        var deploy = new { packageId = id, target = Target(device), expectedDevices = 1, expiresMinutes = 60 };
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/deployments", deploy)).StatusCode);
        var job = await Id(await op.PostAsJsonAsync("/api/deployments", deploy));
        Assert.Contains("setup.exe /S", await op.GetStringAsync("/api/software"));
        Assert.DoesNotContain("setup.exe /S", await viewer.GetStringAsync("/api/software"));
        Assert.DoesNotContain("setup.exe /S", await viewer.GetStringAsync($"/api/jobs/{job}"));

        // Files stay while an open deployment needs them, even after the package is gone.
        var files = server.Services.GetRequiredService<SoftwareFiles>();
        (await server.Admin.DeleteAsync($"/api/software/{id}")).EnsureSuccessStatusCode();
        await files.CleanAsync(DateTimeOffset.UtcNow.AddMinutes(-1), default);
        Assert.True(files.Exists(hash));
        await Db(db => db.Jobs.Where(j => j.Id == job).ExecuteUpdateAsync(s => s.SetProperty(j => j.ExpiresAt, DateTimeOffset.UtcNow.AddDays(3))));
        await files.CleanAsync(DateTimeOffset.UtcNow.AddDays(2), default);
        Assert.True(files.Exists(hash));
        (await op.PostAsync($"/api/jobs/{job}/cancel", null)).EnsureSuccessStatusCode();
        await files.CleanAsync(DateTimeOffset.UtcNow.AddDays(2), default);
        Assert.False(files.Exists(hash));
    }

    [Fact]
    public async Task Uninstalling_downloads_only_what_the_command_needs()
    {
        var device = await Device("REMOVE-1");
        var none = await Package([1, 2, 3], uninstall: "\"C:\\App\\remove.exe\" /S");
        await Deploy(none, Target(device), 1, uninstall: true);
        var order = (await Work(device))!;
        Assert.True(SoftwareOrder.Parse(order.Software!) is { Uninstall: true, Sha256: null, FileName: null });
        await Result(device, order, Good);
        await Deploy(await Package([1, 2, 4], uninstall: "msiexec /x \"SETUP.exe\" /qn"), Target(device), 1, uninstall: true);
        Assert.NotNull(SoftwareOrder.Parse((await Work(device))!.Software!).Sha256);
        var response = await server.Admin.PostAsJsonAsync("/api/deployments", new { packageId = await Package(), uninstall = true, target = Target(device), expectedDevices = 1, expiresMinutes = 60 });
        Assert.Contains("no uninstall command", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("25.10", "25.9", true)]
    [InlineData("25.01", "25.1", true)]
    [InlineData("25", "25.0.0", true)]
    [InlineData("24.9.8", "25", false)]
    [InlineData("v143.0.7499.41", "143.0.7499.40", true)]
    [InlineData(null, "1", false)]
    [InlineData("unknown", "1", false)]
    [InlineData(null, "", true)]
    public void Versions_are_compared_as_numbers(string? installed, string minimum, bool enough) => Assert.Equal(enough, Detection.VersionIsEnough(installed, minimum));

    [Theory]
    [InlineData("7-zip*", "7-Zip 25.01 (x64)", true)]
    [InlineData("7-Zip", "7-Zip 25.01 (x64)", false)]
    [InlineData("*Chrome", "Google Chrome", true)]
    public void Program_names_can_have_wildcards(string pattern, string name, bool matches) => Assert.Equal(matches, Detection.NameMatches(pattern, name));
}
