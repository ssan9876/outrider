using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Beacon.Server.ActiveDirectory;
using Beacon.Server.Data;
using Beacon.Server.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Beacon.Tests;

/// <summary>Runs against a real, throwaway Active Directory domain made by deploy/test-domain.sh.</summary>
public sealed class DirectoryTests(ServerFixture server) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private static readonly string Dc = Environment.GetEnvironmentVariable("BEACON_TEST_AD") ?? throw new InvalidOperationException("Run deploy/test-domain.sh start and load its env file.");
    private static readonly string Reader = Environment.GetEnvironmentVariable("BEACON_TEST_AD_READER")!;
    private static readonly string Password = Environment.GetEnvironmentVariable("BEACON_TEST_AD_USER")!;
    private static int _address;
    private DirectoryService Directory => server.Services.GetRequiredService<DirectoryService>();

    public async Task InitializeAsync()
    {
        await Samba("group", "addmembers", "Beacon-Viewers", "leaver");
        await Samba("user", "enable", "vera");
        var response = await Connect();
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (result.GetProperty("warning").ValueKind, result.GetProperty("error").ValueKind));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<JsonElement> Get(string path) => server.Admin.GetFromJsonAsync<JsonElement>(path);

    private async Task<string> Thumbprint()
    {
        var response = await server.Admin.PostAsJsonAsync("/api/directory/certificate", new { server = Dc });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("thumbprint").GetString()!;
    }

    private async Task<HttpResponseMessage> Connect(string? password = "default", string? thumbprint = null, string adminGroup = "Beacon-Admins", string account = "svc-beacon") =>
        await server.Admin.PutAsJsonAsync("/api/directory/settings", new
        {
            server = Dc, certificateThumbprint = thumbprint ?? await Thumbprint(), account, password = password == "default" ? Reader : password,
            adminGroup, operatorGroup = "BEACONTEST\\Beacon-Operators", viewerGroup = "beacon-viewers", syncMinutes = 60,
        });

    private static async Task<string> Error(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;

    /// <summary>Each browser has its own loopback address, so the sign-in rate limit does not mix up the tests.</summary>
    private HttpClient Browser()
    {
        var source = IPAddress.Parse($"127.9.0.{Interlocked.Increment(ref _address)}");
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, cancel) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(source, 0));
                await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, cancel);
                return new NetworkStream(socket, true);
            },
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        var client = new HttpClient(handler) { BaseAddress = new Uri($"https://localhost:{server.ConsolePort}") };
        client.DefaultRequestHeaders.Add("X-Beacon", "1");
        return client;
    }

    private async Task<(HttpClient Client, HttpResponseMessage Response)> SignIn(string username, string password)
    {
        var client = Browser();
        return (client, await client.PostAsJsonAsync("/api/auth/login", new { username, password }));
    }

    private async Task<(HttpClient Client, JsonElement Me)> SignedIn(string username)
    {
        var (client, response) = await SignIn(username, Password);
        Assert.True(response.IsSuccessStatusCode, $"{username}: {await response.Content.ReadAsStringAsync()}");
        return (client, await client.GetFromJsonAsync<JsonElement>("/api/auth/me"));
    }

    private static async Task Samba(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("samba-tool", [.. arguments, "-s", "/root/beacon-ad/etc/smb.conf"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0 || (await error).Contains("already exists"), await error);
    }

    private async Task<T> Db<T>(Func<BeaconDb, Task<T>> action)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<BeaconDb>());
    }

    // ---- Connecting ----

    [Fact]
    public async Task Connecting_checks_the_certificate_password_and_groups_first()
    {
        Assert.Contains("different certificate", await Error(await Connect(thumbprint: new string('A', 64))));
        Assert.Contains("not correct", await Error(await Connect(password: "Wrong-password-1")));
        Assert.Contains("no group named Missing", await Error(await Connect(adminGroup: "Missing")));
        Assert.Contains("no group named", await Error(await Connect(adminGroup: "Beacon-*")));
        Assert.Contains("Enter the account's password", await Error(await Connect(password: "", account: "someone-else")));
        Assert.Equal(HttpStatusCode.OK, (await Connect(password: "")).StatusCode); // Nothing changed, so the stored password is used.

        var settings = await Get("/api/directory/settings");
        Assert.DoesNotContain(Reader, settings.ToString());
        Assert.False(settings.TryGetProperty("password", out _) || settings.TryGetProperty("protectedPassword", out _));
        Assert.True(settings.GetProperty("renewsAutomatically").GetBoolean());
        var stored = await Db(db => db.Directory.SingleAsync());
        Assert.Equal(("beacon.test", "BEACONTEST", "dc1.beacon.test"), (stored.Domain, stored.NetbiosName, stored.CertificateName));
        Assert.DoesNotContain(Reader, stored.ProtectedPassword);
    }

    [Fact]
    public async Task An_account_with_administrator_rights_is_pointed_out()
    {
        await Db(async db => { db.Directory.RemoveRange(db.Directory); return await db.SaveChangesAsync(); });
        // The domain puts this mark on its administrators.
        await LdbModify("dn: CN=Nobody Tester,CN=Users,DC=beacon,DC=test\nchangetype: modify\nreplace: adminCount\nadminCount: 1\n");
        var result = await (await Connect(password: Password, account: "nobody")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("administrator rights", result.GetProperty("warning").GetString());
    }

    private static async Task LdbModify(string ldif)
    {
        var file = Path.GetTempFileName();
        await File.WriteAllTextAsync(file, ldif);
        using var process = Process.Start(new ProcessStartInfo("ldbmodify", ["-H", "/root/beacon-ad/private/sam.ldb", "--relax", file]) { RedirectStandardOutput = true })!;
        await process.WaitForExitAsync();
        File.Delete(file);
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public void A_renewed_certificate_needs_the_same_authority_and_the_same_name()
    {
        var (ca, other) = (Authority("CN=Domain CA"), Authority("CN=Domain CA"));
        var original = Issue(ca, "dc.lab.local");
        var endpoint = new DirectoryEndpoint("10.0.0.1", original.GetCertHashString(HashAlgorithmName.SHA256), "dc.lab.local", ca.ExportCertificatePem());
        Assert.True(endpoint.Trusts(original));
        Assert.True(endpoint.Trusts(Issue(ca, "dc.lab.local")));
        Assert.False(endpoint.Trusts(Issue(ca, "workstation.lab.local")));
        Assert.False(endpoint.Trusts(Issue(other, "dc.lab.local")));
        Assert.False(endpoint.Trusts(Issue(ca, "dc.lab.local", "1.3.6.1.5.5.7.3.2"))); // A certificate meant for clients.
        Assert.False((endpoint with { TrustedCaPem = null }).Trusts(Issue(ca, "dc.lab.local")));

        static X509Certificate2 Authority(string name)
        {
            var request = new CertificateRequest(name, ECDsa.Create(ECCurve.NamedCurves.nistP256), HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
        }
        static X509Certificate2 Issue(X509Certificate2 ca, string host, string usage = "1.3.6.1.5.5.7.3.1")
        {
            var request = new CertificateRequest($"CN={host}", ECDsa.Create(ECCurve.NamedCurves.nistP256), HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(host);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
            return request.Create(ca, DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now.AddDays(1), RandomNumberGenerator.GetBytes(8));
        }
    }

    [Fact]
    public void Names_are_read_and_escaped_correctly()
    {
        Assert.Equal("lab.local/Work, Stations/Büro", DirectoryClient.Container("CN=PC\\=1,OU=B\\C3\\BCro,OU=Work\\, Stations,DC=lab,DC=local"));
        Assert.Equal("lab.local", DirectoryClient.Container("CN=PC,DC=lab,DC=local"));
        Assert.Equal("a\\2a\\28\\29\\5c\\00ü", DirectoryClient.Escape("a*()\\\0ü"));
        Assert.Equal("S-1-5-32-544", DirectoryClient.Sid([1, 2, 0, 0, 0, 0, 0, 5, 32, 0, 0, 0, 32, 2, 0, 0]));
    }

    // ---- Signing in ----

    [Fact]
    public async Task Domain_groups_decide_the_role()
    {
        foreach (var name in new[] { "alice", "ALICE@beacon.test", "beacontest\\alice", "beacon.test\\alice" })
        {
            var (_, me) = await SignedIn(name);
            Assert.Equal(("alice@beacon.test", "Administrator", true), (me.GetProperty("username").GetString(), me.GetProperty("role").GetString(), me.GetProperty("directory").GetBoolean()));
        }
        Assert.Equal("Operator", (await SignedIn("olga")).Me.GetProperty("role").GetString()); // Also a viewer; the higher role wins.
        var (viewer, vera) = await SignedIn("vera");
        Assert.Equal("Viewer", vera.GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/directory/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/directory/computers")).StatusCode);
        Assert.Equal(1, await Db(db => db.Users.CountAsync(u => u.Username == "alice@beacon.test")));
    }

    [Theory]
    [InlineData("nobody", null)]          // A valid account without an Outrider group.
    [InlineData("alice", "")]             // LDAP would report success for an empty password.
    [InlineData("alice", "Wrong-password-1")]
    [InlineData("al*", null)]
    [InlineData("alice)(objectClass=*", null)]
    [InlineData("OTHER\\alice", null)]
    [InlineData("alice@other.test", null)]
    [InlineData("AD-PC1$", null)]
    public async Task Everyone_else_is_refused(string username, string? password)
    {
        var (client, response) = await SignIn(username, password ?? Password);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Losing_the_group_or_the_account_ends_the_session()
    {
        var (leaver, _) = await SignedIn("leaver");
        var (vera, _) = await SignedIn("vera");
        await Directory.RefreshUsersAsync(default);
        Assert.Equal(HttpStatusCode.OK, (await leaver.GetAsync("/api/auth/me")).StatusCode);

        await Samba("group", "removemembers", "Beacon-Viewers", "leaver");
        await Samba("user", "disable", "vera");
        await Directory.RefreshUsersAsync(default);
        Assert.Equal(HttpStatusCode.Unauthorized, (await leaver.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await vera.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("leaver", Password)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("vera", Password)).Response.StatusCode);
    }

    [Fact]
    public async Task Domain_people_can_add_an_authenticator_app()
    {
        var (client, _) = await SignedIn("vera");
        var start = await (await client.PostAsync("/api/auth/mfa/start", null)).Content.ReadFromJsonAsync<JsonElement>();
        var secret = Totp.FromBase32(start.GetProperty("secret").GetString()!);
        string Code(int later) => Totp.Code(secret, Totp.Step(DateTimeOffset.UtcNow) + later);
        try
        {
            (await client.PostAsJsonAsync("/api/auth/mfa/confirm", new { ticket = start.GetProperty("ticket").GetString(), code = Code(0) })).EnsureSuccessStatusCode();
            var (again, response) = await SignIn("vera", Password);
            var ticket = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetString();
            Assert.Equal(HttpStatusCode.Unauthorized, (await again.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await again.PostAsJsonAsync("/api/auth/login/code", new { ticket, code = Code(1) })).StatusCode);
            Assert.True((await again.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("mfa").GetBoolean());
        }
        finally
        {
            await using var scope = server.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<BeaconDb>().Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.MfaEnabledAt, (DateTimeOffset?)null));
        }
    }

    [Fact]
    public async Task A_session_ends_when_the_domain_has_not_confirmed_it_for_too_long()
    {
        var (olga, _) = await SignedIn("olga");
        await Db(db => db.Users.Where(u => u.Username == "olga@beacon.test").ExecuteUpdateAsync(s => s.SetProperty(u => u.DirectoryCheckedAt, DateTimeOffset.UtcNow.AddHours(-9))));
        Assert.Equal(HttpStatusCode.Unauthorized, (await olga.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Domain_people_can_be_blocked_but_not_edited()
    {
        var (olga, _) = await SignedIn("olga");
        Assert.Equal(HttpStatusCode.Conflict, (await olga.PostAsJsonAsync("/api/auth/password", new { currentPassword = "", newPassword = "a long new password" })).StatusCode);
        var id = (await Get("/api/users")).EnumerateArray().Single(u => u.GetProperty("username").GetString() == "olga@beacon.test").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await server.Admin.PutAsJsonAsync($"/api/users/{id}", new { role = "Administrator", disabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await server.Admin.PutAsJsonAsync($"/api/users/{id}", new { role = "Operator", disabled = false, newPassword = "a long new password" })).StatusCode);

        (await server.Admin.PutAsJsonAsync($"/api/users/{id}", new { role = "Operator", disabled = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await olga.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("olga", Password)).Response.StatusCode);
        (await server.Admin.PutAsJsonAsync($"/api/users/{id}", new { role = "Operator", disabled = false })).EnsureSuccessStatusCode();
        await SignedIn("olga");
    }

    [Fact]
    public async Task Repeated_wrong_passwords_pause_sign_in_before_the_domain_is_asked_again()
    {
        await Samba("group", "addmembers", "Beacon-Viewers", "nobody");
        try
        {
            for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("nobody", "Wrong-password-1")).Response.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("nobody", Password)).Response.StatusCode);
            Assert.Contains((await Get("/api/audit")).EnumerateArray(), a => a.GetProperty("detail").GetString() == "Too many failed sign-ins" && a.GetProperty("actor").GetString() == "nobody");
        }
        finally { await Samba("group", "removemembers", "Beacon-Viewers", "nobody"); }
    }

    [Fact]
    public async Task An_outage_leaves_local_sign_in_and_the_computer_list_working()
    {
        await Db(db => db.Directory.ExecuteUpdateAsync(s => s.SetProperty(d => d.Server, "10.77.0.99")));
        var (_, domain) = await SignIn("alice", Password);
        Assert.Contains("local Outrider account", await Error(domain));
        Assert.Equal(HttpStatusCode.NoContent, (await SignIn("admin", ServerFixture.AdminPassword)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await server.Admin.PostAsync("/api/directory/sync", null)).StatusCode);
        Assert.Contains("cannot be reached", (await Get("/api/directory")).GetProperty("lastError").GetString());
        Assert.True((await Get("/api/directory/computers")).GetProperty("total").GetInt32() >= 5);
    }

    [Fact]
    public async Task The_last_local_administrator_is_protected()
    {
        var (alice, _) = await SignedIn("alice");
        var id = (await Get("/api/users")).EnumerateArray().Single(u => u.GetProperty("username").GetString() == "admin").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PutAsJsonAsync($"/api/users/{id}", new { role = "Administrator", disabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PutAsJsonAsync($"/api/users/{id}", new { role = "Viewer", disabled = false })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await server.Admin.DeleteAsync("/api/directory/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await alice.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("alice", Password)).Response.StatusCode);
        Assert.False((await Get("/api/directory")).GetProperty("connected").GetBoolean());
    }

    // ---- Computers ----

    [Fact]
    public async Task Coverage_and_approval_follow_the_domain()
    {
        async Task<string> State(string name) => (await Get($"/api/directory/computers?search={name}")).GetProperty("items").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == name).GetProperty("state").GetString()!;
        Assert.Equal(("missing", "missing", "stale", "disabled"), (await State("AD-PC1"), await State("AD-PC2"), await State("AD-STALE"), await State("AD-OFF")));
        Assert.Equal(3, (await Get("/api/dashboard")).GetProperty("missingAgents").GetInt32()); // The two PCs and the domain controller.

        var key = await server.CreateKey(20, requireApproval: true, approveFromDirectory: true);
        async Task<TestDevice> Waiting(string name, string? domain = "BEACON.test", Contracts.AgentConfig? with = null)
        {
            var device = await ServerFixture.Enroll(with ?? key, name);
            await device.CheckIn(name, domain: domain);
            return device;
        }
        var good = await Waiting("ad-pc1");
        var refused = new Dictionary<string, TestDevice>
        {
            ["not in the domain's list"] = await Waiting("GHOST"),
            ["disabled in the domain"] = await Waiting("AD-OFF"),
            ["a domain controller"] = await Waiting("DC1"),
            ["claims another domain"] = await Waiting("AD-STALE", "other.test"),
            ["claims no domain"] = await Waiting("AD-STALE2", null),
            ["wildcard"] = await Waiting("AD-*"),
            ["same name twice"] = await Waiting("AD-PC2"),
            ["same name twice, second"] = await Waiting("AD-PC2"),
            ["key does not allow it"] = await Waiting("AD-STALE", with: await server.CreateKey(requireApproval: true)),
        };
        await Directory.ApprovePendingAsync(default);
        Assert.Equal("active", (await good.CheckIn("AD-PC1")).State);
        foreach (var (reason, device) in refused)
            Assert.True("Pending" == (await Get($"/api/devices/{device.Id}")).GetProperty("status").GetString(), reason);

        Assert.Equal("managed", await State("AD-PC1"));
        var directory = (await Get($"/api/devices/{good.Id}")).GetProperty("directory");
        Assert.Equal("beacon.test/Workstations/Lab", directory.GetProperty("container").GetString());
        Assert.Equal(["All-Lab", "Lab-PCs"], directory.GetProperty("groups").EnumerateArray().Select(g => g.GetString()));

        (await server.Admin.PostAsync($"/api/devices/{good.Id}/revoke", null)).EnsureSuccessStatusCode();
        Assert.Equal("missing", await State("AD-PC1"));
    }

    [Fact]
    public async Task Sync_follows_new_and_deleted_computers_across_pages()
    {
        // More than one page of results, and more than the 1,000 a domain controller returns at once.
        var ldif = string.Concat(Enumerable.Range(0, 1100).Select(i => $"dn: CN=BULK{i:0000},CN=Computers,DC=beacon,DC=test\nchangetype: add\nobjectClass: computer\nsAMAccountName: BULK{i:0000}$\nuserAccountControl: 4096\n\n"));
        await LdbModify(ldif);
        try
        {
            Assert.Equal(HttpStatusCode.NoContent, (await server.Admin.PostAsync("/api/directory/sync", null)).StatusCode);
            Assert.Equal(1100, (await Get("/api/directory/computers?search=BULK")).GetProperty("total").GetInt32());
        }
        finally { await LdbModify(string.Concat(Enumerable.Range(0, 1100).Select(i => $"dn: CN=BULK{i:0000},CN=Computers,DC=beacon,DC=test\nchangetype: delete\n\n"))); }
        Assert.Equal(HttpStatusCode.NoContent, (await server.Admin.PostAsync("/api/directory/sync", null)).StatusCode);
        Assert.Equal(0, (await Get("/api/directory/computers?search=BULK")).GetProperty("total").GetInt32());
    }

    // ---- Self-service ----

    [Fact]
    public async Task Apps_can_be_offered_to_the_members_of_groups()
    {
        async Task<string> Sid(string user)
        {
            using var process = Process.Start(new ProcessStartInfo("ldbsearch", ["-H", "/root/beacon-ad/private/sam.ldb", $"(sAMAccountName={user})", "objectSid"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var text = await process.StandardOutput.ReadToEndAsync();
            return text.Split('\n').Single(l => l.StartsWith("objectSid: ")).Split(' ')[1].Trim();
        }
        async Task<Guid> App(string name, params string[] groups)
        {
            var id = (await (await server.Admin.PostAsJsonAsync("/api/software", new { name, installCommand = "setup", timeoutMinutes = 5 })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var offer = await server.Admin.PutAsJsonAsync($"/api/software/{id}/offer", new { offered = true, target = new { all = true }, groups });
            Assert.True(offer.IsSuccessStatusCode, await offer.Content.ReadAsStringAsync());
            return id;
        }
        var everyone = await App("For everyone");
        var nested = await App("For admins", "BEACONTEST\\Beacon-Admins", "beacon-operators");
        var primary = await App("For domain users", "Domain Users");
        var missing = await server.Admin.PutAsJsonAsync($"/api/software/{everyone}/offer", new { offered = true, target = new { all = true }, groups = new[] { "Missing" } });
        Assert.Contains("no group named Missing", await Error(missing));

        var device = await ServerFixture.Enroll(await server.CreateKey(), "PORTAL-AD");
        async Task<(HashSet<Guid> Apps, bool Incomplete)> Seen(string sid)
        {
            var view = await device.Client.PostAsync<Contracts.PortalQuery, Contracts.PortalView>("/agent/portal", new(sid, "x"), default);
            return ([.. view.Apps.Select(a => a.Id)], view.Incomplete);
        }
        Assert.Equal([everyone, nested, primary], (await Seen(await Sid("alice"))).Apps); // Through a nested group.
        Assert.Equal([everyone, nested, primary], (await Seen(await Sid("olga"))).Apps);
        Assert.Equal([everyone, primary], (await Seen(await Sid("nobody"))).Apps);
        Assert.Equal([everyone], (await Seen("S-1-5-21-9-9-9-1001")).Apps); // A local account.
        await Samba("user", "disable", "vera");
        Assert.Equal([everyone], (await Seen(await Sid("vera"))).Apps);

        // Without the domain, people who were just checked keep their apps, and others are told that some may be missing.
        await Db(db => db.Directory.ExecuteUpdateAsync(s => s.SetProperty(d => d.Server, "127.0.0.1")));
        var known = await Seen(await Sid("alice"));
        Assert.Equal([everyone, nested, primary], known.Apps);
        Assert.False(known.Incomplete);
        Assert.True((await Seen(await Sid("leaver"))).Incomplete);
    }
}
