using System.Collections.Concurrent;

namespace Beacon.Server.Jobs;

/// <summary>Wakes the open request of a device when there may be work for it. Holds nothing that matters after a restart.</summary>
public sealed class WorkSignal
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<bool>> _waiting = new();

    /// <summary>The result is true for possible work, and false when a newer request from the same device took over.</summary>
    public TaskCompletionSource<bool> Listen(Guid device)
    {
        var mine = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting.AddOrUpdate(device, mine, (_, old) => { old.TrySetResult(false); return mine; });
        return mine;
    }

    public void Leave(Guid device, TaskCompletionSource<bool> mine) => _waiting.TryRemove(new(device, mine));

    public void Wake(Guid device)
    {
        if (_waiting.TryRemove(device, out var waiting)) waiting.TrySetResult(true);
    }

    public bool IsConnected(Guid device) => _waiting.ContainsKey(device);
}
