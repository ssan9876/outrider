using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Beacon.Contracts;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

/// <param name="Error">Set when the update failed. The server hears of it at the next check-in.</param>
public sealed record UpdateState(string Version, string Program, DateTimeOffset StartedAt, string? Error = null);

/// <summary>
/// Replaces the agent with a newer one. Installing stops this service, so a copy of the current program does the work from outside.
/// It stays until the new agent has checked in, and puts the old one back if that does not happen.
/// </summary>
public sealed class SelfUpdater(AgentStore store, ILogger log)
{
    private static readonly TimeSpan MaxDuration = TimeSpan.FromHours(2);
    private Task _task = Task.CompletedTask;
    public static string Architecture { get; } = RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";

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
        if (offer is null || !_task.IsCompleted || !WindowsServiceHelpers.IsWindowsService()) return;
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
            using var process = Process.Start(new ProcessStartInfo(files.Previous, ["apply-update", "--data-dir", store.Directory]) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = files.Directory })!;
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

    private static async Task<string?> InstallAsync(UpdateFiles files, UpdateState state)
    {
        // The self-service page of a signed-in person runs from the same file, which Windows could then not replace.
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(state.Program)))
            using (process)
                try { if (process.SessionId != 0) process.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        for (var attempt = 1; ; attempt++)
        {
            using var installer = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                ["/i", files.Installer, "/qn", "/norestart", "/l*v", Path.Combine(files.Directory, "install.log")]) { UseShellExecute = false, CreateNoWindow = true })!;
            await installer.WaitForExitAsync();
            if (installer.ExitCode == 1618 && attempt < 20) // Another installation is running.
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                continue;
            }
            if (installer.ExitCode is not (0 or 3010 or 1641)) return $"The installer ended with exit code {installer.ExitCode}. The previous version stays.";
            return FileVersionInfo.GetVersionInfo(state.Program).ProductVersion == state.Version ? null : "Windows was still using the old program. The new one takes over after a restart.";
        }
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

    private static async Task RestoreAsync(UpdateFiles files, UpdateState state)
    {
        try
        {
            using var service = new ServiceController(Commands.ServiceName);
            if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)) service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(45));
        }
        catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException) { }
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(state.Program)))
            using (process)
                try { process.Kill(); process.WaitForExit(10_000); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        for (var attempt = 1; ; attempt++)
            try { File.Copy(files.Previous, state.Program, overwrite: true); return; }
            catch (Exception e) when (attempt < 20 && e is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
    }

    private static void StartService()
    {
        try
        {
            using var service = new ServiceController(Commands.ServiceName);
            if (service.Status == ServiceControllerStatus.Stopped) service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
        }
        catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException) { }
    }
}

public sealed class UpdateFiles
{
    public string Directory { get; }
    public string Installer => Path.Combine(Directory, "agent.msi");
    /// <summary>The program that was running before. It is also the copy that installs.</summary>
    public string Previous => Path.Combine(Directory, "previous-agent.exe");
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
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory).Where(f => !f.EndsWith("install.log", StringComparison.Ordinal)))
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // The copy is still running. It goes at the next check-in.
    }
}
