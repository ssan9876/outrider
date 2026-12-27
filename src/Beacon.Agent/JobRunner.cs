using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Beacon.Contracts;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

/// <summary>
/// Keeps a request open to the server, runs the scripts it sends, and reports the results. Every order is written down before
/// it starts. That way none runs twice, even after a crash or when the server sends it again, and no result is lost.
/// </summary>
public sealed class JobRunner(AgentStore store, Func<AgentConfig, ServerClient> connect, ILogger log)
{
    /// <summary>Result is null while the script runs. Reported entries stay until the order can no longer be valid.</summary>
    private sealed record Entry(Guid JobId, DateTimeOffset ExpiresAt, JobResult? Result, bool Reported);

    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    private readonly string _directory = Path.Combine(store.Directory, "jobs");
    private readonly ConcurrentDictionary<Guid, byte> _running = new();
    private readonly SemaphoreSlim _reporting = new(1, 1);
    /// <summary>Windows cannot replace a file while it is being read, so reading and writing take turns.</summary>
    private readonly Lock _files = new();

    public async Task RunAsync(CancellationToken stop)
    {
        Directory.CreateDirectory(_directory);
        foreach (var script in Directory.EnumerateFiles(_directory, "*.ps1")) TryDelete(script);
        foreach (var entry in Entries().Where(e => e.Result is null))
            Save(entry with { Result = new JobResult(null, "", false, "The agent or the PC stopped while this was running, so its result is unknown.", 0) });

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
                    foreach (var order in (await client.PostAsync<object, WorkResponse>("/agent/work", new { }, stop)).Jobs) Accept(order, stop);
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

    private void Accept(JobOrder order, CancellationToken stop)
    {
        // The server sends an order again when it saw no answer, so knowing it already is normal.
        if (File.Exists(PathOf(order.JobId)) || !_running.TryAdd(order.JobId, 0)) return;
        _ = Task.Run(async () =>
        {
            try { await HandleAsync(order, stop); }
            catch (Exception) when (stop.IsCancellationRequested) { }
            catch (Exception e) { log.LogError("Job {JobId} failed: {Message}", order.JobId, e.Message); }
            finally { _running.TryRemove(order.JobId, out _); }
        }, CancellationToken.None);
    }

    private async Task HandleAsync(JobOrder order, CancellationToken stop)
    {
        var config = store.LoadConfig()!;
        using var client = connect(config);
        if (order.Problem(store.LoadState()!.DeviceId, config.ServerCaPem, DateTimeOffset.UtcNow) is { } problem)
        {
            log.LogWarning("Refused job {JobId}: {Reason}", order.JobId, problem);
            await client.PostAsync($"/agent/jobs/{order.JobId}/result", new JobResult(null, "", false, $"The agent refused this. {problem}", 0), stop);
            return;
        }
        var entry = new Entry(order.JobId, order.ExpiresAt, null, false);
        Save(entry);
        if (!order.Question)
        {
            try { await client.PostAsync($"/agent/jobs/{order.JobId}/started", new { }, stop); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict)
            {
                Save(entry with { Result = new JobResult(null, "", false, "Cancelled before it started.", 0), Reported = true });
                return;
            }
            catch (HttpRequestException) { } // The order is valid, so a network fault does not stop it.
            log.LogInformation("Running job {JobId}.", order.JobId);
        }

        var script = Path.Combine(_directory, $"{order.JobId}.ps1");
        JobResult result;
        try
        {
            // Windows PowerShell reads a file as UTF-8 only when it starts with a byte order mark.
            await File.WriteAllTextAsync(script, order.Script, new UTF8Encoding(true), stop);
            result = await ScriptRunner.RunAsync(script, order.TimeoutSeconds, order.Question ? JobResult.MaxQuestionOutput : JobResult.MaxActionOutput, stop);
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { result = new JobResult(null, "", false, $"The script could not run: {e.Message}", 0); }
        finally { TryDelete(script); }
        Save(entry with { Result = result });
        if (!order.Question) log.LogInformation("Job {JobId} finished: {Result}", order.JobId, result.Error ?? $"exit code {result.ExitCode}");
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
            foreach (var entry in Entries())
            {
                if (entry.Reported)
                {
                    // Until then the order could still be delivered again. A day covers a clock that was corrected.
                    if (entry.ExpiresAt < DateTimeOffset.UtcNow.AddDays(-1)) File.Delete(PathOf(entry.JobId));
                    continue;
                }
                if (entry.Result is null) continue;
                try { await client.PostAsync($"/agent/jobs/{entry.JobId}/result", entry.Result, stop); }
                catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) { } // The server will never accept it.
                Save(entry with { Reported = true, Result = new JobResult(entry.Result.ExitCode, "", false, null, entry.Result.DurationMs) });
            }
        }
        finally { _reporting.Release(); }
    }

    // ---- The record on disk ----

    private string PathOf(Guid job) => Path.Combine(_directory, $"{job}.json");

    private List<Entry> Entries()
    {
        lock (_files)
        {
            var entries = new List<Entry>();
            foreach (var file in Directory.EnumerateFiles(_directory, "*.json").ToList())
                try { if (AgentStore.Load<Entry>(file) is { } entry) entries.Add(entry); }
                catch (JsonException) { } // Damaged by a power cut. It stays, because it still proves that this order was started.
            return entries;
        }
    }

    private void Save(Entry entry)
    {
        lock (_files) AgentStore.Save(PathOf(entry.JobId), entry);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Still in use; removed at the next start.
    }
}
