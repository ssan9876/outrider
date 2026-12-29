using System.IO.Enumeration;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beacon.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<DetectionKind>))]
public enum DetectionKind
{
    /// <summary>A name in Windows' list of installed programs, or a package on Linux. "*" stands for any text.</summary>
    Program,
    /// <summary>A file or folder. Environment variables such as %ProgramFiles% are allowed.</summary>
    File,
    /// <summary>A PowerShell or shell script that ends with exit code 0 when the software is installed.</summary>
    Script,
}

/// <summary>How a device tells whether the software is installed.</summary>
public sealed record Detection(DetectionKind Kind, string Value, string? MinimumVersion = null)
{
    public static bool NameMatches(string pattern, string name) => FileSystemName.MatchesSimpleExpression(pattern.Trim(), name.Trim(), ignoreCase: true);

    /// <summary>Compares number by number, so 25.10 is newer than 25.9 and 25 equals 25.0. An unknown version is not enough.</summary>
    public static bool VersionIsEnough(string? installed, string? minimum)
    {
        if (string.IsNullOrWhiteSpace(minimum)) return true;
        if (Numbers(installed) is not { Count: > 0 } have || Numbers(minimum) is not { Count: > 0 } need) return false;
        for (var i = 0; i < Math.Max(have.Count, need.Count); i++)
        {
            var difference = have.ElementAtOrDefault(i).CompareTo(need.ElementAtOrDefault(i));
            if (difference != 0) return difference > 0;
        }
        return true;
    }

    public static List<long>? Numbers(string? version)
    {
        var numbers = new List<long>();
        // Linux packages can have an epoch in front, as in "1:9.6". People do not know it, so it does not count.
        if (version?.IndexOf(':') is > 0 and var colon && version[..colon].Trim().All(char.IsAsciiDigit)) version = version[(colon + 1)..];
        foreach (var part in (version ?? "").Trim().TrimStart('v', 'V').Split('.', ',', '-', '+', ' '))
        {
            var digits = new string([.. part.TakeWhile(char.IsAsciiDigit)]);
            if (digits.Length == 0 || !long.TryParse(digits, out var number)) break;
            numbers.Add(number);
        }
        return numbers;
    }
}

/// <summary>
/// What a device installs or removes. It travels as text inside a <see cref="JobOrder"/> and the signature covers that text,
/// including the file's hash, so neither the command nor the file can be swapped.
/// </summary>
/// <param name="FileName">Null when only a command runs.</param>
/// <param name="SuccessCodes">In addition to 0, 3010 and 1641.</param>
/// <param name="MaxAttempts">Each attempt up to this number may run once.</param>
public sealed record SoftwareOrder(string Name, string Version, bool Uninstall, string? FileName, long FileSize, string? Sha256, string Command,
    Detection? Detection, List<int> SuccessCodes, int MaxAttempts)
{
    public static SoftwareOrder Parse(string json) => JsonSerializer.Deserialize<SoftwareOrder>(json, JsonSerializerOptions.Web)!;
    public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    /// <summary>An archive is unpacked first, for installers that consist of many files.</summary>
    public static bool IsArchive(string name, bool linux) =>
        (linux ? new[] { ".zip", ".tar.gz", ".tgz", ".tar" } : [".zip"]).Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));
}

public sealed record ProgressReport(int Attempt, string Text);
