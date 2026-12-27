using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Beacon.Contracts;
using Microsoft.Win32;

namespace Beacon.Agent;

public static class InventoryCollector
{
    public static InventoryReport Collect()
    {
        var system = First("SELECT Manufacturer, Model, Domain, PartOfDomain, TotalPhysicalMemory FROM Win32_ComputerSystem");
        var bios = First("SELECT SerialNumber, SMBIOSBIOSVersion FROM Win32_BIOS");
        var cpu = First("SELECT Name, NumberOfCores FROM Win32_Processor");
        using var version = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var inventory = new Inventory
        {
            OsName = OsName(),
            OsVersion = version?.GetValue("DisplayVersion") as string,
            OsBuild = $"{version?.GetValue("CurrentBuildNumber")}.{version?.GetValue("UBR")}",
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            Domain = Get<bool?>(system, "PartOfDomain") == true ? Text(system, "Domain") : null,
            Manufacturer = Text(system, "Manufacturer"),
            Model = Text(system, "Model"),
            SerialNumber = Text(bios, "SerialNumber"),
            BiosVersion = Text(bios, "SMBIOSBIOSVersion"),
            Cpu = Text(cpu, "Name"),
            CpuCores = (int?)Get<uint?>(cpu, "NumberOfCores"),
            MemoryBytes = (long?)Get<ulong?>(system, "TotalPhysicalMemory"),
            Disks = Disks(),
            Networks = Networks(),
            Software = Software(),
            Patches = [.. Query("SELECT HotFixID, Description, InstalledOn FROM Win32_QuickFixEngineering")
                .Select(p => new PatchInfo(Text(p, "HotFixID") ?? "", Text(p, "Description"), Text(p, "InstalledOn")))
                .Where(p => p.Id.Length > 0).OrderBy(p => p.Id, StringComparer.Ordinal)],
        };
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inventory)));
        return new InventoryReport { Hash = hash, Inventory = inventory };
    }

    public static string? OsName() => Text(First("SELECT Caption FROM Win32_OperatingSystem"), "Caption")?.Replace("Microsoft ", "");

    public static string? LoggedOnUser() => Text(First("SELECT UserName FROM Win32_ComputerSystem"), "UserName");

    /// <summary>Firmware UUID, or null when the manufacturer left a placeholder that many PCs would share.</summary>
    public static string? HardwareId() =>
        Guid.TryParse(Text(First("SELECT UUID FROM Win32_ComputerSystemProduct"), "UUID"), out var id)
            && id != Guid.Empty && id != Guid.AllBitsSet && id != new Guid("03000200-0400-0500-0006-000700080009")
            ? id.ToString() : null;

    private static List<DiskInfo> Disks() =>
        [.. DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true })
            .Select(d => new DiskInfo(d.Name.TrimEnd('\\'), d.VolumeLabel, d.DriveFormat, d.TotalSize, d.AvailableFreeSpace))];

    private static List<NetworkInfo> Networks() =>
        [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => new NetworkInfo(n.Name, string.Join(':', n.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2"))),
                [.. n.GetIPProperties().UnicastAddresses.Select(a => a.Address)
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork || !a.IsIPv6LinkLocal).Select(a => a.ToString()).Order()]))
            .Where(n => n.Addresses.Count > 0).OrderBy(n => n.Name)];

    /// <summary>Reads the uninstall registry keys. Win32_Product is avoided because querying it can trigger MSI repairs.</summary>
    /// <param name="includeHidden">Also programs that do not appear in Windows' own list.</param>
    public static List<SoftwareInfo> Software(bool includeHidden = false)
    {
        var found = new HashSet<SoftwareInfo>();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var root = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (var name in root?.GetSubKeyNames() ?? [])
            {
                using var key = root!.OpenSubKey(name);
                if (key?.GetValue("DisplayName") is not string display || string.IsNullOrWhiteSpace(display)) continue;
                if (!includeHidden && (key.GetValue("SystemComponent") is 1 || key.GetValue("ParentKeyName") is not null)) continue;
                found.Add(new SoftwareInfo(display.Trim(), key.GetValue("DisplayVersion") as string,
                    key.GetValue("Publisher") as string, key.GetValue("InstallDate") as string));
            }
        }
        return [.. found.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Version, StringComparer.Ordinal)];
    }

    private static Dictionary<string, object?>? First(string wql) => Query(wql).FirstOrDefault();

    /// <summary>A broken WMI class leaves gaps in the inventory instead of stopping the agent.</summary>
    private static List<Dictionary<string, object?>> Query(string wql)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"root\cimv2"), new ObjectQuery(wql),
                new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(30), ReturnImmediately = true });
            using var results = searcher.Get();
            var rows = new List<Dictionary<string, object?>>();
            foreach (var item in results)
                using (item)
                    rows.Add(item.Properties.Cast<PropertyData>().ToDictionary(p => p.Name, p => (object?)p.Value));
            return rows;
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException) { return []; }
    }

    private static T? Get<T>(Dictionary<string, object?>? row, string name) => row?.GetValueOrDefault(name) is T value ? value : default;
    private static string? Text(Dictionary<string, object?>? row, string name) =>
        row?.GetValueOrDefault(name)?.ToString()?.Trim() is { Length: > 0 } text ? text : null;
}
