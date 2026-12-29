using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Beacon.Contracts;
using Microsoft.Extensions.Hosting.Systemd;

namespace Beacon.Agent;

/// <summary>One package that can be updated. The packages of one source belong together, such as "openssl" and "libssl3".</summary>
/// <param name="Exact">Name and version as the package tool wants them, so that nothing newer than the approved version is installed.</param>
public sealed record PackageUpdate(string Name, string Exact, string Version, string Source, bool Security, string? Severity, string? Advisory, long Size);

public sealed partial record SystemUpdate(UpdateInfo Info, List<PackageUpdate> Packages)
{
    private static readonly string[] Severities = ["Low", "Moderate", "Important", "Critical"];

    /// <summary>The ID follows from the system, source and version, so every device calls the same update the same.</summary>
    public static List<SystemUpdate> Group(IEnumerable<PackageUpdate> packages, string system) =>
        [.. packages.GroupBy(p => (p.Source, Version: Rebuild().Replace(p.Version, ""))).Select(g => new SystemUpdate(new UpdateInfo(
                Id(system, g.Key.Source, g.Key.Version), $"{g.Key.Source} {g.Key.Version} ({system})", g.Select(p => p.Advisory).FirstOrDefault(a => a is not null),
                g.Any(p => p.Security) ? UpdateCategories.Security : UpdateCategories.Other, g.Select(p => p.Severity).MaxBy(s => Array.IndexOf(Severities, s)),
                g.Sum(p => p.Size), null, false, false), [.. g]))
            .OrderBy(u => u.Info.Title, StringComparer.Ordinal)];

    /// <summary>Debian adds "+b1" when it compiles an unchanged source again for one architecture.</summary>
    [GeneratedRegex(@"\+b\d+$")]
    private static partial Regex Rebuild();

    private static Guid Id(string system, string source, string version)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"outrider-linux-update\n{system}\n{source}\n{version}")).AsSpan(0, 16);
        bytes[6] = (byte)(bytes[6] & 0x0F | 0x80); // Marks it as a made-up ID (version 8).
        bytes[8] = (byte)(bytes[8] & 0x3F | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}

/// <summary>The system's own package tool. It chooses the sources, checks the signatures and does the work.</summary>
public abstract partial class PackageManager
{
    protected static readonly TimeSpan Quick = TimeSpan.FromMinutes(5), Slow = TimeSpan.FromMinutes(20);

    public static PackageManager? Find() => File.Exists("/usr/bin/apt-get") && File.Exists("/usr/bin/dpkg-query") ? new Apt() : File.Exists("/usr/bin/dnf") ? new Dnf() : null;

    /// <summary>Asks the sources what is new. Returns a warning when only some answered, and throws when none did.</summary>
    public abstract string? Refresh();
    /// <summary>What could be installed without removing anything, by the lists of the last refresh.</summary>
    public abstract List<PackageUpdate> List();
    /// <summary>Why the last list may lack something.</summary>
    public string? Gap { get; protected set; }
    public abstract (int ExitCode, string Output) Install(List<PackageUpdate> packages, bool downloadOnly);
    /// <summary>Tidies up as the system's own automatic updates would, which are off while Outrider decides.</summary>
    public virtual void CleanUp() { }

    /// <summary>For example "Ubuntu 24.04" or "Rocky Linux 9". Red Hat's relatives keep one set of versions for all of 9.x.</summary>
    public virtual string SystemName => InventoryCollector.OsName() ?? "Linux";

    protected static (int ExitCode, string Output) Read(string tool, params string[] arguments)
    {
        var (code, output, errors) = Platform.RunAll(tool, arguments, Quick);
        return code == 0 ? (0, output) : throw new InvalidOperationException($"{tool} failed: {Last(errors.Length > 0 ? errors : output)}");
    }

