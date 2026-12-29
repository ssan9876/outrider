using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Beacon.Contracts;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

/// <summary>What the shared code needs from Linux. The Windows agent has its own version of this class.</summary>
public static class Platform
{
    public const string Name = "Linux";
    public const string Command = "outrider-agent";
    public const string Unit = "outrider-agent.service";
    public const string Program = "/opt/outrider-agent/bin/outrider-agent";
    public const string ScriptExtension = ".sh";
    public static readonly Encoding ScriptEncoding = new UTF8Encoding(false);
    public const string SealWarning = "Warning: this machine has no usable ID. Empty /etc/machine-id before capturing, or run 'outrider-agent unseal' on each deployed machine.";

    /// <summary>Tools that prepare an image empty this file, and the first start of a copy writes a new one.</summary>
    public static string? MachineId() => InventoryCollector.Read("/etc/machine-id") is { Length: 32 } id ? id : null;
    public static bool SetupFinished() => true;
    /// <summary>A container shares the kernel clock with its host. This file shows the time since the container itself started.</summary>
    public static TimeSpan Uptime() => InventoryCollector.Read("/proc/uptime")?.Split(' ')[0] is { } text
        && double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromMilliseconds(Environment.TickCount64);

    public static void CheckedIn(AgentStore store, bool manageUpdates, ILogger log)
    {
        if (!store.IsMachine) return;
        try
        {
            Installation.StayDuringUpdates();
            AutomaticUpdates.Apply(store.Directory, manageUpdates, log);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { log.LogWarning("The setting for automatic updates could not be changed: {Message}", e.Message); }
    }

    public static void Unreachable(AgentStore store, ILogger log)
    {
        try { AutomaticUpdates.RestoreIfAbandoned(store.Directory, log); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
    }

    public static void Leaving(AgentStore store) { if (store.IsMachine) AutomaticUpdates.Restore(store.Directory); }

    // ---- Installing software ----

    /// <summary>Exit codes with a special meaning exist only on Windows.</summary>
    public const int InstallerBusy = -1;
    public static readonly int[] RestartCodes = [];
    public static bool IsArchive(string name) => SoftwareOrder.IsArchive(name, linux: true);

    /// <summary>Keeps the permissions that a tar archive carries. Entries that point outside the folder are refused.</summary>
    public static async Task ExtractAsync(string file, string name, string folder, CancellationToken stop)
    {
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) { await ZipFile.ExtractToDirectoryAsync(file, folder, stop); return; }
        await using var stream = File.OpenRead(file);
        if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) { await TarFile.ExtractToDirectoryAsync(stream, folder, overwriteFiles: false, stop); return; }
        await using var unpacked = new GZipStream(stream, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(unpacked, folder, overwriteFiles: false, stop);
    }

    /// <summary>So that a script or program can be named as the command directly.</summary>
    public static void MakeUsable(string file) => File.SetUnixFileMode(file, (UnixFileMode)0b111_000_000);
    /// <summary>Files carry no version here. The server refuses rules that ask for one.</summary>
    public static string? FileVersion(string path) => null;
    /// <summary>There is no self-service page on Linux.</summary>
    public static Task ServePortalAsync(Func<PortalQuery, CancellationToken, Task<PortalView>> ask, ILogger log, CancellationToken stop) => Task.Delay(Timeout.Infinite, stop);

    /// <summary>Stops the service. Returns how to start it again, or null when it was not running.</summary>
    public static Action? StopService()
    {
        if (Run("systemctl", "is-active", "--quiet", Unit).ExitCode != 0) return null;
        Systemctl("stop", Unit);
        return () => Systemctl("start", Unit);
    }

    public static void Systemctl(params string[] arguments)
    {
        var (code, output) = Run("systemctl", arguments);
        if (code != 0) throw new InvalidOperationException($"systemctl {string.Join(' ', arguments)} failed: {output.Trim()}");
    }

    /// <summary>Runs a tool of the system. A tool that is missing or hangs gives exit code -1.</summary>
    public static (int ExitCode, string Output) Run(string tool, params string[] arguments)
    {
        var (code, output, errors) = RunAll(tool, arguments, TimeSpan.FromSeconds(60));
        return (code, code == 0 ? output : errors + output);
    }

    public static (int ExitCode, string Output, string Errors) RunAll(string tool, string[] arguments, TimeSpan limit)
    {
        var start = new ProcessStartInfo(tool, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.Environment.Remove("NOTIFY_SOCKET"); // Tools of systemd would report in the agent's name.
        (start.Environment["LC_ALL"], start.Environment["LANG"]) = ("C.UTF-8", "C.UTF-8");
        try
        {
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(limit))
            {
                process.Kill(entireProcessTree: true);
                return (-1, "", $"{tool} did not finish in time.");
            }
            return (process.ExitCode, output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult());
        }
        catch (System.ComponentModel.Win32Exception) { return (-1, "", $"{tool} is not available."); }
    }
}
