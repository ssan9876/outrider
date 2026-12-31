using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Beacon.Server.Data;
using Beacon.Server.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Beacon.Server.Api;

public sealed record LoginCodeRequest(string Ticket, string Code, bool Remember = false);
public sealed record MfaConfirmRequest(string Ticket, string Code);
public sealed record MfaCodeRequest(string Code);

/// <summary>Signing in with an authenticator app as the second step.</summary>
public static class MfaApi
{
    private const string BrowserCookie = "__Host-beacon-browser";
    private const int RecoveryCodes = 10;
    private const string WrongCode = "That code is not correct, or it was used already. Wait for the next code and try again.";
    private const string Expired = "This sign-in took too long. Start again.";

    /// <param name="session">Open to anyone signed in, also before they have set up their app.</param>
    public static void Map(RouteGroupBuilder open, RouteGroupBuilder session, RouteGroupBuilder admin)
    {
        open.MapPost("/auth/login/code", LoginCode).RequireRateLimiting("login");
        session.MapPost("/auth/mfa/start", Start).RequireRateLimiting("login");
        session.MapPost("/auth/mfa/confirm", Confirm).RequireRateLimiting("login");
        session.MapPost("/auth/mfa/recovery-codes", NewRecoveryCodes).RequireRateLimiting("login");
        session.MapPost("/auth/mfa/remove", Remove).RequireRateLimiting("login");
        admin.MapPost("/users/{id:guid}/reset-mfa", Reset);
    }

    public static bool Required(ServerOptions options, UserRole role) => options.RequireMfa && role != UserRole.Viewer;

    // ---- Signing in ----

    /// <summary>The first step was right. Returns a ticket for the second one, or null if this browser is remembered.</summary>
    public static object? Challenge(HttpContext http, User user)
    {
        if (user.MfaEnabledAt is null || Open(http, "browser", http.Request.Cookies[BrowserCookie]) == Identity(user)) return null;
        return new { next = "code", ticket = Protector(http, "login").Protect(Identity(user), TimeSpan.FromMinutes(5)) };
    }

