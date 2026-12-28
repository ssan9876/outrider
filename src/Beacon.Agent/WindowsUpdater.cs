using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Beacon.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Beacon.Agent;

/// <summary>
/// Looks for updates and installs approved ones through Windows Update's own programming interface. Downloads come from Microsoft or
/// from the company's update server, as set by policy, and Windows checks their signatures.
/// </summary>
public sealed class WindowsUpdater(AgentStore store, ILogger log)
{
    private const int Succeeded = 2, SucceededWithErrors = 3; // OperationResultCode
    private static readonly TimeSpan ScanAge = TimeSpan.FromHours(6);
    /// <summary>Work that has begun may finish after the window, but not without end.</summary>
    private static readonly TimeSpan Overtime = TimeSpan.FromHours(3);
    private static readonly Dictionary<Guid, string> Categories = new()
    {
        [new("0fa1201d-4330-4fa8-8ae9-b877473b6441")] = UpdateCategories.Security,
        [new("e6cf1350-c01b-414d-a61f-263d14d133b4")] = UpdateCategories.Critical,
        [new("28bc880e-0592-4cbf-8f95-c79b17911d5f")] = UpdateCategories.Rollup,
        [new("68c5b0a3-d1a6-4553-ae49-01d3a7827828")] = UpdateCategories.Rollup, // Service packs
        [new("3689bdc8-b205-4af4-8d4a-a63924c5e9d5")] = UpdateCategories.Feature,
        [new("b54e7d24-7add-428f-8b75-90a396fa584f")] = UpdateCategories.Feature,
    };
    private static readonly Guid Definitions = new("e0789628-ce08-4437-be74-2495b842f43b");
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly SemaphoreSlim _scanSoon = new(0, 1);

    private sealed record Found(UpdateInfo Info, object Update);

    // ---- Looking ----

    /// <summary>Scans soon after the start, which is also after a restart, and then every few hours.</summary>
    public async Task ScanRegularlyAsync(Func<ServerClient> connect, CancellationToken stop)
    {
        var wait = TimeSpan.FromSeconds(Random.Shared.Next(60, 240));
        while (true)
        {
            await _scanSoon.WaitAsync(wait, stop);
            wait = ScanAge * (0.8 + Random.Shared.NextDouble() * 0.4);
            try
            {
                using var client = connect();
                await ScanAsync(client, stop);
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                log.LogWarning("The update scan could not be sent and will be repeated: {Message}", (e.InnerException ?? e).Message);
                wait = TimeSpan.FromMinutes(Random.Shared.Next(15, 45));
            }
        }
    }

    public async Task<PatchReport> ScanAsync(ServerClient client, CancellationToken stop)
    {
        await _turn.WaitAsync(stop);
        PatchReport report;
        try { report = (await OnOwnThread(Search).WaitAsync(TimeSpan.FromHours(1), stop)).Report; }
        catch (System.TimeoutException) { report = Report([], "Windows Update did not answer within an hour."); }
        finally { _turn.Release(); }
        await client.PostAsync("/agent/patches", report, stop);
        return report;
    }

    /// <summary>For the command line.</summary>
    public static PatchReport ScanNow() => Search().Report;

