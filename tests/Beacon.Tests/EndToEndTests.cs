using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Beacon.Agent;
using Beacon.Contracts;
using Beacon.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Beacon.Tests;

public sealed class EndToEndTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    private static InventoryReport Report(string hash = "h1") => new()
    {
        Hash = hash,
        Inventory = new Inventory
        {
            OsName = "Windows 11 Pro", OsVersion = "25H2", Manufacturer = "Contoso", MemoryBytes = 17179869184,
            Disks = [new("C:", null, "NTFS", 1000, 50), new("D:", null, "NTFS", 1000, 900)],
            Software = [new("Bad\0Name", "1.0", null, null), new("Editor", "2.0", "Contoso", "20261201")],
            Patches = [new("KB5000001", "Security Update", "12/1/2026")],
        },
    };

    private Task<JsonElement> Get(string path) => server.Admin.GetFromJsonAsync<JsonElement>(path);

    [Fact]
    public async Task Setup_needs_the_token_and_runs_only_once()
    {
        Assert.Equal(HttpStatusCode.Forbidden, server.WrongTokenResult);
        Assert.False((await Get("/api/setup")).GetProperty("required").GetBoolean());
        var again = await server.Browser().PostAsJsonAsync("/api/setup", new { token = "", username = "intruder", password = ServerFixture.AdminPassword });
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
    }

    [Fact]
    public async Task Device_enrolls_and_its_inventory_appears()
    {
        var device = await ServerFixture.Enroll(await server.CreateKey(), "INV-PC");
        var first = await device.CheckIn("INV-PC");
        Assert.Equal(AgentStates.Active, first.State);
        Assert.True(first.SendInventory);
        await device.Client.PostAsync("/agent/inventory", Report(), default);
        Assert.False((await device.CheckIn("INV-PC", "h1")).SendInventory);
        Assert.True((await device.CheckIn("INV-PC", "h2")).SendInventory);
        await device.Client.PostAsync("/agent/inventory", Report("h2"), default);

        var detail = await Get($"/api/devices/{device.Id}");
        Assert.True(detail.GetProperty("online").GetBoolean());
        Assert.Equal("lab", detail.GetProperty("tags")[0].GetString());
        Assert.Equal(["BadName", "Editor"], detail.GetProperty("software").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Assert.Equal("KB5000001", detail.GetProperty("inventory").GetProperty("patches")[0].GetProperty("id").GetString());

        Assert.Equal(1, (await Get("/api/devices?search=inv-pc")).GetProperty("total").GetInt32());
        Assert.Equal(1, (await Get("/api/devices?search=inv-pc&status=lowdisk")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await Get("/api/devices?search=inv_pc")).GetProperty("total").GetInt32());
        await device.CheckIn("INV_PC%", "h2");
        Assert.Equal(1, (await Get("/api/devices?search=inv_pc%25")).GetProperty("total").GetInt32());
        Assert.True((await Get("/api/dashboard")).GetProperty("online").GetInt32() >= 1);
    }

    [Fact]
    public async Task Key_limit_holds_when_devices_enroll_together()
    {
        var config = await server.CreateKey(maxUses: 3);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            try { await ServerFixture.Enroll(config, $"RACE-{i}"); return true; }
            catch (RejectedException) { return false; }
        }));
        Assert.Equal(3, results.Count(ok => ok));
    }

    [Fact]
    public async Task Continuous_key_has_no_limit_and_can_be_revoked()
    {
        Task<HttpResponseMessage> Create(string name, bool requireApproval) => server.Admin.PostAsJsonAsync("/api/enrollment-keys",
            new { name, maxUses = 0, validDays = 0, continuous = true, requireApproval });
        // Without the choice, the limits still apply.
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Admin.PostAsJsonAsync("/api/enrollment-keys", new { name = "x", requireApproval = true })).StatusCode);

        var config = (await (await Create("Shared image", true)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<AgentConfig>())!;
        for (var i = 0; i < 12; i++) Assert.Equal(AgentStates.Pending, (await (await ServerFixture.Enroll(config, $"CONT-{i}")).CheckIn($"CONT-{i}")).State);
        var key = (await Get("/api/enrollment-keys")).EnumerateArray().Single(k => k.GetProperty("name").GetString() == "Shared image");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, 12), (key.GetProperty("maxUses").ValueKind, key.GetProperty("expiresAt").ValueKind, key.GetProperty("useCount").GetInt32()));

        (await server.Admin.PostAsync($"/api/enrollment-keys/{key.GetProperty("id").GetGuid()}/revoke", null)).EnsureSuccessStatusCode();
        await Assert.ThrowsAsync<RejectedException>(() => ServerFixture.Enroll(config, "CONT-LATE"));

        // For imaging tools: nobody has to approve anything.
        var automatic = (await (await Create("Imaging tool", false)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<AgentConfig>())!;
        Assert.Equal(AgentStates.Active, (await (await ServerFixture.Enroll(automatic, "IMAGED-1")).CheckIn("IMAGED-1")).State);
    }

    [Fact]
    public async Task Revoked_key_is_refused()
    {
        var config = await server.CreateKey();
        var key = (await Get("/api/enrollment-keys"))[0].GetProperty("id").GetGuid();
        (await server.Admin.PostAsync($"/api/enrollment-keys/{key}/revoke", null)).EnsureSuccessStatusCode();
        await Assert.ThrowsAsync<RejectedException>(() => ServerFixture.Enroll(config, "LATE"));
    }

    [Fact]
    public async Task Pending_device_waits_for_approval_and_revoked_device_is_cut_off()
    {
        var device = await ServerFixture.Enroll(await server.CreateKey(requireApproval: true), "WAIT-PC");
        var response = await device.CheckIn("WAIT-PC");
        Assert.Equal((AgentStates.Pending, false), (response.State, response.SendInventory));
        await Assert.ThrowsAsync<RejectedException>(() => device.Client.PostAsync("/agent/inventory", Report(), default));

        (await server.Admin.PostAsync($"/api/devices/{device.Id}/approve", null)).EnsureSuccessStatusCode();
        Assert.Equal(AgentStates.Active, (await device.CheckIn("WAIT-PC")).State);

        (await server.Admin.PostAsync($"/api/devices/{device.Id}/revoke", null)).EnsureSuccessStatusCode();
        await Assert.ThrowsAsync<RejectedException>(() => device.CheckIn("WAIT-PC"));
        Assert.Equal(HttpStatusCode.Conflict, (await server.Admin.PostAsync($"/api/devices/{device.Id}/approve", null)).StatusCode);
    }

    [Fact]
    public async Task Certificate_renewal_retires_the_old_one_only_after_the_new_one_is_used()
    {
        var old = await ServerFixture.Enroll(await server.CreateKey(), "RENEW-PC");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var renewed = await old.Client.PostAsync<RenewRequest, RenewResponse>("/agent/renew", new RenewRequest(TestDevice.Csr(key)), default);
        await old.CheckIn("RENEW-PC");
        var next = new TestDevice(old.Config, old.Id, TestDevice.Bind(renewed.CertificatePem, key));
        await next.CheckIn("RENEW-PC");
        await Assert.ThrowsAsync<RejectedException>(() => old.CheckIn("RENEW-PC"));
    }

    [Fact]
    public async Task Missing_and_forged_certificates_are_refused()
    {
        var config = await server.CreateKey();
        await Assert.ThrowsAsync<RejectedException>(() => new ServerClient(config.ServerUrl, config.ServerCaPem, null)
            .PostAsync("/agent/checkin", new CheckInRequest("X", "0", null, null, null), default));

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var forged = new CertificateRequest($"CN={Guid.NewGuid()}", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => new ServerClient(config.ServerUrl, config.ServerCaPem, forged)
            .PostAsync("/agent/checkin", new CheckInRequest("X", "0", null, null, null), default));
    }

    [Fact]
    public async Task Requests_without_a_certificate_are_refused_before_they_are_read()
    {
        using var stranger = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator })
            { BaseAddress = new Uri($"https://localhost:{server.AgentPort}") };
        Task<HttpResponseMessage> Post(string path, string body) => stranger.PostAsync(path, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        // Reading it would give 400.
        foreach (var path in new[] { "/agent/checkin", "/agent/inventory", "/agent/patches", "/agent/portal", "/AGENT/Checkin", "/agent/anything" })
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(path, "{broken")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/agent/enroll", "{broken")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post("/agent/enroll", $"{{\"hostname\":\"{new string('a', 100_000)}\"}}")).StatusCode);
    }

    [Fact]
    public async Task Signing_out_ends_copies_of_the_cookie_but_not_other_sessions()
    {
        using var raw = new HttpClient(new HttpClientHandler { UseCookies = false, ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator })
            { BaseAddress = new Uri($"https://localhost:{server.ConsolePort}") };
        raw.DefaultRequestHeaders.Add("X-Beacon", "1");
        async Task<string> SignIn() => (await raw.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = ServerFixture.AdminPassword })).Headers.GetValues("Set-Cookie").First().Split(';')[0];
        async Task<HttpStatusCode> Call(HttpMethod method, string path, string cookie)
        {
            using var request = new HttpRequestMessage(method, path) { Headers = { { "Cookie", cookie } } };
            return (await raw.SendAsync(request)).StatusCode;
        }
        var (one, two) = (await SignIn(), await SignIn());
        Assert.Equal(HttpStatusCode.OK, await Call(HttpMethod.Get, "/api/auth/me", one));
        Assert.Equal(HttpStatusCode.NoContent, await Call(HttpMethod.Post, "/api/auth/logout", one));
        Assert.Equal(HttpStatusCode.Unauthorized, await Call(HttpMethod.Get, "/api/auth/me", one));
        Assert.Equal(HttpStatusCode.OK, await Call(HttpMethod.Get, "/api/auth/me", two));
        // Being busy does not extend a session for ever.
        await using (var scope = server.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<BeaconDb>().Sessions.Where(s => s.ExpiresAt > DateTimeOffset.UtcNow).OrderByDescending(s => s.ExpiresAt).Take(1).ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.Unauthorized, await Call(HttpMethod.Get, "/api/auth/me", two));
    }

    [Fact]
    public async Task Health_is_open_and_says_nothing_about_the_server()
    {
        using var client = server.Browser(sendHeader: false);
        Assert.Equal("{\"status\":\"ok\"}", await client.GetStringAsync("/api/health"));
    }

    [Fact]
    public async Task Agent_refuses_a_server_from_another_authority()
    {
        var config = await server.CreateKey();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = new CertificateRequest("CN=Beacon Private CA", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        await Assert.ThrowsAsync<HttpRequestException>(() => ServerFixture.Enroll(config with { ServerCaPem = other.ExportCertificatePem() }, "MITM"));
    }

    [Fact]
    public async Task Console_and_agent_ports_do_not_serve_each_other()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await server.Admin.PostAsJsonAsync("/agent/enroll", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Admin.GetAsync($"https://localhost:{server.AgentPort}/api/devices")).StatusCode);
    }

    [Fact]
    public async Task Roles_sessions_and_request_forgery_protection_are_enforced()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Browser().GetAsync("/api/devices")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Browser(sendHeader: false)
            .PostAsJsonAsync("/api/auth/login", new { username = "admin", password = ServerFixture.AdminPassword })).StatusCode);

        const string password = "a viewer password";
        (await server.Admin.PostAsJsonAsync("/api/users", new { username = "Vera", password, role = "Viewer" })).EnsureSuccessStatusCode();
        var viewer = server.Browser();
        (await viewer.PostAsJsonAsync("/api/auth/login", new { username = "vera", password })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/devices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/api/devices/{Guid.NewGuid()}/approve", null)).StatusCode);

        var id = (await Get("/api/users")).EnumerateArray().Single(u => u.GetProperty("username").GetString() == "Vera").GetProperty("id").GetGuid();
        (await server.Admin.PutAsJsonAsync($"/api/users/{id}", new { role = "Viewer", disabled = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await viewer.GetAsync("/api/devices")).StatusCode);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_account()
    {
        const string password = "another long password";
        (await server.Admin.PostAsJsonAsync("/api/users", new { username = "locky", password, role = "Viewer" })).EnsureSuccessStatusCode();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await server.Browser().PostAsJsonAsync("/api/auth/login", new { username = "locky", password = "nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Browser().PostAsJsonAsync("/api/auth/login", new { username = "locky", password })).StatusCode);
        Assert.Contains((await Get("/api/audit")).EnumerateArray(), a => a.GetProperty("action").GetString() == "user.locked");
    }
}
