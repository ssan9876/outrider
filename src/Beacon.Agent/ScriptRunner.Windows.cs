using System.Diagnostics;
using Beacon.Contracts;

namespace Beacon.Agent;

public static partial class ScriptRunner
{
    /// <summary>-File passes on the script's exit code.</summary>
    public static Task<JobResult> RunAsync(string scriptPath, int timeoutSeconds, int maxOutput, CancellationToken stop, CancellationToken cancel = default) => RunCommandAsync(
        $"\"{Environment.SystemDirectory}\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\"",
        Environment.SystemDirectory, timeoutSeconds, maxOutput, stop, cancel);

    public static Task<JobResult> RunCommandAsync(string command, string folder, int timeoutSeconds, int maxOutput, CancellationToken stop, CancellationToken cancel = default)
    {
        var system = Environment.SystemDirectory;
        // Windows PowerShell writes in the console's code page, so that is switched to UTF-8 first.
        return RunAsync(new ProcessStartInfo(Path.Combine(system, "cmd.exe"), $"/d /s /c \"\"{system}\\chcp.com\" 65001 >nul & {command}\"") { WorkingDirectory = folder }, timeoutSeconds, maxOutput, stop, cancel);
    }

    private static void KillAll(Process process) => process.Kill(entireProcessTree: true);
}