    private static (PatchReport Report, List<Found> Updates) Search()
    {
        try
        {
            dynamic session = Create("Microsoft.Update.Session");
            session.ClientApplicationID = "Outrider";
            dynamic result = session.CreateUpdateSearcher().Search("IsInstalled=0 and IsHidden=0 and Type='Software'");
            if ((int)result.ResultCode is not (Succeeded or SucceededWithErrors)) return (Report([], "Windows Update could not complete the scan."), []);
            var updates = new List<Found>();
            foreach (dynamic update in result.Updates)
            {
                var categories = new List<Guid>();
                foreach (dynamic category in update.Categories) if (Guid.TryParse((string)category.CategoryID, out var id)) categories.Add(id);
                if (categories.Contains(Definitions)) continue;
                string? kb = null;
                foreach (string number in update.KBArticleIDs) { kb = $"KB{number}"; break; }
                updates.Add(new Found(new UpdateInfo(Guid.Parse((string)update.Identity.UpdateID), (string)update.Title, kb,
                    categories.Select(c => Categories.GetValueOrDefault(c)).FirstOrDefault(c => c is not null) ?? UpdateCategories.Other, update.MsrcSeverity as string is { Length: > 0 } severity ? severity : null,
                    (long)(decimal)update.MaxDownloadSize, new DateTimeOffset(DateTime.SpecifyKind((DateTime)update.LastDeploymentChangeTime, DateTimeKind.Utc)),
                    (bool)update.BrowseOnly, (bool)update.RebootRequired), (object)update));
            }
            return (Report([.. updates.Select(u => u.Info)], null), updates);
        }
        catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidOperationException) { return (Report([], $"The scan failed. {Explain(e)}"), []); }
    }

    private static PatchReport Report(List<UpdateInfo> missing, string? error)
    {
        using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
        using var automatic = policy?.OpenSubKey("AU");
        return new PatchReport(missing, RestartPending(), ServiceExists("CcmExec") ? "Configuration Manager" : null,
            automatic?.GetValue("UseWUServer") is 1 ? policy?.GetValue("WUServer") as string : null, error);
    }

    private static bool RestartPending()
    {
        try { return (bool)((dynamic)Create("Microsoft.Update.SystemInfo")).RebootRequired; }
        catch (COMException) { return false; }
    }

    private static bool ServiceExists(string name)
    {
        var services = ServiceController.GetServices();
        try { return services.Any(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase)); }
        finally { foreach (var s in services) s.Dispose(); }
    }

    // ---- Installing ----

    /// <param name="installing">Called right before the first installation starts.</param>
    /// <returns>The result, and whether to restart once it has been reported.</returns>
    public async Task<(JobResult Result, bool Restart)> RunAsync(JobOrder order, PatchOrder patches, ServerClient client, Action installing, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        await _turn.WaitAsync(stop);
        string status = "Looking for updates", output = "";
        var ended = false;
        var outcomes = new List<PatchOutcome>();
        var skipped = 0;
        string? problem = null;
        bool restartFirst = false, pending = false, restart = false;
        try
        {
            // Windows Update offers no safe way to interrupt it, so its thread checks between steps whether to go on.
            var work = OnOwnThread(() =>
            {
                var (report, found) = Search();
                if (report.Error is not null) { problem = report.Error; return; }
                // Updates that need no restart first, then small ones, so the large monthly update comes last.
                var wanted = found.Where(f => patches.Updates.Contains(f.Info.Id) && !f.Info.RestartNeeded)
                    .OrderBy(f => (int)((dynamic)f.Update).InstallationBehavior.RebootBehavior == 0 ? 0 : 1).ThenBy(f => f.Info.SizeBytes).ToList();
                if (wanted.Count == 0) return;
                dynamic session = Create("Microsoft.Update.Session");
                session.ClientApplicationID = "Outrider";
                dynamic installer = session.CreateUpdateInstaller();
                if ((bool)installer.RebootRequiredBeforeInstallation) { restartFirst = true; return; }
                var ready = new List<Found>();
                for (var i = 0; i < wanted.Count; i++)
                {
                    if (ended || stop.IsCancellationRequested || DateTimeOffset.UtcNow >= patches.Until) { skipped = wanted.Count - i; break; }
                    status = $"Downloading {i + 1} of {wanted.Count}: {Short(wanted[i])}";
                    dynamic update = wanted[i].Update;
                    try
                    {
                        if (!(bool)update.EulaAccepted) update.AcceptEula();
                        if (!(bool)update.IsDownloaded)
                        {
                            dynamic downloader = session.CreateUpdateDownloader();
                            downloader.Updates = Collection(update);
                            dynamic result = downloader.Download();
                            if ((int)result.ResultCode is not (Succeeded or SucceededWithErrors)) { Failed(wanted[i], "The download failed", (int)result.HResult); continue; }
                        }
                        ready.Add(wanted[i]);
                    }
                    catch (COMException e) { Failed(wanted[i], "The download failed", e.HResult); }
                }
                for (var i = 0; i < ready.Count; i++)
                {
                    if (ended || stop.IsCancellationRequested || DateTimeOffset.UtcNow >= patches.Until) { skipped += ready.Count - i; break; }
                    status = $"Installing {i + 1} of {ready.Count}: {Short(ready[i])}";
                    for (var tries = 0; (bool)installer.IsBusy && tries < 60 && !stop.IsCancellationRequested; tries++) Thread.Sleep(10_000);
                    if (stop.IsCancellationRequested) { skipped += ready.Count - i; break; }
                    if (i == 0) installing();
                    try
                    {
                        installer.Updates = Collection(ready[i].Update);
                        installer.ForceQuiet = true;
                        dynamic result = installer.Install();
                        if ((int)result.ResultCode is Succeeded or SucceededWithErrors)
                        {
                            outcomes.Add(new PatchOutcome(ready[i].Info.Id, true, null, (bool)result.RebootRequired));
                            output += $"Installed{((bool)result.RebootRequired ? ", restart needed" : "")}: {ready[i].Info.Title}\r\n";
                        }
                        else Failed(ready[i], "The installation failed", (int)result.GetUpdateResult(0).HResult);
                    }
                    catch (COMException e) { Failed(ready[i], "The installation failed", e.HResult); }
                }

                void Failed(Found update, string what, int code)
                {
                    var text = $"{what}. {Explain(code)}";
                    outcomes.Add(new PatchOutcome(update.Info.Id, false, text, false));
                    output += $"Failed: {update.Info.Title}\r\n  {text}\r\n";
                }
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
                    return (Result(null, "Windows Update was still working three hours after the window closed. The next scan shows how it ended.", false), false);
                await Task.WhenAny(work, Task.Delay(1000, stop));
                stop.ThrowIfCancellationRequested();
            }
            await work;
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { problem = $"Windows Update stopped unexpectedly. {Explain(e)}"; }
        finally { _turn.Release(); }

        // The server learns the new state before the result, so its lists are right when the job shows as finished.
        var missing = 0;
        try
        {
            var after = await ScanAsync(client, stop);
            (pending, missing) = (after.RestartPending, after.Missing.Count);
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning("The scan after installing could not be sent: {Message}", e.Message); }
        pending |= outcomes.Any(o => o.RestartNeeded) || restartFirst;

        var open = DateTimeOffset.UtcNow < patches.Until && !ended;
        restart = pending && open && problem is null && patches.Restart switch { RestartMode.Always => true, RestartMode.WhenSignedOut => !Sessions.AnyoneSignedIn(), _ => false };
        if (restart && restartFirst && !FirstRestart(order.JobId))
            return (Result(null, "Windows still asks for a restart after it was restarted. Restart this PC by hand and look at its Windows Update history.", false), false);
        if (restart && restartFirst) return (new JobResult(null, "", false, null, clock.ElapsedMilliseconds, Requeue: true), true); // Continues after the restart.

        var installed = outcomes.Count(o => o.Succeeded);
        var failed = outcomes.Count - installed;
        if (problem is not null) return (Result(null, problem, false), false);
        if (ended && installed + failed == 0) return (new JobResult(null, output, false, null, clock.ElapsedMilliseconds, false, "Stopped before the installation began", pending, Cancelled: true), false);
        var parts = new List<string>();
        if (installed > 0) parts.Add($"Installed {Count(installed)}");
        if (skipped > 0) parts.Add($"{(ended ? "Stopped" : "The time was up")}, {Count(skipped)} not installed");
        if (restartFirst) parts.Add("Updates wait for a restart");
        if (parts.Count == 0 && failed == 0) parts.Add(patches.Updates.Count > 0 ? "Nothing to install" : missing == 0 ? "No updates missing" : $"{Count(missing)} missing");
        if (restart) parts.Add("Restarting");
        var note = parts.Count == 0 ? null : string.Join(". ", parts);
        // Not everything was installed, but nothing went wrong: the next window continues.
        return (Result(note, failed == 0 ? null : $"{Count(failed)} failed: {outcomes.First(o => !o.Succeeded).Error}", failed == 0), restart);

        JobResult Result(string? note, string? error, bool succeeded) => new(null, output, false, error, clock.ElapsedMilliseconds, succeeded, note, pending && !restart, Patches: outcomes);
    }

    private long _restartingUntil;
    /// <summary>Windows is about to restart, so nothing else should begin. Shutting down can take many minutes after a large update. It ends by itself, because a person can stop a restart.</summary>
    public bool Restarting => Environment.TickCount64 < Interlocked.Read(ref _restartingUntil);
    public void ExpectRestart(int noticeMinutes) => Interlocked.Exchange(ref _restartingUntil, Environment.TickCount64 + (noticeMinutes + 30) * 60_000L);

    /// <summary>Signed-in people are warned by Windows itself. Without anyone there is nothing to wait for.</summary>
    public void Restart(int noticeMinutes)
    {
        var people = Sessions.AnyoneSignedIn();
        log.LogInformation("Restarting Windows for updates{When}.", people ? $" in {noticeMinutes} minutes" : "");
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
            ["/r", "/t", (people ? noticeMinutes * 60 : 5).ToString(), "/d", "p:2:17", "/c", $"Your IT team installed Windows updates. This PC restarts in {noticeMinutes} {(noticeMinutes == 1 ? "minute" : "minutes")}. Please save your work."])
            { UseShellExecute = false, CreateNoWindow = true });
        process?.WaitForExit(30_000);
    }

    /// <summary>One order may cause this kind of restart only once. Otherwise a PC that always asks for a restart would never stop.</summary>
    private bool FirstRestart(Guid job)
    {
        var file = Path.Combine(store.Directory, "restarted-for.txt");
        if (File.Exists(file) && File.ReadAllText(file) == job.ToString()) return false;
        File.WriteAllText(file, job.ToString());
        return true;
    }

    private static string Count(int n) => n == 1 ? "1 update" : $"{n} updates";
    private static string Short(Found f) => f.Info.Kb ?? (f.Info.Title.Length > 60 ? f.Info.Title[..60] : f.Info.Title);

    private static object Create(string name) => Activator.CreateInstance(Type.GetTypeFromProgID(name) ?? throw new InvalidOperationException("Windows Update is not available on this PC."))!;

    private static object Collection(object update)
    {
        dynamic collection = Create("Microsoft.Update.UpdateColl");
        collection.Add((dynamic)update);
        return collection;
    }

    private static Task OnOwnThread(Action action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    private static Task<T> OnOwnThread<T>(Func<T> action) => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static string Explain(Exception e) => e is COMException com ? Explain(com.HResult) : e.Message;

    private static string Explain(int code) => (uint)code switch
    {
        0x80240438 or 0x8024402C or 0x80072EE7 or 0x80072EE2 or 0x80072EFD or 0x80072EFE or 0x8024401C or 0x8024402F => "The update service cannot be reached. Check the internet connection, proxy or update server.",
        0x80070422 => "The Windows Update service is disabled on this PC.",
        0x80070070 or 0x80240049 => "There is not enough free disk space.",
        0x80240016 or 0x8024000E => "Another installation was running or a restart is pending.",
        0x800F0922 or 0x800F081F or 0x80073712 or 0x800F0831 => "Windows' component store may be damaged. Running DISM /Online /Cleanup-Image /RestoreHealth often repairs it.",
        _ => "",
    } + $" (0x{code:X8})";
}

