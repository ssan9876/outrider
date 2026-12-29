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
