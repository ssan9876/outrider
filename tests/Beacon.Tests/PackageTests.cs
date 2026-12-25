using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Beacon.Agent;
using Beacon.Contracts;

namespace Beacon.Tests;

public sealed class PackageTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    private async Task<JsonElement> Get(string path) => await server.Admin.GetFromJsonAsync<JsonElement>(path);

    private static object Package(params string[] architectures) =>
        new { name = "Lab PCs", maxUses = 5, validDays = 7, requireApproval = true, tags = new[] { "lab" }, architectures };

    private static async Task<TestDevice> Enroll(AgentConfig config, string hostname, string hardwareId)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = new ServerClient(config.ServerUrl, config.ServerCaPem, null);
        var response = await client.PostAsync<EnrollRequest, EnrollResponse>("/agent/enroll",
            new EnrollRequest(config.EnrollmentKey!, TestDevice.Csr(key), hostname, hardwareId, "Windows 11 Pro", "0.2.0"), default);
        return new TestDevice(config, response.DeviceId, TestDevice.Bind(response.CertificatePem, key));
    }

    [Fact]
    public async Task Package_holds_the_installer_and_a_working_key()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "agents");
        Directory.CreateDirectory(folder);
        var msi = RandomNumberGenerator.GetBytes(300_000);
        await File.WriteAllBytesAsync(Path.Combine(folder, "beacon-agent-x64.msi"), msi);

        Assert.Equal(HttpStatusCode.BadRequest, (await server.Admin.PostAsJsonAsync("/api/packages", Package())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await server.Admin.PostAsJsonAsync("/api/packages", Package("arm64"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Browser().PostAsJsonAsync("/api/packages", Package("x64"))).StatusCode);
        Assert.Equal(0, (await Get("/api/enrollment-keys")).EnumerateArray().Count(k => k.GetProperty("name").GetString() == "Lab PCs"));

        var response = await server.Admin.PostAsJsonAsync("/api/packages", Package("x64"));
        response.EnsureSuccessStatusCode();
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
        Assert.Equal(["README.txt", "agent-config.json", "beacon-agent-x64.msi", "install.cmd"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        using (var stored = new MemoryStream())
        {
            await using var entry = zip.GetEntry("beacon-agent-x64.msi")!.Open();
            await entry.CopyToAsync(stored);
            Assert.Equal(msi, stored.ToArray());
        }
        using var script = new StreamReader(zip.GetEntry("install.cmd")!.Open());
        var text = await script.ReadToEndAsync();
        Assert.StartsWith("@echo off\r\n", text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));

        await using var json = zip.GetEntry("agent-config.json")!.Open();
        var config = (await JsonSerializer.DeserializeAsync<AgentConfig>(json, JsonSerializerOptions.Web))!;
        Assert.Equal(AgentStates.Pending, (await (await Enroll(config, "PKG-1", "hw-package")).CheckIn("PKG-1")).State);
    }

    [Fact]
    public async Task Several_devices_are_approved_together()
    {
        var config = await server.CreateKey(3, requireApproval: true);
        var devices = new[] { await Enroll(config, "BULK-1", "b1"), await Enroll(config, "BULK-2", "b2"), await Enroll(config, "BULK-3", "b3") };
        var response = await server.Admin.PostAsJsonAsync("/api/devices/approve", new { ids = devices.Take(2).Select(d => d.Id) });
        Assert.Equal(2, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("approved").GetInt32());
        Assert.Equal(AgentStates.Active, (await devices[0].CheckIn()).State);
        Assert.Equal(AgentStates.Active, (await devices[1].CheckIn()).State);
        Assert.Equal(AgentStates.Pending, (await devices[2].CheckIn()).State);
    }

    [Fact]
    public async Task Merging_a_reimaged_pc_keeps_the_older_record()
    {
        var config = await server.CreateKey(3, requireApproval: true);
        var before = await Enroll(config, "OLD-NAME", "same-pc");
        (await server.Admin.PutAsJsonAsync($"/api/devices/{before.Id}/tags", new { tags = new[] { "finance" } })).EnsureSuccessStatusCode();
        var after = await Enroll(config, "NEW-NAME", "same-pc");
        var other = await Enroll(config, "OTHER", "other-pc");

        Task<HttpResponseMessage> Merge(TestDevice from, TestDevice into) =>
            server.Admin.PostAsJsonAsync($"/api/devices/{from.Id}/merge", new { intoId = into.Id });
        Assert.Equal(HttpStatusCode.Conflict, (await Merge(other, before)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Merge(before, after)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Merge(after, before)).StatusCode);

        // The new installation now answers for the old record, and the old installation's certificate is dead.
        var checkIn = await after.CheckIn("NEW-NAME", "hash");
        Assert.Equal(AgentStates.Active, checkIn.State);
        Assert.True(checkIn.SendInventory);
        await Assert.ThrowsAsync<RejectedException>(() => before.CheckIn());
        var merged = await Get($"/api/devices/{before.Id}");
        Assert.Equal("NEW-NAME", merged.GetProperty("hostname").GetString());
        Assert.Equal(["finance", "lab"], merged.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).Order());
        Assert.Equal(HttpStatusCode.NotFound, (await server.Admin.GetAsync($"/api/devices/{after.Id}")).StatusCode);
    }

    [Theory]
    [InlineData("hw1", "sid1", true, false)] // The reference PC restarted.
    [InlineData("hw2", "sid1", true, true)] // Deployed to another PC.
    [InlineData("hw1", "sid2", true, true)] // Generalized.
    [InlineData("hw2", "sid2", false, false)] // Windows setup is still running.
    [InlineData(null, null, true, false)] // Nothing could be read, so nothing is assumed.
    public void Image_seal_opens_only_on_a_deployed_pc(string? hardware, string? sid, bool setupFinished, bool opens) =>
        Assert.Equal(opens, new ImageSeal("hw1", "sid1").ReleaseReason(hardware, sid, setupFinished) is not null);
}
