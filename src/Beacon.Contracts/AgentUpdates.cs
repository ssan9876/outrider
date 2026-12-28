using System.Security.Cryptography;
using System.Text;

namespace Beacon.Contracts;

/// <summary>A newer agent that a device should install. It is signed like a job, so a changed file or version is refused.</summary>
/// <param name="Architecture">x64 or arm64, as in the installer's name.</param>
public sealed record AgentUpdate(string Version, string Architecture, string Sha256, long Size, string Signature, string SignerPem)
{
    public static byte[] SignedBytes(string version, string architecture, string sha256, long size) =>
        Encoding.UTF8.GetBytes(string.Join('\n', "beacon-agent-update-v1", version, architecture, sha256, size));

    /// <summary>Why a device must refuse this update, or null when it may be installed. Going back to an older agent is never allowed.</summary>
    public string? Problem(string caPem, string currentVersion, string architecture)
    {
        if (Architecture != architecture) return "It is for another processor type.";
        if (!System.Version.TryParse(Version, out var next) || !System.Version.TryParse(currentVersion.Split('-', '+')[0], out var current) || next <= current) return "It is not newer than this agent.";
        try { return Signer.Problem(SignerPem, caPem, SignedBytes(Version, Architecture, Sha256, Size), Signature); }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return "The signature cannot be read."; }
    }
}

/// <summary>Sent once with a check-in, after an update did not work.</summary>
public sealed record AgentUpdateFailure(string Version, string Error);
