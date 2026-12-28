using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Beacon.Server.Data;
using Novell.Directory.Ldap;
using Novell.Directory.Ldap.Controls;

namespace Beacon.Server.ActiveDirectory;

/// <summary>A problem with the directory, with a message an administrator can act on.</summary>
public class DirectoryException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The domain controller refused the account or its password.</summary>
public sealed class DirectoryCredentialException(string message, bool passwordExpired, Exception inner) : DirectoryException(message, inner)
{
    public bool PasswordExpired => passwordExpired;
}

/// <summary>What Outrider needs to reach and recognize one domain controller.</summary>
public sealed record DirectoryEndpoint(string Server, string CertificateThumbprint, string CertificateName, string? TrustedCaPem)
{
    public static DirectoryEndpoint From(DirectorySettings s) => new(s.Server, s.CertificateThumbprint, s.CertificateName, s.TrustedCaPem);

    /// <summary>
    /// Accepts the exact certificate an administrator approved, or a renewed one that the domain's own CA issued to the same
    /// domain controller. The name check matters because that CA also issues certificates to ordinary domain computers.
    /// </summary>
    public bool Trusts(X509Certificate2 certificate) =>
        certificate.GetCertHashString(HashAlgorithmName.SHA256).Equals(CertificateThumbprint, StringComparison.OrdinalIgnoreCase)
        || (TrustedCaPem is not null && certificate.MatchesHostname(CertificateName) && Authorities(certificate, Parse(TrustedCaPem)) is not null);

    /// <summary>The certificates above this one, root last, or null when these authorities did not issue it.</summary>
    public static List<X509Certificate2>? Authorities(X509Certificate2 certificate, X509Certificate2Collection candidates)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        foreach (var c in candidates)
            (c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData) ? chain.ChainPolicy.CustomTrustStore : chain.ChainPolicy.ExtraStore).Add(c);
        if (chain.ChainPolicy.CustomTrustStore.Count == 0) return null;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        return chain.Build(certificate) ? [.. chain.ChainElements.Skip(1).Select(e => X509CertificateLoader.LoadCertificate(e.Certificate.RawData))] : null;
    }

    private static X509Certificate2Collection Parse(string pem)
    {
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPem(pem);
        return certificates;
    }
}

public sealed record DirectoryRoot(string Domain, string BaseDn, string ConfigurationDn);

/// <summary>Reads Active Directory over LDAPS. It has no write operations.</summary>
public sealed class DirectoryClient : IDisposable
{
    private const int Port = 636;
    private const string MemberOfNested = "memberOf:1.2.840.113556.1.4.1941:";
    private const string MemberNested = "member:1.2.840.113556.1.4.1941:";
    private readonly LdapConnection _ldap;
    private bool _untrusted;

    public DirectoryRoot Root { get; private set; } = null!;

    private DirectoryClient(DirectoryEndpoint endpoint) => _ldap = new LdapConnection(new LdapConnectionOptions().UseSsl()
        .ConfigureRemoteCertificateValidationCallback((_, cert, _, _) =>
        {
            using var copy = cert is null ? null : X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
            _untrusted = copy is null || !endpoint.Trusts(copy);
            return !_untrusted;
        }))
    { ConnectionTimeout = 8000 };

    /// <summary>Connects and signs in. The certificate is checked before the password is sent.</summary>
    public static async Task<DirectoryClient> OpenAsync(DirectoryEndpoint endpoint, string account, string password, CancellationToken cancel)
    {
        // LDAP treats an empty password as an anonymous sign-in and reports success.
        if (string.IsNullOrEmpty(password)) throw new DirectoryException("Enter the account's password.");
        var client = new DirectoryClient(endpoint);
        try
        {
            await Guard(client._ldap.ConnectAsync(endpoint.Server, Port, cancel), cancel);
            client.Root = await client.ReadRoot(cancel);
            await Guard(client._ldap.BindAsync(LdapConnection.LdapV3, account.IndexOfAny(['@', '\\', '=']) < 0 ? $"{account}@{client.Root.Domain}" : account, password, cancel), cancel);
            return client;
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancel.IsCancellationRequested)
        {
            client.Dispose();
            if (e is DirectoryException) throw;
            if (client._untrusted) throw new DirectoryException($"The certificate of {endpoint.Server} has changed and is not trusted. An administrator has to check it again.", e);
            if (e is LdapException { ResultCode: LdapException.InvalidCredentials } refused) throw Refused(refused);
            throw new DirectoryException($"The domain controller {endpoint.Server} cannot be reached.", e);
        }
        catch { client.Dispose(); throw; }
    }

