using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Beacon.Agent;
using Beacon.Contracts;
using Beacon.Server.Data;
using Beacon.Server.Patching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SystemUpdate = Beacon.Agent.SystemUpdate;

namespace Beacon.Tests;

/// <summary>Software and updates on Linux: reading what the package tools print, and how the server hands out the work.</summary>
public sealed class LinuxPackageTests(ServerFixture server) : JobTestBase(server), IClassFixture<ServerFixture>
{
    private static Task<CheckInResponse> CheckIn(TestDevice device, string name, string agent = "0.10.0") =>
        device.Client.PostAsync<CheckInRequest, CheckInResponse>("/agent/checkin", new CheckInRequest(name, agent, null, null, null, Platform: "Linux"), default);

    private async Task<TestDevice> Linux(string name, string agent = "0.10.0")
    {
        var device = await Device(name);
        await CheckIn(device, name, agent);
        return device;
    }

    private static UpdateInfo Update(string category = "Security", string? kb = null)
    {
        var version = $"{Guid.NewGuid():N}";
        return new(LinuxUpdates.Id("Ubuntu 24.04", "openssl", version), LinuxUpdates.Title("Ubuntu 24.04", "openssl", version), kb, category, null, 1000, null, false, false);
    }
    private static UpdateInfo WindowsUpdate(string category = "Security", string? kb = null) => new(Guid.NewGuid(), $"Update {Guid.NewGuid():N}", kb, category, null, 1000, null, false, false);
    private static Task Report(TestDevice device, string? error = null, string? warning = null, params UpdateInfo[] missing) => device.Client.PostAsync("/agent/patches", new PatchReport([.. missing], false, null, null, error, warning), default);
    private Task Sweep(DateTimeOffset now) => Db(async db => { await Server.Services.GetRequiredService<PatchService>().SweepAsync(db, now, default); return 0; });
    private static DateTimeOffset NextWindow => new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(1).AddMinutes(125);

