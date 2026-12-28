using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Beacon.Server.ActiveDirectory;
using Beacon.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

public sealed record CertificateRequestBody(string Server);

public static class DirectoryApi
{
    /// <summary>Windows updates a computer's last sign-in date only every 9 to 14 days, so this has to be generous.</summary>
    private const int StaleDays = 60;

    public static void Map(RouteGroupBuilder api, RouteGroupBuilder admin)
    {
        api.MapGet("/directory", async (BeaconDb db) => await db.Directory.AsNoTracking().SingleOrDefaultAsync() is { } s
            ? Results.Ok(new { connected = true, s.Domain, s.LastSyncAt, s.LastError }) : Results.Ok(new { connected = false }));
        api.MapGet("/directory/computers", Computers).ForAllDevices();
        admin.MapGet("/directory/settings", async (BeaconDb db) => await db.Directory.AsNoTracking().SingleOrDefaultAsync() is { } s
            ? Results.Ok(new { s.Server, s.Account, s.AdminGroup, s.OperatorGroup, s.ViewerGroup, s.SyncMinutes, s.CertificateExpiresAt, renewsAutomatically = s.TrustedCaPem != null })
            : Results.NotFound());
        admin.MapPost("/directory/certificate", Certificate);
        admin.MapPut("/directory/settings", Connect);
        admin.MapDelete("/directory/settings", Disconnect);
        admin.MapPost("/directory/sync", async (DirectoryService directory, HttpContext http) =>
            await directory.SyncAsync(http.RequestAborted) is { } error ? AdminApi.Problem(error, 409) : Results.NoContent());
    }

    private static bool ValidServer(string? server) => Uri.CheckHostName(server?.Trim()) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    private static async Task<IResult> Certificate(CertificateRequestBody request, BeaconDb db, HttpContext http)
    {
        if (!ValidServer(request.Server)) return AdminApi.Problem("Enter the domain controller's name or IP address.");
        try
        {
            using var c = await DirectoryClient.FetchCertificateAsync(request.Server.Trim(), http.RequestAborted);
            var current = await db.Directory.AsNoTracking().SingleOrDefaultAsync();
            return Results.Ok(new
            {
                name = c.GetNameInfo(X509NameType.DnsName, false), issuer = c.GetNameInfo(X509NameType.SimpleName, true),
                thumbprint = c.GetCertHashString(HashAlgorithmName.SHA256), sha1 = c.Thumbprint, expiresAt = c.NotAfter.ToUniversalTime(),
                trusted = current is not null && DirectoryEndpoint.From(current).Trusts(c),
            });
        }
        catch (DirectoryException e) { return AdminApi.Problem(e.Message, 409); }
    }

    private static async Task<IResult> Connect(DirectoryRequest request, BeaconDb db, DirectoryService directory, HttpContext http)
    {
        if (!ValidServer(request.Server)) return AdminApi.Problem("Enter the domain controller's name or IP address.");
        if (string.IsNullOrWhiteSpace(request.Account) || request.Account.Length > 256) return AdminApi.Problem("Enter the account Outrider should use.");
        if (request.SyncMinutes is < 5 or > 1440) return AdminApi.Problem("The sync interval must be between 5 and 1,440 minutes.");
        string? warning;
        try { warning = await directory.ConnectAsync(db, request, http.RequestAborted); }
        catch (Exception e) when (e is DirectoryException) { return AdminApi.Problem(e.Message, 409); }
        catch (Exception e) when (e is Novell.Directory.Ldap.LdapException or TimeoutException) { return AdminApi.Problem("The domain controller stopped answering. Try again.", 409); }
        db.AddAudit(http.Actor(), "directory.connected", request.Server.Trim(),
            $"Administrators: {Show(request.AdminGroup)}, operators: {Show(request.OperatorGroup)}, viewers: {Show(request.ViewerGroup)}", http.ClientIp());
        await db.SaveChangesAsync();
        var error = await directory.SyncAsync(http.RequestAborted);
        try { await directory.RefreshUsersAsync(http.RequestAborted); }
        catch (Exception e) when (e is DirectoryException or Novell.Directory.Ldap.LdapException or TimeoutException) { error ??= e.Message; }
        return Results.Ok(new { warning, error });
        static string Show(string? group) => string.IsNullOrWhiteSpace(group) ? "none" : group.Trim();
    }

    private static async Task<IResult> Disconnect(BeaconDb db, DirectoryService directory, HttpContext http)
    {
        // Otherwise a domain administrator could lock everyone out, including themselves.
        if (!await AdminApi.HasOtherLocalAdmin(db, null)) return AdminApi.Problem("Create a local administrator first, so someone can still sign in.", 409);
        await directory.DisconnectAsync(db, http.RequestAborted);
        db.AddAudit(http.Actor(), "directory.disconnected", ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    /// <summary>Domain computers grouped by what they mean for coverage. Each computer is in exactly one group.</summary>
    private static IQueryable<Row> Coverage(BeaconDb db)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-StaleDays);
        return db.DirectoryComputers.AsNoTracking().Select(c => new
        {
            c,
            device = db.Devices.Where(d => d.Status != DeviceStatus.Revoked && d.Hostname.ToLower() == c.Name.ToLower() && d.Domain!.ToLower() == c.Domain)
                .OrderByDescending(d => d.LastSeenAt).Select(d => (Guid?)d.Id).FirstOrDefault(),
        }).Select(x => new Row
        {
            Computer = x.c, DeviceId = x.device,
            State = x.device != null ? "managed" : !x.c.Enabled ? "disabled"
                : (x.c.LastLogonAt ?? x.c.CreatedAt) < cutoff ? "stale" : "missing",
        });
    }

    private sealed class Row { public required DirectoryComputer Computer; public Guid? DeviceId; public required string State; }

    /// <summary>Active domain computers without an agent, or null when no domain is connected.</summary>
    public static async Task<int?> MissingCount(BeaconDb db) =>
        await db.Directory.AnyAsync() ? await Coverage(db).CountAsync(r => r.State == "missing") : null;

    private static async Task<IResult> Computers(BeaconDb db, string? state, string? search, int page = 1)
    {
        const int size = 50;
        var all = Coverage(db);
        var counts = await all.GroupBy(r => r.State).Select(g => new { g.Key, count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.count);
        if (!string.IsNullOrEmpty(state)) all = all.Where(r => r.State == state);
        if (AdminApi.Like(search) is { } like)
            all = all.Where(r => EF.Functions.ILike(r.Computer.Name, like, "\\") || EF.Functions.ILike(r.Computer.Container, like, "\\") || EF.Functions.ILike(r.Computer.OsName!, like, "\\"));
        var total = await all.CountAsync();
        var items = await all.OrderBy(r => r.Computer.Name).ThenBy(r => r.Computer.Id).Skip((Math.Clamp(page, 1, 100_000) - 1) * size).Take(size)
            .Select(r => new { r.Computer.Id, r.Computer.Name, r.Computer.Container, r.Computer.OsName, r.Computer.LastLogonAt, r.Computer.DomainController, r.State, r.DeviceId }).ToListAsync();
        return Results.Ok(new { counts, total, page, pageSize = size, items });
    }
}
