using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Beacon.Agent;

public sealed partial class SelfUpdater
{
    public static string Architecture { get; } = RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
    public const string InstallerName = "agent.msi";
    public static string PreviousProgram(string directory) => Path.Combine(directory, "previous-agent.exe");
    private static bool IsService => WindowsServiceHelpers.IsWindowsService();

    private static ProcessStartInfo Copy(UpdateFiles files, AgentStore store) =>
        new(files.Previous, ["apply-update", "--data-dir", store.Directory]) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = files.Directory };

    private static async Task<string?> InstallAsync(UpdateFiles files, UpdateState state)
    {
        // The self-service page of a signed-in person runs from the same file, which Windows could then not replace.
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(state.Program)))
            using (process)
                try { if (process.SessionId != 0) process.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        for (var attempt = 1; ; attempt++)
        {
            using var installer = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                ["/i", files.Installer, "/qn", "/norestart", "/l*v", Path.Combine(files.Directory, "install.log")]) { UseShellExecute = false, CreateNoWindow = true })!;
            await installer.WaitForExitAsync();
            if (installer.ExitCode == 1618 && attempt < 20) // Another installation is running.
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                continue;
            }
            if (installer.ExitCode is not (0 or 3010 or 1641)) return $"The installer ended with exit code {installer.ExitCode}. The previous version stays.";
            return FileVersionInfo.GetVersionInfo(state.Program).ProductVersion == state.Version ? null : "Windows was still using the old program. The new one takes over after a restart.";
        }
    }

    private static async Task RestoreAsync(UpdateFiles files, UpdateState state)
    {
        try
        {
            using var service = new ServiceController(Commands.ServiceName);
            if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)) service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(45));
        }
        catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException) { }
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(state.Program)))
            using (process)
                try { process.Kill(); process.WaitForExit(10_000); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        for (var attempt = 1; ; attempt++)
            try { File.Copy(files.Previous, state.Program, overwrite: true); return; }
            catch (Exception e) when (attempt < 20 && e is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
    }

    private static void StartService()
    {
        try
        {
            using var service = new ServiceController(Commands.ServiceName);
            if (service.Status == ServiceControllerStatus.Stopped) service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
        }
        catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException) { }
    }
}
