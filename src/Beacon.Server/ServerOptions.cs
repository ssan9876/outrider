namespace Beacon.Server;

public sealed class ServerOptions
{
    public int ConsolePort { get; set; } = 8443;
    public int AgentPort { get; set; } = 8444;
    /// <summary>DNS name or IP address agents use to reach this server. Defaults to the machine name.</summary>
    public string PublicHost { get; set; } = "";
    /// <summary>Further names or addresses to include in the generated certificate.</summary>
    public string[] ExtraHostNames { get; set; } = [];
    public int CheckInSeconds { get; set; } = 60;
    public string DataDirectory { get; set; } = "";
    /// <summary>PostgreSQL connection string.</summary>
    public string Database { get; set; } = "";
    /// <summary>Optional PFX for the console port. Agents always use the built-in CA.</summary>
    public string ConsoleCertificatePath { get; set; } = "";
    public string ConsoleCertificatePassword { get; set; } = "";

    /// <summary>Administrators and operators must use an authenticator app. Only this file can turn it off, not the console.</summary>
    public bool RequireMfa { get; set; } = true;

    /// <summary>Limits what all devices together download, so a deployment does not fill the network. 0 means no limit.</summary>
    public int DownloadMegabitsPerSecond { get; set; }
    /// <summary>Further devices wait their turn.</summary>
    public int SimultaneousDownloads { get; set; } = 25;

    /// <summary>Where nightly backups go. Defaults to a folder inside the data directory. Another disk is safer.</summary>
    public string BackupFolder { get; set; } = "";
    public int BackupsToKeep { get; set; } = 14;
    /// <summary>The folder with pg_dump and pg_restore, when they are not in the usual place.</summary>
    public string PostgresTools { get; set; } = "";

    /// <summary>The agent installers that this server hands out.</summary>
    public string AgentsFolder { get; set; } = Path.Combine(AppContext.BaseDirectory, "agents");

    public string EffectiveHost => PublicHost.Length > 0 ? PublicHost : Environment.MachineName.ToLowerInvariant();
    public string AgentUrl =>
        new UriBuilder("https", EffectiveHost, AgentPort).Uri.GetLeftPart(UriPartial.Authority);
    public TimeSpan OnlineWindow => TimeSpan.FromSeconds(Math.Max(180, CheckInSeconds * 3));

    public static string ResolveDataDirectory(string? configured) => Path.GetFullPath(
        !string.IsNullOrEmpty(configured) ? configured
        : OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Beacon", "Server")
            : "/var/lib/beacon");

    public void ApplyDefaults()
    {
        DataDirectory = ResolveDataDirectory(DataDirectory);
        if (Database.Length == 0)
            throw new InvalidOperationException("Set Beacon:Database (or the Beacon__Database environment variable) to a PostgreSQL connection string.");
        if (CheckInSeconds is < 5 or > 3600)
            throw new InvalidOperationException("Beacon:CheckInSeconds must be between 5 and 3600.");
        if (BackupsToKeep < 1) throw new InvalidOperationException("Beacon:BackupsToKeep must be at least 1.");
        if (DownloadMegabitsPerSecond < 0 || SimultaneousDownloads < 1)
            throw new InvalidOperationException("Beacon:DownloadMegabitsPerSecond cannot be negative and Beacon:SimultaneousDownloads must be at least 1.");
    }
}