/// <summary>
/// Turns Windows' own automatic updates off while a ring decides about them, and puts the earlier setting back afterwards.
/// A PC that loses its server for a month goes back to updating itself.
/// </summary>
public static class AutomaticUpdates
{
    private sealed record Earlier(int? NoAutoUpdate);
    private const string Key = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", Value = "NoAutoUpdate";
    private static readonly TimeSpan MaxSilence = TimeSpan.FromDays(30);
    private static string FileIn(string directory) => Path.Combine(directory, "automatic-updates.json");

    /// <summary>Called after every check-in.</summary>
    public static void Apply(string directory, bool managed, ILogger log)
    {
        var file = FileIn(directory);
        if (!managed)
        {
            if (Restore(directory)) log.LogInformation("Windows' own automatic updates follow their earlier setting again.");
            return;
        }
        using var key = Registry.LocalMachine.CreateSubKey(Key);
        var current = key.GetValue(Value) as int?;
        if (!File.Exists(file))
        {
            AgentStore.Save(file, new Earlier(current)); // Before the change, so it can always be undone.
            log.LogInformation("Windows' own automatic updates are now off, because updates are approved in Outrider.");
        }
        else if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromHours(1)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        if (current != 1) key.SetValue(Value, 1, RegistryValueKind.DWord);
    }

