using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Beacon.Server.Data;
using Beacon.Server.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Beacon.Tests;

public sealed class MfaFixture : ServerFixture
{
    protected override bool RequireMfa => true;
}

public sealed class MfaTests(MfaFixture server) : IClassFixture<MfaFixture>
{
    private const string Password = "a long enough password";
    private static int _address = 1;

    /// <summary>Its own local address, because sign-ins are limited per address.</summary>
    private HttpClient Browser(CookieContainer? cookies = null)
    {
        var from = new IPEndPoint(new IPAddress([127, 0, 9, (byte)Interlocked.Increment(ref _address)]), 0);
        var handler = new SocketsHttpHandler
        {
            CookieContainer = cookies ?? new CookieContainer(),
            ConnectCallback = async (_, cancel) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                socket.Bind(from);
                await socket.ConnectAsync(IPAddress.Loopback, server.ConsolePort, cancel);
                return new NetworkStream(socket, true);
            },
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        var client = new HttpClient(handler) { BaseAddress = new Uri($"https://localhost:{server.ConsolePort}") };
        client.DefaultRequestHeaders.Add("X-Beacon", "1");
        return client;
    }

    private async Task<T> Db<T>(Func<BeaconDb, Task<T>> work)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<BeaconDb>());
    }

    private Task<User> Load(string name) => Db(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == name));

    /// <summary>As if time had passed, so the current code may be used again.</summary>
    private Task ForgetCode(string name) => Db(db => db.Users.Where(u => u.Username == name).ExecuteUpdateAsync(s => s.SetProperty(u => u.MfaLastStep, 0)));

    private async Task<string> NewUser(UserRole role)
    {
        var name = $"u{Guid.NewGuid():N}"[..16];
        var hash = new Microsoft.AspNetCore.Identity.PasswordHasher<User>();
        await Db(async db =>
        {
            var user = new User { Username = name, NormalizedUsername = name, Role = role, CreatedAt = DateTimeOffset.UtcNow };
            user.PasswordHash = hash.HashPassword(user, Password);
            db.Users.Add(user);
            return await db.SaveChangesAsync();
        });
        return name;
    }

    private static string Now(byte[] secret, int offset = 0) => Totp.Code(secret, Totp.Step(DateTimeOffset.UtcNow) + offset);
    private static string Wrong(byte[] secret) => Enumerable.Range(0, 10).Select(i => $"00000{i}").First(c => !Enumerable.Range(-2, 5).Any(o => Now(secret, o) == c));
    private static Task<HttpResponseMessage> Login(HttpClient browser, string name, string password = Password) => browser.PostAsJsonAsync("/api/auth/login", new { username = name, password });

    private static async Task<string> Ticket(HttpClient browser, string name)
    {
        var response = await Login(browser, name);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("code", body.GetProperty("next").GetString());
        return body.GetProperty("ticket").GetString()!;
    }

    private static Task<HttpResponseMessage> Code(HttpClient browser, string ticket, string code, bool remember = false) =>
        browser.PostAsJsonAsync("/api/auth/login/code", new { ticket, code, remember });

    private static async Task<(byte[] Secret, string[] Recovery)> SetUp(HttpClient browser)
    {
        var start = await (await browser.PostAsync("/api/auth/mfa/start", null)).Content.ReadFromJsonAsync<JsonElement>();
        var secret = Totp.FromBase32(start.GetProperty("secret").GetString()!);
        var response = await browser.PostAsJsonAsync("/api/auth/mfa/confirm", new { ticket = start.GetProperty("ticket").GetString(), code = Now(secret) });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (secret, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codes").Deserialize<string[]>()!);
    }

    private async Task<(string Name, HttpClient Browser, byte[] Secret, string[] Recovery)> Enrolled(UserRole role = UserRole.Operator)
    {
        var name = await NewUser(role);
        var browser = Browser();
        (await Login(browser, name)).EnsureSuccessStatusCode();
        var (secret, recovery) = await SetUp(browser);
        await ForgetCode(name);
        return (name, browser, secret, recovery);
    }

    private static async Task<HttpStatusCode> Dashboard(HttpClient browser) => (await browser.GetAsync("/api/dashboard")).StatusCode;

    [Theory] // From RFC 6238, shortened to six digits.
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(20000000000, "353130")]
    public void Codes_match_the_standard(long seconds, string code)
    {
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal(code, Totp.Code(secret, Totp.Step(DateTimeOffset.FromUnixTimeSeconds(seconds))));
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.Base32(secret));
        Assert.Equal(secret, Totp.FromBase32(Totp.Base32(secret)));
    }

    [Theory]
    [InlineData(UserRole.Administrator, HttpStatusCode.Forbidden)]
    [InlineData(UserRole.Operator, HttpStatusCode.Forbidden)]
    [InlineData(UserRole.Viewer, HttpStatusCode.OK)]
    public async Task Roles_that_can_change_devices_must_set_up_an_app_first(UserRole role, HttpStatusCode before)
    {
        var name = await NewUser(role);
        var browser = Browser();
        Assert.Equal(HttpStatusCode.NoContent, (await Login(browser, name)).StatusCode);
        var me = await browser.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal((false, role != UserRole.Viewer), (me.GetProperty("mfa").GetBoolean(), me.GetProperty("mfaRequired").GetBoolean()));
        Assert.Equal(before, await Dashboard(browser));
        if (role == UserRole.Administrator)
            foreach (var path in new[] { "/api/users", "/api/audit", "/api/software", "/api/portal/requests", "/api/patching/rings", "/api/directory", "/api/groups", "/api/scripts" })
                Assert.Equal((path, HttpStatusCode.Forbidden), (path, (await browser.GetAsync(path)).StatusCode));

        var (_, recovery) = await SetUp(browser);
        Assert.Equal(10, recovery.Distinct().Count());
        Assert.Equal(HttpStatusCode.OK, await Dashboard(browser));
        me = await browser.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.True(me.GetProperty("mfa").GetBoolean());
        Assert.Equal(10, me.GetProperty("recoveryCodes").GetInt32());
    }

    [Fact]
    public async Task Password_alone_does_not_sign_in_and_each_code_works_once()
    {
        var (name, _, secret, _) = await Enrolled();
        var browser = Browser();
        var ticket = await Ticket(browser, name);
        Assert.Equal(HttpStatusCode.Unauthorized, await Dashboard(browser));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Code(browser, ticket, Wrong(secret))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Code(browser, "made up", Now(secret))).StatusCode);

        // The same right code from several browsers at once: only one gets in.
        var code = Now(secret);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Code(Browser(), ticket, code)));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Unauthorized, await Dashboard(browser));
    }

    [Fact]
    public async Task Guessing_locks_the_account_even_with_the_right_password_in_between()
    {
        var (name, _, secret, _) = await Enrolled();
        var browser = Browser();
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await Code(browser, await Ticket(browser, name), Wrong(secret))).StatusCode);
        Assert.NotNull((await Load(name)).LockedUntil);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(browser, name)).StatusCode);
        Assert.True(await Db(db => db.Audit.AnyAsync(a => a.Action == "user.locked" && a.Target == name)));
    }

    [Fact]
    public async Task Lock_also_applies_to_a_sign_in_that_is_halfway()
    {
        var (name, _, secret, _) = await Enrolled();
        var (mine, theirs) = (Browser(), Browser());
        var ticket = await Ticket(mine, name);
        for (var i = 0; i < 5; i++) await Code(theirs, ticket, Wrong(secret));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Code(mine, ticket, Now(secret))).StatusCode);
    }

    [Fact]
    public async Task Recovery_code_works_once_and_can_be_replaced()
    {
        var (name, first, secret, recovery) = await Enrolled();
        var browser = Browser();
        Assert.Equal(HttpStatusCode.NoContent, (await Code(browser, await Ticket(browser, name), recovery[3].ToLowerInvariant().Replace('-', ' '))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Dashboard(browser));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Code(browser, await Ticket(browser, name), recovery[3])).StatusCode);
        Assert.Equal(9, (await Load(name)).RecoveryCodeHashes.Count);
        Assert.DoesNotContain((await Load(name)).RecoveryCodeHashes, h => recovery.Contains(h));

        Assert.Equal(HttpStatusCode.BadRequest, (await first.PostAsJsonAsync("/api/auth/mfa/recovery-codes", new { code = Wrong(secret) })).StatusCode);
        (await first.PostAsJsonAsync("/api/auth/mfa/recovery-codes", new { code = Now(secret) })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Code(browser, await Ticket(browser, name), recovery[4])).StatusCode);
    }

    [Fact]
    public async Task Remembered_browser_skips_the_code_until_something_changes()
    {
        var (name, first, secret, _) = await Enrolled();
        var cookies = new CookieContainer();
        var browser = Browser(cookies);
        Assert.Equal(HttpStatusCode.NoContent, (await Code(browser, await Ticket(browser, name), Now(secret), remember: true)).StatusCode);
        (await browser.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, await Dashboard(browser));
        Assert.Equal(HttpStatusCode.NoContent, (await Login(browser, name)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Dashboard(browser));
        // It still needs the password, only helps this person, and does nothing on its own.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(browser, name, "not the password")).StatusCode);
        var (other, _, _, _) = await Enrolled();
        await Ticket(browser, other);

        (await first.PostAsJsonAsync("/api/auth/password", new { currentPassword = Password, newPassword = Password })).EnsureSuccessStatusCode();
        await Ticket(browser, name);
    }

    [Fact]
    public async Task Setting_up_an_app_ends_sessions_that_had_no_code()
    {
        var name = await NewUser(UserRole.Viewer);
        var (old, current) = (Browser(), Browser());
        (await Login(old, name)).EnsureSuccessStatusCode();
        (await Login(current, name)).EnsureSuccessStatusCode();
        await SetUp(current);
        Assert.Equal(HttpStatusCode.OK, await Dashboard(current));
        Assert.Equal(HttpStatusCode.Unauthorized, await Dashboard(old));
        Assert.Equal(HttpStatusCode.Conflict, (await current.PostAsync("/api/auth/mfa/start", null)).StatusCode);
    }

    [Fact]
    public async Task Removing_the_app_takes_a_code_and_brings_the_setup_back()
    {
        var (name, browser, secret, _) = await Enrolled();
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/api/auth/mfa/remove", new { code = Wrong(secret) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Dashboard(browser));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsJsonAsync("/api/auth/mfa/remove", new { code = Now(secret) })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await Dashboard(browser));
        Assert.Null((await Load(name)).MfaSecret);
    }

    [Fact]
    public async Task Another_administrator_can_reset_a_lost_phone_but_nobody_their_own()
    {
        var (name, theirs, _, recovery) = await Enrolled();
        var (_, op, _, _) = await Enrolled();
        var (adminName, admin, _, _) = await Enrolled(UserRole.Administrator);
        var id = (await Load(name)).Id;
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsync($"/api/users/{id}/reset-mfa", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/users/{(await Load(adminName)).Id}/reset-mfa", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/users/{id}/reset-mfa", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await Dashboard(theirs));
        var browser = Browser();
        Assert.Equal(HttpStatusCode.NoContent, (await Login(browser, name)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await Dashboard(browser));
        Assert.Empty((await Load(name)).RecoveryCodeHashes);
        Assert.NotEmpty(recovery);
    }

    [Fact]
    public async Task Password_change_or_block_voids_a_sign_in_that_is_halfway()
    {
        var (name, first, secret, _) = await Enrolled();
        var browser = Browser();
        var ticket = await Ticket(browser, name);
        (await first.PostAsJsonAsync("/api/auth/password", new { currentPassword = Password, newPassword = Password })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Code(browser, ticket, Now(secret))).StatusCode);
        ticket = await Ticket(browser, name);
        await Db(db => db.Users.Where(u => u.Username == name).ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Code(browser, ticket, Now(secret))).StatusCode);
    }

    [Fact]
    public async Task Secrets_are_not_readable_in_the_database_or_the_console()
    {
        var (name, _, secret, _) = await Enrolled();
        var (_, admin, _, _) = await Enrolled(UserRole.Administrator);
        var user = await Load(name);
        Assert.DoesNotContain(Totp.Base32(secret), user.MfaSecret);
        var users = await admin.GetStringAsync("/api/users");
        Assert.Contains("\"mfa\":true", users);
        Assert.DoesNotContain(user.MfaSecret!, users);
        Assert.DoesNotContain(user.RecoveryCodeHashes[0], users);
    }
}
