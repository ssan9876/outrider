using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Beacon.Contracts;
using Beacon.Server.ActiveDirectory;
using Beacon.Server.Data;
using Beacon.Server.Jobs;
using Beacon.Server.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

public sealed record SetupRequest(string Token, string Username, string Password);
public sealed record LoginRequest(string Username, string Password);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
public sealed record CreateUserRequest(string Username, string Password, UserRole Role, List<Guid>? ScopeGroupIds = null);
public sealed record UpdateUserRequest(UserRole Role, bool Disabled, string? NewPassword, List<Guid>? ScopeGroupIds = null);
public sealed record CreateKeyRequest(string Name, int MaxUses, int ValidDays, bool RequireApproval, List<string>? Tags, bool ApproveFromDirectory = false, bool Continuous = false);
public sealed record TagsRequest(List<string> Tags);
public sealed record ApproveRequest(List<Guid> Ids);
public sealed record MergeRequest(Guid IntoId);

public static class AdminApi
{
    /// <summary>Signed in, but perhaps still without the authenticator app that the role needs. Only for managing one's own sign-in.</summary>
    public const string SessionPolicy = "session";
    public const string OperatorPolicy = "operator";
    public const string AdminPolicy = "admin";
    private const int MaxFailedLogins = 5;
    /// <summary>Signing in again is needed after this time, also for someone who never stops working.</summary>
    public static readonly TimeSpan MaxSession = TimeSpan.FromHours(12);
    private static readonly PasswordHasher<User> Hasher = new();
    private static readonly User Nobody = new() { Username = "", NormalizedUsername = "" };
    private static readonly string DummyHash = Hasher.HashPassword(Nobody, Guid.NewGuid().ToString());

    public static void Map(WebApplication app)
    {
        var open = app.MapGroup("/api");
        open.MapGet("/setup", async (BeaconDb db) => new { required = !await db.Users.AnyAsync() });
        // For monitoring and for the install scripts. Says nothing about the server, because anyone may ask.
        open.MapGet("/health", async (BeaconDb db, CancellationToken cancel) => await db.Database.CanConnectAsync(cancel) ? Results.Ok(new { status = "ok" })
            : Results.Json(new { status = "The database does not answer." }, statusCode: StatusCodes.Status503ServiceUnavailable));
        open.MapPost("/setup", Setup).RequireRateLimiting("login");
        open.MapPost("/auth/login", Login).RequireRateLimiting("login");

        var session = app.MapGroup("/api").RequireAuthorization(SessionPolicy);
        session.MapGet("/auth/me", async (BeaconDb db, ServerOptions options, HttpContext http) => await db.Users.Where(u => u.Id == http.UserId()).Select(u => new
        {
            u.Username, u.Role, directory = u.DirectoryId != null, mfa = u.MfaEnabledAt != null, mfaRequired = MfaApi.Required(options, u.Role), recoveryCodes = u.RecoveryCodeHashes.Count,
            limitedTo = u.Role == UserRole.Administrator || u.ScopeGroupIds == null ? null : db.Groups.Where(g => u.ScopeGroupIds.Contains(g.Id)).OrderBy(g => g.Name).Select(g => g.Name).ToList(),
        }).SingleAsync());
        session.MapPost("/auth/logout", async (BeaconDb db, HttpContext http) => { await EndSession(db, http); await http.SignOutAsync(); return Results.NoContent(); });
        session.MapPost("/auth/password", ChangePassword).RequireRateLimiting("login");

        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/dashboard", Dashboard);
        api.MapGet("/devices", ListDevices);
        api.MapGet("/devices/{id:guid}", GetDevice);
        api.MapPost("/devices/{id:guid}/approve", ApproveDevice).RequireAuthorization(OperatorPolicy).ForAllDevices();
        api.MapPost("/devices/approve", ApproveDevices).RequireAuthorization(OperatorPolicy).ForAllDevices();
        api.MapPost("/devices/{id:guid}/merge", MergeDevice).RequireAuthorization(AdminPolicy);
        api.MapPut("/devices/{id:guid}/tags", SetTags).RequireAuthorization(OperatorPolicy);
        api.MapPost("/devices/{id:guid}/revoke", RevokeDevice).RequireAuthorization(AdminPolicy);
        api.MapDelete("/devices/{id:guid}", DeleteDevice).RequireAuthorization(AdminPolicy);

        var admin = app.MapGroup("/api").RequireAuthorization(AdminPolicy);
        MfaApi.Map(open, session, admin);
        SettingsApi.Map(api, admin);
        MonitoringApi.Map(api, admin);
        PackageApi.Map(admin);
        DirectoryApi.Map(api, admin);
        SoftwareApi.Map(api, api.MapGroup("").RequireAuthorization(OperatorPolicy), admin);
        PortalApi.Map(app, api, api.MapGroup("").RequireAuthorization(OperatorPolicy), admin);
        PatchApi.Map(api, api.MapGroup("").RequireAuthorization(OperatorPolicy), admin);
        JobApi.Map(api, api.MapGroup("").RequireAuthorization(OperatorPolicy), admin);
        admin.MapGet("/enrollment-keys", ListKeys);
        admin.MapPost("/enrollment-keys", CreateKey);
        admin.MapPost("/enrollment-keys/{id:guid}/revoke", RevokeKey);
        admin.MapGet("/users", async (BeaconDb db) => await db.Users.OrderBy(u => u.NormalizedUsername)
            .Select(u => new { u.Id, u.Username, u.Role, u.Disabled, u.CreatedAt, u.LastLoginAt, directory = u.DirectoryId != null, mfa = u.MfaEnabledAt != null, u.ScopeGroupIds }).ToListAsync());
        admin.MapPost("/users", CreateUser);
        admin.MapPut("/users/{id:guid}", UpdateUser);
        admin.MapGet("/audit", async (BeaconDb db, long? before) => await db.Audit.AsNoTracking()
            .Where(a => before == null || a.Id < before).OrderByDescending(a => a.Id).Take(100).ToListAsync());
    }