    private async Task<Guid> Ring(string name, string match, bool auto = false, bool linux = false)
    {
        var response = await Server.Admin.PostAsJsonAsync("/api/patching/rings", new
        {
            name, enabled = true, target = new { rules = new[] { new { field = "Name", @operator = "Contains", value = match } } }, days = new[] { 0, 1, 2, 3, 4, 5, 6 }, startMinute = 120, durationMinutes = 60, timeZone = "UTC",
            restart = "Never", noticeMinutes = 15, turnOffAutomatic = true, autoApprove = auto, autoApproveLinux = linux,
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [Fact]
    public void Reads_apt()
    {
        var found = Apt.Parse("""
            NOTE: This is only a simulation!
            Inst libssl3t64 [3.0.13-0ubuntu3.4] (3.0.13-0ubuntu3.5 Ubuntu:24.04/noble-updates, Ubuntu:24.04/noble-security [amd64]) [openssl:amd64 ]
            Inst openssl [3.0.13-0ubuntu3.4] (3.0.13-0ubuntu3.5 Ubuntu:24.04/noble-updates, Ubuntu:24.04/noble-security [amd64])
            Inst linux-image-6.8.0-60-generic (6.8.0-60.63 Ubuntu:24.04/noble-updates [amd64])
            Inst libc6:i386 [2.39-0ubuntu8.3] (2.39-0ubuntu8.4 Ubuntu:24.04/noble-updates [i386])
            Conf openssl (3.0.13-0ubuntu3.5 Ubuntu:24.04/noble-updates [amd64])
            """);
        Assert.Equal([("libssl3t64", "libssl3t64", true), ("openssl", "openssl", true), ("libc6:i386", "libc6", false)], found.Select(f => (f.Package, f.Name, f.Security)));
        Assert.Equal(("3.0.13-0ubuntu3.4", "3.0.13-0ubuntu3.5"), (found[0].Installed, found[0].Version));

        // An ordinary update that contains a security fix this machine never got is a security update.
        const string madison = """
             systemd | 255.4-1ubuntu8.19 | http://ports.ubuntu.com/ubuntu-ports noble-updates/main arm64 Packages
             systemd | 255.4-1ubuntu8.18 | http://ports.ubuntu.com/ubuntu-ports noble-security/main arm64 Packages
            """;
        Assert.Empty(Apt.Security(madison, new() { ["systemd"] = "255.4-1ubuntu8.18" }));
        Assert.Equal(["systemd"], Apt.Security(madison, new() { ["systemd"] = "255.4-1ubuntu8.9" }));

        Assert.Null(Apt.Judge(0, "Hit:1 http://a noble InRelease\n", ""));
        Assert.Contains("Some package sources", Apt.Judge(0, "Hit:1 http://a noble InRelease\nErr:2 http://b x InRelease\n", "W: Failed to fetch http://b"));
        Assert.Contains("Failed to fetch http://b", Assert.Throws<InvalidOperationException>(() => Apt.Judge(0, "Err:1 http://b x InRelease\n", "W: Failed to fetch http://b")).Message);
        Assert.Contains("no package sources", Assert.Throws<InvalidOperationException>(() => Apt.Judge(0, "Reading package lists...", "")).Message);

        Assert.Equal("dpkg: error processing archive /x.deb (--unpack): no space left", PackageManager.Last("Unpacking\ndpkg: error processing archive /x.deb (--unpack):\n no space left\nE: Sub-process returned an error code (1)\n"));
        Assert.Equal(["linux-image-6.8.0-50-generic", "linux-modules-6.8.0-50-generic"], Apt.OldKernels("""
            Remv linux-image-6.8.0-50-generic [6.8.0-50.51]
            Remv linux-modules-6.8.0-50-generic [6.8.0-50.51]
            Remv linux-image-6.8.0-59-generic [6.8.0-59.61]
            Remv libfoo1 [1.0]
            """, "6.8.0-59-generic"));
    }

    [Theory]
    [InlineData("1.0-1", "1.0-2", -1)]
    [InlineData("1.10", "1.9", 1)]
    [InlineData("1:1.0", "2.0", 1)]
    [InlineData("1.0~rc1", "1.0", -1)]
    [InlineData("1.0", "1.0-0", 0)]
    [InlineData("1.0+dfsg-1", "1.0-1", 1)]
    [InlineData("2.39-0ubuntu8.10", "2.39-0ubuntu8.9", 1)]
    [InlineData("1.0a", "1.0+", -1)]
    [InlineData("007", "7", 0)]
    [InlineData("1.2.3-1+deb13u1", "1.2.3-1", 1)]
    [InlineData("1.2.3-1~deb12u1", "1.2.3-1", -1)]
    public void Compares_versions_as_Debian_does(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(Apt.Compare(a, b)));
        Assert.Equal(-expected, Math.Sign(Apt.Compare(b, a)));
        // The tests run on Ubuntu, so its own tool confirms the table.
        var says = expected switch { < 0 => "lt", 0 => "eq", _ => "gt" };
        Assert.Equal(0, Platform.Run("dpkg", "--compare-versions", a, says, b).ExitCode);
    }

    [Fact]
    public void Reads_dnf()
    {
        const string packages = """

            openssl|1|3.0.7-28.el9_4|x86_64|openssl-3.0.7-28.el9_4.src.rpm|1200000

            openssl-libs|1|3.0.7-28.el9_4|x86_64|openssl-3.0.7-28.el9_4.src.rpm|1900000
            python3-dnf-plugins-core|0|4.3.0-13.el9|noarch|dnf-plugins-core-4.3.0-13.el9.src.rpm|260000
            """;
        const string dnf4 = """
            RLSA-2024:1111 Low/Sec.       openssl-1:3.0.7-27.el9.x86_64
            RLSA-2024:2222 Important/Sec. openssl-1:3.0.7-28.el9_4.x86_64
            """;
        const string dnf5 = """
            Name                   Type     Severity  Package                         Issued
            RLSA-2024:2222         security Important openssl-1:3.0.7-28.el9_4.x86_64 2024-10-01 12:00:00
            """;
        foreach (var notices in new[] { dnf4, dnf5 })
        {
            var found = Dnf.Parse(packages, notices);
            Assert.Equal(["openssl-1:3.0.7-28.el9_4.x86_64", "openssl-libs-1:3.0.7-28.el9_4.x86_64", "python3-dnf-plugins-core-0:4.3.0-13.el9.noarch"], found.Select(f => f.Exact));
            var updates = SystemUpdate.Group(found, "Rocky Linux 9");
            Assert.Equal([("dnf-plugins-core 4.3.0-13.el9 (Rocky Linux 9)", "Other", null, null), ("openssl 3.0.7-28.el9_4 (Rocky Linux 9)", "Security", "RLSA-2024:2222", "Important")],
                updates.Select(u => (u.Info.Title, u.Info.Category, u.Info.Kb, u.Info.Severity)));
            Assert.Equal(3_100_000, updates[1].Info.SizeBytes);
        }
        Assert.Equal(["Rocky Linux 9", "Fedora Linux 43", "CentOS Stream 9"], new[] { "Rocky Linux 9.6", "Fedora Linux 43", "CentOS Stream 9" }.Select(Dnf.Shorten));
    }

    [Fact]
    public void An_update_has_the_same_ID_on_every_device()
    {
        static PackageUpdate Package(string name, string version = "3.0.2-1", string source = "openssl") => new(name, $"{name}={version}", version, source, false, null, null, 1);
        Guid One(string system, params PackageUpdate[] packages) => Assert.Single(SystemUpdate.Group(packages, system)).Info.Id;
        var both = One("Debian 13", Package("openssl"), Package("libssl3"));
        Assert.Equal(both, One("Debian 13", Package("libssl3")));
        Assert.Equal(both, One("Debian 13", Package("libssl3", "3.0.2-1+b2"))); // Compiled again for one architecture.
        Assert.Equal(new Guid("ba79f4ae-a618-8693-8ad1-df3fa154355a"), both); // Changing how IDs are made would detach all existing approvals.
        Assert.Equal(4, new[] { both, One("Debian 12", Package("openssl")), One("Debian 13", Package("openssl", "3.0.3-1")), One("Debian 13", Package("openssl", source: "other")) }.Distinct().Count());
    }

    [Fact]
    public async Task A_ring_with_both_systems_starts_one_run_for_each()
    {
        var windows = await Device("BOTH-WIN");
        await windows.Client.PostAsync<CheckInRequest, CheckInResponse>("/agent/checkin", new CheckInRequest("BOTH-WIN", "0.8.0", null, null, null), default);
        var linux = await Linux("BOTH-LNX");
        var old = await Linux("BOTH-OLD", "0.9.0");
        UpdateInfo kb = WindowsUpdate(kb: "KB1"), package = Update(), other = Update("Other");
        await Report(windows, missing: kb);
        await Report(linux, missing: [package, other]);
        await Report(old, missing: [package]);
        var ring = await Ring("Both", "BOTH-", auto: true);
        Assert.True((await CheckIn(linux, "BOTH-LNX")).ManageUpdates);
        await Sweep(NextWindow);

        var first = PatchOrder.Parse(Assert.Single(await Work(windows)).Patches!);
        var order = Assert.Single(await Work(linux));
        Assert.Null(order.Problem(linux.Id, linux.Config.ServerCaPem, DateTimeOffset.UtcNow));
        Assert.Equal([kb.Id], first.Updates);
        Assert.Equal([package.Id], PatchOrder.Parse(order.Patches!).Updates); // Neither the Windows update nor the one that nobody approved.
        Assert.Empty(await Work(old)); // It waits until its agent can do this.
        Assert.Equal(["Updates for Both, Linux", "Updates for Both, Windows"], await Db(db => db.Jobs.Where(j => j.RingId == ring).Select(j => j.Name).OrderBy(n => n).ToListAsync()));

        await linux.Client.PostAsync($"/agent/jobs/{order.JobId}/result?attempt=1", new JobResult(null, "", false, null, 5, true, Patches: [new PatchOutcome(package.Id, true, null, false)]), default);
        await Report(linux, missing: other);
        Assert.Equal(PatchState.Installed, await Db(db => db.DevicePatches.Where(p => p.DeviceId == linux.Id && p.UpdateId == package.Id).Select(p => p.State).SingleAsync()));

        var shown = (await Get("/api/patching/updates?show=all&platform=Linux")).GetProperty("items").EnumerateArray().Select(u => u.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(package.Id, shown);
        Assert.DoesNotContain(kb.Id, shown);
        var row = (await Get("/api/patching/rings")).EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == ring);
        Assert.Equal((3, 2, 1), (row.GetProperty("devices").GetInt32(), row.GetProperty("linux").GetInt32(), row.GetProperty("outdated").GetInt32()));
    }

    [Fact]
    public async Task A_ring_can_approve_every_Linux_update()
    {
        TestDevice linux = await Linux("AUTO-LNX"), windows = await Device("AUTO-WIN");
        UpdateInfo other = Update("Other"), kb = WindowsUpdate("Other", "KB2");
        await Report(linux, missing: other);
        await Report(windows, missing: kb);
        var ring = await Ring("All of Linux", "AUTO-", linux: true);
        await Sweep(DateTimeOffset.UtcNow);
        var approved = await Db(db => db.Approvals.Where(a => a.RingId == ring).Select(a => a.UpdateId).ToListAsync());
        Assert.Contains(other.Id, approved);
        Assert.DoesNotContain(kb.Id, approved);
    }

    [Fact]
    public async Task A_warning_keeps_the_new_list_and_a_late_notice_makes_it_a_security_update()
    {
        var device = await Linux("WARN-1");
        var update = Update("Other");
        await Report(device, warning: "Some package sources could not be read.", missing: update);
        var detail = await Get($"/api/devices/{device.Id}/updates");
        Assert.Equal(1, detail.GetProperty("updates").GetArrayLength());
        Assert.StartsWith("Some package sources", detail.GetProperty("patchError").GetString());
        Assert.NotEqual(JsonValueKind.Null, detail.GetProperty("patchScanAt").ValueKind);

        await Report(await Linux("WARN-2"), missing: update with { Category = "Security", Kb = "RHSA-1", Severity = "Critical" });
        Assert.Equal(("Security", "RHSA-1", "Critical"), await Db(db => db.Updates.Where(u => u.Id == update.Id).Select(u => new { u.Category, u.Kb, u.Severity }).SingleAsync()) is var u ? (u.Category, u.Kb, u.Severity) : default);
    }

    [Fact]
    public async Task Software_is_for_one_system()
    {
        TestDevice linux = await Linux("SOFT-LNX"), windows = await Device("SOFT-WIN");
        object Package(string platform, object? detection = null, string command = "apt-get install -y nginx") => new { platform, name = "nginx", version = "1", installCommand = command, timeoutMinutes = 5, detection };
        async Task<HttpResponseMessage> Save(object package) => await Server.Admin.PostAsJsonAsync("/api/software", package);
        var saved = await Save(Package("Linux", new { kind = "Script", value = "a\r\nb" }));
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var id = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Save(Package("Windows"))).StatusCode); // The same name for the other system is something else.
        Assert.Equal(HttpStatusCode.Conflict, (await Save(Package("Linux"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Server.Admin.PutAsJsonAsync($"/api/software/{id}", Package("Windows"))).StatusCode);
        Assert.Contains("full path", await (await Save(Package("Linux", new { kind = "File", value = "opt/x" }))).Content.ReadAsStringAsync());
        Assert.Contains("no version", await (await Save(Package("Linux", new { kind = "File", value = "/opt/x", minimumVersion = "2" }))).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await Server.Admin.PutAsJsonAsync($"/api/software/{id}/offer", new { offered = true, target = new { all = true }, approval = false })).StatusCode);

        async Task<HttpResponseMessage> Deploy(int expected) => await Server.Admin.PostAsJsonAsync("/api/deployments", new { packageId = id, target = Target(linux, windows), expectedDevices = expected, expiresMinutes = 60, retries = 0 });
        Assert.Equal(HttpStatusCode.Conflict, (await Deploy(2)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Deploy(1)).StatusCode);
        Assert.Empty(await Work(windows));
        Assert.Equal("a\nb", SoftwareOrder.Parse(Assert.Single(await Work(linux)).Software!).Detection!.Value);

        // Scripts for different systems may have the same name too.
        foreach (var platform in new[] { "Windows", "Linux" })
            Assert.True((await Server.Admin.PostAsJsonAsync("/api/scripts", new { kind = "Action", platform, name = "Same name", body = "exit 0", timeoutSeconds = 60 })).IsSuccessStatusCode, platform);
    }

    [Theory]
    [InlineData("1:9.6p1-3ubuntu13.5", "9.6", true)]
    [InlineData("1:9.6p1-3ubuntu13.5", "9.7", false)]
    [InlineData("3.0.7-28.el9", "3.0.7", true)]
    public void A_lowest_version_ignores_the_epoch(string installed, string minimum, bool enough) => Assert.Equal(enough, Detection.VersionIsEnough(installed, minimum));
}
