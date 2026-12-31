using System.Net;
using System.Net.Http.Json;
using Beacon.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Beacon.Tests;

/// <summary>On its own server, because the many attempts use up the number of sign-ins that one address has each minute.</summary>
public sealed class LockoutTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    [Fact]
    public async Task Wrong_passwords_sent_together_are_all_counted()
    {
        (await server.Admin.PostAsJsonAsync("/api/users", new { username = "guessed", password = ServerFixture.AdminPassword, role = "Viewer" })).EnsureSuccessStatusCode();
        using var client = server.Browser();
        Task<HttpResponseMessage> Try(string password) => client.PostAsJsonAsync("/api/auth/login", new { username = "guessed", password });
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Try("wrong wrong wrong")));
        await using var scope = server.Services.CreateAsyncScope();
        Assert.True((await scope.ServiceProvider.GetRequiredService<BeaconDb>().Users.AsNoTracking().SingleAsync(u => u.NormalizedUsername == "guessed")).LockedUntil > DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Try(ServerFixture.AdminPassword)).StatusCode);
    }
}