    // ---- Sign-in ----

    private static async Task<IResult> Setup(SetupRequest request, BeaconDb db, SetupToken token, HttpContext http)
    {
        if (!token.Matches(request.Token)) return Problem("The setup token is not correct.", 403);
        if (CheckUsername(request.Username) is { } nameError) return Problem(nameError);
        if (CheckPassword(request.Password) is { } passwordError) return Problem(passwordError);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "Users" IN EXCLUSIVE MODE""");
        if (await db.Users.AnyAsync()) return Problem("Setup is already complete.", 409);
        var user = NewUser(request.Username, request.Password, UserRole.Administrator);
        user.LastLoginAt = user.CreatedAt;
        db.Users.Add(user);
        db.AddAudit(user.Username, "setup.completed", user.Username, ip: http.ClientIp());
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        token.Delete();
        await SignIn(http, user);
        return Results.NoContent();
    }

    private static async Task<IResult> Login(LoginRequest request, BeaconDb db, DirectoryService directory, HttpContext http)
    {
        const string failed = "The username or password is incorrect, or the account is locked.";
        var name = (request.Username ?? "").Replace("\0", "").Trim();
        if (name.Length > 256) name = name[..256];
        var normalized = name.ToLowerInvariant();
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.NormalizedUsername == normalized && u.DirectoryId == null);
        // Always do the hash work, so response time does not reveal which accounts exist.
        var result = Hasher.VerifyHashedPassword(user ?? Nobody, user?.PasswordHash ?? DummyHash, request.Password ?? "");
        var now = DateTimeOffset.UtcNow;
        if (user is null)
        {
            // Local accounts win, so an outage or a mistake in the domain cannot take them over.
            var domain = await directory.SignInAsync(db, name, request.Password ?? "", http.RequestAborted);
            if (domain.User is null)
            {
                db.AddAudit(name, "user.login-failed", detail: domain.Reason, ip: http.ClientIp());
                await db.SaveChangesAsync();
                return Problem(domain.Message ?? failed, 401);
            }
            await db.SaveChangesAsync();
            // The domain counts wrong passwords. This lock is for wrong codes.
            if (domain.User.LockedUntil > now) return Problem(failed, 401);
            return await PasswordAccepted(db, http, domain.User, "Active Directory");
        }
        // Read again and locked, so that guesses made at the same time are counted one after the other, and none gets in after the limit.
        var checkedHash = user.PasswordHash;
        await using var tx = await db.Database.BeginTransactionAsync();
        user = await MfaApi.Lock(db, user.Id);
        if (user is null) return Problem(failed, 401);
        now = DateTimeOffset.UtcNow;
        if (user.PasswordHash != checkedHash) result = PasswordVerificationResult.Failed; // Changed at this moment.
        if (user.Disabled || user.LockedUntil > now || result == PasswordVerificationResult.Failed)
        {
            if (!user.Disabled && !(user.LockedUntil > now)) CountFailure(db, user, http);
            db.AddAudit(name, "user.login-failed", ip: http.ClientIp());
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Problem(failed, 401);
        }
        if (result == PasswordVerificationResult.SuccessRehashNeeded) user.PasswordHash = Hasher.HashPassword(user, request.Password!);
        var accepted = await PasswordAccepted(db, http, user, null);
        await tx.CommitAsync();
        return accepted;
    }

    private static async Task<IResult> PasswordAccepted(BeaconDb db, HttpContext http, User user, string? detail)
    {
        if (MfaApi.Challenge(http, user) is { } challenge)
        {
            // Failures are not forgotten yet, or someone with the password could guess codes without end.
            await db.SaveChangesAsync();
            return Results.Ok(challenge);
        }
        await CompleteLogin(db, http, user, detail);
        return Results.NoContent();
    }

    public static async Task CompleteLogin(BeaconDb db, HttpContext http, User user, string? detail)
    {
        user.FailedLogins = 0;
        user.LockedUntil = null;
        user.LastLoginAt = DateTimeOffset.UtcNow;
        db.AddAudit(user.Username, "user.login", detail: detail, ip: http.ClientIp());
        await db.SaveChangesAsync();
        await SignIn(http, user);
    }

    public static void CountFailure(BeaconDb db, User user, HttpContext http)
    {
        if (++user.FailedLogins < MaxFailedLogins) return;
        user.LockedUntil = DateTimeOffset.UtcNow.AddMinutes(15);
        user.FailedLogins = 0;
        db.AddAudit(user.Username, "user.locked", user.Username, "Too many failed sign-ins", http.ClientIp());
    }

    private static async Task<IResult> ChangePassword(ChangePasswordRequest request, BeaconDb db, HttpContext http)
    {
        var id = Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await db.Users.SingleAsync(u => u.Id == id);
        if (user.DirectoryId is not null) return Problem("Your password belongs to the domain. Change it in Windows.", 409);
        if (Hasher.VerifyHashedPassword(user, user.PasswordHash, request.CurrentPassword ?? "") == PasswordVerificationResult.Failed)
            return Problem("Your current password is not correct.");
        if (CheckPassword(request.NewPassword) is { } error) return Problem(error);
        user.PasswordHash = Hasher.HashPassword(user, request.NewPassword);
        user.SecurityStamp = Guid.NewGuid();
        db.AddAudit(user.Username, "user.password-changed", user.Username, ip: http.ClientIp());
        await db.SaveChangesAsync();
        await SignIn(http, user);
        return Results.NoContent();
    }

    public static async Task SignIn(HttpContext http, User user)
    {
        var db = http.RequestServices.GetRequiredService<BeaconDb>();
        var now = DateTimeOffset.UtcNow;
        await EndSession(db, http); // After a new password or authenticator app, this browser gets a new session.
        await db.Sessions.Where(s => s.ExpiresAt < now).ExecuteDeleteAsync();
        var session = new UserSession { UserId = user.Id, ExpiresAt = now + MaxSession };
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        await http.SignInAsync(Principal(user, session));
    }

    private static async Task EndSession(BeaconDb db, HttpContext http)
    {
        if (Guid.TryParse(http.User.FindFirstValue("session"), out var id)) await db.Sessions.Where(s => s.Id == id).ExecuteDeleteAsync();
    }

    private static ClaimsPrincipal Principal(User user, UserSession session) => new(new ClaimsIdentity(
    [
        new Claim("session", session.Id.ToString()),
        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new Claim(ClaimTypes.Name, user.Username),
        new Claim(ClaimTypes.Role, user.Role.ToString()),
        new Claim("stamp", user.SecurityStamp.ToString()),
        new Claim("directory", user.DirectoryId is null ? "false" : "true"),
    ], CookieAuthenticationDefaults.AuthenticationScheme));

    private static readonly object FullAccess = new();
    public static bool HasFullAccess(AuthorizationHandlerContext context) => context.Resource is HttpContext http && http.Items[FullAccess] is true;

    /// <summary>Runs on every request, so disabling a user or changing a role takes effect immediately.</summary>
    public static async Task ValidateSession(CookieValidatePrincipalContext context)
    {
        var db = context.HttpContext.RequestServices.GetRequiredService<BeaconDb>();
        _ = Guid.TryParse(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id);
        _ = Guid.TryParse(context.Principal?.FindFirstValue("stamp"), out var stamp);
        _ = Guid.TryParse(context.Principal?.FindFirstValue("session"), out var session);
        var now = DateTimeOffset.UtcNow;
        var confirmed = now - DirectoryService.MaxUnconfirmed;
        var user = await db.Users.Where(u => u.Id == id && !u.Disabled && u.SecurityStamp == stamp && db.Sessions.Any(s => s.Id == session && s.UserId == id && s.ExpiresAt > now)
            && (u.DirectoryId == null || u.DirectoryCheckedAt > confirmed)).Select(u => new { u.Role, mfa = u.MfaEnabledAt != null, u.ScopeGroupIds }).SingleOrDefaultAsync();
        if (user is not null)
        {
            // Kept per request rather than in the cookie, so it cannot go stale. Setting up the app replaces the stamp, so a
            // session of someone who has one did sign in with a code.
            context.HttpContext.Items[FullAccess] = user.mfa || !MfaApi.Required(context.HttpContext.RequestServices.GetRequiredService<ServerOptions>(), user.Role);
            if (user.Role != UserRole.Administrator && user.ScopeGroupIds is { } groups)
            {
                var devices = new HashSet<Guid>();
                foreach (var group in await db.Groups.AsNoTracking().Where(g => groups.Contains(g.Id)).ToListAsync())
                    devices.UnionWith(await Targeting.InGroup(db, db.Devices.AsNoTracking(), group).Select(d => d.Id).ToListAsync());
                db.LimitTo([.. devices]);
            }
            return;
        }
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync();
    }

    // ---- Dashboard and devices ----

    private static async Task<IResult> Dashboard(BeaconDb db, ServerOptions options)
    {
        var cutoff = DateTimeOffset.UtcNow - options.OnlineWindow;
        var active = db.Devices.AsNoTracking().Where(d => d.Status == DeviceStatus.Active);
        var total = await active.CountAsync();
        var week = DateTimeOffset.UtcNow.AddDays(-7);
        var online = await active.CountAsync(d => d.LastSeenAt > cutoff);
        var missing = await PatchApi.MissingSecurity(db, active).Select(d => d.Id).ToHashSetAsync();
        // One mark per device. Beyond this many the picture stops being readable, so the console leaves it out.
        var fleet = total > 3000 ? [] : await active.OrderBy(d => d.Hostname)
            .Select(d => new { d.Id, d.Hostname, online = d.LastSeenAt > cutoff, restart = d.RestartPending, lowDisk = d.LowestDiskFreePercent < 10 }).ToListAsync();
        return Results.Ok(new
        {
            total,
            online,
            offline = total - online,
            pending = await db.Devices.CountAsync(d => d.Status == DeviceStatus.Pending),
            missingAgents = db.Limited ? null : await DirectoryApi.MissingCount(db),
            failedActions = await db.JobDevices.CountAsync(t => t.Status == JobDeviceStatus.Failed && t.FinishedAt > week
                && db.Jobs.Any(j => j.Id == t.JobId && j.Kind == JobKind.Action)),
            failedInstalls = await db.JobDevices.CountAsync(t => t.Status == JobDeviceStatus.Failed && t.FinishedAt > week
                && db.Jobs.Any(j => j.Id == t.JobId && j.Kind == JobKind.Deployment)),
            appRequests = await db.PortalRequests.CountAsync(r => r.State == PortalRequestState.Waiting),
            jobApprovals = await JobService.AwaitingApproval(db, DateTimeOffset.UtcNow).CountAsync(),
            missingSecurity = missing.Count,
            fleet = fleet.Select(d => new { d.Id, d.Hostname, d.online, d.restart, d.lowDisk, unpatched = missing.Contains(d.Id) }),
            restartPending = await active.CountAsync(d => d.RestartPending),
            lowDisk = await active.CountAsync(d => d.LowestDiskFreePercent < 10),
            operatingSystems = await active.GroupBy(d => d.OsName ?? "Unknown")
                .Select(g => new { name = g.Key, count = g.Count() }).OrderByDescending(g => g.count).ThenBy(g => g.name).ToListAsync(),
            agentVersions = await active.GroupBy(d => d.AgentVersion)
                .Select(g => new { name = g.Key, count = g.Count() }).OrderByDescending(g => g.count).ThenBy(g => g.name).ToListAsync(),
            activity = await db.Audit.AsNoTracking().Where(a => a.Action.StartsWith("device.") && !db.Limited)
                .OrderByDescending(a => a.Id).Take(8).Select(a => new { a.Id, a.At, a.Action, a.Target, a.Actor }).ToListAsync(),
        });
    }

    private static async Task<IResult> ListDevices(BeaconDb db, ServerOptions options, string? search, string? status, int page = 1)
    {
        const int size = 50;
        var cutoff = DateTimeOffset.UtcNow - options.OnlineWindow;
        var query = db.Devices.AsNoTracking();
        query = status switch
        {
            "online" => query.Where(d => d.Status == DeviceStatus.Active && d.LastSeenAt > cutoff),
            "offline" => query.Where(d => d.Status == DeviceStatus.Active && (d.LastSeenAt == null || d.LastSeenAt <= cutoff)),
            "pending" => query.Where(d => d.Status == DeviceStatus.Pending),
            "revoked" => query.Where(d => d.Status == DeviceStatus.Revoked),
            "lowdisk" => query.Where(d => d.Status == DeviceStatus.Active && d.LowestDiskFreePercent < 10),
            "unpatched" => PatchApi.MissingSecurity(db, query.Where(d => d.Status == DeviceStatus.Active)),
            "restart" => query.Where(d => d.Status == DeviceStatus.Active && d.RestartPending),
            _ => query,
        };
        if (Like(search) is { } like)
        {
            var term = search!.Replace("\0", "").Trim();
            query = query.Where(d => EF.Functions.ILike(d.Hostname, like, "\\") || EF.Functions.ILike(d.LoggedOnUser!, like, "\\")
                || EF.Functions.ILike(d.SerialNumber!, like, "\\") || EF.Functions.ILike(d.LastIp!, like, "\\")
                || EF.Functions.ILike(d.OsName!, like, "\\") || d.Tags.Contains(term));
        }
        var total = await query.CountAsync();
        var items = await query.OrderBy(d => d.Hostname).ThenBy(d => d.Id).Skip((Math.Clamp(page, 1, 100_000) - 1) * size).Take(size)
            .Select(d => new
            {
                d.Id, d.Hostname, d.Status, online = d.LastSeenAt > cutoff, d.LastSeenAt, d.Platform, d.OsName, d.OsVersion,
                d.LoggedOnUser, d.LastIp, d.Tags, d.AgentVersion, d.LowestDiskFreePercent,
                duplicate = d.HardwareId != null && db.Devices.Any(o => o.Id != d.Id && o.HardwareId == d.HardwareId && o.Status != DeviceStatus.Revoked),
            }).ToListAsync();
        return Results.Ok(new { total, page, pageSize = size, items });
    }

    private static async Task<IResult> GetDevice(Guid id, BeaconDb db, ServerOptions options)
    {
        var d = await db.Devices.AsNoTracking().Include(x => x.Software.OrderBy(s => s.Name)).SingleOrDefaultAsync(x => x.Id == id);
        if (d is null) return Results.NotFound();
        var duplicates = d.HardwareId is null ? [] : await db.Devices.AsNoTracking()
            .Where(o => o.Id != id && o.HardwareId == d.HardwareId && o.Status != DeviceStatus.Revoked)
            .OrderBy(o => o.EnrolledAt).Select(o => new { o.Id, o.Hostname, o.EnrolledAt, o.LastSeenAt }).ToListAsync();
        var directory = await db.DirectoryComputers.AsNoTracking().Where(c => c.Name.ToLower() == d.Hostname.ToLower() && c.Domain == (d.Domain ?? "").ToLower())
            .Select(c => new { c.Name, c.Container, c.Enabled, c.LastLogonAt, c.Groups }).FirstOrDefaultAsync();
        return Results.Ok(new
        {
            directory, d.Id, d.Hostname, d.Platform, d.Status, online = d.LastSeenAt > DateTimeOffset.UtcNow - options.OnlineWindow, d.LastSeenAt, d.EnrolledAt,
            d.EnrolledWith, d.BootTime, d.LastIp, d.LoggedOnUser, d.OsName, d.OsVersion, d.OsBuild, d.Architecture, d.Domain,
            d.Manufacturer, d.Model, d.SerialNumber, d.HardwareId, d.AgentVersion, d.AgentUpdateError, d.AgentUpdateVersion, d.Tags, d.InventoryAt, duplicates,
            inventory = d.InventoryJson is null ? null : JsonSerializer.Deserialize<Inventory>(d.InventoryJson, JsonSerializerOptions.Web),
            software = d.Software.Select(s => new { s.Name, s.Version, s.Publisher, s.InstallDate }),
        });
    }

    private static async Task<IResult> ApproveDevice(Guid id, BeaconDb db, HttpContext http)
    {
        var device = await db.Devices.FindAsync(id);
        if (device is null) return Results.NotFound();
        if (device.Status != DeviceStatus.Pending) return Problem("Only pending devices can be approved.", 409);
        device.Status = DeviceStatus.Active;
        db.AddAudit(http.Actor(), "device.approved", device.Hostname, ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> ApproveDevices(ApproveRequest request, BeaconDb db, HttpContext http)
    {
        if (request.Ids is not { Count: > 0 and <= 500 }) return Problem("Choose between 1 and 500 devices.");
        var devices = await db.Devices.Where(d => request.Ids.Contains(d.Id) && d.Status == DeviceStatus.Pending).ToListAsync();
        foreach (var device in devices)
        {
            device.Status = DeviceStatus.Active;
            db.AddAudit(http.Actor(), "device.approved", device.Hostname, ip: http.ClientIp());
        }
        await db.SaveChangesAsync();
        return Results.Ok(new { approved = devices.Count });
    }

    /// <summary>
    /// After re-imaging, the same PC enrolls as a new device. Merging gives the older record the new identity, so its history
    /// continues. A person decides, because the hardware ID is only what the device claims.
    /// </summary>
    private static async Task<IResult> MergeDevice(Guid id, MergeRequest request, BeaconDb db, HttpContext http)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var newer = await db.Devices.FindAsync(id);
        var older = await db.Devices.FindAsync(request.IntoId);
        if (newer is null || older is null) return Results.NotFound();
        if (newer.Id == older.Id || newer.HardwareId is null || newer.HardwareId != older.HardwareId)
            return Problem("Only records with the same hardware ID can be merged.", 409);
        if (newer.Status == DeviceStatus.Revoked || older.Status == DeviceStatus.Revoked) return Problem("A revoked device cannot be merged.", 409);
        if (newer.EnrolledAt <= older.EnrolledAt) return Problem("Merge the newer record into the older one.", 409);

        // Certificates are unique in the database, so the newer record has to go first.
        db.Devices.Remove(newer);
        await db.SaveChangesAsync();
        var oldName = older.Hostname;
        older.CertThumbprint = newer.CertThumbprint;
        older.NextCertThumbprint = newer.NextCertThumbprint;
        older.Status = DeviceStatus.Active;
        older.Hostname = newer.Hostname;
        older.Platform = newer.Platform;
        older.AgentVersion = newer.AgentVersion;
        older.EnrolledWith = newer.EnrolledWith;
        older.LastSeenAt = newer.LastSeenAt;
        older.LastIp = newer.LastIp;
        older.BootTime = newer.BootTime;
        older.LoggedOnUser = newer.LoggedOnUser;
        older.Tags = CleanTags([.. older.Tags, .. newer.Tags]);
        older.Domain = newer.Domain;
        // A re-imaged PC has lost its software, so deployments that also cover later devices start over on it.
        var now = DateTimeOffset.UtcNow;
        await db.JobDevices.Where(t => t.DeviceId == older.Id && db.Jobs.Any(j => j.Id == t.JobId && j.TargetJson != null && j.EndedAt == null && j.ExpiresAt > now)).ExecuteDeleteAsync();
        await db.DevicePatches.Where(p => p.DeviceId == older.Id).ExecuteDeleteAsync();
        (older.PatchScanAt, older.RestartPending, older.PatchError) = (null, false, null);
        older.ImagedAt = newer.EnrolledAt;
        older.InventoryHash = null; // The next check-in sends the re-imaged PC's inventory.
        db.AddAudit(http.Actor(), "device.merged", older.Hostname, $"Re-imaged PC, previously {oldName}", http.ClientIp());
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> SetTags(Guid id, TagsRequest request, BeaconDb db, HttpContext http)
    {
        var device = await db.Devices.FindAsync(id);
        if (device is null) return Results.NotFound();
        device.Tags = CleanTags(request.Tags);
        db.AddAudit(http.Actor(), "device.tags-changed", device.Hostname, string.Join(", ", device.Tags), http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> RevokeDevice(Guid id, BeaconDb db, HttpContext http)
    {
        var device = await db.Devices.FindAsync(id);
        if (device is null) return Results.NotFound();
        device.Status = DeviceStatus.Revoked;
        db.AddAudit(http.Actor(), "device.revoked", device.Hostname, ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteDevice(Guid id, BeaconDb db, HttpContext http)
    {
        var device = await db.Devices.FindAsync(id);
        if (device is null) return Results.NotFound();
        db.Devices.Remove(device);
        db.AddAudit(http.Actor(), "device.deleted", device.Hostname, ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    // ---- Enrollment keys ----

    private static async Task<IResult> ListKeys(BeaconDb db) => Results.Ok(await db.EnrollmentKeys.AsNoTracking()
        .OrderByDescending(k => k.CreatedAt)
        .Select(k => new { k.Id, k.Name, k.MaxUses, k.UseCount, k.RequireApproval, k.ApproveFromDirectory, k.Tags, k.CreatedAt, k.CreatedBy, k.ExpiresAt, k.RevokedAt })
        .ToListAsync());

    private static async Task<IResult> CreateKey(CreateKeyRequest request, BeaconDb db, ServerOptions options, CertificateAuthority ca, HttpContext http)
    {
        var (error, config) = await AddKey(request, db, options, ca, http);
        return error ?? Results.Ok(config);
    }

    public static async Task<(IResult? Error, AgentConfig? Config)> AddKey(CreateKeyRequest request, BeaconDb db, ServerOptions options,
        CertificateAuthority ca, HttpContext http, string? purpose = null)
    {
        var name = request.Name?.Replace("\0", "").Trim() ?? "";
        if (name.Length is 0 or > 100) return (Problem("Enter a name of up to 100 characters."), null);
        if (!request.Continuous && request.MaxUses is < 1 or > 10_000) return (Problem("The device limit must be between 1 and 10,000."), null);
        if (!request.Continuous && request.ValidDays is < 1 or > 365) return (Problem("The key must be valid for between 1 and 365 days."), null);
        if (request.ApproveFromDirectory && !(request.RequireApproval && await db.Directory.AnyAsync()))
            return (Problem("Approval through Active Directory needs a connected domain and required approval."), null);
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = DateTimeOffset.UtcNow;
        db.EnrollmentKeys.Add(new EnrollmentKey
        {
            Name = name, KeyHash = AgentApi.HashKey(secret), MaxUses = request.Continuous ? null : request.MaxUses, RequireApproval = request.RequireApproval, ApproveFromDirectory = request.ApproveFromDirectory,
            Tags = CleanTags(request.Tags), CreatedAt = now, ExpiresAt = request.Continuous ? null : now.AddDays(request.ValidDays), CreatedBy = http.Actor(),
        });
        db.AddAudit(http.Actor(), "enrollment-key.created", name, $"{(request.Continuous ? "continuous" : $"{request.MaxUses} devices, {request.ValidDays} days")}{(request.RequireApproval ? "" : ", no approval")}{(purpose is null ? "" : ", " + purpose)}", http.ClientIp());
        await db.SaveChangesAsync();
        return (null, new AgentConfig { ServerUrl = options.AgentUrl, ServerCaPem = ca.CaPem, EnrollmentKey = secret });
    }

    private static async Task<IResult> RevokeKey(Guid id, BeaconDb db, HttpContext http)
    {
        var key = await db.EnrollmentKeys.FindAsync(id);
        if (key is null) return Results.NotFound();
        key.RevokedAt ??= DateTimeOffset.UtcNow;
        db.AddAudit(http.Actor(), "enrollment-key.revoked", key.Name, ip: http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    // ---- Users ----

    private static async Task<IResult> CreateUser(CreateUserRequest request, BeaconDb db, HttpContext http)
    {
        if (CheckUsername(request.Username) is { } nameError) return Problem(nameError);
        if (CheckPassword(request.Password) is { } passwordError) return Problem(passwordError);
        if (!Enum.IsDefined(request.Role)) return Problem("Unknown role.");
        if (await CheckScope(db, request.Role, request.ScopeGroupIds) is { } scopeError) return Problem(scopeError);
        var user = NewUser(request.Username, request.Password, request.Role);
        user.ScopeGroupIds = request.Role == UserRole.Administrator ? null : request.ScopeGroupIds;
        if (await db.Users.AnyAsync(u => u.NormalizedUsername == user.NormalizedUsername)) return Problem("That username is already in use.", 409);
        db.Users.Add(user);
        db.AddAudit(http.Actor(), "user.created", user.Username, user.Role + await DescribeScope(db, user), http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> UpdateUser(Guid id, UpdateUserRequest request, BeaconDb db, HttpContext http)
    {
        // Self-changes are blocked so that an administrator always remains.
        if (id.ToString() == http.User.FindFirstValue(ClaimTypes.NameIdentifier))
            return Problem("You cannot change your own access. Ask another administrator.", 409);
        var user = await db.Users.FindAsync(id);
        if (user is null) return Results.NotFound();
        if (!Enum.IsDefined(request.Role)) return Problem("Unknown role.");
        if (user.DirectoryId is not null && (request.Role != user.Role || !string.IsNullOrEmpty(request.NewPassword)))
            return Problem("This person's role and password come from the domain.", 409);
        if ((request.Disabled || request.Role != UserRole.Administrator) && user.DirectoryId is null && !await HasOtherLocalAdmin(db, id))
            return Problem("This is the last local administrator, which you need if the domain is unavailable.", 409);
        if (await CheckScope(db, request.Role, request.ScopeGroupIds) is { } scopeError) return Problem(scopeError);
        if (!string.IsNullOrEmpty(request.NewPassword))
        {
            if (CheckPassword(request.NewPassword) is { } error) return Problem(error);
            user.PasswordHash = Hasher.HashPassword(user, request.NewPassword);
            user.LockedUntil = null;
            user.FailedLogins = 0;
        }
        user.Role = request.Role;
        user.ScopeGroupIds = request.Role == UserRole.Administrator ? null : request.ScopeGroupIds;
        user.Disabled = request.Disabled;
        user.SecurityStamp = Guid.NewGuid();
        db.AddAudit(http.Actor(), "user.updated", user.Username,
            $"{user.Role}{await DescribeScope(db, user)}{(user.Disabled ? ", disabled" : "")}{(string.IsNullOrEmpty(request.NewPassword) ? "" : ", password reset")}", http.ClientIp());
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<string?> CheckScope(BeaconDb db, UserRole role, List<Guid>? groups) =>
        role == UserRole.Administrator || groups is null ? null : groups.Count is 0 or > 50 ? "Choose between 1 and 50 groups, or all devices."
        : await db.Groups.CountAsync(g => groups.Contains(g.Id)) != groups.Distinct().Count() ? "One of these groups no longer exists." : null;

    private static async Task<string> DescribeScope(BeaconDb db, User user) => user.ScopeGroupIds is not { } ids ? ""
        : ", only for " + string.Join(", ", await db.Groups.Where(g => ids.Contains(g.Id)).OrderBy(g => g.Name).Select(g => g.Name).ToListAsync());

    // ---- Helpers ----

    /// <summary>For things that reach beyond a few groups. People who are limited to some groups cannot use them, whatever their role.</summary>
    public static RouteHandlerBuilder ForAllDevices(this RouteHandlerBuilder route) => route.AddEndpointFilter(async (context, next) =>
        context.HttpContext.RequestServices.GetRequiredService<BeaconDb>().Limited ? Problem("Your account is limited to some groups, and this affects other devices too.", 403) : await next(context));

    /// <summary>One local administrator must always remain, for when the domain cannot be reached.</summary>
    public static Task<bool> HasOtherLocalAdmin(BeaconDb db, Guid? except) =>
        db.Users.AnyAsync(u => u.Id != except && u.DirectoryId == null && !u.Disabled && u.Role == UserRole.Administrator);

    /// <summary>A "contains" pattern for typed text, or null when nothing was typed.</summary>
    public static string? Like(string? search) => search?.Replace("\0", "").Trim() is { Length: > 0 } term
        ? "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%" : null;

    private static User NewUser(string username, string password, UserRole role)
    {
        var user = new User
        {
            Username = username.Trim(), NormalizedUsername = username.Trim().ToLowerInvariant(), Role = role, CreatedAt = DateTimeOffset.UtcNow,
        };
        user.PasswordHash = Hasher.HashPassword(user, password);
        return user;
    }

    private static string? CheckUsername(string? name) =>
        name?.Trim() is { Length: >= 2 and <= 64 } n && n.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '@')
            ? null : "Usernames need 2 to 64 letters, digits, or . - _ @ characters.";

    private static string? CheckPassword(string? password) =>
        password is { Length: >= 12 and <= 256 } ? null : "Passwords need 12 to 256 characters.";

    private static List<string> CleanTags(List<string>? tags) =>
        [.. (tags ?? []).Select(t => t.Replace("\0", "").Trim()).Where(t => t.Length is > 0 and <= 50).Distinct(StringComparer.OrdinalIgnoreCase).Take(20)];

    public static IResult Problem(string message, int status = 400) => Results.Json(new { error = message }, statusCode: status);

    public static string Actor(this HttpContext http) => http.User.Identity?.Name ?? "unknown";

    public static string? ClientIp(this HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress;
        return (ip is { IsIPv4MappedToIPv6: true } ? ip.MapToIPv4() : ip)?.ToString();
    }
}
