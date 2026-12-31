using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Beacon.Contracts;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

/// <summary>
/// Keeps a request open to the server, runs the scripts, installers and updates it sends, and reports the results. Every order is written down before
/// it starts. That way none runs twice, even after a crash or when the server sends it again, and no result is lost.
/// </summary>
/// <param name="softwareChanged">Called after an installation, so that the inventory is updated soon.</param>
public sealed class JobRunner(AgentStore store, Func<AgentConfig, ServerClient> connect, SystemUpdater updater, ILogger log, Action softwareChanged)
{
    /// <summary>Result is null while the script runs. Reported entries stay until the order can no longer be valid.</summary>
    /// <param name="Preparing">Software only: nothing has been installed yet, so the attempt is not used up.</param>
    private sealed record Entry(Guid JobId, DateTimeOffset ExpiresAt, JobResult? Result, bool Reported, int Attempt = 1, bool Preparing = false);

    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    private readonly string _directory = Path.Combine(store.Directory, "jobs");
    private readonly ConcurrentDictionary<string, byte> _running = new();
    /// <summary>Lets the server end a script that is running.</summary>
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _scripts = new();
    private readonly SemaphoreSlim _reporting = new(1, 1);
    /// <summary>Windows cannot replace a file while it is being read, so reading and writing take turns.</summary>
    private readonly Lock _files = new();