    private static async Task<IResult> LoginCode(LoginCodeRequest request, BeaconDb db, HttpContext http)
    {
        if (Open(http, "login", request.Ticket) is not { } identity || !Guid.TryParse(identity.Split('|')[0], out var id)) return AdminApi.Problem(Expired, 401);
        await using var tx = await db.Database.BeginTransactionAsync();
        var user = await Lock(db, id);
        // A changed password or role, or a blocked account, also ends sign-ins that are halfway.
        if (user is null || user.Disabled || user.MfaEnabledAt is null || Identity(user) != identity) return AdminApi.Problem(Expired, 401);
        if (!Check(db, http, user, request.Code)) return await Refused(db, tx, user, 401);
        if (request.Remember)
        {
            var life = TimeSpan.FromDays(30);
            http.Response.Cookies.Append(BrowserCookie, Protector(http, "browser").Protect(Identity(user), life),
                new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = life });
        }
        await AdminApi.CompleteLogin(db, http, user, request.Remember ? "With a code, browser remembered" : "With a code");
        await tx.CommitAsync();
        return Results.NoContent();
    }

    // ---- The person's own settings ----

    private static async Task<IResult> Start(BeaconDb db, HttpContext http)
    {
        var user = await Me(db, http);
        if (user.MfaEnabledAt is not null) return AdminApi.Problem("An authenticator app is already set up. Remove it first.", 409);
        var secret = Totp.Base32(Totp.NewSecret());
        // Nothing is saved until a code proves that the app has the secret.
        var ticket = Protector(http, "setup").Protect($"{Identity(user)}|{secret}", TimeSpan.FromMinutes(15));
        var label = Uri.EscapeDataString($"Outrider:{user.Username}");
        return Results.Ok(new { ticket, secret, uri = $"otpauth://totp/{label}?secret={secret}&issuer=Outrider" });
    }

    private static async Task<IResult> Confirm(MfaConfirmRequest request, BeaconDb db, HttpContext http)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var user = (await Lock(db, http.UserId()))!;
        if (user.MfaEnabledAt is not null) return AdminApi.Problem("An authenticator app is already set up. Remove it first.", 409);
        if (Open(http, "setup", request.Ticket) is not { } text || !text.StartsWith(Identity(user) + "|", StringComparison.Ordinal))
            return AdminApi.Problem("This took too long. Start again.", 409);
        var secret = text[(text.LastIndexOf('|') + 1)..];
        if (Totp.Match(Totp.FromBase32(secret), Digits(request.Code), DateTimeOffset.UtcNow, 0) is not { } step)
            return AdminApi.Problem("That code is not correct. Check that your phone shows the right time, then try the next code.");
        user.MfaSecret = Secrets(http).Protect(secret);
        user.MfaEnabledAt = DateTimeOffset.UtcNow;
        user.MfaLastStep = step;
        user.SecurityStamp = Guid.NewGuid(); // Ends sessions that signed in without a code.
        var codes = SetRecoveryCodes(user);
        db.AddAudit(user.Username, "user.mfa-enabled", user.Username, ip: http.ClientIp());
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await AdminApi.SignIn(http, user);
        return Results.Ok(new { codes });
    }

    private static Task<IResult> NewRecoveryCodes(MfaCodeRequest request, BeaconDb db, HttpContext http) => WithCode(request, db, http, user =>
    {
        db.AddAudit(user.Username, "user.recovery-codes", user.Username, ip: http.ClientIp());
        return Results.Ok(new { codes = SetRecoveryCodes(user) });
    });

    private static Task<IResult> Remove(MfaCodeRequest request, BeaconDb db, HttpContext http) => WithCode(request, db, http, user =>
    {
        Clear(user);
        db.AddAudit(user.Username, "user.mfa-removed", user.Username, ip: http.ClientIp());
        return Results.NoContent();
    });

    /// <summary>A session alone is not enough to change how someone signs in: it also takes a current code.</summary>
    private static async Task<IResult> WithCode(MfaCodeRequest request, BeaconDb db, HttpContext http, Func<User, IResult> change)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var user = (await Lock(db, http.UserId()))!;
        if (user.MfaEnabledAt is null) return AdminApi.Problem("No authenticator app is set up.", 409);
        if (!Check(db, http, user, request.Code)) return await Refused(db, tx, user, 400);
        user.FailedLogins = 0;
        var result = change(user);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await AdminApi.SignIn(http, user);
        return result;
    }

    // ---- When someone loses their phone ----

    private static async Task<IResult> Reset(Guid id, BeaconDb db, HttpContext http)
    {
        if (id == http.UserId()) return AdminApi.Problem("Use your account page to change your own authenticator app.", 409);
        await using var tx = await db.Database.BeginTransactionAsync();
        if (await Lock(db, id) is not { } user) return Results.NotFound();
        if (user.MfaEnabledAt is null) return AdminApi.Problem("No authenticator app is set up.", 409);
        Clear(user);
        db.AddAudit(http.Actor(), "user.mfa-reset", user.Username, ip: http.ClientIp());
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Results.NoContent();
    }

    /// <summary>"beacon-server reset-mfa NAME", for when nobody is left who can sign in. Whoever can read the server's settings owns the database anyway.</summary>
    public static async Task<int> ResetFromServer(string[] args)
    {
        if (args.Length != 2) { Console.Error.WriteLine("Usage: beacon-server reset-mfa <username>"); return 2; }
        await using var db = new BeaconDb(new DbContextOptionsBuilder<BeaconDb>().UseNpgsql(ServerApp.ReadOptions().Database).Options);
        var name = args[1].Trim().ToLowerInvariant();
        if (await db.Users.SingleOrDefaultAsync(u => u.NormalizedUsername == name) is not { } user) { Console.Error.WriteLine($"There is no user named {args[1]}."); return 1; }
        Clear(user);
        user.FailedLogins = 0;
        user.LockedUntil = null;
        db.AddAudit("Server command", "user.mfa-reset", user.Username);
        await db.SaveChangesAsync();
        Console.WriteLine($"{user.Username} can now sign in with just the password, and will be asked to set up an authenticator app again if their role needs one.");
        return 0;
    }

    // ---- Helpers ----

    private static void Clear(User user)
    {
        (user.MfaSecret, user.MfaEnabledAt, user.MfaLastStep, user.RecoveryCodeHashes) = (null, null, 0, []);
        user.SecurityStamp = Guid.NewGuid();
    }

    private static List<string> SetRecoveryCodes(User user)
    {
        var codes = Enumerable.Range(0, RecoveryCodes).Select(_ => string.Join('-', Totp.Base32(RandomNumberGenerator.GetBytes(10)).Chunk(4).Select(c => new string(c)))).ToList();
        user.RecoveryCodeHashes = [.. codes.Select(Hash)];
        return codes;
    }

    /// <summary>Accepts a code from the app or a recovery code, each only once. The caller holds the row lock, so two requests cannot use the same one.</summary>
    private static bool Check(BeaconDb db, HttpContext http, User user, string? given)
    {
        if (user.LockedUntil > DateTimeOffset.UtcNow) return false;
        var digits = Digits(given);
        if (digits.Length == 6)
        {
            try
            {
                if (Totp.Match(Totp.FromBase32(Secrets(http).Unprotect(user.MfaSecret!)), digits, DateTimeOffset.UtcNow, user.MfaLastStep) is { } step)
                {
                    user.MfaLastStep = step;
                    return true;
                }
            }
            catch (CryptographicException e)
            {
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MfaApi))
                    .LogError(e, "The authenticator secret of {User} cannot be read. Were the session keys in the data folder lost? Use \"beacon-server reset-mfa\"", user.Username);
            }
        }
        else if (user.RecoveryCodeHashes.Remove(Hash(given ?? "")))
        {
            // A new list, so that the change is noticed and saved.
            user.RecoveryCodeHashes = [.. user.RecoveryCodeHashes];
            db.AddAudit(user.Username, "user.recovery-code-used", user.Username, $"{user.RecoveryCodeHashes.Count} left", http.ClientIp());
            return true;
        }
        AdminApi.CountFailure(db, user, http);
        db.AddAudit(user.Username, "user.mfa-failed", user.Username, ip: http.ClientIp());
        return false;
    }

    private static async Task<IResult> Refused(BeaconDb db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, User user, int status)
    {
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return AdminApi.Problem(user.LockedUntil > DateTimeOffset.UtcNow ? "Too many wrong codes. Wait 15 minutes, then sign in again." : WrongCode, status);
    }

    /// <summary>The caller must not have read the user before with the same context, or it would get the old values.</summary>
    internal static Task<User?> Lock(BeaconDb db, Guid id) => db.Users.FromSql($"""SELECT * FROM "Users" WHERE "Id" = {id} FOR UPDATE""").SingleOrDefaultAsync();
    private static Task<User> Me(BeaconDb db, HttpContext http) => db.Users.SingleAsync(u => u.Id == http.UserId());
    private static string Identity(User user) => $"{user.Id}|{user.SecurityStamp}";
    private static string Digits(string? code) => new([.. (code ?? "").Where(c => !char.IsWhiteSpace(c))]);
    private static string Hash(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(new string([.. code.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit)]))));

    private static IDataProtector Secrets(HttpContext http) => http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("Beacon.Mfa.Secret");
    private static ITimeLimitedDataProtector Protector(HttpContext http, string purpose) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("Beacon.Mfa", purpose).ToTimeLimitedDataProtector();

    private static string? Open(HttpContext http, string purpose, string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try { return Protector(http, purpose).Unprotect(value); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }

    public static Guid UserId(this HttpContext http) => Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
