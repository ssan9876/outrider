using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting.Systemd;

namespace Beacon.Agent;

public sealed partial class SelfUpdater
{
    public static string Architecture { get; } = RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "linux-arm64" : "linux-x64";
    /// <summary>On Linux the new agent is not an installer but the program itself.</summary>
    public const string InstallerName = "agent.new";
    /// <summary>Beside the program and not with the data, whose disk may not allow starting programs.</summary>
    public static string PreviousProgram(string directory) => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "previous-agent");
    private static bool IsService => SystemdHelpers.IsSystemdService();
    private static string Next(UpdateState state) => state.Program + ".new";

    /// <summary>A unit of its own, because systemd ends everything that belongs to the agent's unit when that stops.</summary>
    private static ProcessStartInfo Copy(UpdateFiles files, AgentStore store) =>
        new("systemd-run", ["--quiet", "--collect", "--wait", "--unit=outrider-agent-update", files.Previous, "apply-update", "--data-dir", store.Directory]) { UseShellExecute = false };

    private static async Task<string?> InstallAsync(UpdateFiles files, UpdateState state)
    {
        var next = Next(state);
        File.Copy(files.Installer, next, overwrite: true);
        MakeProgram(next);
        // Proves that it runs on this system at all, while the old agent still works.
        var (code, output) = Platform.Run(next, "version");
        if (code != 0 || output.Trim() != state.Version)
        {
            File.Delete(next);
            return "The new version does not start on this system. The previous version stays.";
        }
        Platform.Systemctl("stop", Platform.Unit);
        File.Move(next, state.Program, overwrite: true);
        var (started, problem) = Start(state);
        if (started == 0) return null;
        await RestoreAsync(files, state);
        return $"The new version could not start, so the previous one was put back. {problem.Trim()}";
    }

    /// <summary>Each version brings its own service definition.</summary>
    private static (int ExitCode, string Output) Start(UpdateState state) => Platform.Run(state.Program, "register");

    private static Task RestoreAsync(UpdateFiles files, UpdateState state)
    {
        Platform.Run("systemctl", "stop", Platform.Unit);
        // Rename and not overwrite: a program that is still running cannot be written to.
        File.Copy(files.Previous, Next(state), overwrite: true);
        MakeProgram(Next(state));
        File.Move(Next(state), state.Program, overwrite: true);
        Start(state);
        return Task.CompletedTask;
    }

    private static void StartService() => Platform.Run("systemctl", "start", Platform.Unit);

    /// <summary>Executable for everyone, so that people can ask for its state, and with the label that SELinux expects.</summary>
    public static void MakeProgram(string path)
    {
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        if (Directory.Exists("/sys/fs/selinux")) Platform.Run("restorecon", path);
    }
}
