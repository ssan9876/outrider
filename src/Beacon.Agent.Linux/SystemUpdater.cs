using System.Diagnostics;
using Beacon.Contracts;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

/// <summary>
/// Looks for updates and installs approved ones with the system's own package tool. Downloads come from the sources that are set up on this
/// machine, and the tool checks their signatures.
/// </summary>
public sealed class SystemUpdater(AgentStore store, ILogger log)
{
    /// <summary>Work that has begun may finish after the window, but not without end.</summary>
    private static readonly TimeSpan Overtime = TimeSpan.FromHours(3);
    private readonly SemaphoreSlim _turn = new(1, 1);

    public Task ScanRegularlyAsync(Func<ServerClient> connect, CancellationToken stop) => UpdateSchedule.RunAsync(async () =>
    {
        using var client = connect();
        await ScanAsync(client, stop);
    }, log, stop);

    public async Task<PatchReport> ScanAsync(ServerClient client, CancellationToken stop)
    {
        await _turn.WaitAsync(stop);
        PatchReport report;
        try { report = (await OnOwnThread(() => Search(refresh: true)).WaitAsync(TimeSpan.FromHours(1), stop)).Report; }
        catch (TimeoutException) { report = new PatchReport([], RestartPending(), null, null, "The package tool did not answer within an hour."); }
        finally { _turn.Release(); }
        await client.PostAsync("/agent/patches", report, stop);
        return report;
    }

    /// <summary>For the command line.</summary>
    public static PatchReport ScanNow() => Search(refresh: true).Report;

    private static (PatchReport Report, List<SystemUpdate> Updates) Search(bool refresh)
    {
        try
        {
            if (PackageManager.Find() is not { } tool) return (new PatchReport([], RestartPending(), null, null, "Outrider can update systems with apt or dnf. This one has neither."), []);
            var warning = refresh ? tool.Refresh() : null;
            var updates = SystemUpdate.Group(tool.List(), tool.SystemName);
            return (new PatchReport([.. updates.Select(u => u.Info)], RestartPending(), null, null, null, warning ?? tool.Gap), updates);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return (new PatchReport([], RestartPending(), null, null, $"The scan failed. {e.Message}"), []); }
    }

    /// <summary>
    /// Debian and its relatives leave a file when an update asks for a restart, and Red Hat's have a command. A kernel that was installed after the
    /// last start needs one everywhere. An older kernel that
    /// someone starts on purpose does not count. Every sign is newer than the last start, so a restart always ends it and none can repeat for ever.
    /// </summary>
    private static bool RestartPending()
    {
        if (File.Exists("/run/reboot-required")) return true;
        if (InventoryCollector.Container() is not null) return false; // The kernel belongs to the host.
        if (File.Exists("/usr/bin/needs-restarting") && Platform.Run("needs-restarting", "-r") is (1, { } answer) && answer.Contains("Reboot is required", StringComparison.OrdinalIgnoreCase)) return true;
        var started = (DateTimeOffset.UtcNow - Platform.Uptime()).ToUnixTimeSeconds();
        var running = InventoryCollector.Read("/proc/sys/kernel/osrelease") ?? "";
        return Directory.Exists("/boot") && Directory.EnumerateFiles("/boot", "vmlinuz-*").Where(f => !f.EndsWith("-" + running, StringComparison.Ordinal) && !f.Contains("rescue", StringComparison.Ordinal))
            .Any(f => Platform.Run("stat", "-c", "%Z", f) is (0, { } time) && long.TryParse(time.Trim(), out var at) && at > started);
    }

