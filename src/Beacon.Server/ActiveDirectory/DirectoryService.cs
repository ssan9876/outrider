using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Beacon.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Novell.Directory.Ldap;

namespace Beacon.Server.ActiveDirectory;

public sealed record DirectoryRequest(string Server, string CertificateThumbprint, string Account, string? Password,
    string? AdminGroup, string? OperatorGroup, string? ViewerGroup, int SyncMinutes);

public sealed record DirectorySignIn(User? User, string? Reason = null, string? Message = null);

/// <summary>Sign-in, computer sync and automatic approval, all based on Active Directory.</summary>
public sealed class DirectoryService(IServiceScopeFactory scopes, IDataProtectionProvider protection, ILogger<DirectoryService> log) : BackgroundService
{
    private const int MaxFailedLogins = 5;
    /// <summary>How long a session may continue when the domain can no longer confirm the person's access.</summary>
    public static readonly TimeSpan MaxUnconfirmed = TimeSpan.FromHours(8);
    private readonly IDataProtector _protector = protection.CreateProtector("Beacon.Directory.Password");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, (int Count, DateTimeOffset LockedUntil)> _failures = new();

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var usersDue = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<BeaconDb>();
                if (await db.Directory.AsNoTracking().SingleOrDefaultAsync(stop) is not { } settings) continue;
                var now = DateTimeOffset.UtcNow;
                if (now >= (settings.LastAttemptAt ?? DateTimeOffset.MinValue).AddMinutes(settings.LastError is null ? settings.SyncMinutes : 5)) await SyncAsync(stop);
                if (now >= usersDue)
                {
                    usersDue = now.AddMinutes(5);
                    await RefreshUsersAsync(stop);
                }
                await ApprovePendingAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning("Active Directory: {Message}", e.Message); }
        } while (await timer.WaitForNextTickAsync(stop).AsTask().ContinueWith(t => t.IsCompletedSuccessfully && t.Result, TaskScheduler.Default));
    }

    private Task<DirectoryClient> OpenAsync(DirectorySettings settings, CancellationToken cancel)
    {
        string password;
        try { password = _protector.Unprotect(settings.ProtectedPassword); }
        catch (CryptographicException e) { throw new DirectoryException("The stored password cannot be read. Enter it again in the directory settings.", e); }
        return DirectoryClient.OpenAsync(DirectoryEndpoint.From(settings), settings.Account, password, cancel);
    }

    // ---- Setup ----

    /// <summary>Checks everything against the real domain and only then saves it. Returns a warning, if any.</summary>
    public async Task<string?> ConnectAsync(BeaconDb db, DirectoryRequest request, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            var existing = await db.Directory.SingleOrDefaultAsync(cancel);
            var server = request.Server.Trim();
            using var certificate = await DirectoryClient.FetchCertificateAsync(server, cancel);
            var thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            if (!thumbprint.Equals(request.CertificateThumbprint, StringComparison.OrdinalIgnoreCase))
                throw new DirectoryException("The server now presents a different certificate. Check it again.");

            var protectedPassword = string.IsNullOrEmpty(request.Password) ? null : _protector.Protect(request.Password);
            if (protectedPassword is null)
            {
                // Otherwise the stored password could be sent to a server of someone's choosing.
                if (existing is null || !existing.Server.Equals(server, StringComparison.OrdinalIgnoreCase) || existing.Account != request.Account.Trim()
                    || !DirectoryEndpoint.From(existing).Trusts(certificate))
                    throw new DirectoryException("Enter the account's password.");
                protectedPassword = existing.ProtectedPassword;
            }
            var settings = new DirectorySettings
            {
                Server = server, Account = request.Account.Trim(), ProtectedPassword = protectedPassword, SyncMinutes = request.SyncMinutes,
                CertificateThumbprint = thumbprint, CertificateExpiresAt = certificate.NotAfter.ToUniversalTime(),
                CertificateName = certificate.MatchesHostname(server) ? server : certificate.GetNameInfo(X509NameType.DnsName, false),
            };
            using var client = await OpenAsync(settings, cancel);
            settings.Domain = client.Root.Domain;
            settings.NetbiosName = await client.NetbiosNameAsync(cancel);
            (settings.AdminGroup, settings.AdminGroupSid) = await Group(client, request.AdminGroup, cancel);
            (settings.OperatorGroup, settings.OperatorGroupSid) = await Group(client, request.OperatorGroup, cancel);
            (settings.ViewerGroup, settings.ViewerGroupSid) = await Group(client, request.ViewerGroup, cancel);
            if (DirectoryEndpoint.Authorities(certificate, await client.PublishedAuthoritiesAsync(cancel)) is { Count: > 0 } authorities)
                settings.TrustedCaPem = string.Join('\n', authorities.Select(a => a.ExportCertificatePem()));
            var account = await client.FindUserAsync(settings.Account, settings.NetbiosName, cancel);
            var privileged = account is not null && (await client.SearchAsync($"(&(sAMAccountName={DirectoryClient.Escape(DirectoryClient.Text(account, "sAMAccountName")!)})(adminCount=1))", ["objectGUID"], cancel)).Count > 0;

            await using var tx = await db.Database.BeginTransactionAsync(cancel);
            if (existing is not null)
            {
                if (existing.Domain != settings.Domain) await Forget(db, cancel);
                db.Directory.Remove(existing);
                await db.SaveChangesAsync(cancel);
            }
            db.Directory.Add(settings);
            await db.SaveChangesAsync(cancel);
            await tx.CommitAsync(cancel);
            return privileged ? "This account has administrator rights in the domain, or once had them. Outrider only reads, so use an ordinary account instead." : null;
        }
        finally { _gate.Release(); }
    }

    private static async Task<(string?, string?)> Group(DirectoryClient client, string? name, CancellationToken cancel)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) return (null, null);
        if (name.Split('\\') is [_, var plain]) name = plain;
        var group = await client.FindGroupAsync(name, cancel) ?? throw new DirectoryException($"The domain has no group named {name}.");
        return (DirectoryClient.Text(group, "sAMAccountName"), DirectoryClient.Sid(group.Get("objectSid").ByteValue));
    }

    public async Task DisconnectAsync(BeaconDb db, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancel);
            await Forget(db, cancel);
            await db.Directory.ExecuteDeleteAsync(cancel);
            await tx.CommitAsync(cancel);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Removing the user records also ends those people's sessions.</summary>
    private static async Task Forget(BeaconDb db, CancellationToken cancel)
    {
        await db.DirectoryComputers.ExecuteDeleteAsync(cancel);
        await db.Users.Where(u => u.DirectoryId != null).ExecuteDeleteAsync(cancel);
    }

    // ---- Sign-in ----

    /// <summary>
    /// Checks the person's role first and the password second. Passwords of people without an Outrider role are never tried,
    /// so this page cannot be used to guess passwords or lock accounts across the whole domain.
    /// </summary>
    public async Task<DirectorySignIn> SignInAsync(BeaconDb db, string typed, string password, CancellationToken cancel)
    {
        if (await db.Directory.AsNoTracking().SingleOrDefaultAsync(cancel) is not { } settings
            || (settings.AdminGroupSid ?? settings.OperatorGroupSid ?? settings.ViewerGroupSid) is null) return new(null);
        if (password.Length == 0 || typed.Length == 0) return new(null);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var client = await OpenAsync(settings, limit.Token);
            if (await client.FindUserAsync(typed, settings.NetbiosName, limit.Token) is not { } entry) return new(null, "No such domain user");
            var id = DirectoryClient.Id(entry);
            if (!DirectoryClient.IsEnabled(entry)) return new(null, "The domain account is disabled");
            if (await RoleAsync(client, settings, entry, limit.Token) is not { } role) return new(null, "Not in an Outrider group");
            var now = DateTimeOffset.UtcNow;
            if (_failures.TryGetValue(id, out var past) && past.LockedUntil > now) return new(null, "Too many failed sign-ins");
            try { (await DirectoryClient.OpenAsync(DirectoryEndpoint.From(settings), entry.Dn, password, limit.Token)).Dispose(); }
            catch (DirectoryCredentialException e) when (e.PasswordExpired)
            {
                return new(null, "Password expired", "Your domain password has expired. Change it in Windows, then sign in here.");
            }
            catch (DirectoryCredentialException e)
            {
                var count = _failures.AddOrUpdate(id, (1, default), (_, old) => (old.Count + 1, old.LockedUntil)).Count;
                if (count < MaxFailedLogins) return new(null, e.Message);
                _failures[id] = (0, now.AddMinutes(15));
                db.AddAudit(typed, "user.locked", typed, "Too many failed sign-ins");
                return new(null, e.Message);
            }
            _failures.TryRemove(id, out _);
            return await Record(db, settings, entry, id, role, now, cancel);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return Unavailable("The domain did not answer in time"); }
        catch (Exception e) when (e is DirectoryException or LdapException or TimeoutException) { return Unavailable(e.Message); }
    }

    private DirectorySignIn Unavailable(string reason)
    {
        log.LogWarning("Active Directory sign-in is unavailable: {Reason}", reason);
        return new(null, reason, "Domain sign-in is not available right now. Use a local Outrider account.");
    }

    private static async Task<DirectorySignIn> Record(BeaconDb db, DirectorySettings settings, LdapEntry entry, Guid id, UserRole role, DateTimeOffset now, CancellationToken cancel)
    {
        var name = $"{DirectoryClient.Text(entry, "sAMAccountName")}@{settings.Domain}";
        var normalized = name.ToLowerInvariant();
        if (await db.Users.SingleOrDefaultAsync(u => u.NormalizedUsername == normalized && u.DirectoryId != id, cancel) is { } other)
        {
            if (other.DirectoryId is null) return new(null, "A local Outrider account has the same name");
            // The old account was deleted from the domain and its name was given to someone new.
            db.Users.Remove(other);
            await db.SaveChangesAsync(cancel);
        }
        var user = await db.Users.SingleOrDefaultAsync(u => u.DirectoryId == id, cancel);
        if (user is { Disabled: true }) return new(null, "Blocked in Outrider");
        if (user is null) db.Users.Add(user = new User { Username = name, NormalizedUsername = normalized, DirectoryId = id, CreatedAt = now });
        if (user.Role != role) user.SecurityStamp = Guid.NewGuid();
        (user.Username, user.NormalizedUsername, user.Role, user.DirectoryCheckedAt) = (name, normalized, role, now);
        return new(user);
    }

    private static async Task<UserRole?> RoleAsync(DirectoryClient client, DirectorySettings settings, LdapEntry user, CancellationToken cancel)
    {
        foreach (var (role, sid) in new[] { (UserRole.Administrator, settings.AdminGroupSid), (UserRole.Operator, settings.OperatorGroupSid), (UserRole.Viewer, settings.ViewerGroupSid) })
            if (sid is not null && await client.IsMemberAsync(user, sid, cancel)) return role;
        return null;
    }

    /// <summary>Applies group changes, disabled accounts and deletions to people who are already signed in.</summary>
    public async Task RefreshUsersAsync(CancellationToken cancel)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDb>();
        var users = await db.Users.Where(u => u.DirectoryId != null).ToListAsync(cancel);
        if (users.Count == 0 || await db.Directory.AsNoTracking().SingleOrDefaultAsync(cancel) is not { } settings) return;
        using var client = await OpenAsync(settings, cancel);
        foreach (var user in users)
        {
            var entry = await client.FindUserAsync(user.DirectoryId!.Value, cancel);
            var role = entry is not null && DirectoryClient.IsEnabled(entry) ? await RoleAsync(client, settings, entry, cancel) : null;
            user.DirectoryCheckedAt = DateTimeOffset.UtcNow;
            if (role == user.Role) continue;
            user.SecurityStamp = Guid.NewGuid();
            if (role is not null)
            {
                db.AddAudit("Active Directory", "user.updated", user.Username, $"{user.Role} to {role}");
                user.Role = role.Value;
            }
            else if (!user.Disabled) // A block set in Outrider must outlast a change in the domain.
            {
                db.AddAudit("Active Directory", "user.access-removed", user.Username, "No longer an enabled member of an Outrider group");
                db.Users.Remove(user);
            }
        }
        await db.SaveChangesAsync(cancel);
    }

    // ---- Self-service ----

    private static readonly TimeSpan GroupsFresh = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, HashSet<string> Sids)> _groups = new();
    private readonly SemaphoreSlim _groupLookups = new(4, 4);
    private long _groupsFailedAt = long.MinValue / 2;

    /// <summary>
    /// The groups of someone who uses the portal; none for local accounts. Null when the domain does not answer and nothing recent
    /// is known. Answers are kept for ten minutes, and for up to <see cref="MaxUnconfirmed"/> while the domain is unavailable.
    /// </summary>
    public async Task<HashSet<string>?> GroupsOfAsync(BeaconDb db, string userSid, CancellationToken cancel)
    {
        if (!userSid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || await db.Directory.AsNoTracking().SingleOrDefaultAsync(cancel) is not { } settings) return [];
        var key = $"{settings.Domain}|{userSid}";
        HashSet<string>? Known(TimeSpan age) => _groups.TryGetValue(key, out var k) && DateTimeOffset.UtcNow - k.At < age ? k.Sids : null;
        if (Known(GroupsFresh) is { } fresh) return fresh;
        // After a failure nobody waits for the domain again for a while.
        if (Environment.TickCount64 - Interlocked.Read(ref _groupsFailedAt) < 30_000) return Known(MaxUnconfirmed);
        await _groupLookups.WaitAsync(cancel);
        try
        {
            if (Known(GroupsFresh) is { } meanwhile) return meanwhile;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            using var client = await OpenAsync(settings, limit.Token);
            var sids = await client.GroupSidsAsync(userSid, limit.Token);
            if (_groups.Count > 20_000) _groups.Clear();
            _groups[key] = (DateTimeOffset.UtcNow, sids);
            return sids;
        }
        catch (Exception e) when (!cancel.IsCancellationRequested && e is DirectoryException or LdapException or TimeoutException or OperationCanceledException)
        {
            Interlocked.Exchange(ref _groupsFailedAt, Environment.TickCount64);
            log.LogWarning("Groups for the self-service portal could not be read: {Message}", e.Message);
            return Known(MaxUnconfirmed);
        }
        finally { _groupLookups.Release(); }
    }

    /// <summary>Looks up groups by name for an offer. Throws when one does not exist.</summary>
    public async Task<List<Portal.OfferGroup>> FindGroupsAsync(BeaconDb db, List<string> names, CancellationToken cancel)
    {
        if (names.Count == 0) return [];
        if (await db.Directory.AsNoTracking().SingleOrDefaultAsync(cancel) is not { } settings) throw new DirectoryException("Connect Active Directory first to offer software to its groups.");
        using var client = await OpenAsync(settings, cancel);
        var found = new List<Portal.OfferGroup>();
        foreach (var name in names)
        {
            var (group, sid) = await Group(client, name, cancel);
            found.Add(new(sid!, group!));
        }
        return found;
    }

    // ---- Computers ----

    /// <summary>Copies computers, their OUs and their groups. The outcome is stored for the console, and errors are returned.</summary>
    public async Task<string?> SyncAsync(CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BeaconDb>();
            if (await db.Directory.SingleOrDefaultAsync(cancel) is not { } settings) return "Active Directory is not connected.";
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromMinutes(5));
            settings.LastAttemptAt = DateTimeOffset.UtcNow;
            try
            {
                var found = await ReadComputers(settings, limit.Token);
                var known = await db.DirectoryComputers.ToDictionaryAsync(c => c.Id, cancel);
                foreach (var computer in found)
                    if (known.Remove(computer.Id, out var old)) db.Entry(old).CurrentValues.SetValues(computer);
                    else db.DirectoryComputers.Add(computer);
                db.DirectoryComputers.RemoveRange(known.Values);
                settings.LastSyncAt = settings.LastAttemptAt;
                settings.LastError = null;
            }
            catch (Exception e) when (!cancel.IsCancellationRequested && e is DirectoryException or LdapException or TimeoutException or OperationCanceledException)
            {
                settings.LastError = e is DirectoryException ? e.Message : "The domain controller stopped answering during the sync.";
                log.LogWarning("Active Directory sync failed: {Message}", e.Message);
            }
            await db.SaveChangesAsync(cancel);
            return settings.LastError;
        }
        finally { _gate.Release(); }
    }

    private async Task<List<DirectoryComputer>> ReadComputers(DirectorySettings settings, CancellationToken cancel)
    {
        using var client = await OpenAsync(settings, cancel);
        var groups = (await client.SearchAsync("(objectCategory=group)", ["sAMAccountName", "memberOf"], cancel))
            .ToDictionary(g => g.Dn, g => (Name: DirectoryClient.Text(g, "sAMAccountName") ?? g.Dn, Parents: DirectoryClient.Texts(g, "memberOf")), StringComparer.OrdinalIgnoreCase);
        List<string> AllGroups(string[] direct)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var open = new Stack<string>(direct);
            while (open.TryPop(out var dn))
                if (groups.TryGetValue(dn, out var group) && seen.Add(dn))
                    foreach (var parent in group.Parents) open.Push(parent);
            return [.. seen.Select(dn => groups[dn].Name).Order(StringComparer.OrdinalIgnoreCase)];
        }
        var entries = await client.SearchAsync("(objectCategory=computer)", ["objectGUID", "sAMAccountName", "dNSHostName", "operatingSystem",
            "operatingSystemVersion", "userAccountControl", "lastLogonTimestamp", "whenCreated", "memberOf"], cancel);
        // Every domain has at least its own controller, so an empty list means the account may not read them.
        if (entries.Count == 0) throw new DirectoryException("The account cannot read any computers in the domain.");
        return [.. entries.Where(e => DirectoryClient.Text(e, "sAMAccountName") is not null).Select(e => new DirectoryComputer
        {
            Id = DirectoryClient.Id(e),
            Name = DirectoryClient.Text(e, "sAMAccountName")!.TrimEnd('$'),
            Domain = settings.Domain,
            DnsName = DirectoryClient.Text(e, "dNSHostName"),
            Container = DirectoryClient.Container(e.Dn),
            OsName = DirectoryClient.Text(e, "operatingSystem"),
            OsVersion = DirectoryClient.Text(e, "operatingSystemVersion"),
            Enabled = DirectoryClient.IsEnabled(e),
            DomainController = DirectoryClient.IsDomainController(e),
            LastLogonAt = DirectoryClient.FileTime(e, "lastLogonTimestamp"),
            CreatedAt = DateTimeOffset.TryParseExact(DirectoryClient.Text(e, "whenCreated"), "yyyyMMddHHmmss.0'Z'", null, System.Globalization.DateTimeStyles.AssumeUniversal, out var created) ? created : null,
            Groups = AllGroups(DirectoryClient.Texts(e, "memberOf")),
        })];
    }

    /// <summary>
    /// Approves waiting devices that hold a key allowing it and match an enabled computer in the domain. The domain is asked
    /// directly, because a PC that has just been imaged is newer than the last sync. A name can be faked, so anything unusual
    /// is left for a person: domain controllers, and names that another device already uses.
    /// </summary>
    public async Task ApprovePendingAsync(CancellationToken cancel)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDb>();
        if (await db.Directory.AsNoTracking().SingleOrDefaultAsync(cancel) is not { } settings) return;
        var waiting = await db.Devices.Where(d => d.Status == DeviceStatus.Pending && d.ApproveFromDirectory && d.Domain != null && d.Domain.ToLower() == settings.Domain
            && !db.Devices.Any(o => o.Id != d.Id && o.Status != DeviceStatus.Revoked && o.Hostname.ToLower() == d.Hostname.ToLower()))
            .OrderBy(d => d.EnrolledAt).Take(200).ToListAsync(cancel);
        if (waiting.Count == 0) return;
        using var client = await OpenAsync(settings, cancel);
        foreach (var device in waiting)
        {
            if (await client.FindComputerAsync(device.Hostname, cancel) is not { } computer
                || !DirectoryClient.IsEnabled(computer) || DirectoryClient.IsDomainController(computer)) continue;
            // Conditional, because an administrator may have revoked the device in the meantime.
            if (await db.Devices.Where(d => d.Id == device.Id && d.Status == DeviceStatus.Pending).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeviceStatus.Active), cancel) == 0) continue;
            db.AddAudit("Active Directory", "device.approved", device.Hostname, $"Matches a computer in {DirectoryClient.Container(computer.Dn)}");
            await db.SaveChangesAsync(cancel);
        }
    }
}
