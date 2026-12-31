using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Beacon.Agent;
using Beacon.Contracts;
using Beacon.Server;
using Beacon.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beacon.Tests;

/// <summary>The real Linux agent, running inside the test process against a real server.</summary>
public sealed class LinuxAgentTests(ServerFixture server) : JobTestBase(server), IClassFixture<ServerFixture>
{
    private sealed class RunningAgent(AgentWorker worker, AgentStore store) : IAsyncDisposable
    {
        public Guid Id => store.LoadState()!.DeviceId;
        public AgentStore Store => store;
        public async ValueTask DisposeAsync()
        {
            await worker.StopAsync(default);
            worker.Dispose();
            Directory.Delete(store.Directory, true);
        }
    }

    private async Task<RunningAgent> Agent()
    {
        var store = new AgentStore(Path.Combine(Path.GetTempPath(), $"agent-{Guid.NewGuid():N}"));
        store.SaveConfig(await Server.CreateKey());
        var worker = new AgentWorker(store, NullLogger<AgentWorker>.Instance);
        await worker.StartAsync(default);
        await Until(async () => store.LoadState() is { } state && await Db(db => db.Devices.AnyAsync(d => d.Id == state.DeviceId && d.InventoryAt != null)));
        return new RunningAgent(worker, store);
    }

    private static async Task Until(Func<Task<bool>> done, int seconds = 30)
    {
        for (var i = 0; i < seconds * 5; i++)
        {
            if (await done()) return;
            await Task.Delay(200);
        }
        Assert.Fail("It took too long.");
    }

    private Task<Guid> Script(Guid device, string script, int timeoutSeconds = 60) =>
        Start(new { kind = "Action", platform = "Linux", name = "Test", script, timeoutSeconds, target = new { deviceIds = new[] { device } }, expectedDevices = 1 });

    private async Task<JobDevice> Finished(Guid job)
    {
        JobDevice? row = null;
        await Until(async () => (row = await Db(db => db.JobDevices.AsNoTracking().SingleAsync(t => t.JobId == job))).FinishedAt is not null);
        return row!;
    }

