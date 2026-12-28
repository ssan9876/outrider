using System.Diagnostics;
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

    public static void CheckedIn(AgentStore store, bool manageUpdates, ILogger log) { }
    public static void Unreachable(AgentStore store, ILogger log) { }
    public static void Leaving(AgentStore store) { }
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
        var start = new ProcessStartInfo(tool, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.Environment.Remove("NOTIFY_SOCKET"); // Tools of systemd would report in the agent's name.
        (start.Environment["LC_ALL"], start.Environment["LANG"]) = ("C.UTF-8", "C.UTF-8");
        try
        {
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                process.Kill(entireProcessTree: true);
                return (-1, "");
            }
            return (process.ExitCode, process.ExitCode == 0 ? output.GetAwaiter().GetResult() : errors.GetAwaiter().GetResult() + output.GetAwaiter().GetResult());
        }
        catch (System.ComponentModel.Win32Exception) { return (-1, $"{tool} is not available."); }
    }
}
