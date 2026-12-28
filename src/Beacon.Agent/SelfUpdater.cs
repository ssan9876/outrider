using System.Diagnostics;
using Beacon.Contracts;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

/// <param name="Error">Set when the update failed. The server hears of it at the next check-in.</param>
public sealed record UpdateState(string Version, string Program, DateTimeOffset StartedAt, string? Error = null);

/// <summary>
/// Replaces the agent with a newer one. Installing stops this service, so a copy of the current program does the work from outside.
/// It stays until the new agent has checked in, and puts the old one back if that does not happen.
/// </summary>
public sealed partial class SelfUpdater(AgentStore store, ILogger log)
{
    private static readonly TimeSpan MaxDuration = TimeSpan.FromHours(2);
    private Task _task = Task.CompletedTask;

    // ---- In the service ----

    /// <summary>What to tell the server about an earlier attempt.</summary>
    public AgentUpdateFailure? Failure()
    {
        if (!_task.IsCompleted || UpdateFiles.Of(store).Load() is not { } state || state.Version == AgentWorker.Version) return null;
        if (state.Error is not null) return new(state.Version, state.Error);
        // The copy that installs gives up long before this, so it was cut off.
        return DateTimeOffset.UtcNow - state.StartedAt > MaxDuration ? new(state.Version, "The update was interrupted.") : null;
    }

    /// <summary>Called after every successful check-in. For a new agent this is the proof that it works.</summary>
    /// <param name="offered">An update is on offer, so a file that is already here will be needed.</param>
    public void CheckedIn(AgentUpdateFailure? reported, bool offered)
    {
        var files = UpdateFiles.Of(store);
        if (reported is not null) files.Clear();
        else if (files.Load() is { } state)
        {
            if (state.Version == AgentWorker.Version && state.Error is null && DateTimeOffset.UtcNow - state.StartedAt < MaxDuration) File.WriteAllText(files.Healthy, AgentWorker.Version);
            else if (state.Version == AgentWorker.Version) files.Clear();
        }
        else if (_task.IsCompleted && !offered) files.Clear();
    }

    /// <param name="pause">Stops new work. Returns false while something is still running.</param>
    public void Consider(AgentUpdate? offer, Func<ServerClient> connect, Func<bool> pause, Action resume, CancellationToken stop)
    {
        if (offer is null || !_task.IsCompleted || !IsService) return;
        _task = Task.Run(async () =>
        {
            try { await RunAsync(offer, connect, pause, resume, stop); }
            catch (Exception) when (stop.IsCancellationRequested) { }
            catch (Exception e)
            {
                log.LogWarning("The agent could not be updated: {Message}", e.Message);
                UpdateFiles.Of(store).Save(new UpdateState(offer.Version, "", DateTimeOffset.UtcNow, e.Message));
            }
        }, CancellationToken.None);
    }

    private async Task RunAsync(AgentUpdate offer, Func<ServerClient> connect, Func<bool> pause, Action resume, CancellationToken stop)
    {
        if (offer.Problem(store.LoadConfig()!.ServerCaPem, AgentWorker.Version, Architecture) is { } problem) throw new InvalidDataException($"The agent refused the update. {problem}");
        var files = UpdateFiles.Of(store);
        using var client = connect();
        var installer = await new Downloader(client, files.Directory, _ => Task.CompletedTask).FetchAsync($"/agent/update/{offer.Architecture}", offer.Sha256, offer.Size, stop);
        if (!pause()) return; // Something is running. The server offers the update again, and the file is already here.
        try
        {
            log.LogInformation("Updating the agent from {Current} to {Next}.", AgentWorker.Version, offer.Version);
            File.Move(installer, files.Installer, overwrite: true);
            File.Copy(Environment.ProcessPath!, files.Previous, overwrite: true);
            File.Delete(files.Healthy);
            files.Save(new UpdateState(offer.Version, Environment.ProcessPath!, DateTimeOffset.UtcNow));
            using var process = Process.Start(Copy(files, store))!;
            await process.WaitForExitAsync(stop); // Normally this service is stopped first. If not, the update has failed.
            if (files.Load() is { Error: null } state) files.Save(state with { Error = $"The update ended unexpectedly (exit code {process.ExitCode})." });
        }
        finally { resume(); }
    }

    // ---- In the copy ----

    /// <summary>The command "apply-update", which only the service starts.</summary>
    public static async Task<int> ApplyAsync(AgentStore store)
    {
        var files = UpdateFiles.Of(store);
        if (files.Load() is not { Error: null } state || !File.Exists(files.Installer)) return 1;
        string? error;
        try
        {
            error = await new UpdateWatch
            {
                Install = () => InstallAsync(files, state),
                Healthy = () => File.Exists(files.Healthy),
                OldAgentConnects = () => ConnectsAsync(store),
                Restore = () => RestoreAsync(files, state),
            }.RunAsync();
        }
        catch (Exception e) { error = $"The update could not be completed. {e.Message}"; }
        if (error is null) files.Clear();
        else files.Save(state with { Error = error });
        StartService(); // Whatever happened, a PC must not be left without its agent.
        return error is null ? 0 : 1;
    }

    private static async Task<bool> ConnectsAsync(AgentStore store)
    {
        try
        {
            if (store.LoadConfig() is not { } config || store.LoadState() is not { } state || store.FindCertificate(state.CertThumbprint) is not { } certificate) return false;
            using var client = new ServerClient(config.ServerUrl, config.ServerCaPem, certificate);
            using var response = await client.GetAsync("/agent/ping", 0, default);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or RejectedException or OperationCanceledException or IOException) { return false; }
    }
}

public sealed class UpdateFiles
{
    public string Directory { get; }
    public string Installer => Path.Combine(Directory, SelfUpdater.InstallerName);
    /// <summary>The program that was running before. It is also the copy that installs.</summary>
    public string Previous => SelfUpdater.PreviousProgram(Directory);
    public string Healthy => Path.Combine(Directory, "healthy.txt");
    private string StatePath => Path.Combine(Directory, "update.json");

    private UpdateFiles(string directory) => Directory = directory;
    public static UpdateFiles Of(AgentStore store) => new(Path.Combine(store.Directory, "update"));

    public UpdateState? Load()
    {
        try { return AgentStore.Load<UpdateState>(StatePath); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public void Save(UpdateState state)
    {
        System.IO.Directory.CreateDirectory(Directory);
        AgentStore.Save(StatePath, state);
    }

    /// <summary>The log of the last installation stays, for finding out why something failed.</summary>
    public void Clear()
    {
        if (!System.IO.Directory.Exists(Directory)) return;
        File.Delete(StatePath);
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory).Where(f => !f.EndsWith("install.log", StringComparison.Ordinal)).Append(Previous))
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // The copy is still running. It goes at the next check-in.
    }
}
