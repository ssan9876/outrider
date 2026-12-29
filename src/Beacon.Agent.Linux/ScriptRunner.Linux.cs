using System.Diagnostics;
using System.Runtime.InteropServices;
using Beacon.Contracts;

namespace Beacon.Agent;

public static partial class ScriptRunner
{
    private const string UsualPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    private const int Kill9 = 9;

    /// <summary>A first line such as "#!/usr/bin/python3" chooses the program. Without one it is bash, or sh where bash is missing.</summary>
    public static Task<JobResult> RunAsync(string scriptPath, int timeoutSeconds, int maxOutput, CancellationToken stop, CancellationToken cancel = default)
    {
        var program = Interpreter(File.ReadLines(scriptPath).FirstOrDefault() ?? "", File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh");
        return RunAsync([.. program, scriptPath], "/", timeoutSeconds, maxOutput, stop, cancel);
    }

    public static Task<JobResult> RunCommandAsync(string command, string folder, int timeoutSeconds, int maxOutput, CancellationToken stop, CancellationToken cancel = default) =>
        RunAsync([File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh", "-c", command], folder, timeoutSeconds, maxOutput, stop, cancel);

    private static Task<JobResult> RunAsync(string[] program, string folder, int timeoutSeconds, int maxOutput, CancellationToken stop, CancellationToken cancel)
    {
        // Its own session, so that stopping also reaches programs that the script moved to the background.
        var start = new ProcessStartInfo("setsid", program) { WorkingDirectory = folder };
        // Meant for the service itself. A script that starts a service could otherwise report to systemd in the agent's name.
        foreach (var name in new[] { "NOTIFY_SOCKET", "WATCHDOG_USEC", "WATCHDOG_PID", "INVOCATION_ID", "JOURNAL_STREAM", "SYSTEMD_EXEC_PID", "LISTEN_FDS" }) start.Environment.Remove(name);
        start.Environment["PATH"] = UsualPath;
        start.Environment["DEBIAN_FRONTEND"] = "noninteractive"; // Nobody can answer a question of apt.
        return RunAsync(start, timeoutSeconds, maxOutput, stop, cancel);
    }

    /// <summary>Started this way and not by the system, because the folder may be on a disk that does not allow starting programs.</summary>
    public static string[] Interpreter(string firstLine, string usual) =>
        firstLine.StartsWith("#!", StringComparison.Ordinal) && firstLine[2..].Trim() is { Length: > 0 } line ? line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [usual];

    private static void KillAll(Process process)
    {
        var session = process.Id;
        process.Kill(entireProcessTree: true);
        _ = Kill(-session, Kill9);
    }

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int Kill(int process, int signal);
}
