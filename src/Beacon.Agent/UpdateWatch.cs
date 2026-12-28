using System.Diagnostics;

namespace Beacon.Agent;

/// <summary>Decides whether a new agent works. Portable, so it is tested on any system.</summary>
public sealed class UpdateWatch
{
    /// <summary>Returns what went wrong, when the old agent is still in place.</summary>
    public required Func<Task<string?>> Install { get; init; }
    /// <summary>The new agent has checked in.</summary>
    public required Func<bool> Healthy { get; init; }
    /// <summary>Whether the old program reaches the server right now. If it cannot either, the network is to blame and not the new agent.</summary>
    public required Func<Task<bool>> OldAgentConnects { get; init; }
    public required Func<Task> Restore { get; init; }
    public TimeSpan Patience { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Without a connection nothing can be decided. The new agent then simply stays.</summary>
    public TimeSpan GiveUp { get; init; } = TimeSpan.FromMinutes(50);

    public async Task<string?> RunAsync()
    {
        if (await Install() is { } problem) return problem;
        var clock = Stopwatch.StartNew();
        // Time counts only while the server can be reached.
        var reachable = TimeSpan.Zero;
        while (clock.Elapsed < GiveUp)
        {
            if (Healthy()) return null;
            var before = clock.Elapsed;
            var connects = await OldAgentConnects();
            await Task.Delay(Pause);
            reachable = connects ? reachable + (clock.Elapsed - before) : TimeSpan.Zero;
            if (reachable < Patience || Healthy()) continue;
            await Restore();
            return "The new version could not reach the server, so the previous one was put back.";
        }
        return null;
    }
}