    /// <summary>Called when the server cannot be reached.</summary>
    public static void RestoreIfAbandoned(string directory, ILogger log)
    {
        var file = FileIn(directory);
        if (!File.Exists(file) || DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < MaxSilence) return;
        Restore(directory);
        log.LogWarning("The server has been silent for 30 days, so Windows' own automatic updates follow their earlier setting again.");
    }

    public static bool Restore(string directory)
    {
        var file = FileIn(directory);
        if (!File.Exists(file)) return false;
        Earlier? earlier = null;
        try { earlier = AgentStore.Load<Earlier>(file); }
        catch (System.Text.Json.JsonException) { } // Damaged: Windows' default is the safe choice.
        using (var key = Registry.LocalMachine.OpenSubKey(Key, writable: true))
            if (earlier?.NoAutoUpdate is { } value) key?.SetValue(Value, value, RegistryValueKind.DWord);
            else key?.DeleteValue(Value, throwOnMissingValue: false);
        File.Delete(file);
        return true;
    }
}

public static partial class Sessions
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo { public int Id; public nint Station; public int State; }

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessionsW(nint server, int reserved, int version, out nint sessions, out int count);
    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformationW(nint server, int session, int kind, out nint buffer, out int bytes);
    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(nint memory);

    /// <summary>Counts locked and disconnected sessions too, because they can hold unsaved work.</summary>
    public static bool AnyoneSignedIn()
    {
        const int userName = 5;
        if (!WTSEnumerateSessionsW(0, 0, 1, out var sessions, out var count)) return true; // Unknown, so careful.
        try
        {
            for (var i = 0; i < count; i++)
            {
                var session = Marshal.PtrToStructure<SessionInfo>(sessions + i * Marshal.SizeOf<SessionInfo>());
                if (!WTSQuerySessionInformationW(0, session.Id, userName, out var name, out _)) continue;
                try { if (!string.IsNullOrEmpty(Marshal.PtrToStringUni(name))) return true; }
                finally { WTSFreeMemory(name); }
            }
            return false;
        }
        finally { WTSFreeMemory(sessions); }
    }
}