    /// <summary>
    /// A unit of its own. Updates can restart the agent, and a package tool that is cut off in the middle leaves the system half updated.
    /// There is no time limit for the same reason. The output goes through a file: SELinux keeps systemd from taking over the agent's pipes.
    /// </summary>
    protected static (int ExitCode, string Output) Work(string tool, params string[] arguments)
    {
        string[] settings = ["DEBIAN_FRONTEND=noninteractive", "APT_LISTCHANGES_FRONTEND=none", "LC_ALL=C.UTF-8", "HOME=/root"];
        if (!SystemdHelpers.IsSystemdService())
        {
            var (plainCode, plain, plainErrors) = Platform.RunAll("env", [.. settings, tool, .. arguments], Timeout.InfiniteTimeSpan);
            return (plainCode, Percent().Replace(plain, "") + plainErrors);
        }
        var unit = $"outrider-updates-{Guid.NewGuid().ToString("N")[..8]}";
        var log = $"/run/{unit}.log";
        try
        {
            using (new FileStream(log, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite })) { }
            var (code, output, errors) = Platform.RunAll("systemd-run",
                ["--quiet", "--collect", "--wait", "--unit=" + unit, .. settings.Select(s => "--setenv=" + s), "--", "/bin/sh", "-c", "log=$1; shift; exec \"$@\" >\"$log\" 2>&1", "sh", log, tool, .. arguments],
                Timeout.InfiniteTimeSpan);
            return (code, Percent().Replace(File.ReadAllText(log), "") + output + errors);
        }
        finally { File.Delete(log); }
    }

    /// <summary>dpkg counts up to 100% on one line, over and over.</summary>
    [GeneratedRegex(@"\(Reading database \.\.\. (\d+%)?\s*(?=\(Reading)")]
    private static partial Regex Percent();

    /// <summary>The line that says what went wrong.</summary>
    public static string Last(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.FirstOrDefault(l => l.StartsWith("E: ", StringComparison.Ordinal) || l.StartsWith("Error: ", StringComparison.Ordinal) || l.StartsWith("dpkg: error", StringComparison.Ordinal))
            ?? lines.FirstOrDefault(l => l.StartsWith("W: Failed", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? "It gave no reason.";
        // dpkg names the package first and gives the reason in the next line.
        if (line.EndsWith(':') && Array.IndexOf(lines, line) + 1 is var next && next < lines.Length) line += " " + lines[next];
        return line.Length > 300 ? line[..300] : line;
    }
}

/// <summary>Debian, Ubuntu and their relatives.</summary>
public sealed partial class Apt : PackageManager
{
    // A changed settings file keeps the owner's version. Nothing is removed to make an update fit.
    private static readonly string[] Careful = ["-y", "--no-remove", "-o", "Dpkg::Options::=--force-confdef", "-o", "Dpkg::Options::=--force-confold", "-o", "DPkg::Lock::Timeout=900"];

    public override string? Refresh()
    {
        for (var tries = 1; ; tries++)
        {
            var (code, output, errors) = Platform.RunAll("apt-get", ["update"], Slow);
            if (code != 0 && errors.Contains("Could not get lock", StringComparison.Ordinal) && tries < 30) { Thread.Sleep(10_000); continue; }
            return Judge(code, output, errors);
        }
    }

    /// <summary>apt-get also ends with 0 when a source could not be reached and old lists were used.</summary>
    public static string? Judge(int code, string output, string errors)
    {
        var lines = output.Split('\n');
        var good = lines.Any(l => l.StartsWith("Hit:", StringComparison.Ordinal) || l.StartsWith("Get:", StringComparison.Ordinal));
        if (!good) throw new InvalidOperationException(code == 0 && errors.Length == 0 ? "This system has no package sources." : $"The package sources cannot be reached. {Last(errors)}");
        return code != 0 || lines.Any(l => l.StartsWith("Err:", StringComparison.Ordinal)) || errors.Contains("Failed to fetch", StringComparison.Ordinal) ? $"Some package sources could not be read, so updates may be missing here. {Last(errors)}" : null;
    }

    public override List<PackageUpdate> List()
    {
        // Leaves out updates that Ubuntu is still handing out step by step and has not yet meant for this machine.
        string[] upgrade = ["--with-new-pkgs", "upgrade"];
        var (code, output, errors) = Platform.RunAll("apt-get", ["-s", "-o", "Debug::NoLocking=true", .. upgrade], Quick);
        Gap = null;
        if (code != 0)
        {
            // Some packages that someone put on hold leave apt without a solution, but only when it may add new packages.
            upgrade = ["upgrade"];
            output = Read("apt-get", ["-s", "-o", "Debug::NoLocking=true", .. upgrade]).Output;
            Gap = $"Updates that need additional packages are left out, perhaps because of a package on hold. {Last(errors)}";
        }
        var found = Parse(output);
        if (found.Count == 0) return [];
        var sizes = Sizes(Read("apt-get", ["-qq", "-o", "Debug::NoLocking=true", "--print-uris", .. upgrade]).Output);
        var sources = Read("dpkg-query", "-W", "-f", "${Package}\t${source:Package}\n").Output.Split('\n').Select(l => l.Split('\t')).Where(c => c.Length == 2).GroupBy(c => c[0]).ToDictionary(g => g.Key, g => g.First()[1]);
        var unclear = found.Where(f => !f.Security).ToDictionary(f => f.Name, f => f.Installed);
        var security = unclear.Count == 0 ? [] : Security(Read("apt-cache", ["madison", .. unclear.Keys]).Output, unclear);
        return [.. found.Select(f => new PackageUpdate(f.Name, $"{f.Package}={f.Version}", f.Version, sources.GetValueOrDefault(f.Name, f.Name), f.Security || security.Contains(f.Name), null, null, sizes.GetValueOrDefault(f.Name)))];
    }

    /// <summary>Lines such as "Inst libssl3 [3.0.1] (3.0.2 Ubuntu:24.04/noble-security [amd64])". New packages have no version in front.</summary>
    [GeneratedRegex(@"^Inst (\S+) \[([^\]]+)\] \((\S+) (.*?) \[\w+\]\)", RegexOptions.Multiline)]
    private static partial Regex Line();

    /// <summary>Package is the name as apt writes it. For a foreign architecture it ends in one, such as "libc6:i386".</summary>
    public static List<(string Package, string Name, string Installed, string Version, bool Security)> Parse(string output) =>
        [.. Line().Matches(output).Select(m => (m.Groups[1].Value, m.Groups[1].Value.Split(':')[0], m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value.Contains("security", StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(p => p.Item1)];

    /// <summary>Lines with an address, a file name such as "libssl3_3.0.2_amd64.deb", its size and its hash.</summary>
    private static Dictionary<string, long> Sizes(string output) =>
        output.Split('\n').Select(l => l.Split(' ')).Where(c => c.Length >= 3 && c[1].Contains('_') && long.TryParse(c[2], out _)).GroupBy(c => c[1][..c[1].IndexOf('_')]).ToDictionary(g => g.Key, g => long.Parse(g.First()[2]));

    /// <summary>
    /// The newest version may be an ordinary update that includes an earlier security fix this machine never got. Lines: "libssl3 | 3.0.2 | http://… noble-security/main amd64 Packages".
    /// </summary>
    public static HashSet<string> Security(string madison, Dictionary<string, string> installed) =>
        [.. madison.Split('\n').Select(l => l.Split('|', StringSplitOptions.TrimEntries)).Where(c => c.Length == 3 && c[2].Contains("security", StringComparison.OrdinalIgnoreCase)
            && installed.TryGetValue(c[0], out var have) && Compare(c[1], have) > 0).Select(c => c[0])];

    public override (int ExitCode, string Output) Install(List<PackageUpdate> packages, bool downloadOnly)
    {
        // Left by a power cut. apt refuses to work until this is finished.
        if (!downloadOnly && Directory.Exists("/var/lib/dpkg/updates") && Directory.EnumerateFileSystemEntries("/var/lib/dpkg/updates").Any()) Work("dpkg", "--force-confdef", "--force-confold", "--configure", "-a");
        // apt marks what is named here as wanted by a person. Without this, unneeded libraries would never be tidied away.
        var automatic = downloadOnly ? [] : Read("apt-mark", "showauto").Output.Split('\n').ToHashSet();
        try { return Work("apt-get", [.. Careful, .. downloadOnly ? new[] { "--download-only" } : [], "--only-upgrade", "install", .. packages.Select(p => p.Exact)]); }
        finally
        {
            var names = packages.Select(p => p.Exact.Split('=')[0]).Where(automatic.Contains).ToArray();
            if (names.Length > 0) Platform.RunAll("apt-mark", ["auto", .. names], Quick);
        }
    }

    /// <summary>Kernels that apt itself calls unneeded. It keeps the running one and the newest. Others would fill /boot over time.</summary>
    public override void CleanUp()
    {
        var old = OldKernels(Platform.RunAll("apt-get", ["-s", "-o", "Debug::NoLocking=true", "autoremove"], Quick).Output, InventoryCollector.Read("/proc/sys/kernel/osrelease") ?? "");
        if (old.Count > 0) Work("apt-get", ["-y", "-o", "DPkg::Lock::Timeout=900", "remove", .. old]);
    }

    [GeneratedRegex(@"^Remv (linux-(?:image|headers|modules|modules-extra|tools|cloud-tools)-(?:unsigned-)?\d\S*)", RegexOptions.Multiline)]
    private static partial Regex Kernel();
    public static List<string> OldKernels(string autoremove, string running) => [.. Kernel().Matches(autoremove).Select(m => m.Groups[1].Value).Where(p => running.Length > 0 && !p.Contains(running, StringComparison.Ordinal))];

    /// <summary>Compares versions by Debian's rules: numbers count as numbers, and "~" comes before everything, even the end.</summary>
    public static int Compare(string a, string b)
    {
        static (long Epoch, string Upstream, string Revision) Split(string version)
        {
            var epoch = version.IndexOf(':') is > 0 and var colon && long.TryParse(version[..colon], out var number) ? number : 0;
            var rest = version[(version.IndexOf(':') + 1)..];
            var dash = rest.LastIndexOf('-');
            return dash < 0 ? (epoch, rest, "") : (epoch, rest[..dash], rest[(dash + 1)..]);
        }
        static int Order(string text, int i) => i >= text.Length || char.IsAsciiDigit(text[i]) ? 0 : text[i] == '~' ? -1 : char.IsAsciiLetter(text[i]) ? text[i] : text[i] + 256;
        static int Part(string a, string b)
        {
            int i = 0, j = 0;
            while (i < a.Length || j < b.Length)
            {
                while ((i < a.Length && !char.IsAsciiDigit(a[i])) || (j < b.Length && !char.IsAsciiDigit(b[j])))
                {
                    if (Order(a, i) != Order(b, j)) return Order(a, i).CompareTo(Order(b, j));
                    i++;
                    j++;
                }
                var (x, y) = (Digits(a, ref i), Digits(b, ref j));
                if (x.Length != y.Length) return x.Length.CompareTo(y.Length);
                if (string.CompareOrdinal(x, y) is not 0 and var difference) return difference;
            }
            return 0;
        }
        static string Digits(string text, ref int i)
        {
            var start = i;
            while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
            return text[start..i].TrimStart('0');
        }
        var (p, q) = (Split(a), Split(b));
        return p.Epoch != q.Epoch ? p.Epoch.CompareTo(q.Epoch) : Part(p.Upstream, q.Upstream) is not 0 and var upstream ? upstream : Part(p.Revision, q.Revision);
    }
}

/// <summary>Red Hat Enterprise Linux 8 and later, its relatives, and Fedora.</summary>
public sealed partial class Dnf : PackageManager
{
    private const string Lenient = "--setopt=*.skip_if_unavailable=1";

    public override string SystemName => Shorten(base.SystemName);
    public static string Shorten(string name) => name.StartsWith("Fedora", StringComparison.Ordinal) ? name : Minor().Replace(name, "$1");
    [GeneratedRegex(@"( \d+)\.\d+$")]
    private static partial Regex Minor();

    public override string? Refresh()
    {
        var (code, output, errors) = Platform.RunAll("dnf", ["-y", "makecache"], Slow);
        if (code == 0 && !errors.Contains("Ignoring repositories", StringComparison.Ordinal)) return null;
        var reason = Last(errors + output);
        (code, output, errors) = Platform.RunAll("dnf", ["-y", Lenient, "makecache"], Slow);
        var sources = Platform.RunAll("dnf", ["-q", "-C", "repolist", "--enabled"], Quick).Output.Split('\n').Count(l => l.Trim().Length > 0) - 1; // The first line is a heading.
        var ignored = errors.Split('\n').Where(l => l.Contains("Ignoring repositories:", StringComparison.Ordinal)).SelectMany(l => l[(l.IndexOf(':') + 1)..].Split(',')).Count();
        if (code != 0 || sources <= 0 || ignored >= sources) throw new InvalidOperationException(sources <= 0 ? "This system has no package sources." : $"The package sources cannot be reached. {reason}");
        return $"Some package sources could not be read, so updates may be missing here. {reason}";
    }

    public override List<PackageUpdate> List()
    {
        var packages = Read("dnf", "-q", "-C", Lenient, "repoquery", "--upgrades", "--latest-limit=1", "--qf", "%{name}|%{epoch}|%{version}-%{release}|%{arch}|%{sourcerpm}|%{downloadsize}\n").Output;
        // A system whose distributor publishes no notices, such as CentOS Stream, has no security updates by this list.
        var notices = Platform.RunAll("dnf", ["-q", "-C", Lenient, "updateinfo", "list", "--updates", "--security"], Quick);
        return Parse(packages, notices.ExitCode == 0 ? notices.Output : "");
    }

    [GeneratedRegex(@"^(.+)-[^-]+-[^-]+\.\w+$")]
    private static partial Regex File();

    /// <param name="notices">Lines such as "RHSA-2024:1234 Important/Sec. openssl-1:3.0.7-28.el9.x86_64". dnf 5 puts the same into other columns.</param>
    public static List<PackageUpdate> Parse(string packages, string notices)
    {
        var known = new Dictionary<string, (string Advisory, string? Severity)>();
        foreach (var words in notices.Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(w => w.Length >= 3))
        {
            if (words.Skip(1).Select(w => File().Match(w)).FirstOrDefault(m => m.Success && m.Value.Any(char.IsAsciiDigit)) is not { } match) continue;
            var severity = new[] { "Critical", "Important", "Moderate", "Low" }.FirstOrDefault(s => words.Any(w => w.StartsWith(s, StringComparison.OrdinalIgnoreCase)));
            known[match.Groups[1].Value] = (words[0], severity); // The newest is last.
        }
        return [.. packages.Split('\n').Select(l => l.Trim().Split('|')).Where(c => c.Length == 6 && c[0].Length > 0).DistinctBy(c => (c[0], c[3])).Select(c =>
        {
            var source = c[4].EndsWith(".src.rpm", StringComparison.Ordinal) && c[4][..^8].Split('-') is { Length: >= 3 } parts ? (Name: string.Join('-', parts[..^2]), Version: string.Join('-', parts[^2..])) : (Name: c[0], Version: c[2]);
            var notice = known.TryGetValue(c[0], out var n) ? n : ((string Advisory, string? Severity)?)null;
            return new PackageUpdate(c[0], $"{c[0]}-{(c[1] is "" or "(none)" ? "0" : c[1])}:{c[2]}.{c[3]}", source.Version, source.Name, notice is not null, notice?.Severity, notice?.Advisory, long.TryParse(c[5], out var size) ? size : 0);
        })];
    }

    public override (int ExitCode, string Output) Install(List<PackageUpdate> packages, bool downloadOnly) =>
        Work("dnf", ["-y", Lenient, "upgrade", .. downloadOnly ? new[] { "--downloadonly" } : [], .. packages.Select(p => p.Exact)]);
}
