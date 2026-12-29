using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Beacon.Contracts;

namespace Beacon.Agent;

public static class InventoryCollector
{
    private const string Firmware = "/sys/class/dmi/id/";

    public static InventoryReport Collect()
    {
        // A container sees the firmware of its host, which would show wrong facts about it.
        var container = Container();
        string? Hardware(string name) => container is null && Read(Firmware + name) is { Length: > 0 } text && !IsPlaceholder(text) ? text : null;
        var cpu = Lines("/proc/cpuinfo");
        var inventory = new Inventory
        {
            OsName = OsName(),
            OsBuild = Read("/proc/sys/kernel/osrelease"),
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            Domain = Domain(),
            Manufacturer = Hardware("sys_vendor"),
            Model = container is null ? Hardware("product_name") : $"Container ({container})",
            SerialNumber = Hardware("product_serial"),
            BiosVersion = Hardware("bios_version"),
            Cpu = cpu.Where(l => l.StartsWith("model name", StringComparison.Ordinal)).Select(l => l[(l.IndexOf(':') + 1)..].Trim()).FirstOrDefault(),
            CpuCores = Cores(cpu),
            MemoryBytes = Lines("/proc/meminfo").Where(l => l.StartsWith("MemTotal:", StringComparison.Ordinal)).Select(l => (long?)long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024).FirstOrDefault(),
            Disks = [.. Mounts(Lines("/proc/mounts")).Select(Disk).OfType<DiskInfo>()],
            Networks = Networks(),
            Software = Software(),
        };
        return new InventoryReport { Hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inventory))), Inventory = inventory };
    }

    public static string? Read(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string[] Lines(string path) => Read(path)?.Split('\n') ?? [];

    // ---- System ----

    public static string? OsName() => OsName(File.Exists("/etc/os-release") ? Lines("/etc/os-release") : Lines("/usr/lib/os-release"));

    /// <summary>For example "Ubuntu 24.04", so that devices of one release are counted together.</summary>
    public static string? OsName(string[] release)
    {
        string? Value(string name) => release.Where(l => l.StartsWith(name + "=", StringComparison.Ordinal)).Select(l => l[(name.Length + 1)..].Trim().Trim('"', '\'')).FirstOrDefault(v => v.Length > 0);
        return (Value("NAME"), Value("VERSION_ID")) switch
        {
            ({ } name, { } version) => $"{name.Replace(" GNU/Linux", "")} {version}",
            ({ } name, null) => name,
            _ => "Linux",
        };
    }

    /// <summary>The kind of container, or null on a real or virtual machine.</summary>
    public static string? Container() => Read("/run/systemd/container") is { Length: > 0 } kind ? kind
        : File.Exists("/.dockerenv") ? "docker"
        : Read("/proc/1/environ")?.Split('\0').FirstOrDefault(v => v.StartsWith("container=", StringComparison.Ordinal))?["container=".Length..] is { Length: > 0 } name ? name : null;

    /// <summary>Firmware UUID, or the system's own ID in a container and where the manufacturer left a placeholder.</summary>
    public static string? HardwareId() =>
        Container() is null && Guid.TryParse(Read(Firmware + "product_uuid"), out var id) && id != Guid.Empty && id != Guid.AllBitsSet && id != new Guid("03000200-0400-0500-0006-000700080009")
            ? id.ToString() : Platform.MachineId() is { } machine ? "machine-" + machine : null;

    private static bool IsPlaceholder(string text) =>
        text is "None" or "Default string" or "0" || text.Contains("O.E.M.", StringComparison.OrdinalIgnoreCase) || text.StartsWith("System ", StringComparison.Ordinal) || text.StartsWith("Not ", StringComparison.Ordinal);

    /// <summary>The domain that this machine joined with realmd or SSSD.</summary>
    private static string? Domain() =>
        (File.Exists("/usr/sbin/realm") || File.Exists("/usr/bin/realm")) && Platform.Run("realm", "list", "--name-only") is (0, { } text) && text.Trim() is { Length: > 0 } names ? names.Split('\n')[0].Trim() : null;

    /// <summary>People who are signed in, at the screen or over SSH.</summary>
    public static string? LoggedOnUser()
    {
        var (code, output) = Platform.Run("loginctl", "list-sessions", "--no-legend");
        var users = code == 0 ? Users(output) : [];
        return users.Count == 0 ? null : string.Join(", ", users.Take(5));
    }

    /// <summary>Columns: session, user ID, name. Service accounts, such as the one of the sign-in screen, do not count.</summary>
    public static List<string> Users(string sessions) =>
        [.. sessions.Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(c => c.Length >= 3 && int.TryParse(c[1], out var id) && (id == 0 || id >= 1000)).Select(c => c[2]).Distinct().Order(StringComparer.Ordinal)];

    // ---- Hardware ----

    private static int? Cores(string[] lines)
    {
        var cores = new HashSet<(string, string)>();
        var processors = 0;
        var socket = "";
        foreach (var line in lines)
        {
            var value = line[(line.IndexOf(':') + 1)..].Trim();
            if (line.StartsWith("processor", StringComparison.Ordinal)) processors++;
            else if (line.StartsWith("physical id", StringComparison.Ordinal)) socket = value;
            else if (line.StartsWith("core id", StringComparison.Ordinal)) cores.Add((socket, value));
        }
        return cores.Count > 0 ? cores.Count : processors > 0 ? processors : null;
    }

    /// <summary>One entry for each disk that can fill up. Snap packages are images that are always full, and a bind mount shows a disk twice.
    /// Read-only disks are often exactly as large as their content, so they would always seem full.</summary>
    public static List<(string Path, string Type)> Mounts(string[] mounts) =>
        [.. mounts.Select(l => l.Split(' ')).Where(m => m.Length >= 3)
            .Where(m => m[1] == "/" || (m[2] is "ext2" or "ext3" or "ext4" or "xfs" or "btrfs" or "zfs" or "f2fs" or "jfs" or "bcachefs" && !m[0].StartsWith("/dev/loop", StringComparison.Ordinal) && !(m.Length > 3 && m[3].Split(',').Contains("ro"))))
            .Select(m => (Source: m[0], Path: m[1].Replace("\\040", " "), Type: m[2]))
            .GroupBy(m => m.Source).Select(g => g.MinBy(m => m.Path.Length)).OrderBy(m => m.Path, StringComparer.Ordinal).Select(m => (m.Path, m.Type))];

    private static DiskInfo? Disk((string Path, string Type) mount)
    {
        try
        {
            var drive = new DriveInfo(mount.Path);
            return drive.TotalSize > 0 ? new DiskInfo(mount.Path, null, mount.Type, drive.TotalSize, drive.AvailableFreeSpace) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static List<NetworkInfo> Networks() =>
        [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && !n.Name.StartsWith("veth", StringComparison.Ordinal)) // One for each container, and they come and go.
            .Select(n => new NetworkInfo(n.Name, string.Join(':', n.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2"))),
                [.. n.GetIPProperties().UnicastAddresses.Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork || !a.IsIPv6LinkLocal).Select(a => a.ToString()).Order()]))
            .Where(n => n.Addresses.Count > 0).OrderBy(n => n.Name)];

    // ---- Software ----

    /// <param name="includeHidden">Windows can hide programs from its list. Linux has nothing like that.</param>
    public static List<SoftwareInfo> Software(bool includeHidden = false)
    {
        // A system has one of these. The others are missing and return nothing.
        if (File.Exists("/usr/bin/dpkg-query") && Platform.Run("dpkg-query", "-W", "-f", "${db:Status-Abbrev}\t${Package}\t${Version}\t${Maintainer}\n") is (0, { } debian)) return Packages(debian.Split('\n').Where(l => l.StartsWith("ii", StringComparison.Ordinal)).Select(l => l[(l.IndexOf('\t') + 1)..]));
        if (File.Exists("/usr/bin/rpm") && Platform.Run("rpm", "-qa", "--qf", "%{NAME}\t%{VERSION}-%{RELEASE}\t%{VENDOR}\n") is (0, { } red)) return Packages(red.Split('\n').Where(l => !l.StartsWith("gpg-pubkey", StringComparison.Ordinal)));
        if (File.Exists("/usr/bin/pacman") && Platform.Run("pacman", "-Q") is (0, { } arch)) return Packages(arch.Split('\n').Select(l => l.Replace(' ', '\t')));
        return [];
    }

    /// <summary>Lines with name, version and publisher.</summary>
    public static List<SoftwareInfo> Packages(IEnumerable<string> lines) =>
        [.. lines.Select(l => l.Split('\t')).Where(c => c.Length >= 2 && c[0].Length > 0)
            .Select(c => new SoftwareInfo(c[0], c[1], c.Length > 2 && c[2] is not ("" or "(none)") ? Publisher(c[2]) : null, null)).Distinct()
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Version, StringComparer.Ordinal)];

    /// <summary>"Ubuntu Developers &lt;address&gt;" without the address.</summary>
    private static string Publisher(string text) => text.IndexOf('<') is > 1 and var mail ? text[..mail].Trim() : text;
}