    /// <param name="installing">Called right before the first installation starts.</param>
    /// <returns>The result, and whether to restart once it has been reported.</returns>
    public async Task<(JobResult Result, bool Restart)> RunAsync(JobOrder order, PatchOrder patches, ServerClient client, Action installing, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        await _turn.WaitAsync(stop);
        string status = "Looking for updates", output = "";
        bool ended = false, pending = false, restart = false;
        var outcomes = new List<PatchOutcome>();
        var skipped = 0;
        string? problem = null;
        Task? work = null;
        try
        {
            // A package tool must not be interrupted, so its thread checks between steps whether to go on.
            work = OnOwnThread(() =>
            {
                var (report, found) = Search(refresh: true);
                if (report.Error is not null) { problem = report.Error; return; }
                var wanted = found.Where(f => patches.Updates.Contains(f.Info.Id)).ToList();
                if (wanted.Count == 0) return;
                var tool = PackageManager.Find()!;
                bool Closed() => ended || stop.IsCancellationRequested || DateTimeOffset.UtcNow >= patches.Until;

                status = $"Downloading {Count(wanted.Count)}";
                // If this fails, installing one by one below shows which update is to blame.
                if (!Closed()) tool.Install([.. wanted.SelectMany(w => w.Packages)], downloadOnly: true);
                if (Closed()) { skipped = wanted.Count; return; }

                status = $"Installing {Count(wanted.Count)}";
                installing();
                var (code, text) = tool.Install([.. wanted.SelectMany(w => w.Packages)], downloadOnly: false);
                var left = Left(tool, wanted);
                var reasons = left.ToDictionary(u => u.Info.Id, _ => (Text: Reason(code, text), Output: text));
                if (left.Count > 0 && wanted.Count > 1)
                    for (var i = 0; i < left.Count; i++)
                    {
                        if (Closed())
                        {
                            foreach (var rest in left.Skip(i)) reasons.Remove(rest.Info.Id);
                            skipped = left.Count - i;
                            break;
                        }
                        status = $"Installing {i + 1} of {left.Count} again, one by one: {left[i].Packages[0].Source}";
                        (code, text) = tool.Install(left[i].Packages, downloadOnly: false);
                        reasons[left[i].Info.Id] = (Reason(code, text), text);
                    }
                // What the system still lacks was not installed, whatever the tool said.
                var missing = Left(tool, wanted).Select(u => u.Info.Id).ToHashSet();
                foreach (var update in wanted)
                {
                    if (!missing.Contains(update.Info.Id))
                    {
                        outcomes.Add(new PatchOutcome(update.Info.Id, true, null, false));
                        output += $"Installed: {update.Info.Title}\n";
                    }
                    else if (reasons.TryGetValue(update.Info.Id, out var reason))
                    {
                        outcomes.Add(new PatchOutcome(update.Info.Id, false, reason.Text, false));
                        output += $"Failed: {update.Info.Title}\n  {reason.Text}\n";
                    }
                }
                if (outcomes.LastOrDefault(o => !o.Succeeded) is { } bad && reasons[bad.Id].Output is var shown)
                    output += $"--- What the package tool wrote about the last one that failed ---\n{(shown.Length > 8000 ? shown[^8000..] : shown)}\n";
                if (outcomes.Any(o => o.Succeeded) && !Closed())
                    try { tool.CleanUp(); }
                    catch (InvalidOperationException e) { log.LogWarning("Old kernels could not be removed: {Message}", e.Message); }
            });

            // Reports now and then even when nothing changes, so that the server knows the device is alive.
            var reported = "";
            var last = TimeSpan.Zero;
            while (!work.IsCompleted)
            {
                if (status != reported || clock.Elapsed - last > TimeSpan.FromMinutes(3))
                {
                    (reported, last) = (status, clock.Elapsed);
                    if (!await client.ProgressAsync(order, reported, stop)) ended = true;
                }
                if (DateTimeOffset.UtcNow > patches.Until + Overtime)
                    return (Result(null, "The package tool was still working three hours after the window closed. The next scan shows how it ended.", false), false);
                await Task.WhenAny(work, Task.Delay(1000, stop));
                stop.ThrowIfCancellationRequested();
            }
            await work;
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { problem = $"Updating stopped unexpectedly. {e.Message}"; }
        finally
        {
            // Nothing else may use the package tool while it still works.
            if (work is { IsCompleted: false }) _ = work.ContinueWith(_ => _turn.Release(), TaskScheduler.Default);
            else _turn.Release();
        }

        // The server learns the new state before the result, so its lists are right when the job shows as finished.
        pending = RestartPending();
        var remaining = 0;
        try
        {
            var after = await ScanAsync(client, stop);
            (pending, remaining) = (after.RestartPending, after.Missing.Count);
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning("The scan after installing could not be sent: {Message}", e.Message); }

        var installed = outcomes.Count(o => o.Succeeded);
        var failed = outcomes.Count - installed;
        restart = pending && DateTimeOffset.UtcNow < patches.Until && !ended && problem is null && patches.Restart switch
        {
            RestartMode.Always => true, RestartMode.WhenSignedOut => !AnyoneSignedIn(), _ => false,
        };
        if (problem is not null) return (Result(null, problem, false), false);
        if (ended && outcomes.Count == 0) return (new JobResult(null, output, false, null, clock.ElapsedMilliseconds, false, "Stopped before the installation began", pending, Cancelled: true), false);
        var parts = new List<string>();
        if (installed > 0) parts.Add($"Installed {Count(installed)}");
        if (skipped > 0) parts.Add($"{(ended ? "Stopped" : "The time was up")}, {Count(skipped)} not installed");
        if (parts.Count == 0 && failed == 0) parts.Add(patches.Updates.Count > 0 ? "Nothing to install" : remaining == 0 ? "No updates missing" : $"{Count(remaining)} missing");
        if (restart) parts.Add("Restarting");
        var note = parts.Count == 0 ? null : string.Join(". ", parts);
        // Not everything was installed, but nothing went wrong: the next window continues.
        return (Result(note, failed == 0 ? null : $"{Count(failed)} failed: {outcomes.First(o => !o.Succeeded).Error}", failed == 0), restart);

        JobResult Result(string? note, string? error, bool succeeded) => new(null, output.Length > JobResult.MaxActionOutput ? output[^JobResult.MaxActionOutput..] : output, output.Length > JobResult.MaxActionOutput,
            error, clock.ElapsedMilliseconds, succeeded, note, pending && !restart, Patches: outcomes);
    }

    private static List<SystemUpdate> Left(PackageManager tool, List<SystemUpdate> wanted)
    {
        var missing = SystemUpdate.Group(tool.List(), tool.SystemName).Select(u => u.Info.Id).ToHashSet();
        return [.. wanted.Where(w => missing.Contains(w.Info.Id))];
    }

    private static string Reason(int code, string text) => code == 0 ? "The package tool reported success, but the update is still missing." : PackageManager.Last(text);

    // ---- Restarting ----

    private long _restartingUntil;
    /// <summary>The system is about to restart, so nothing else should begin. It ends by itself, because a person can stop a restart.</summary>
    public bool Restarting => Environment.TickCount64 < Interlocked.Read(ref _restartingUntil);
    public void ExpectRestart(int noticeMinutes) => Interlocked.Exchange(ref _restartingUntil, Environment.TickCount64 + (noticeMinutes + 30) * 60_000L);

    /// <summary>Signed-in people are warned in their terminals. Without anyone there is nothing to wait for.</summary>
    public void Restart(int noticeMinutes)
    {
        if (!store.IsMachine) return; // A test must not restart the system it runs on.
        var people = AnyoneSignedIn();
        log.LogInformation("Restarting for updates{When}.", people ? $" in {noticeMinutes} minutes" : "");
        Platform.Run("shutdown", "-r", people ? $"+{noticeMinutes}" : "now", $"Your IT team installed updates. This system restarts in {noticeMinutes} {(noticeMinutes == 1 ? "minute" : "minutes")}. Please save your work.");
    }

    /// <summary>When it cannot be told, someone may be there.</summary>
    private static bool AnyoneSignedIn() => Platform.Run("loginctl", "list-sessions", "--no-legend") is not (0, { } sessions) || InventoryCollector.Users(sessions).Count > 0;

    private static string Count(int n) => n == 1 ? "1 update" : $"{n} updates";
    private static Task OnOwnThread(Action action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    private static Task<T> OnOwnThread<T>(Func<T> action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}

/// <summary>
/// Turns the system's own automatic updates off while a ring decides about them, and puts the earlier setting back afterwards.
/// A machine that loses its server for a month goes back to updating itself.
/// </summary>
public static class AutomaticUpdates
{
    /// <param name="Timers">Timers of dnf that were on before.</param>
    private sealed record Earlier(List<string> Timers);
    private const string AptFolder = "/etc/apt/apt.conf.d", AptFile = AptFolder + "/zz-outrider";
    private static readonly string[] Timers = ["dnf-automatic.timer", "dnf-automatic-install.timer", "dnf5-automatic.timer"];
    private static readonly TimeSpan MaxSilence = TimeSpan.FromDays(30);
    private static string FileIn(string directory) => Path.Combine(directory, "automatic-updates.json");

    /// <summary>Called after every check-in.</summary>
    public static void Apply(string directory, bool managed, ILogger log)
    {
        var file = FileIn(directory);
        if (!managed)
        {
            if (Restore(directory)) log.LogInformation("The system's own automatic updates follow their earlier setting again.");
            return;
        }
        if (!File.Exists(file))
        {
            var timers = Timers.Where(t => Platform.Run("systemctl", "is-enabled", "--quiet", t).ExitCode == 0).ToList();
            AgentStore.Save(file, new Earlier(timers)); // Before the change, so it can always be undone.
            foreach (var timer in timers) Platform.Run("systemctl", "disable", "--now", timer);
            log.LogInformation("The system's own automatic updates are now off, because updates are approved in Outrider.");
        }
        else if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromHours(1)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        if (Directory.Exists(AptFolder) && !File.Exists(AptFile))
            File.WriteAllText(AptFile, "// Written by the Outrider agent while Outrider decides about updates. It removes this file by itself.\nAPT::Periodic::Unattended-Upgrade \"0\";\n");
    }

    /// <summary>Called when the server cannot be reached.</summary>
    public static void RestoreIfAbandoned(string directory, ILogger log)
    {
        var file = FileIn(directory);
        if (!File.Exists(file) || DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < MaxSilence) return;
        Restore(directory);
        log.LogWarning("The server has been silent for 30 days, so the system's own automatic updates follow their earlier setting again.");
    }

    public static bool Restore(string directory)
    {
        var file = FileIn(directory);
        if (!File.Exists(file)) return false;
        if (Directory.Exists(AptFolder)) File.Delete(AptFile); // Red Hat's systems have no such folder.
        try { foreach (var timer in AgentStore.Load<Earlier>(file)?.Timers ?? []) if (Timers.Contains(timer)) Platform.Run("systemctl", "enable", "--now", timer); }
        catch (System.Text.Json.JsonException) { } // Damaged. The timers then stay as they are.
        File.Delete(file);
        return true;
    }
}