    private static DirectoryCredentialException Refused(LdapException e)
    {
        var (message, expired) = RefusalReason(e.LdapErrorMessage);
        return new(message, expired, e);
    }

    /// <summary>
    /// Active Directory puts the real reason in a hexadecimal code. Apart from "locked", it gives a special reason only when the
    /// password was right.
    /// </summary>
    public static (string Message, bool PasswordExpired) RefusalReason(string? detail)
    {
        var code = Regex.Match(detail ?? "", @"\bdata ([0-9a-f]+)", RegexOptions.IgnoreCase).Groups[1].Value.ToLowerInvariant();
        return code switch
        {
            "" or "52e" or "525" => ("The account name or password is not correct.", false),
            "532" or "773" => ("This account's password has expired or must be changed.", true),
            "530" => ("This account may not sign in at this time of day.", false),
            "531" => ("This account may not sign in from this computer.", false),
            "533" => ("This account is disabled.", false),
            "701" => ("This account has expired.", false),
            "775" => ("This account is locked.", false),
            _ => ($"The domain refused this account (code {code}).", false),
        };
    }

    /// <summary>The certificate a server presents. Nothing is sent to it, because it is not trusted yet.</summary>
    public static async Task<X509Certificate2> FetchCertificateAsync(string server, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(server, Port, limit.Token);
            X509Certificate2? found = null;
            await using var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
            {
                if (cert is not null) found = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                return true;
            });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = server }, limit.Token);
            return found ?? throw new DirectoryException($"{server} did not present a certificate.");
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
        {
            throw new DirectoryException($"The Outrider server cannot find {server}. Check the name, or enter the domain controller's IP address.", e);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !cancel.IsCancellationRequested)
        {
            throw new DirectoryException($"{server} does not answer on port {Port} (secure LDAP).", e);
        }
        catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException)
        {
            throw new DirectoryException($"{server} answers on port {Port} but has no working certificate for secure LDAP.", e);
        }
    }

    private async Task<DirectoryRoot> ReadRoot(CancellationToken cancel)
    {
        var root = (await SearchAsync("", LdapConnection.ScopeBase, "(objectClass=*)", ["defaultNamingContext", "configurationNamingContext"], cancel)).FirstOrDefault();
        if (root is null || Text(root, "defaultNamingContext") is not { } baseDn || Text(root, "configurationNamingContext") is not { } configuration)
            throw new DirectoryException("The server is not an Active Directory domain controller.");
        return new DirectoryRoot(string.Join('.', SplitDn(baseDn).Select(p => p.Value)).ToLowerInvariant(), baseDn, configuration);
    }

    public Task<List<LdapEntry>> SearchAsync(string filter, string[] attributes, CancellationToken cancel) =>
        SearchAsync(Root.BaseDn, LdapConnection.ScopeSub, filter, attributes, cancel);

    /// <summary>Returns every match or throws. A partial result would look as if computers or users had been deleted.</summary>
    public async Task<List<LdapEntry>> SearchAsync(string baseDn, int scope, string filter, string[] attributes, CancellationToken cancel)
    {
        var found = new List<LdapEntry>();
        byte[] cookie = [];
        do
        {
            var constraints = new LdapSearchConstraints { ReferralFollowing = false, MaxResults = 0, TimeLimit = 60_000 };
            if (scope != LdapConnection.ScopeBase) constraints.SetControls(new SimplePagedResultsControl(500, cookie));
            var results = await Guard(_ldap.SearchAsync(baseDn, scope, filter, attributes, false, constraints, cancel), cancel);
            while (await Guard(results.HasMoreAsync(cancel), cancel))
            {
                try { found.Add(await Guard(results.NextAsync(cancel), cancel)); }
                catch (LdapReferralException) { } // Pointers to other partitions, which hold no users or computers.
            }
            cookie = results.ResponseControls?.OfType<SimplePagedResultsControl>().FirstOrDefault()?.Cookie ?? [];
        } while (cookie.Length > 0);
        return found;
    }

    /// <summary>The library does not promise to honour cancellation everywhere, so waits are bounded here too.</summary>
    private static Task<T> Guard<T>(Task<T> task, CancellationToken cancel) => task.WaitAsync(TimeSpan.FromSeconds(60), cancel);
    private static Task Guard(Task task, CancellationToken cancel) => task.WaitAsync(TimeSpan.FromSeconds(60), cancel);

    // ---- Lookups ----

    public static readonly string[] UserAttributes = ["objectGUID", "sAMAccountName", "userAccountControl"];
    private const string Person = "(objectCategory=person)(objectClass=user)";

    /// <summary>Finds a user from "name", "DOMAIN\name" or "name@domain". Null when there is no single match.</summary>
    public async Task<LdapEntry?> FindUserAsync(string typed, string netbiosName, CancellationToken cancel)
    {
        string match;
        if (typed.Split('\\') is [var prefix, var plain])
        {
            if (!prefix.Equals(netbiosName, StringComparison.OrdinalIgnoreCase) && !prefix.Equals(Root.Domain, StringComparison.OrdinalIgnoreCase)) return null;
            match = $"(sAMAccountName={Escape(plain)})";
        }
        else if (typed.Split('@') is [var name, var suffix])
            match = suffix.Equals(Root.Domain, StringComparison.OrdinalIgnoreCase)
                ? $"(|(userPrincipalName={Escape(typed)})(sAMAccountName={Escape(name)}))" : $"(userPrincipalName={Escape(typed)})";
        else match = $"(sAMAccountName={Escape(typed)})";
        return await SearchAsync($"(&{Person}{match})", UserAttributes, cancel) is [var only] ? only : null;
    }

    public async Task<LdapEntry?> FindUserAsync(Guid id, CancellationToken cancel) =>
        (await SearchAsync($"(&{Person}(objectGUID={Escape(id)}))", UserAttributes, cancel)).FirstOrDefault();

    public async Task<LdapEntry?> FindGroupAsync(string name, CancellationToken cancel) =>
        (await SearchAsync($"(&(objectCategory=group)(sAMAccountName={Escape(name)}))", ["objectSid", "sAMAccountName"], cancel)).FirstOrDefault();

    /// <summary>Whether the user is in the group, directly or through other groups. Groups are matched by SID, so renames are safe.</summary>
    public async Task<bool> IsMemberAsync(LdapEntry user, string groupSid, CancellationToken cancel)
    {
        var group = (await SearchAsync($"(&(objectCategory=group)(objectSid={Escape(groupSid)}))", ["objectSid"], cancel)).FirstOrDefault();
        return group is not null && (await SearchAsync($"(&(objectGUID={Escape(Id(user))})({MemberOfNested}={Escape(group.Dn)}))", ["objectGUID"], cancel)).Count == 1;
    }

    /// <summary>The SIDs of every group an enabled user belongs to: directly, through other groups, and through the primary group.</summary>
    public async Task<HashSet<string>> GroupSidsAsync(string userSid, CancellationToken cancel)
    {
        var sids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var user = (await SearchAsync($"(&{Person}(objectSid={Escape(userSid)}))", [.. UserAttributes, "primaryGroupID"], cancel)).FirstOrDefault();
        if (user is null || !IsEnabled(user)) return sids;
        async Task<List<LdapEntry>> Groups(string filter)
        {
            var found = await SearchAsync($"(&(objectCategory=group){filter})", ["objectSid"], cancel);
            foreach (var group in found) sids.Add(Sid(group.Get("objectSid").ByteValue));
            return found;
        }
        string Containing(string dn) => $"({MemberNested}={Escape(dn)})";
        await Groups(Containing(user.Dn));
        // The primary group, normally Domain Users, does not list its members.
        if (Text(user, "primaryGroupID") is { } primary)
            foreach (var group in await Groups($"(objectSid={Escape(userSid[..(userSid.LastIndexOf('-') + 1)] + primary)})")) await Groups(Containing(group.Dn));
        return sids;
    }

    public async Task<LdapEntry?> FindComputerAsync(string name, CancellationToken cancel) =>
        (await SearchAsync($"(&(objectCategory=computer)(sAMAccountName={Escape(name + "$")}))", ["userAccountControl"], cancel)).FirstOrDefault();

    public async Task<string> NetbiosNameAsync(CancellationToken cancel) =>
        (await SearchAsync($"CN=Partitions,{Root.ConfigurationDn}", LdapConnection.ScopeOne, $"(&(nETBIOSName=*)(nCName={Escape(Root.BaseDn)}))", ["nETBIOSName"], cancel))
            .Select(e => Text(e, "nETBIOSName")).FirstOrDefault() ?? Root.Domain.Split('.')[0];

    /// <summary>The certificate authorities that administrators have published in the directory.</summary>
    public async Task<X509Certificate2Collection> PublishedAuthoritiesAsync(CancellationToken cancel)
    {
        var found = new X509Certificate2Collection();
        foreach (var entry in await SearchAsync($"CN=Public Key Services,CN=Services,{Root.ConfigurationDn}", LdapConnection.ScopeSub,
            "(&(objectClass=certificationAuthority)(cACertificate=*))", ["cACertificate"], cancel))
            foreach (var raw in entry.GetOrDefault("cACertificate", null)?.ByteValueArray ?? [])
                try { found.Add(X509CertificateLoader.LoadCertificate(raw)); } catch (CryptographicException) { }
        return found;
    }

    // ---- Values ----

    public static string? Text(LdapEntry entry, string name) => entry.GetStringValueOrDefault(name, null) is { Length: > 0 } text ? text : null;
    public static string[] Texts(LdapEntry entry, string name) => entry.GetOrDefault(name, null)?.StringValueArray ?? [];
    public static Guid Id(LdapEntry entry) => new(entry.Get("objectGUID").ByteValue);
    public static int AccountFlags(LdapEntry entry) => int.TryParse(Text(entry, "userAccountControl"), out var flags) ? flags : 0;
    public static bool IsEnabled(LdapEntry entry) => (AccountFlags(entry) & 0x2) == 0;
    public static bool IsDomainController(LdapEntry entry) => (AccountFlags(entry) & (0x2000 | 0x04000000)) != 0;
    public static DateTimeOffset? FileTime(LdapEntry entry, string name) =>
        long.TryParse(Text(entry, name), out var ticks) && ticks > 0 && ticks < DateTime.MaxValue.ToFileTimeUtc() ? DateTimeOffset.FromFileTime(ticks).ToUniversalTime() : null;

    public static string Sid(byte[] raw)
    {
        var text = new StringBuilder($"S-{raw[0]}-{BinaryPrimitives.ReadUInt64BigEndian([0, 0, .. raw.AsSpan(2, 6)])}");
        for (var i = 0; i < raw[1]; i++) text.Append('-').Append(BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(8 + 4 * i)));
        return text.ToString();
    }

    /// <summary>Escapes text for a search filter, so nothing a person types can change the filter's meaning.</summary>
    public static string Escape(string value)
    {
        var text = new StringBuilder();
        foreach (var c in value) _ = c is '*' or '(' or ')' or '\\' or '\0' ? text.Append($"\\{(int)c:x2}") : text.Append(c);
        return text.ToString();
    }

    private static string Escape(Guid id) => string.Concat(id.ToByteArray().Select(b => $"\\{b:x2}"));

    /// <summary>Splits a distinguished name into its parts, first part first.</summary>
    public static List<(string Type, string Value)> SplitDn(string dn)
    {
        var parts = new List<(string, string)>();
        var bytes = new List<byte>();
        string? type = null;
        void Finish()
        {
            if (type is not null) parts.Add((type, Encoding.UTF8.GetString([.. bytes])));
            type = null;
            bytes.Clear();
        }
        for (var i = 0; i < dn.Length; i++)
        {
            if (dn[i] == '\\' && i + 2 < dn.Length && char.IsAsciiHexDigit(dn[i + 1]) && char.IsAsciiHexDigit(dn[i + 2]))
            {
                bytes.Add(Convert.ToByte(dn.Substring(i + 1, 2), 16));
                i += 2;
            }
            else if (dn[i] == '\\' && i + 1 < dn.Length) bytes.AddRange(Encoding.UTF8.GetBytes(dn[++i].ToString()));
            else if (dn[i] == '=' && type is null)
            {
                type = Encoding.UTF8.GetString([.. bytes]).Trim().ToUpperInvariant();
                bytes.Clear();
            }
            else if (dn[i] == ',') Finish();
            else if (char.IsHighSurrogate(dn[i]) && i + 1 < dn.Length) bytes.AddRange(Encoding.UTF8.GetBytes(dn.Substring(i++, 2)));
            else bytes.AddRange(Encoding.UTF8.GetBytes(dn[i].ToString()));
        }
        Finish();
        return parts;
    }

    /// <summary>The container of an object as people read it, for example "lab.local/Workstations/Accounting".</summary>
    public static string Container(string dn)
    {
        var parts = SplitDn(dn);
        return string.Join('/', new[] { string.Join('.', parts.Where(p => p.Type == "DC").Select(p => p.Value)) }
            .Concat(parts.Skip(1).Where(p => p.Type != "DC").Select(p => p.Value).Reverse()));
    }

    public void Dispose() => _ldap.Dispose();
}