    public async Task RunAsync(CancellationToken stop)
    {
        Directory.CreateDirectory(_directory);
        foreach (var script in Directory.EnumerateFiles(_directory, "*" + Platform.ScriptExtension)) TryDelete(script);
        SoftwareInstaller.CleanUp(SoftwareDirectory);
        foreach (var (path, entry) in Entries().Where(e => e.Entry.Result is null))
            Save(path, entry with { Result = entry.Preparing ? new JobResult(null, "", false, null, 0, Requeue: true)
                : new JobResult(null, "", false, "The agent or the PC stopped while this was running, so its result is unknown.", 0) });

        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                // Its own connection: the check-in replaces its client whenever something fails.
                using var client = connect(store.LoadConfig()!);
                while (true)
                {
                    await ReportAsync(client, stop);
                    var work = await client.PostAsync<object, WorkResponse>("/agent/work", new { }, stop);
                    foreach (var order in work.Jobs) Accept(order, stop);
                    foreach (var id in work.Stop ?? []) End(id);
                    failures = 0;
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                failures++;
                var delay = Math.Min(MaxBackoff.TotalSeconds, 5 * Math.Pow(2, Math.Min(failures, 10) - 1)) * (0.75 + Random.Shared.NextDouble() / 2);
                if (failures is 1 or 5) log.LogWarning("The live connection failed: {Message} Trying again.", (e.InnerException ?? e).Message);
                await Task.Delay(TimeSpan.FromSeconds(delay), stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private void End(Guid job)
    {
        // Not running any more, or not yet. The server repeats this until it has a result.
        if (!_scripts.TryGetValue(job, out var script)) return;
        log.LogInformation("Ending job {JobId}, as the server asked.", job);
        try { script.Cancel(); }
        catch (ObjectDisposedException) { } // It finished at this moment.
    }

    private volatile bool _paused;
    /// <summary>Stops accepting work, so that the agent can be replaced. Returns false while something is running.</summary>
    public bool TryPause()
    {
        _paused = true;
        return _running.IsEmpty || (_paused = false);
    }
    public void Resume() => _paused = false;

    private void Accept(JobOrder order, CancellationToken stop)
    {
        if (_paused || (updater.Restarting && !order.Question)) return; // The server sends it again after a minute.
        // The server sends an order again when it saw no answer, so knowing it already is normal.
        var path = PathOf(order);
        if (File.Exists(path) || File.Exists(Path.Combine(_directory, $"{order.JobId}.json")) || !_running.TryAdd(path, 0)) return;
        if (_paused) { _running.TryRemove(path, out _); return; }
        _ = Task.Run(async () =>
        {
            try { await HandleAsync(order, path, stop); }
            catch (Exception) when (stop.IsCancellationRequested) { }
            catch (Exception e) { log.LogError("Job {JobId} failed: {Message}", order.JobId, e.Message); }
            finally { _running.TryRemove(path, out _); }
        }, CancellationToken.None);
    }

    private async Task HandleAsync(JobOrder order, string path, CancellationToken stop)
    {
        var config = store.LoadConfig()!;
        using var client = connect(config);
        var problem = order.Problem(store.LoadState()!.DeviceId, config.ServerCaPem, DateTimeOffset.UtcNow);
        var software = problem is null && order.Software is not null ? SoftwareOrder.Parse(order.Software) : null;
        var patches = problem is null && order.Patches is not null ? PatchOrder.Parse(order.Patches) : null;
        if (order.Attempt < 1 || order.Attempt > (software?.MaxAttempts ?? 1)) problem ??= "It allows no further attempt.";
        if (problem is not null)
        {
            log.LogWarning("Refused job {JobId}: {Reason}", order.JobId, problem);
            await client.PostAsync(ResultUrl(order.JobId, order.Attempt), new JobResult(null, "", false, $"The agent refused this. {problem}", 0), stop);
            return;
        }
        var entry = new Entry(order.JobId, order.ExpiresAt, null, false, order.Attempt, Preparing: software is not null || patches is not null);
        Save(path, entry);
        if (!order.Question)
        {
            try { await client.PostAsync($"/agent/jobs/{order.JobId}/started", new { }, stop); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict)
            {
                await FinishAsync(client, path, entry, new JobResult(null, "", false, "Cancelled before it started.", 0, Cancelled: true), stop);
                return;
            }
            catch (RejectedException)
            {
                await FinishAsync(client, path, entry, new JobResult(null, "", false, "The server no longer accepts this device, so it did not start.", 0), stop);
                return;
            }
            // Without a result the server would send nothing else until this order expires.
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !stop.IsCancellationRequested) { } // The order is valid, so a network fault does not stop it.
            log.LogInformation("Running job {JobId}.", order.JobId);
        }
        if (patches is not null)
        {
            var (outcome, restart) = await updater.RunAsync(order, patches, client, () => Save(path, entry = entry with { Preparing = false }), stop);
            if (outcome.Patches?.Count > 0) softwareChanged();
            if (restart) updater.ExpectRestart(patches.NoticeMinutes); // Before the result, because the server may answer it with more work.
            await FinishAsync(client, path, entry, outcome, stop);
            if (restart) updater.Restart(patches.NoticeMinutes);
            return;
        }
        if (software is not null)
        {
            var installer = new SoftwareInstaller(SoftwareDirectory, client, log, () => Save(path, entry = entry with { Preparing = false }));
            var outcome = await installer.RunAsync(order, software, stop);
            if (outcome.ExitCode is not null) softwareChanged();
            await FinishAsync(client, path, entry, outcome, stop);
            return;
        }

        var script = Path.Combine(_directory, order.JobId + Platform.ScriptExtension);
        JobResult result;
        using var cancel = new CancellationTokenSource();
        if (!order.Question) _scripts[order.JobId] = cancel;
        try
        {
            await File.WriteAllTextAsync(script, order.Script, Platform.ScriptEncoding, stop);
            result = await ScriptRunner.RunAsync(script, order.TimeoutSeconds, order.Question ? JobResult.MaxQuestionOutput : JobResult.MaxActionOutput, stop, cancel.Token);
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { result = new JobResult(null, "", false, $"The script could not run: {e.Message}", 0); }
        finally
        {
            _scripts.TryRemove(order.JobId, out _);
            TryDelete(script);
        }
        await FinishAsync(client, path, entry, result, stop, quiet: order.Question);
    }

    private async Task FinishAsync(ServerClient client, string path, Entry entry, JobResult result, CancellationToken stop, bool quiet = false)
    {
        Save(path, entry with { Result = result });
        if (!quiet) log.LogInformation("Job {JobId} finished: {Result}", entry.JobId, result.Error ?? result.Note ?? $"exit code {result.ExitCode}");
        // If this fails, the main loop reports it after it has connected again.
        try { await ReportAsync(client, stop); }
        catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning("A result will be sent later: {Message}", e.Message); }
    }

    /// <summary>Sends finished results that the server has not confirmed yet, and forgets old orders.</summary>
    private async Task ReportAsync(ServerClient client, CancellationToken stop)
    {
        await _reporting.WaitAsync(stop);
        try
        {
            foreach (var (path, entry) in Entries())
            {
                if (entry.Reported)
                {
                    // Until then the order could still be delivered again. A day covers a clock that was corrected.
                    if (entry.ExpiresAt < DateTimeOffset.UtcNow.AddDays(-1)) File.Delete(path);
                    continue;
                }
                if (entry.Result is null) continue;
                try { await client.PostAsync(ResultUrl(entry.JobId, entry.Attempt), entry.Result, stop); }
                catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) { } // The server will never accept it.
                // Nothing was installed, so the server may send this attempt again and it must not look finished.
                if (entry.Result.Requeue) { File.Delete(path); continue; }
                Save(path, entry with { Reported = true, Result = new JobResult(entry.Result.ExitCode, "", false, null, entry.Result.DurationMs) });
            }
        }
        finally { _reporting.Release(); }
    }

    // ---- The record on disk ----

    private string SoftwareDirectory => Path.Combine(store.Directory, "software");
    private static string ResultUrl(Guid job, int attempt) => $"/agent/jobs/{job}/result?attempt={attempt}";

    /// <summary>The device is part of the name: after enrolling again or merging records, the same deployment is new for this PC.</summary>
    private string PathOf(JobOrder order) => Path.Combine(_directory, $"{order.JobId:N}-{order.Attempt}-{store.LoadState()!.DeviceId:N}.json");

    private List<(string Path, Entry Entry)> Entries()
    {
        lock (_files)
        {
            var entries = new List<(string, Entry)>();
            foreach (var file in Directory.EnumerateFiles(_directory, "*.json").ToList())
                try { if (AgentStore.Load<Entry>(file) is { } entry) entries.Add((file, entry)); }
                catch (JsonException) { } // Damaged by a power cut. It stays, because it still proves that this order was started.
            return entries;
        }
    }

    private void Save(string path, Entry entry)
    {
        lock (_files) AgentStore.Save(path, entry);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Still in use; removed at the next start.
    }
}
