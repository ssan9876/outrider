using Beacon.Contracts;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

/// <summary>Updates of the system. Not available on Linux yet, so the server sends no such work. If it did, it is refused.</summary>
public sealed class SystemUpdater(AgentStore store, ILogger log)
{
    public bool Restarting => false;
    public Task ScanRegularlyAsync(Func<ServerClient> connect, CancellationToken stop) => Task.Delay(Timeout.Infinite, stop);
    public Task<(JobResult Result, bool Restart)> RunAsync(JobOrder order, PatchOrder patches, ServerClient client, Action installing, CancellationToken stop)
    {
        log.LogWarning("Refused job {JobId} in {Directory}: this agent cannot install updates.", order.JobId, store.Directory);
        return Task.FromResult((new JobResult(null, "", false, "The Linux agent cannot install updates yet.", 0, Succeeded: false), false));
    }
    public void ExpectRestart(int noticeMinutes) { }
    public void Restart(int noticeMinutes) { }
}

/// <summary>Not available on Linux yet, like updates.</summary>
public sealed class SoftwareInstaller(string directory, ServerClient client, ILogger log, Action installing)
{
    public static void CleanUp(string directory) { }
    public Task<JobResult> RunAsync(JobOrder order, SoftwareOrder software, CancellationToken stop)
    {
        _ = (directory, client, installing);
        log.LogWarning("Refused job {JobId}: this agent cannot install software.", order.JobId);
        return Task.FromResult(new JobResult(null, "", false, "The Linux agent cannot install software yet.", 0, Succeeded: false));
    }
}
