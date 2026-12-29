namespace Beacon.Agent;

/// <summary>Linux has no installer program for the agent, so it installs itself.</summary>
public static class Installation
{
    private const string UnitFile = "/etc/systemd/system/" + Platform.Unit;
    private const string Link = "/usr/local/bin/outrider-agent";
    private const string NeedRestartFolder = "/etc/needrestart/conf.d", NeedRestartFile = NeedRestartFolder + "/outrider-agent.conf";
    private static readonly string Root = Path.GetDirectoryName(Path.GetDirectoryName(Platform.Program))!;

    public static int Install(AgentStore store, string config, bool image)
    {
        if (!Directory.Exists("/run/systemd/system")) throw new InvalidOperationException("This system does not use systemd, which the agent needs.");
        if (!File.Exists(config)) throw new FileNotFoundException($"{config} is missing. Extract the whole package first.");
        // Written beside the old one and then renamed, so a running agent is no obstacle.
        Directory.CreateDirectory(Path.GetDirectoryName(Platform.Program)!, (UnixFileMode)0b111_101_101);
        if (Environment.ProcessPath != Platform.Program)
        {
            File.Copy(Environment.ProcessPath!, Platform.Program + ".new", overwrite: true);
            SelfUpdater.MakeProgram(Platform.Program + ".new");
            File.Move(Platform.Program + ".new", Platform.Program, overwrite: true);
        }
        Platform.StopService(); // It starts once at the end, and is not interrupted while it enrolls.
        if (Commands.Configure(store, config, image) is not 0 and var code) return code;
        if (!File.Exists(Link)) File.CreateSymbolicLink(Link, Platform.Program);
        Register();
        Console.WriteLine($"Outrider agent {AgentWorker.Version} is installed.");
        return 0;
    }

    /// <summary>Writes this version's service definition and starts it.</summary>
    public static void Register()
    {
        using (var reader = new StreamReader(typeof(Installation).Assembly.GetManifestResourceStream(Platform.Unit)!))
            File.WriteAllText(UnitFile, reader.ReadToEnd().ReplaceLineEndings("\n"));
        File.SetUnixFileMode(UnitFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Platform.Systemctl("daemon-reload");
        Platform.Systemctl("enable", "--quiet", Platform.Unit);
        Platform.Systemctl("restart", Platform.Unit);
    }

    /// <summary>
    /// needrestart restarts services after updates. For the agent this would cut off the very job that installs them, so it is left out.
    /// The agent itself takes new libraries into use at its next start.
    /// </summary>
    public static void StayDuringUpdates()
    {
        const string text = "# Written by the Outrider agent, which would otherwise be stopped while it installs updates.\n$nrconf{override_rc}{qr(^outrider-agent\\.service$)} = 0;\n";
        if (Directory.Exists(NeedRestartFolder) && !File.Exists(NeedRestartFile)) File.WriteAllText(NeedRestartFile, text);
    }

    public static void Uninstall(AgentStore store)
    {
        Platform.Run("systemctl", "disable", "--now", "--quiet", Platform.Unit);
        File.Delete(UnitFile);
        if (Directory.Exists(NeedRestartFolder)) File.Delete(NeedRestartFile);
        Platform.Systemctl("daemon-reload");
        store.RemoveAll();
        if (File.ResolveLinkTarget(Link, false)?.FullName == Platform.Program) File.Delete(Link);
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        Console.WriteLine("The agent and its settings were removed. The device stays in the console until you delete it there.");
    }
}
