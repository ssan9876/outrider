using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Beacon.Contracts;

/// <summary>
/// One script, one piece of software or one round of updates for one device. The signature covers everything that matters, including the device, so an order cannot be altered,
/// sent to another device or used after it expires. The agent also remembers finished orders, so none runs twice.
/// </summary>
/// <param name="Question">Questions only read information. Anything else is an action.</param>
/// <param name="SignerPem">A certificate for signing jobs, issued by the server's private CA.</param>
/// <param name="Software">A <see cref="SoftwareOrder"/> as text. The script is then empty. Needs agent 0.5.</param>
/// <param name="Patches">A <see cref="PatchOrder"/> as text. The script is then empty. Needs agent 0.6.</param>
/// <param name="Attempt">Not signed, but only attempts up to the signed maximum are accepted, each once.</param>
public sealed record JobOrder(Guid JobId, bool Question, string Script, int TimeoutSeconds, DateTimeOffset ExpiresAt, string Signature, string SignerPem,
    string? Software = null, int Attempt = 1, string? Patches = null)
{
    /// <summary>Code signing. Device and server certificates lack it, so they cannot sign jobs.</summary>
    public const string SignerUsage = "1.3.6.1.5.5.7.3.3";

    public static byte[] SignedBytes(Guid jobId, Guid deviceId, bool question, string script, int timeoutSeconds, DateTimeOffset expiresAt, string? software = null, string? patches = null) =>
        Encoding.UTF8.GetBytes(string.Join('\n', "beacon-job-v1", jobId, deviceId, patches is not null ? "patches" : software is not null ? "software" : question ? "question" : "action", timeoutSeconds,
            expiresAt.ToUnixTimeSeconds(), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(patches ?? software ?? script)))));

    /// <summary>Why a device must refuse this order, or null when it may run.</summary>
    public string? Problem(Guid deviceId, string caPem, DateTimeOffset now)
    {
        try
        {
            if (Signer.Problem(SignerPem, caPem, SignedBytes(JobId, deviceId, Question, Script, TimeoutSeconds, ExpiresAt, Software, Patches), Signature) is { } problem) return problem;
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return "The signature cannot be read."; }
        return now >= ExpiresAt ? "It has expired, or this PC's clock is wrong." : null;
    }
}

/// <summary>Checks what the server signed for its devices.</summary>
public static class Signer
{
    /// <summary>Returns null when the server's own certificate signed exactly these bytes. Throws when something cannot be read.</summary>
    public static string? Problem(string signerPem, string caPem, byte[] signed, string signature)
    {
        using var ca = X509Certificate2.CreateFromPem(caPem);
        using var signer = X509Certificate2.CreateFromPem(signerPem);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(JobOrder.SignerUsage));
        if (!chain.Build(signer)) return "The signing certificate is not trusted, or this PC's clock is wrong.";
        using var key = signer.GetECDsaPublicKey();
        return key is not null && key.VerifyData(signed, Convert.FromBase64String(signature), HashAlgorithmName.SHA256) ? null : "The signature is not valid for this device.";
    }
}

/// <param name="Stop">Running scripts that should end now. Agents before 0.8 ignore it.</param>
public sealed record WorkResponse(List<JobOrder> Jobs, List<Guid>? Stop = null);

/// <param name="ExitCode">Null when the script did not finish by itself. Error then says why.</param>
/// <param name="Succeeded">The device's own verdict for software, where other exit codes can also mean success. Null means: exit code 0.</param>
/// <param name="Note">For example "Already installed".</param>
/// <param name="Requeue">The PC stopped while it was still preparing. Nothing was installed, so the same attempt may be sent again.</param>
/// <param name="Patches">What happened to each update.</param>
/// <param name="Cancelled">The server ended the job before the installation began.</param>
public sealed record JobResult(int? ExitCode, string Output, bool Truncated, string? Error, long DurationMs,
    bool? Succeeded = null, string? Note = null, bool RestartNeeded = false, bool Requeue = false, bool Cancelled = false, List<PatchOutcome>? Patches = null)
{
    public const int MaxActionOutput = 64 * 1024;
    public const int MaxQuestionOutput = 16 * 1024;
}
