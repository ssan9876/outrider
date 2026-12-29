using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.ServiceProcess;
using System.Text;
using Beacon.Agent.Portal;
using Beacon.Contracts;
using Microsoft.Extensions.Logging;

namespace Beacon.Agent;

/// <summary>What the shared code needs from Windows. The Linux agent has its own version of this class.</summary>
public static class Platform
{
    public const string Name = "Windows";
    public const string Command = "beacon-agent";
    public const string ScriptExtension = ".ps1";
    /// <summary>Windows PowerShell reads a file as UTF-8 only when it starts with a byte order mark.</summary>
    public static readonly Encoding ScriptEncoding = new UTF8Encoding(true);

    public const string SealWarning = "Warning: this PC has no usable hardware ID. Run sysprep /generalize before capturing, or run 'beacon-agent unseal' on each deployed PC.";

    public static string? MachineId() => WindowsIdentityInfo.MachineSid();
    public static bool SetupFinished() => WindowsIdentityInfo.SetupFinished();
    public static TimeSpan Uptime() => TimeSpan.FromMilliseconds(Environment.TickCount64);

    public static void CheckedIn(AgentStore store, bool manageUpdates, ILogger log)
    {
        try { AutomaticUpdates.Apply(store.Directory, manageUpdates, log); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { log.LogWarning("The setting for automatic updates could not be changed: {Message}", e.Message); }
    }

    public static void Unreachable(AgentStore store, ILogger log)
    {
        try { AutomaticUpdates.RestoreIfAbandoned(store.Directory, log); }
        catch (Exception x) when (x is UnauthorizedAccessException or IOException) { }
    }

    public static void Leaving(AgentStore store) { if (store.IsMachine) AutomaticUpdates.Restore(store.Directory); }

    // ---- Installing software ----

    /// <summary>Windows Installer runs only one installation at a time.</summary>
    public const int InstallerBusy = 1618;
    public static readonly int[] RestartCodes = [3010, 1641];
    public static bool IsArchive(string name) => SoftwareOrder.IsArchive(name, linux: false);
    public static Task ExtractAsync(string file, string name, string folder, CancellationToken stop) => ZipFile.ExtractToDirectoryAsync(file, folder, stop);
    public static void MakeUsable(string file) { }
    public static string? FileVersion(string path)
    {
        var version = FileVersionInfo.GetVersionInfo(path);
        return $"{version.FileMajorPart}.{version.FileMinorPart}.{version.FileBuildPart}.{version.FilePrivatePart}";
    }

    public static Task ServePortalAsync(Func<PortalQuery, CancellationToken, Task<PortalView>> ask, ILogger log, CancellationToken stop) => PortalPipe.ServeAsync(ask, log, stop);

    /// <summary>Stops the service. Returns how to start it again, or null when there is none, as in development.</summary>
    public static Action? StopService()
    {
        try
        {
            using var service = new ServiceController(Commands.ServiceName);
            if (service.Status != ServiceControllerStatus.Stopped)
            {
                if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
            }
            return () =>
            {
                using var stopped = new ServiceController(Commands.ServiceName);
                stopped.Start();
                stopped.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
            };
        }
        catch (InvalidOperationException e) when (e.InnerException is Win32Exception { NativeErrorCode: 1060 }) { return null; }
    }
}