    [Fact]
    public async Task A_new_package_revives_a_device_whose_certificate_expired()
    {
        var store = new AgentStore(Path.Combine(Path.GetTempPath(), $"agent-{Guid.NewGuid():N}"));
        try
        {
            store.SaveConfig(await Server.CreateKey());
            using (var worker = new AgentWorker(store, NullLogger<AgentWorker>.Instance)) await worker.RunOnceAsync(default);
            var id = store.LoadState()!.DeviceId;
            var certs = Path.Combine(Server.Services.GetRequiredService<ServerOptions>().DataDirectory, "certs");
            using var ca = X509Certificate2.CreateFromPemFile(Path.Combine(certs, "ca.crt"), Path.Combine(certs, "ca.key"));
            using var key = store.CreateKey();
            var request = new CertificateRequest($"CN={id}", key.Key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
            using var expired = request.Create(ca.SubjectName, X509SignatureGenerator.CreateForECDsa(ca.GetECDsaPrivateKey()!), DateTimeOffset.UtcNow.AddHours(-20), DateTimeOffset.UtcNow.AddHours(-1), RandomNumberGenerator.GetBytes(16));
            store.SaveState(new AgentState(id, store.Install(expired.ExportCertificatePem(), key)));

            using var late = new AgentWorker(store, NullLogger<AgentWorker>.Instance);
            Assert.Contains("expired", (await Assert.ThrowsAsync<RejectedException>(() => late.RunOnceAsync(default))).Message);
            Assert.Equal(id, store.LoadState()!.DeviceId); // Without a new key nothing is thrown away.
            store.SaveConfig(await Server.CreateKey());
            Assert.Equal(AgentStates.Active, (await late.RunOnceAsync(default)).State);
            Assert.NotEqual(id, store.LoadState()!.DeviceId);
        }
        finally { Directory.Delete(store.Directory, true); }
    }

    /// <summary>A server that is reachable but fails when the agent says that it starts.</summary>
    [Theory]
    [InlineData(false)] // It does not answer in time.
    [InlineData(true)] // It refuses the device.
    public async Task An_order_that_cannot_be_announced_still_ends_with_a_result(bool refuses)
    {
        var store = new AgentStore(Path.Combine(Path.GetTempPath(), $"agent-{Guid.NewGuid():N}"));
        using var stop = new CancellationTokenSource();
        try
        {
            store.SaveConfig(await Server.CreateKey());
            using (var worker = new AgentWorker(store, NullLogger<AgentWorker>.Instance)) await worker.RunOnceAsync(default);
            var state = store.LoadState()!;
            var job = await Script(state.DeviceId, "echo ran");
            // The first connection only waits for work. The second one belongs to the job.
            var connections = 0;
            ServerClient Connect(AgentConfig config) => new(config.ServerUrl, config.ServerCaPem, Interlocked.Increment(ref connections) == 2 && refuses ? null : store.FindCertificate(state.CertThumbprint),
                connections == 2 && !refuses ? TimeSpan.FromTicks(1) : TimeSpan.FromSeconds(150));
            var runner = new JobRunner(store, Connect, new SystemUpdater(store, NullLogger.Instance), NullLogger.Instance, () => { });
            var running = runner.RunAsync(stop.Token);
            await Until(async () => await Task.FromResult(Directory.EnumerateFiles(Path.Combine(store.Directory, "jobs"), "*.json").Any(f => File.ReadAllText(f).Contains("durationMs"))));
            stop.Cancel();
            await running;
            // Reported as soon as there is a working connection.
            using var again = new CancellationTokenSource();
            running = new JobRunner(store, Connect, new SystemUpdater(store, NullLogger.Instance), NullLogger.Instance, () => { }).RunAsync(again.Token);
            var row = await Finished(job);
            again.Cancel();
            await running;
            Assert.Equal(refuses ? (JobDeviceStatus.Failed, null) : (JobDeviceStatus.Succeeded, "ran"), (row.Status, row.Output?.Trim() is { Length: > 0 } output ? output : null));
        }
        finally { Directory.Delete(store.Directory, true); }
    }

    [Fact]
    public async Task Enrolls_reports_inventory_and_runs_scripts()
    {
        await using var agent = await Agent();
        var device = await Get($"/api/devices/{agent.Id}");
        Assert.Equal("Linux", device.GetProperty("platform").GetString());
        Assert.StartsWith("Ubuntu ", device.GetProperty("osName").GetString());
        Assert.Contains(device.GetProperty("software").EnumerateArray(), s => s.GetProperty("name").GetString() == "bash");
        Assert.Contains(device.GetProperty("inventory").GetProperty("disks").EnumerateArray(), d => d.GetProperty("name").GetString() == "/");
        Assert.True(device.GetProperty("inventory").GetProperty("memoryBytes").GetInt64() > 100_000_000);

        // Only root may read the key, and the enrollment key is gone.
        Assert.Null(agent.Store.LoadConfig()!.EnrollmentKey);
        var key = Assert.Single(Directory.EnumerateFiles(agent.Store.Directory, "device-*.pem"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(key));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(agent.Store.Directory));

        var ok = await Finished(await Script(agent.Id, "echo \"größe [[ $0 == *.sh ]]\"\r\n[[ 1 == 1 ]] && echo bash\r\necho problem >&2\r\n"));
        Assert.Equal((JobDeviceStatus.Succeeded, 0), (ok.Status, ok.ExitCode));
        Assert.Contains("größe", ok.Output);
        Assert.Matches("(?m)^bash$", ok.Output);
        Assert.Contains("problem", ok.Output);
        Assert.Equal((JobDeviceStatus.Failed, 7), await Finished(await Script(agent.Id, "exit 7")) is var bad ? (bad.Status, bad.ExitCode) : default);
        var python = await Finished(await Script(agent.Id, "#!/usr/bin/env python3\nprint(6 * 7)"));
        Assert.Equal("42", python.Output?.Trim());
        var slow = await Finished(await Script(agent.Id, "sleep 60", 5));
        Assert.Contains("time limit", slow.Error);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(agent.Store.Directory, "jobs"), "*.sh"));
    }

    [Fact]
    public async Task Stopping_a_script_also_ends_what_it_moved_to_the_background()
    {
        await using var agent = await Agent();
        var file = Path.Combine(Path.GetTempPath(), $"pid-{Guid.NewGuid():N}");
        // The outer shell ends at once, so the process is no longer a child of the script.
        var job = await Script(agent.Id, $"( sleep 300 & echo $! > {file} )\nsleep 300");
        await Until(() => Task.FromResult(File.Exists(file) && File.ReadAllText(file).Trim().Length > 0));
        var process = File.ReadAllText(file).Trim();
        Assert.True(Directory.Exists($"/proc/{process}"));
        Assert.True((await Server.Admin.PostAsync($"/api/jobs/{job}/cancel?running=true", null)).IsSuccessStatusCode);
        Assert.Contains("Stopped by an administrator", (await Finished(job)).Error);
        await Until(() => Task.FromResult(!File.Exists($"/proc/{process}/status") || File.ReadAllText($"/proc/{process}/status").Contains("State:\tZ")), 5);
        File.Delete(file);
    }

    [Fact]
    public async Task Every_built_in_question_works()
    {
        await using var agent = await Agent();
        var scripts = await Get("/api/scripts?kind=Question");
        var linux = scripts.EnumerateArray().Where(s => s.GetProperty("platform").GetString() == "Linux").Select(s => s.GetProperty("id").GetString()!).ToList();
        Assert.True(linux.Count > 10);
        foreach (var id in linux)
        {
            var row = await Finished(await Start(new { kind = "Question", builtIn = id, target = new { deviceIds = new[] { agent.Id } }, expectedDevices = 1 }));
            Assert.True(row.Status == JobDeviceStatus.Succeeded && !string.IsNullOrWhiteSpace(row.Output), $"{id}: {row.ExitCode} {row.Error} {row.Output}");
        }
    }

    [Fact]
    public async Task Installs_checks_and_removes_software()
    {
        await using var agent = await Agent();
        var folder = Path.Combine(Path.GetTempPath(), $"app-{Guid.NewGuid():N}");
        try
        {
            // An archive with a program that is started by name, which only works when its permissions survive.
            using var packed = new MemoryStream();
            await using (var zip = new GZipStream(packed, CompressionMode.Compress, leaveOpen: true))
            await using (var tar = new TarWriter(zip))
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "app/setup")
                {
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserExecute,
                    DataStream = new MemoryStream("#!/bin/bash\nmkdir \"$1\" && echo 2 > \"$1/version\" && echo done\n"u8.ToArray()),
                });
            var archive = await Library("tool.tar.gz", packed.ToArray(), $"./app/setup {folder}", new { kind = "Script", value = $"[[ $(cat {folder}/version) == 2 ]]\r\n" }, $"rm -r {folder}");
            Assert.Equal((JobDeviceStatus.Succeeded, "Installed"), await Outcome(archive, false));
            Assert.Equal((JobDeviceStatus.Succeeded, "Already installed"), await Outcome(archive, false));
            Assert.Equal((JobDeviceStatus.Succeeded, "Uninstalled"), await Outcome(archive, true));
            Assert.False(Directory.Exists(folder));

            // A single file can be started directly too, and its exit code counts. 3010 means nothing here.
            var program = await Library("setup.sh", "#!/bin/sh\necho broken; exit 3010\n"u8.ToArray(), "./setup.sh", new { kind = "File", value = folder }, null);
            Assert.Equal(JobDeviceStatus.Failed, (await Outcome(program, false)).Status);
            var package = await Library(null, null, "true", new { kind = "Program", value = "bash", minimumVersion = "4" }, null);
            Assert.Equal((JobDeviceStatus.Succeeded, "Already installed"), await Outcome(package, false));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }

        async Task<Guid> Library(string? name, byte[]? content, string command, object detection, string? uninstall)
        {
            string? hash = null;
            if (content is not null)
            {
                var upload = await Server.Admin.PostAsync("/api/software/files", new ByteArrayContent(content));
                Assert.True(upload.IsSuccessStatusCode, await upload.Content.ReadAsStringAsync());
                hash = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sha256").GetString();
            }
            var saved = await Server.Admin.PostAsJsonAsync("/api/software", new { platform = "Linux", name = $"App {Guid.NewGuid():N}", version = "1", fileName = name, sha256 = hash, installCommand = command, uninstallCommand = uninstall, detection, timeoutMinutes = 5 });
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
            return (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }
        async Task<(JobDeviceStatus Status, string? Note)> Outcome(Guid package, bool uninstall)
        {
            var started = await Server.Admin.PostAsJsonAsync("/api/deployments", new { packageId = package, uninstall, target = new { deviceIds = new[] { agent.Id } }, expectedDevices = 1, expiresMinutes = 60, retries = 0 });
            Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
            var row = await Finished((await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
            return (row.Status, row.Note);
        }
    }

    [Fact]
    public async Task Work_for_one_system_never_reaches_the_other()
    {
        var windows = await Device("MIX-WIN");
        var linux = await Device("MIX-LNX");
        Task<CheckInResponse> CheckIn() => linux.Client.PostAsync<CheckInRequest, CheckInResponse>("/agent/checkin", new CheckInRequest("MIX-LNX", "0.9.0", null, null, null, Platform: "Linux"), default);
        await CheckIn();
        var rules = new { rules = new[] { new { field = "Name", @operator = "Contains", value = "MIX-" } } };

        // The same choice of devices means the matching ones, whatever kind of work it is.
        async Task<int> Preview(object request) => (await (await Server.Admin.PostAsJsonAsync("/api/targets/preview", request)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("count").GetInt32();
        Assert.Equal(2, await Preview(new { target = rules }));
        Assert.Equal(1, await Preview(new { target = rules, platform = "Linux" }));
        Assert.Equal(1, await Preview(new { target = rules, software = true }));
        Assert.Equal(1, await Preview(new { target = new { rules = new[] { rules.rules[0], new { field = "Platform", @operator = "Is", value = "linux" } } } }));
        var one = await Start(new { kind = "Action", name = "PowerShell", script = "'x'", target = rules, expectedDevices = 1 });
        Assert.Equal([windows.Id], await Db(db => db.JobDevices.Where(t => t.JobId == one).Select(t => t.DeviceId).ToListAsync()));
        Assert.Equal(HttpStatusCode.Conflict, (await Server.Admin.PostAsJsonAsync("/api/jobs", new { kind = "Action", name = "PowerShell", script = "'x'", target = Target(linux), expectedDevices = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Server.Admin.PostAsJsonAsync("/api/jobs", new { kind = "Question", builtIn = "linux-uptime", target = Target(windows), expectedDevices = 1 })).StatusCode);

        // Even work that was already planned stays away when the device turns out to run something else.
        await Db(db => db.Jobs.Where(j => j.Id == one).ExecuteUpdateAsync(s => s.SetProperty(j => j.Platform, DevicePlatform.Linux)));
        Assert.Empty(await Work(windows));

        // An update ring covers both.
        var ring = await Server.Admin.PostAsJsonAsync("/api/patching/rings", new { name = "Mixed", enabled = true, target = rules, days = new[] { 0 }, startMinute = 0, durationMinutes = 60, timeZone = "UTC", restart = "Never", noticeMinutes = 15 });
        Assert.True(ring.IsSuccessStatusCode, await ring.Content.ReadAsStringAsync());
        Assert.NotNull(await Db(db => db.Devices.Where(d => d.Id == windows.Id).Select(d => d.RingId).SingleAsync()));
        Assert.NotNull(await Db(db => db.Devices.Where(d => d.Id == linux.Id).Select(d => d.RingId).SingleAsync()));
        await Db(db => db.Rings.ExecuteDeleteAsync());
    }

    [Fact]
    public async Task The_package_holds_what_the_chosen_systems_need()
    {
        var options = Server.Services.GetRequiredService<ServerOptions>();
        options.AgentsFolder = Path.Combine(options.DataDirectory, "linux-agents");
        Directory.CreateDirectory(options.AgentsFolder);
        foreach (var name in new[] { "beacon-agent-x64.msi", "outrider-agent-linux-x64", "outrider-agent-linux-arm64" }) await File.WriteAllTextAsync(Path.Combine(options.AgentsFolder, name), name);
        Task<HttpResponseMessage> Create(params string[] architectures) => Server.Admin.PostAsJsonAsync("/api/packages", new { name = "Mixed", maxUses = 5, validDays = 1, requireApproval = false, architectures });

        using var linux = await Create("linux-x64", "linux-arm64");
        Assert.Equal("application/gzip", linux.Content.Headers.ContentType?.MediaType);
        var files = new Dictionary<string, (string Text, UnixFileMode Mode)>();
        await using (var tar = new TarReader(new GZipStream(await linux.Content.ReadAsStreamAsync(), CompressionMode.Decompress)))
            while (await tar.GetNextEntryAsync(copyData: true) is { } entry) files[entry.Name] = (await new StreamReader(entry.DataStream!).ReadToEndAsync(), entry.Mode);
        Assert.Equal(["outrider-agent/README-linux.txt", "outrider-agent/agent-config.json", "outrider-agent/install.sh", "outrider-agent/outrider-agent-linux-arm64", "outrider-agent/outrider-agent-linux-x64"], files.Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain('\r', files["outrider-agent/install.sh"].Text);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, files["outrider-agent/agent-config.json"].Mode); // It holds the enrollment key.

        using var both = new ZipArchive(await (await Create("x64", "linux-x64")).Content.ReadAsStreamAsync());
        Assert.Equal(["README-linux.txt", "README.txt", "agent-config.json", "beacon-agent-x64.msi", "install.cmd", "install.sh", "outrider-agent-linux-x64"], both.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        using var windows = new ZipArchive(await (await Create("x64")).Content.ReadAsStreamAsync());
        Assert.DoesNotContain(windows.Entries, e => e.Name.Contains("linux") || e.Name.EndsWith(".sh"));
    }

    [Fact]
    public void Reads_what_different_distributions_write()
    {
        Assert.InRange(Platform.Uptime(), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(Environment.TickCount64 + 5000));
        Assert.Equal("Debian 13", InventoryCollector.OsName(["PRETTY_NAME=\"Debian GNU/Linux 13 (trixie)\"", "NAME=\"Debian GNU/Linux\"", "VERSION_ID=\"13\""]));
        Assert.Equal("Rocky Linux 9.6", InventoryCollector.OsName(["NAME=\"Rocky Linux\"", "VERSION=\"9.6 (Blue Onyx)\"", "VERSION_ID=\"9.6\""]));
        Assert.Equal("Arch Linux", InventoryCollector.OsName(["NAME=\"Arch Linux\"", "ID=arch"]));
        Assert.Equal("Linux", InventoryCollector.OsName([]));

        Assert.Equal([("/", "ext4"), ("/my data", "xfs")], InventoryCollector.Mounts(["proc /proc proc rw 0 0", "/dev/sda2 / ext4 rw 0 0", "/dev/sda2 /var/lib/bind ext4 rw 0 0", "/dev/loop3 /snap/core/1 squashfs ro 0 0",
            "/dev/sda1 /boot/efi vfat rw 0 0", "/dev/sdb1 /my\\040data xfs rw 0 0", "tmpfs /run tmpfs rw 0 0", "/dev/sdc /media/image ext4 ro,relatime 0 0", ""]));
        Assert.Equal([("/", "overlay")], InventoryCollector.Mounts(["overlay / overlay rw 0 0"]));

        Assert.Equal(["root", "sam"], InventoryCollector.Users("  3 1000 sam   seat0 2 user\n 5 1000 sam - 9 manager\nc1 120 gdm seat0\n 7 0 root pts/0\n"));
        Assert.Equal([new SoftwareInfo("bash", "5.2-1", "Ubuntu Developers", null), new SoftwareInfo("zsh", "5.9", null, null)], InventoryCollector.Packages(["zsh\t5.9\t(none)", "bash\t5.2-1\tUbuntu Developers <x@example.com>", "bash\t5.2-1\tUbuntu Developers <x@example.com>", ""]));

        Assert.Equal(["/bin/bash"], ScriptRunner.Interpreter("echo hello", "/bin/bash"));
        Assert.Equal(["/usr/bin/env", "python3 -u"], ScriptRunner.Interpreter("#! /usr/bin/env python3 -u", "/bin/bash"));
    }
}
