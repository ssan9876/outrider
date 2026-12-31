using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beacon.Contracts;

/// <summary>What happens when updates need a restart. A restart only ever begins inside the allowed time.</summary>
public enum RestartMode { Never, WhenSignedOut, Always }

/// <summary>Travels as signed text inside a <see cref="JobOrder"/>. The updates themselves come from Microsoft or the company's update server.</summary>
/// <param name="Updates">Windows Update's own IDs, or on Linux IDs made from system, source package and version. The device installs those it is missing. Empty means: only look for updates, and restart if allowed.</param>
/// <param name="NoticeMinutes">How long signed-in people are warned before a restart.</param>
/// <param name="Until">No installation and no restart begins after this.</param>
public sealed record PatchOrder(List<Guid> Updates, RestartMode Restart, int NoticeMinutes, DateTimeOffset Until)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static PatchOrder Parse(string text) => JsonSerializer.Deserialize<PatchOrder>(text, Json) ?? throw new JsonException("Empty patch order.");
}

/// <param name="Category">One of <see cref="UpdateCategories"/>.</param>
/// <param name="Optional">Previews and other updates that Windows only offers to people who look for them.</param>
/// <param name="RestartNeeded">Installed, but it takes effect after a restart.</param>
public sealed record UpdateInfo(Guid Id, string Title, string? Kb, string Category, string? Severity, long SizeBytes, DateTimeOffset? ReleasedAt, bool Optional, bool RestartNeeded);

/// <summary>
/// IDs of Linux updates follow from the system, source package and version, so every device calls the same update the same. The title holds all three,
/// so the server can check them, and a device cannot use the ID of something else.
/// </summary>
public static class LinuxUpdates
{
    public static string Title(string system, string source, string version) => $"{source} {version} ({system})";

    public static Guid Id(string system, string source, string version)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"outrider-linux-update\n{system}\n{source}\n{version}")).AsSpan(0, 16);
        bytes[6] = (byte)(bytes[6] & 0x0F | 0x80); // Marks it as a made-up ID (version 8).
        bytes[8] = (byte)(bytes[8] & 0x3F | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>Microsoft's own IDs are never of this version.</summary>
    public static bool IsLinuxId(Guid id) => id.Version == 8;

    public static bool Matches(Guid id, string title)
    {
        // Names and versions of packages have no spaces. The name of a system can.
        var parts = title.Split(' ', 3);
        return parts.Length == 3 && parts[2] is ['(', .. var system, ')'] && Id(system, parts[0], parts[1]) == id;
    }
}

public static class UpdateCategories
{
    public const string Security = "Security", Critical = "Critical", Rollup = "Rollup", Feature = "Feature", Other = "Other";
    public static readonly string[] All = [Security, Critical, Rollup, Feature, Other];
}

/// <summary>What a device is missing. Malware definitions are left out: they change several times a day and Windows keeps them current itself.</summary>
/// <param name="Manager">Another product that already controls updates on this PC.</param>
/// <param name="Warning">The list is good, but may lack something, for example because one of several package sources did not answer.</param>
/// <param name="UpdateServer">Set when policy sends this PC to a company update server (WSUS).</param>
public sealed record PatchReport(List<UpdateInfo> Missing, bool RestartPending, string? Manager, string? UpdateServer, string? Error, string? Warning = null);

public sealed record PatchOutcome(Guid Id, bool Succeeded, string? Error, bool RestartNeeded);
