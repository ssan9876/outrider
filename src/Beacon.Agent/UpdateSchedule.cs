using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

public static class UpdateSchedule
{
    private static readonly TimeSpan ScanAge = TimeSpan.FromHours(6);

    /// <summary>Scans soon after the start, which is also after a restart, and then every few hours.</summary>
    public static async Task RunAsync(Func<Task> scan, ILogger log, CancellationToken stop)
    {
        var wait = TimeSpan.FromSeconds(Random.Shared.Next(60, 240));
        while (true)
        {
            await Task.Delay(wait, stop);
            wait = ScanAge * (0.8 + Random.Shared.NextDouble() * 0.4);
            try { await scan(); }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                log.LogWarning("The update scan could not be sent and will be repeated: {Message}", (e.InnerException ?? e).Message);
                wait = TimeSpan.FromMinutes(Random.Shared.Next(15, 45));
            }
        }
    }
}
