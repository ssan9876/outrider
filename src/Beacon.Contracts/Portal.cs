namespace Beacon.Contracts;

/// <summary>What the self-service portal on a PC asks its server. The agent fills in the person, as Windows confirmed them.</summary>
/// <param name="PackageId">The app to install, or null to only list the apps.</param>
public sealed record PortalQuery(string UserSid, string UserName, Guid? PackageId = null, string? Reason = null);

/// <param name="Incomplete">Some apps may be missing, because the person's groups could not be looked up.</param>
/// <param name="Error">Why a request was not accepted, in words for the person.</param>
public sealed record PortalView(string Device, bool RestartPending, bool Incomplete, List<PortalApp> Apps, string? Error = null)
{
    public static PortalView Failed(string error) => new(Environment.MachineName, false, false, [], error);
}

public sealed record PortalApp(Guid Id, string Name, string Version, string Description, long SizeBytes, bool NeedsApproval, string State, string? Note);

public static class PortalStates
{
    public const string Available = "Available", Waiting = "Waiting", Declined = "Declined", Installing = "Installing", Installed = "Installed", Failed = "Failed";
}
