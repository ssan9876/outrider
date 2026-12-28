namespace Beacon.Agent;

/// <summary>Recorded when the agent is installed into a reference image. While it exists the agent contacts nobody.</summary>
public sealed record ImageSeal(string? HardwareId, string? MachineSid)
{
    /// <summary>
    /// Decides whether this is now a deployed PC. Different hardware means the image was copied to another machine.
    /// A different machine SID means Windows was generalized with sysprep. Neither changes when the reference PC just restarts.
    /// A value that cannot be read never counts as a change.
    /// </summary>
    public string? ReleaseReason(string? hardwareId, string? machineSid, bool setupFinished) =>
        !setupFinished ? null
        : HardwareId is not null && hardwareId is not null && HardwareId != hardwareId ? "this is different hardware"
        : MachineSid is not null && machineSid is not null && MachineSid != machineSid ? "the system was generalized"
        : null;
}
