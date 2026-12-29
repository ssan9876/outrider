using System.Diagnostics;
using System.Net;
using Beacon.Contracts;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

internal static class Progress
{
    /// <summary>False when the server has ended the job. A lost connection does not matter.</summary>
    public static async Task<bool> ProgressAsync(this ServerClient client, JobOrder order, string text, CancellationToken stop)
    {
        try { await client.PostAsync($"/agent/jobs/{order.JobId}/progress", new ProgressReport(order.Attempt, text), stop); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict) { return false; }
        catch (Exception e) when (e is HttpRequestException or RejectedException or OperationCanceledException) { stop.ThrowIfCancellationRequested(); }
        return true;
    }
}

/// <summary>Carries out one attempt of a deployment: check, download, install or remove, then check again.</summary>
/// <param name="directory">A folder that only administrators can change, so the file cannot be swapped between the check and the start.</param>
/// <param name="installing">Called right before the installer starts. From then on the attempt counts as used.</param>
public sealed class SoftwareInstaller(string directory, ServerClient client, ILogger log, Action installing)
{
    private readonly string _files = Path.Combine(directory, "files");

    /// <summary>Clears what a stopped agent left behind. Partial downloads stay for a while, because they can be continued.</summary>
    public static void CleanUp(string directory)
    {
        TryDelete(Path.Combine(directory, "work"));
        var files = Path.Combine(directory, "files");
        if (!Directory.Exists(files)) return;
        foreach (var file in Directory.EnumerateFiles(files).Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-7)).ToList()) TryDelete(file);
    }

    public async Task<JobResult> RunAsync(JobOrder order, SoftwareOrder software, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        JobResult Failure(string error, int? exitCode = null, string output = "", bool truncated = false) =>
            new(exitCode, output, truncated, error, clock.ElapsedMilliseconds, Succeeded: false);
        var work = Path.Combine(directory, "work", $"{order.JobId:N}-{order.Attempt}");
        var last = order.Attempt >= software.MaxAttempts;
        string? file = null;
        try
        {
            if (software.Detection is not null && await IsInstalledAsync(software, work, stop) == !software.Uninstall)
                return new JobResult(null, "", false, null, clock.ElapsedMilliseconds, Succeeded: true, Note: software.Uninstall ? "Was not installed" : "Already installed");

            Directory.CreateDirectory(work);
            if (software.Sha256 is not null)
            {
                // The download, and again as much for unpacking or installing. The installer itself may still need more.
                var free = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(directory)! : directory).AvailableFreeSpace;
                if (free < software.FileSize * 2) return Failure($"Not enough disk space: {free >> 20:N0} MB free, at least {software.FileSize >> 19:N0} MB needed.");
                file = await new Downloader(client, _files, text => ReportAsync(order, text, stop)).FetchAsync($"/agent/jobs/{order.JobId}/file", software.Sha256, software.FileSize, stop);
                var target = Path.Combine(work, software.FileName!);
                if (Platform.IsArchive(software.FileName!)) await Platform.ExtractAsync(file, software.FileName!, work, stop);
                else
                {
                    File.Move(file, target);
                    Platform.MakeUsable(target);
                }
            }
            await ReportAsync(order, software.Uninstall ? "Uninstalling" : "Installing", stop); // The last moment at which the server can stop it.
            installing();

            JobResult result;
            for (var tries = 1; ; tries++)
            {
                result = await ScriptRunner.RunCommandAsync(software.Command, work, order.TimeoutSeconds, JobResult.MaxActionOutput, stop);
                if (result.ExitCode != Platform.InstallerBusy || tries == 10) break;
                await Task.Delay(TimeSpan.FromSeconds(30), stop);
            }
            var output = result.Output;
            if (result.Error is not null) return Failure(result.Error, result.ExitCode, WithLog(output, work), result.Truncated);
            var restart = Platform.RestartCodes.Contains(result.ExitCode!.Value);
            if (result.ExitCode != 0 && !restart && !software.SuccessCodes.Contains(result.ExitCode.Value))
                return Failure(result.ExitCode == Platform.InstallerBusy ? "Another installation was running the whole time." : $"The installer ended with exit code {result.ExitCode}.",
                    result.ExitCode, WithLog(output, work), result.Truncated);

            // Some installers return before they are done, so the change gets a minute to show up.
            var changed = software.Detection is null;
            for (var tries = 0; !changed && tries < 13; tries++)
            {
                if (tries > 0) await Task.Delay(TimeSpan.FromSeconds(5), stop);
                changed = await IsInstalledAsync(software, work, stop) == !software.Uninstall;
                if (restart) break;
            }
            if (!changed && !restart)
                return Failure(software.Uninstall ? "The uninstaller reported success, but the software is still there." : "The installer reported success, but the software was not found afterwards.",
                    result.ExitCode, WithLog(output, work), result.Truncated);
            last = true;
            return new JobResult(result.ExitCode, output, result.Truncated, null, clock.ElapsedMilliseconds, Succeeded: true,
                Note: software.Uninstall ? "Uninstalled" : "Installed", RestartNeeded: restart);
        }
        catch (DeploymentEndedException)
        {
            last = true;
            return new JobResult(null, "", false, null, clock.ElapsedMilliseconds, Note: "Stopped before the installation began", Cancelled: true, Succeeded: false);
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { return Failure(e.Message); }
        finally
        {
            if (!stop.IsCancellationRequested) await FinishAsync(work, file, software, last);
        }
    }

    /// <summary>Removes the working folder, but keeps the file when another attempt may need it.</summary>
    private async Task FinishAsync(string work, string? file, SoftwareOrder software, bool last)
    {
        if (file is not null)
        {
            var moved = Path.Combine(work, software.FileName!);
            if (!last && !File.Exists(file) && File.Exists(moved))
                try { File.Move(moved, file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // It will be downloaded again.
        }
        if (last && software.Sha256 is not null) foreach (var name in new[] { software.Sha256, software.Sha256 + ".part" }) TryDelete(Path.Combine(_files, name));
        // A program that is just closing can hold a file for a moment.
        for (var tries = 0; tries < 5 && !TryDelete(work); tries++) await Task.Delay(1000);
        if (Directory.Exists(work)) log.LogInformation("{Folder} is still in use and will be removed at the next start.", work);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e is DirectoryNotFoundException; }
    }

    /// <summary>A lost connection does not stop the work, but a clear "no" from the server does.</summary>
    private async Task ReportAsync(JobOrder order, string text, CancellationToken stop)
    {
        if (!await client.ProgressAsync(order, text, stop)) throw new DeploymentEndedException();
    }

    private async Task<bool> IsInstalledAsync(SoftwareOrder software, string work, CancellationToken stop)
    {
        var rule = software.Detection!;
        // Whatever version is there has to go, so removing ignores the lowest version.
        var minimum = software.Uninstall ? null : rule.MinimumVersion;
        switch (rule.Kind)
        {
            case DetectionKind.Program:
                return InventoryCollector.Software(includeHidden: true).Any(s => Detection.NameMatches(rule.Value, s.Name) && Detection.VersionIsEnough(s.Version, minimum));
            case DetectionKind.File:
                var path = Environment.ExpandEnvironmentVariables(rule.Value.Trim());
                if (Directory.Exists(path)) return string.IsNullOrWhiteSpace(minimum);
                if (!File.Exists(path)) return false;
                if (string.IsNullOrWhiteSpace(minimum)) return true;
                return Detection.VersionIsEnough(Platform.FileVersion(path), minimum);
            default:
                Directory.CreateDirectory(work);
                var script = Path.Combine(work, $"detect-{Guid.NewGuid():N}{Platform.ScriptExtension}");
                await File.WriteAllTextAsync(script, rule.Value, Platform.ScriptEncoding, stop);
                try
                {
                    var result = await ScriptRunner.RunAsync(script, 120, 4096, stop);
                    if (result.Error is not null) throw new InvalidOperationException($"The detection script did not finish. {result.Error}");
                    return result.ExitCode == 0;
                }
                finally { TryDelete(script); }
        }
    }

    /// <summary>Adds the telling part of an installer's log file, because silent installers print nothing.</summary>
    private static string WithLog(string output, string work)
    {
        try
        {
            var log = new DirectoryInfo(work).EnumerateFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (log is null || log.Length > 50 << 20) return output;
            var lines = File.ReadAllLines(log.FullName); // Recognizes the encoding of Windows Installer logs.
            // Windows Installer marks the step that failed with this text. The cause is just above it.
            var failed = Array.FindIndex(lines, l => l.Contains("Return value 3", StringComparison.OrdinalIgnoreCase));
            var part = failed >= 0 ? lines[Math.Max(0, failed - 40)..(failed + 1)] : lines[^Math.Min(60, lines.Length)..];
            var text = $"{output}{(output.Length > 0 ? Environment.NewLine : "")}--- {(failed >= 0 ? "From" : "End of")} {log.Name} ---{Environment.NewLine}{string.Join(Environment.NewLine, part)}";
            return text.Length > JobResult.MaxActionOutput ? text[^JobResult.MaxActionOutput..] : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return output; }
    }
}
